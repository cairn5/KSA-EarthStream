using EarthStream.Core.Streaming;

namespace EarthStream.Core.Residency;

/// <summary>The camera as selection needs it: where it is and how many pixels one radian covers.</summary>
/// <param name="PositionCcf">Camera position in metres, planet-centred, body-fixed (CCF).</param>
/// <param name="VerticalFovRadians">Full vertical field of view.</param>
/// <param name="ViewportHeightPixels">Viewport height in pixels.</param>
/// <param name="GroundElevationMeters">
/// Terrain height under the camera above the mean sphere (0 = sea level). Screen error is measured to the
/// surface at this height, so a camera 400 m above a 1600 m plateau refines as if it were 400 m up, not 2000 m.
/// Pages further away are usually lower, so this errs towards finer pages. Non-finite values count as 0.
/// </param>
public readonly record struct CameraView(Vec3d PositionCcf, double VerticalFovRadians, int ViewportHeightPixels,
    double GroundElevationMeters = 0)
{
    /// <summary>Pixels per unit of (size / distance) at the screen centre: H / (2 tan(fov/2)).</summary>
    public double PixelsPerRadian => ViewportHeightPixels / (2.0 * Math.Tan(0.5 * VerticalFovRadians));
}

/// <summary>
/// A page request from outside the camera, typically the trajectory predictor: "around this direction I will
/// need texels no larger than X metres in T seconds".
/// </summary>
/// <param name="Direction">CCF direction (any length) of the point of interest.</param>
/// <param name="RequiredTexelMeters">Largest acceptable texel ground size.</param>
/// <param name="SecondsUntilNeeded">Time until the pages must be resident; 0 = now.</param>
/// <param name="FootprintRadiusMeters">
/// Also request the same-level pages that come within this distance of the point, nearest first, up to
/// <see cref="SelectionSettings.MaxFootprintPages"/>.
/// </param>
public readonly record struct ExternalRequest(
    Vec3d Direction, double RequiredTexelMeters, double SecondsUntilNeeded, double FootprintRadiusMeters = 0);

public sealed record SelectionSettings
{
    public double PlanetRadius { get; init; } = CubeMap.EarthRadiusMeters;

    /// <summary>
    /// Screen-space error threshold: refine a page while one of its texels covers more than this many pixels.
    /// 1 is "texel per pixel"; larger values trade sharpness for fewer pages.
    /// </summary>
    public double MaxPixelsPerTexel { get; init; } = 1.0;

    /// <summary>Finest level selection may ask for.</summary>
    public int MaxLevel { get; init; } = 18;

    /// <summary>
    /// Terrain can rise above the mean sphere and stay visible past the geometric horizon; 9 km covers Everest.
    /// </summary>
    public double HorizonMarginMeters { get; init; } = 9_000;

    /// <summary>
    /// Page budget for the camera's selection. If the set comes out larger, the threshold is relaxed (×1.5 per
    /// step) until it fits. Keep this below the pool size minus pinned pages minus predictor headroom.
    /// </summary>
    public int MaxPages { get; init; } = 640;

    /// <summary>Nearest distance used for screen error, so a camera on the ground does not divide by zero.</summary>
    public double MinDistanceMeters { get; init; } = 1.0;

    /// <summary>
    /// Most pages one external request's footprint may add (not counting ancestors). Bounds what a runaway
    /// predictor input can cost; 64 L18 pages cover a disk of roughly 400 m radius.
    /// </summary>
    public int MaxFootprintPages { get; init; } = 64;
}

/// <summary>
/// Builds the wanted set: a quadtree walk per face driven by screen-space error, plus explicit requests.
/// Pure and main-thread; a frame's selection is typically a few hundred to a few thousand node visits.
/// </summary>
public static class PageSelector
{
    /// <summary>A visited node: its screen error and the smallest error among its ancestors.</summary>
    private struct Visit
    {
        public PageKey Key;
        public float Error;
        public double PathMin; // a node is selected at threshold t iff PathMin > t (roots: +inf)
    }

    [ThreadStatic] private static List<Visit>? _visits;
    [ThreadStatic] private static Stack<(PageKey Key, double PathMin)>? _stack;
    [ThreadStatic] private static List<double>? _cuts;
    [ThreadStatic] private static Queue<PageKey>? _footprintQueue;
    [ThreadStatic] private static HashSet<ulong>? _footprintSeen;

