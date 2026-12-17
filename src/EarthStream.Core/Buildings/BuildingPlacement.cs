namespace EarthStream.Core.Buildings;

/// <summary>Outcome of placing one building on the game terrain.</summary>
public enum BaseStatus
{
    /// <summary>Placed: <see cref="BaseResult.Base"/> is the height of the building's x = 0 above the mean radius.</summary>
    Ok,
    /// <summary>Every sample was exactly 0: the terrain heightmap was not ready (Terrain.GetTerrainHeight returns 0 then).</summary>
    NotReady,
    /// <summary>The base would be under (or at) the game's sea level: not drawn.</summary>
    UnderSea,
    /// <summary>No finite sample.</summary>
    NoSamples,
}

/// <summary>Base height of one building and the sample statistics it came from, metres above the mean radius.</summary>
public readonly record struct BaseResult(BaseStatus Status, double Base, double Min, double Median, double Max, int Samples)
{
    public double Spread => Max - Min;
}

/// <summary>
/// The datum-A base rule of research 06 §4.3. The game's terrain under a footprint is not flat (the grass tiling
/// detail rolls it by metres), so each building stands at the lowest sampled height when the ground is flat to
/// within <see cref="FlatSpreadM"/>; otherwise at the median, but never more than plinth - <see cref="PlinthMarginM"/>
/// above the lowest sample, so the deep plinth always reaches the ground. Nothing floats: base is at most the
/// median and at least the minimum.
/// </summary>
public static class BasePlacement
{
    public const double FlatSpreadM = 2.0;
    public const double PlinthMarginM = 1.5;
    public const double MinBaseM = 0.5;
    /// <summary>
    /// The floor once real heights are armed (design 09 §6): the tidal flats stand at 0.34-0.48 m and the bake keeps
    /// all land at +0.15 m or higher, so <see cref="MinBaseM"/> would drop real buildings as "under the sea".
    /// </summary>
    public const double MinBaseHeightsM = 0.10;

    public static BaseResult Compute(ReadOnlySpan<double> heights, double plinthM, double minBaseM = MinBaseM)
    {
        var finite = new List<double>(heights.Length);
        bool allZero = true;
        foreach (double h in heights)
        {
            if (!double.IsFinite(h))
                continue;
            finite.Add(h);
            if (h != 0.0)
                allZero = false;
        }
        if (finite.Count == 0)
            return new BaseResult(BaseStatus.NoSamples, 0, 0, 0, 0, 0);
        if (allZero)
            return new BaseResult(BaseStatus.NotReady, 0, 0, 0, 0, finite.Count);
        finite.Sort();
        double min = finite[0], max = finite[^1];
        int n = finite.Count;
        double median = n % 2 == 1 ? finite[n / 2] : 0.5 * (finite[n / 2 - 1] + finite[n / 2]);
        double spread = max - min;
        double b = spread <= FlatSpreadM ? min : Math.Min(median, min + Math.Max(0.0, plinthM - PlinthMarginM));
        BaseStatus status = b < minBaseM ? BaseStatus.UnderSea : BaseStatus.Ok;
        return new BaseResult(status, b, min, median, max, n);
    }

    /// <summary>
    /// The terrain readiness check of research 06 §4.2: the landmark's sample is accepted once it lies in the expected
    /// band (the stock Starbase pad decal puts OLM A at about 65 m; exactly 0 means no heightmap yet).
    /// </summary>
    public static bool LandmarkReady(double height, double lo = 40.0, double hi = 120.0) =>
        double.IsFinite(height) && height != 0.0 && height >= lo && height <= hi;

    /// <summary>
    /// The readiness check once real heights are armed: the ground is no longer near the 65 m pad decal, so only
    /// "a heightmap answered" is left (finite and not exactly 0).
    /// </summary>
    public static bool LandmarkReadyAnyDatum(double height) => double.IsFinite(height) && height != 0.0;

    /// <summary>Histogram of base spreads for the window: bins 0-1, 1-2, 2-4, 4-6, 6-10, 10+ m.</summary>
    public static int[] SpreadHistogram(IEnumerable<double> spreads)
    {
        double[] edges = [1, 2, 4, 6, 10];
        var bins = new int[edges.Length + 1];
        foreach (double s in spreads)
        {
            int k = 0;
            while (k < edges.Length && s >= edges[k])
                k++;
            bins[k]++;
        }
        return bins;
    }

    public static readonly string[] SpreadBinLabels = ["0-1 m", "1-2 m", "2-4 m", "4-6 m", "6-10 m", "10+ m"];
}

