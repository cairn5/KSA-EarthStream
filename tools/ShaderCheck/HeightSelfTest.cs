using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using RenderCore;
using RenderCore.Shaders;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using EarthStream.Shader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Offline gate for heights and the ocean mask (research 09, M0): the two GLSL libraries against Core's constants,
/// the splices of ProceduralModifiers.comp (all six Decal pipelines, every modifier type) and Ocean.frag compiled
/// with the game's shaderc, the variant probe, a CPU fp32 replay of the shared GLSL maths against Core's codec,
/// header writer and sampler, the frameTangent.w grep, and the hook targets by reflection on KSA.dll.
/// </summary>
internal static class HeightSelfTest
{
    private const double EarthRadiusM = 6_371_000;

    public static void Run(Options options, Action<bool, string> check)
    {
        Console.WriteLine("  heights:");
        string heightPath = Path.Combine(options.ModDir, HeightPatch.LibraryRelativePath);
        string oceanPath = Path.Combine(options.ModDir, OceanFragPatch.LibraryRelativePath);
        if (!File.Exists(heightPath) || !File.Exists(oceanPath))
        {
            check(false, $"height libraries exist ({heightPath}, {oceanPath})");
            return;
        }
        string heightLib = File.ReadAllText(heightPath);
        string oceanLib = File.ReadAllText(oceanPath);

        Libraries(heightLib, oceanLib, check);
        Replay(check);
        SpliceModifiers(options, heightLib, check);
        SpliceOcean(options, oceanLib, check);
        FrameTangentUnread(options, check);
        HookTargets(options, check);
        Config(options, check);
        RealPages(check);
    }

    // ---- GLSL text against Core ----

    private static void Libraries(string heightLib, string oceanLib, Action<bool, string> check)
    {
        static string Shared(string s)
        {
            Match m = Regex.Match(s.Replace("\r\n", "\n"), @"// ---- ESH shared \(begin\) ----\n.*?// ---- ESH shared \(end\) ----", RegexOptions.Singleline);
            return m.Success ? m.Value : "";
        }
        string shared = Shared(heightLib);
        check(shared.Length > 0 && shared == Shared(oceanLib),
            "the ESH shared block is present and byte-identical in EarthStreamHeight.glsl and EarthStreamOceanMask.glsl");

        foreach ((string name, string text) in new[] { ("EarthStreamHeight.glsl", heightLib), ("EarthStreamOceanMask.glsl", oceanLib) })
        {
            var defines = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(text, @"^\s*#define\s+(ESH_\w+)\s+(\S+)", RegexOptions.Multiline))
                defines[m.Groups[1].Value] = m.Groups[2].Value;

            (string glsl, double cs)[] pairs =
            [
                ("ESH_SEED", ClipmapLayout.Seed),
                ("ESH_VERSION", ClipmapLayout.Version),
                ("ESH_ATLAS_WIDTH", ClipmapLayout.AtlasWidth),
                ("ESH_ATLAS_HEIGHT", ClipmapLayout.AtlasHeight),
                ("ESH_TILE_SIZE", ClipmapLayout.TileSize),
                ("ESH_MIN_LEVEL", ClipmapLayout.MinLevel),
                ("ESH_MAX_LEVEL", ClipmapLayout.MaxLevel),
                ("ESH_HEADER_TILE", ClipmapLayout.HeaderTile),
                ("ESH_PAYLOAD", PageLayout.PayloadSize),
                ("ESH_ZERO_CODE", HeightCodec.ZeroCode),
                ("ESH_STEP_M", HeightCodec.StepM),
                ("ESH_MAX_COVERAGE", HeightCodec.MaxCoverage),
                ("ESH_FLAG_ARMED", ClipmapLayout.FlagArmed),
                ("ESH_FLAG_DEBUG_TINT", ClipmapLayout.FlagDebugTint),
                ("ESH_LEVEL_FLAG_VALID", ClipmapLayout.LevelFlagValid),
                ("ESH_TEXEL_LEVELS", ClipmapLayout.TexelLevels),
                ("ESH_TEXELS_PER_LEVEL", ClipmapLayout.TexelsPerLevel),
                ("ESH_SAG_K_UNIT", ClipmapLayout.SagKUnit),
                ("ESH_SAG_CAP_UNIT_M", ClipmapLayout.SagCapUnitM),
                ("ESH_OCEAN_D0_UNIT_M", ClipmapLayout.OceanD0UnitM),
                ("ESH_OCEAN_D1_UNIT_M", ClipmapLayout.OceanD1UnitM),
            ];
            var bad = new List<string>();
            foreach ((string glsl, double cs) in pairs)
            {
                if (!defines.TryGetValue(glsl, out string? raw))
                {
                    bad.Add($"{glsl} missing");
                    continue;
                }
                string v = raw.TrimEnd('u', 'U');
                double parsed = v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToInt64(v[2..], 16)
                    : double.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                if (parsed != cs)
                    bad.Add($"{glsl} = {raw}, C# {cs}");
            }
            check(bad.Count == 0, $"{name}: {pairs.Length} ESH_* defines equal ClipmapLayout / HeightCodec / PageLayout"
                                  + (bad.Count == 0 ? "" : ": " + string.Join("; ", bad)));
        }

