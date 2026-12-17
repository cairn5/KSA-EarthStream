using System.Runtime.CompilerServices;
using EarthStream.Core;
using EarthStream.Core.Heights;
using HarmonyLib;
using KSA;

namespace EarthStream.Heights;

/// <summary>KSA samples the visible pad every frame, but remembers collider positions per simulation and body.
/// Invalidate on the simulation thread once after arming or replacing the ground at the Cape.</summary>
internal static class PadPosePatch
{
    private sealed class Seen { public int Epoch; }
    private static readonly ConditionalWeakTable<ConstraintSim, Seen> Simulations = new();
    private static int _epoch;

    public static void Install(Harmony harmony)
    {
        var target = AccessTools.DeclaredMethod(typeof(ConstraintSim), nameof(ConstraintSim.UpdateStaticObjectCollider));
        if (target == null || AccessTools.DeclaredField(typeof(ConstraintSim), "_launchPadsResolved")?.FieldType != typeof(bool))
        {
            Log.Warning("Heights: KSA pad cache unavailable. Existing simulations may retain the old pad altitude.");
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(PadPosePatch), nameof(BeforeCollider)));
    }

    // ResolveStaticObject caches the shared prefab on each landmark. Detach only the
    // Cape instance so the render, collision and spawn-height paths all see the same terrain.
    private static readonly System.Reflection.FieldInfo? ObjectField = AccessTools.DeclaredField(typeof(LocationReference), "_staticObject");
    private static LocationReference? _cape;
    private static object? _stock;
    internal static bool Detached => _cape != null;

    // Pads a launch site draws as a circle of concrete: the craft stands on the ground itself. Same way, any number.
    private static readonly List<(LocationReference Place, object Stock, Vec3d Dir)> _circles = [];

    public static void Restore()
    {
        foreach (var (place, stock, _) in _circles)
            if (place.GetStaticObject() == null) ObjectField!.SetValue(place, stock);
        _circles.Clear();
        RestoreCape();
    }

    private static void RestoreCape()
    {
        if (_cape != null && _stock != null && _cape.GetStaticObject() == null)
            ObjectField!.SetValue(_cape, _stock);
        _cape = null;
        _stock = null;
    }

    private static void Circles(Celestial body)
    {
        if (ObjectField == null) return;
        Vec3d[] circles = [.. LaunchSites.Pads.Where(p => p.CircleM > 0).Select(p => CubeMap.LatLonToDirection(p.At.Lat, p.At.Lon))];
        if (circles.Length == 0) return;
        foreach (var loc in body.BodyTemplate.Locations)
        {
            if (loc.GetStaticObject() is not { } prefab) continue;
            var dir = new Vec3d(loc.ForwardCcf.X, loc.ForwardCcf.Y, loc.ForwardCcf.Z).Normalized();
            if (!circles.Any(c => (dir - c).Length * CubeMap.EarthRadiusMeters < 30)) continue;
            ObjectField.SetValue(loc, null);
            _circles.Add((loc, prefab, dir));
            Log.Info($"Heights: the stock pad of {loc.Key} is left out; its launch site has a concrete circle.");
        }
    }

    public static void Refresh()
    {
        if (HeightRuntime.Armed && HeightRuntime.Body is { } earth) Circles(earth);
        if (HeightRuntime.Armed && OnDemandHeights.CapeActive && HeightRuntime.Body is { } body)
        {
            if (_cape == null && ObjectField != null)
                foreach (var loc in body.BodyTemplate.Locations)
                {
                    if (loc.Key != "CCSFS LC-39A" || loc.GetStaticObject() is not { } prefab) continue;
                    var dir = new Vec3d(loc.ForwardCcf.X, loc.ForwardCcf.Y, loc.ForwardCcf.Z);
                    if ((dir - PadGround.CapeDirection).Length * CubeMap.EarthRadiusMeters > 2) continue;
                    ObjectField.SetValue(loc, null);
                    (_cape, _stock) = (loc, prefab);
                    Log.Info("Heights: LC-39A stock object detached. Terrain deck and surveyed trench active.");
                    break;
                }
            if (_cape == null) Log.Warning("Heights: LC-39A stock pad could not be detached.");
        }
        else if (HeightRuntime.Armed) RestoreCape();
        else Restore();
        Interlocked.Increment(ref _epoch);
    }

    public static void GroundChanged(IReadOnlyList<PageKey> pages)
    {
        foreach (var key in pages)
            if (PageKey.FromDirection(PadGround.CapeDirection, key.Level) == key || _circles.Exists(c => PageKey.FromDirection(c.Dir, key.Level) == key))
            {
                Refresh();
                return;
            }
    }

    private static void BeforeCollider(ConstraintSim __instance, ref bool ____launchPadsResolved)
    {
        int epoch = Volatile.Read(ref _epoch);
        Seen seen = Simulations.GetValue(__instance, static _ => new Seen());
        if (seen.Epoch == epoch) return;
        ____launchPadsResolved = false;
        seen.Epoch = epoch;
    }
}