/// <summary>
/// A building's local frame on the KSA sphere, in planet-fixed (CCF) coordinates: the rows of the Asmb matrix the game
/// builds for launch-pad static objects (LocationReference.GetAxesCcf and UpdateStaticObjectRenderData): +X up,
/// +Y east, +Z north, origin at the building's base.
/// </summary>
public readonly record struct SurfaceFrame(Vec3d Up, Vec3d East, Vec3d North, Vec3d OriginCcf)
{
    /// <summary>Unit direction of a latitude/longitude on the KSA sphere (format.md §1, LocationReference.OnDataLoad).</summary>
    public static Vec3d DirCcf(double latDeg, double lonDeg)
    {
        double lat = latDeg * Math.PI / 180.0, lon = lonDeg * Math.PI / 180.0;
        double c = Math.Cos(lat);
        return new Vec3d(c * Math.Cos(lon), c * Math.Sin(lon), Math.Sin(lat)).Normalized();
    }

    /// <summary>The axes exactly as GetAxesCcf builds them: south = normalise((Z × up) × up), east = up × south.</summary>
    public static (Vec3d East, Vec3d North) Axes(Vec3d up)
    {
        Vec3d south = Vec3d.Cross(Vec3d.Cross(new Vec3d(0, 0, 1), up), up).Normalized();
        Vec3d east = Vec3d.Cross(up, south);
        return (east, -south);
    }

    public static SurfaceFrame At(LatLon anchor, double meanRadius, double baseHeight)
    {
        Vec3d up = DirCcf(anchor.Lat, anchor.Lon);
        (Vec3d east, Vec3d north) = Axes(up);
        return new SurfaceFrame(up, east, north, up * (meanRadius + baseHeight));
    }

    /// <summary>A point given in this frame (x up, y east, z north) in CCF.</summary>
    public Vec3d ToCcf(double x, double y, double z) => OriginCcf + Up * x + East * y + North * z;

    /// <summary>East/north of a CCF point projected on this frame's tangent plane.</summary>
    public EastNorth ProjectEastNorth(Vec3d pointCcf)
    {
        Vec3d d = pointCcf - OriginCcf;
        return new EastNorth(Vec3d.Dot(d, East), Vec3d.Dot(d, North));
    }
}

/// <summary>LOD and culling for one building (research 06 §3.8).</summary>
public static class BuildingLod
{
    /// <summary>Returned when the building is not drawn.</summary>
    public const int Culled = -1;

    /// <summary>
    /// Picks the LOD to draw. <paramref name="pixelsPerRadian"/> is the viewport height over its vertical field of view;
    /// <paramref name="previousLod"/> gives the hysteresis (LOD0 is kept out to lod0Max · (1 + hysteresis) once drawn).
    /// A building with no LOD1 mesh is culled beyond the LOD0 range.
    /// </summary>
    public static int Select(double distance, double radius, double pixelsPerRadian, int previousLod, bool hasLod1, BuildingLodSettings s)
    {
        double far = previousLod == Culled ? s.MaxDistanceM / (1 + s.Hysteresis) : s.MaxDistanceM;
        if (!double.IsFinite(distance) || distance > far)
            return Culled;
        if (distance > radius)
        {
            double pixels = 2.0 * radius / distance * pixelsPerRadian;
            // Require a little more screen area to reappear than to stay visible.
            double enter = previousLod == Culled ? 1 + s.Hysteresis : 1;
            if (pixels < s.MinPixels * enter)
                return Culled;
        }
        double lod0Limit = previousLod == 0 ? s.Lod0MaxM * (1.0 + s.Hysteresis) : s.Lod0MaxM;
        if (distance <= lod0Limit)
            return 0;
        return hasLod1 ? 1 : Culled;
    }

    /// <summary>
    /// Whether a sphere (centre and radius in CCF) can be above the horizon of a camera at <paramref name="cameraCcf"/>
    /// over a sphere of <paramref name="horizonRadius"/>. Conservative: a sphere straddling the horizon counts as visible.
    /// </summary>
    public static bool AboveHorizon(Vec3d cameraCcf, Vec3d centreCcf, double radius, double horizonRadius)
    {
        double camDist = cameraCcf.Length;
        if (camDist <= horizonRadius)
            return true; // camera under the reference sphere (terrain below sea level): do not cull
        // Visible iff the point is on the camera's side of the horizon plane (dot(p̂, c) >= R²/|p|), widened by radius.
        double r = centreCcf.Length;
        if (r <= 0)
            return true;
        Vec3d dir = centreCcf / r;
        double along = Vec3d.Dot(dir, cameraCcf);
        double limit = horizonRadius * horizonRadius / Math.Max(r, horizonRadius);
        return along >= limit - radius * camDist / horizonRadius;
    }
}

/// <summary>Footprint against a launch pad's keep-out disc (research 06 §4.4, the run-time pad clearance).</summary>
public static class PadClearance
{
    /// <summary>True if the polygon (east/north metres, any winding, open or closed) touches the disc.</summary>
    public static bool Intersects(IReadOnlyList<EastNorth> polygon, EastNorth centre, double radius)
    {
        if (polygon.Count == 0)
            return Math.Sqrt(centre.East * centre.East + centre.North * centre.North) <= radius;
        if (Contains(polygon, centre))
            return true;
        double r2 = radius * radius;
        for (int i = 0; i < polygon.Count; i++)
        {
            EastNorth a = polygon[i], b = polygon[(i + 1) % polygon.Count];
            if (SegmentDistanceSquared(centre, a, b) <= r2)
                return true;
        }
        return false;
    }

    public static bool Contains(IReadOnlyList<EastNorth> polygon, EastNorth p)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            EastNorth a = polygon[i], b = polygon[j];
            if ((a.North > p.North) != (b.North > p.North)
                && p.East < (b.East - a.East) * (p.North - a.North) / (b.North - a.North) + a.East)
                inside = !inside;
        }
        return inside;
    }

    private static double SegmentDistanceSquared(EastNorth p, EastNorth a, EastNorth b)
    {
        double dx = b.East - a.East, dy = b.North - a.North;
        double len2 = dx * dx + dy * dy;
        double t = len2 > 0 ? Math.Clamp(((p.East - a.East) * dx + (p.North - a.North) * dy) / len2, 0, 1) : 0;
        double ex = a.East + t * dx - p.East, ey = a.North + t * dy - p.North;
        return ex * ex + ey * ey;
    }
}
