// EarthStream: clutter thinning under imagery (docs/research/05-clutter-design.md, docs/format.md §3b).
//
// Spliced into Core GroundClutter Generate.comp and GenerateCollision.comp after their TextureSet.glsl include, so
// globalTextures, planetHeightSampler (MeshDataCommon) and DirectionToCubemap (SamplingFunctions, through
// GroundClutterCommon) are declared. One call, EsClutterKeep, runs before the stock biome test of each candidate;
// render and collision generation hash the same hashCoord, so the trees you see and the trees you hit stay one set.
//
// Parameters arrive in the per-ecotype EcotypeData UBO fields the game leaves unused:
//   textureHandles.padding1 = bindless handle of the 16x1 RGBA32F region directory + 1 (0 = EarthStream off: stock)
//   textureHandles.padding2 = policy: bits 0-7 lo, 8-15 hi, 16-23 cap (each /255), bit 24 enabled, bit 25 skip
//                             vegetation regions, bits 26-31 (1 - vegetation cap) * 63. lo 255 with hi 0 marks one of
//                             EarthStream's own plant kinds (cap byte 1 trees, 2 shrubs): it grows only where a
//                             vegetation region asks for it (EsClutterFillRamp) and nowhere else.
// Directory texel 2r = (face, level, x0, y0), 2r+1 = (width, height, mask handle, strength); regions in layer priority
// order, face -1 ends the list. Strength 0..1 scales how far a layer thins: 1 applies the policy in full, 0 is stock;
// a vegetation region (the on-demand canopy-map window) carries strength + 2, uses the vegetation cap instead of the
// cap and a fixed ramp smoothstep(0.15, 0.5, density) instead of the ecotype's lo/hi (canopy cover, not greenness),
// and is passed by when the skip bit is set. A mask is RG8: R vegetation density, G imagery coverage, on the
// face-uv payload grid.
// Every fetch uses texelFetch (manual bilinear), so the result does not depend on the sampler and the C# replay
// (EarthStream.Core.Clutter.ClutterReplay) matches it. All handles are dynamically uniform.

#define ES_CM_MAX_REGIONS 8
#define ES_CM_PAYLOAD     240.0

vec4 EsCmTexel(uint handle, ivec2 p)
{
    return texelFetch(sampler2D(globalTextures[handle], planetHeightSampler), p, 0);
}

// Premultiplied (density * coverage, coverage) of one mask texel.
vec2 EsCmPremul(uint handle, ivec2 p)
{
    vec2 s = EsCmTexel(handle, p).rg;
    return vec2(s.r * s.g, s.g);
}

// Share of an own plant kind's grid that grows at a canopy density (0.6 = closed shrub, above it trees).
float EsClutterFillRamp(uint fill, float density)
{
    if (fill == 1u)
        return smoothstep(0.5, 0.8, density);
    return smoothstep(0.05, 0.45, density) * (1.0 - 0.7 * smoothstep(0.65, 0.9, density));
}

// Fraction of the stock candidates kept at a CCF direction: 1 = stock density, 0 = none.
float EsClutterKeepFraction(uint directory, vec3 dir, float lo, float hi, float cap, float vegCap, bool vegSkip, uint fill)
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
        float scale = ES_CM_PAYLOAD * exp2(a.y);
        vec2 t = uv * scale - a.zw - 0.5;            // texel-centre coordinates of this region
        if (t.x < -0.5 || t.y < -0.5 || t.x > b.x - 0.5 || t.y > b.y - 0.5)
            continue;
        t = clamp(t, vec2(0.0), b.xy - 1.0);
        ivec2 i0 = ivec2(t);
        ivec2 i1 = min(i0 + 1, ivec2(b.xy) - 1);
        vec2 f = t - vec2(i0);
        uint m = uint(b.z + 0.5);
        vec2 s00 = EsCmPremul(m, i0);
        vec2 s10 = EsCmPremul(m, ivec2(i1.x, i0.y));
        vec2 s01 = EsCmPremul(m, ivec2(i0.x, i1.y));
        vec2 s11 = EsCmPremul(m, i1);
        vec2 s0 = s00 + (s10 - s00) * f.x;
        vec2 s1 = s01 + (s11 - s01) * f.x;
        vec2 s = s0 + (s1 - s0) * f.y;
        float density = s.x / max(s.y, 1e-4);
        float st = clamp(veg ? b.w - 2.0 : b.w, 0.0, 1.0);
        float c = veg ? vegCap : cap;
        // The canopy map's density is canopy cover, not a photo's greenness: its own fixed ramp, not the ecotype's.
        float ramp = veg ? smoothstep(0.15, 0.5, density) : smoothstep(lo, hi, density);
        if (fill != 0u)
            keep += veg ? left * s.y * st * EsClutterFillRamp(fill, density) : 0.0;
        else
            keep += left * s.y * (1.0 - st * (1.0 - c * ramp));
        left *= 1.0 - s.y;
    }
    return fill != 0u ? keep : keep + left;                         // ground no imagery covers keeps the stock density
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
    float k = EsClutterKeepFraction(directoryPlusOne - 1u, dir, lo, hi, cap, vegCap, vegSkip, fill);
    return EsClutterHash01(hashCoord) < k;
}