        // The header layout and the seed are frozen by the design, whatever Core says.
        check(ClipmapLayout.Seed == 0x45534831 && ClipmapLayout.TileOrigin(ClipmapLayout.HeaderTile) == (3072, 2048),
            "design 1.4: seed 0x45534831, header tile 11 at (3072, 2048)");
    }

    // ---- CPU fp32 replay of the shared GLSL ----

    /// <summary>A line-for-line fp32 transcription of the ESH shared block, over a CPU copy of the atlas.</summary>
    private sealed class Mirror
    {
        public const int W = ClipmapLayout.AtlasWidth, H = ClipmapLayout.AtlasHeight;
        public readonly byte[] Atlas = new byte[W * H * 4];

        public struct Header
        {
            public uint Flags;
            public int MinLevel, MaxLevel, Face, OceanMaxLevel;
            public float LevelBias, SagK, SagCapM, OceanD0M, OceanD1M;
        }

        private (uint R, uint G, uint B, uint A) Bytes(int x, int y)
        {
            int i = (y * W + x) * 4;
            return (Atlas[i], Atlas[i + 1], Atlas[i + 2], Atlas[i + 3]);
        }

        private static uint Word((uint R, uint G, uint B, uint A) b) => b.R | (b.G << 8) | (b.B << 16) | (b.A << 24);

        public static (int X, int Y) TileOrigin(int tile) => ((tile % 4) * 1024, (tile / 4) * 1024);

        private static (int X, int Y) HeaderTexel(int t)
        {
            (int x, int y) = TileOrigin(11);
            return (x + t, y);
        }

        private (uint R, uint G, uint B, uint A) HeaderBytes(int t)
        {
            (int x, int y) = HeaderTexel(t);
            return Bytes(x, y);
        }

        public bool ReadHeader(out Header h)
        {
            var m = HeaderBytes(0);
            var b1 = HeaderBytes(1);
            var b2 = HeaderBytes(2);
            var b3 = HeaderBytes(3);
            uint magic = (m.R << 24) | (m.G << 16) | (m.B << 8) | m.A;
            h = new Header
            {
                Flags = b1.G,
                MinLevel = (int)b1.B,
                MaxLevel = (int)b1.A,
                Face = (int)b2.R,
                LevelBias = ((float)b2.G - 128.0f) * 0.125f,
                SagK = b2.B * 0.0005f,
                SagCapM = b2.A * 0.1f,
                OceanD0M = b3.R * 0.01f,
                OceanD1M = b3.G * 0.1f,
                OceanMaxLevel = (int)b3.B,
            };
            return magic == 0x45534831u && b1.R == 1u && (h.Flags & 1u) != 0u
                   && h.MinLevel >= 5 && h.MaxLevel <= 15 && h.MinLevel <= h.MaxLevel && h.Face < 6;
        }

        public static (float H, float C) Decode(uint code) =>
            (((float)(code & 0x3FFFFFu) - 2200000.0f) * 0.005f, (float)(code >> 22) / 1023.0f);

        public static bool ProjectToFace(double dx, double dy, double dz, int face, out float u, out float v)
        {
            float x = (float)dx, y = (float)dy, z = (float)dz;
            float q, pu, pv;
            switch (face)
            {
                case 0: q = x; pu = -z; pv = -y; break;
                case 1: q = -x; pu = z; pv = -y; break;
                case 2: q = y; pu = x; pv = z; break;
                case 3: q = -y; pu = x; pv = -z; break;
                case 4: q = z; pu = x; pv = -y; break;
                default: q = -z; pu = -x; pv = -y; break;
            }
            u = v = 0;
            if (q <= 1e-6f)
                return false;
            u = pu / q * 0.5f + 0.5f;
            v = pv / q * 0.5f + 0.5f;
            return u >= -0.5f && v >= -0.5f && u <= 1.5f && v <= 1.5f;
        }

        private static void Page(float uvHi, float uvLo, int level, out int page, out float frac)
        {
            float n = MathF.Pow(2.0f, level);
            float hi = uvHi * n;
            float p = MathF.Floor(hi);
            float f = (hi - p) + uvLo * n;
            float carry = MathF.Floor(f);
            page = (int)(p + carry);
            frac = f - carry;
        }

        private static float Mix(float x, float y, float a) => x * (1.0f - a) + y * a;

        public bool SampleLevel(int level, float uHi, float vHi, float uLo, float vLo, out float c, out float ch, out float edge)
        {
            c = ch = edge = 0;
            int n = level - 5;
            if ((HeaderBytes(8 + 2 + 4 * n).R & 1u) == 0u)
                return false;
            int ox = (int)Word(HeaderBytes(8 + 4 * n)), oy = (int)Word(HeaderBytes(8 + 1 + 4 * n));

            Page(uHi, uLo, level, out int px, out float fu);
            Page(vHi, vLo, level, out int py, out float fv);
            float fpx = fu * 240.0f - 0.5f, fpy = fv * 240.0f - 0.5f;
            float flx = MathF.Floor(fpx), fly = MathF.Floor(fpy);
            float wx = fpx - flx, wy = fpy - fly;
            int ix = px * 240 - ox + (int)flx, iy = py * 240 - oy + (int)fly;
            if (ix < 2 || iy < 2 || ix > 1020 || iy > 1020)
                return false;

            (int tx, int ty) = TileOrigin(n);
            var t00 = Decode(Word(Bytes(tx + ix, ty + iy)));
            var t10 = Decode(Word(Bytes(tx + ix + 1, ty + iy)));
            var t01 = Decode(Word(Bytes(tx + ix, ty + iy + 1)));
            var t11 = Decode(Word(Bytes(tx + ix + 1, ty + iy + 1)));
            c = Mix(Mix(t00.C, t10.C, wx), Mix(t01.C, t11.C, wx), wy);
            ch = Mix(Mix(t00.C * t00.H, t10.C * t10.H, wx), Mix(t01.C * t01.H, t11.C * t11.H, wx), wy);

            float posx = ix + wx, posy = iy + wy;
            edge = MathF.Max(0.0f, MathF.Min(MathF.Min(posx, posy) - 2.0f, 1021.0f - MathF.Max(posx, posy)));
            return true;
        }

        public bool Sample(Header h, int level, float uHi, float vHi, float uLo, float vLo, bool edgeBlend, out float c, out float height)
        {
            c = height = 0;
            for (int l = Math.Min(level, h.MaxLevel); l >= h.MinLevel; l--)
            {
                if (!SampleLevel(l, uHi, vHi, uLo, vLo, out float fc, out float fch, out float edge))
                    continue;
                float t = Math.Clamp(edge / 32.0f, 0.0f, 1.0f);
                if (edgeBlend && t < 1.0f && l > h.MinLevel && SampleLevel(l - 1, uHi, vHi, uLo, vLo, out float cc, out float cch, out _))
                {
                    fc = Mix(cc, fc, t);
                    fch = Mix(cch, fch, t);
                }
                c = fc;
                height = c > 0.0f ? fch / c : 0.0f;
                return true;
            }
            return false;
        }

        public static int LevelForFootprint(float footprint, float bias, int minLevel, int maxLevel)
        {
            if (!(footprint > 0.0f))
                return maxLevel;
            float l = MathF.Ceiling(MathF.Log2(2.0f / (240.0f * footprint)) + bias);
            return (int)Math.Clamp(l, minLevel, maxLevel);
        }

        public static float OceanShore(Header h, float c, float height, float fadeIn, float fade)
        {
            static float Smooth(float e0, float e1, float x)
            {
                float t = Math.Clamp((x - e0) / (e1 - e0), 0.0f, 1.0f);
                return t * t * (3.0f - 2.0f * t);
            }
            float d1 = MathF.Max(h.OceanD1M, h.OceanD0M + 0.01f);
            float land = 1.0f - Smooth(h.OceanD0M, d1, -height);
            float w = Mix(Smooth(0.90f, 0.999f, c), c, land);
            return Mix(fade, land * fadeIn, w);
        }

        public void WriteTexel(int tile, int x, int y, uint code) =>
            BinaryPrimitives.WriteUInt32LittleEndian(Atlas.AsSpan(((TileOrigin(tile).Y + y) * W + TileOrigin(tile).X + x) * 4, 4), code);

        public void WriteHeaderRow(ReadOnlySpan<byte> row)
        {
            (int x, int y) = TileOrigin(11);
            row.CopyTo(Atlas.AsSpan((y * W + x) * 4, ClipmapLayout.HeaderRowBytes));
        }
    }

    private static ClipmapHeader DefaultHeader()
    {
        var h = new ClipmapHeader
        {
            Armed = true, MinLevel = 5, MaxLevel = 15, WindowFace = 3, OceanMaxLevel = 12,
            LevelBias = -0.5f, SagK = 0.003f, SagCapM = 5f, OceanD0M = 0.15f, OceanD1M = 0.8f,
        };
        for (int n = 0; n < ClipmapLayout.LevelCount; n++)
            h.Levels[n] = (0, 0, false);
        return h;
    }

    private static void Replay(Action<bool, string> check)
    {
        // Golden vectors of design 3.2, bytes in file order.
        (byte[] bytes, double h, double c)[] golden =
        [
            ([0xD6, 0x93, 0xE1, 0xFF], 2.67, 1.0),
            ([0x84, 0x91, 0x21, 0x80], -0.30, 0.5),
            ([0xC0, 0x91, 0x21, 0x00], 0.0, 0.0),
        ];
        bool goldenOk = true;
        var notes = new List<string>();
        foreach ((byte[] bytes, double h, double c) in golden)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            (float mh, float mc) = Mirror.Decode(word);
            double designCode22 = Math.Clamp(Math.Floor(h / 0.005 + 0.5) + 2200000, 0, 4194303);
            uint designWord = (uint)designCode22 | ((uint)Math.Floor(c * 1023 + 0.5) << 22);
            bool ok = designWord == word
                      && HeightCodec.Encode(h, c) == word
                      && Math.Abs(mh - h) < 1e-5 && Math.Abs(mc - Math.Floor(c * 1023 + 0.5) / 1023) < 1e-7
                      && Math.Abs(mh - HeightCodec.DecodeHeight(word)) <= 1e-6 && mc == HeightCodec.DecodeCoverage(word);
            goldenOk &= ok;
            notes.Add($"{h:+0.00;-0.00} m -> {mh:F4} m, c {mc:F4}");
        }
        check(goldenOk, "golden vectors: design encode == HeightCodec.Encode == file bytes, GLSL fp32 decode == HeightCodec decode ("
                        + string.Join("; ", notes) + ")");

        var mirror = new Mirror();
        check(!mirror.ReadHeader(out _), "a zeroed atlas has no header: the spliced shader stays stock");

        // Header written by Core, read by the GLSL transcription.
        ClipmapHeader header = DefaultHeader();
        header.Levels[0] = (-1000, 7_000_000, true);
        header.Levels[9] = (3_932_160, 1_998_848, true);
        header.Levels[10] = (int.MaxValue - 5, int.MinValue + 7, false);
        byte[] row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        mirror.WriteHeaderRow(row);
        bool read = mirror.ReadHeader(out Mirror.Header mh2);
        check(read && mh2.MinLevel == 5 && mh2.MaxLevel == 15 && mh2.Face == 3 && mh2.OceanMaxLevel == 12
              && mh2.LevelBias == -0.5f && Math.Abs(mh2.SagK - 0.003f) < 1e-7 && Math.Abs(mh2.SagCapM - 5f) < 1e-6
              && Math.Abs(mh2.OceanD0M - 0.15f) < 1e-6 && Math.Abs(mh2.OceanD1M - 0.8f) < 1e-6,
            $"ClipmapLayout.WriteHeader -> GLSL header read: face {mh2.Face}, L{mh2.MinLevel}..L{mh2.MaxLevel}, bias {mh2.LevelBias}, "
            + $"sag {mh2.SagK} / {mh2.SagCapM} m, ocean d0 {mh2.OceanD0M} d1 {mh2.OceanD1M} max L{mh2.OceanMaxLevel}");

        header.Armed = false;
        ClipmapLayout.WriteHeader(row, header);
        mirror.WriteHeaderRow(row);
        check(!mirror.ReadHeader(out _), "armed bit clear: the GLSL header read returns false (stock)");

        // Level pick: design 1.6 step 3 numbers, and the GLSL fp32 pick against Core's double one.
        float Spacing(double gridM) => (float)(1.138 * gridM / EarthRadiusM);
        double raw = Math.Log2(2.0 / (240 * Spacing(2.22)));
        int l0 = Mirror.LevelForFootprint(Spacing(2.22), 0f, 5, 15);
        int l1 = Mirror.LevelForFootprint(Spacing(2.22), -0.5f, 5, 15);
        int l2 = Mirror.LevelForFootprint(Spacing(4.43), -0.5f, 5, 15);
        check(Math.Abs(raw - 14.36) < 0.01 && l0 == 15 && l1 == 14 && l2 == 13 && Mirror.LevelForFootprint(0f, -0.5f, 5, 15) == 15,
            $"level pick: 2.22 m ring log2 term {raw:F2}, bias 0 -> L{l0}, bias -0.5 -> L{l1}; 4.43 m ring -> L{l2}; spacing 0 -> max");
        int mismatches = 0, nearInteger = 0;
        for (int i = 0; i < 4000; i++)
        {
            double grid = 0.5 * Math.Pow(1.004, i);
            for (int b = -8; b <= 8; b += 2)
            {
                float s = Spacing(grid);
                double exact = Math.Log2(2.0 / (240 * (double)s)) + b / 8.0;
                if (Math.Abs(exact - Math.Round(exact)) < 1e-5)
                {
                    nearInteger++;
                    continue;
                }
                if (Mirror.LevelForFootprint(s, b / 8f, 5, 15) != HeightLevelMath.LevelForVertexSpacing(s, b / 8.0))
                    mismatches++;
            }
        }
        check(mismatches == 0, $"GLSL fp32 level pick == HeightLevelMath.LevelForVertexSpacing over 36k spacings x biases "
                               + $"({mismatches} mismatches, {nearInteger} within 1e-5 of a level boundary skipped)");

        // The plain path's per-face projection against Core's (and so the game's DirectionToCubemap) convention.
        var rng = new Random(77);
        double worstUv = 0;
        bool facesOk = true;
        for (int i = 0; i < 20_000; i++)
        {
            Vec3d d = new Vec3d(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1);
            if (d.Length < 1e-3)
                continue;
            d = d.Normalized();
            int face = CubeMap.DirectionToFaceUv(d, out double u, out double v);
            facesOk &= Mirror.ProjectToFace(d.X, d.Y, d.Z, face, out float mu, out float mv);
            worstUv = Math.Max(worstUv, Math.Max(Math.Abs(mu - u), Math.Abs(mv - v)));
            facesOk &= !Mirror.ProjectToFace(-d.X, -d.Y, -d.Z, face, out _, out _);
        }
        check(facesOk && worstUv < 1e-6, $"plain-path face projection == CubeMap.DirectionToFaceUv on 20k directions (worst {worstUv:E1} uv), opposite side rejected");

        BilinearReplay(check);
        EdgeBlendReplay(check);
        OceanRule(check);
    }

    /// <summary>
    /// A synthetic page made with Core's codec, placed in the L14 tile; the GLSL transcription sampled through the
    /// anchored (hi/lo) path must equal HeightSampling.Bilinear on the page itself.
    /// </summary>
    private static void BilinearReplay(Action<bool, string> check)
    {
        const int level = 14, tile = level - 5, shiftX = 300, shiftY = 400;
        const int ox = 1_718_000, oy = 998_000;
        int size = PageLayout.PageSize;
        byte[] page = new byte[size * size * 4];
        var rng = new Random(909);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double h = 40 * Math.Sin(x / 17.0) + 25 * Math.Cos(y / 11.0) - 30 + rng.NextDouble() * 0.2;
            double c = x < 40 && y < 40 ? 0 : Math.Clamp((x + y - 60) / 120.0, 0, 1);
            HeightCodec.Write(page.AsSpan((y * size + x) * 4, 4), HeightCodec.Encode(h, c));
        }

        var mirror = new Mirror();
        ClipmapHeader header = DefaultHeader();
        header.Levels[tile] = (ox, oy, true);
        byte[] row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        mirror.WriteHeaderRow(row);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            mirror.WriteTexel(tile, x + shiftX, y + shiftY, HeightCodec.Read(page.AsSpan((y * size + x) * 4, 4)));
        mirror.ReadHeader(out Mirror.Header mh);

        double faceTexels = 240.0 * (1 << level);
        double worstH = 0, worstC = 0, worstPlain = 0;
        int samples = 0, covered = 0;
        for (int i = 0; i < 20_000; i++)
        {
            double x = 1.0 + rng.NextDouble() * (size - 2.0), y = 1.0 + rng.NextDouble() * (size - 2.0);
            // window coordinate p = x - 0.5 + shift; face-grid coordinate = p + origin + 0.5
            double u = (x + shiftX + ox) / faceTexels, v = (y + shiftY + oy) / faceTexels;
            float uHi = (float)u, vHi = (float)v;
            float uLo = (float)(u - uHi), vLo = (float)(v - vHi);
            if (!mirror.Sample(mh, level, uHi, vHi, uLo, vLo, false, out float c, out float hm))
                continue;
            HeightSampling.Bilinear(page, x, y, out float hRef, out float cRef);
            samples++;
            worstC = Math.Max(worstC, Math.Abs(c - cRef));
            if (cRef > 1e-3)
            {
                covered++;
                worstH = Math.Max(worstH, Math.Abs(hm - hRef));
            }
            if (mirror.Sample(mh, level, uHi, vHi, 0f, 0f, false, out float cp, out float hp) && cRef > 0.5 && cp > 0.5)
                worstPlain = Math.Max(worstPlain, Math.Abs(hp - hRef));
        }
        check(samples == 20_000 && worstH < 2e-3 && worstC < 1e-5,
            $"fp32 replay vs HeightSampling.Bilinear, synthetic L14 page in the atlas, anchored uv: {samples} samples ({covered} covered), "
            + $"worst |dH| {worstH * 1000:F3} mm, worst |dC| {worstC:E1}");
        Console.WriteLine($"        (plain fp32 uv path, same samples: worst |dH| {worstPlain:F3} m on this field; design accepts about 0.5 m of position)");
    }

    /// <summary>
    /// A fine (L14) and a coarse (L13) window of one smooth field, the coarse one 1 m higher (a stand-in for two
    /// levels that disagree). Walking out of the fine window must fade over ESH_EDGE_BLEND texels, not step.
    /// </summary>
    private static void EdgeBlendReplay(Action<bool, string> check)
    {
        const int fine = 14, coarse = 13;
        double Field(double faceGrid14X, double faceGrid14Y) => 20 * Math.Sin(faceGrid14X / 50.0) + 10 * Math.Cos(faceGrid14Y / 70.0);

        var mirror = new Mirror();
        ClipmapHeader header = DefaultHeader();
        const int fx0 = 2_000_000, fy0 = 2_000_000;
        const int cx0 = fx0 / 2 - 256, cy0 = fy0 / 2 - 256;
        header.Levels[fine - 5] = (fx0, fy0, true);
        header.Levels[coarse - 5] = (cx0, cy0, true);
        byte[] row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        mirror.WriteHeaderRow(row);
        for (int y = 0; y < 1024; y++)
        for (int x = 0; x < 1024; x++)
        {
            mirror.WriteTexel(fine - 5, x, y, HeightCodec.Encode(Field(fx0 + x + 0.5, fy0 + y + 0.5), 1.0));
            mirror.WriteTexel(coarse - 5, x, y, HeightCodec.Encode(Field(2 * (cx0 + x + 0.5), 2 * (cy0 + y + 0.5)) + 1.0, 1.0));
        }
        mirror.ReadHeader(out Mirror.Header mh);

        double faceTexels = 240.0 * (1 << fine);
        double worstStep = 0, firstOff = double.NaN, lastOff = double.NaN;
        double prev = double.NaN;
        bool allSampled = true;
        double y14 = fy0 + 500.25;
        for (double x14 = fx0 + 900; x14 < fx0 + 1100; x14 += 0.25)
        {
            double u = x14 / faceTexels, v = y14 / faceTexels;
            float uHi = (float)u, vHi = (float)v;
            if (!mirror.Sample(mh, fine, uHi, vHi, (float)(u - uHi), (float)(v - vHi), true, out _, out float h))
            {
                allSampled = false;
                break;
            }
            double off = h - Field(x14, y14);
            if (double.IsNaN(firstOff))
                firstOff = off;
            lastOff = off;
            if (!double.IsNaN(prev))
                worstStep = Math.Max(worstStep, Math.Abs(off - prev));
            prev = off;
        }
        check(allSampled && Math.Abs(firstOff) < 0.05 && Math.Abs(lastOff - 1.0) < 0.05 && worstStep < 0.02,
            $"edge blend: walking out of the L14 window onto an L13 window 1 m higher, offset {firstOff:F3} -> {lastOff:F3} m, "
            + $"worst step {worstStep * 1000:F1} mm per 1/4 texel (a hard switch would be 1000 mm)");
    }

    private static void OceanRule(Action<bool, string> check)
    {
        var h = new Mirror.Header { OceanD0M = 0.15f, OceanD1M = 0.8f };
        float deepFull = Mirror.OceanShore(h, 1.0f, -5f, 1f, 1f);       // stock says land, layer says sea
        float landFull = Mirror.OceanShore(h, 1.0f, 3f, 1f, 0f);        // stock says sea, layer says land
        float deepRing = Mirror.OceanShore(h, 0.5f, -5f, 1f, 1f);       // blend ring, layer says sea: stock decides
        float landRing = Mirror.OceanShore(h, 0.5f, 3f, 1f, 0f);        // blend ring, layer says land: half weight
        check(deepFull < 1e-6 && Math.Abs(landFull - 1) < 1e-6 && Math.Abs(deepRing - 1) < 1e-6 && Math.Abs(landRing - 0.5f) < 1e-6,
            $"ocean mask rule (5.4 step 4): full cover sea {deepFull:F3}, full cover land {landFull:F3}, ring sea {deepRing:F3}, ring land {landRing:F3}");
    }

    // ---- ProceduralModifiers.comp ----

    private sealed record Variant(string Name, (string, string)[] Defines, bool SkipColorOnly);

    // The six Decal pipelines of design 1.1, each with the macros its stock builder adds, in the order it adds them.
    private static readonly Variant[] Variants =
    [
        new("TERRAIN", [("TERRAIN", "")], false),
        new("GROUND_CLUTTER", [("GROUND_CLUTTER", ""), ("MESH_DATA_SET", "2"), ("PLANET_TEXTURE_SET", "2")], false),
        new("GROUND_CLUTTER_COLLISIONS", [("GROUND_CLUTTER", ""), ("MESH_DATA_SET", "2"), ("PLANET_TEXTURE_SET", "2"), ("GROUND_CLUTTER_COLLISIONS", ""), ("SPARSE_TEXTURES_SET", "6")], false),
        new("PLANET_HEIGHT_BAKER", [("PLANET_HEIGHT_BAKER", ""), ("MESH_DATA_SET", "2"), ("PLANET_TEXTURE_SET", "2")], true),
        new("PLANET_HEIGHT_BAKER sparse", [("PLANET_HEIGHT_BAKER", ""), ("MESH_DATA_SET", "2"), ("PLANET_TEXTURE_SET", "2"), ("SPARSE_TEXTURES_SET", "5")], true),
        new("MAP", [("MAP", ""), ("MESH_DATA_SET", "2"), ("PLANET_TEXTURE_SET", "2")], false),
    ];

    private static (string, string)[] With(Variant v, string modifierMacro)
    {
        // The stock builders add MODIFIER_x before the collision / sparse extras.
        var list = new List<(string, string)>();
        int extras = v.Name switch { "GROUND_CLUTTER_COLLISIONS" => 2, "PLANET_HEIGHT_BAKER sparse" => 1, _ => 0 };
        list.AddRange(v.Defines.Take(v.Defines.Length - extras));
        list.Add((modifierMacro, ""));
        list.AddRange(v.Defines.Skip(v.Defines.Length - extras));
        return [.. list];
    }

    private static void SpliceModifiers(Options options, string library, Action<bool, string> check)
    {
        string path = Path.GetFullPath(Path.Combine(options.KsaDir, "Content", "Core", HeightPatch.CoreRelativePath));
        string stock = File.ReadAllText(path);
        SpliceResult r = HeightPatch.Build(stock, library);
        check(r.Ok, "ProceduralModifiers.comp: both anchors (Modifiers include, decal lutId line) found exactly once"
                    + (r.Ok ? "" : ": " + string.Join("; ", r.Errors)));
        if (!r.Ok)
            return;
        string s = r.Source!;
        int lib = s.IndexOf("// ---- EarthStream heights (begin) ----", StringComparison.Ordinal);
        int include = s.IndexOf("#include \"Modifiers.glsl\"", StringComparison.Ordinal);
        int dispatch = s.IndexOf(HeightPatch.DispatchLine, StringComparison.Ordinal);
        int elif = s.IndexOf("#elif defined (MODIFIER_DECAL)", StringComparison.Ordinal);
        int lut = s.IndexOf("int lutId = mod.intParam1;", StringComparison.Ordinal);
        int next = s.IndexOf("#elif defined (MODIFIER_DUNES)", StringComparison.Ordinal);
        check(include < lib && elif > 0 && elif < dispatch && dispatch < lut && lut < next
              && s.Substring(include, lib - include).Contains("#if defined (MODIFIER_DECAL)"),
            "library sits after the include inside #if defined (MODIFIER_DECAL); dispatch line opens the stock decal branch");

        string removed = s;
        foreach (SpliceAnchor a in HeightPatch.Anchors(library))
            removed = removed.Replace(a.Insert.Replace("\r\n", "\n") + "\n", "");
        check(removed == stock.Replace("\r\n", "\n"), "removing the two inserts gives the stock text back (the splice only adds)");

        Assembly ksa = Assembly.LoadFrom(Path.Combine(options.KsaDir, "KSA.dll"));
        Type? renderData = FindType(ksa, "ProceduralModifiersRenderData");
        Type? modType = renderData?.GetNestedType("ModifierType");
        MethodInfo? colorOnly = renderData?.GetMethod("IsColorOnly", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (modType == null || colorOnly == null)
        {
            check(false, "ProceduralModifiersRenderData.ModifierType and IsColorOnly exist");
            return;
        }
        // Every stock builder loops i = 0..14 over (ModifierType)i; the enum carries one more, non-pipeline member.
        string[] types = [.. Enumerable.Range(0, 15).Select(i => Enum.ToObject(modType, i).ToString()!)];
        string extra = string.Join(", ", Enum.GetNames(modType).Except(types));
        check(types.All(t => Enum.IsDefined(modType, t)) && Convert.ToInt32(Enum.Parse(modType, "Decal")) == 4,
            $"ModifierType 0..14 are all named (the 15 pipelines per builder) and Decal == 4; other members: {(extra.Length == 0 ? "none" : extra)}");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (Variant v in Variants)
        {
            int identical = 0, compiled = 0, skipped = 0;
            var differs = new List<string>();
            foreach (string t in types)
            {
                object value = Enum.Parse(modType, t);
                if (v.SkipColorOnly && (bool)colorOnly.Invoke(null, [value])!)
                {
                    skipped++;
                    continue;
                }
                string macro = "MODIFIER_" + t.ToUpperInvariant();
                (string, string)[] defines = With(v, macro);
                ShaderCompileResult stockResult = GameShaderCompiler.CompileCompute(stock, path, false, defines);
                ShaderCompileResult ours = GameShaderCompiler.CompileCompute(s, path, false, defines);
                if (macro == HeightPatch.DecalMacro)
                {
                    check(stockResult.Ok && ours.Ok && !ours.Spirv.AsSpan().SequenceEqual(stockResult.Spirv),
                        $"{v.Name} Decal: stock and spliced compile ({ours.Status}, {ours.SpirvBytes} bytes SPIR-V vs {stockResult.SpirvBytes} stock)"
                        + (ours.Ok ? "" : "\n" + ours.Messages));
                    ShaderCompileResult rq = GameShaderCompiler.CompileCompute(s, path, true, defines);
                    check(rq.Ok, $"{v.Name} Decal spliced, rayQueries=on: {rq.Status}" + (rq.Ok ? "" : "\n" + rq.Messages));
                    continue;
                }
                if (!stockResult.Ok)
                {
                    differs.Add($"{t} (stock does not compile: {stockResult.Status})");
                    continue;
                }
                compiled++;
                if (ours.Ok && ours.Spirv.AsSpan().SequenceEqual(stockResult.Spirv))
                    identical++;
                else
                    differs.Add(t);
            }
            check(differs.Count == 0, $"{v.Name}: {identical}/{compiled} other modifier types give byte-identical SPIR-V spliced vs stock"
                                      + (skipped > 0 ? $" ({skipped} colour-only types not built by the game)" : "")
                                      + (differs.Count == 0 ? "" : ": differ " + string.Join(", ", differs)));
        }
        Console.WriteLine($"        ({watch.Elapsed.TotalSeconds:F1} s of ProceduralModifiers compiles)");

        Probe(path, check);
    }

    private static void Probe(string path, Action<bool, string> check)
    {
        // Each variant's Decal options must fail the MODIFIER_DECAL probe, a non-Decal type must not, and the six
        // variant probes must tell the six pipelines apart.
        var signatures = new HashSet<string>();
        bool allFail = true, namesOk = true;
        foreach (Variant v in Variants)
        {
            (string, string)[] decal = With(v, HeightPatch.DecalMacro);
            ShaderCompileResult p = GameShaderCompiler.CompileCompute(HeightPatch.ProbeSource(HeightPatch.DecalMacro), path, false, decal);
            allFail &= !p.Ok && p.Messages.Contains("ESH_DECAL");
            string sig = string.Concat(HeightPatch.VariantMacros.Select(m =>
                GameShaderCompiler.CompileCompute(HeightPatch.ProbeSource(m), path, false, decal).Ok ? "0" : "1"));
            signatures.Add(sig);
            namesOk &= sig[Array.IndexOf(HeightPatch.VariantMacros, v.Defines[0].Item1)] == '1';
        }
        ShaderCompileResult simplex = GameShaderCompiler.CompileCompute(HeightPatch.ProbeSource(HeightPatch.DecalMacro), path, false,
            With(Variants[0], "MODIFIER_SIMPLEX"));
        check(allFail && simplex.Ok, "probe: the MODIFIER_DECAL probe fails to compile (#error ESH_DECAL) under all six Decal option sets and compiles under MODIFIER_SIMPLEX");
        check(signatures.Count == Variants.Length && namesOk, $"probe: the {HeightPatch.VariantMacros.Length} variant probes give {signatures.Count} distinct signatures for the six Decal pipelines");

        // Design 1.5 assumed [I] that #error surfaces as "ShaderException" through ShaderModuleUtils.FromString. Only
        // the compile half can run without a device (null here), so the call must throw before it needs one; the
        // type it throws is what the G4 prefix has to catch.
        Exception? thrown = null;
        try
        {
            using CompileOptions decalOptions = ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback();
            decalOptions.AddMacroDefinition("MODIFIER_DECAL"u8, ReadOnlySpan<byte>.Empty);
            ShaderModuleUtils.FromString(null!, Encoding.UTF8.GetBytes(HeightPatch.ProbeSource(HeightPatch.DecalMacro)),
                VkShaderStageFlags.ComputeBit, decalOptions, NativeText.Utf8Z(path));
        }
        catch (Exception e)
        {
            thrown = e;
        }
        var chain = new List<string>();
        for (Type? t = thrown?.GetType(); t != null && t != typeof(object); t = t.BaseType)
            chain.Add(t.FullName ?? t.Name);
        check(thrown is ShaderCompilationException && thrown.Message.Contains("ESH_DECAL"),
            $"ShaderModuleUtils.FromString on the failing MODIFIER_DECAL probe throws before touching the device: "
            + (thrown == null ? "nothing thrown" : string.Join(" : ", chain)));
    }

    // ---- Ocean.frag ----

    private static void SpliceOcean(Options options, string library, Action<bool, string> check)
    {
        string path = Path.GetFullPath(Path.Combine(options.KsaDir, "Content", "Core", OceanFragPatch.CoreRelativePath));
        string stock = File.ReadAllText(path);
        SpliceResult r = OceanFragPatch.Build(stock, library);
        check(r.Ok, "Ocean.frag: both anchors (OceanRefraction include, GetShoreFilterFade statement) found exactly once"
                    + (r.Ok ? "" : ": " + string.Join("; ", r.Errors)));
        if (!r.Ok)
            return;
        string s = r.Source!;
        int shore = s.IndexOf(OceanFragPatch.ShoreAnchor, StringComparison.Ordinal);
        int call = s.IndexOf(OceanFragPatch.ShoreLine, StringComparison.Ordinal);
        int vessel = s.IndexOf("if (terrainAltitude > 0.5 * SHORE_FILTER_ALTITUDE", StringComparison.Ordinal);
        int water = s.IndexOf("GetWaterScatteringAndTransmittance(terrainDistance", StringComparison.Ordinal);
        check(shore < call && call < vessel && vessel < water,
            "EsOceanShore runs after GetShoreFilterFade and before the stock vessel exception and the scattering call");

        foreach (bool rq in new[] { false, true })
        {
            ShaderCompileResult stockResult = GameShaderCompiler.CompileFragment(stock, path, rq);
            ShaderCompileResult ours = GameShaderCompiler.CompileFragment(s, path, rq);
            check(stockResult.Ok && ours.Ok, $"Ocean.frag rayQueries={(rq ? "on" : "off")}: stock {stockResult.Status}, spliced {ours.Status} "
                                             + $"({ours.SpirvBytes} bytes SPIR-V vs {stockResult.SpirvBytes})" + (ours.Ok ? "" : "\n" + ours.Messages));
        }
    }

    /// <summary>Design 5.4: the handle rides in frameTangent.w, so no shader of the game may read that component.</summary>
    private static void FrameTangentUnread(Options options, Action<bool, string> check)
    {
        string content = Path.Combine(options.KsaDir, "Content");
        var readers = new List<string>();
        int uses = 0, files = 0;
        foreach (string file in Directory.EnumerateFiles(content, "*", SearchOption.AllDirectories)
                     .Where(f => Regex.IsMatch(f, @"\.(glsl|frag|vert|comp|tesc|tese|geom|rgen|rchit|rmiss|rahit|mesh|task|hlsl)$", RegexOptions.IgnoreCase)))
        {
            files++;
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (Match m in Regex.Matches(lines[i], @"frameTangent\b(\s*\.\s*(\w+)|\s*\[)?", RegexOptions.IgnoreCase))
                {
                    if (lines[i].TrimStart().StartsWith("vec4", StringComparison.Ordinal) && !m.Groups[1].Success)
                        continue; // the declaration in OceanData.glsl
                    uses++;
                    string swizzle = m.Groups[2].Value;
                    bool safe = m.Groups[1].Success && swizzle.Length > 0 && Regex.IsMatch(swizzle, "^[xyzrgbstp]+$");
                    if (!safe)
                        readers.Add($"{Path.GetRelativePath(content, file)}:{i + 1}");
                }
            }
        }
        check(readers.Count == 0 && uses > 0, $"no shader under Content reads frameTangent.w ({uses} uses in {files} shader files, all .xyz-style)"
                                              + (readers.Count == 0 ? "" : ": " + string.Join(", ", readers)));
    }

    // ---- Hook targets (design 1.2, 5.4, 5.5) ----

    private static Type[] AllTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return [.. e.Types.OfType<Type>()];
        }
    }

    private static Type? FindType(Assembly asm, string name)
    {
        Type[] all = AllTypes(asm);
        return all.FirstOrDefault(t => t.Name == name && !t.IsNested) ?? all.FirstOrDefault(t => t.Name == name);
    }

    private static string Params(MethodBase? m) =>
        m == null ? "missing" : string.Join(", ", m.GetParameters().Select(p => (p.IsIn ? "in " : "") + p.ParameterType.Name.TrimEnd('&')));

    private static void HookTargets(Options options, Action<bool, string> check)
    {
        const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        string ksaPath = Path.Combine(options.KsaDir, "KSA.dll");
        Assembly ksa = Assembly.LoadFrom(ksaPath);

        // G1
        Type? terrain = FindType(ksa, "CelestialTerrain");
        MethodInfo? setup = terrain?.GetMethod("SetupModifierRenderData", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        FieldInfo? template = terrain?.GetField("_template", All);
        bool Member(Type? t, string name) => t != null && (t.GetProperty(name) != null || t.GetField(name) != null);
        check(terrain is { IsSealed: true } && setup != null && template != null
              && Member(template.FieldType, "Id") && Member(template.FieldType, "TerrainReference"),
            $"G1 CelestialTerrain (sealed) .SetupModifierRenderData() public; _template is {template?.FieldType.Name ?? "missing"} with Id and TerrainReference");
        PropertyInfo? mrd = terrain?.GetProperty("ModifiersRenderData", All);
        FieldInfo? mrdField = terrain?.GetField("ModifiersRenderData", All);
        check(mrd != null || mrdField != null, "G1 CelestialTerrain.ModifiersRenderData exists");

        // G2
        Type? modRef = FindType(ksa, "ModifierReference");
        MethodInfo? toRender = modRef?.GetMethod("ToRenderData", All);
        MethodInfo? onLoad = modRef?.GetMethod("OnDataLoad", All);
        MethodInfo? evaluate = modRef?.GetMethod("Evaluate", All);
        check(modRef is { IsPublic: true, IsAbstract: false } && modRef.GetConstructor(Type.EmptyTypes) != null
              && toRender is { IsVirtual: true } && onLoad is { IsVirtual: true } && evaluate is { IsVirtual: true },
            $"G2 ModifierReference: public concrete, parameterless ctor, virtual ToRenderData({Params(toRender)}), OnDataLoad({Params(onLoad)}), Evaluate({Params(evaluate)})");

        // G3 / G5
        Type? renderer = FindType(ksa, "PlanetRenderer");
        check(renderer?.GetConstructors(All & ~BindingFlags.Static).Length == 1, "G3 PlanetRenderer has exactly one instance constructor");
        check(Params(renderer?.GetMethod("OnPreRender", All)) == "ReadOnlySpan`1, CommandBuffer, Int32", "G5 PlanetRenderer.OnPreRender(ReadOnlySpan<IViewport>, CommandBuffer, int)");

        // G4
        MethodInfo? build = FindType(ksa, "ComputePipelineWrapper")?.GetMethods(All).FirstOrDefault(m => m.Name == "BuildPipeline" && m.GetParameters().Length == 5);
        string buildSig = build == null ? "missing" : string.Join(", ", build.GetParameters().Select(p => Nullable.GetUnderlyingType(p.ParameterType) is { } u ? u.Name + "?" : p.ParameterType.Name));
        check(build is { IsStatic: true } && buildSig is "VkPipelineLayout, ShaderReference, Renderer, VkSpecializationInfo?, CompileOptions"
                  or "VkPipelineLayout, ShaderReference, Renderer, VkSpecializationInfo?, CompileOptions?",
            $"G4 ComputePipelineWrapper.BuildPipeline({buildSig})");

        // G6
        MethodInfo? solvers = FindType(ksa, "Universe")?.GetMethod("ApplyVehicleSolvers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
        check(solvers != null, "G6 Universe.ApplyVehicleSolvers() static");

        // G1 helpers named in the design
        Type? terrainRef = template?.FieldType.GetProperty("TerrainReference")?.PropertyType ?? template?.FieldType.GetField("TerrainReference")?.FieldType;
        Type? procMods = terrainRef?.GetProperty("ProceduralModifiers")?.PropertyType ?? terrainRef?.GetField("ProceduralModifiers")?.FieldType;
        check(terrainRef?.GetMethod("ProcessModifiers", Type.EmptyTypes) != null && procMods != null
              && (procMods.GetProperty("Modifiers") != null || procMods.GetField("Modifiers") != null),
            $"G1 {terrainRef?.Name ?? "TerrainReference"}.ProcessModifiers() and .ProceduralModifiers.Modifiers exist");
        Type? settings = FindType(ksa, "GameSettings");
        check(settings?.GetMethod("GenerateGroundClutter", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)?.ReturnType == typeof(bool),
            "GameSettings.GenerateGroundClutter() static bool");

        // Ocean hooks (5.4)
        Type? ocean = FindType(ksa, "OceanRenderer");
        check(ocean?.GetConstructors(All & ~BindingFlags.Static).Length == 1, "OceanRenderer has exactly one instance constructor (ocean swap prefix)");
        MethodInfo? tangent = FindType(ksa, "OceanRenderData")?.GetMethod("UpdateTangentFrameData", All);
        check(Params(tangent) == "double3, Int32, doubleQuat, doubleQuat, float4x4", $"OceanRenderData.UpdateTangentFrameData({Params(tangent)})");
        FieldInfo? frameTangent = FindType(ksa, "DynamicOceanData")?.GetField("FrameTangent");
        check(frameTangent?.FieldType.Name == "float4", $"DynamicOceanData.FrameTangent is float4 ({frameTangent?.FieldType.Name ?? "missing"})");
        bool bindView = AllTypes(ksa).Any(t => t.GetMethods(All).Any(m => m.Name == "BindTexture" && Params(m) == "VkImageView, VkImageLayout"));
        check(bindView, "a BindTexture(VkImageView, VkImageLayout) overload exists (bindless registration of the atlas view)");

        // O1-O3 (5.5)
        Type? env = FindType(ksa, "PhysicsEnvironment");
        MethodInfo? recompute = env?.GetMethod("RecomputePositionalValues", All);
        check(env is { IsValueType: true } && Params(recompute) == "double3, double3, in VehicleProperties",
            $"O1 PhysicsEnvironment (struct).RecomputePositionalValues({Params(recompute)})");
        bool inlining = recompute != null && (recompute.MethodImplementationFlags & MethodImplAttributes.AggressiveInlining) != 0;
        int il = recompute?.GetMethodBody()?.GetILAsByteArray()?.Length ?? -1;
        check(recompute != null && !inlining, $"O1 RecomputePositionalValues has no AggressiveInlining (IL size {il} bytes)");
        string[] oceanFields = ["OceanRadius", "OceanVolume", "OceanSurfaceArea"];
        check(env != null && oceanFields.All(f => env.GetField(f, All) != null || env.GetProperty(f, All) != null),
            "O1 PhysicsEnvironment has OceanRadius, OceanVolume, OceanSurfaceArea");
        check(Params(ocean?.GetMethod("GetOceanHeightAtPositionCcf", All)) == "Celestial, double3", "O2 OceanRenderer.GetOceanHeightAtPositionCcf(Celestial, double3)");
        check(Params(ocean?.GetMethod("RenderUnderwater", All)) == "Celestial, CommandBuffer, IViewport, Int32", "O3 OceanRenderer.RenderUnderwater(Celestial?, CommandBuffer, IViewport, int)");
        Type? situation = AllTypes(ksa).FirstOrDefault(t => t.IsEnum && t.Name == "Situation" && Enum.GetUnderlyingType(t) == typeof(byte));
        object? floating = situation != null && Enum.IsDefined(situation, "Floating") ? Enum.Parse(situation, "Floating") : null;
        check(floating != null && Convert.ToByte(floating) == 5, $"(byte)Situation.Floating == 5 ({(floating == null ? "missing" : Convert.ToByte(floating))})");

        check(FindType(ksa, "Celestial")?.GetMethod("DebugDrawTerrainHeight", All) != null, "Celestial.DebugDrawTerrainHeight exists");

        // KSA.dll IL-only (5.5): no caller holds a precompiled inlined copy of the O1 target.
        using var pe = new PEReader(File.OpenRead(ksaPath));
        CorHeader? cor = pe.PEHeaders.CorHeader;
        bool ilOnly = cor != null && (cor.Flags & CorFlags.ILOnly) != 0 && cor.ManagedNativeHeaderDirectory.Size == 0;
        check(ilOnly, $"KSA.dll is IL-only, not ReadyToRun (CorFlags {cor?.Flags}, managed native header {cor?.ManagedNativeHeaderDirectory.Size ?? -1} bytes)");
    }

    // ---- config keys (design 10.5) ----

    private static void Config(Options options, Action<bool, string> check)
    {
        var warnings = new List<string>();
        EarthStreamConfig shipped = EarthStreamConfig.Parse(File.ReadAllText(Path.Combine(options.ModDir, "mod.toml")), warnings);
        check(warnings.Count == 0 && !shipped.Heights && !shipped.Effective().Heights
              && shipped.HeightsPyramidPath == Path.Combine(shipped.DataRoot, "pyramid_h1") && shipped.PyramidPath != shipped.HeightsPyramidPath
              && shipped.HeightsOceanMask && shipped.HeightsOceanContactFix && shipped.HeightsOceanQueryFix && shipped.HeightsUnderwaterFix
              && shipped.HeightsSagK == 0.003f && shipped.HeightsSagCapM == 5f && shipped.HeightsOceanMaskD0M == 0.15f && shipped.HeightsOceanMaskD1M == 0.8f
              && shipped.HeightsLevelBias == -0.5f && !shipped.HeightsDebugTint && !shipped.HeightsDebugMarkers,
            $"mod.toml ships heights = false with the defaults of design 10.5 (heights root {shipped.HeightsPyramidPath}, imagery root {shipped.PyramidPath})"
            + (warnings.Count > 0 ? ": " + string.Join("; ", warnings) : ""));

        EarthStreamConfig defaults = new();
        check(defaults with { DataRoot = shipped.DataRoot, Pyramid = shipped.Pyramid } is var d
              && d.Heights == shipped.Heights && d.HeightsPyramidPath == shipped.HeightsPyramidPath && d.HeightsOceanMask == shipped.HeightsOceanMask
              && d.HeightsOceanContactFix == shipped.HeightsOceanContactFix && d.HeightsOceanQueryFix == shipped.HeightsOceanQueryFix
              && d.HeightsUnderwaterFix == shipped.HeightsUnderwaterFix && d.HeightsSagK == shipped.HeightsSagK && d.HeightsSagCapM == shipped.HeightsSagCapM
              && d.HeightsOceanMaskD0M == shipped.HeightsOceanMaskD0M && d.HeightsOceanMaskD1M == shipped.HeightsOceanMaskD1M
              && d.HeightsLevelBias == shipped.HeightsLevelBias && d.HeightsDebugTint == shipped.HeightsDebugTint && d.HeightsDebugMarkers == shipped.HeightsDebugMarkers,
            "the heights keys in mod.toml equal the built-in defaults (a missing key changes nothing)");

        warnings.Clear();
        EarthStreamConfig on = EarthStreamConfig.Parse(
            "[EarthStream]\nheights = true\nheightsPyramid = 'E:\\h'\nheightsOceanMask = false\nheightsOceanContactFix = false\nheightsOceanQueryFix = false\n"
            + "heightsUnderwaterFix = false\nheightsSagK = 0.01\nheightsSagCapM = 2\nheightsOceanMaskDepthM = [1.5, 4]\nheightsLevelBias = 0\n"
            + "heightsDebugTint = true\nheightsDebugMarkers = true\n", warnings);
        check(warnings.Count == 0 && on.Heights && on.HeightsPyramidPath == @"E:\h" && !on.HeightsOceanMask && !on.HeightsOceanContactFix
              && !on.HeightsOceanQueryFix && !on.HeightsUnderwaterFix && on.HeightsSagK == 0.01f && on.HeightsSagCapM == 2f
              && on.HeightsOceanMaskD0M == 1.5f && on.HeightsOceanMaskD1M == 4f && on.HeightsLevelBias == 0f && on.HeightsDebugTint && on.HeightsDebugMarkers,
            "all twelve heights keys parse (heights, heightsPyramid, the mask and the three fixes, sag, mask depths, bias, tint, markers)");
        check(!(on with { SafeMode = true }).Effective().Heights, "safe mode switches heights off whatever mod.toml says");

        warnings.Clear();
        EarthStreamConfig bad = EarthStreamConfig.Parse(
            "[EarthStream]\nheights = 1\nheightsSagK = 9\nheightsSagCapM = 99\nheightsOceanMaskDepthM = [2, 1]\nheightsLevelBias = -9\n", warnings);
        check(warnings.Count == 2 && !bad.Heights && bad.HeightsSagK == 0.1275f && bad.HeightsSagCapM == 25.5f
              && bad.HeightsOceanMaskD0M == 0.15f && bad.HeightsOceanMaskD1M == 0.8f && bad.HeightsLevelBias == -4f,
            "bad heights values: a non-boolean and reversed mask depths keep their defaults with a warning; sag and bias clamp to what the header can carry");

        // Every value must survive the atlas header's bytes (design 1.4).
        var header = new ClipmapHeader
        {
            Armed = true, WindowFace = 3, OceanMaxLevel = 12, LevelBias = shipped.HeightsLevelBias, SagK = shipped.HeightsSagK,
            SagCapM = shipped.HeightsSagCapM, OceanD0M = shipped.HeightsOceanMaskD0M, OceanD1M = shipped.HeightsOceanMaskD1M,
        };
        byte[] row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        var mirror = new Mirror();
        mirror.WriteHeaderRow(row);
        check(mirror.ReadHeader(out Mirror.Header mh) && mh.LevelBias == -0.5f && Math.Abs(mh.SagK - 0.003f) < 1e-6f && Math.Abs(mh.SagCapM - 5f) < 1e-5f
              && Math.Abs(mh.OceanD0M - 0.15f) < 1e-6f && Math.Abs(mh.OceanD1M - 0.8f) < 1e-6f,
            $"the shipped heights values round-trip through the header as the shader reads it (bias {mh.LevelBias}, sag {mh.SagK} cap {mh.SagCapM} m, mask {mh.OceanD0M}/{mh.OceanD1M} m)");
    }

    // ---- real pages: Core's composer into the atlas, read back as the shader reads it ----

    /// <summary>
    /// The whole CPU-to-GPU chain on D's bake: the windows <see cref="ClipmapWindows"/> plans for a camera over the pad,
    /// composed by <see cref="ClipmapComposer"/> into a CPU copy of the atlas, read back with the fp32 transcription of
    /// the shader and compared with <see cref="HeightField.TrySample"/> (what physics gets). The two must agree where
    /// the window's level is the finest on disk; elsewhere the difference is the pyramid's own residual, which is
    /// printed, not gated.
    /// </summary>
    private static void RealPages(Action<bool, string> check)
    {
        const string layerDir = @"D:\KSAData\pyramid_h1\starbase_heights";
        if (!Directory.Exists(layerDir))
        {
            Console.WriteLine($"  SKIP  real-page fp32 replay: {layerDir} not on disk yet (package D's bake)");
            return;
        }

        using PackLayer pack = PackLayer.Open(layerDir);
        HeightLayerSet layers = HeightLayerSet.Open([pack]);
        using var store = new HeightPageStore(layers);
        store.LoadPinned();
        var field = new HeightField(layers, store) { Active = true };
        var composer = new ClipmapComposer(layers, store);

        // The landmark of the repo's scenarios (Starbase OLM-A).
        Vec3d pad = CubeMap.LatLonToDirection(25.996144, -97.154416);
        int face = CubeMap.DirectionToFaceUv(pad, out double padU, out double padV);
        ClipmapPlan plan = ClipmapWindows.Plan(layers, face, padU, padV, null);
        bool padSampled = field.TrySample(pad, out float padH, out float padC);
        int anchored = plan.Levels.Count(l => l.Anchored);
        check(plan.WindowFace == face && plan.CameraOnWindowFace && plan.Jump && padSampled && padC >= 0.999f && padH is > 2.5f and < 3.3f
              && field.FinestLevelAt(pad) == 15 && store.PinnedPages > 0,
            $"real layer opens: L{layers.MinLevel}..L{layers.MaxLevel}, {store.PinnedPages} pinned pages, window face {plan.WindowFace}, "
            + $"{anchored} anchored level(s); the pad reads {padH:F3} m at coverage {padC:F3}, finest level L{field.FinestLevelAt(pad)}");
        check(plan.Levels[0].Anchored && plan.Levels[1].Anchored && plan.Levels[2].Anchored && !plan.Levels[3].Anchored,
            "on the real coverage L5, L6 and L7 are anchored on the region and L8 follows the camera (design 4.1)");

        var mirror = new Mirror();
        ClipmapHeader header = DefaultHeader();
        header.WindowFace = plan.WindowFace;
        header.MinLevel = layers.MinLevel;
        header.MaxLevel = layers.MaxLevel;
        byte[] tile = new byte[ClipmapLayout.TileBytes];
        int composed = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int n = 0; n < ClipmapLayout.LevelCount; n++)
        {
            int level = ClipmapLayout.MinLevel + n;
            var w = plan.Levels[n];
            bool covered = composer.ComposeTile(level, plan.WindowFace, w.OriginX, w.OriginY, tile, pinnedOnly: false);
            header.Levels[n] = (w.OriginX, w.OriginY, covered);
            if (!covered)
                continue;
            composed++;
            (int tx, int ty) = ClipmapLayout.TileOrigin(ClipmapLayout.TileForLevel(level));
            for (int y = 0; y < ClipmapLayout.TileSize; y++)
                Buffer.BlockCopy(tile, y * ClipmapLayout.TileSize * 4, mirror.Atlas, ((ty + y) * Mirror.W + tx) * 4, ClipmapLayout.TileSize * 4);
        }
        double composeMs = sw.Elapsed.TotalMilliseconds;
        byte[] row = new byte[ClipmapLayout.HeaderRowBytes];
        ClipmapLayout.WriteHeader(row, header);
        mirror.WriteHeaderRow(row);
        check(composed == ClipmapLayout.LevelCount && mirror.ReadHeader(out Mirror.Header mh),
            $"all {ClipmapLayout.LevelCount} windows over the pad compose with coverage ({composeMs:F0} ms for the eleven tiles, IO included; "
            + $"{store.ComposerPages} pages in the composer cache, {store.CachedPages} in the physics LRU)");
        mirror.ReadHeader(out mh);

        // The jump compose must not touch the disk and must give the same L9 tile: L5..L9 are pinned.
        byte[] pinnedTile = new byte[ClipmapLayout.TileBytes];
        int jump = HeightPageStore.PinnedMaxLevel - ClipmapLayout.MinLevel;
        long syncBefore = store.SyncLoads;
        composer.ComposeTile(HeightPageStore.PinnedMaxLevel, plan.WindowFace, plan.Levels[jump].OriginX, plan.Levels[jump].OriginY, pinnedTile, pinnedOnly: false);
        composer.ComposeTile(HeightPageStore.PinnedMaxLevel, plan.WindowFace, plan.Levels[jump].OriginX, plan.Levels[jump].OriginY, tile, pinnedOnly: true);
        check(tile.AsSpan().SequenceEqual(pinnedTile) && store.SyncLoads == syncBefore,
            $"the L{HeightPageStore.PinnedMaxLevel} jump tile composed from pinned pages only is byte-equal to the full compose");

        var rng = new Random(4242);
        double worstH = 0, worstC = 0, worstCoarseH = 0;
        int strict = 0, coarse = 0, uncovered = 0, missed = 0;
        int[] perLevel = new int[ClipmapLayout.LevelCount];
        for (int n = 0; n < ClipmapLayout.LevelCount; n++)
        {
            int level = ClipmapLayout.MinLevel + n;
            double faceTexels = HeightLevelMath.FaceTexels(level);
            var w = plan.Levels[n];
            for (int i = 0; i < 4000; i++)
            {
                // Well inside the window, so the shader's walk to coarser levels cannot start.
                double u = (w.OriginX + 40 + rng.NextDouble() * 940) / faceTexels, v = (w.OriginY + 40 + rng.NextDouble() * 940) / faceTexels;
                if (u <= 0 || v <= 0 || u >= 1 || v >= 1)
                    continue;
                Vec3d dir = CubeMap.FaceUvToDirection(plan.WindowFace, u, v);
                if (!field.TrySample(dir, out float hRef, out float cRef))
                {
                    uncovered++;
                    continue;
                }
                // DirectionToFaceUv of that direction is what TrySample used; give the shader the same point.
                CubeMap.DirectionToFaceUv(dir, out double su, out double sv);
                float uHi = (float)su, vHi = (float)sv;
                if (!mirror.Sample(mh, level, uHi, vHi, (float)(su - uHi), (float)(sv - vHi), false, out float c, out float h))
                {
                    missed++;
                    continue;
                }
                // All four taps must come from pages of this level: at a level-availability border the page's gutter
                // holds this level's data while the window's next block is an upsampled coarser page.
                double t = 1.5 / faceTexels;
                bool own = field.FinestLevelAt(dir) == level
                           && field.FinestLevelAt(CubeMap.FaceUvToDirection(plan.WindowFace, u - t, v - t)) == level
                           && field.FinestLevelAt(CubeMap.FaceUvToDirection(plan.WindowFace, u + t, v - t)) == level
                           && field.FinestLevelAt(CubeMap.FaceUvToDirection(plan.WindowFace, u - t, v + t)) == level
                           && field.FinestLevelAt(CubeMap.FaceUvToDirection(plan.WindowFace, u + t, v + t)) == level;
                if (own)
                {
                    strict++;
                    perLevel[n]++;
                    worstC = Math.Max(worstC, Math.Abs(c - cRef));
                    if (cRef > 1e-3)
                        worstH = Math.Max(worstH, Math.Abs(h - hRef));
                }
                else if (cRef > 0.5 && c > 0.5)
                {
                    coarse++;
                    worstCoarseH = Math.Max(worstCoarseH, Math.Abs(h - hRef));
                }
            }
        }
        check(strict > 2000 && missed == 0 && worstH < 5e-3 && worstC < 2e-3,
            $"real pages, composer -> atlas -> fp32 shader read against HeightField.TrySample where the window level is the finest on disk: "
            + $"{strict} samples (per level L5..L15: {string.Join("/", perLevel)}), worst |dH| {worstH * 1000:F3} mm, worst |dC| {worstC:E1}, {missed} missed");
        Console.WriteLine($"        (where a finer level exists on disk than the window read: {coarse} samples, worst |dH| {worstCoarseH:F3} m; "
                          + $"that is the pyramid's own level-to-level residual, the GPU/CPU gap of design 2.3; {uncovered} points outside coverage)");
    }
}