    /// <summary>
    /// Adds the camera's wanted pages to <paramref name="output"/>: every page whose parent's texels are too big
    /// on screen, down to <see cref="SelectionSettings.MaxLevel"/> or the deepest level with data, plus all
    /// their ancestors (the fallbacks), skipping pages behind the horizon.
    /// </summary>
    /// <param name="catalog">Data availability; null means "assume every page exists".</param>
    /// <returns>The pixels-per-texel threshold actually used (larger than the setting if the budget forced it).</returns>
    public static double SelectFromCamera(CameraView camera, SelectionSettings settings, IPageSource? catalog, WantedSet output)
    {
        var visits = _visits ??= new List<Visit>();
        visits.Clear();
        double threshold = settings.MaxPixelsPerTexel;
        Traverse(camera, settings, catalog, threshold, visits);

        // Over budget: raise the threshold to the exact value that fits. A node is selected at threshold t iff
        // every ancestor's error exceeds t, i.e. iff its PathMin > t, so one traversal at the base threshold
        // answers every larger threshold: keep the MaxPages nodes with the largest PathMin.
        if (visits.Count > settings.MaxPages)
        {
            var cuts = _cuts ??= new List<double>();
            cuts.Clear();
            foreach (var v in visits) cuts.Add(v.PathMin);
            cuts.Sort();
            threshold = Math.Max(threshold, cuts[cuts.Count - 1 - Math.Max(0, settings.MaxPages)]);
        }

        foreach (var v in visits)
            if (v.PathMin > threshold) output.Add(v.Key, PagePriority.Now(v.Key.Level, v.Error));
        visits.Clear();
        return threshold;
    }

    /// <summary>
    /// Depth-first walk from the six level-0 faces. Visits a node if it is not behind the horizon and may have
    /// data; records it if it has data; descends while its error exceeds <paramref name="threshold"/>.
    /// </summary>
    private static void Traverse(CameraView camera, SelectionSettings s, IPageSource? catalog, double threshold, List<Visit> visits)
    {
        double radius = s.PlanetRadius;
        double camDistance = Math.Max(camera.PositionCcf.Length, radius + 0.01);
        var camDir = camera.PositionCcf.LengthSquared > 0 ? camera.PositionCcf / camera.PositionCcf.Length : new Vec3d(1, 0, 0);
        // The horizon stays on the mean sphere (the mountain margin covers terrain); screen error is measured
        // to the local ground, and a camera "below" a stale elevation sample is treated as standing on it.
        double horizon = HorizonAngle(camDistance, radius, s.HorizonMarginMeters);
        double elevation = double.IsFinite(camera.GroundElevationMeters) ? Math.Max(camera.GroundElevationMeters, -0.5 * radius) : 0;
        double groundRadius = radius + elevation;
        double errorCamDistance = Math.Max(camDistance, groundRadius + 0.01);
        double pixelsPerRadian = camera.PixelsPerRadian;

        var stack = _stack ??= new Stack<(PageKey, double)>();
        stack.Clear();
        for (int f = CubeMap.FaceCount - 1; f >= 0; f--) stack.Push((new PageKey(f, 0, 0, 0), double.PositiveInfinity));

        while (stack.Count > 0)
        {
            var (node, pathMin) = stack.Pop();
            var b = PageGeometry.GetBounds(node);
            double gap = Math.Max(0, PageGeometry.AngleBetweenUnit(camDir, b.CentreDirection) - b.CapAngle);
            if (gap > horizon) continue;

            double distance = DistanceToCap(errorCamDistance, groundRadius, gap, s.MinDistanceMeters);
            double error = PageGeometry.MaxTexelSize(node, radius) / distance * pixelsPerRadian;

            if (catalog == null || catalog.HasPage(node))
                visits.Add(new Visit { Key = node, Error = (float)error, PathMin = pathMin });

            if (error <= threshold || node.Level >= s.MaxLevel) continue;
            double childPathMin = Math.Min(pathMin, error);
            for (int i = 3; i >= 0; i--)
            {
                var child = node.Child(i);
                if (catalog == null || catalog.MayHaveData(child)) stack.Push((child, childPathMin));
            }
        }
    }

    /// <summary>
    /// Adds the pages an external request needs: the page at the coarsest level meeting the texel size (or the
    /// finest level with data, if coarser), its ancestors, and the same-level pages within the footprint.
    /// <para>
    /// This is the predictor's boundary, so the input is checked rather than trusted: a zero or non-finite
    /// direction, a non-finite or non-positive texel size, a non-finite due time or a non-finite footprint
    /// rejects the request (nothing is added). A negative due time means "now"; a negative footprint, none.
    /// </para>
    /// </summary>
    /// <param name="mainPage">The main page requested, or default if the request was rejected.</param>
    /// <returns>False if the request was rejected.</returns>
    public static bool AddExternalRequest(ExternalRequest request, SelectionSettings settings, IPageSource? catalog,
        WantedSet output, out PageKey mainPage)
    {
        var pages = _expanded ??= new List<(PageKey Key, float Proximity)>();
        pages.Clear();
        if (!ExpandExternalRequest(request, settings, catalog, pages, out mainPage))
            return false;
        // No screen to measure against, so rank the request like a camera leaf that just meets the threshold.
        var priority = new PagePriority(Math.Max(0, request.SecondsUntilNeeded), mainPage.Level, (float)settings.MaxPixelsPerTexel);
        foreach (var (key, _) in pages)
            AddWithAvailableAncestors(key, priority, catalog, output);
        pages.Clear();
        return true;
    }

    [ThreadStatic] private static List<(PageKey Key, float Proximity)>? _expanded;

