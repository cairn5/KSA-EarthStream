// EarthStream additions to Core Planet.frag.
//
// The mod splices this file into Planet.frag just before main() (after the RingShadows include), so everything
// from Planet.glsl (uboPlanet, UVOffsetsBuffer, PrecisionFuncs, the planet samplers) and TextureSet.glsl (the
// bindless arrays) is already declared. The splicer prepends "#define ES_DEBUG_OVERLAYS 0|1" and
// "#define ES_VT 0|1"; with both 0 every hook compiles down to identity (the passthrough variant).
//
// Hooks in main(), in order (see src/EarthStream/Shader/PlanetFragPatch.cs):
//   after the Earth_Diffuse sample      EsVtSample esVt = EsSampleVirtualTexture(colorMap, sphereTextureNormal);
//   after the vertex-colour blend       colorMap = EsApplyVirtualTexture(colorMap, esVt);
//   after each material's absoluteColor ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt);
//   after detailWorldNormal             detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt);
//   after the material ao blend         EsSuppressMaterial(roughness, metallic, ao, esVt);
//   after surfaceColor                  surfaceColor = EsSurfaceHook(surfaceColor, averageLuminosity, esVt);
//   after finalColor                    finalColor.rgb += EsNightLights(directionToSun, surfaceColor * averageLuminosity);
//
// Parameters arrive in the unused tail of the per-viewport UVOffsets UBO: rows ES_FIRST_ROW..127 of
// biomeMaterialOffsets[128][16]. The engine only copies rows [0, 2 * numBiomeMaterials), Earth uses 14.
// Slot k (0..255) is vec4 biomeMaterialOffsets[ES_FIRST_ROW + k / 16][k % 16]. Every value is a real float:
// small integers (flags, modes, parity, face, handles, page indices < 2^24) are exact float values, never raw
// bits, so no driver sees a denormal or NaN pattern. Only the magic is compared as bits, and it is a normal float.
//
// KEEP IN SYNC with src/EarthStream/Params/ParamsLayout.cs and src/EarthStream/Streaming/ClipStack.cs.
// tools/ShaderCheck selftest compares the ES_* defines below against the C# constants.

#ifndef ES_DEBUG_OVERLAYS
    #define ES_DEBUG_OVERLAYS 1
#endif
#ifndef ES_VT
    #define ES_VT 0
#endif

#define ES_FIRST_ROW            112
#define ES_SLOT_COUNT           256

#define ES_SLOT_HEADER          0   // x magic (bits), y flags, z debug mode, w layout version
#define ES_SLOT_BODY            1   // xyz body centre relative to the camera (world/ECL axes, m), w body radius (m)
#define ES_SLOT_ANCHOR_DIR_HI   2   // xyz anchor unit direction (CCF) high part, w anchor face (0..5)
#define ES_SLOT_ANCHOR_DIR_LO   3   // xyz anchor direction low part, w 1 / anchor radius (1/m)
#define ES_SLOT_ANCHOR_UV       4   // xy anchor face uv high part, zw low part
#define ES_SLOT_CAM_TO_ANCHOR   5   // xyz anchor point minus camera, CCF axes (m), w anchor radius (m)
#define ES_SLOT_DEBUG           6   // x overlay opacity, yzw reserved
#define ES_SLOT_CHECKER_0       7   // 1 m cells:   xy anchor cell fraction, z parity (u + 2 v), w cells per uv
#define ES_SLOT_CHECKER_1       8   // 10 m cells
#define ES_SLOT_CHECKER_2       9   // 100 m cells
#define ES_SLOT_VT_HANDLES      10  // bindless handles: x albedo pool, y facility array, z indirection tables, w facility fade (ES_NO_HANDLE = none)
#define ES_SLOT_VT_PARAMS       11  // x coarsest table level, y finest table level, z level bias, w table size (pages)
#define ES_SLOT_VT_BLEND        12  // x/y levels over which biome detail fades out, z luminance match strength, w colour gain
#define ES_SLOT_VT_FACES        13  // xyz face held by clip face slot 0/1/2 (-1 = unused), w overall imagery opacity
#define ES_SLOT_VT_BLEND2       14  // x base-class max level B (-1 = off), y magnify filter (0 bilinear, 1 Catmull-Rom),
                                    // z stock material/normal suppression 0..1, w stock colour-map mip for the colour match
#define ES_SLOT_VT_FACE_MASK    15  // x bitmask of faces using the anchored uv path, y finest level of the plain path, zw reserved
#define ES_SLOT_CLIP_ORIGINS    16  // table t = (level - 5) * 3 + faceSlot: x/y window origin (pages), z 1 = valid, w level
#define ES_CLIP_ORIGIN_COUNT    42
#define ES_SLOT_FACE_ANCHOR_UV  58  // 58 + face: the anchor's uv on that face's plane, xy hi, zw lo
#define ES_FACE_ANCHOR_UV_COUNT 6
#define ES_SLOT_NIGHT           64  // x map handle (2D array, a level a layer), y gain, zw camera longitude, latitude (radians)
#define ES_SLOT_NIGHT_STREET    65  // x street lamp window handle (ES_NO_HANDLE = none), y face, z size (texels), w fade
#define ES_SLOT_NIGHT_STREET_ORIGIN 66 // xy the window's first texel on its level's grid, z that level
#define ES_SLOT_NIGHT_LEVELS    67  // 67..71, map levels 2..6: xy camera in the window (pixels), z corner tile (x + 4 y), w opacity
#define ES_NIGHT_LEVEL_COUNT    5
#define ES_SLOT_NIGHT_TOWN      73  // the town window, as 65
#define ES_SLOT_NIGHT_TOWN_ORIGIN 74 // as 66
#define ES_SLOT_NIGHT_REGION    75  // the region window, as 65
#define ES_SLOT_NIGHT_REGION_ORIGIN 76 // as 66
#define ES_SLOT_SITE_UP_HI      77  // launch site plate: xyz marker direction (CCF) high part, w plate size (m)
#define ES_SLOT_SITE_UP_LO      78  // xyz low part, w the plate's west edge (m from the marker)
#define ES_SLOT_SITE_EAST       79  // xyz east at the marker, w the plate's north edge (m)
#define ES_SLOT_SITE_NORTH      80  // xyz north at the marker

#define ES_MAGIC                0x31305345u   // "ES01" little-endian
#define ES_LAYOUT_VERSION       7u
#define ES_NO_HANDLE            -1.0

#define ES_FLAG_BODY_ACTIVE     1u            // this viewport's nearby body is the EarthStream body
#define ES_FLAG_VT_ENABLED      2u            // the VT slots are valid
#define ES_FLAG_NIGHT_ENABLED   4u            // night lights: slots 64..72 are valid

#define ES_DEBUG_OFF            0u
#define ES_DEBUG_CHECKER        1u
#define ES_DEBUG_FACE_UV        2u
#define ES_DEBUG_LEVEL_HEAT     3u
#define ES_DEBUG_RESIDENCY      4u

// Page layout (docs/format.md section 2) and the clip stack (ClipStack.cs).
#define ES_PAGE_SIZE            256
#define ES_PAGE_GUTTER          8
#define ES_PAGE_PAYLOAD         240
#define ES_TABLE_SIZE           64
#define ES_TABLE_MIN_LEVEL      5
#define ES_TABLE_FACE_SLOTS     3
#define ES_WHOLE_FACE_TABLE_BASE 42           // whole-face L5/L6 tables: layer 42 + (level - 5) * 6 + face
#define ES_WHOLE_FACE_MAX_LEVEL 6
#define ES_TABLE_COUNT          54
#define ES_ABS_MAX_LEVEL        12            // finest level the plain (unanchored) fp32 path may sample

// Pool sampling (src/EarthStream/Gpu/PoolSampling.cs): mips in the pool, the coarsest mip read (its gutter is one
// texel) and the most explicit-LOD taps one anisotropic sample spreads over.
#define ES_POOL_MIPS            4
#define ES_POOL_MAX_LOD         3
#define ES_MAX_ANISO_TAPS       4

vec4 EsSlot(int k)
{
    return UVOffsetsBuffer.biomeMaterialOffsets[ES_FIRST_ROW + (k >> 4)][k & 15];
}

