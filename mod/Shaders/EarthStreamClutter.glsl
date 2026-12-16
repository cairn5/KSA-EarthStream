// EarthStream: clutter thinning under imagery (docs/research/05-clutter-design.md, docs/format.md §3b).
//
// Spliced into Core GroundClutter Generate.comp and GenerateCollision.comp after their TextureSet.glsl include, so
// globalTextures, planetHeightSampler (MeshDataCommon) and DirectionToCubemap (SamplingFunctions, through
// GroundClutterCommon) are declared. EsClutterKeep runs before the stock biome test of each candidate, EsClutterObject after the stock choice of plant;
// render and collision generation hash the same hashCoord, so the trees you see and the trees you hit stay one set.
//
// Parameters arrive in the per-ecotype EcotypeData UBO fields the game leaves unused:
//   textureHandles.padding1 = bindless handle of the 16x25 RGBA32F region directory + 1 (0 = EarthStream off: stock)
//   textureHandles.padding2 = policy: bits 0-7 lo, 8-15 hi, 16-23 cap (each /255), bit 24 enabled, bit 25 skip
//                             vegetation regions, bits 26-31 (1 - vegetation cap) * 63. lo 255 with hi 0 marks one of
//                             EarthStream's own plant kinds (cap byte 1 trees, 2 shrubs): it grows only where a
//                             vegetation region asks for it (EsClutterFillRamp) and nowhere else.
// Directory texel 2r = (face, level, x0, y0), 2r+1 = (width, height, mask handle, strength); regions in layer priority
// order, face -1 ends the list. Strength 0..1 scales how far a layer thins: 1 applies the policy in full, 0 is stock;
// a vegetation region (the on-demand canopy-map window) carries strength + 2, uses the vegetation cap instead of the
// cap and a fixed ramp smoothstep(0.15, 0.5, density) instead of the ecotype's lo/hi (canopy cover, not greenness),
// and is passed by when the skip bit is set. A mask is RG8: R vegetation density, G imagery coverage, on the
// face-uv payload grid (the canopy window: coverage in the upper six bits of G, kind of ground in the lower two).
// Every fetch uses texelFetch (manual bilinear), so the result does not depend on the sampler and the C# replay
// (EarthStream.Core.Clutter.ClutterReplay) matches it. All handles are dynamically uniform.

#define ES_CM_MAX_REGIONS 8
#define ES_CM_PAYLOAD     240.0

vec4 EsCmTexel(uint handle, ivec2 p)
{
    return texelFetch(sampler2D(globalTextures[handle], planetHeightSampler), p, 0);
}

// Premultiplied (density * coverage, coverage) of one mask texel.
vec2 EsCmPremul(uint handle, ivec2 p, bool veg)
{
    vec2 s = EsCmTexel(handle, p).rg;
    float cover = veg ? float(uint(s.g * 255.0 + 0.5) >> 2) / 63.0 : s.g;
    return vec2(s.r * cover, cover);
}

// What region r says at a face uv: density (R), coverage, and for the canopy map the open ground's kind (CanopyGround: 0 none,
// 1 scrub, 2 mangrove), kept in the lower two bits of its G. t = texel-centre coordinates, size = the region's.
bool EsCmRegion(uint directory, vec2 uv, vec4 a, vec4 b, out float density, out float cover, out uint kind, out vec2 t)
{
    density = 0.0;
    cover = 0.0;
    kind = 0u;
    t = uv * (ES_CM_PAYLOAD * exp2(a.y)) - a.zw - 0.5;
    if (t.x < -0.5 || t.y < -0.5 || t.x > b.x - 0.5 || t.y > b.y - 0.5)
        return false;
    t = clamp(t, vec2(0.0), b.xy - 1.0);
    ivec2 i0 = ivec2(t);
    ivec2 i1 = min(i0 + 1, ivec2(b.xy) - 1);
    vec2 f = t - vec2(i0);
    uint m = uint(b.z + 0.5);
    bool veg = b.w > 1.5;
    vec2 s00 = EsCmPremul(m, i0, veg);
    vec2 s10 = EsCmPremul(m, ivec2(i1.x, i0.y), veg);
    vec2 s01 = EsCmPremul(m, ivec2(i0.x, i1.y), veg);
    vec2 s11 = EsCmPremul(m, i1, veg);
    vec2 s0 = s00 + (s10 - s00) * f.x;
    vec2 s1 = s01 + (s11 - s01) * f.x;
    vec2 s = s0 + (s1 - s0) * f.y;
    density = s.x / max(s.y, 1e-4);
    cover = s.y;
    if (veg)
        kind = uint(EsCmTexel(m, ivec2(t + 0.5)).g * 255.0 + 0.5) & 3u;
    return true;
}

