// EarthStream heights: the body of the EarthStream_Heights decal entry (research 09 §1.6).
//
// src/EarthStream/Shader/HeightPatch.cs splices this file into Core ProceduralModifiers.comp right after
// #include "Modifiers.glsl", wrapped in #if defined (MODIFIER_DECAL), and adds one line before the stock decal
// body:  if (mod.seed == ESH_SEED) return EsHeightApply(mod, commonData, cubemapAnchor, heightGradient, color);
// Only names present in all six Decal variants are used: planetModifierTextures[], planetBiomeSampler, radius,
// CubemapAnchor / CubemapAnchorIsUsable (PrecisionFuncs.glsl) and the ModifierCommonData fields.
//
// The atlas (research 09 §1.4) sits in planetModifierTextures[mod.intParam1]: 12 tiles of 1024 x 1024 RGBA8, tile
// k = L - 5 holds a window of level L, tile 11 row 0 is the header. A zeroed atlas has no magic, so the entry
// stays a decal that adds 0 until the mod writes the header.
//
// KEEP IN SYNC with src/EarthStream.Core/Heights/ClipmapLayout.cs and HeightCodec.cs. tools/ShaderCheck selftest
// compares the ESH_* defines with the C# constants, requires the shared block below to be byte-identical in
// EarthStreamOceanMask.glsl, and replays the shared maths in fp32 on the CPU.

// ---- ESH shared (begin) ----
#define ESH_SEED            0x45534831    // the entry's Seed; its bytes 45 53 48 31 are the header magic
#define ESH_VERSION         1u
#define ESH_ATLAS_WIDTH     4096
#define ESH_ATLAS_HEIGHT    3072
#define ESH_TILE_SIZE       1024
#define ESH_MIN_LEVEL       5
#define ESH_MAX_LEVEL       15
#define ESH_HEADER_TILE     11
#define ESH_PAYLOAD         240           // payload texels across one page
#define ESH_ZERO_CODE       2200000.0
#define ESH_STEP_M          0.005
#define ESH_MAX_COVERAGE    1023.0
#define ESH_FLAG_ARMED      1u
#define ESH_FLAG_DEBUG_TINT 2u
#define ESH_LEVEL_FLAG_VALID 1u
#define ESH_TEXEL_LEVELS    8             // header texel of L5's origin x; each level takes ESH_TEXELS_PER_LEVEL
#define ESH_TEXELS_PER_LEVEL 4
#define ESH_SAG_K_UNIT      0.0005
#define ESH_SAG_CAP_UNIT_M  0.1
#define ESH_OCEAN_D0_UNIT_M 0.01
#define ESH_OCEAN_D1_UNIT_M 0.1
#define ESH_FETCH_MIN       2             // the 2 x 2 footprint's first texel must lie in [MIN, MAX] on both axes
#define ESH_FETCH_MAX       1020
#define ESH_EDGE_BLEND      32.0          // texels over which a level fades to the next coarser one at its tile edge

struct EshHeader
{
    uint flags;
    int minLevel;
    int maxLevel;
    int face;
    float levelBias;        // levels
    float sagK;
    float sagCapM;
    float oceanD0M;
    float oceanD1M;
    int oceanMaxLevel;
};

uvec4 EshBytes(texture2D atlas, sampler samp, ivec2 p)
{
    return uvec4(texelFetch(sampler2D(atlas, samp), p, 0) * 255.0 + 0.5);
}

uint EshWord(uvec4 b)
{
    return b.r | (b.g << 8) | (b.b << 16) | (b.a << 24);
}

ivec2 EshTileOrigin(int tile)
{
    return ivec2((tile % 4) * ESH_TILE_SIZE, (tile / 4) * ESH_TILE_SIZE);
}

ivec2 EshHeaderTexel(int t)
{
    return EshTileOrigin(ESH_HEADER_TILE) + ivec2(t, 0);
}

// False (stock) unless the magic, the version and the armed bit are present and the level range is sane.
bool EshReadHeader(texture2D atlas, sampler samp, out EshHeader h)
{
    uvec4 m = EshBytes(atlas, samp, EshHeaderTexel(0));
    uvec4 b1 = EshBytes(atlas, samp, EshHeaderTexel(1));
    uvec4 b2 = EshBytes(atlas, samp, EshHeaderTexel(2));
    uvec4 b3 = EshBytes(atlas, samp, EshHeaderTexel(3));
    uint magic = (m.r << 24) | (m.g << 16) | (m.b << 8) | m.a;
    h.flags = b1.g;
    h.minLevel = int(b1.b);
    h.maxLevel = int(b1.a);
    h.face = int(b2.r);
    h.levelBias = (float(b2.g) - 128.0) * 0.125;
    h.sagK = float(b2.b) * ESH_SAG_K_UNIT;
    h.sagCapM = float(b2.a) * ESH_SAG_CAP_UNIT_M;
    h.oceanD0M = float(b3.r) * ESH_OCEAN_D0_UNIT_M;
    h.oceanD1M = float(b3.g) * ESH_OCEAN_D1_UNIT_M;
    h.oceanMaxLevel = int(b3.b);
    return magic == uint(ESH_SEED) && b1.r == ESH_VERSION && (h.flags & ESH_FLAG_ARMED) != 0u
        && h.minLevel >= ESH_MIN_LEVEL && h.maxLevel <= ESH_MAX_LEVEL && h.minLevel <= h.maxLevel && h.face < 6;
}