    /// <summary>
    /// The same-level pages an external request covers, without ancestors: the main page (the coarsest level
    /// meeting the texel size, walked up to a page with data) first, then the footprint flood, nearest rings
    /// first. Each page carries its proximity in [0, 1]: 1 where it contains the point, falling linearly to 0 at
    /// the footprint edge (by the angle from the point to the page's bounding cap). Rejects bad input exactly as
    /// <see cref="AddExternalRequest"/> does. Thread-safe: scratch is per thread.
    /// </summary>
    public static bool ExpandExternalRequest(ExternalRequest request, SelectionSettings settings, IPageSource? catalog,
        List<(PageKey Key, float Proximity)> output, out PageKey mainPage)
    {
        mainPage = default;
        var d = request.Direction;
        if (!double.IsFinite(d.X) || !double.IsFinite(d.Y) || !double.IsFinite(d.Z)) return false;
        double lengthSquared = d.LengthSquared;
        if (!(lengthSquared > 0) || !double.IsFinite(lengthSquared)) return false;
        if (!double.IsFinite(request.RequiredTexelMeters) || request.RequiredTexelMeters <= 0) return false;
        if (!double.IsFinite(request.SecondsUntilNeeded) || !double.IsFinite(request.FootprintRadiusMeters)) return false;

        int face = CubeMap.DirectionToFaceUv(d, out double u, out double v);
        int level = CubeMap.LevelForTexelSize(request.RequiredTexelMeters, u, v, 0, settings.MaxLevel, settings.PlanetRadius);
        var key = PageKey.FromFaceUv(face, u, v, level);
        if (catalog != null)
            while (key.Level > 0 && !catalog.HasPage(key)) key = key.Parent;
        mainPage = key;
        output.Add((key, 1f));

        if (request.FootprintRadiusMeters > 0 && settings.MaxFootprintPages > 1)
            AddFootprint(key, d / Math.Sqrt(lengthSquared), request.FootprintRadiusMeters / settings.PlanetRadius,
                settings.MaxFootprintPages, output);
        return true;
    }

    /// <summary>
    /// Breadth-first flood over same-level neighbours (across face edges too) from <paramref name="start"/>,
    /// adding every page whose bounding cap comes within <paramref name="reach"/> radians of the point. The pages
    /// touching a disk form a connected patch, so the flood finds all of them; breadth-first means a footprint
    /// larger than the page cap loses its outer rings, not random pages.
    /// </summary>
    private static void AddFootprint(PageKey start, Vec3d point, double reach, int maxPages,
        List<(PageKey Key, float Proximity)> output)
    {
        var queue = _footprintQueue ??= new Queue<PageKey>();
        var seen = _footprintSeen ??= new HashSet<ulong>();
        queue.Clear();
        seen.Clear();
        queue.Enqueue(start);
        seen.Add(start.Value);
        int count = 1; // the start page is already in
        while (queue.Count > 0 && count < maxPages)
        {
            var page = queue.Dequeue();
            foreach (var nb in PageGeometry.Neighbours8(page))
            {
                if (count >= maxPages) break;
                if (!seen.Add(nb.Value)) continue;
                var b = PageGeometry.GetBounds(nb);
                double gap = PageGeometry.AngleBetweenUnit(point, b.CentreDirection) - b.CapAngle;
                if (gap > reach) continue;
                // Keep flooding through pages without data: the footprint may continue beyond a gap.
                queue.Enqueue(nb);
                count++;
                float proximity = reach > 0 ? (float)Math.Clamp(1.0 - Math.Max(0, gap) / reach, 0, 1) : 1f;
                output.Add((nb, proximity));
            }
        }
        queue.Clear();
        seen.Clear();
    }

    private static void AddWithAvailableAncestors(PageKey key, PagePriority priority, IPageSource? catalog, WantedSet output)
    {
        for (int level = key.Level; level >= 0; level--)
        {
            var k = key.AncestorAt(level);
            if (catalog == null || catalog.HasPage(k)) output.Add(k, priority with { Level = level });
        }
    }

    /// <summary>
    /// Largest angle from the sub-camera point at which a surface point can still be seen: the camera's own
    /// horizon plus the horizon of a mountain <paramref name="margin"/> high.
    /// </summary>
    public static double HorizonAngle(double camDistance, double radius, double margin) =>
        Math.Acos(Math.Min(1.0, radius / camDistance)) + Math.Acos(radius / (radius + Math.Max(0, margin)));

    /// <summary>Distance from the camera to the nearest point of a cap whose nearest edge is <paramref name="gap"/> radians away.</summary>
    internal static double DistanceToCap(double camDistance, double radius, double gap, double minDistance)
    {
        // Law of cosines; written as (r - R)² + 2rR(1 - cos γ) so it stays accurate when γ is tiny.
        double h = camDistance - radius;
        double oneMinusCos = 2.0 * Math.Sin(0.5 * gap) * Math.Sin(0.5 * gap);
        double d2 = h * h + 2.0 * camDistance * radius * oneMinusCos;
        return Math.Max(Math.Sqrt(d2), minDistance);
    }
}
