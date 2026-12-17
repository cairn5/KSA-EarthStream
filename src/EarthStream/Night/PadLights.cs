using Brutal.Numerics;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.Core.Sites;
using HarmonyLib;
using KSA;
using KSA.Rendering.Lighting;

namespace EarthStream.Night;

/// <summary>
/// The floodlights of the launch sites (<see cref="SiteLight"/>): real spotlights of the game on their masts, wide enough for a
/// whole rocket, from sunset to sunrise. Main thread only.
/// </summary>
/// <remarks>
/// The game lights parts and buildings from one list and the ground from another that holds eight. Only the pad nearest the camera
/// goes into both, so that a site with many pads leaves room there for engines. No shadows.
/// </remarks>
internal static class PadLights
{
    private const double ReachM = 12_000, GroundEveryFrames = 120;
    /// <summary>Half angles of the beam: the full light, and its edge.</summary>
    private const float Inner = 0.50f, Outer = 0.95f;
    /// <summary>Light that arrives at the point aimed at, whatever the distance (the game's light falls off with its square).</summary>
    private const float AtPad = 0.7f;
    private static readonly float3 Colour = new(1f, 0.95f, 0.86f);

    private sealed class Mast(SiteLight light)
    {
        public readonly SiteLight Light = light;
        public readonly Vec3d Dir = SurfaceFrame.DirCcf(light.At.Lat, light.At.Lon), Pad = SurfaceFrame.DirCcf(light.Pad.Lat, light.Pad.Lon);
        public Vec3d Head, Aim;
    }

    private static Task<IReadOnlyList<SiteLight>>? _load;
    private static Mast[]? _masts;
    private static int _frame;
    private static bool _off;
    private static AccessTools.FieldRef<ClusteredLightSystem, Brutal.Collections.NativeList<Light>>? _list;

    /// <summary>The lights, once they are read. Any thread.</summary>
    public static IReadOnlyList<SiteLight> All => _load is { IsCompletedSuccessfully: true } ? _load.Result : [];
    public static int Lit { get; private set; }

    public static void Load(string dataRoot) => _load = Task.Run(() => SiteLight.Find(dataRoot, m => Log.Warning("Launch site lights left out: " + m)));

    /// <summary>Once a frame for the main view, after the game has emptied its lights and before it sorts them.</summary>
    /// <param name="strength">0..1: how far night has come.</param>
    public static void Frame(Celestial body, IViewport viewport, Camera camera, Vec3d cam, float strength)
    {
        Lit = 0;
        if (_off || strength <= 0.01f || _load is not { IsCompletedSuccessfully: true }) return;
        try
        {
            _masts ??= [.. _load.Result.Select(l => new Mast(l))];
            if (_masts.Length == 0 || Program.LightSystem is not ClusteredLightSystem system) return;
            bool measure = _frame++ % GroundEveryFrames == 0;
            double radius = body.MeanRadius;
            Mast[] near = [.. _masts.Where(m => (m.Dir * radius - cam).Length < ReachM)];
            if (near.Length == 0) return;
            Vec3d nearest = near.MinBy(m => (m.Pad * radius - cam).Length)!.Pad;
            _list ??= AccessTools.FieldRefAccess<ClusteredLightSystem, Brutal.Collections.NativeList<Light>>("_lightCollection");
            ref Brutal.Collections.NativeList<Light> rest = ref _list(system);
            doubleQuat ccf2Cce = body.GetCcf2Cce();
            foreach (Mast m in near)
            {
                if (measure || m.Head.Length == 0)
                {
                    m.Head = m.Dir * (radius + Ground(m.Dir) + m.Light.HeightM);
                    m.Aim = m.Pad * (radius + Ground(m.Pad) + m.Light.AimM);
                }
                Vec3d way = m.Aim - m.Head;
                double away = way.Length;
                // A little in front of the lamps, so that they are lit themselves.
                double3 head = Ego(m.Head + way * (2.5 / away)), aim = Ego(m.Aim);
                float power = AtPad * (float)(away * away) * strength;
                Light beam = Light.CreateSpotLight(head, aim - head, (float)(6 * away), Outer, Inner, Colour, power);
                if ((m.Pad - nearest).Length < 1e-9) system.CreateLightInstance(beam, viewport);
                else if (rest.Count < system.MaxLights - 64) rest.Add(in beam);
                Light glow = Light.CreatePointLight(head, 7, Colour, 60 * strength);
                if (rest.Count < system.MaxLights - 64) rest.Add(in glow);
                Lit++;
            }

            double Ground(Vec3d dir) => body.GetTerrainHeightFromDirCcf(new double3(dir.X, dir.Y, dir.Z), accurate: true);
            double3 Ego(Vec3d p) => camera.EclToEgo(body.GetPositionEclFromCce(new double3(p.X, p.Y, p.Z).Transform(ccf2Cce)));
        }
        catch (Exception ex)
        {
            _off = true;
            Log.Warning($"Night lights: the launch site floodlights are off for this session: {ex}");
        }
    }
}
