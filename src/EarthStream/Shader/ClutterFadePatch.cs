namespace EarthStream.Shader;

/// <summary>
/// The text splice for Core's CullInstances.comp. The game dissolves a plant in when it comes back into range, but one that was
/// just placed is there at once; with ground and woods arriving while the camera looks, whole hillsides popped in. Here a placed
/// plant takes the same way in, a little slower. What comes into view by turning the camera is there at once, as before, and
/// so is a tree a craft has knocked loose. Pure text, shared with tools/ShaderCheck.
/// </summary>
public static class ClutterFadePatch
{
    public const string ShaderId = "GroundClutterCull";
    public const string CorePath = "Shaders/Planet/GroundClutter/CullInstances.comp";

    public static SpliceResult Build(string stockText) => ShaderSplicer.Splice(stockText,
    [
        // A place with no plant: whatever is put there later comes from nothing. The dispatch is rounded up, so past the last cell the block is not ours.
        new SpliceAnchor("empty place", "result.packedInfo = PackCullInfo(LOD_COUNT, 0, LOD_COUNT);  // Invalid LOD = culled", SplicePosition.Before, """
                // EarthStream: new plants fade in
                #ifndef DISPLACED_INSTANCES
                if (!isValid && selectionID / NUM_OBJECTS_PER_CELL < viewportCellSlotCount)
                {
                    LodFadeData esNone;
                    esNone.lodInfo = SetLodFadeResidencyId(EncodeLodInfo(false, LOD_COUNT), residencyId);
                    esNone.fadeProgress = 1.0;
                    lodFadeData[fadeID] = esNone;
                }
                #endif
            """.Replace("\r\n", "\n")),
        new SpliceAnchor("new cell", "lodFade.lodInfo = EncodeLodInfo(true, LOD_COUNT - 1);", SplicePosition.After,
            "                if (!justAppeared) lodFade.lodInfo = EncodeLodInfo(false, LOD_COUNT);"),
        // The game's fade takes 0.25 s; from nothing it takes 0.8 s.
        new SpliceAnchor("fade time", "LodFadeData outLodFade = ProcessLodFade(lodFade, global.camera.deltaTime, resultLod, resultPreviousLod);", SplicePosition.After, """
                        if (resultPreviousLod >= LOD_COUNT && outLodFade.fadeProgress < 1.0)
                            outLodFade.fadeProgress = max(0.0, outLodFade.fadeProgress - 2.75 * global.camera.deltaTime);
            """.Replace("\r\n", "\n")),
        // Shadows: each plant's comes at its own moment of the fade, so the shade under a wood builds up with it.
        new SpliceAnchor("shadow state", "for (int i = 0; i < numFrusta; i++)", SplicePosition.Before, """
                        bool esNoShadow = false;
                        #ifndef DISPLACED_INSTANCES
                        LodFadeData esFade = lodFadeData[fadeID];
                        bool esGenerated;
                        uint esPrevious;
                        DecodeLodInfo(esFade.lodInfo, esGenerated, esPrevious);
                        esNoShadow = GetLodFadeResidencyId(esFade.lodInfo) != residencyId
                            || (esPrevious >= LOD_COUNT && (esFade.fadeProgress >= 1.0 || esFade.fadeProgress < fract(float(globalID & 1023u) * 0.61803)));
                        #endif
            """.Replace("\r\n", "\n")),
        new SpliceAnchor("shadow", "if (IsSphereOutsideFrustum(egoPos, worldBoundingSphereRadius, i))", SplicePosition.Before,
            "                if (esNoShadow) break;"),
    ]);
}
