using System.Reflection;
using EarthStream.Config;
using EarthStream.Core.Clutter;
using HarmonyLib;
using KSA;

namespace EarthStream.Clutter;

/// <summary>
/// Two plant kinds of our own, so that forest looks full (design 11 §4): trees on a 10 m grid and shrubs on a 4 m one,
/// standing only where the canopy map has them, as densely as it says.
/// </summary>
/// <remarks>
/// <para>The game's trees are at best 18 m apart, then thinned by a random pattern, the altitude (none below 7 m, so none
/// in most of Florida) and the biome. Packing them closer would cost memory over their whole 5.5 km and renumber them,
/// so they stay as they are and these fill up between them.</para>
/// <para>They are ordinary ecotypes made of the game's own tree models, so drawing, shadows, level of detail, launch pad
/// clearance and collisions are the game's. Fail-safe: their distribution texture is black, which plants nothing. Only
/// <see cref="Apply"/> swaps in a white one, and only when the spliced shader is there to say where they may stand.</para>
/// <para>Saves: the game writes a list of felled plants per ecotype and, in this build, does not read it back.</para>
/// </remarks>
internal static class ForestEcotypes
{
    public const string ForestKey = "EarthStreamForest", ScrubKey = "EarthStreamScrub";

    private static EarthStreamConfig? _config;

    public static string Status { get; private set; } = "off";

    public static bool Wanted(EarthStreamConfig config) => config.ForestFill && VegetationRuntime.Wanted(config);

    public static void Install(Harmony harmony, EarthStreamConfig config)
    {
        if (!Wanted(config))
        {
            Status = config.ForestFill ? "off (needs the tree mask on demand)" : "off (forestFill = false)";
            return;
        }
        MethodInfo? populate = AccessTools.DeclaredMethod(typeof(GroundClutterRenderer), nameof(GroundClutterRenderer.PopulatePlanetData), Type.EmptyTypes);
        if (populate == null)
        {
            Status = "off (game changed: PopulatePlanetData not found)";
            Log.Warning($"Forest: {Status}.");
            return;
        }
        _config = config;
        harmony.Patch(populate, prefix: new HarmonyMethod(typeof(ForestEcotypes), nameof(PopulatePrefix)));
        Status = "waiting for the clutter renderer";
    }

    /// <summary>Adds the two kinds to the body before the game makes its plant data. Runs again at each renderer build.</summary>
    private static void PopulatePrefix()
    {
        try
        {
            if (_config == null || FailSoft.Disabled) return;
            foreach (Celestial body in Universe.CurrentSystem!.All.OfType<Celestial>())
            {
                if (body.Id != _config.Body || body.BodyTemplate.GroundClutterReference is not { } clutter) continue;
                if (clutter.Ecotypes.Any(e => e.Key is ForestKey or ScrubKey)) return;
                ClutterEcotypeReference? small = clutter.Ecotypes.Find(e => e.Key == "SmallTree"), tall = clutter.Ecotypes.Find(e => e.Key == "Tree"),
                    shrub = clutter.Ecotypes.Find(e => e.Key == "Shrub");
                if (small == null || tall == null || shrub == null || small.ClutterObjectRefs.Count == 0 || tall.ClutterObjectRefs.Count == 0)
                {
                    Status = "off (the game's Tree, SmallTree or Shrub was not found)";
                    Log.Warning($"Forest: {Status}.");
                    return;
                }
                // Made first, added together: an error leaves the game's list as it was.
                ClutterEcotypeReference forest = Make(ForestKey, small, [.. small.ClutterObjectRefs, tall.ClutterObjectRefs[0]],
                    _config.ForestSpacingM, _config.ForestRangeM, 0.7f, 1.4f);
                ClutterEcotypeReference scrub = Make(ScrubKey, shrub, shrub.ClutterObjectRefs, 4, 600, 0.5f, 1.5f);
                clutter.Ecotypes.Add(forest);
                clutter.Ecotypes.Add(scrub);
                Status = $"trees every {_config.ForestSpacingM:0.#} m to {_config.ForestRangeM / 1000:0.#} km, shrubs every 4 m to 600 m";
                Log.Info($"Forest: {Status}.");
            }
        }
        catch (Exception ex)
        {
            Status = $"off ({ex.GetType().Name})";
            Log.Warning($"Forest: the extra plant kinds could not be added; only the game's own stand: {ex}");
        }
    }

    private static ClutterEcotypeReference Make(string key, ClutterEcotypeReference like, List<DataReference<ClutterObjectTemplate>> objects,
        double spacingM, double rangeM, float minScale, float maxScale)
    {
        GroundClutterPlacementReference p = like.Placement;
        return new ClutterEcotypeReference
        {
            Key = key,
            ClutterObjectRefs = objects,
            CollisionType = like.CollisionType,
            // Every biome and altitude: the canopy map decides. Cliffs stay bare, as for the game's plants.
            Placement = new GroundClutterPlacementReference
            {
                DistributionTextureReference = new DataReference<TextureReference> { Value = TextureReference.EmptyBlack },
                ObjectSeparation = new DistanceReference(spacingM),
                GenerationRange = new DistanceReference(rangeM),
                MinScale = new Vector3Reference((double)minScale),
                MaxScale = new Vector3Reference((double)maxScale),
                Orientation = p.Orientation,
                SlopeMaskStrength = p.SlopeMaskStrength,
                SlopeMaskContrast = p.SlopeMaskContrast,
                SlopeMaskBias = p.SlopeMaskBias,
            },
        };
    }

    /// <summary>What an ecotype of ours fills; None for the game's.</summary>
    public static ClutterFill FillOf(string ecotype) => ecotype switch
    {
        ForestKey => ClutterFill.Forest,
        ScrubKey => ClutterFill.Scrub,
        _ => ClutterFill.None,
    };

    /// <summary>Lets an ecotype of ours grow: from here on the spliced shader alone decides.</summary>
    public static void Apply(ref GroundClutterGpuResources.EcotypeData data) =>
        data.TextureHandles.DistributionId = (uint)TextureReference.EmptyWhite.BindlessHandle;
}
