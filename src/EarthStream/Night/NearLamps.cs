using Brutal.Numerics;
using EarthStream.Bake;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.OnDemand;
using HarmonyLib;
using KSA;
using KSA.Rendering.Lighting;

namespace EarthStream.Night;

/// <summary>
/// Real lights of the game at the street lamps nearest the camera, so that walls, vessels and kittens are lit by them. They
/// stand exactly where <see cref="StreetLightLayer"/> paints its pools.
/// </summary>
/// <remarks>
/// They go into the game's clustered list only (1024 lights, which buildings and parts use). The ground and the plants take
/// the eight strongest lights of another list: lamps there would push out engine light, and the ground has its painted pools.
/// No shadows. Main thread, except the places, which are worked out on the bake threads.
/// </remarks>
internal static class NearLamps
{
    private const double ReachM = 320, MaxHeightM = 500, LampHeightM = 7;
    private const int Most = 160, LeaveFree = 512;   // of the 1024, for the game and other mods
    private const float RangeM = 26, Intensity = 55;
    private static readonly float3 Sodium = new(1f, 0.60f, 0.28f), White = new(1f, 0.80f, 0.58f);

    private readonly record struct Placed(Vec3d At, float Light, bool IsWhite);

    private static readonly Dictionary<PageKey, Task<Placed[]>> Pages = [];
    private static List<Placed> _near = [];
    private static int _frame;
    private static bool _off;
    private static AccessTools.FieldRef<ClusteredLightSystem, Brutal.Collections.NativeList<Light>>? _list;

    public static int Lit { get; private set; }

    /// <summary>Once a frame for the main view, after the game has emptied its lights and before it sorts them.</summary>
    /// <param name="strength">0..1: how far night has come.</param>
    public static void Frame(Celestial body, Camera camera, Vec3d cam, double height, StreetLightLayer layer, float strength)
    {
        Lit = 0;
        if (_off) return;
        try
        {
            if (strength <= 0 || height > MaxHeightM)
            {
                if (Pages.Count > 0 && Pages.Values.All(t => t.IsCompleted)) Pages.Clear();
                _near = [];
                return;
            }
            if (_frame++ % 12 == 0) Plan(body, cam, layer);
            if (_near.Count == 0 || Program.LightSystem is not ClusteredLightSystem system) return;
            _list ??= AccessTools.FieldRefAccess<ClusteredLightSystem, Brutal.Collections.NativeList<Light>>("_lightCollection");
            ref Brutal.Collections.NativeList<Light> lights = ref _list(system);
            doubleQuat ccf2Cce = body.GetCcf2Cce();
            foreach (Placed lamp in _near)
            {
                if (lights.Count >= system.MaxLights - LeaveFree) break;
                double away = (lamp.At - cam).Length;
                float fade = strength * (float)Math.Clamp((ReachM - away) / (0.35 * ReachM), 0, 1); // none pops up or goes out
                if (fade <= 0.01f) continue;
                double3 ego = camera.EclToEgo(body.GetPositionEclFromCce(new double3(lamp.At.X, lamp.At.Y, lamp.At.Z).Transform(ccf2Cce)));
                Light light = Light.CreatePointLight(ego, RangeM, lamp.IsWhite ? White : Sodium, Intensity * lamp.Light * fade);
                lights.Add(in light);
                Lit++;
            }
        }
        catch (Exception ex)
        {
            _off = true;
            Log.Warning($"Night lights: the real street lamps are off for this session: {ex}");
        }
    }

    public static void Clear()
    {
        Pages.Clear();
        _near = [];
    }

    private static void Plan(Celestial body, Vec3d cam, StreetLightLayer layer)
    {
        int face = CubeMap.DirectionToFaceUv(cam, out double u, out double v);
        const int edge = 1 << StreetLightLayer.Level;
        double x = u * edge, y = v * edge;
        // A page is about 1.1 km: the one below, and those whose edge is in reach.
        double reach = ReachM / (CubeMap.TexelSize(StreetLightLayer.Level, u, v) * PageLayout.PayloadSize);
        var want = new HashSet<PageKey>();
        for (int j = Math.Max(0, (int)(y - reach)); j <= Math.Min(edge - 1, (int)(y + reach)); j++)
            for (int i = Math.Max(0, (int)(x - reach)); i <= Math.Min(edge - 1, (int)(x + reach)); i++) want.Add(new PageKey(face, StreetLightLayer.Level, i, j));
        foreach (PageKey key in want)
            if (!Pages.ContainsKey(key) && OnDemandRuntime.Cache is { } cache) Pages[key] = Places(body, key, layer, cache);
        foreach (PageKey key in Pages.Keys.Where(k => !want.Contains(k) && Pages[k].IsCompleted).ToList()) Pages.Remove(key);
        foreach (PageKey key in Pages.Keys.Where(k => Pages[k].IsFaulted || Pages[k].IsCanceled).ToList())
            if (_frame % 600 < 12) Pages.Remove(key); // offline perhaps: ask again now and then
        _near = [.. Pages.Values.Where(t => t.IsCompletedSuccessfully).SelectMany(t => t.Result)
            .Select(l => (Lamp: l, Away: (l.At - cam).Length)).Where(l => l.Away < ReachM).OrderBy(l => l.Away).Take(Most).Select(l => l.Lamp)];
    }

    private static Task<Placed[]> Places(Celestial body, PageKey key, StreetLightLayer layer, Bake.Cache.OnDemandCache cache)
    {
        double radius = body.MeanRadius;
        return BakeThreads.Shared.Run(async () =>
        {
            var lamps = await layer.LampsAsync(key, url => cache.OpenSource(MapTiles.CacheGroup, url), CancellationToken.None);
            double n = key.PagesPerEdge;
            var placed = new Placed[lamps.Count];
            for (int i = 0; i < placed.Length; i++)
            {
                var lamp = lamps[i];
                Vec3d dir = CubeMap.FaceUvToDirection(key.Face, (key.X + lamp.X / PageLayout.PayloadSize) / n, (key.Y + lamp.Y / PageLayout.PayloadSize) / n).Normalized();
                double ground = body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true);
                // Main roads mostly white by now, side streets mostly sodium.
                bool white = (((int)(lamp.X * 7) * 31 + (int)(lamp.Y * 7)) & 7) < (lamp.Light > 0.5f ? 6 : 2);
                placed[i] = new Placed(dir * (radius + ground + LampHeightM), Math.Clamp(lamp.Light * 1.4f, 0.25f, 1.2f), white);
            }
            return placed;
        }).Unwrap();
    }
}
