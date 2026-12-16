using System.Diagnostics;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Params;
using EarthStream.Streaming;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Checks of the mod's streaming code that need no GPU: the shader's page addressing replayed in fp32, the clip
/// stack against a from-scratch build, the coverage fill on synthetic pages, and (when the pyramid is on disk) the
/// whole engine on the real layers while a camera descends over Starbase.
/// </summary>
internal static class StreamingSelfTest
{
    private const double EarthRadius = 6_371_000.0;
    private static readonly Vec3d Starbase = CubeMap.LatLonToDirection(25.9967, -97.1544);

    public static void Run(Options options, Action<bool, string> check)
    {
        PageCoordinatePrecision(check);
        ClipStackMatchesBuilder(check);
        CoverageFillSynthetic(check);
        TwoClassFill(check);
        BaseCompositeReplay(check);
        EngineOverStarbase(options, check);
    }

    /// <summary>
    /// EsTableEntry's page index and in-page position, computed the way the GPU does (fp32 anchored delta, hi/lo
    /// anchor uv, power-of-two scaling), against the exact double answer. The error is in L18 texels (~0.2 m).
    /// </summary>
    private static void PageCoordinatePrecision(Action<bool, string> check)
    {
        var rng = new Random(18);
        double worstTexels = 0;
        int wrongPage = 0, samples = 0;
        foreach (double altitude in new[] { 30.0, 300.0, 3000.0 })
        {
            Vec3d camera = Starbase * (EarthRadius + altitude);
            Anchor anchor = Anchor.At(camera);
            (float uHi, float uLo) = ParamsBuilder.Split(anchor.U);
            (float vHi, float vLo) = ParamsBuilder.Split(anchor.V);
            Vec3d east = new Vec3d(-Starbase.Y, Starbase.X, 0).Normalized();
            Vec3d north = Vec3d.Cross(Starbase, east).Normalized();
            double reach = Math.Min(3_000.0, 30 * altitude);
            for (int i = 0; i < 3_000; i++)
            {
                Vec3d ground = (Starbase + east * ((rng.NextDouble() * 2 - 1) * reach / EarthRadius)
                                         + north * ((rng.NextDouble() * 2 - 1) * reach / EarthRadius)).Normalized() * EarthRadius;
                (int face, double u, double v) = Cube.FaceUv(ground);
                if (face != anchor.Face)
                    continue;
                (float du, float dv) = ShaderEmulation.UvDelta(anchor, ground - camera);
                foreach (int level in new[] { 12, 18 })
                {
                    (int pu, float lu) = ShaderPage(uHi, uLo, du, level);
                    (int pv, float lv) = ShaderPage(vHi, vLo, dv, level);
                    double exactU = u * (1 << level), exactV = v * (1 << level);
                    double err = Math.Max(Math.Abs(pu + (double)lu - exactU), Math.Abs(pv + (double)lv - exactV)) * PageLayout.PayloadSize;
                    worstTexels = Math.Max(worstTexels, err);
                    // A page index off by one is fine only right at a page edge (within the error budget).
                    if ((pu != (int)Math.Floor(exactU) && Math.Abs(exactU - Math.Round(exactU)) * PageLayout.PayloadSize > 0.25)
                        || (pv != (int)Math.Floor(exactV) && Math.Abs(exactV - Math.Round(exactV)) * PageLayout.PayloadSize > 0.25))
                        wrongPage++;
                    samples++;
                }
            }
        }
        check(worstTexels < 0.15 && wrongPage == 0,
            $"fp32 VT page addressing vs exact ({samples} samples, 30 m..3 km altitude): worst {worstTexels:F3} L18/L12 texels (< 0.15), {wrongPage} wrong pages");
    }

    /// <summary>The shader's EsTableEntry arithmetic for one axis, in fp32.</summary>
    private static (int Page, float Local) ShaderPage(float hi, float lo, float delta, int level)
    {
        float pagesPerFace = MathF.Pow(2f, level);
        float scaledHi = hi * pagesPerFace;
        float wholeHi = MathF.Floor(scaledHi);
        float f = (scaledHi - wholeHi) + (lo + delta) * pagesPerFace;
        float whole = MathF.Floor(f);
        return ((int)(wholeHi + whole), f - whole);
    }