// x height (m), y coverage 0..1 of one h22c10 texel (research 09 §3.2).
vec2 EshDecode(uvec4 b)
{
    uint code = EshWord(b);
    return vec2((float(code & 0x3FFFFFu) - ESH_ZERO_CODE) * ESH_STEP_M, float(code >> 22) / ESH_MAX_COVERAGE);
}

// Face uv in fp32 on the given face's plane, the per-face projection of DirectionToCubemap. False behind the face
// or so far off it that no window can reach (keeps the integer texel maths below in range).
bool EshProjectToFace(vec3 d, int face, out vec2 uv)
{
    float q;
    vec2 p;
    if (face == 0)      { q =  d.x; p = vec2(-d.z, -d.y); }
    else if (face == 1) { q = -d.x; p = vec2( d.z, -d.y); }
    else if (face == 2) { q =  d.y; p = vec2( d.x,  d.z); }
    else if (face == 3) { q = -d.y; p = vec2( d.x, -d.z); }
    else if (face == 4) { q =  d.z; p = vec2( d.x, -d.y); }
    else                { q = -d.z; p = vec2(-d.x, -d.y); }
    uv = vec2(0.0);
    if (q <= 1e-6)
        return false;
    uv = p / q * 0.5 + 0.5;
    return all(greaterThanEqual(uv, vec2(-0.5))) && all(lessThanEqual(uv, vec2(1.5)));
}

// Page index and in-page fraction at a level from a two-part face uv. uvHi * 2^L is exact in fp32 (a power-of-two
// scale), so its integer part splits off without loss and only small terms reach the fraction.
void EshPage(vec2 uvHi, vec2 uvLo, int level, out ivec2 page, out vec2 frac)
{
    float n = exp2(float(level));
    vec2 hi = uvHi * n;
    vec2 p = floor(hi);
    vec2 f = (hi - p) + uvLo * n;
    vec2 carry = floor(f);
    page = ivec2(p + carry);
    frac = f - carry;
}

// Coverage-premultiplied bilinear at one level: x = sum w c, y = sum w c h. edge is the distance in texels from
// the sample to the nearest limit of the fetchable band of the tile.
bool EshSampleLevel(texture2D atlas, sampler samp, int level, vec2 uvHi, vec2 uvLo, out vec2 premul, out float edge)
{
    premul = vec2(0.0);
    edge = 0.0;
    int n = level - ESH_MIN_LEVEL;
    if ((EshBytes(atlas, samp, EshHeaderTexel(ESH_TEXEL_LEVELS + 2 + ESH_TEXELS_PER_LEVEL * n)).r & ESH_LEVEL_FLAG_VALID) == 0u)
        return false;
    ivec2 origin = ivec2(int(EshWord(EshBytes(atlas, samp, EshHeaderTexel(ESH_TEXEL_LEVELS + ESH_TEXELS_PER_LEVEL * n)))),
                         int(EshWord(EshBytes(atlas, samp, EshHeaderTexel(ESH_TEXEL_LEVELS + 1 + ESH_TEXELS_PER_LEVEL * n)))));

    ivec2 page;
    vec2 frac;
    EshPage(uvHi, uvLo, level, page, frac);
    vec2 fp = frac * float(ESH_PAYLOAD) - 0.5;
    vec2 fl = floor(fp);
    vec2 w = fp - fl;
    ivec2 i0 = page * ESH_PAYLOAD - origin + ivec2(fl);
    if (any(lessThan(i0, ivec2(ESH_FETCH_MIN))) || any(greaterThan(i0, ivec2(ESH_FETCH_MAX))))
        return false;

    ivec2 base = EshTileOrigin(n) + i0;
    vec2 t00 = EshDecode(EshBytes(atlas, samp, base));
    vec2 t10 = EshDecode(EshBytes(atlas, samp, base + ivec2(1, 0)));
    vec2 t01 = EshDecode(EshBytes(atlas, samp, base + ivec2(0, 1)));
    vec2 t11 = EshDecode(EshBytes(atlas, samp, base + ivec2(1, 1)));
    float c = mix(mix(t00.y, t10.y, w.x), mix(t01.y, t11.y, w.x), w.y);
    float ch = mix(mix(t00.y * t00.x, t10.y * t10.x, w.x), mix(t01.y * t01.x, t11.y * t11.x, w.x), w.y);
    premul = vec2(c, ch);

    vec2 pos = vec2(i0) + w;
    edge = max(0.0, min(min(pos.x, pos.y) - float(ESH_FETCH_MIN), float(ESH_FETCH_MAX + 1) - max(pos.x, pos.y)));
    return true;
}

