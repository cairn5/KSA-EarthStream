namespace EarthStream.Params;

/// <summary>
/// Where the EarthStream parameter block lives inside the per-viewport UVOffsets UBO, and what each vec4 slot holds.
/// This is pure data with no game types, so tools/ShaderCheck links it and checks it against the ES_* defines in
/// mod/Shaders/EarthStream.glsl.
/// </summary>
/// <remarks>
/// The UBO is <c>vec4 biomeMaterialOffsets[128][16]</c> (std140, 32 KiB) at set 2 binding 1 (Core Planet.glsl).
/// The engine fills rows [0, 2 * NumBiomeMaterials) and copies only those (PlanetRenderer.UpdateUvOffsets), so
/// rows <see cref="FirstRow"/>..127 are free: 16 rows of 16 vec4 = 256 slots = 4 KiB per viewport per frame.
/// </remarks>
public static class ParamsLayout
{
    public const int RowsTotal = 128;
    public const int SlotsPerRow = 16;
    public const int BytesPerSlot = 16;

    public const int FirstRow = 112;
    public const int SlotCount = (RowsTotal - FirstRow) * SlotsPerRow; // 256

    /// <summary>Byte offset of slot 0 from the start of one viewport's UBO range.</summary>
    public const int TailByteOffset = FirstRow * SlotsPerRow * BytesPerSlot; // 28672

    public const int BlockBytes = SlotCount * BytesPerSlot; // 4096

    /// <summary>Bytes one viewport's UBO range must at least have for the tail to exist.</summary>
    public const int RequiredRangeBytes = RowsTotal * SlotsPerRow * BytesPerSlot; // 32768

    public const int SlotHeader = 0;
    public const int SlotBody = 1;
    public const int SlotAnchorDirHi = 2;
    public const int SlotAnchorDirLo = 3;
    public const int SlotAnchorUv = 4;
    public const int SlotCamToAnchor = 5;
    public const int SlotDebug = 6;
    public const int SlotChecker0 = 7;
    public const int SlotChecker1 = 8;
    public const int SlotChecker2 = 9;
    /// <summary>x albedo pool, y launch site plate, z indirection tables, w its fade.</summary>
    public const int SlotVtHandles = 10;
    /// <summary>x coarsest table level, y finest table level, z level bias (+ = sharper), w table size in pages.</summary>
    public const int SlotVtParams = 11;
    /// <summary>x/y levels over which biome detail fades out under imagery, z luminance match strength, w colour gain.</summary>
    public const int SlotVtBlend = 12;
    /// <summary>xyz face held by clip-stack face slot 0/1/2 (-1 = unused; the slots are face-agnostic), w overall imagery opacity.</summary>
    public const int SlotVtFaces = 13;
    /// <summary>
    /// x base-class max level B (-1 = no base composite in the shader), y magnification filter (0 bilinear, 1 Catmull-Rom),
    /// z stock material/normal suppression under imagery (0..1), w stock colour-map mip for the shader colour match.
    /// </summary>
    public const int SlotVtBlend2 = 14;
    /// <summary>
    /// x bitmask of the faces whose plane this viewport's anchor faces (dot ≥ <see cref="AnchoredFaceMinDot"/>): those
    /// faces use the anchored uv path, the others the plain fp32 direction capped at <see cref="AbsoluteMaxLevel"/>;
    /// y that cap; zw reserved.
    /// </summary>
    public const int SlotVtFaceMask = 15;
    /// <summary>Slot of table t = (level - 5) * 3 + faceSlot: x origin x, y origin y (pages), z 1 if valid, w level.</summary>
    public const int SlotClipOrigins = 16;
    public const int ClipOriginCount = 42; // 14 levels x 3 face slots
    /// <summary>Slots 58..63: the anchor's uv on face f's plane, f = 0..5: xy hi, zw lo (only meaningful where the mask bit is set).</summary>
    public const int SlotFaceAnchorUv = 58;
    public const int FaceAnchorUvCount = 6;
    /// <summary>Night: x map handle (2D array, a level a layer), y gain, zw camera longitude and latitude (radians).</summary>
    public const int SlotNight = 64;
    /// <summary>Street lamp window: x handle (-1 = none), y face, z size (texels), w fade.</summary>
    public const int SlotNightStreet = 65;
    /// <summary>Street lamp window: xy first texel on its level's grid, z that level.</summary>
    public const int SlotNightStreetOrigin = 66;
    /// <summary>Slots 67..71, map levels 2..6: xy camera in the window (pixels), z corner tile (x + 4 y), w opacity (0 = not there).</summary>
    public const int SlotNightLevels = 67;
    public const int NightLevelCount = EarthStream.Core.Night.NightWindow.Levels;
    /// <summary>The town window, between the two: as 65 and 66.</summary>
    public const int SlotNightTown = 73;
    public const int SlotNightTownOrigin = 74;
    /// <summary>The region window, wider and coarser still.</summary>
    public const int SlotNightRegion = 75;
    public const int SlotNightRegionOrigin = 76;
    /// <summary>The launch site whose plate is drawn: xyz marker direction (CCF) high part, w plate size (m).</summary>
    public const int SlotSiteUpHi = 77;
    /// <summary>xyz marker direction low part, w the plate's west edge (m east of the marker).</summary>
    public const int SlotSiteUpLo = 78;
    /// <summary>xyz east at the marker, w the plate's north edge (m north of the marker).</summary>
    public const int SlotSiteEast = 79;
    /// <summary>xyz north at the marker.</summary>
    public const int SlotSiteNorth = 80;