// Everything a hook needs from the block, read once.
struct EsView
{
    bool isActive;      // block present, body matches this draw
    uint flags;
    uint debugMode;
    vec3 anchorDirHi;
    int anchorFace;
    float invAnchorRadius;
    vec2 anchorUvHi;
    vec2 anchorUvLo;
    vec3 camToAnchor;
};

// The block is per viewport, but every planet the viewport draws reads it. The body test against the flat
// inCelestialPosition keeps other bodies stock; it is the same for the whole draw, so branches on it are uniform.
EsView EsLoadView(vec3 celestialPosition)
{
    EsView v;
    vec4 header = EsSlot(ES_SLOT_HEADER);
    v.flags = uint(header.y + 0.5);
    v.debugMode = uint(header.z + 0.5);

    vec4 body = EsSlot(ES_SLOT_BODY);
    float tolerance = 1e-3 * length(body.xyz) + 100.0;
    v.isActive = floatBitsToUint(header.x) == ES_MAGIC
            && uint(header.w + 0.5) == ES_LAYOUT_VERSION
            && (v.flags & ES_FLAG_BODY_ACTIVE) != 0u
            && distance(celestialPosition, body.xyz) < tolerance;

    vec4 dirHi = EsSlot(ES_SLOT_ANCHOR_DIR_HI);
    vec4 dirLo = EsSlot(ES_SLOT_ANCHOR_DIR_LO);
    vec4 uv = EsSlot(ES_SLOT_ANCHOR_UV);
    v.anchorDirHi = dirHi.xyz;
    v.anchorFace = int(dirHi.w + 0.5);
    v.invAnchorRadius = dirLo.w;
    v.anchorUvHi = uv.xy;
    v.anchorUvLo = uv.zw;
    v.camToAnchor = EsSlot(ES_SLOT_CAM_TO_ANCHOR).xyz;
    return v;
}

// Exact change of unit direction from the anchor to the fragment. Only small quantities are formed: the
// fragment sits at anchorPoint + offset, so its direction is (A + o) / |A + o| with o = offset / anchorRadius,
// and (A + o) / s - A == (o - A * m / (1 + s)) / s where m = |A + o|^2 - 1 and s = sqrt(1 + m).
vec3 EsAnchoredDelta(EsView v, vec3 worldPositionFromCamera)
{
    // Same rotation the stock shader applies for its tiling coordinates (texturePos), translation dropped.
    vec3 fromCamera = (uboPlanet.cce2CcfMatrix * vec4(worldPositionFromCamera, 0.0)).xyz;
    vec3 o = (fromCamera - v.camToAnchor) * v.invAnchorRadius;
    float m = 2.0 * dot(v.anchorDirHi, o) + dot(o, o);
    float s = sqrt(1.0 + m);
    return (o - v.anchorDirHi * (m / (1.0 + s))) / s;
}

// The outward axis of a cube face, matching DirectionToCubemap's face order.
vec3 EsFaceAxis(int face)
{
    if (face == 0) return vec3( 1, 0, 0);
    if (face == 1) return vec3(-1, 0, 0);
    if (face == 2) return vec3( 0, 1, 0);
    if (face == 3) return vec3( 0,-1, 0);
    if (face == 4) return vec3( 0, 0, 1);
    return vec3(0, 0, -1);
}

// The fragment's face-uv offset from the anchor. Gnomonic uv only makes sense well in front of the anchor face's
// plane; behind it the projection blows up, so those fragments get a zero offset and inFront = false. This is a
// per-fragment select, not a branch: callers take screen-space derivatives of the result.
vec2 EsAnchoredUvDelta(EsView v, out bool inFront)
{
    vec3 delta = EsAnchoredDelta(v, inWorldPosition.xyz);
    inFront = dot(v.anchorDirHi + delta, EsFaceAxis(v.anchorFace)) > 0.2;
    return CubemapUvDelta(v.anchorDirHi, inFront ? delta : vec3(0.0), v.anchorFace);
}

// Face and uv of a direction, the same comparisons and per-face projection as Core DirectionToCubemap and
// EarthStream.Core CubeMap.DirectionToFaceUv (ties go to x, then y). uv in [0, 1].
vec2 EsDirectionToFaceUv(vec3 dir, out int face)
{
    vec3 a = abs(dir);
    vec2 p;
    float q;
    if (a.x >= a.y && a.x >= a.z)
    {
        q = a.x;
        if (dir.x > 0.0) { face = 0; p = vec2(-dir.z, -dir.y); }
        else             { face = 1; p = vec2( dir.z, -dir.y); }
    }
    else if (a.y >= a.x && a.y >= a.z)
    {
        q = a.y;
        if (dir.y > 0.0) { face = 2; p = vec2( dir.x,  dir.z); }
        else             { face = 3; p = vec2( dir.x, -dir.z); }
    }
    else
    {
        q = a.z;
        if (dir.z > 0.0) { face = 4; p = vec2( dir.x, -dir.y); }
        else             { face = 5; p = vec2(-dir.x, -dir.y); }
    }
    return (p / q) * 0.5 + 0.5;
}

// A fragment's place on the cube (research 07 §5.4). The face comes from the fragment's own direction. On faces
// whose plane the anchor faces (mask bit set) the uv is the anchored hi/lo pair plus a small exact delta, so L18
// addressing keeps its precision on every such face; elsewhere it is the plain fp32 uv (anchorUvLo and uvDelta
// zero) and maxLevel caps the sampled level at ES_ABS_MAX_LEVEL (0.06 L12 texels of error at most). The uv
// derivatives come from the 3D delta's derivatives through the face's own Jacobian, so they stay continuous
// across face edges. Uses dFdx/dFdy: call from uniform control flow only.
struct EsFaceCoord
{
    int face;
    bool anchored;
    vec2 uvHi;
    vec2 uvLo;
    vec2 uvDelta;
    vec2 duvdx;
    vec2 duvdy;
    int maxLevel;   // 18 on anchored faces, ES_ABS_MAX_LEVEL (or the block's value) elsewhere
};

EsFaceCoord EsFragmentFace(EsView v)
{
    EsFaceCoord fc;
    vec3 delta = EsAnchoredDelta(v, inWorldPosition.xyz);
    vec3 dDx = dFdx(delta);
    vec3 dDy = dFdy(delta);
    vec3 dir = v.anchorDirHi + delta;
    vec2 plainUv = EsDirectionToFaceUv(dir, fc.face);
    vec4 mask = EsSlot(ES_SLOT_VT_FACE_MASK);
    fc.anchored = ((int(mask.x + 0.5) >> fc.face) & 1) != 0;
    if (fc.anchored)
    {
        vec4 faceUv = EsSlot(ES_SLOT_FACE_ANCHOR_UV + fc.face);
        fc.uvHi = faceUv.xy;
        fc.uvLo = faceUv.zw;
        fc.uvDelta = CubemapUvDelta(v.anchorDirHi, delta, fc.face);
        fc.maxLevel = 18;
    }
    else
    {
        fc.uvHi = plainUv;
        fc.uvLo = vec2(0.0);
        fc.uvDelta = vec2(0.0);
        fc.maxLevel = mask.y > 0.5 ? int(mask.y + 0.5) : ES_ABS_MAX_LEVEL;
    }
    fc.duvdx = CubemapUvDelta(dir, dDx, fc.face);
    fc.duvdy = CubemapUvDelta(dir, dDy, fc.face);
    return fc;
}

