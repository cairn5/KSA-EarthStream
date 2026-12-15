using Brutal.Numerics;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using KSA;

namespace EarthStream.Buildings;

/// <summary>
/// Stress test of <see cref="MeshArena"/> (config meshArenaTest, off by default; design 11 step 1): a made-up city as
/// dense as central Paris round the first place the camera comes under 6 km, one square kilometre per block. Once it
/// stands, the oldest block is taken away and built again with other heights, over and over, so blocks appear, change
/// and disappear while the camera flies. Ground heights come from a pool thread, and some are compared with the main
/// thread's. Driver commands: "arenatest:on", "arenatest:off".
/// </summary>
internal static class MeshArenaTest
{
    private const int Side = 5;                 // blocks along an edge
    private const double BlockM = 1000;
    private const int PerBlock = 1600;          // Paris: 1,611 buildings a square kilometre
    private const int Corners = 8;              // and about 40,000 triangles
    private const int SwapEveryFrames = 20;
    private const int Compared = 200;

    private sealed class Cell
    {
        public int X, Y, Generation;
        public MeshArena.Block? Shown, Coming;
        public Task<Built>? Task;
        public SurfaceFrame Frame;
    }

    private sealed record Built(ArenaVertex[] Vertices, uint[] Indices, double Radius, double[] Heights, Vec3d[] Dirs);

    private static bool _on;
    private static string _body = "";
    private static Cell[]? _cells;
    private static int _next, _wait, _swaps, _full, _checked;
    private static double _worst;

    public static void Configure(EarthStreamConfig config) => (_on, _body) = (config.MeshArenaTest, config.Body);

    public static string Command(string what)
    {
        _on = what.Equals("on", StringComparison.OrdinalIgnoreCase);
        return Status;
    }

    public static string Status => $"arena test {(_on ? "on" : "off")}: {_cells?.Count(c => c.Shown != null) ?? 0} blocks, {_swaps} swaps, {_full} refused, "
        + $"{MeshArena.UsedBytes / 1048576.0:F1} of {MeshArena.CapacityBytes / 1048576.0:F0} MB, {MeshArena.Pending} uploads waiting, failed {MeshArena.Failed}, "
        + $"heights {_checked} compared, worst difference {_worst:F4} m";

    /// <summary>From the Celestial.UpdateRenderData postfix, every viewport.</summary>
    public static void Frame(Celestial body, IViewport viewport, int frameIndex)
    {
        if (!MeshArena.Ready || body.Id != _body) return;
        if (viewport.Type != ViewportType.Main || viewport.Mode == CameraMode.Map) return;
        Camera camera = viewport.GetCamera();
        if (camera.NearbyCelestial != body) return;
        double3 c = body.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
        var cam = new Vec3d(c.X, c.Y, c.Z);
        if (_cells == null)
        {
            if (!_on || cam.Length - body.MeanRadius > 6000) return;
            Start(cam.Normalized(), body.MeanRadius);
        }
        Pump(body);
        if (!_on) return;
        doubleQuat ccf2Cce = body.GetCcf2Cce();
        foreach (Cell cell in _cells!)
            if (cell.Shown is { } block)
                block.Model.AddInstance(new PartModel.PerInstanceData { ModelMatrix = BuildingRuntime.ModelMatrix(body, camera, ccf2Cce, cell.Frame) }, viewport, frameIndex);
    }

    private static void Start(Vec3d up, double radius)
    {
        (Vec3d east, Vec3d north) = SurfaceFrame.Axes(up);
        _cells = new Cell[Side * Side];
        for (int i = 0; i < _cells.Length; i++)
        {
            int x = i % Side, y = i / Side;
            Vec3d u = (up * radius + east * ((x - Side / 2) * BlockM) + north * ((y - Side / 2) * BlockM)).Normalized();
            (Vec3d e, Vec3d n) = SurfaceFrame.Axes(u);
            _cells[i] = new Cell { X = x, Y = y, Frame = new SurfaceFrame(u, e, n, u * radius) };
        }
        Log.Info("Mesh arena test: city started.");
    }

