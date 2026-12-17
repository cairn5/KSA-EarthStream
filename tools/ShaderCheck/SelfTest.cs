using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Params;
using EarthStream.Shader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Pure checks of the mod's splice and parameter code. They stand in for a unit-test project (the mod component
/// owns no test folder) and run before the compile in "selftest" mode.
/// </summary>
internal static class SelfTest
{
    private static int _failures;

    public static int Run(Options options)
    {
        _failures = 0;
        Console.WriteLine("Self-test:");
        CubeFaceTestVector();
        CubeFaceRoundTrip();
        SplitPrecision();
        CheckerPhaseParity();
        ShaderDeltaPrecision();
        BlockLayout(options);
        BlockContents();
        SplicerRules();
        SpliceRealPlanetFrag(options);
        ConfigParsing(options);
        HookTargets(options);
        StreamingSelfTest.Run(options, Check);
        MultiFaceSelfTest.Run(Check);
        PrefetchSelfTest.Run(options, Check);
        PoolSamplingSelfTest.Run(Check);
        ClutterSelfTest.Run(options, Check);
        ClutterSelfTest.PartGlow(options, Check);
        BuildingsSelfTest.Run(options, Check);
        HeightSelfTest.Run(options, Check);
        Console.WriteLine(_failures == 0 ? "Self-test: all passed." : $"Self-test: {_failures} failure(s).");
        return _failures;
    }