// Coverage C and height H (m) at the finest valid level at or below `level`. With edgeBlend, a sample within
// ESH_EDGE_BLEND texels of its tile's edge fades to the next coarser level (premultiplied), so a window edge is
// not a step.
bool EshSample(texture2D atlas, sampler samp, EshHeader h, int level, vec2 uvHi, vec2 uvLo, bool edgeBlend,
    out float C, out float H)
{
    C = 0.0;
    H = 0.0;
    for (int l = min(level, h.maxLevel); l >= h.minLevel; l--)
    {
        vec2 fine;
        float edge;
        if (!EshSampleLevel(atlas, samp, l, uvHi, uvLo, fine, edge))
            continue;
        float t = clamp(edge / ESH_EDGE_BLEND, 0.0, 1.0);
        vec2 coarse;
        float unusedEdge;
        if (edgeBlend && t < 1.0 && l > h.minLevel && EshSampleLevel(atlas, samp, l - 1, uvHi, uvLo, coarse, unusedEdge))
            fine = mix(coarse, fine, t);
        C = fine.x;
        H = C > 0.0 ? fine.y / C : 0.0;
        return true;
    }
    return false;
}

// Level for a sample footprint on the unit sphere (a vertex spacing or a pixel's normal derivative): the first
// level whose texels (2 / (240 * 2^L) face-uv units) are no larger than the footprint, shifted by bias.
int EshLevelForFootprint(float footprint, float bias, int minLevel, int maxLevel)
{
    if (!(footprint > 0.0))
        return maxLevel;
    float l = ceil(log2(2.0 / (float(ESH_PAYLOAD) * footprint)) + bias);
    return int(clamp(l, float(minLevel), float(maxLevel)));
}
// ---- ESH shared (end) ----

bool EsHeightApply(ProceduralModifierRenderData mod, ModifierCommonData commonData, CubemapAnchor cubemapAnchor,
    inout vec4 heightGradient, inout vec4 color)
{
    EshHeader h;
    if (!EshReadHeader(planetModifierTextures[mod.intParam1], planetBiomeSampler, h))
        return false;

    vec2 uvHi;
    vec2 uvLo = vec2(0.0);
    if (cubemapAnchor.face == h.face && CubemapAnchorIsUsable(cubemapAnchor))
    {
        uvHi = cubemapAnchor.uvHi;
        uvLo = cubemapAnchor.uvLo + cubemapAnchor.uvDelta;
    }
    else if (!EshProjectToFace(commonData.dir.direction, h.face, uvHi))
    {
        return false;
    }

    // vertexSpacing is 0 outside TERRAIN (clutter, baker, map): the finest level, without bias.
    int level = commonData.vertexSpacing > 0.0
        ? EshLevelForFootprint(commonData.vertexSpacing, h.levelBias, h.minLevel, h.maxLevel)
        : h.maxLevel;

    float C, H;
    EshSample(planetModifierTextures[mod.intParam1], planetBiomeSampler, h, level, uvHi, uvLo, true, C, H);

    // Fixed local 3DEP grid in the unused part of tile 11. The bridge is a
    // separate mesh. No view, building visibility or LOD changes this terrain.
    if ((h.flags & 16u) != 0u && h.face == 3)
    {
        vec3 delta = (commonData.dir.direction - vec3(0.143323703, -0.866135475, 0.478819021)) * 6371000.0;
        vec2 grid = vec2(dot(delta,vec3(0.98658392,0.16325490,0.0)),
                         -dot(delta,vec3(-0.07816955,0.47239515,0.87791363))-64.0);
        float edge = max(abs(grid.x),abs(grid.y));
        if (edge < 511.0)
        {
            vec2 at = grid + 511.0;
            ivec2 cell = EshTileOrigin(ESH_HEADER_TILE) + ivec2(0,1) + min(ivec2(at),ivec2(1021));
            vec2 f = fract(at);
            float nw = EshDecode(EshBytes(planetModifierTextures[mod.intParam1],planetBiomeSampler,cell)).x;
            float ne = EshDecode(EshBytes(planetModifierTextures[mod.intParam1],planetBiomeSampler,cell+ivec2(1,0))).x;
            float sw = EshDecode(EshBytes(planetModifierTextures[mod.intParam1],planetBiomeSampler,cell+ivec2(0,1))).x;
            float se = EshDecode(EshBytes(planetModifierTextures[mod.intParam1],planetBiomeSampler,cell+ivec2(1,1))).x;
            float survey = mix(mix(nw,ne,f.x),mix(sw,se,f.x),f.y);
            float weight = 1.0-smoothstep(480.0,511.0,edge);
            float coverage = mix(C,1.0,weight);
            H = mix(C*H,survey,weight)/max(coverage,1e-8);
            C = coverage;
        }
    }
    if (C <= 0.0)
        return false;
#if defined (TERRAIN)
    // Far, coarse water goes under the ocean mesh, which sags between its vertices (research 09 §5.3). Render only.
    if (H < 0.0)
        H -= min(commonData.vertexSpacing * radius * h.sagK, h.sagCapM);
#endif

    heightGradient.x = mix(heightGradient.x, H, C);
    heightGradient.yzw *= 1.0 - C;
    return true;
}
