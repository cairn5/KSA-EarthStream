namespace EarthStream.Core.Clutter;

/// <summary>Which plants an ecotype of EarthStream's own fills in from the canopy map; None = thin the game's.</summary>
public enum ClutterFill { None, Forest, Scrub }

/// <summary>
/// Per-ecotype thinning policy, packed into one uint for the EcotypeData UBO's spare <c>Padding2</c>
/// (mod/Shaders/EarthStreamClutter.glsl): bits 0-7 lo, 8-15 hi, 16-23 cap (each /255), bit 24 enabled, bit 25 "ignore
/// vegetation regions", bits 26-31 (1 - vegetation cap) * 63.
/// Under full imagery coverage of a strength-1 layer a candidate survives with probability cap · smoothstep(lo, hi,
/// density) (a weaker layer moves that towards 1, see <see cref="ClutterRegion"/>); where no imagery covers the
/// ground the stock density is kept.
/// <para><paramref name="VegetationCap"/> replaces <paramref name="Cap"/> under a vegetation region (the on-demand canopy
/// map, <see cref="ClutterRegion.Vegetation"/>): the canopy map says where real trees stand, so a forest keeps its full
/// stock density there (1), while the hand-baked masks keep their own caps. Negative: this ecotype ignores vegetation
/// regions altogether (grass: a canopy map cannot see grass), so the regions below them, or stock, decide.</para>
/// <para><paramref name="Fill"/> other than None turns the rule round: nothing is kept but what the canopy map's density asks
/// for (<see cref="ClutterReplay.FillRamp"/>), and nothing where no canopy map is. Packed as lo 255, hi 0, which no
/// thinning policy has, with the kind in the cap's byte.</para>
/// </summary>
public readonly record struct ClutterPolicy(float Lo, float Hi, float Cap, bool Enabled, float VegetationCap = 1f, ClutterFill Fill = ClutterFill.None)
{
    public static ClutterPolicy Filling(ClutterFill fill) => new(1, 0, 0, true, 1, fill);

    public const uint EnabledBit = 1u << 24;
    public const uint VegetationSkipBit = 1u << 25;
    public const int VegetationCapShift = 26;
    public const float VegetationCapSteps = 63f;

    public static ClutterPolicy Disabled => new(0, 1, 1, false);

    /// <summary>True when this ecotype ignores vegetation regions (<see cref="VegetationCap"/> negative).</summary>
    public bool SkipsVegetation => VegetationCap < 0f || float.IsNaN(VegetationCap);

    public uint Pack()
    {
        if (Fill != ClutterFill.None) return 255u | ((uint)Fill << 16) | EnabledBit;
        uint lo = Quantise(Lo), hi = Quantise(Hi), cap = Quantise(Cap);
        if (hi <= lo)
            hi = Math.Min(lo + 1, 255u);
        uint word = lo | (hi << 8) | (cap << 16) | (Enabled ? EnabledBit : 0u);
        if (SkipsVegetation)
            return word | VegetationSkipBit;
        // Stored as 1 - cap, so a policy without a vegetation cap (1) packs exactly as before vegetation regions existed.
        uint inv = (uint)Math.Round((1f - Math.Clamp(VegetationCap, 0f, 1f)) * VegetationCapSteps);
        return word | (inv << VegetationCapShift);
    }

    public static ClutterPolicy Unpack(uint word) => (word & 0xFFFF) == 0xFF ? Filling((ClutterFill)((word >> 16) & 0xFF)) : new(
        (word & 0xFF) / 255f, ((word >> 8) & 0xFF) / 255f, ((word >> 16) & 0xFF) / 255f, (word & EnabledBit) != 0,
        (word & VegetationSkipBit) != 0 ? -1f : 1f - (word >> VegetationCapShift) / VegetationCapSteps);

    private static uint Quantise(float x) => (uint)Math.Round(Math.Clamp(x, 0f, 1f) * 255f);

    public override string ToString() => Enabled
        ? $"density {Lo:0.##}..{Hi:0.##}, cap {Cap:0.##}, {(SkipsVegetation ? "ignores the canopy map" : $"canopy cap {VegetationCap:0.##}")}"
        : "off";
}

/// <summary>
/// One mask region as the shader's directory lists it. <paramref name="Strength"/> (0..1) is the layer's thinning
/// strength: under full coverage the keep fraction is 1 - Strength · (1 - cap · smoothstep(lo, hi, density)), so
/// 1 applies the ecotype policy in full and 0 leaves the stock density (clutter.json "strength", mod.toml
/// clutterLayerStrength). <paramref name="Vegetation"/> marks the on-demand canopy-map window: under it the ecotype's
/// <see cref="ClutterPolicy.VegetationCap"/> replaces its cap, and ecotypes that skip vegetation pass it by. The directory
/// carries the flag as strength + 2 (strength itself is 0..1).
/// </summary>
public readonly record struct ClutterRegion(int Face, int Level, int X0, int Y0, int Width, int Height, int MaskHandle, int Priority, string Name,
    float Strength = 1f, bool Vegetation = false)
{
    /// <summary>Added to the directory's strength value of a vegetation region (strength is 0..1, so any value above 1.5 is one).</summary>
    public const float VegetationFlag = 2f;

    /// <summary>
    /// The keep ramp under a vegetation region, smoothstep(lo, hi, canopy density), in place of the ecotype's lo/hi (which
    /// are tuned to photo greenness): a texel half covered by canopy keeps everything the cap allows; low scrub only
    /// (density 0.3) keeps about 40 %; bare ground none. Same constants in EarthStreamClutter.glsl.
    /// </summary>
    public const float VegetationLo = 0.15f, VegetationHi = 0.5f;

    public float ClampedStrength => float.IsFinite(Strength) ? Math.Clamp(Strength, 0f, 1f) : 1f;
}

/// <summary>
/// The 16x1 RGBA32F directory texture: texel 2r = (face, level, x0, y0), texel 2r+1 = (width, height, mask handle, strength,
/// plus <see cref="ClutterRegion.VegetationFlag"/> for a vegetation region),
/// regions sorted by layer priority, highest first; face -1 ends the list. Every value is an integer well below
/// 2^24, so float32 holds it exactly.
/// </summary>
public static class ClutterDirectory
{
    public const int Width = 16;
    public const int MaxRegions = Width / 2;

    /// <summary>
    /// Regions in shader order (priority descending, then name, then finer level first), at most <see cref="MaxRegions"/>.
    /// Within one layer the finer mask comes first: a window mask (format.md §3b) covers its box and hands what it does
    /// not cover (its feather) on to the layer's coarser main mask.
    /// </summary>
    public static List<ClutterRegion> Order(IEnumerable<ClutterRegion> regions) =>
        regions.OrderByDescending(r => r.Priority).ThenBy(r => r.Name, StringComparer.Ordinal).ThenByDescending(r => r.Level)
            .Take(MaxRegions).ToList();

    public static float[] Build(IReadOnlyList<ClutterRegion> ordered)
    {
        if (ordered.Count > MaxRegions)
            throw new ArgumentException($"at most {MaxRegions} regions");
        var texels = new float[Width * 4];
        for (int r = 0; r < MaxRegions; r++)
        {
            int a = 8 * r, b = a + 4;
            if (r >= ordered.Count)
            {
                texels[a] = -1f;
                texels[b] = -1f;
                continue;
            }
            ClutterRegion g = ordered[r];
            texels[a] = g.Face; texels[a + 1] = g.Level; texels[a + 2] = g.X0; texels[a + 3] = g.Y0;
            texels[b] = g.Width; texels[b + 1] = g.Height; texels[b + 2] = g.MaskHandle;
            texels[b + 3] = g.ClampedStrength + (g.Vegetation ? ClutterRegion.VegetationFlag : 0f);
        }
        return texels;
    }
}

/// <summary>
/// CPU replay of mod/Shaders/EarthStreamClutter.glsl in float32, in the same order of operations, for the tests and
/// for the EarthStream window's "keep under the camera" readout.
/// </summary>
public static class ClutterReplay
{
    public const float Payload = 240f;

    /// <summary>The GLSL <c>DirectionToCubemap</c> (SamplingFunctions.glsl:195) in float32.</summary>
    public static int DirectionToCubemap(float x, float y, float z, out float u, out float v)
    {
        float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z);
        int face;
        float s, t;
        if (ax >= ay && ax >= az)
        {
            if (x > 0f) { face = 0; s = -z / ax; t = -y / ax; }
            else { face = 1; s = z / ax; t = -y / ax; }
        }
        else if (ay >= ax && ay >= az)
        {
            if (y > 0f) { face = 2; s = x / ay; t = z / ay; }
            else { face = 3; s = x / ay; t = -z / ay; }
        }
        else if (z > 0f) { face = 4; s = x / az; t = -y / az; }
        else { face = 5; s = -x / az; t = -y / az; }
        u = s * 0.5f + 0.5f;
        v = t * 0.5f + 0.5f;
        return face;
    }

    public static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// Keep fraction at a direction: Σ over regions (priority order) of left · coverage · (1 - strength · (1 - cap ·
    /// smoothstep(lo, hi, density))), plus whatever coverage is left at the end (stock density). Masks are matched to
    /// regions by index. Under a vegetation region cap is the policy's vegetation cap, and an ecotype that skips
    /// vegetation passes such a region by. The policy goes through <see cref="ClutterPolicy.Pack"/> first in the
    /// shader, so callers comparing with it should pass <c>ClutterPolicy.Unpack(p.Pack())</c>.
    /// </summary>
    public static float Keep(IReadOnlyList<ClutterRegion> regions, IReadOnlyList<ClutterMask> masks, float x, float y, float z, ClutterPolicy p)
    {
        int face = DirectionToCubemap(x, y, z, out float u, out float v);
        float keep = 0f, left = 1f;
        float hi = MathF.Max(p.Hi, p.Lo + 1e-3f);
        for (int r = 0; r < regions.Count && r < ClutterDirectory.MaxRegions && left > 1e-3f; r++)
        {
            ClutterRegion g = regions[r];
            if (g.Face != face)
                continue;
            if (g.Vegetation && p.SkipsVegetation)
                continue;
            float scale = Payload * MathF.Pow(2f, g.Level);
            float tx = u * scale - g.X0 - 0.5f, ty = v * scale - g.Y0 - 0.5f;
            if (tx < -0.5f || ty < -0.5f || tx > g.Width - 0.5f || ty > g.Height - 0.5f)
                continue;
            tx = Math.Clamp(tx, 0f, g.Width - 1f);
            ty = Math.Clamp(ty, 0f, g.Height - 1f);
            int ix = (int)tx, iy = (int)ty;
            int jx = Math.Min(ix + 1, g.Width - 1), jy = Math.Min(iy + 1, g.Height - 1);
            float fx = tx - ix, fy = ty - iy;
            ClutterMask m = masks[r];
            (float rg, float gg) Premul(int i, int j) { (float rr, float cc) = m.Texel(i, j); return (rr * cc, cc); }
            (float a0, float b0) = Lerp(Premul(ix, iy), Premul(jx, iy), fx);
            (float a1, float b1) = Lerp(Premul(ix, jy), Premul(jx, jy), fx);
            (float rgS, float cov) = Lerp((a0, b0), (a1, b1), fy);
            float density = rgS / MathF.Max(cov, 1e-4f);
            float st = g.ClampedStrength;
            float cap = g.Vegetation ? Math.Clamp(p.VegetationCap, 0f, 1f) : p.Cap;
            float ramp = g.Vegetation ? Smoothstep(ClutterRegion.VegetationLo, ClutterRegion.VegetationHi, density) : Smoothstep(p.Lo, hi, density);
            keep += left * cov * (p.Fill != ClutterFill.None ? (g.Vegetation ? st * FillRamp(p.Fill, density) : 0f) : 1f - st * (1f - cap * ramp));
            left *= 1f - cov;
        }
        return p.Fill != ClutterFill.None ? keep : keep + left;
    }

    /// <summary>
    /// Share of a filling ecotype's grid that grows at a canopy density: 0.6 is closed shrub, above it trees
    /// (VegetationLayer's two tiers). Shrubs thin out under closed forest.
    /// </summary>
    public static float FillRamp(ClutterFill fill, float density) => fill == ClutterFill.Forest
        ? Smoothstep(0.5f, 0.8f, density)
        : Smoothstep(0.05f, 0.45f, density) * (1f - 0.7f * Smoothstep(0.65f, 0.9f, density));

    private static (float, float) Lerp((float, float) a, (float, float) b, float f) =>
        (a.Item1 + (b.Item1 - a.Item1) * f, a.Item2 + (b.Item2 - a.Item2) * f);

    /// <summary>
    /// The shader's per-instance uniform number in [0, 1): two rounds of an integer finaliser (xor-shift-multiply),
    /// the second folding in the second hash word.
    /// </summary>
    public static float Hash01(uint hx, uint hy)
    {
        uint h = Mix(hx ^ 0x45534D31u);
        h = Mix(h ^ hy);
        return (h >> 8) * (1f / 16777216f);
    }

    private static uint Mix(uint h)
    {
        h ^= h >> 16;
        h = unchecked(h * 0x7feb352du);
        h ^= h >> 15;
        h = unchecked(h * 0x846ca68bu);
        h ^= h >> 16;
        return h;
    }
}