// Own per-instance uniform number in [0, 1), independent of the stock hash24 draws: two rounds of an integer
// finaliser (xor-shift-multiply), the second folding in the second hash word. Same as ClutterReplay.Hash01.
uint EsClutterMix(uint h)
{
    h ^= h >> 16;
    h *= 0x7feb352du;
    h ^= h >> 15;
    h *= 0x846ca68bu;
    h ^= h >> 16;
    return h;
}

float EsClutterHash01(uvec2 p)
{
    uint h = EsClutterMix(p.x ^ 0x45534D31u);
    h = EsClutterMix(h ^ p.y);
    return float(h >> 8) * (1.0 / 16777216.0);
}

// Share of an own plant kind's grid that grows at a canopy density (0.6 = closed shrub, above it trees).
float EsClutterFillRamp(uint fill, float density)
{
    if (fill == 1u)
        return smoothstep(0.5, 0.8, density);
    return smoothstep(0.05, 0.45, density) * (1.0 - 0.7 * smoothstep(0.65, 0.9, density));
}

// The plant chosen for this instance by EsClutterFillFraction, -1 = the game's own choice (EsClutterObject).
int esClutterObject = -1;
bool esClutterWades = false;                                        // a mangrove: it may stand in the sea

// Directory rows 1..16: the biome of each 1/16 of the window (-1 = no biome plants). Rows 17..24: four texels a biome, three
// lists of plants (scrub, trees to 8 m, trees over 8 m) as 2 x object + running share, then (open-ground share, mangrove biome).
vec4 EsClutterBiome(uint directory, int biome, int texel)
{
    return EsCmTexel(directory, ivec2((biome % 4) * 4 + texel, 17 + biome / 4));
}

// Picks the plant for this place and returns the share of the grid that grows here.
float EsClutterPlant(uint directory, uint fill, float density, uint kind, vec2 place, uvec2 hashCoord)
{
    // Half a cell of jitter softens the borders of the 5 km biome map.
    vec2 jitter = vec2(EsClutterHash01(hashCoord ^ uvec2(0x3C6EF372u, 0u)), EsClutterHash01(hashCoord ^ uvec2(0xA54FF53Au, 0u))) - 0.5;
    ivec2 cell = ivec2(clamp(place * 16.0 + jitter, vec2(0.0), vec2(15.5)));
    int biome = int(EsCmTexel(directory, ivec2(cell.x, 1 + cell.y)).x + 0.5);
    esClutterWades = kind == 2u;
    if (kind == 2u)
        biome = int(EsClutterBiome(directory, biome, 3).y + 0.5);
    vec4 list = EsClutterBiome(directory, biome, fill == 2u ? 0 : density > 0.886 ? 2 : 1);
    float h = EsClutterHash01(hashCoord ^ uvec2(0x510E527Fu, 0u));
    for (int i = 0; i < 4 && list[i] >= 0.0; i++)
    {
        esClutterObject = int(list[i] * 0.5);
        if (list[i] - 2.0 * float(esClutterObject) > h || list[i] == 2.0 * float(esClutterObject) + 1.0)
            break;
    }
    if (list.x < 0.0)
        return 0.0;
    float grow = EsClutterFillRamp(fill, density);
    if (fill != 2u || kind == 0u)
        return grow;
    float open = EsClutterBiome(directory, biome, 3).x;
    return max(grow, open);
}