float EsLuma(vec3 c)
{
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

// 0..1: how much a linear imagery colour reads as open water: clearly bluer than red and not bright (Sentinel-2
// lakes and sea, the on-demand water fill). Land is excluded: vegetation and soil have red at or above blue, snow,
// concrete and roofs are near grey (blue / red under 1.3). Pale turquoise shallows and olive sediment water are
// not matched and keep the stock detail, as before. The test is on the drawn colour, so it needs no extra channel.
float EsWaterLike(vec3 c)
{
    float ratio = c.b / max(c.r, 1e-4);
    return smoothstep(1.3, 1.8, ratio) * (1.0 - smoothstep(0.25, 0.4, EsLuma(c)));
}

// What the VT hooks pass down main(): evaluated once, right after the stock Earth_Diffuse sample.
struct EsVtSample
{
    vec4 color;         // linear albedo, and coverage in a (fades and opacity included); a == 0 keeps stock
    float level;        // resident level actually sampled (fade-blended); -1 = no imagery here
    float wantedLevel;  // level the pixel footprint asks for
    float detailKeep;   // how much of the stock biome detail tiling to keep, 1 = all
    float materialKeep; // how much of the stock biome normal / roughness / metal / AO to keep, 1 = all
    vec4 site;          // east/north normal, roughness, facility weight
    bool evaluated;     // the VT ran for this fragment (block active, on the clip face)
};

EsVtSample EsNoVt()
{
    EsVtSample s;
    s.color = vec4(0.0);
    s.level = -1.0;
    s.wantedLevel = -1.0;
    s.detailKeep = 1.0;
    s.materialKeep = 1.0;
    s.site = vec4(0.0);
    s.evaluated = false;
    return s;
}

#if ES_VT

// The indirection tables are R32_UINT; the bindless binding is declared as float arrays in TextureSet.glsl, so
// this alias reads the same binding with an unsigned sampled type (research 01 §2.3).
layout(set = SET_TEXTURE, binding = 0) uniform utexture2DArray esUintTextureArrays[];

struct EsVtContext
{
    int poolHandle;
    int tableHandle;
    int minLevel;
    int maxLevel;
    int face;           // the fragment's cube face
    int slot;           // clip face slot holding that face (L7+ tables), -1 = none (whole-face L5/L6 only)
    vec2 anchorUvHi;
    vec2 anchorUvLo;
    vec2 uvDelta;
    vec2 duvdx;
    vec2 duvdy;
    int baseMaxLevel;   // B: highest level of the base class (Landsat); -1 = no base composite
    float magnify;      // 0 bilinear, 1 Catmull-Rom under magnification
    vec2 detailFade;    // levels over which the stock biome detail fades out under imagery
};

#define ES_ENTRY_OUTSIDE 0
#define ES_ENTRY_INVALID 1
#define ES_ENTRY_VALID   2

// Looks up the fragment's page at a table level. On ES_ENTRY_VALID, entry is the raw table entry, page the page
// index at that level and local the position inside it (0..1). The page index and fraction keep the anchor's
// precision: anchorUvHi * 2^L is exact in fp32 (a power-of-two scale), so its integer part splits off without
// loss and only small terms are added to the fraction. L5 and L6 read the fragment face's whole-face table; finer
// levels read the window of the face slot holding that face.
int EsTableEntry(EsVtContext c, int level, out uint entry, out ivec2 page, out vec2 local)
{
    entry = 0u;
    page = ivec2(0);
    local = vec2(0.0);
    if (level < c.minLevel || level > c.maxLevel)
        return ES_ENTRY_OUTSIDE;
    int table;
    vec4 origin = vec4(0.0, 0.0, 1.0, float(level));
    if (level <= ES_WHOLE_FACE_MAX_LEVEL)
    {
        table = ES_WHOLE_FACE_TABLE_BASE + (level - ES_TABLE_MIN_LEVEL) * 6 + c.face;
    }
    else
    {
        if (c.slot < 0)
            return ES_ENTRY_OUTSIDE;
        table = (level - ES_TABLE_MIN_LEVEL) * ES_TABLE_FACE_SLOTS + c.slot;
        origin = EsSlot(ES_SLOT_CLIP_ORIGINS + table);
        if (origin.z < 0.5)
            return ES_ENTRY_OUTSIDE;
    }

    float pagesPerFace = exp2(float(level));
    vec2 scaledHi = c.anchorUvHi * pagesPerFace;
    vec2 wholeHi = floor(scaledHi);
    vec2 f = (scaledHi - wholeHi) + (c.anchorUvLo + c.uvDelta) * pagesPerFace;
    vec2 whole = floor(f);
    vec2 pageF = wholeHi + whole;
    local = f - whole;

    // The face was picked from the fragment's own direction, so a page index just off the face is fp32 rounding at
    // an edge: snap it onto the edge page (gutters carry the neighbour's texels). More than a page off is an error.
    vec2 lastPage = vec2(pagesPerFace - 1.0);
    if (any(lessThan(pageF, vec2(-1.0))) || any(greaterThan(pageF, lastPage + 1.0)))
        return ES_ENTRY_OUTSIDE;
    local = mix(local, vec2(0.0), lessThan(pageF, vec2(0.0)));
    local = mix(local, vec2(1.0), greaterThan(pageF, lastPage));
    pageF = clamp(pageF, vec2(0.0), lastPage);
    vec2 rel = pageF - origin.xy;
    if (any(lessThan(rel, vec2(0.0))) || any(greaterThanEqual(rel, vec2(float(ES_TABLE_SIZE)))))
        return ES_ENTRY_OUTSIDE;

    page = ivec2(pageF);
    // Toroidal storage (PageTableWindow.StorageIndex): page (x, y) lives at (x mod 64, y mod 64).
    ivec2 cell = page & ivec2(ES_TABLE_SIZE - 1);
    entry = texelFetch(usampler2DArray(esUintTextureArrays[c.tableHandle], pointSampler), ivec3(cell, table), 0).r;
    return (entry >> 31) != 0u ? ES_ENTRY_VALID : ES_ENTRY_INVALID;
}

int EsEntryLevel(uint entry) { return int((entry >> 13) & 0x1Fu); }
float EsEntryFade(uint entry) { return float((entry >> 18) & 0xFFu) / 255.0; }

// Position of the fragment inside the pool image of the page an entry names (PageTableEntry.Transform, then
// the gutter offset). Every factor is a power of two or a small integer, so this is exact in fp32.
vec3 EsPoolCoord(uint entry, int tableLevel, ivec2 page, vec2 local)
{
    int d = tableLevel - EsEntryLevel(entry);
    float scale = exp2(-float(d));
    ivec2 mask = ivec2((1 << d) - 1);
    vec2 inResident = vec2(page & mask) * scale + local * scale;
    vec2 uv = (float(ES_PAGE_GUTTER) + inResident * float(ES_PAGE_PAYLOAD)) / float(ES_PAGE_SIZE);
    return vec3(uv, float(entry & 0x1FFFu));
}

// Pool reads never let a filter footprint leave the 256² page image. The only linear sampler the planet shader
// has is linearRepeatSampler, so a hardware trilinear/anisotropic footprint wider than the gutter would wrap to
// the far edge of the image, which shows a different part of the planet: a seam grid at page borders. Instead the
// mip is chosen here and capped at ES_POOL_MAX_LOD (one gutter texel left), and anisotropy is spread over a few
// explicit-LOD taps (explicit-LOD lookups have no derivatives, so the sampler's own anisotropy does not apply).
// Each tap is clamped to [r, 256 - r] texels, r = half a texel of the coarser mip it blends: its bilinear
// footprint then stays inside the image on both mips, which is what clamp-to-edge would give. A tap centred
// anywhere on the payload never needs the clamp; only taps pushed out along a long footprint axis do.
// tools/ShaderCheck replays this function (PoolSamplingSelfTest).

// Half a texel of mip ceil(lod), in mip-0 texels: how far a bilinear tap at lod reaches on its coarser mip.
float EsPoolTapReach(float lod)
{
    return 0.5 * exp2(ceil(lod));
}

vec4 EsPoolTap(int poolHandle, vec2 texel, float layer, float lod)
{
    float reach = EsPoolTapReach(lod);
    vec2 p = clamp(texel, vec2(reach), vec2(float(ES_PAGE_SIZE) - reach));
    return textureLod(sampler2DArray(globalTextureArrays[poolHandle], linearRepeatSampler),
                      vec3(p / float(ES_PAGE_SIZE), layer), lod);
}

// Catmull-Rom (cubic convolution, a = -0.5) on mip 0 from 9 bilinear taps: on each axis the two middle weights are
// both positive, so their pair is one bilinear tap placed at w2 / (w1 + w2) between them, and the outer two are
// single taps. Taps reach at most 2.5 texels from the centre, inside the 8-texel gutter; each still goes through
// EsPoolTap's clamp. tools/ShaderCheck replays the tap positions and weights (PoolSamplingSelfTest).
vec4 EsPoolCatmullRom(int poolHandle, vec2 texel, float layer)
{
    vec2 p = texel - 0.5;           // texel centres at integers
    vec2 i = floor(p);
    vec2 f = p - i;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 t0 = i - 0.5;              // back to texel-edge coordinates: centre of texel i - 1
    vec2 t12 = i + 0.5 + w2 / w12;
    vec2 t3 = i + 2.5;
    vec4 sum = vec4(0.0);
    sum += (EsPoolTap(poolHandle, vec2(t0.x,  t0.y),  layer, 0.0) * w0.x
          + EsPoolTap(poolHandle, vec2(t12.x, t0.y),  layer, 0.0) * w12.x
          + EsPoolTap(poolHandle, vec2(t3.x,  t0.y),  layer, 0.0) * w3.x) * w0.y;
    sum += (EsPoolTap(poolHandle, vec2(t0.x,  t12.y), layer, 0.0) * w0.x
          + EsPoolTap(poolHandle, vec2(t12.x, t12.y), layer, 0.0) * w12.x
          + EsPoolTap(poolHandle, vec2(t3.x,  t12.y), layer, 0.0) * w3.x) * w12.y;
    sum += (EsPoolTap(poolHandle, vec2(t0.x,  t3.y),  layer, 0.0) * w0.x
          + EsPoolTap(poolHandle, vec2(t12.x, t3.y),  layer, 0.0) * w12.x
          + EsPoolTap(poolHandle, vec2(t3.x,  t3.y),  layer, 0.0) * w3.x) * w3.y;
    // The negative lobes can overshoot: keep colour non-negative and coverage in [0, 1].
    return vec4(max(sum.rgb, vec3(0.0)), clamp(sum.a, 0.0, 1.0));
}

// One filtered read of a pool layer. coord is EsPoolCoord's (image uv, layer); gx/gy are the screen-space
// derivatives of the image position in mip-0 texels. magnify > 0 blends in Catmull-Rom where an isotropic
// footprint magnifies the page by more than 1.2x (full at 2x), so close-up imagery is not a bilinear tent.
vec4 EsSamplePool(int poolHandle, vec3 coord, vec2 gx, vec2 gy, float magnify)
{
    float lx = length(gx), ly = length(gy);
    vec2 majorAxis = lx >= ly ? gx : gy;
    float majorLen = max(lx, ly);
    float minorLen = min(lx, ly);
    float taps = clamp(ceil(majorLen / max(minorLen, 1e-6)), 1.0, float(ES_MAX_ANISO_TAPS));
    float lod = clamp(log2(max(majorLen / taps, 1e-6)), 0.0, float(ES_POOL_MAX_LOD));
    vec2 centre = coord.xy * float(ES_PAGE_SIZE);

    float cubic = magnify * (1.0 - smoothstep(0.5, 0.8333, majorLen));
    if (taps < 1.5 && cubic > 0.0)
    {
        if (cubic >= 1.0)
            return EsPoolCatmullRom(poolHandle, centre, coord.z); // fully magnified: skip the unused bilinear tap
        vec4 bilinear = EsPoolTap(poolHandle, centre, coord.z, 0.0);
        return mix(bilinear, EsPoolCatmullRom(poolHandle, centre, coord.z), cubic);
    }

    vec4 sum = vec4(0.0);
    for (int i = 0; i < ES_MAX_ANISO_TAPS; i++)
    {
        if (float(i) >= taps)
            break;
        float t = (float(i) + 0.5) / taps - 0.5;
        sum += EsPoolTap(poolHandle, centre + majorAxis * t, coord.z, lod);
    }
    return sum / taps;
}

// One filtered sample of a resident page. The gradients are the face-uv derivatives scaled to this page's image,
// taken before any per-fragment branch, so the footprint is the true one wherever the call sits.
vec4 EsSampleEntry(EsVtContext c, uint entry, int tableLevel, ivec2 page, vec2 local)
{
    vec3 coord = EsPoolCoord(entry, tableLevel, page, local);
    float k = exp2(float(EsEntryLevel(entry))) * float(ES_PAGE_PAYLOAD); // face uv -> mip-0 texels
    return EsSamplePool(c.poolHandle, coord, c.duvdx * k, c.duvdy * k, c.magnify);
}

// How much of the stock biome detail a contribution drawn from level L removes, per unit of its coverage.
float EsDetailSuppression(EsVtContext c, float level)
{
    return smoothstep(c.detailFade.x, max(c.detailFade.y, c.detailFade.x + 1e-3), level);
}

// One resident entry's sample with the base class composited under it (format.md §4, research 04 §3.3). Detail
// pages (finer than B) keep alpha < 1 wherever only the base has data: the footprint feathers, outside the aerial
// footprint and the open-sea cut. There the base (finest resident ancestor at or below B) goes under the detail
// sample, straight-alpha "over" per texel. suppress is the biome-detail suppression per contribution:
// fine.a * K(Le) + base.a * (1 - fine.a) * K(Lb), so 30 m texels keep the stock detail like a plain L10 page does.
vec4 EsSampleComposited(EsVtContext c, uint entry, int tableLevel, ivec2 page, vec2 local, out float suppress)
{
    vec4 fine = EsSampleEntry(c, entry, tableLevel, page, local);
    float fineLevel = float(EsEntryLevel(entry));
    suppress = fine.a * EsDetailSuppression(c, fineLevel);
    if (c.baseMaxLevel < 0 || EsEntryLevel(entry) <= c.baseMaxLevel || fine.a >= 0.998)
        return fine;

    uint baseEntry;
    ivec2 basePage;
    vec2 baseLocal;
    if (EsTableEntry(c, c.baseMaxLevel, baseEntry, basePage, baseLocal) != ES_ENTRY_VALID)
        return fine;
    vec4 base = EsSampleEntry(c, baseEntry, c.baseMaxLevel, basePage, baseLocal);
    float under = base.a * (1.0 - fine.a);
    float a = fine.a + under;
    vec3 rgb = (fine.rgb * fine.a + base.rgb * under) / max(a, 1e-4);
    suppress += under * EsDetailSuppression(c, float(EsEntryLevel(baseEntry)));
    return vec4(rgb, a);
}

// The level whose texels match the pixel footprint, with the same anisotropy EsSamplePool spreads: the minor axis
// decides, unless the footprint is more than ES_MAX_ANISO_TAPS:1, then major / taps does. A texel at level L spans
// 1 / (240 * 2^L) of the face.
float EsWantedLevel(EsVtContext c)
{
    float lx = length(c.duvdx), ly = length(c.duvdy);
    float footprint = max(max(min(lx, ly), max(lx, ly) / float(ES_MAX_ANISO_TAPS)), 1e-30);
    return -log2(footprint * float(ES_PAGE_PAYLOAD));
}

// How many levels one pixel may blend, and how far into a page (in pages) it gives way to a missing neighbour.
#define ES_LOD_ROUNDS  5
#define ES_LOD_FEATHER 0.45

// 0..1: how much of itself a page at this level has at a cell: its fade if it is there, 0 if not.
float EsPagePresence(EsVtContext c, int level, ivec2 page)
{
    int last = (1 << level) - 1;
    if (page.x < 0 || page.y < 0 || page.x > last || page.y > last)
        return 1.0; // the next cube face: its pages are not looked up, and its gutter matches
    int table;
    if (level <= ES_WHOLE_FACE_MAX_LEVEL)
        table = ES_WHOLE_FACE_TABLE_BASE + (level - ES_TABLE_MIN_LEVEL) * 6 + c.face;
    else
    {
        table = (level - ES_TABLE_MIN_LEVEL) * ES_TABLE_FACE_SLOTS + c.slot;
        ivec2 rel = page - ivec2(EsSlot(ES_SLOT_CLIP_ORIGINS + table).xy);
        if (any(lessThan(rel, ivec2(0))) || any(greaterThanEqual(rel, ivec2(ES_TABLE_SIZE))))
            return 0.0;
    }
    uint entry = texelFetch(usampler2DArray(esUintTextureArrays[c.tableHandle], pointSampler), ivec3(page & ivec2(ES_TABLE_SIZE - 1), table), 0).r;
    return (entry >> 31) != 0u && EsEntryLevel(entry) == level ? EsEntryFade(entry) : 0.0;
}

// 1 inside a page, falling to 0 at the sides and corners where the neighbour at the same level is missing. The same on
// both sides of an edge between two pages that are there, and it moves smoothly as a neighbour fades in.
float EsPageFeather(EsVtContext c, int level, ivec2 page, vec2 local)
{
    vec2 far = step(0.5, local);
    ivec2 toward = ivec2(far) * 2 - 1;
    vec2 near = 1.0 - smoothstep(0.0, ES_LOD_FEATHER, mix(local, 1.0 - local, far));
    float x = (1.0 - EsPagePresence(c, level, page + ivec2(toward.x, 0))) * near.x;
    float y = (1.0 - EsPagePresence(c, level, page + ivec2(0, toward.y))) * near.y;
    float xy = (1.0 - EsPagePresence(c, level, page + toward)) * near.x * near.y;
    return 1.0 - max(max(x, y), xy);
}

// The launch site's own ground, north up (tools/buildings/sitegen). Where its coverage ends the streamed imagery, the water and the
// plants of the rest of the map take over.
void EsFacility(inout EsVtSample s, vec3 delta, vec2 uv, vec2 dx, vec2 dy, vec4 handles, vec3 gain, float visible)
{
    if (handles.y < 0.0 || handles.w <= 0.0)
        return;
    float size = EsSlot(ES_SLOT_SITE_UP_HI).w;
    vec3 siteUp = EsSlot(ES_SLOT_SITE_UP_HI).xyz, siteEast = EsSlot(ES_SLOT_SITE_EAST).xyz, siteNorth = EsSlot(ES_SLOT_SITE_NORTH).xyz;
    float footprint = max(length(dx),length(dy))*size;
    float edge = 0.5 - max(abs(uv.x-.5),abs(uv.y-.5));
    float weight = smoothstep(.004,.035,edge) * (1.0-smoothstep(3.0,12.0,footprint))
                   * handles.w * visible;
    if (weight <= 0.0 || dot(delta,delta)*6371000.0*6371000.0 > 4.0*size*size)
        return;
    int id = int(handles.y+.5);
    vec4 relief = textureGrad(sampler2DArray(globalTextureArrays[id],linearRepeatSampler),vec3(uv,1),dx,dy);
    weight *= relief.a;
    if (weight <= 0.0)
        return;
    // One bounded visual parallax step. Physics, depth and the terrain mesh are unchanged.
    vec3 eye = normalize((uboPlanet.cce2CcfMatrix * vec4(-inWorldPosition.xyz,0)).xyz);
    float height = (relief.b*255.0-128.0)*(.05/128.0);
    vec2 offset = vec2(dot(eye,siteEast),-dot(eye,siteNorth))*height/max(.25,dot(eye,siteUp));
    vec4 surface = textureGrad(sampler2DArray(globalTextureArrays[id],linearRepeatSampler),
                              vec3(uv+offset/size,0),dx,dy);
    vec3 albedo = mix(surface.rgb/12.92,pow((surface.rgb+.055)/1.055,vec3(2.4)),
                      greaterThan(surface.rgb,vec3(.04045)));
    s.color.rgb = mix(s.color.rgb,albedo*gain,weight);
    s.color.a = max(s.color.a,weight);
    s.detailKeep *= 1.0-weight;
    s.materialKeep *= 1.0-weight;
    s.site = vec4((relief.rg*255.0-128.0)/127.5, surface.a, weight);
}

EsVtSample EsSampleVirtualTexture(vec3 stockColor, vec3 sphereTextureNormal)
{
    EsVtSample s = EsNoVt();
    EsView v = EsLoadView(inCelestialPosition);
    // Uniform for the whole draw: the block says whether this viewport has imagery on this body.
    if (!v.isActive || (v.flags & ES_FLAG_VT_ENABLED) == 0u)
        return s;

    vec4 handles = EsSlot(ES_SLOT_VT_HANDLES);
    vec4 params = EsSlot(ES_SLOT_VT_PARAMS);
    vec4 blend = EsSlot(ES_SLOT_VT_BLEND);
    vec4 faces = EsSlot(ES_SLOT_VT_FACES);
    vec4 blend2 = EsSlot(ES_SLOT_VT_BLEND2);
    if (handles.x < 0.0 || handles.z < 0.0)
        return s;

    // Uniform so far; the derivatives inside are taken before any per-fragment branch.
    EsFaceCoord fc = EsFragmentFace(v);

    EsVtContext c;
    c.poolHandle = int(handles.x + 0.5);
    c.tableHandle = int(handles.z + 0.5);
    c.minLevel = int(params.x + 0.5);
    c.maxLevel = min(int(params.y + 0.5), fc.maxLevel);
    c.face = fc.face;
    // Face slots hold small integers or -1; compare as rounded ints so -1 never matches face 0.
    ivec3 slotFaces = ivec3(floor(faces.xyz + 0.5));
    c.slot = slotFaces.x == fc.face ? 0 : (slotFaces.y == fc.face ? 1 : (slotFaces.z == fc.face ? 2 : -1));
    c.anchorUvHi = fc.uvHi;
    c.anchorUvLo = fc.uvLo;
    c.baseMaxLevel = blend2.x < 0.0 ? -1 : int(blend2.x + 0.5);
    c.magnify = clamp(blend2.y, 0.0, 1.0);
    c.detailFade = blend.xy;
    c.uvDelta = fc.uvDelta;
    c.duvdx = fc.duvdx;
    c.duvdy = fc.duvdy;

    // Derivatives must precede any divergent table lookup.
    vec3 siteDelta = vec3(0.0);
    vec2 siteUv = vec2(0.0), siteDx = vec2(0.0), siteDy = vec2(0.0);
    if (handles.y >= 0.0)
    {
        // The high/low anchor subtraction preserves sub-metre offsets.
        vec4 upHi = EsSlot(ES_SLOT_SITE_UP_HI), upLo = EsSlot(ES_SLOT_SITE_UP_LO);
        vec4 east = EsSlot(ES_SLOT_SITE_EAST);
        siteDelta = (v.anchorDirHi - upHi.xyz)
            + (EsSlot(ES_SLOT_ANCHOR_DIR_LO).xyz - upLo.xyz)
            + EsAnchoredDelta(v, inWorldPosition.xyz);
        vec2 en = vec2(dot(siteDelta,east.xyz),dot(siteDelta,EsSlot(ES_SLOT_SITE_NORTH).xyz))*6371000.0;
        siteUv = vec2(en.x-upLo.w,east.w-en.y)/upHi.w;
        siteDx = dFdx(siteUv);
        siteDy = dFdy(siteUv);
    }
    float wanted = EsWantedLevel(c) + params.z;
    s.wantedLevel = wanted;
    s.evaluated = true;

    // Finest table level that covers this fragment. Coarser windows cover twice the area each, so this walks
    // at most a few levels; an invalid entry means no ancestor is resident at all, which no coarser level fixes.
    int level = clamp(int(ceil(wanted)), c.minLevel, c.maxLevel);
    uint entry = 0u;
    ivec2 page;
    vec2 local;
    int found = ES_ENTRY_OUTSIDE;
    for (; level >= c.minLevel; level--)
    {
        found = EsTableEntry(c, level, entry, page, local);
        if (found != ES_ENTRY_OUTSIDE)
            break;
    }
    // Site plates have their own albedo and coverage, even before the first world page arrives.
    if (found != ES_ENTRY_VALID)
    {
        if (handles.y >= 0.0)
        {
            s.color.rgb = stockColor;
            EsFacility(s,siteDelta,siteUv,siteDx,siteDy,handles,vec3(blend.w),clamp(faces.w,0.0,1.0));
        }
        return s;
    }

    // One picture out of many pages: from the finest page down, each gives way to the next coarser one where it is still
    // fading in, towards a side where its neighbour is missing, and just after it became the level the pixel asks for.
    // So a page's edge is never a line on the ground. Nearly every pixel is done after the first or second round.
    vec4 color = vec4(0.0);
    float suppress = 0.0, sampledLevel = 0.0, left = 1.0, alphaSum = 0.0;
    float onset = smoothstep(0.0, 0.5, wanted - float(level) + 1.0);
    for (int round = 0; round < ES_LOD_ROUNDS; round++)
    {
        int own = EsEntryLevel(entry);
        bool isLast = round == ES_LOD_ROUNDS - 1 || own <= c.minLevel;
        float share = EsEntryFade(entry);
        if (own < level && EsTableEntry(c, own, entry, page, local) != ES_ENTRY_VALID)
            break;
        if (own > c.minLevel)
            share *= EsPageFeather(c, own, page, local);
        if (round == 0 && own == level && level > c.minLevel && wanted > float(level) - 1.0)
            share *= onset;
        uint under = 0u;
        ivec2 underPage = ivec2(0);
        vec2 underLocal = vec2(0.0);
        bool hasUnder = !isLast && share < 0.995 && EsTableEntry(c, own - 1, under, underPage, underLocal) == ES_ENTRY_VALID;
        // The last one fills what is left; with nothing under it, a new page still fades in over the stock map.
        float part = hasUnder ? left * share : left * EsEntryFade(entry);
        if (part > 0.0)
        {
            float pageSuppress;
            vec4 texel = EsSampleComposited(c, entry, own, page, local, pageSuppress);
            color += vec4(texel.rgb * texel.a, texel.a) * part;
            suppress += pageSuppress * part;
            sampledLevel += float(own) * part;
            alphaSum += part;
        }
        if (!hasUnder)
            break;
        left *= 1.0 - share;
        if (left < 0.005)
            break;
        entry = under;
        page = underPage;
        local = underLocal;
        level = own - 1;
    }
    if (alphaSum <= 0.0)
    {
        if (handles.y >= 0.0)
        {
            s.color.rgb = stockColor;
            EsFacility(s,siteDelta,siteUv,siteDx,siteDy,handles,vec3(blend.w),clamp(faces.w,0.0,1.0));
        }
        return s;
    }
    sampledLevel /= alphaSum;
    color.rgb /= max(color.a, 1e-4);

    // Optional live colour match (A/B for the baked stock gain field): per channel, pull the imagery towards the
    // stock colour map at matched coarse scales: stock at mip M (slot 14.w, 2 = about 12 km texels) against the L5
    // table (a whole face) at pool mip 3 (about 13 km texels).
    vec3 gain = vec3(blend.w);
    if (blend.z > 0.0)
    {
        uint coarseEntry;
        ivec2 coarsePage;
        vec2 coarseLocal;
        if (EsTableEntry(c, ES_TABLE_MIN_LEVEL, coarseEntry, coarsePage, coarseLocal) == ES_ENTRY_VALID)
        {
            vec3 coord = EsPoolCoord(coarseEntry, ES_TABLE_MIN_LEVEL, coarsePage, coarseLocal);
            vec4 coarse = EsPoolTap(c.poolHandle, coord.xy * float(ES_PAGE_SIZE), coord.z, float(ES_POOL_MAX_LOD));
            vec3 stockCoarse = textureLod(samplerCube(globalTextureCubes[uboPlanet.colorMapId], linearRepeatSampler),
                                          sphereTextureNormal, max(blend2.w, 0.0)).rgb;
            vec3 ratio = clamp(stockCoarse / max(coarse.rgb, vec3(1e-4)), vec3(0.5), vec3(2.0));
            gain *= mix(vec3(1.0), ratio, blend.z * coarse.a);
        }
    }

    // Far from the camera the coarsest pages are minified past their mips and would alias; fade out there.
    float distanceFade = smoothstep(float(c.minLevel) - 4.0, float(c.minLevel) - 2.0, wanted);
    float visible = distanceFade * clamp(faces.w, 0.0, 1.0);
    s.color = vec4(color.rgb * gain, color.a * visible);
    s.level = sampledLevel;
    s.detailKeep = 1.0 - clamp(suppress, 0.0, 1.0) * visible;
    // Imagery water drops the stock biome detail at every level (review step2-gap-water): under the coarse levels
    // the stock detail is kept for land, but over lakes and the sea the Beach/Desert materials replace the colour
    // with sand and dunes, which is what made on-demand water brown in game.
    s.detailKeep = min(s.detailKeep, 1.0 - EsWaterLike(s.color.rgb) * s.color.a);
    s.materialKeep = mix(1.0, s.detailKeep, clamp(blend2.z, 0.0, 1.0));
    EsFacility(s,siteDelta,siteUv,siteDx,siteDy,handles,gain,visible);
    return s;
}

#define ES_SUPPRESS_DETAIL(detail, absolute, base, vt) \
    detail = mix(base, detail, vt.detailKeep); \
    absolute = mix(base, absolute, vt.detailKeep)

// Hook: after detailWorldNormal. Under imagery the biome normal maps (sand ripples, rock) would light the
// photographed ground with a texture that is not there; keep the mesh (terrain relief) normal instead.
vec3 EsSuppressNormal(vec3 detailWorldNormal, vec3 meshTextureNormal, EsVtSample vt)
{
    if (vt.materialKeep >= 0.999)
        return detailWorldNormal;
    vec3 meshWorld = normalize(meshTextureNormal * mat3(pushConsts.textureMatrix));
    vec3 base = normalize(mix(meshWorld, detailWorldNormal, vt.materialKeep));
    if (vt.site.w <= 0.0) return base;
    vec3 slope = (EsSlot(ES_SLOT_SITE_EAST).xyz*vt.site.x + EsSlot(ES_SLOT_SITE_NORTH).xyz*vt.site.y) * mat3(uboPlanet.cce2CcfMatrix);
    return normalize(base + vt.site.w*slope);
}

// Hook: after the material ao blend. The biome roughness / metal / AO go to the stock far-field defaults
// (0.95, 0.04, 1.0) under imagery: the photo already carries its own shading.
void EsSuppressMaterial(inout float roughness, inout float metallic, inout float ao, EsVtSample vt)
{
    roughness = mix(0.95, roughness, vt.materialKeep);
    metallic = mix(0.04, metallic, vt.materialKeep);
    ao = mix(1.0, ao, vt.materialKeep);
    roughness = mix(roughness, vt.site.z, vt.site.w);
    metallic *= 1.0-vt.site.w;
}

// ---- Night lights (design 11 section 5) ----

#define ES_NIGHT_MIN_LEVEL 2        // NightWindow.cs: levels 2..7 of NASA's 0.5625 / 2^z degree map, 2048 px windows of
#define ES_NIGHT_SIZE      2048.0   // 512 px tiles that stay at tile mod 4 in the image
#define ES_NIGHT_TILE      512.0

// A cubic B-spline over 4 x 4 pixels in four looks: straight lines between pixels would show each one as a block.
float EsNightSmooth(int handle, vec2 image, float layer)
{
    vec2 at = image * ES_NIGHT_SIZE - 0.5, t = fract(at), whole = at - t, s = 1.0 - t;
    vec2 w0 = s * s * s / 6.0, w1 = (3.0 * t * t * t - 6.0 * t * t + 4.0) / 6.0, w3 = t * t * t / 6.0, w2 = 1.0 - w0 - w1 - w3;
    vec2 g0 = w0 + w1, g1 = w2 + w3;
    vec4 x = vec4(whole - 0.5 + w1 / g0, whole + 1.5 + w3 / g1) / ES_NIGHT_SIZE; // xy the lower pair, zw the upper
#define ES_NIGHT_LOOK(p) textureLod(sampler2DArray(globalTextureArrays[handle], linearRepeatSampler), vec3(p, layer), 0.0).r
    return g0.y * (g0.x * ES_NIGHT_LOOK(x.xy) + g1.x * ES_NIGHT_LOOK(x.zy)) + g1.y * (g0.x * ES_NIGHT_LOOK(x.xw) + g1.x * ES_NIGHT_LOOK(x.zw));
#undef ES_NIGHT_LOOK
}

// NASA's brightness (0..1 as drawn) at an angle from the camera's nadir, at a fractional map level. Finest level
// first; what a window does not reach, or has not loaded, the next coarser one gives.
float EsNightMap(int handle, vec2 angle, float wanted)
{
    float fine = clamp(wanted, float(ES_NIGHT_MIN_LEVEL), float(ES_NIGHT_MIN_LEVEL + ES_NIGHT_LEVEL_COUNT - 1));
    int first = int(ceil(fine));
    float value = 0.0, left = 1.0;
    for (int level = first; level >= ES_NIGHT_MIN_LEVEL && left > 0.01; level--)
    {
        vec4 window = EsSlot(ES_SLOT_NIGHT_LEVELS + level - ES_NIGHT_MIN_LEVEL);
        if (window.w <= 0.0)
            continue;
        vec2 p = window.xy + angle * (640.0 * exp2(float(level)) / 6.28318530718);
        vec2 edge = min(p, vec2(ES_NIGHT_SIZE) - p);
        float weight = window.w * smoothstep(2.0, 64.0, min(edge.x, edge.y));
        if (level == first)
            weight *= 1.0 - (float(first) - fine);
        if (weight <= 0.0)
            continue;
        int corner = int(window.z + 0.5);
        vec2 image = (p + vec2(float(corner & 3), float(corner >> 2)) * ES_NIGHT_TILE) / ES_NIGHT_SIZE; // the sampler repeats
        value += left * weight * EsNightSmooth(handle, image, float(level - ES_NIGHT_MIN_LEVEL));
        left *= 1.0 - weight;
    }
    return value;
}

// Smooth noise over whole numbers, 0..1: districts with other lamps. Integer cells, so it holds still as windows move.
float EsDistrict(ivec2 texel, vec2 part)
{
    vec2 at = vec2(texel & 127) + part;
    ivec2 cell = texel >> 7;
    vec2 t = smoothstep(0.0, 1.0, at / 128.0);
    vec4 corner;
    for (int i = 0; i < 4; i++)
    {
        uvec2 c = uvec2(cell + ivec2(i & 1, i >> 1));
        uint h = (c.x * 0x9E3779B1u) ^ (c.y * 0x85EBCA77u);
        h = (h ^ (h >> 15)) * 0xC2B2AE3Du;
        corner[i] = float((h ^ (h >> 13)) >> 8) / 16777216.0;
    }
    return mix(mix(corner.x, corner.y, t.x), mix(corner.z, corner.w, t.x), t.y);
}

// The two windows of lamps have the same form: a square of pages on one face, R the light, G its mean around (square roots).
vec2 EsLampPlace(EsFaceCoord fc, int slot)
{
    vec4 origin = EsSlot(slot + 1);
    float scale = float(ES_PAGE_PAYLOAD) * exp2(origin.z);
    return (fc.uvHi * scale - origin.xy) + (fc.uvLo + fc.uvDelta) * scale;
}

vec4 EsLampStep(vec2 p)
{
    return clamp(vec4(dFdx(p), dFdy(p)), -32.0, 32.0); // texels a pixel
}

// Nothing without a window here; a long fade at its edge.
float EsLampWeight(int slot, int face, vec2 p)
{
    vec4 window = EsSlot(slot);
    if (window.x < 0.0 || int(window.y + 0.5) != face)
        return 0.0;
    vec2 edge = min(p, vec2(window.z) - p);
    return window.w * smoothstep(1.0, 400.0, min(edge.x, edge.y));
}

// How much of the light of its surroundings falls here: 1 on average, "dark" between the lamps.
float EsLampShape(int slot, vec2 p, vec4 stepXY, float most, float contrast, float dark)
{
    vec4 window = EsSlot(slot);
    // The window has no smaller versions of itself: four looks across the pixel keep far streets from sparkling.
    vec2 lamps = vec2(0.0);
    for (int i = 0; i < 4; i++)
    {
        vec2 at = p + stepXY.xy * (float(i) * 0.25 - 0.375) + stepXY.zw * (float((i * 2 + i / 2) & 3) * 0.25 - 0.375);
        vec2 l = textureLod(sampler2D(globalTextures[int(window.x + 0.5)], linearRepeatSampler), at / window.z, 0.0).rg;
        lamps += 0.25 * l * l;
    }
    float known = smoothstep(0.0, 0.0009, lamps.y); // StreetLightLayer.Here squared: a page with no lamps has that much
    float here = min(lamps.x / max(lamps.y, 0.00098), most);
    return mix(1.0, dark + (1.0 - dark) * pow(here, contrast), known);
}

// Hook: after finalColor. Light given off by the ground at night. Air, cloud and bloom are the game's, later.
vec3 EsNightLights(vec3 directionToSun, vec3 albedo)
{
    EsView v = EsLoadView(inCelestialPosition);
    // Uniform for the whole draw: the mod sets the flag only while there is dark ground in view.
    if (!v.isActive || (v.flags & ES_FLAG_NIGHT_ENABLED) == 0u)
        return vec3(0.0);
    vec4 head = EsSlot(ES_SLOT_NIGHT);
    EsFaceCoord fc = EsFragmentFace(v);
    vec3 delta = EsAnchoredDelta(v, inWorldPosition.xyz);
    float footprint = sqrt(max(length(dFdx(delta)) * length(dFdy(delta)), 1e-18)); // radians a pixel

    // Lamps come on from 3 degrees of sun to 6 below.
    vec3 up = normalize(inWorldPosition.xyz - inCelestialPosition);
    float night = 1.0 - smoothstep(-0.10, 0.05, dot(up, directionToSun));
    if (night <= 0.0)
        return vec3(0.0);

    vec3 dir = v.anchorDirHi + delta;
    vec2 angle = vec2(atan(dir.y, dir.x) - head.z, head.w - atan(dir.z, length(dir.xy)));
    angle.x -= 6.28318530718 * round(angle.x / 6.28318530718);
    float drawn = EsNightMap(int(head.x + 0.5), angle, -log2(footprint * 640.0 / 6.28318530718));
    float pixel = log2(max(footprint / max(v.invAnchorRadius, 1e-12), 1e-3)); // metres a pixel, in doublings

    // NASA's map has one value every 500 m and is full over a whole city. The way down gives that light a shape, with darker
    // darks the lower the camera: whole countries from orbit, the towns from some 150 km (TownLightLayer.cs), the streets from some 20 km
    // (StreetLightLayer.cs), both on ground that shows its own light and dark. Where there is no page (yet), the light stays
    // as spread out as NASA has it: no edges.
    float light = pow(drawn, mix(2.8, 2.2, smoothstep(5.0, 8.0, pixel)));
    float pale = clamp(pow(max(dot(albedo, vec3(0.2126, 0.7152, 0.0722)), 0.0) / 0.17, 1.6), 0.12, 2.0);
    light *= mix(pale, 1.0, smoothstep(5.0, 8.0, pixel));
    vec2 regionAt = EsLampPlace(fc, ES_SLOT_NIGHT_REGION), townAt = EsLampPlace(fc, ES_SLOT_NIGHT_TOWN), streetAt = EsLampPlace(fc, ES_SLOT_NIGHT_STREET);
    vec4 regionStep = EsLampStep(regionAt), townStep = EsLampStep(townAt), streetStep = EsLampStep(streetAt); // derivatives: before any branch
    float shape = 1.0;
    float region = EsLampWeight(ES_SLOT_NIGHT_REGION, fc.face, regionAt) * (1.0 - smoothstep(8.5, 10.5, pixel));
    if (region > 0.0)
        shape = mix(shape, EsLampShape(ES_SLOT_NIGHT_REGION, regionAt, regionStep, 4.0, 1.1, 0.10), region);
    float towns = EsLampWeight(ES_SLOT_NIGHT_TOWN, fc.face, townAt) * (1.0 - smoothstep(6.5, 8.5, pixel));
    if (towns > 0.0)
        shape = mix(shape, EsLampShape(ES_SLOT_NIGHT_TOWN, townAt, townStep, 4.0, 1.25, 0.14), towns);
    float streets = EsLampWeight(ES_SLOT_NIGHT_STREET, fc.face, streetAt) * (1.0 - smoothstep(2.0, 5.5, pixel));
    if (streets > 0.0)
        shape = mix(shape, EsLampShape(ES_SLOT_NIGHT_STREET, streetAt, streetStep, 12.0, 1.2, 0.04), streets);
    light *= shape;

    // Sodium and white lamps by district, not by lamp.
    float warm = 1.0 - drawn;
    if (streets > 0.0)
    {
        vec2 whole = floor(streetAt);
        float district = EsDistrict(ivec2(EsSlot(ES_SLOT_NIGHT_STREET_ORIGIN).xy + 0.5) + ivec2(whole), streetAt - whole);
        warm = mix(warm, smoothstep(0.35, 0.65, district), 0.6 * streets);
    }
    vec3 tint = mix(vec3(1.0, 0.60, 0.28), vec3(1.0, 0.78, 0.54), 1.0 - warm); // sodium outskirts, whiter centres
    return tint * (min(light * head.y, 3.0) * night * global.camera.pbrExposure);
}

#else

vec3 EsNightLights(vec3 directionToSun, vec3 albedo)
{
    return vec3(0.0);
}

EsVtSample EsSampleVirtualTexture(vec3 stockColor, vec3 sphereTextureNormal)
{
    return EsNoVt();
}

#define ES_SUPPRESS_DETAIL(detail, absolute, base, vt)

vec3 EsSuppressNormal(vec3 detailWorldNormal, vec3 meshTextureNormal, EsVtSample vt)
{
    return detailWorldNormal;
}

void EsSuppressMaterial(inout float roughness, inout float metallic, inout float ao, EsVtSample vt)
{
}

#endif // ES_VT

// Hook: after the vertex-colour blend. Imagery replaces the stock base colour where it has coverage.
vec3 EsApplyVirtualTexture(vec3 colorMap, EsVtSample vt)
{
#if ES_VT
    return mix(colorMap, vt.color.rgb, vt.color.a);
#else
    return colorMap;
#endif
}

#if ES_DEBUG_OVERLAYS

// Box-filtered square wave: +1 on even cells, -1 on odd ones, averaged over a footprint w cells wide.
// The running integral of the wave is a triangle wave, so the average is a difference of two triangles.
float EsFilteredSquare(float x, float w)
{
    w = max(w, 1e-4);
    float a = x - 0.5 * w;
    float b = x + 0.5 * w;
    float ia = 1.0 - abs(1.0 - mod(a, 2.0));
    float ib = 1.0 - abs(1.0 - mod(b, 2.0));
    return (ib - ia) / w;
}

// One anchored checker scale. Returns (checker 0..1, cells per pixel).
vec2 EsCheckerScale(int slot, vec2 uvDelta)
{
    vec4 phase = EsSlot(slot);
    uint parity = uint(phase.z + 0.5);
    // The anchor's integer cell only matters through its parity, so everything here stays small.
    vec2 x = phase.xy + vec2(float(parity & 1u), float((parity >> 1) & 1u)) + uvDelta * phase.w;
    vec2 w = fwidth(x);
    float c = EsFilteredSquare(x.x, w.x) * EsFilteredSquare(x.y, w.y);
    return vec2(0.5 + 0.5 * c, max(w.x, w.y));
}

// The finest checker that still has a few pixels per cell, tinted by scale: 1 m red, 10 m green, 100 m blue.
vec4 EsCheckerOverlay(vec2 uvDelta)
{
    vec2 c0 = EsCheckerScale(ES_SLOT_CHECKER_0, uvDelta);
    vec2 c1 = EsCheckerScale(ES_SLOT_CHECKER_1, uvDelta);
    vec2 c2 = EsCheckerScale(ES_SLOT_CHECKER_2, uvDelta);

    const vec3 dark = vec3(0.04);
    vec3 col0 = mix(dark, vec3(0.85, 0.25, 0.20), c0.x);
    vec3 col1 = mix(dark, vec3(0.25, 0.80, 0.25), c1.x);
    vec3 col2 = mix(dark, vec3(0.25, 0.40, 0.90), c2.x);

    // Visibility per scale: full below ~1/8 cell per pixel, gone by ~1/3.
    float v0 = 1.0 - smoothstep(0.12, 0.33, c0.y);
    float v1 = 1.0 - smoothstep(0.12, 0.33, c1.y);
    float v2 = 1.0 - smoothstep(0.12, 0.33, c2.y);

    vec3 col = mix(mix(col2, col1, v1), col0, v0);
    return vec4(col, v2);
}

// Face tint (of the fragment's own face) plus the page grid at the level whose pages are ~64 px on screen. Grid
// lines run straight across face edges where the addressing is right; the tint changes at the edge.
vec4 EsFaceUvOverlay(EsFaceCoord fc)
{
    int f = fc.face;
    vec3 tint = vec3(f == 0 || f == 1, f == 2 || f == 3, f == 4 || f == 5) * ((f & 1) == 0 ? 0.8 : 0.45);

    float uvPerPixel = max(max(length(vec2(fc.duvdx.x, fc.duvdy.x)), length(vec2(fc.duvdx.y, fc.duvdy.y))), 1e-12);
    float level = clamp(floor(log2(1.0 / (64.0 * uvPerPixel))), 0.0, fc.anchored ? 24.0 : float(ES_ABS_MAX_LEVEL));
    float scale = exp2(level);

    // uvHi * 2^L is exact, so the page fraction keeps the anchor's precision.
    vec2 scaledHi = fc.uvHi * scale;
    vec2 page = (scaledHi - floor(scaledHi)) + (fc.uvLo + fc.uvDelta) * scale;
    vec2 pagePerPixel = max(vec2(length(vec2(fc.duvdx.x, fc.duvdy.x)), length(vec2(fc.duvdx.y, fc.duvdy.y))) * scale, vec2(1e-6));
    vec2 pixelsFromEdge = min(fract(page), 1.0 - fract(page)) / pagePerPixel;
    float line = 1.0 - smoothstep(0.75, 1.5, min(pixelsFromEdge.x, pixelsFromEdge.y));

    vec2 uv = fc.uvHi + (fc.uvLo + fc.uvDelta);
    vec3 col = mix(tint * 0.5 + 0.25 * vec3(uv, 0.0), vec3(1.0, 0.9, 0.1), line);
    return vec4(col, 1.0);
}

// Blue (coarse) through green and yellow to red (fine), t in 0..1.
vec3 EsHeat(float t)
{
    t = clamp(t, 0.0, 1.0);
    return clamp(vec3(1.5 - abs(4.0 * t - 3.0), 1.5 - abs(4.0 * t - 2.0), 1.5 - abs(4.0 * t - 1.0)), 0.0, 1.0);
}

// Level heat: hue by the level actually sampled (L5 blue .. L18 red), shaded by the imagery's luminance so the
// ground stays readable. Grey where the VT ran but had nothing; no overlay where it did not run.
vec4 EsLevelOverlay(EsVtSample vt)
{
    if (!vt.evaluated)
        return vec4(0.0);
    if (vt.level < 0.0)
        return vec4(vec3(0.3), 1.0);
    vec3 heat = EsHeat((vt.level - float(ES_TABLE_MIN_LEVEL)) / 13.0);
    return vec4(heat * (0.35 + 0.65 * sqrt(EsLuma(vt.color.rgb))), 1.0);
}

// Residency: green where the level the pixel wants is resident, yellow one or two levels short, red three or
// more short, dark blue where no page covers the fragment (stock shows).
vec4 EsResidencyOverlay(EsVtSample vt)
{
    if (!vt.evaluated)
        return vec4(0.0);
    if (vt.level < 0.0)
        return vec4(0.05, 0.08, 0.35, 1.0);
    float wanted = clamp(ceil(vt.wantedLevel), float(ES_TABLE_MIN_LEVEL), 18.0);
    float shortBy = max(wanted - vt.level, 0.0);
    vec3 col = shortBy < 0.5 ? vec3(0.15, 0.8, 0.2) : (shortBy < 2.5 ? vec3(0.95, 0.8, 0.1) : vec3(0.9, 0.15, 0.1));
    return vec4(col, 1.0);
}

#endif // ES_DEBUG_OVERLAYS

// Hook: after "vec3 surfaceColor = blendedDiffuse.xyz;". surfaceColor is albedo divided by the mean diffuse
// luminosity, so overlay colours (absolute albedo) are divided the same way before mixing.
vec3 EsSurfaceHook(vec3 surfaceColor, float averageLuminosity, EsVtSample vt)
{
#if ES_DEBUG_OVERLAYS
    EsView v = EsLoadView(inCelestialPosition);
    if (!v.isActive || v.debugMode == ES_DEBUG_OFF)
        return surfaceColor;

    vec4 overlay;
    float mask = 1.0;
    if (v.debugMode == ES_DEBUG_LEVEL_HEAT)
        overlay = EsLevelOverlay(vt);
    else if (v.debugMode == ES_DEBUG_RESIDENCY)
        overlay = EsResidencyOverlay(vt);
    else if (v.debugMode == ES_DEBUG_CHECKER)
    {
        bool inFront;
        vec2 uvDelta = EsAnchoredUvDelta(v, inFront);
        overlay = EsCheckerOverlay(uvDelta);
        mask = inFront ? 1.0 : 0.0;
    }
    else
    {
        overlay = EsFaceUvOverlay(EsFragmentFace(v));
    }
    float opacity = clamp(EsSlot(ES_SLOT_DEBUG).x, 0.0, 1.0) * mask;
    return mix(surfaceColor, overlay.rgb / max(averageLuminosity, 1e-4), overlay.a * opacity);
#else
    return surfaceColor;
#endif
}
