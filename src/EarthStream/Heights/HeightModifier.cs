using Brutal.Numerics;
using EarthStream.Core;
using EarthStream.Core.Heights;
using KSA;

namespace EarthStream.Heights;

/// <summary>
/// The terrain modifier EarthStream appends to the covered body's list (research 09 §1.3, G2). To the stock shaders
/// it is a decal that adds nothing: amplitude 0, radius 1 m at the north pole. The spliced Decal pipelines recognise
/// its seed and read the height atlas from its texture slot instead; on the CPU, <see cref="Evaluate"/> is where the
/// game's accurate height function gets the real ground.
/// </summary>
internal sealed class HeightModifier : ModifierReference
{
    public const string EntryKey = "EarthStream_Heights";

    /// <summary>After BeachProfile (100) and the launch-site decals (9999), so it has the last word inside coverage.</summary>
    public const int EntryOrder = 1_000_000;

    public HeightModifier()
    {
        Key = EntryKey;
        Type = ProceduralModifiersRenderData.ModifierType.Decal;
        Requirements = ProceduralModifiersRenderData.ModifierRequirements.Texture;
        Order = new IntegerReference(EntryOrder);
        Enabled = true;
    }

    public override void OnDataLoad(Mod mod)
    {
        base.OnDataLoad(mod);
        // The base clears the list; one entry reserves one slot of planetModifierTextures[] (KSAsource 260259-260285).
        // The slot's view is replaced with the atlas view before the planet renderer writes its descriptors (G3).
        TextureReferences.Add(TextureReference.EmptyBlack);
    }

    public override ProceduralModifiersRenderData.ModifierRenderParams ToRenderData(int modifierIndex, int modifierTextureIndex = 0)
    {
        ProceduralModifiersRenderData.ModifierRenderParams p = base.ToRenderData(modifierIndex, modifierTextureIndex);
        p.NoiseType = ProceduralModifiersRenderData.ModifierType.Decal;
        p.Seed = ClipmapLayout.Seed;
        p.IntParam1 = HeightRuntime.RecordSlot(modifierTextureIndex);
        p.IntParam2 = 1;
        p.IntParam3 = 0;
        p.Amplitude = 0f;
        p.FloatParam1 = 0f;
        p.FloatParam2 = 0f;
        p.FloatParam3 = 1f;
        // Not 0: the stock decal divides by the radius and feeds 1 - smooth to a smoothstep; either as 0 gives NaN,
        // and NaN times amplitude 0 is still NaN.
        p.FloatParam4 = 1f;
        p.FloatParam5 = 0f;
        p.FloatParam6 = 0f;
        p.FloatParam7 = 0f;
        p.FloatParam8 = 1f;
        p.FloatParam9 = 0f;
        p.FloatParam10 = 0.5f;
        return p;
    }

    /// <summary>
    /// Called by CelestialTerrain.GetTerrainHeight (accurate path) on the main thread, the vehicle solver thread and
    /// pool threads. <paramref name="heightKm"/> is metres despite its name. Never throws; a no-op until armed.
    /// </summary>
    public override void Evaluate(ProceduralModifiersRenderData renderData, ref ProceduralModifiersRenderData.ModifierInputData modData,
        ref float heightKm, ref float3 gradient)
    {
        HeightField? field = HeightRuntime.Field;
        if (field == null || !field.Active)
        {
            HeightRuntime.CountPreArmEvaluate();
            return;
        }
        try
        {
            double3 d = modData.Direction;
            var direction = new Vec3d(d.X, d.Y, d.Z);
            if (CapeRelief.OnBridge(direction) && OnDemandHeights.CapeActive && PadPosePatch.Detached)
            {
                heightKm = (float)CapeRelief.DeckHeight;
                gradient *= 0f;
                return;
            }
            if (OnDemandHeights.FullSurvey && CapeRelief.TryInterior(direction, out double survey))
            {
                heightKm = (float)(survey + OnDemandHeights.CapeDatum);
                gradient *= 0f;
                return;
            }
            if (!field.TrySample(direction, out float h, out float c) || !(c > 0f) || !float.IsFinite(h))
                return;
            c = MathF.Min(c, 1f);
            // At full coverage the stock height drops out altogether, so a NaN from an earlier modifier ends here.
            float mixed = c >= 1f ? h : heightKm + (h - heightKm) * c;
            if (!float.IsFinite(mixed))
                return;
            heightKm = mixed;
            gradient *= 1f - c;
        }
        catch (Exception ex)
        {
            HeightRuntime.CountEvaluateError(ex);
        }
    }
}