    internal static void Check(bool ok, string what)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}");
        if (!ok)
            _failures++;
    }

    // format.md: Starbase OLM-A (25.9967 N, -97.1544 E) is on face 3 at about (0.437, 0.254).
    private static void CubeFaceTestVector()
    {
        (int face, double u, double v) = Cube.FaceUv(CubeMap.LatLonToDirection(25.9967, -97.1544));
        Check(face == 3 && Math.Abs(u - 0.437) < 1e-3 && Math.Abs(v - 0.254) < 1e-3,
            $"Starbase OLM-A -> face {face} uv ({u:F4}, {v:F4}), expected face 3 (0.437, 0.254)");
    }

    private static void CubeFaceRoundTrip()
    {
        var rng = new Random(1234);
        double worst = 0;
        for (int i = 0; i < 10_000; i++)
        {
            Vec3d d = new Vec3d(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1);
            if (d.Length < 1e-3)
                continue;
            d = d.Normalized();
            (int face, double u, double v) = Cube.FaceUv(d);
            Vec3d back = CubeMap.FaceUvToDirection(face, u, v);
            double angle = 2 * Math.Asin(Math.Min(1, (back - d).Length / 2));
            worst = Math.Max(worst, angle);
        }
        Check(worst < 1e-12, $"dir -> face/uv -> dir over 10k random directions, worst {worst:E2} rad (< 1e-12)");
    }

    private static void SplitPrecision()
    {
        var rng = new Random(99);
        double worst = 0;
        for (int i = 0; i < 10_000; i++)
        {
            double x = rng.NextDouble();
            (float hi, float lo) = ParamsBuilder.Split(x);
            worst = Math.Max(worst, Math.Abs((double)hi + lo - x));
        }
        // Metres at face scale: 2R * error.
        Check(worst * 2 * 6.371e6 < 1e-6, $"hi/lo split of face uv, worst {worst:E2} uv = {worst * 2 * 6.371e6:E2} m");
    }

    private static void CheckerPhaseParity()
    {
        var rng = new Random(7);
        bool ok = true;
        for (int i = 0; i < 10_000 && ok; i++)
        {
            double u = rng.NextDouble(), v = rng.NextDouble();
            double cells = 2 * 6.371e6 / ParamsLayout.CheckerCellMetres[i % 3];
            CheckerPhase p = CheckerPhase.Of(u, v, cells);
            long iu = (long)Math.Floor(u * cells), iv = (long)Math.Floor(v * cells);
            ok = p.FracU is >= 0 and < 1 && p.FracV is >= 0 and <= 1
                 && p.ParityBits == ((uint)(iu & 1) | ((uint)(iv & 1) << 1));
        }
        Check(ok, "checker phase: fraction in [0,1) and parity matches floor(uv * cells)");
    }

    /// <summary>
    /// Replays the shader's anchored-uv math (EsAnchoredDelta + CubemapUvDelta + checker phase) in fp32 and compares
    /// it with the exact double answer. This is the offline version of the M1 "no swimming" test: the error is
    /// what the checker would be off by, in metres on the ground.
    /// </summary>
    private static void ShaderDeltaPrecision()
    {
        const double R = 6_371_000.0;
        Vec3d starbase = CubeMap.LatLonToDirection(25.9967, -97.1544);
        double worstMetres = 0;
        double worstCellError = 0;
        var rng = new Random(5);
        foreach (double altitude in new[] { 30.0, 300.0, 1500.0, 10_000.0 })
        {
            Vec3d camera = starbase * (R + altitude);
            Anchor anchor = Anchor.At(camera);
            CheckerPhase phase = CheckerPhase.Of(anchor.U, anchor.V, 2 * R);
            for (int i = 0; i < 2_000; i++)
            {
                // A ground point up to ~5 km (or 20 altitudes) away from the nadir.
                double reach = Math.Min(5_000.0, 20 * altitude);
                Vec3d east = new Vec3d(-starbase.Y, starbase.X, 0).Normalized();
                Vec3d north = new Vec3d(-starbase.Z * starbase.X, -starbase.Z * starbase.Y, starbase.X * starbase.X + starbase.Y * starbase.Y).Normalized();
                Vec3d ground = (starbase + east * ((rng.NextDouble() * 2 - 1) * reach / R) + north * ((rng.NextDouble() * 2 - 1) * reach / R)).Normalized() * (R + rng.NextDouble() * 50);

                // Exact answer.
                (int face, double u, double v) = Cube.FaceUv(ground);
                if (face != anchor.Face)
                    continue;

                // What the GPU sees: fp32 camera-relative position, fp32 anchor, fp32 parameters.
                Vec3d rel = ground - camera;
                (float uEst, float vEst) = ShaderEmulation.UvDelta(anchor, rel);
                double uRec = anchor.U + uEst, vRec = anchor.V + vEst;
                double metres = Math.Max(Math.Abs(uRec - u), Math.Abs(vRec - v)) * 2 * R;
                worstMetres = Math.Max(worstMetres, metres);

                // Checker cell coordinate for 1 m cells as the shader forms it (fraction + parity + delta), against
                // the exact coordinate with the anchor's integer cell removed the same way.
                float xs = phase.FracU + (phase.ParityBits & 1) + uEst * (float)phase.CellsPerUv;
                double exactX = u * 2 * R - Math.Floor(anchor.U * 2 * R) + (phase.ParityBits & 1);
                worstCellError = Math.Max(worstCellError, Math.Abs(xs - exactX));
            }
        }
        Check(worstMetres < 0.02, $"fp32 anchored uv vs exact, ground up to 5 km away, 30 m..10 km altitude: worst {worstMetres * 100:F2} cm (< 2 cm)");
        Check(worstCellError < 0.02, $"fp32 1 m checker coordinate vs exact: worst {worstCellError:F4} cells (< 0.02)");
    }

    private static void BlockLayout(Options options)
    {
        string glslPath = Path.Combine(options.ModDir, PlanetFragPatch.LibraryRelativePath);
        string glsl = File.ReadAllText(glslPath);
        var defines = new Dictionary<string, string>();
        foreach (Match m in Regex.Matches(glsl, @"^\s*#define\s+(ES_\w+)\s+(\S+)", RegexOptions.Multiline))
            defines[m.Groups[1].Value] = m.Groups[2].Value;

        (string glslName, string csName)[] pairs =
        [
            ("ES_FIRST_ROW", nameof(ParamsLayout.FirstRow)),
            ("ES_SLOT_COUNT", nameof(ParamsLayout.SlotCount)),
            ("ES_SLOT_HEADER", nameof(ParamsLayout.SlotHeader)),
            ("ES_SLOT_BODY", nameof(ParamsLayout.SlotBody)),
            ("ES_SLOT_ANCHOR_DIR_HI", nameof(ParamsLayout.SlotAnchorDirHi)),
            ("ES_SLOT_ANCHOR_DIR_LO", nameof(ParamsLayout.SlotAnchorDirLo)),
            ("ES_SLOT_ANCHOR_UV", nameof(ParamsLayout.SlotAnchorUv)),
            ("ES_SLOT_CAM_TO_ANCHOR", nameof(ParamsLayout.SlotCamToAnchor)),
            ("ES_SLOT_DEBUG", nameof(ParamsLayout.SlotDebug)),
            ("ES_SLOT_CHECKER_0", nameof(ParamsLayout.SlotChecker0)),
            ("ES_SLOT_CHECKER_1", nameof(ParamsLayout.SlotChecker1)),
            ("ES_SLOT_CHECKER_2", nameof(ParamsLayout.SlotChecker2)),
            ("ES_SLOT_VT_HANDLES", nameof(ParamsLayout.SlotVtHandles)),
            ("ES_SLOT_VT_PARAMS", nameof(ParamsLayout.SlotVtParams)),
            ("ES_SLOT_VT_BLEND", nameof(ParamsLayout.SlotVtBlend)),
            ("ES_SLOT_VT_FACES", nameof(ParamsLayout.SlotVtFaces)),
            ("ES_SLOT_VT_BLEND2", nameof(ParamsLayout.SlotVtBlend2)),
            ("ES_SLOT_CLIP_ORIGINS", nameof(ParamsLayout.SlotClipOrigins)),
            ("ES_SLOT_VT_FACE_MASK", nameof(ParamsLayout.SlotVtFaceMask)),
            ("ES_SLOT_FACE_ANCHOR_UV", nameof(ParamsLayout.SlotFaceAnchorUv)),
            ("ES_SLOT_NIGHT", nameof(ParamsLayout.SlotNight)),
            ("ES_SLOT_NIGHT_STREET", nameof(ParamsLayout.SlotNightStreet)),
            ("ES_SLOT_NIGHT_STREET_ORIGIN", nameof(ParamsLayout.SlotNightStreetOrigin)),
            ("ES_SLOT_NIGHT_LEVELS", nameof(ParamsLayout.SlotNightLevels)),
            ("ES_SLOT_NIGHT_TOWN", nameof(ParamsLayout.SlotNightTown)),
            ("ES_SLOT_NIGHT_TOWN_ORIGIN", nameof(ParamsLayout.SlotNightTownOrigin)),
            ("ES_SLOT_NIGHT_REGION", nameof(ParamsLayout.SlotNightRegion)),
            ("ES_SLOT_NIGHT_REGION_ORIGIN", nameof(ParamsLayout.SlotNightRegionOrigin)),
            ("ES_SLOT_SITE_UP_HI", nameof(ParamsLayout.SlotSiteUpHi)),
            ("ES_SLOT_SITE_UP_LO", nameof(ParamsLayout.SlotSiteUpLo)),
            ("ES_SLOT_SITE_EAST", nameof(ParamsLayout.SlotSiteEast)),
            ("ES_SLOT_SITE_NORTH", nameof(ParamsLayout.SlotSiteNorth)),
            ("ES_NIGHT_LEVEL_COUNT", nameof(ParamsLayout.NightLevelCount)),
            ("ES_FACE_ANCHOR_UV_COUNT", nameof(ParamsLayout.FaceAnchorUvCount)),
            ("ES_ABS_MAX_LEVEL", nameof(ParamsLayout.AbsoluteMaxLevel)),
            ("ES_CLIP_ORIGIN_COUNT", nameof(ParamsLayout.ClipOriginCount)),
            ("ES_MAGIC", nameof(ParamsLayout.Magic)),
            ("ES_LAYOUT_VERSION", nameof(ParamsLayout.LayoutVersion)),
            ("ES_NO_HANDLE", nameof(ParamsLayout.NoHandle)),
            ("ES_FLAG_BODY_ACTIVE", nameof(ParamsLayout.FlagBodyActive)),
            ("ES_FLAG_VT_ENABLED", nameof(ParamsLayout.FlagVtEnabled)),
            ("ES_FLAG_NIGHT_ENABLED", nameof(ParamsLayout.FlagNightEnabled)),
        ];

        var mismatches = new List<string>();
        foreach ((string glslName, string csName) in pairs)
        {
            object? cs = typeof(ParamsLayout).GetField(csName, BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (!defines.TryGetValue(glslName, out string? text) || cs == null || !SameNumber(text, cs))
                mismatches.Add($"{glslName}={text ?? "missing"} vs {csName}={cs ?? "missing"}");
        }
        foreach (DebugMode mode in Enum.GetValues<DebugMode>())
        {
            string glslName = mode switch
            {
                DebugMode.Off => "ES_DEBUG_OFF",
                DebugMode.Checker => "ES_DEBUG_CHECKER",
                DebugMode.FaceUv => "ES_DEBUG_FACE_UV",
                DebugMode.LevelHeat => "ES_DEBUG_LEVEL_HEAT",
                _ => "ES_DEBUG_RESIDENCY",
            };
            if (!defines.TryGetValue(glslName, out string? text) || !SameNumber(text, (uint)mode))
                mismatches.Add($"{glslName}={text ?? "missing"} vs DebugMode.{mode}={(uint)mode}");
        }
        // The VT addressing constants live in Core and ClipStack, not ParamsLayout.
        (string glslName, int value)[] vtPairs =
        [
            ("ES_PAGE_SIZE", PageLayout.PageSize),
            ("ES_PAGE_GUTTER", PageLayout.Gutter),
            ("ES_PAGE_PAYLOAD", PageLayout.PayloadSize),
            ("ES_TABLE_SIZE", Streaming.ClipStack.TableSize),
            ("ES_TABLE_MIN_LEVEL", Streaming.ClipStack.MinLevel),
            ("ES_TABLE_FACE_SLOTS", Streaming.ClipStack.FaceSlots),
            ("ES_CLIP_ORIGIN_COUNT", Streaming.ClipStack.SlotTableCount),
            ("ES_WHOLE_FACE_TABLE_BASE", Streaming.ClipStack.WholeFaceTableBase),
            ("ES_WHOLE_FACE_MAX_LEVEL", Streaming.ClipStack.WholeFaceMaxLevel),
            ("ES_TABLE_COUNT", Streaming.ClipStack.TableCount),
            ("ES_POOL_MIPS", Gpu.PoolSampling.Mips),
            ("ES_POOL_MAX_LOD", Gpu.PoolSampling.MaxLod),
            ("ES_MAX_ANISO_TAPS", Gpu.PoolSampling.MaxAnisoTaps),
        ];
        foreach ((string glslName, int value) in vtPairs)
        {
            if (!defines.TryGetValue(glslName, out string? text) || !SameNumber(text, value))
                mismatches.Add($"{glslName}={text ?? "missing"} vs {value}");
        }
        int compared = pairs.Length + Enum.GetValues<DebugMode>().Length + vtPairs.Length;
        Check(mismatches.Count == 0, $"EarthStream.glsl ES_* defines match ParamsLayout, PageLayout and ClipStack ({compared} values)"
            + (mismatches.Count > 0 ? ": " + string.Join("; ", mismatches) : ""));

        bool tailFits = ParamsLayout.TailByteOffset + ParamsLayout.BlockBytes == ParamsLayout.RequiredRangeBytes
                        && ParamsLayout.SlotClipOrigins + ParamsLayout.ClipOriginCount <= ParamsLayout.SlotCount
                        && ParamsLayout.SlotVtFaces < ParamsLayout.SlotVtBlend2
                        && ParamsLayout.SlotVtBlend2 < ParamsLayout.SlotVtFaceMask
                        && ParamsLayout.SlotVtFaceMask < ParamsLayout.SlotClipOrigins
                        && ParamsLayout.ClipOriginCount == Streaming.ClipStack.SlotTableCount
                        && ParamsLayout.SlotClipOrigins + ParamsLayout.ClipOriginCount <= ParamsLayout.SlotFaceAnchorUv
                        && ParamsLayout.SlotFaceAnchorUv + ParamsLayout.FaceAnchorUvCount <= ParamsLayout.SlotCount;
        Check(tailFits, $"block = rows {ParamsLayout.FirstRow}..127 = bytes {ParamsLayout.TailByteOffset}..{ParamsLayout.RequiredRangeBytes - 1}; slots do not overlap");
        Check(ParamsLayout.FitsBesideEngineRows(7) && !ParamsLayout.FitsBesideEngineRows(56) && ParamsLayout.FitsBesideEngineRows(55),
            "biome guard: 7 (Earth) fits, 55 fits, 56 refused (numBiomes * 2 < 112)");
    }

    private static bool SameNumber(string glsl, object cs)
    {
        string t = glsl.TrimEnd('u', 'U');
        double g = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt64(t[2..], 16)
            : double.Parse(t, CultureInfo.InvariantCulture);
        return g == Convert.ToDouble(cs, CultureInfo.InvariantCulture);
    }

    private static void BlockContents()
    {
        var block = new ParamsBlock();
        Vec3d camera = CubeMap.LatLonToDirection(25.9967, -97.1544) * 6_371_300.0;
        var view = new ViewInputs(camera, -camera, 6_371_000.0);
        ParamsBuilder.Fill(block, view, new BlockSettings(true, DebugMode.Checker, 0.6f));
        bool ok = block.Bytes.Length == ParamsLayout.BlockBytes
                  && block.GetUInt(ParamsLayout.SlotHeader, 0) == ParamsLayout.Magic
                  && block.GetFloat(ParamsLayout.SlotHeader, 1) == ParamsLayout.FlagBodyActive
                  && block.GetFloat(ParamsLayout.SlotHeader, 2) == (uint)DebugMode.Checker
                  && block.GetFloat(ParamsLayout.SlotAnchorDirHi, 3) == 3f
                  && block.GetFloat(ParamsLayout.SlotVtHandles, 0) == ParamsLayout.NoHandle
                  && Math.Abs(block.GetFloat(ParamsLayout.SlotCamToAnchor, 3) - 6_371_300f) < 1f;
        Check(ok, "active block: 4096 bytes, magic, flags, mode, face 3, no VT handles, anchor radius");

        ParamsBuilder.Fill(block, view, new BlockSettings(false, DebugMode.Checker, 0.6f));
        Check(block.GetFloat(ParamsLayout.SlotHeader, 1) == 0f && block.GetFloat(ParamsLayout.SlotBody, 3) == 0f,
            "inactive block: no body flag, body slot cleared");

        var vt = new VtBlockState { Ready = true, PoolHandle = 37, TableHandle = 38, Face = 3, MaxLevel = 18, Opacity = 0.75f,
                                    BaseMaxLevel = 10, MagnifyFilter = 1f, MaterialSuppression = 0.5f, StockMatchMip = 2f };
        vt.SlotFaces[0] = 3;
        vt.Origins[Streaming.ClipStack.TableIndex(18, 0)] = new VtBlockState.Origin { X = 123456, Y = 54321, Level = 18, Valid = true };
        ParamsBuilder.Fill(block, view, new BlockSettings(true, DebugMode.Off, 0.6f), vt);
        int t18 = ParamsLayout.SlotClipOrigins + Streaming.ClipStack.TableIndex(18, 0);
        bool vtOk = block.GetFloat(ParamsLayout.SlotHeader, 1) == (ParamsLayout.FlagBodyActive | ParamsLayout.FlagVtEnabled)
                    && block.GetFloat(ParamsLayout.SlotVtHandles, 0) == 37f && block.GetFloat(ParamsLayout.SlotVtHandles, 2) == 38f
                    && block.GetFloat(ParamsLayout.SlotVtHandles, 1) == ParamsLayout.NoHandle
                    && block.GetFloat(ParamsLayout.SlotVtParams, 0) == 5f && block.GetFloat(ParamsLayout.SlotVtParams, 1) == 18f
                    && block.GetFloat(ParamsLayout.SlotVtFaces, 0) == 3f && block.GetFloat(ParamsLayout.SlotVtFaces, 3) == 0.75f
                    && block.GetFloat(ParamsLayout.SlotVtBlend2, 0) == 10f && block.GetFloat(ParamsLayout.SlotVtBlend2, 1) == 1f
                    && block.GetFloat(ParamsLayout.SlotVtBlend2, 2) == 0.5f && block.GetFloat(ParamsLayout.SlotVtBlend2, 3) == 2f
                    && block.GetFloat(t18, 0) == 123456f && block.GetFloat(t18, 1) == 54321f
                    && block.GetFloat(t18, 2) == 1f && block.GetFloat(t18, 3) == 18f
                    && block.GetFloat(ParamsLayout.SlotClipOrigins, 2) == 0f;
        Check(vtOk, "VT block: flag, handles, levels, face, opacity and exact clip origins (page 123456 at L18)");

        vt.Face = 2; // the clip stack's primary face is not this viewport's anchor face (3): imagery still on (layout v4)
        vt.FacilityHandle = 91;
        vt.FacilityFade = .625f;
        ParamsBuilder.Fill(block, view, new BlockSettings(true, DebugMode.Off, 0.6f), vt);
        Check(block.GetFloat(ParamsLayout.SlotVtHandles, 1) == 91f &&
              block.GetFloat(ParamsLayout.SlotVtHandles, 3) == .625f, "facility handle and fade reach the planet shader");
        vt.SlotFaces[0] = 2; vt.SlotFaces[1] = 3; vt.SlotFaces[2] = -1;
        ParamsBuilder.Fill(block, view, new BlockSettings(true, DebugMode.Off, 0.6f), vt);
        int mask = (int)block.GetFloat(ParamsLayout.SlotVtFaceMask, 0);
        int f3 = ParamsLayout.SlotFaceAnchorUv + 3;
        double uOwn = block.GetFloat(ParamsLayout.SlotAnchorUv, 0) + (double)block.GetFloat(ParamsLayout.SlotAnchorUv, 2);
        double uFace3 = block.GetFloat(f3, 0) + (double)block.GetFloat(f3, 2);
        Check(block.GetFloat(ParamsLayout.SlotHeader, 1) == (ParamsLayout.FlagBodyActive | ParamsLayout.FlagVtEnabled)
              && block.GetFloat(ParamsLayout.SlotVtFaces, 0) == 2f && block.GetFloat(ParamsLayout.SlotVtFaces, 1) == 3f
              && block.GetFloat(ParamsLayout.SlotVtFaces, 2) == -1f
              && (mask & (1 << 3)) != 0 && (mask & (1 << 2)) == 0 // Starbase looks down -Y; +Y is behind it
              && block.GetFloat(ParamsLayout.SlotVtFaceMask, 1) == ParamsLayout.AbsoluteMaxLevel
              && uOwn == uFace3,
            $"VT block v4: imagery on whatever the primary face; slot faces; anchored-face mask {mask:b6}; own face anchor uv repeated in 58+face");
    }

    private static void SplicerRules()
    {
        const string src = "a\n  b;\nc\r\nb2\n";
        SpliceResult ok = ShaderSplicer.Splice(src, [new SpliceAnchor("x", "b;", SplicePosition.After, "X"), new SpliceAnchor("y", "a", SplicePosition.Before, "Y")]);
        Check(ok.Ok && ok.Source == "Y\na\n  b;\nX\nc\nb2\n", "splice inserts before/after trimmed anchor lines");

        SpliceResult missing = ShaderSplicer.Splice(src, [new SpliceAnchor("x", "nope", SplicePosition.After, "X")]);
        Check(!missing.Ok && missing.Errors.Count == 1, "a missing anchor fails the whole splice");

        SpliceResult twice = ShaderSplicer.Splice("q\nq\n", [new SpliceAnchor("x", "q", SplicePosition.After, "X")]);
        Check(!twice.Ok && twice.Errors[0].Contains("2 lines"), "an anchor matching twice fails the whole splice");

        SpliceResult partial = ShaderSplicer.Splice(src, [new SpliceAnchor("x", "b;", SplicePosition.After, "X"), new SpliceAnchor("y", "nope", SplicePosition.After, "Y")]);
        Check(!partial.Ok && partial.Source == null, "one bad anchor out of two yields no source (stock is kept)");
    }

    private static void SpliceRealPlanetFrag(Options options)
    {
        string core = Path.Combine(options.KsaDir, "Content", "Core", PlanetFragPatch.CoreRelativePath);
        string stock = File.ReadAllText(core);
        string library = File.ReadAllText(Path.Combine(options.ModDir, PlanetFragPatch.LibraryRelativePath));
        SpliceResult r = PlanetFragPatch.Build(stock, library, ShaderVariant.Streaming);
        // Hook lines are the ones carrying the "// EarthStream" marker; the library's own comments mention them too.
        int Hook(string call) => r.Source == null ? 0
            : Regex.Matches(r.Source, "^\\s*" + Regex.Escape(call) + ".*// EarthStream\\r?$", RegexOptions.Multiline).Count;
        int Index(string text) => r.Source?.IndexOf(text, StringComparison.Ordinal) ?? -1;
        bool ok = r.Ok
                  && Hook("EsVtSample esVt = EsSampleVirtualTexture(colorMap, sphereTextureNormal);") == 1
                  && Hook("colorMap = EsApplyVirtualTexture(colorMap, esVt);") == 1
                  && Hook("ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt);") == 1
                  && Hook("detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt);") == 1
                  && Hook("EsSuppressMaterial(roughness, metallic, ao, esVt);") == 1
                  && Hook("surfaceColor = EsSurfaceHook(surfaceColor, averageLuminosity, esVt);") == 1
                  && Regex.Matches(r.Source!, "^#define ES_DEBUG_OVERLAYS 1$", RegexOptions.Multiline).Count == 1
                  && Regex.Matches(r.Source!, "^#define ES_VT 1$", RegexOptions.Multiline).Count == 1
                  && Index("#define ES_DEBUG_OVERLAYS") < Index("void main()")
                  && Index("void main()") < Index("EsVtSample esVt = EsSampleVirtualTexture(colorMap, sphereTextureNormal); // EarthStream")
                  && Index("EsVtSample esVt = EsSampleVirtualTexture(colorMap, sphereTextureNormal); // EarthStream") < Index("ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt); // EarthStream")
                  && Index("ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt); // EarthStream") < Index("detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt); // EarthStream")
                  && Index("detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt); // EarthStream") < Index("EsSuppressMaterial(roughness, metallic, ao, esVt); // EarthStream")
                  && Index("EsSuppressMaterial(roughness, metallic, ao, esVt); // EarthStream") < Index("surfaceColor = EsSurfaceHook(surfaceColor, averageLuminosity, esVt); // EarthStream");
        Check(ok, "real Core Planet.frag: all 7 anchors found once (vt variant), library before main(), hooks in order"
            + (r.Ok ? "" : ": " + string.Join("; ", r.Errors)));
    }

    /// <summary>
    /// The private members the mod's Harmony code looks up by name, checked by reflection against this KSA.dll.
    /// The compiler already checks the public ones when the mod builds; these would only fail at load time.
    /// </summary>
    private static void HookTargets(Options options)
    {
        const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assembly ksa = Assembly.LoadFrom(Path.Combine(options.KsaDir, "KSA.dll"));
        Type? renderer = ksa.GetType("KSA.PlanetRenderer");
        Type? shaderRef = ksa.GetType("KSA.ShaderReference");
        if (renderer == null || shaderRef == null)
        {
            Check(false, $"KSA.PlanetRenderer / KSA.ShaderReference exist in {ksa.Location}");
            return;
        }

        int ctors = renderer.GetConstructors(Declared).Length;
        Check(ctors == 1, $"PlanetRenderer has exactly one instance constructor (found {ctors})");

        MethodInfo? doLoad = shaderRef.GetMethod("DoLoad", Declared, Type.EmptyTypes);
        Check(doLoad != null, "ShaderReference declares DoLoad()");

        MethodInfo? setter = shaderRef.GetProperty("Shader", Declared)?.GetSetMethod(nonPublic: true);
        Check(setter != null && setter.GetParameters()[0].ParameterType.FullName?.Contains("VkShaderModule") == true,
            "ShaderReference.Shader has a (private) setter taking VkShaderModule?");

        MethodInfo? update = renderer.GetMethod("UpdateUvOffsets", Declared);
        string signature = update == null ? "missing" : string.Join(", ", update.GetParameters().Select(p => p.ParameterType.Name));
        Check(signature == "CommandBuffer, IViewport, Int32", $"PlanetRenderer.UpdateUvOffsets({signature})");

        MethodInfo? preRender = renderer.GetMethod("OnPreRender", Declared);
        string preSignature = preRender == null ? "missing" : string.Join(", ", preRender.GetParameters().Select(p => p.ParameterType.Name));
        Check(preSignature == "ReadOnlySpan`1, CommandBuffer, Int32", $"PlanetRenderer.OnPreRender({preSignature})");

        FieldInfo? buffer = renderer.GetField("_uvOffsetsBuffer", Declared);
        Check(buffer?.FieldType.Name == "BufferEx", $"PlanetRenderer._uvOffsetsBuffer is BufferEx ({buffer?.FieldType.Name ?? "missing"})");

        // The predictor (research 07 §2): its hook and the private field it reads for "engine on".
        const BindingFlags Static = BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        MethodInfo? solvers = ksa.GetType("KSA.Universe")?.GetMethod("ApplyVehicleSolvers", Static, Type.EmptyTypes);
        Check(solvers != null && solvers.ReturnType == typeof(void), "Universe.ApplyVehicleSolvers() is static void (predictor snapshot hook)");
        Type? vehicle = ksa.GetType("KSA.Vehicle");
        FieldInfo? inputs = vehicle?.GetField("_manualControlInputs", Declared);
        Check(inputs?.FieldType.Name == "ManualControlInputs"
              && inputs.FieldType.GetField("EngineOn")?.FieldType == typeof(bool)
              && inputs.FieldType.GetField("EngineThrottle")?.FieldType == typeof(float),
            $"Vehicle._manualControlInputs is ManualControlInputs with EngineOn and EngineThrottle ({inputs?.FieldType.Name ?? "missing"})");
        PropertyInfo? accel = vehicle?.GetProperty("AccelerationBody", Declared);
        Check(accel?.PropertyType.Name == "double3", $"Vehicle.AccelerationBody is double3 ({accel?.PropertyType.Name ?? "missing"})");
    }

    private static void ConfigParsing(Options options)
    {
        string modToml = Path.Combine(options.ModDir, "mod.toml");
        var warnings = new List<string>();
        EarthStreamConfig config = EarthStreamConfig.Parse(File.ReadAllText(modToml), warnings);
        Check(warnings.Count == 0 && config.DataRoot == @"D:\KSAData" && config.Body == "Earth",
            $"mod/mod.toml [EarthStream] parses cleanly (dataRoot {config.DataRoot}, body {config.Body}, debugMode {config.DebugMode})"
            + (warnings.Count > 0 ? ": " + string.Join("; ", warnings) : ""));

        warnings.Clear();
        EarthStreamConfig bad = EarthStreamConfig.Parse("[EarthStream]\ndebugMode = \"plaid\"\ndebugOpacity = 7\nfoo = 1\n", warnings);
        Check(warnings.Count == 2 && bad.DebugMode == DebugMode.Off && bad.DebugOpacity == 1f,
            "bad config values keep defaults and are reported (unknown mode, unknown key; opacity clamped)");

        // Section 10.9: s2Source ships as WorldCover, the lidar ships on; the keys parse; a bad source keeps WorldCover with a warning.
        warnings.Clear();
        EarthStreamConfig sources = EarthStreamConfig.Parse("[EarthStream]\ns2Source = \"earthindex\"\nonDemandHeights3dep = false\n", warnings);
        EarthStreamConfig badSource = EarthStreamConfig.Parse("[EarthStream]\ns2Source = \"landsat\"\n", warnings);
        Check(config.S2Source == Sentinel2Source.WorldCover && config.OnDemandHeights3dep
              && sources.S2Source == Sentinel2Source.EarthIndex && !sources.OnDemandHeights3dep
              && badSource.S2Source == Sentinel2Source.WorldCover && warnings.Count == 1,
            $"10.9 source keys: mod.toml ships s2Source {config.S2Source}, onDemandHeights3dep {config.OnDemandHeights3dep}; \"earthindex\" and false parse; a bad source warns ({warnings.Count})");

        bool shipped = config.Variant == ShaderVariant.Streaming && config.Streaming
                       && config.PyramidPath == Path.Combine(@"D:\KSAData", "pyramid_blend3") && config.PoolPages == 1024;
        Check(shipped, $"mod.toml presets the vt variant with streaming on for after safe mode (variant {config.Variant}, pyramid {config.PyramidPath}, pool {config.PoolPages})");

        // Safe mode: what actually runs is the swap with the checker and no streaming.
        EarthStreamConfig effective = (config with { SafeMode = true }).Effective();
        Check(!config.SafeMode && effective.Variant == ShaderVariant.DebugOverlays && effective.DebugMode == DebugMode.Checker
              && !effective.Streaming && effective.ShaderInjection,
            $"mod.toml has safeMode = false; with true: effective variant {effective.Variant}, debug {effective.DebugMode}, streaming {effective.Streaming}");
        EarthStreamConfig unsafeMode = config with { SafeMode = false };
        Check(unsafeMode.Effective() == unsafeMode, "safeMode = false leaves every other key as written");

        // M5b keys: shipped values, safe mode turns the predictor off, out-of-range values clamp with a warning.
        Check(config.Predict && config.PredictShare == 0.35 && config.PredictLeadSeconds == 120 && config.PredictMaxWarp == 10
              && config.PredictDispersion && !config.PredictTelemetry && config.FaceSlots == 3 && !effective.Predict,
            $"mod.toml predictor keys (predict {config.Predict}, share {config.PredictShare}, lead {config.PredictLeadSeconds} s, "
            + $"max warp {config.PredictMaxWarp}, telemetry {config.PredictTelemetry}, face slots {config.FaceSlots}); off in safe mode");
        var predictWarnings = new List<string>();
        EarthStreamConfig predictKeys = EarthStreamConfig.Parse(
            "[EarthStream]\npredict = false\npredictShare = 0.9\nfaceSlots = 7\npredictTelemetry = true\n", predictWarnings);
        Check(!predictKeys.Predict && Math.Abs(predictKeys.PredictShare - 0.6) < 1e-6 && predictKeys.FaceSlots == 3
              && predictKeys.PredictTelemetry && predictWarnings.Count == 1,
            $"predictor keys parse; faceSlots 7 clamps to 3 with a warning, predictShare 0.9 to 0.6 ({predictWarnings.Count} warning(s))");

        warnings.Clear();
        EarthStreamConfig keys = EarthStreamConfig.Parse(
            "[EarthStream]\nsafeMode = true\nwindowHotkey = \"alt + F7\"\nactivationAltitudeKm = 5\n", warnings);
        EarthStreamConfig badKey = EarthStreamConfig.Parse("[EarthStream]\nwindowHotkey = \"Ctrl+Shift\"\n", warnings);
        Hotkey? chord = Hotkey.Parse(keys.WindowHotkey);
        Check(keys.SafeMode && chord == new Hotkey(false, false, true, "F7") && keys.ActivationAltitudeKm == 10
              && Hotkey.Parse("ctrl+shift+e") == new Hotkey(true, true, false, "E") && Hotkey.Parse("none") == null
              && Hotkey.Parse("Ctrl+E+F") == null && badKey.WindowHotkey == "Ctrl+Shift+E" && warnings.Count == 1,
            "safeMode, windowHotkey (\"alt + F7\" parses, \"Ctrl+Shift\" is refused with a warning) and activationAltitudeKm (clamped to 10)");

        warnings.Clear();
        EarthStreamConfig vt = EarthStreamConfig.Parse(
            "[EarthStream]\nshaderVariant = \"vt\"\ndebugMode = \"residency\"\npoolPages = 100000\nlevelBias = 1\npyramid = 'E:\\p'\nmaxLevel = 16\n", warnings);
        Check(warnings.Count == 1 && vt.Variant == ShaderVariant.Streaming && vt.DebugMode == DebugMode.Residency
              && vt.PoolPages == 8192 && vt.LevelBias == 1f && vt.PyramidPath == @"E:\p" && vt.MaxLevel == 16
              && EarthStreamConfig.ParseDebugMode("level") == DebugMode.LevelHeat,
            "streaming keys: vt variant, residency/level modes, pool clamped to 8192 with a warning, integer bias, pyramid path");

        Check(config.Buildings && !effective.Buildings && config.BuildingsRenderer == BuildingsRenderer.PartModel
              && config.BuildingsSetPath == Path.Combine(@"D:\KSAData", "buildings", "starbase_merged2"),
            $"mod.toml ships buildings on (checked in game 13 Dec) and off in safe mode, PartModel renderer, set {config.BuildingsSetPath}");
        warnings.Clear();
        EarthStreamConfig b = EarthStreamConfig.Parse(
            "[EarthStream]\nbuildings = true\nbuildingsRenderer = \"static\"\nbuildingsMaxKm = 900\nbuildingsSet = 'E:\\b'\n", warnings);
        EarthStreamConfig lego = EarthStreamConfig.Parse("[EarthStream]\nbuildingsRenderer = \"lego\"\n", warnings);
        Check(b.Buildings && b.BuildingsRenderer == BuildingsRenderer.StaticObject && b.BuildingsMaxKm == 200
              && b.BuildingsSetPath == @"E:\b" && lego.BuildingsRenderer == BuildingsRenderer.PartModel && warnings.Count == 1,
            "buildings keys: switch, renderer (\"lego\" refused with a warning), max distance clamped to 200 km, rooted set path");

        warnings.Clear();
        EarthStreamConfig noIds = EarthStreamConfig.Parse("[EarthStream]\nhideGroundObjects = []\n", warnings);
        EarthStreamConfig twoIds = EarthStreamConfig.Parse("[EarthStream]\nhideGroundObjects = [\"A\", \"B\", \"A\"]\n", warnings);
        EarthStreamConfig bareString = EarthStreamConfig.Parse("[EarthStream]\nhideGroundObjects = \"A\"\n", warnings);
        Check(config.HideGroundObjects.Count == 0 && EarthStreamConfig.DefaultHideGroundObjects.Count == 3
              && noIds.HideGroundObjects.Count == 0 && twoIds.HideGroundObjects.SequenceEqual(new[] { "A", "B" })
              && bareString.HideGroundObjects.Count == 3 && warnings.Count == 1,
            "hideGroundObjects: mod.toml hides nothing, no key = KSAStarship's three slab pieces, [] = none, duplicates dropped, a bare string refused with a warning");
    }
}