    /// <summary>
    /// The clip stack's incremental tables must say exactly what a from-scratch resolve says, before and after the
    /// window moves (the toroidal update path), for every level.
    /// </summary>
    private static void ClipStackMatchesBuilder(Action<bool, string> check)
    {
        (int face, double u0, double v0) = Cube.FaceUv(Starbase);
        var pool = new PagePool(2048);
        var rng = new Random(3);
        // Every ancestor of a few hundred pages near Starbase, plus random holes: a realistic ragged residency.
        for (int i = 0; i < 300; i++)
        {
            double u = u0 + (rng.NextDouble() - 0.5) * 2e-4, v = v0 + (rng.NextDouble() - 0.5) * 2e-4;
            int finest = rng.Next(ClipStack.MinLevel, ClipStack.MaxLevel + 1);
            for (int level = ClipStack.MinLevel; level <= finest; level++)
            {
                PageKey key = PageKey.FromFaceUv(face, u, v, level);
                if (!pool.IsResident(key) && rng.NextDouble() < 0.9)
                    pool.Allocate(key, frame: 1, pinned: false, out _);
            }
        }

        var clip = new ClipStack();
        int mismatches = 0, compared = 0;
        foreach ((double du, double dv) in new[] { (0.0, 0.0), (3e-5, -2e-5), (-6e-5, 5e-5) })
        {
            clip.Update(pool, face, u0 + du, v0 + dv, frame: 10, fadeFrames: 0);
            for (int i = 0; i < 2_000; i++)
            {
                double u = u0 + du + (rng.NextDouble() - 0.5) * 1e-4, v = v0 + dv + (rng.NextDouble() - 0.5) * 1e-4;
                int level = rng.Next(ClipStack.MinLevel, ClipStack.MaxLevel + 1);
                if (clip.Lookup(level, u, v) is not { } entry)
                    continue; // outside this level's window
                PageTableEntry expected = PageTableBuilder.Resolve(pool, PageKey.FromFaceUv(face, u, v, level));
                compared++;
                if (entry.Raw != expected.Raw)
                    mismatches++;
            }
        }
        check(mismatches == 0 && compared > 1_000,
            $"clip stack tables equal a from-scratch resolve after moving the window twice ({compared} lookups, {mismatches} mismatches)");
    }

