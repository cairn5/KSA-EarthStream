// EarthStream additions to Core Planet.frag.
//
// The mod splices this file into Planet.frag just before main() (after the RingShadows include), so everything
// from Planet.glsl (uboPlanet, UVOffsetsBuffer, PrecisionFuncs, the planet samplers) and TextureSet.glsl (the
// bindless arrays) is already declared. The splicer prepends "#define ES_DEBUG_OVERLAYS 0|1" and
// "#define ES_VT 0|1"; with both 0 every hook compiles down to identity (the passthrough variant).
//
// Hooks in main(), in order (see src/EarthStream/Shader/PlanetFragPatch.cs):
//   after the Earth_Diffuse sample      EsVtSample esVt = EsSampleVirtualTexture(colorMap);
//   after the vertex-colour blend       colorMap = EsApplyVirtualTexture(colorMap, esVt);
//   after each material's absoluteColor ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt);
//   after surfaceColor                  surfaceColor = EsSurfaceHook(surfaceColor, averageLuminosity, esVt);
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
#define ES_SLOT_VT_HANDLES      10  // bindless handles: x albedo pool, y reserved pool, z indirection tables, w night pool (ES_NO_HANDLE = none)
#define ES_SLOT_VT_PARAMS       11  // x coarsest table level, y finest table level, z level bias, w table size (pages)
#define ES_SLOT_VT_BLEND        12  // x/y levels over which biome detail fades out, z luminance match strength, w colour gain
#define ES_SLOT_VT_FACES        13  // xyz face of clip face slot 0/1/2 (-1 = unused), w overall imagery opacity
#define ES_SLOT_CLIP_ORIGINS    16  // table t = (level - 5) * 3 + faceSlot: x/y window origin (pages), z 1 = valid, w level
#define ES_CLIP_ORIGIN_COUNT    42

#define ES_MAGIC                0x31305345u   // "ES01" little-endian
#define ES_LAYOUT_VERSION       2u
#define ES_NO_HANDLE            -1.0

#define ES_FLAG_BODY_ACTIVE     1u            // this viewport's nearby body is the EarthStream body
#define ES_FLAG_VT_ENABLED      2u            // the VT slots are valid and this viewport's anchor is on the clip face
#define ES_FLAG_NIGHT_ENABLED   4u            // night lights (M9, not yet used)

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