/// <summary>Tuple form of Core's cube mapping, for terse tests.</summary>
internal static class Cube
{
    public static (int Face, double U, double V) FaceUv(Vec3d dir)
    {
        int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        return (face, u, v);
    }
}

/// <summary>fp32 replay of EsAnchoredDelta and Core's CubemapUvDelta, statement by statement.</summary>
internal static class ShaderEmulation
{
    public static (float U, float V) UvDelta(Anchor anchor, Vec3d cameraRelativeCcf)
    {
        float ax = (float)anchor.Direction.X, ay = (float)anchor.Direction.Y, az = (float)anchor.Direction.Z;
        float inv = (float)(1.0 / anchor.Radius);
        // camToAnchor is zero for the camera-nadir anchor.
        float ox = (float)cameraRelativeCcf.X * inv, oy = (float)cameraRelativeCcf.Y * inv, oz = (float)cameraRelativeCcf.Z * inv;
        float m = 2f * (ax * ox + ay * oy + az * oz) + (ox * ox + oy * oy + oz * oz);
        float s = MathF.Sqrt(1f + m);
        float k = m / (1f + s);
        float dx = (ox - ax * k) / s, dy = (oy - ay * k) / s, dz = (oz - az * k) / s;

        float q, dq, px, py, dpx, dpy;
        switch (anchor.Face)
        {
            case 0: q = ax; dq = dx; px = -az; py = -ay; dpx = -dz; dpy = -dy; break;
            case 1: q = -ax; dq = -dx; px = az; py = -ay; dpx = dz; dpy = -dy; break;
            case 2: q = ay; dq = dy; px = ax; py = az; dpx = dx; dpy = dz; break;
            case 3: q = -ay; dq = -dy; px = ax; py = -az; dpx = dx; dpy = -dz; break;
            case 4: q = az; dq = dz; px = ax; py = -ay; dpx = dx; dpy = -dy; break;
            default: q = -az; dq = -dz; px = -ax; py = -ay; dpx = -dx; dpy = -dy; break;
        }
        float den = q + dq;
        return (0.5f * (dpx - (px / q) * dq) / den, 0.5f * (dpy - (py / q) * dq) / den);
    }
}