    private static void Pump(Celestial body)
    {
        foreach (Cell cell in _cells!)
        {
            if (cell.Coming is { State: MeshArena.BlockState.Live } ready)
            {
                if (cell.Shown != null) MeshArena.Remove(cell.Shown);
                cell.Shown = ready;
                cell.Coming = null;
                _swaps++;
            }
            if (cell.Task is not { IsCompleted: true } task) continue;
            Built built = task.GetAwaiter().GetResult();
            if (_checked < Compared)
                for (int i = 0; i < 20; i++, _checked++)
                    _worst = Math.Max(_worst, Math.Abs(Height(body, built.Dirs[i]) - built.Heights[i]));
            cell.Coming = MeshArena.TryAdd(built.Vertices, built.Indices, built.Radius);
            if (cell.Coming == null) _full++;
            cell.Task = null;
        }
        if (--_wait > 0) return;
        bool standing = _cells.All(c => c.Shown != null);
        _wait = standing ? SwapEveryFrames : 4;
        Cell next = _cells[_next++ % _cells.Length];
        if (next.Task != null || next.Coming != null || (!standing && next.Shown != null)) return;
        int seed = _next * 7919 + ++next.Generation;
        SurfaceFrame frame = next.Frame;
        double meanRadius = body.MeanRadius;
        next.Task = Task.Run(() => Build(body, frame, meanRadius, seed));
    }

    private static double Height(Celestial body, Vec3d dir) => body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true);

    private static Built Build(Celestial body, SurfaceFrame frame, double meanRadius, int seed)
    {
        var rng = new Random(seed);
        var v = new List<ArenaVertex>(PerBlock * Corners * 5);
        var n = new List<uint>(PerBlock * (Corners * 6 + (Corners - 2) * 3));
        var heights = new double[PerBlock];
        var dirs = new Vec3d[PerBlock];
        int grid = (int)Math.Sqrt(PerBlock);
        double step = BlockM / grid, radius = 0;
        for (int b = 0; b < PerBlock; b++)
        {
            double east = (b % grid + 0.5) * step - BlockM / 2, north = (b / grid + 0.5) * step - BlockM / 2;
            Vec3d at = frame.ToCcf(0, east, north);
            dirs[b] = at.Normalized();
            heights[b] = Height(body, dirs[b]);
            // Height above the block's tangent plane at this point.
            double ground = Vec3d.Dot(dirs[b] * (meanRadius + heights[b]) - frame.OriginCcf, frame.Up);
            double low = ground - 8, high = ground + 6 + 20 * rng.NextDouble() * rng.NextDouble();
            double r = step * (0.28 + 0.15 * rng.NextDouble());
            var ring = new (double E, double N)[Corners];
            for (int k = 0; k < Corners; k++)
            {
                double a = (k + 0.5) * Math.Tau / Corners;
                ring[k] = (east + r * Math.Cos(a), north + r * Math.Sin(a));
            }
            for (int k = 0; k < Corners; k++)
            {
                var (e0, n0) = ring[k];
                var (e1, n1) = ring[(k + 1) % Corners];
                double a = (k + 1.0) * Math.Tau / Corners;
                float ne = (float)Math.Cos(a), nn = (float)Math.Sin(a);
                uint o = (uint)v.Count;
                Add(low, e0, n0, 0, ne, nn, 0, 0);
                Add(low, e1, n1, 0, ne, nn, 1, 0);
                Add(high, e1, n1, 0, ne, nn, 1, 1);
                Add(high, e0, n0, 0, ne, nn, 0, 1);
                n.AddRange([o, o + 1, o + 2, o, o + 2, o + 3]);
            }
            uint roof = (uint)v.Count;
            foreach (var (e, nth) in ring) Add(high, e, nth, 1, 0, 0, 0.5f, 0.5f);
            for (uint k = 1; k < Corners - 1; k++) n.AddRange([roof, roof + k, roof + k + 1]);
        }
        return new Built([.. v], [.. n], radius, heights, dirs);

        void Add(double x, double e, double nth, float nx, float ny, float nz, float tu, float tv)
        {
            radius = Math.Max(radius, Math.Sqrt(x * x + e * e + nth * nth));
            v.Add(new ArenaVertex { X = (float)x, Y = (float)e, Z = (float)nth, Nx = nx, Ny = ny, Nz = nz, U = tu, V = tv });
        }
    }
}