    /// <summary>Smallest cosine between the anchor and a face axis for that face's anchored path (bounds |p/q| ≤ 5).</summary>
    public const double AnchoredFaceMinDot = 0.2;
    /// <summary>Finest level the plain (unanchored) fp32 path may sample: 0.06 L12 texels of fp32 uv error at most.</summary>
    public const int AbsoluteMaxLevel = 12;

    public const uint Magic = 0x31305345u; // "ES01" little-endian
    /// <summary>2: VT slots 10..13 and the clip-origin slots carry data. 3: slot 14 (two-class composite, magnification,
    /// material suppression, stock-match mip). 4: multi-face (research 07 §5.5): face-agnostic slots in 13, the
    /// anchored-face mask in 15, per-face anchor uv in 58..63, whole-face L5/L6 tables at layers 42..53. 5: night lights in 64..72.
    /// 6: town and region windows in 73..76. 7: the launch site in 77..80.</summary>
    public const uint LayoutVersion = 7u;
    /// <summary>Stored as the float -1: handles travel as exact float values (see <see cref="ParamsBlock"/>).</summary>
    public const float NoHandle = -1f;

    public const uint FlagBodyActive = 1u;
    public const uint FlagVtEnabled = 2u;
    public const uint FlagNightEnabled = 4u;

    /// <summary>Checker cell sizes in metres at face centre, one per checker slot.</summary>
    public static readonly double[] CheckerCellMetres = [1.0, 10.0, 100.0];

    /// <summary>
    /// The engine's rows end at 2 * numBiomeMaterials. The task brief asks for a strict "&lt; FirstRow" check, which
    /// keeps one row of slack over the exact bound (rows are 0-based, so 2n == FirstRow would still not overlap).
    /// </summary>
    public static bool FitsBesideEngineRows(int numBiomeMaterials) => numBiomeMaterials >= 0 && numBiomeMaterials * 2 < FirstRow;
}

/// <summary>Debug views drawn by the spliced shader. Values match ES_DEBUG_* in EarthStream.glsl.</summary>
public enum DebugMode : uint
{
    Off = 0,
    Checker = 1,
    FaceUv = 2,
    /// <summary>Hue by the level of the page actually sampled (L5 blue .. L18 red).</summary>
    LevelHeat = 3,
    /// <summary>Green where the wanted level is resident, yellow to red by how many levels short, grey where stock.</summary>
    Residency = 4,
}