// Share of an own kind's grid that grows at a CCF direction: where the canopy map has plants, and with biome plants only
// where the site photos (newer than the map) are still green.
float EsClutterFillFraction(uint directory, vec3 dir, uint fill, uvec2 hashCoord)
{
    int face;
    vec2 uv = DirectionToCubemap(dir, face);
    bool plants = EsCmTexel(directory, ivec2(0, 1)).x > -0.5;
    float grow = 0.0;
    float left = 1.0;
    float green = 1.0;
    for (int r = 0; r < ES_CM_MAX_REGIONS; r++)
    {
        vec4 a = EsCmTexel(directory, ivec2(2 * r, 0));
        if (a.x < -0.5)
            break;
        if (int(a.x + 0.5) != face)
            continue;
        vec4 b = EsCmTexel(directory, ivec2(2 * r + 1, 0));
        float density, cover;
        uint kind;
        vec2 t;
        if (!EsCmRegion(directory, uv, a, b, density, cover, kind, t))
            continue;
        if (b.w > 1.5)
        {
            float ramp = plants ? EsClutterPlant(directory, fill, density, kind, (t + 0.5) / b.xy, hashCoord) : EsClutterFillRamp(fill, density);
            grow += left * cover * clamp(b.w - 2.0, 0.0, 1.0) * ramp;
        }
        else if (plants)
        {
            green *= 1.0 - clamp(b.w, 0.0, 1.0) * cover * (1.0 - smoothstep(0.08, 0.25, density));
            continue;
        }
        left *= 1.0 - cover;
    }
    return grow * green;
}

// Fraction of the stock candidates kept at a CCF direction: 1 = stock density, 0 = none.
float EsClutterKeepFraction(uint directory, vec3 dir, float lo, float hi, float cap, float vegCap, bool vegSkip)
{
    int face;
    vec2 uv = DirectionToCubemap(dir, face);
    float keep = 0.0;
    float left = 1.0;
    hi = max(hi, lo + 1e-3);
    for (int r = 0; r < ES_CM_MAX_REGIONS && left > 1e-3; r++)
    {
        vec4 a = EsCmTexel(directory, ivec2(2 * r, 0));
        if (a.x < -0.5)
            break;
        if (int(a.x + 0.5) != face)
            continue;
        vec4 b = EsCmTexel(directory, ivec2(2 * r + 1, 0));
        bool veg = b.w > 1.5;                         // vegetation region: strength + 2
        if (veg && vegSkip)
            continue;
        float density, cover;
        uint kind;
        vec2 t;
        if (!EsCmRegion(directory, uv, a, b, density, cover, kind, t))
            continue;
        float st = clamp(veg ? b.w - 2.0 : b.w, 0.0, 1.0);
        float c = veg ? vegCap : cap;
        // The canopy map's density is canopy cover, not a photo's greenness: its own fixed ramp, not the ecotype's.
        float ramp = veg ? smoothstep(0.15, 0.5, density) : smoothstep(lo, hi, density);
        keep += left * cover * (1.0 - st * (1.0 - c * ramp));
        left *= 1.0 - cover;
    }
    return keep + left;                                             // ground no imagery covers keeps the stock density
}

bool EsClutterKeep(uint directoryPlusOne, uint policy, vec3 dir, uvec2 hashCoord)
{
    if (directoryPlusOne == 0u || (policy & (1u << 24)) == 0u)
        return true;
    float lo = float(policy & 0xFFu) / 255.0;
    float hi = float((policy >> 8) & 0xFFu) / 255.0;
    float cap = float((policy >> 16) & 0xFFu) / 255.0;
    bool vegSkip = (policy & (1u << 25)) != 0u;
    float vegCap = 1.0 - float(policy >> 26) / 63.0;
    uint fill = (policy & 0xFFFFu) == 0xFFu ? (policy >> 16) & 0xFFu : 0u;
    float k = fill != 0u ? EsClutterFillFraction(directoryPlusOne - 1u, dir, fill, hashCoord)
                         : EsClutterKeepFraction(directoryPlusOne - 1u, dir, lo, hi, cap, vegCap, vegSkip);
    return EsClutterHash01(hashCoord) < k;
}

// True for a biome plant that must not stand in the sea (marsh on the land cover can be under water in the game).
bool EsClutterNeedsLand()
{
    return esClutterObject >= 0 && !esClutterWades;
}

// The object number of an instance: the plant its biome gave it, else the game's own pick. Render and collision agree.
uint EsClutterObject(uint stock)
{
    return esClutterObject < 0 ? stock : uint(esClutterObject);
}