    /// <summary>
    /// A fine layer half transparent over a coarse opaque one: the filled page must be opaque, keep the fine
    /// texels where they had alpha, and take the coarse ancestor's texels, correctly aligned, elsewhere.
    /// </summary>
    private static void CoverageFillSynthetic(Action<bool, string> check)
    {
        var fine = new SyntheticLayer(12, (key, x, y) => x < 128 ? (x, 0, 0, 0) : (50, 60, 70, 255));
        // Red encodes the coarse image column, so the upsample's alignment can be read back from the result.
        var coarse = new SyntheticLayer(10, (key, x, y) => (x, 200, 30, 255));
        var stack = new FirstHitStack([fine, coarse]);
        var source = new CoverageFillSource(stack, [fine, coarse]);

        PageKey key = new(3, 12, 456 * 4 + 2, 777 * 4 + 1); // child (2, 1) of an L10 page
        var rgba = new byte[PageLayout.PageBytes];
        PageLoadStatus status = source.Load(key, rgba);
        PageKey? ancestor = source.FindFillAncestor(key);

        bool keptFine = true, filledGreen = true;
        double worstAlign = 0;
        int childX = key.X & 3;
        for (int y = 0; y < PageLayout.PageSize; y += 7)
        {
            for (int x = 0; x < PageLayout.PageSize; x++)
            {
                int o = (y * PageLayout.PageSize + x) * 4;
                if (x >= 128)
                {
                    keptFine &= rgba[o] == 50 && rgba[o + 1] == 60 && rgba[o + 2] == 70 && rgba[o + 3] == 255;
                    continue;
                }
                filledGreen &= rgba[o + 1] == 200 && rgba[o + 3] == 255;
                // Where this texel centre lands in the ancestor image, in texel units (clamped like the fill).
                double inAncestor = (childX + (x - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize) / 4.0;
                double expected = Math.Clamp(PageLayout.Gutter + inAncestor * PageLayout.PayloadSize - 0.5, 0, PageLayout.PageSize - 1);
                worstAlign = Math.Max(worstAlign, Math.Abs(rgba[o] - expected));
            }
        }
        check(status == PageLoadStatus.Loaded && ancestor?.Level == 10 && CoverageFillSource.IsOpaque(rgba) && keptFine && filledGreen
              && worstAlign <= 1.0 && source.FilledPages == 1,
            $"coverage fill: L12 half-transparent page filled from L10 (opaque, fine texels kept, alignment error {worstAlign:F2} texel <= 1)");

        // A page with nothing coarser from another layer stays as it was.
        var alone = new CoverageFillSource(new FirstHitStack([fine]), [fine]);
        var rgba2 = new byte[PageLayout.PageBytes];
        alone.Load(key, rgba2);
        check(!CoverageFillSource.IsOpaque(rgba2) && alone.FilledPages == 0, "coverage fill: no other layer below -> page left transparent (stock shows)");
    }

    /// <summary>
    /// Two classes (format.md §4): with base max level B = 10 a detail page never fills from L10 or coarser, so it
    /// keeps alpha &lt; 1 where only the base has data (the shader composites the base there); within the detail class
    /// it still fills (an L13 page from another detail layer's L12).
    /// </summary>
    private static void TwoClassFill(Action<bool, string> check)
    {
        var fine = new SyntheticLayer(12, (key, x, y) => x < 128 ? (x, 0, 0, 0) : (50, 60, 70, 255));
        var coarse = new SyntheticLayer(10, (key, x, y) => (x, 200, 30, 255));
        var source = new CoverageFillSource(new FirstHitStack([fine, coarse]), [fine, coarse], baseMaxLevel: 10);
        PageKey key = new(3, 12, 456 * 4 + 2, 777 * 4 + 1);
        var rgba = new byte[PageLayout.PageBytes];
        source.Load(key, rgba);
        bool neverBase = true;
        var rng = new Random(11);
        for (int i = 0; i < 2000; i++)
        {
            int level = rng.Next(11, 19);
            var k = new PageKey(3, level, rng.Next(1 << level), rng.Next(1 << level));
            if (source.FindFillAncestor(k) is { } anc && anc.Level <= 10)
                neverBase = false;
        }
        check(!CoverageFillSource.IsOpaque(rgba) && source.FilledPages == 0 && source.FindFillAncestor(key) == null && neverBase,
            "two-class fill: with B = 10 a detail page never fills from L10 or coarser (2000 random keys), so it stays transparent there");

        var detail13 = new SyntheticLayer(13, (key, x, y) => x < 128 ? (0, 0, 0, 0) : (50, 60, 70, 255));
        var detail12 = new SyntheticLayer(12, (key, x, y) => (90, 90, 90, 255));
        var within = new CoverageFillSource(new FirstHitStack([detail13, detail12, coarse]), [detail13, detail12, coarse], baseMaxLevel: 10);
        PageKey k13 = new(3, 13, 456 * 8 + 5, 777 * 8 + 3);
        var rgba13 = new byte[PageLayout.PageBytes];
        within.Load(k13, rgba13);
        check(within.FindFillAncestor(k13)?.Level == 12 && CoverageFillSource.IsOpaque(rgba13),
            "two-class fill: within the detail class an L13 page still fills from another detail layer's L12");
    }

    /// <summary>
    /// fp32 replay of EsSampleComposited's base "over" (straight alpha) and its per-contribution detail suppression,
    /// against a double reference: no NaN at a = 0, alpha monotonic in both inputs, colour exact where fine.a = 1.
    /// </summary>
    private static void BaseCompositeReplay(Action<bool, string> check)
    {
        static float Smooth(float e0, float e1, float x)
        {
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        double worst = 0;
        bool finite = true, monotonic = true;
        for (int i = 0; i <= 50; i++)
        {
            float prevA = -1;
            for (int j = 0; j <= 50; j++)
            {
                float fa = i / 50f, ba = j / 50f;
                float fr = 0.7f, br = 0.2f;
                float under = ba * (1f - fa);
                float a = fa + under;
                float rgb = (fr * fa + br * under) / MathF.Max(a, 1e-4f);
                float suppress = fa * Smooth(11f, 14f, 17f) + under * Smooth(11f, 14f, 10f);
                finite &= float.IsFinite(rgb) && float.IsFinite(a) && float.IsFinite(suppress);
                monotonic &= a >= prevA - 1e-7f;
                prevA = a;
                double aD = fa + (double)ba * (1 - fa);
                double rgbD = aD > 0 ? (0.7 * fa + 0.2 * ba * (1 - fa)) / aD : 0;
                if (aD > 1e-3)
                    worst = Math.Max(worst, Math.Abs(rgb - rgbD));
                if (fa >= 0.999f)
                    worst = Math.Max(worst, Math.Abs(rgb - fr));
                // A base contribution at L10 suppresses nothing: only fine coverage counts.
                worst = Math.Max(worst, Math.Abs(suppress - fa));
            }
        }
        check(finite && monotonic && worst < 1e-5,
            $"base composite replay (51x51 alpha ramps): finite, alpha monotonic, worst error {worst:E1} (< 1e-5), base at L10 keeps the stock detail");
    }

    /// <summary>
    /// The engine on the real layers: a camera descends over Starbase (10 km to 100 m); at each height the engine
    /// runs until nothing is loading. Every point near the nadir must have a valid entry at L18 (no holes, at worst
    /// a coarse ancestor), and at 100 m the nadir must be drawn from L17 or finer.
    /// </summary>
    private static void EngineOverStarbase(Options options, Action<bool, string> check)
    {
        if (!Directory.Exists(options.PyramidDir))
        {
            Console.WriteLine($"  skip  engine over Starbase: no pyramid at {options.PyramidDir}");
            return;
        }

        var log = new List<string>();
        using LayerCatalog catalog = LayerCatalog.Open(options.PyramidDir, log.Add);
        catalog.Preload(log.Add);
        CoverageFillSource? source = catalog.CreateAlbedoSource();
        if (source == null)
        {
            Console.WriteLine($"  skip  engine over Starbase: no albedo layers in {options.PyramidDir}");
            return;
        }

        var settings = new StreamingSettings { PoolPages = 1024, UploadsPerFrame = 32, IoThreads = 4 };
        using var engine = new StreamingEngine(source, settings, log.Add);
        engine.Start();
        (int face, double u0, double v0) = Cube.FaceUv(Starbase);

        var watch = Stopwatch.StartNew();
        int holes = 0, probes = 0, frames = 0, uploads = 0, nadirLevel = -1;
        foreach (double altitude in new[] { 10_000.0, 2_000.0, 500.0, 100.0 })
        {
            Vec3d position = Starbase * (EarthRadius + altitude);
            var view = new StreamingView(new CameraView(position, 70.0 * Math.PI / 180.0, 1080), face, u0, v0);
            int idle = 0;
            for (int frame = 0; frame < 3_000 && idle < 5; frame++)
            {
                FrameUpdate update = engine.Tick(view);
                frames++;
                uploads += update.Uploads.Count;
                foreach (PageUpload upload in update.Uploads)
                    upload.Page.Release();
                bool busy = update.Uploads.Count > 0 || engine.Residency.OutstandingCount > 0;
                idle = busy ? 0 : idle + 1;
                if (busy)
                    Thread.Sleep(1);
            }

            // Probe a 2 km square under the camera (the L18 window is ~3 km wide here).
            double span = 1_000.0 / (2 * EarthRadius);
            for (int i = 0; i <= 20; i++)
            {
                for (int j = 0; j <= 20; j++)
                {
                    double u = u0 + (i / 10.0 - 1) * span, v = v0 + (j / 10.0 - 1) * span;
                    probes++;
                    if (engine.Clip.LookupDrawn(ClipStack.MaxLevel, u, v) is not { IsValid: true })
                        holes++;
                }
            }
            nadirLevel = engine.Clip.LookupDrawn(ClipStack.MaxLevel, u0, v0) is { IsValid: true } e ? e.Level : -1;
        }

        check(holes == 0 && nadirLevel >= 17,
            $"engine over Starbase on {options.PyramidDir}: {frames} frames, {uploads} uploads, {source.FilledPages} edge fills, "
            + $"{watch.Elapsed.TotalSeconds:F1} s; at 100 m the nadir draws L{nadirLevel} (>= 17), {holes}/{probes} holes"
            + (log.Count > 0 ? $"; log: {string.Join(" | ", log.Take(3))}" : ""));
    }

    /// <summary>A layer with a page at every key of one level, texels from a function.</summary>
    private sealed class SyntheticLayer(int level, Func<PageKey, int, int, (int R, int G, int B, int A)> texel) : IPageSource
    {
        public bool HasPage(PageKey key) => key.Level == level;
        public bool MayHaveData(PageKey key) => key.Level <= level;

        public PageLoadStatus Load(PageKey key, Span<byte> rgba)
        {
            if (key.Level != level)
                return PageLoadStatus.Missing;
            for (int y = 0; y < PageLayout.PageSize; y++)
            {
                for (int x = 0; x < PageLayout.PageSize; x++)
                {
                    (int r, int g, int b, int a) = texel(key, x, y);
                    int o = (y * PageLayout.PageSize + x) * 4;
                    rgba[o] = (byte)r;
                    rgba[o + 1] = (byte)g;
                    rgba[o + 2] = (byte)b;
                    rgba[o + 3] = (byte)a;
                }
            }
            return PageLoadStatus.Loaded;
        }
    }

    /// <summary>A stand-in for LayerStack: the first layer that has the page serves it.</summary>
    private sealed class FirstHitStack(IReadOnlyList<IPageSource> layers) : IPageSource
    {
        public bool HasPage(PageKey key) => layers.Any(l => l.HasPage(key));
        public bool MayHaveData(PageKey key) => layers.Any(l => l.MayHaveData(key));

        public PageLoadStatus Load(PageKey key, Span<byte> rgba)
        {
            foreach (IPageSource layer in layers)
            {
                if (layer.HasPage(key))
                    return layer.Load(key, rgba);
            }
            return PageLoadStatus.Missing;
        }
    }
}