float EsLuma(vec3 c)
{
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

// What the VT hooks pass down main(): evaluated once, right after the stock Earth_Diffuse sample.
struct EsVtSample
{
    vec4 color;         // linear albedo, and coverage in a (fades and opacity included); a == 0 keeps stock
    float level;        // resident level actually sampled (fade-blended); -1 = no imagery here
    float wantedLevel;  // level the pixel footprint asks for
    float detailKeep;   // how much of the stock biome detail tiling to keep, 1 = all
    bool evaluated;     // the VT ran for this fragment (block active, on the clip face)
};

EsVtSample EsNoVt()
{
    EsVtSample s;
    s.color = vec4(0.0);
    s.level = -1.0;
    s.wantedLevel = -1.0;
    s.detailKeep = 1.0;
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
    vec2 anchorUvHi;
    vec2 anchorUvLo;
    vec2 uvDelta;
    vec2 duvdx;
    vec2 duvdy;
};

#define ES_ENTRY_OUTSIDE 0
#define ES_ENTRY_INVALID 1
#define ES_ENTRY_VALID   2

// Looks up the fragment's page at a table level. On ES_ENTRY_VALID, entry is the raw table entry, page the page
// index at that level and local the position inside it (0..1). The page index and fraction keep the anchor's
// precision: anchorUvHi * 2^L is exact in fp32 (a power-of-two scale), so its integer part splits off without
// loss and only small terms are added to the fraction.
int EsTableEntry(EsVtContext c, int level, out uint entry, out ivec2 page, out vec2 local)
{
    entry = 0u;
    page = ivec2(0);
    local = vec2(0.0);
    if (level < c.minLevel || level > c.maxLevel)
        return ES_ENTRY_OUTSIDE;
    int table = (level - ES_TABLE_MIN_LEVEL) * ES_TABLE_FACE_SLOTS; // face slot 0
    vec4 origin = EsSlot(ES_SLOT_CLIP_ORIGINS + table);
    if (origin.z < 0.5)
        return ES_ENTRY_OUTSIDE;

    float pagesPerFace = exp2(float(level));
    vec2 scaledHi = c.anchorUvHi * pagesPerFace;
    vec2 wholeHi = floor(scaledHi);
    vec2 f = (scaledHi - wholeHi) + (c.anchorUvLo + c.uvDelta) * pagesPerFace;
    vec2 whole = floor(f);
    vec2 pageF = wholeHi + whole;
    local = f - whole;

    // Off the face (the anchor face's extended plane) or outside this level's window: not addressable here.
    if (any(lessThan(pageF, vec2(0.0))) || any(greaterThanEqual(pageF, vec2(pagesPerFace))))
        return ES_ENTRY_OUTSIDE;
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

// One filtered read of a pool layer. coord is EsPoolCoord's (image uv, layer); gx/gy are the screen-space
// derivatives of the image position in mip-0 texels.
vec4 EsSamplePool(int poolHandle, vec3 coord, vec2 gx, vec2 gy)
{
    float lx = length(gx), ly = length(gy);
    vec2 majorAxis = lx >= ly ? gx : gy;
    float majorLen = max(lx, ly);
    float minorLen = min(lx, ly);
    float taps = clamp(ceil(majorLen / max(minorLen, 1e-6)), 1.0, float(ES_MAX_ANISO_TAPS));
    float lod = clamp(log2(max(majorLen / taps, 1e-6)), 0.0, float(ES_POOL_MAX_LOD));
    vec2 centre = coord.xy * float(ES_PAGE_SIZE);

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
    return EsSamplePool(c.poolHandle, coord, c.duvdx * k, c.duvdy * k);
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

EsVtSample EsSampleVirtualTexture(vec3 stockColor)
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
    if (handles.x < 0.0 || handles.z < 0.0 || int(faces.x + 0.5) != v.anchorFace)
        return s;

    EsVtContext c;
    c.poolHandle = int(handles.x + 0.5);
    c.tableHandle = int(handles.z + 0.5);
    c.minLevel = int(params.x + 0.5);
    c.maxLevel = int(params.y + 0.5);
    c.anchorUvHi = v.anchorUvHi;
    c.anchorUvLo = v.anchorUvLo;
    bool inFront;
    c.uvDelta = EsAnchoredUvDelta(v, inFront);
    // Derivatives before any per-fragment branch.
    c.duvdx = dFdx(c.uvDelta);
    c.duvdy = dFdy(c.uvDelta);
    if (!inFront)
        return s;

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
    if (found != ES_ENTRY_VALID)
        return s;

    vec4 color = EsSampleEntry(c, entry, level, page, local);
    float sampledLevel = float(EsEntryLevel(entry));

    // A page still fading in is blended over its resident parent, read from the next coarser table.
    float fade = EsEntryFade(entry);
    if (fade < 1.0)
    {
        uint parentEntry;
        ivec2 parentPage;
        vec2 parentLocal;
        int parentLevel = EsEntryLevel(entry) - 1;
        if (EsTableEntry(c, parentLevel, parentEntry, parentPage, parentLocal) == ES_ENTRY_VALID)
        {
            vec4 parent = EsSampleEntry(c, parentEntry, parentLevel, parentPage, parentLocal);
            color = mix(parent, color, fade);
            sampledLevel = mix(float(EsEntryLevel(parentEntry)), sampledLevel, fade);
        }
        else
        {
            color.a *= fade;
        }
    }

    // Optional colour match at the coverage edge: pull the imagery's coarse luminance towards Earth_Diffuse's.
    // The L6 table (always a whole face) sampled at mip 2 is about the stock texture's own resolution.
    float gain = blend.w;
    if (blend.z > 0.0)
    {
        uint coarseEntry;
        ivec2 coarsePage;
        vec2 coarseLocal;
        if (EsTableEntry(c, 6, coarseEntry, coarsePage, coarseLocal) == ES_ENTRY_VALID)
        {
            vec3 coord = EsPoolCoord(coarseEntry, 6, coarsePage, coarseLocal);
            vec4 coarse = EsPoolTap(c.poolHandle, coord.xy * float(ES_PAGE_SIZE), coord.z, 2.0);
            float ratio = clamp(EsLuma(stockColor) / max(EsLuma(coarse.rgb), 1e-4), 0.5, 2.0);
            gain *= mix(1.0, ratio, blend.z * coarse.a);
        }
    }

    // Far from the camera the coarsest pages are minified past their mips and would alias; fade out there.
    float distanceFade = smoothstep(float(c.minLevel) - 4.0, float(c.minLevel) - 2.0, wanted);
    s.color = vec4(color.rgb * gain, color.a * distanceFade * clamp(faces.w, 0.0, 1.0));
    s.level = sampledLevel;
    s.detailKeep = 1.0 - smoothstep(blend.x, max(blend.y, blend.x + 1e-3), sampledLevel) * s.color.a;
    return s;
}

#define ES_SUPPRESS_DETAIL(detail, absolute, base, vt) \
    detail = mix(base, detail, vt.detailKeep); \
    absolute = mix(base, absolute, vt.detailKeep)

#else

EsVtSample EsSampleVirtualTexture(vec3 stockColor)
{
    return EsNoVt();
}

#define ES_SUPPRESS_DETAIL(detail, absolute, base, vt)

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

// Face tint plus the page grid at the level whose pages are ~64 px on screen.
vec4 EsFaceUvOverlay(EsView v, vec2 uvDelta)
{
    vec3 tint = vec3(v.anchorFace == 0 || v.anchorFace == 1, v.anchorFace == 2 || v.anchorFace == 3,
                     v.anchorFace == 4 || v.anchorFace == 5) * ((v.anchorFace & 1) == 0 ? 0.8 : 0.45);

    float uvPerPixel = max(max(fwidth(uvDelta.x), fwidth(uvDelta.y)), 1e-12);
    float level = clamp(floor(log2(1.0 / (64.0 * uvPerPixel))), 0.0, 24.0);
    float scale = exp2(level);

    // uvHi * 2^L is exact, so the page fraction keeps the anchor's precision.
    vec2 scaledHi = v.anchorUvHi * scale;
    vec2 page = (scaledHi - floor(scaledHi)) + (v.anchorUvLo + uvDelta) * scale;
    vec2 pixelsFromEdge = min(fract(page), 1.0 - fract(page)) / max(fwidth(page), vec2(1e-6));
    float line = 1.0 - smoothstep(0.75, 1.5, min(pixelsFromEdge.x, pixelsFromEdge.y));

    vec2 uv = v.anchorUvHi + (v.anchorUvLo + uvDelta);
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
    else
    {
        bool inFront;
        vec2 uvDelta = EsAnchoredUvDelta(v, inFront);
        overlay = (v.debugMode == ES_DEBUG_CHECKER) ? EsCheckerOverlay(uvDelta) : EsFaceUvOverlay(v, uvDelta);
        mask = inFront ? 1.0 : 0.0;
    }
    float opacity = clamp(EsSlot(ES_SLOT_DEBUG).x, 0.0, 1.0) * mask;
    return mix(surfaceColor, overlay.rgb / max(averageLuminosity, 1e-4), overlay.a * opacity);
#else
    return surfaceColor;
#endif
}
