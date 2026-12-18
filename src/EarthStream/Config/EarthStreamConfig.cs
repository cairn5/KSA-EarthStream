using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Params;
using EarthStream.Shader;
using Tomlet;
using Tomlet.Models;

namespace EarthStream.Config;

/// <summary>
/// Settings from the [EarthStream] table of the mod's mod.toml, with the player's own mod.local.toml beside it laid over
/// (same keys; never shipped, so an update keeps it). Every key is optional; a missing or malformed key keeps its default
/// and is reported, so a typo never stops the mod from loading.
/// <para>Paths: everything lives next to the mod by default (<see cref="ModPaths"/>). <see cref="ModDir"/> is the folder
/// holding mod.toml; relative paths are taken from there, never from the process's working directory.</para>
/// </summary>
public sealed record EarthStreamConfig
{
    public const string TableName = "EarthStream";

    /// <summary>The mod's own folder (mod.toml, EarthStream.dll); set by the loader. Empty in tools and tests.</summary>
    public string ModDir { get; init; } = "";

    /// <summary>Root of the generated data (pyramid\, sitegen\, buildings\ ...) as written: empty = the mod folder, relative = under it.</summary>
    public string DataRoot { get; init; } = "";

    /// <summary><see cref="DataRoot"/> as a full path.</summary>
    public string DataRootPath => ModPaths.DataRoot(ModDir, DataRoot);

    /// <summary>Folder holding one sub-folder per layer (format.md §3); empty = DataRoot\pyramid. None there = on-demand imagery only.</summary>
    public string Pyramid { get; init; } = "";

    public string PyramidPath => DataPath(Pyramid, "pyramid");

    /// <summary>Empty = the data root's <paramref name="name"/>; relative = under the data root; rooted = as written.</summary>
    private string DataPath(string path, string name) =>
        string.IsNullOrWhiteSpace(path) ? Path.Combine(DataRootPath, name) : ModPaths.Under(DataRootPath, path.Trim());

    /// <summary>Where launch-site data (sitegen\, buildings\) is looked for, in order: the mod's Sites folder, then the data root.</summary>
    public IReadOnlyList<string> SiteRoots => ModPaths.SiteRoots(ModDir, DataRootPath);

    /// <summary>Master switch for the virtual texture (needs the "vt" shader variant).</summary>
    public bool Streaming { get; init; } = true;

    /// <summary>Pool array layers; clamped again to the GPU's maxImageArrayLayers at start-up.</summary>
    public int PoolPages { get; init; } = 1024;

    /// <summary>Most pages copied into the pool per frame.</summary>
    public int UploadsPerFrame { get; init; } = 16;

    /// <summary>Log main-thread timing and GC pauses every 5 s (<see cref="EarthStream.FrameProbe"/>), for stutter.</summary>
    public bool FrameProbe { get; init; }

    public int IoThreads { get; init; } = 2;

    /// <summary>Camera page budget (also clamped to what the pool can hold).</summary>
    public int CameraPages { get; init; } = 640;

    /// <summary>Selection threshold: refine while one texel covers more than this many pixels.</summary>
    public double PixelsPerTexel { get; init; } = 1.0;

    /// <summary>Finest level to stream (5..18).</summary>
    public int MaxLevel { get; init; } = 18;

    /// <summary>Shader level bias: + samples sharper pages (more shimmer), - blurrier.</summary>
    public float LevelBias { get; init; }

    /// <summary>Seconds a new page takes to fade in over the coarser one, at any frame rate. 0 = at once.</summary>
    public double FadeSeconds { get; init; } = 1;

    /// <summary>0..1: pull the imagery's coarse luminance towards Earth_Diffuse, so the patch edge does not step.</summary>
    public float ColourMatch { get; init; }

    /// <summary>Multiplier on the imagery albedo.</summary>
    public float ColourGain { get; init; } = 1f;

    /// <summary>Biome detail tiling fades out under imagery between these sampled levels.</summary>
    public float DetailFadeStartLevel { get; init; } = 11f;
    public float DetailFadeEndLevel { get; init; } = 14f;

    /// <summary>Overall imagery opacity, 0..1 (A/B against stock without a restart).</summary>
    public float ImageryOpacity { get; init; } = 1f;

    /// <summary>Base-class max level for the two-class composite: <see cref="BaseLevelAuto"/> = from the layers,
    /// -1 = off (old behaviour: IO-side fill from any coarser layer), else 5..18.</summary>
    public int BaseMaxLevel { get; init; } = BaseLevelAuto;
    public const int BaseLevelAuto = -2;

    /// <summary>Catmull-Rom magnification of close-up imagery (false = plain bilinear).</summary>
    public bool BicubicMagnify { get; init; } = true;

    /// <summary>0..1: suppress the stock biome normal, roughness, metal and AO detail under imagery.</summary>
    public float MaterialSuppression { get; init; } = 1f;

    /// <summary>Stock colour-map mip the shader colour match compares against (0..12).</summary>
    public float StockMatchMip { get; init; } = 2f;

    /// <summary>
    /// Thin the stock ground clutter (trees, shrubs, grass) where imagery covers the ground, by the baked vegetation
    /// masks (research 05). Needs the imagery (not safe mode, shaderVariant "vt", streaming on).
    /// </summary>
    public bool ClutterMask { get; init; } = true;

    /// <summary>Policy for ecotypes without their own entry.</summary>
    public const string ClutterOtherKey = "Other";

    /// <summary>
    /// Per-ecotype thinning (Astronomicals.xml ecotype keys): under full imagery coverage a candidate is kept with
    /// probability cap · smoothstep(lo, hi, vegetation density). mod.toml: clutterTree = [lo, hi, cap] or false.
    /// </summary>
    public IReadOnlyDictionary<string, ClutterPolicy> ClutterPolicies { get; init; } = DefaultClutterPolicies();

    public static Dictionary<string, ClutterPolicy> DefaultClutterPolicies() => new(StringComparer.OrdinalIgnoreCase)
    {
        // Real Starbase/Boca Chica has no forest: pines only on the densest vegetation, and sparsely.
        ["Tree"] = new ClutterPolicy(0.62f, 0.95f, 0.30f, true),
        ["SmallTree"] = new ClutterPolicy(0.62f, 0.95f, 0.50f, true),
        ["Shrub"] = new ClutterPolicy(0.30f, 0.90f, 0.50f, true),
        ["Grass"] = new ClutterPolicy(0.15f, 0.45f, 1.00f, true),
        [ClutterOtherKey] = new ClutterPolicy(0.30f, 0.70f, 1.00f, true),
    };

    /// <summary>
    /// Per-layer thinning strength 0..1 by layer name, overriding the layer's clutter.json "strength" (default 1):
    /// 1 applies the ecotype policies in full under that layer, 0 leaves its stock clutter.
    /// mod.toml: clutterLayerStrength = { gulf_landsat202507 = 0.4 }.
    /// </summary>
    public IReadOnlyDictionary<string, float> ClutterLayerStrength { get; init; } = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Draw the merged building set (research 06, M7): visual-only meshes placed on the game terrain. Off in safe mode,
    /// and off by default until a windowed buildings run has passed (mod.toml buildings = true turns it on).
    /// </summary>
    public bool Buildings { get; init; }

    /// <summary>
    /// Building set (manifest.json + tiles\): the name of a set under <c>buildings\</c> of the <see cref="SiteRoots"/> (the
    /// mod's Sites first), or a rooted folder.
    /// </summary>
    public string BuildingsSet { get; init; } = "starbase_merged2";

    public IReadOnlyList<string> AdditionalBuildingSets { get; init; } = [];
    public bool SitePhotoCleanup { get; init; } = true;

    /// <summary>The folder of <see cref="BuildingsSet"/>: the first with a manifest, else the first looked at.</summary>
    public string BuildingsSetPath =>
        ModPaths.FindBuildingSet(SiteRoots, BuildingsSet, out IReadOnlyList<string> tried) ?? tried.FirstOrDefault() ?? BuildingsSet;

    /// <summary>
    /// <see cref="BuildingsSet"/> then <see cref="AdditionalBuildingSets"/>, each found as <see cref="ModPaths.FindBuildingSet"/>
    /// finds it: its folder, or null with the folders looked at.
    /// </summary>
    public IReadOnlyList<(string Set, string? Folder, IReadOnlyList<string> Tried)> BuildingSetFolders() =>
        AdditionalBuildingSets.Prepend(BuildingsSet).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => (s, ModPaths.FindBuildingSet(SiteRoots, s, out IReadOnlyList<string> tried), tried)).ToList();

    /// <summary>Which game renderer draws the buildings: PartModel (cascaded shadows) or StaticObjectModel (pad lighting).</summary>
    public BuildingsRenderer BuildingsRenderer { get; init; } = BuildingsRenderer.PartModel;

    /// <summary>Buildings cast cascaded shadows (LOD0 only; PartModel renderer only).</summary>
    public bool BuildingsShadows { get; init; } = true;

    /// <summary>LOD0 out to this distance (m), LOD1 beyond; 0 = the manifest's value.</summary>
    public double BuildingsLod0M { get; init; }

    /// <summary>Buildings smaller than this many pixels on screen are not drawn; 0 = the manifest's value.</summary>
    public double BuildingsMinPixels { get; init; }

    /// <summary>Hard draw distance in km; 0 = the manifest's value.</summary>
    public double BuildingsMaxKm { get; init; }

    /// <summary>Also draw buildings into the vessel reflection probes (6 faces of 128 px).</summary>
    public bool BuildingsInProbes { get; init; }

    /// <summary>Use the set's site atlas (materials\materials.json, M7b) when it has one; false = the plain M7a material.</summary>
    public bool BuildingsMaterials { get; init; } = true;

    /// <summary>Buildings from map data anywhere on Earth, made while the game runs (design 11 §3). Needs onDemand and meshArenaMB.</summary>
    public bool OnDemandBuildings { get; init; } = true;

    /// <summary>Roofs of on-demand buildings show the aerial photo where there is one; false = palette colours everywhere.</summary>
    public bool PhotoRoofs { get; init; } = true;

    /// <summary>Cars on mapped car parks within 1.5 km; where there is an aerial photo, only where it shows one. Needs onDemandBuildings.</summary>
    public bool ParkedCars { get; init; } = true;

    /// <summary>Mapped pylons, wind turbines, masts and water towers, out to 10 km. Needs onDemandBuildings.</summary>
    public bool Landmarks { get; init; } = true;

    /// <summary>MB of the game's shared mesh memory reserved at load for meshes made at run time (design 11 §3); 0 = none.</summary>
    public int MeshArenaMB { get; init; } = 96;

    /// <summary>Draw the made-up city that stress-tests the mesh arena (development only; needs meshArenaMB).</summary>
    public bool MeshArenaTest { get; init; }

    /// <summary>The slab KSAStarship puts at "Starbase OLM A": its three ground pieces (not the floodlight masts).</summary>
    public static readonly IReadOnlyList<string> DefaultHideGroundObjects =
        ["KSAStarbasePad_Subpart_BaseEdge", "KSAStarbasePad_Subpart_BaseTileA", "KSAStarbasePad_Subpart_BaseTileB"];

    /// <summary>
    /// StaticSubObject ids whose meshes are not drawn, so the imagery is the ground there (GroundOverride). Colliders
    /// and pad heights stay. Empty = hide nothing. Off in safe mode and whenever the imagery is off.
    /// </summary>
    public IReadOnlyList<string> HideGroundObjects { get; init; } = DefaultHideGroundObjects;

    /// <summary>Id of the body EarthStream draws on.</summary>
    public string Body { get; init; } = "Earth";

    /// <summary>
    /// Real terrain heights (research 09): a streamed height layer replaces the stock ground inside its coverage, on
    /// the GPU and for physics. Off in safe mode, and off by default until the M1 run has passed.
    /// </summary>
    public bool Heights { get; init; }

    /// <summary>
    /// Pyramid root used while heights are on: the height layer plus the imagery baked to go with it (sea kept);
    /// empty = DataRoot\pyramid_h1. With heights off, or when they cannot arm, <see cref="PyramidPath"/> is used.
    /// </summary>
    public string HeightsPyramid { get; init; } = "";

    public string HeightsPyramidPath => DataPath(HeightsPyramid, "pyramid_h1");

    /// <summary>Splice Ocean.frag so the far-ocean shore mask follows the real coast inside coverage (research 09 §5.4).</summary>
    public bool HeightsOceanMask { get; init; } = true;

    /// <summary>A craft on dry real ground is not in the sea (O1, research 09 §5.5).</summary>
    public bool HeightsOceanContactFix { get; init; } = true;

    /// <summary>Ocean height queries over dry real ground return the still level, not a wave (O2).</summary>
    public bool HeightsOceanQueryFix { get; init; } = true;

    /// <summary>No underwater pass for a camera over dry real ground (O3).</summary>
    public bool HeightsUnderwaterFix { get; init; } = true;

    /// <summary>Far water is drawn lower by vertex spacing x this, so it stays under the sagging ocean mesh; 0..0.1275.</summary>
    public float HeightsSagK { get; init; } = 0.003f;

    /// <summary>Upper limit of that sag in metres, 0..25.5.</summary>
    public float HeightsSagCapM { get; init; } = 5f;

    /// <summary>Far-ocean mask: water shallower than the first depth (m, 0..2.55) reads as land, deeper than the second (m, up to 25.5) as ocean.</summary>
    public float HeightsOceanMaskD0M { get; init; } = 0.15f;
    public float HeightsOceanMaskD1M { get; init; } = 0.8f;

    /// <summary>Level bias of the mesh's height lookup: - reads coarser (calmer), + finer; -4..4 in eighths.</summary>
    public float HeightsLevelBias { get; init; } = -0.5f;

    public bool HeightsDebugTint { get; init; }

    /// <summary>Draw the game's own terrain-height markers under the camera (the CPU height function) while heights are armed.</summary>
    public bool HeightsDebugMarkers { get; init; }

    // ---- section 10.8: elevation on demand ----

    /// <summary>
    /// Elevation on demand (design 10 §1, build section 10.8): Copernicus DEM GLO-30 baked into height pages as the
    /// camera needs them, under the hand-baked height layers (Starbase wins inside its coverage). Needs
    /// <see cref="Heights"/> and <see cref="OnDemand"/>. With it off only the hand-baked heights replace the game's ground.
    /// </summary>
    public bool OnDemandHeights { get; init; } = true;

    /// <summary>
    /// A baked elevation page is not switched in (stock to real) while any part of it is within this many metres of a
    /// craft that rests or flies low (see <see cref="OnDemandHeightsGuardAltitudeM"/>), so a landed craft never feels the
    /// ground move. 0..50,000.
    /// </summary>
    public double OnDemandHeightsGuardM { get; init; } = 2000;

    /// <summary>Craft below this radar altitude (m), or landed, splashed or rolling, hold the guard. 0..100,000.</summary>
    public double OnDemandHeightsGuardAltitudeM { get; init; } = 1000;

    /// <summary>
    /// Section 10.9: USGS 3DEP 1 m lidar DEMs (bare earth) as a finer height layer over GLO-30 in the contiguous US,
    /// L10..L15, found through the list of tiles that ships with the mod. Needs <see cref="OnDemandHeights"/>.
    /// </summary>
    public bool OnDemandHeights3dep { get; init; }

    /// <summary>
    /// The launch sites' ground that ships with the mod (its <c>Ground</c> folder: the Cape and Starbase, 20 x 20 km), in use from the
    /// first frame and without a network. Needs <see cref="OnDemandHeights"/>.
    /// </summary>
    public bool BundledGround { get; init; } = true;

    /// <summary>
    /// Trajectory prediction and prefetch (M5b, research 07): while the controlled vehicle can reach the ground, a
    /// worker predicts its path and impact and the pages there are streamed ahead of arrival.
    /// </summary>
    public bool Predict { get; init; } = true;

    /// <summary>Most of the streaming pool the predictor may hold (F_max = share x capacity), 0..0.6.</summary>
    public double PredictShare { get; init; } = 0.35;

    /// <summary>Pages needed within this many sim seconds count toward the predictor's floor; later ones fill spare room only.</summary>
    public double PredictLeadSeconds { get; init; } = 120;

    /// <summary>Above this time-warp factor no snapshots are taken and the plan is dropped.</summary>
    public double PredictMaxWarp { get; init; } = 10;

    /// <summary>Run the six dispersion paths (drag ±, density ±, cross-range ±) for the impact ellipse.</summary>
    public bool PredictDispersion { get; init; } = true;

    /// <summary>
    /// JSON lines (snapshots, plans, L11+ residency events, 1 Hz frames, the actual impact) to
    /// EarthStream-telemetry-&lt;stamp&gt;.jsonl in the game's log folder, for tools\prefetch_report.
    /// </summary>
    public bool PredictTelemetry { get; init; }

    /// <summary>Clip-stack face slots: 1 = the nadir face only, 2 = plus the nearer edge's face, 3 = both edge faces.</summary>
    public int FaceSlots { get; init; } = 3;

    /// <summary>
    /// On-demand imagery (design 10): the Sentinel-2 layer (and aerials where published) is baked from the network
    /// into a local page cache as the camera and the predictor need it. Off in safe mode.
    /// </summary>
    public bool OnDemand { get; init; } = true;

    /// <summary>Leave out the local pack layers the on-demand layers replace (gulf_landsat202507 by Sentinel-2; the
    /// Starbase NOAA and NAIP packs by the on-demand aerials, when that layer exists).</summary>
    public bool OnDemandReplacesLocal { get; init; } = true;

    /// <summary>Fetch and bake aerial photos on demand where published (when the build has the aerial layer).</summary>
    public bool OnDemandAerials { get; init; } = true;

    /// <summary>Roads and railways from map data painted into the ground where no aerial photo shows them (design 11 §2).</summary>
    public bool OnDemandRoads { get; init; } = true;

    /// <summary>Folder URL holding the map archives (transportation.pmtiles); "" = Overture's newest release.</summary>
    public string MapRoot { get; init; } = "";

    /// <summary>
    /// The on-demand water rule reads the game's own height map (Content/Core/Textures/Earth_Height.ktx2) to see where
    /// stock draws sea: open water fades to stock only there, and where stock has land (inland lakes, the strip between
    /// the real and the stock coast) the photo stays, over a plain water fill (review step2-gap-water). false = the old
    /// rule (open water fades everywhere). Each choice has its own bake versions.
    /// </summary>
    public bool OnDemandStockSea { get; init; } = true;

    /// <summary>
    /// The 10 m Sentinel-2 source of the on-demand layer at L9..L12 (section 10.9): "worldcover" (ESA WorldCover 2021,
    /// default) or "earthindex" (Earth Genome's Earth Index V7, Aug 2025 to Aug 2026). Each has its own cache layer.
    /// </summary>
    public Sentinel2Source S2Source { get; init; } = Sentinel2Source.WorldCover;

    /// <summary>
    /// Cache root for baked pages and fetched blocks as written: empty = the data root's cache folder (the mod folder's,
    /// unless dataRoot says otherwise); relative = under the mod folder; rooted = as written (several profiles can share one).
    /// </summary>
    public string CacheRoot { get; init; } = "";

    public string CacheRootPath => ModPaths.OrDefault(ModDir, CacheRoot, DataRootPath, "cache");

    /// <summary>Byte cap of the baked page cache, GB (least recently used pages go first).</summary>
    public double CacheMaxGB { get; init; } = 30;

    /// <summary>
    /// Cache layers whose pages at this level and coarser are never evicted (counted in the cap, kept even over it): the
    /// whole Earth's coarse Sentinel-2 (L5..L7, about 6 GB at ~330 m a pixel), so a craft sweeping the globe never fetches
    /// it twice. mod.toml: cacheKeepLevels = { ondemand_s2 = 7 }; {} = keep nothing.
    /// </summary>
    public IReadOnlyDictionary<string, int> CacheKeepLevels { get; init; } = DefaultCacheKeepLevels();

    public static Dictionary<string, int> DefaultCacheKeepLevels() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["ondemand_s2"] = 7,
        ["ondemand_s2ei"] = 7,
    };

    /// <summary>Byte cap of each cache group's fetched-block cache (Sentinel-2, aerials), GB.</summary>
    public double BlockCacheMaxGB { get; init; } = 2;

    /// <summary>Simultaneous HTTP range requests per cache group.</summary>
    public int FetchConcurrency { get; init; } = 24;

    /// <summary>Least time between the short garbage collections made while baking (<see cref="GcPacer"/>), ms; 0 = off.</summary>
    public int GcPaceMs { get; init; } = 200;

    /// <summary>Bake worker threads (below normal priority, separate from the page IO threads).</summary>
    public int BakeThreads { get; init; } = 12;

    /// <summary>Make the ground along an orbit or entry before it comes into view (<see cref="Core.Residency.OrbitCorridor"/>).</summary>
    public bool OrbitCorridor { get; init; } = true;

    /// <summary>No network: only what is already cached shows (a toggle in the on-demand window too).</summary>
    public bool FetchOffline { get; init; }

    /// <summary>
    /// Tree masks on demand (design 08 §1 vegetation tier): the Meta/WRI canopy height map baked into L13 clutter-mask
    /// pages (cache group "vegetation") round the camera, fed to the clutter mask as one more region under the hand-baked
    /// site masks. Needs <see cref="ClutterMask"/> and <see cref="OnDemand"/>.
    /// </summary>
    public bool OnDemandVegetation { get; init; } = true;

    /// <summary>
    /// City lights on the night side: NASA's 2016 night map from orbit, street lamps along mapped roads and lit windows
    /// close up (design 11 §5). Needs <see cref="OnDemand"/>.
    /// </summary>
    public bool NightLights { get; init; } = true;

    /// <summary>Street light on walls, warm windows and red roof lights (a splice in the part shader), and real lights at the nearest lamps.</summary>
    public bool BuildingLights { get; init; } = true;

    /// <summary>Brightness of the night lights, 1 = as tuned.</summary>
    public float NightGain { get; init; } = 1f;

    /// <summary>
    /// Fill forest and scrub with plants of our own where the canopy map has them, between the game's sparse ones
    /// (design 11 §4). Needs <see cref="OnDemandVegetation"/>. Read when the game loads.
    /// </summary>
    public bool ForestFill { get; init; } = true;

    /// <summary>
    /// Our own trees and shrubs by biome (research 12) in place of the game's conifers. Needs <see cref="ForestFill"/>. Read when the game loads.
    /// </summary>
    public bool BiomePlants { get; init; } = true;

    /// <summary>Grid spacing of the filling trees, m, and how far from the camera they stand, m. Memory grows with (range / spacing) squared.</summary>
    public double ForestSpacingM { get; init; } = 10;
    public double ForestRangeM { get; init; } = 3500;

    /// <summary>Edge of the vegetation window in L13 pages (about 1.1 km each): 14 = about 15 km, ~23 MB of VRAM.</summary>
    public int VegetationWindowPages { get; init; } = 14;

    /// <summary>No vegetation bakes or window moves while the camera is higher than this above the ground, km.</summary>
    public double VegetationMaxAltitudeKm { get; init; } = 15;

    /// <summary>
    /// Per ecotype: the cap used under the canopy map instead of the policy's own cap (0..1), or a negative value for an
    /// ecotype that ignores the canopy map (grass: a canopy map cannot see grass). Ecotypes not listed use "Other".
    /// mod.toml: vegetationCap = { Tree = 1.0, Grass = -1 }.
    /// </summary>
    public IReadOnlyDictionary<string, float> VegetationCaps { get; init; } = DefaultVegetationCaps();

    public static Dictionary<string, float> DefaultVegetationCaps() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tree"] = 1f,
        ["SmallTree"] = 1f,
        ["Shrub"] = 1f,
        ["Grass"] = -1f,
        [ClutterOtherKey] = 1f,
    };

    /// <summary>The vegetation cap of an ecotype: its own entry, else "Other", else 1.</summary>
    public float VegetationCapFor(string ecotype) =>
        VegetationCaps.TryGetValue(ecotype, out float c) ? c : VegetationCaps.TryGetValue(ClutterOtherKey, out float o) ? o : 1f;

    /// <summary>Master switch for the Planet.frag splice. Off = the game stays fully stock.</summary>
    public bool ShaderInjection { get; init; } = true;

    /// <summary>Which splice to compile. Passthrough proves the injection without changing a pixel.</summary>
    public ShaderVariant Variant { get; init; } = ShaderVariant.Streaming;

    /// <summary>Debug view at start-up; the EarthStream window can change it at run time.</summary>
    public DebugMode DebugMode { get; init; } = DebugMode.Off;

    /// <summary>Overlay opacity over the terrain albedo, 0..1.</summary>
    public float DebugOpacity { get; init; } = 0.6f;

    /// <summary>Show the small EarthStream window (debug mode toggle and status) at start-up.</summary>
    public bool ShowWindow { get; init; } = true;

    /// <summary>Key chord that shows or hides the EarthStream window, e.g. "Ctrl+Shift+E"; empty or "none" = no hotkey.</summary>
    public string WindowHotkey { get; init; } = "Ctrl+Shift+E";

    /// <summary>
    /// First-launch safety net: only the Planet.frag swap is installed, compiled with the debug overlays and showing
    /// the anchored checker. No imagery streaming, so no page pool, no IO threads and no pyramid reads.
    /// </summary>
    public bool SafeMode { get; init; }

    /// <summary>
    /// The imagery runtime stays asleep (no layers opened, no GPU memory) until the camera is within this many km
    /// of the body's mean surface. Above ~26,000 km the shader fades the imagery out anyway.
    /// </summary>
    public double ActivationAltitudeKm { get; init; } = 30_000;

    /// <summary>
    /// The settings actually used: with <see cref="SafeMode"/> on, the overlay-only variant with the checker and no
    /// streaming, whatever the other keys say. Without it, the config unchanged.
    /// </summary>
    public EarthStreamConfig Effective() => SafeMode
        ? this with { Variant = ShaderVariant.DebugOverlays, DebugMode = DebugMode.Checker, Streaming = false, Buildings = false, Predict = false, Heights = false, OnDemand = false }
        : this;

    /// <summary>
    /// Reads <c>&lt;modDir&gt;\mod.toml</c> and, when there, <c>mod.local.toml</c> beside it, and remembers
    /// <paramref name="modDir"/> for the paths. No mod.toml = the defaults. <paramref name="localUsed"/>: the override file was read.
    /// </summary>
    public static EarthStreamConfig Load(string modDir, List<string> warnings, out bool localUsed)
    {
        modDir = Path.GetFullPath(modDir);
        string tomlPath = Path.Combine(modDir, ModPaths.ConfigFileName), localPath = Path.Combine(modDir, ModPaths.LocalConfigFileName);
        string? main = ReadText(tomlPath, warnings), local = ReadText(localPath, warnings);
        localUsed = local != null;
        EarthStreamConfig config = main != null ? Parse(main, local, warnings) : local != null ? Parse("", local, warnings, mainRequired: false) : new EarthStreamConfig();
        return config with { ModDir = modDir };

        static string? ReadText(string path, List<string> warnings)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{Path.GetFileName(path)} could not be read, left out: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>Parses the [EarthStream] table of a mod.toml text. Problems go to <paramref name="warnings"/>.</summary>
    public static EarthStreamConfig Parse(string tomlText, List<string> warnings) => Parse(tomlText, null, warnings);

    /// <summary>
    /// Parses mod.toml's [EarthStream] table, then lays the keys of <paramref name="localText"/> (mod.local.toml: an
    /// [EarthStream] table, or the same keys at the top) over it. A local file that does not parse is reported and left out.
    /// </summary>
    public static EarthStreamConfig Parse(string tomlText, string? localText, List<string> warnings, bool mainRequired = true)
    {
        var config = new EarthStreamConfig();
        if (mainRequired && Table(tomlText, ModPaths.ConfigFileName, warnings, topLevelToo: false) is { } table)
            config = Apply(config, table, warnings, ModPaths.ConfigFileName);
        if (localText != null && Table(localText, ModPaths.LocalConfigFileName, warnings, topLevelToo: true) is { } local)
            config = Apply(config, local, warnings, ModPaths.LocalConfigFileName);
        return config;
    }

    private static TomlTable? Table(string text, string file, List<string> warnings, bool topLevelToo)
    {
        TomlDocument doc;
        try
        {
            doc = new TomlParser().Parse(text);
        }
        catch (Exception ex)
        {
            warnings.Add(topLevelToo ? $"{file} does not parse, left out: {ex.Message}" : $"{file} does not parse, using defaults: {ex.Message}");
            return null;
        }
        if (doc.TryGetValue(TableName, out TomlValue? tableValue) && tableValue is TomlTable table)
            return table;
        if (topLevelToo)
            return doc;
        warnings.Add($"{file} has no [{TableName}] table, using defaults");
        return null;
    }

    private static EarthStreamConfig Apply(EarthStreamConfig config, TomlTable table, List<string> warnings, string file)
    {
        foreach ((string key, TomlValue value) in table)
        {
            switch (key)
            {
                case "dataRoot":
                    // Empty is allowed here: it means the mod folder.
                    config = config with { DataRoot = value is TomlString dr ? dr.Value.Trim() : ReadString(key, value, config.DataRoot, warnings) };
                    break;
                case "body":
                    config = config with { Body = ReadString(key, value, config.Body, warnings) };
                    break;
                case "shaderInjection":
                    config = config with { ShaderInjection = ReadBool(key, value, config.ShaderInjection, warnings) };
                    break;
                case "shaderVariant":
                    config = config with { Variant = ReadEnum(key, value, config.Variant, warnings, ParseVariant) };
                    break;
                case "debugMode":
                    config = config with { DebugMode = ReadEnum(key, value, config.DebugMode, warnings, ParseDebugMode) };
                    break;
                case "debugOpacity":
                    config = config with { DebugOpacity = Math.Clamp(ReadFloat(key, value, config.DebugOpacity, warnings), 0f, 1f) };
                    break;
                case "showWindow":
                    config = config with { ShowWindow = ReadBool(key, value, config.ShowWindow, warnings) };
                    break;
                case "windowHotkey":
                    config = config with { WindowHotkey = ReadHotkey(key, value, config.WindowHotkey, warnings) };
                    break;
                case "safeMode":
                    config = config with { SafeMode = ReadBool(key, value, config.SafeMode, warnings) };
                    break;
                case "activationAltitudeKm":
                    config = config with { ActivationAltitudeKm = Math.Clamp(ReadFloat(key, value, (float)config.ActivationAltitudeKm, warnings), 10f, 1_000_000f) };
                    break;
                case "pyramid":
                    // Empty is allowed here: it means <dataRoot>\pyramid.
                    config = config with { Pyramid = value is TomlString p ? p.Value.Trim() : ReadString(key, value, config.Pyramid, warnings) };
                    break;
                case "streaming":
                    config = config with { Streaming = ReadBool(key, value, config.Streaming, warnings) };
                    break;
                case "poolPages":
                    config = config with { PoolPages = ReadInt(key, value, config.PoolPages, 64, 8192, warnings) };
                    break;
                case "frameProbe":
                    config = config with { FrameProbe = ReadBool(key, value, config.FrameProbe, warnings) };
                    break;
                case "uploadsPerFrame":
                    config = config with { UploadsPerFrame = ReadInt(key, value, config.UploadsPerFrame, 1, 64, warnings) };
                    break;
                case "ioThreads":
                    config = config with { IoThreads = ReadInt(key, value, config.IoThreads, 1, 8, warnings) };
                    break;
                case "cameraPages":
                    config = config with { CameraPages = ReadInt(key, value, config.CameraPages, 64, 8192, warnings) };
                    break;
                case "pixelsPerTexel":
                    config = config with { PixelsPerTexel = Math.Clamp(ReadFloat(key, value, (float)config.PixelsPerTexel, warnings), 0.25f, 8f) };
                    break;
                case "maxLevel":
                    config = config with { MaxLevel = ReadInt(key, value, config.MaxLevel, 5, 18, warnings) };
                    break;
                case "levelBias":
                    config = config with { LevelBias = Math.Clamp(ReadFloat(key, value, config.LevelBias, warnings), -4f, 4f) };
                    break;
                case "fadeSeconds":
                    config = config with { FadeSeconds = Math.Clamp(ReadFloat(key, value, (float)config.FadeSeconds, warnings), 0f, 5f) };
                    break;
                case "colourMatch":
                    config = config with { ColourMatch = Math.Clamp(ReadFloat(key, value, config.ColourMatch, warnings), 0f, 1f) };
                    break;
                case "colourGain":
                    config = config with { ColourGain = Math.Clamp(ReadFloat(key, value, config.ColourGain, warnings), 0.25f, 4f) };
                    break;
                case "detailFadeStartLevel":
                    config = config with { DetailFadeStartLevel = Math.Clamp(ReadFloat(key, value, config.DetailFadeStartLevel, warnings), 0f, 24f) };
                    break;
                case "detailFadeEndLevel":
                    config = config with { DetailFadeEndLevel = Math.Clamp(ReadFloat(key, value, config.DetailFadeEndLevel, warnings), 0f, 24f) };
                    break;
                case "baseMaxLevel":
                    config = config with { BaseMaxLevel = ReadBaseLevel(key, value, config.BaseMaxLevel, warnings) };
                    break;
                case "magnify":
                    config = config with { BicubicMagnify = ReadMagnify(key, value, config.BicubicMagnify, warnings) };
                    break;
                case "materialSuppression":
                    config = config with { MaterialSuppression = Math.Clamp(ReadFloat(key, value, config.MaterialSuppression, warnings), 0f, 1f) };
                    break;
                case "stockMatchMip":
                    config = config with { StockMatchMip = Math.Clamp(ReadFloat(key, value, config.StockMatchMip, warnings), 0f, 12f) };
                    break;
                case "imageryOpacity":
                    config = config with { ImageryOpacity = Math.Clamp(ReadFloat(key, value, config.ImageryOpacity, warnings), 0f, 1f) };
                    break;
                case "clutterMask":
                    config = config with { ClutterMask = ReadBool(key, value, config.ClutterMask, warnings) };
                    break;
                case "clutterLayerStrength":
                    config = config with { ClutterLayerStrength = ReadLayerStrengths(key, value, config.ClutterLayerStrength, warnings) };
                    break;
                case var k when k.StartsWith("clutter", StringComparison.Ordinal) && k.Length > "clutter".Length:
                {
                    string ecotype = k["clutter".Length..];
                    var policies = new Dictionary<string, ClutterPolicy>(config.ClutterPolicies, StringComparer.OrdinalIgnoreCase);
                    ClutterPolicy fallback = policies.TryGetValue(ecotype, out ClutterPolicy existing) ? existing
                        : policies.GetValueOrDefault(ClutterOtherKey, ClutterPolicy.Disabled);
                    policies[ecotype] = ReadClutterPolicy(key, value, fallback, warnings);
                    config = config with { ClutterPolicies = policies };
                    break;
                }
                case "buildings":
                    config = config with { Buildings = ReadBool(key, value, config.Buildings, warnings) };
                    break;
                case "sitePhotoCleanup":
                    config = config with { SitePhotoCleanup = ReadBool(key, value, config.SitePhotoCleanup, warnings) };
                    break;
                case "additionalBuildingSets":
                    config = config with { AdditionalBuildingSets = ReadIdList(key, value, config.AdditionalBuildingSets, warnings) };
                    break;
                case "buildingsSet":
                    config = config with { BuildingsSet = ReadString(key, value, config.BuildingsSet, warnings) };
                    break;
                case "buildingsRenderer":
                    config = config with { BuildingsRenderer = ReadEnum(key, value, config.BuildingsRenderer, warnings, ParseBuildingsRenderer) };
                    break;
                case "buildingsShadows":
                    config = config with { BuildingsShadows = ReadBool(key, value, config.BuildingsShadows, warnings) };
                    break;
                case "buildingsLod0M":
                    config = config with { BuildingsLod0M = Math.Clamp(ReadFloat(key, value, (float)config.BuildingsLod0M, warnings), 0f, 20_000f) };
                    break;
                case "buildingsMinPixels":
                    config = config with { BuildingsMinPixels = Math.Clamp(ReadFloat(key, value, (float)config.BuildingsMinPixels, warnings), 0f, 64f) };
                    break;
                case "buildingsMaxKm":
                    config = config with { BuildingsMaxKm = Math.Clamp(ReadFloat(key, value, (float)config.BuildingsMaxKm, warnings), 0f, 200f) };
                    break;
                case "predict":
                    config = config with { Predict = ReadBool(key, value, config.Predict, warnings) };
                    break;
                case "predictShare":
                    config = config with { PredictShare = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.PredictShare, warnings), 0f, 0.6f), 6) };
                    break;
                case "predictLeadSeconds":
                    config = config with { PredictLeadSeconds = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.PredictLeadSeconds, warnings), 10f, 1800f), 6) };
                    break;
                case "predictMaxWarp":
                    config = config with { PredictMaxWarp = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.PredictMaxWarp, warnings), 1f, 1000f), 6) };
                    break;
                case "predictDispersion":
                    config = config with { PredictDispersion = ReadBool(key, value, config.PredictDispersion, warnings) };
                    break;
                case "predictTelemetry":
                    config = config with { PredictTelemetry = ReadBool(key, value, config.PredictTelemetry, warnings) };
                    break;
                case "faceSlots":
                    config = config with { FaceSlots = ReadInt(key, value, config.FaceSlots, 1, 3, warnings) };
                    break;
                case "onDemand":
                    config = config with { OnDemand = ReadBool(key, value, config.OnDemand, warnings) };
                    break;
                case "onDemandReplacesLocal":
                    config = config with { OnDemandReplacesLocal = ReadBool(key, value, config.OnDemandReplacesLocal, warnings) };
                    break;
                case "onDemandRoads":
                    config = config with { OnDemandRoads = ReadBool(key, value, config.OnDemandRoads, warnings) };
                    break;
                case "mapRoot":
                    // Empty is allowed here: it means Overture's newest release.
                    config = config with { MapRoot = value is TomlString mr ? mr.Value.Trim() : ReadString(key, value, config.MapRoot, warnings) };
                    break;
                case "onDemandAerials":
                    config = config with { OnDemandAerials = ReadBool(key, value, config.OnDemandAerials, warnings) };
                    break;
                case "onDemandStockSea":
                    config = config with { OnDemandStockSea = ReadBool(key, value, config.OnDemandStockSea, warnings) };
                    break;
                case "s2Source":   // section 10.9
                    config = config with { S2Source = ReadEnum(key, value, config.S2Source, warnings, ParseS2Source) };
                    break;
                case "cacheRoot":
                    // Empty is allowed here: it means <dataRoot>\cache.
                    config = config with { CacheRoot = value is TomlString cr ? cr.Value.Trim() : ReadString(key, value, config.CacheRoot, warnings) };
                    break;
                case "cacheKeepLevels":
                    config = config with { CacheKeepLevels = ReadKeepLevels(key, value, config.CacheKeepLevels, warnings) };
                    break;
                case "cacheMaxGB":
                    config = config with { CacheMaxGB = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.CacheMaxGB, warnings), 0.5f, 4000f), 3) };
                    break;
                case "blockCacheMaxGB":
                    config = config with { BlockCacheMaxGB = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.BlockCacheMaxGB, warnings), 0.1f, 1000f), 3) };
                    break;
                case "fetchConcurrency":
                    config = config with { FetchConcurrency = ReadInt(key, value, config.FetchConcurrency, 1, 32, warnings) };
                    break;
                case "gcPaceMs":
                    config = config with { GcPaceMs = ReadInt(key, value, config.GcPaceMs, 0, 10_000, warnings) };
                    break;
                case "bakeThreads":
                    config = config with { BakeThreads = ReadInt(key, value, config.BakeThreads, 1, 24, warnings) };
                    break;
                case "fetchOffline":
                    config = config with { FetchOffline = ReadBool(key, value, config.FetchOffline, warnings) };
                    break;
                case "orbitCorridor":
                    config = config with { OrbitCorridor = ReadBool(key, value, config.OrbitCorridor, warnings) };
                    break;
                case "onDemandVegetation":
                    config = config with { OnDemandVegetation = ReadBool(key, value, config.OnDemandVegetation, warnings) };
                    break;
                case "buildingLights":
                    config = config with { BuildingLights = ReadBool(key, value, config.BuildingLights, warnings) };
                    break;
                case "nightLights":
                    config = config with { NightLights = ReadBool(key, value, config.NightLights, warnings) };
                    break;
                case "nightGain":
                    config = config with { NightGain = Math.Clamp(ReadFloat(key, value, config.NightGain, warnings), 0f, 10f) };
                    break;
                case "forestFill":
                    config = config with { ForestFill = ReadBool(key, value, config.ForestFill, warnings) };
                    break;
                case "biomePlants":
                    config = config with { BiomePlants = ReadBool(key, value, config.BiomePlants, warnings) };
                    break;
                case "forestSpacingM":
                    config = config with { ForestSpacingM = Math.Clamp(ReadFloat(key, value, (float)config.ForestSpacingM, warnings), 6f, 30f) };
                    break;
                case "forestRangeM":
                    config = config with { ForestRangeM = Math.Clamp(ReadFloat(key, value, (float)config.ForestRangeM, warnings), 500f, 5500f) };
                    break;
                case "vegetationWindowPages":
                    config = config with { VegetationWindowPages = ReadInt(key, value, config.VegetationWindowPages, 4, 24, warnings) };
                    break;
                case "vegetationMaxAltitudeKm":
                    config = config with { VegetationMaxAltitudeKm = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.VegetationMaxAltitudeKm, warnings), 1f, 200f), 3) };
                    break;
                case "vegetationCap":
                    config = config with { VegetationCaps = ReadVegetationCaps(key, value, config.VegetationCaps, warnings) };
                    break;
                case "buildingsInProbes":
                    config = config with { BuildingsInProbes = ReadBool(key, value, config.BuildingsInProbes, warnings) };
                    break;
                case "onDemandBuildings":
                    config = config with { OnDemandBuildings = ReadBool(key, value, config.OnDemandBuildings, warnings) };
                    break;
                case "photoRoofs":
                    config = config with { PhotoRoofs = ReadBool(key, value, config.PhotoRoofs, warnings) };
                    break;
                case "parkedCars":
                    config = config with { ParkedCars = ReadBool(key, value, config.ParkedCars, warnings) };
                    break;
                case "landmarks":
                    config = config with { Landmarks = ReadBool(key, value, config.Landmarks, warnings) };
                    break;
                case "meshArenaMB":
                    config = config with { MeshArenaMB = (int)Math.Clamp(ReadFloat(key, value, config.MeshArenaMB, warnings), 0f, 512f) };
                    break;
                case "meshArenaTest":
                    config = config with { MeshArenaTest = ReadBool(key, value, config.MeshArenaTest, warnings) };
                    break;
                case "buildingsMaterials":
                    config = config with { BuildingsMaterials = ReadBool(key, value, config.BuildingsMaterials, warnings) };
                    break;
                case "hideGroundObjects":
                    config = config with { HideGroundObjects = ReadIdList(key, value, config.HideGroundObjects, warnings) };
                    break;
                case "heights":
                    config = config with { Heights = ReadBool(key, value, config.Heights, warnings) };
                    break;
                case "heightsPyramid":
                    // Empty is allowed here: it means <dataRoot>\pyramid_h1.
                    config = config with { HeightsPyramid = value is TomlString hp ? hp.Value.Trim() : ReadString(key, value, config.HeightsPyramid, warnings) };
                    break;
                case "heightsOceanMask":
                    config = config with { HeightsOceanMask = ReadBool(key, value, config.HeightsOceanMask, warnings) };
                    break;
                case "heightsOceanContactFix":
                    config = config with { HeightsOceanContactFix = ReadBool(key, value, config.HeightsOceanContactFix, warnings) };
                    break;
                case "heightsOceanQueryFix":
                    config = config with { HeightsOceanQueryFix = ReadBool(key, value, config.HeightsOceanQueryFix, warnings) };
                    break;
                case "heightsUnderwaterFix":
                    config = config with { HeightsUnderwaterFix = ReadBool(key, value, config.HeightsUnderwaterFix, warnings) };
                    break;
                case "heightsSagK":
                    config = config with { HeightsSagK = Math.Clamp(ReadFloat(key, value, config.HeightsSagK, warnings), 0f, 0.1275f) };
                    break;
                case "heightsSagCapM":
                    config = config with { HeightsSagCapM = Math.Clamp(ReadFloat(key, value, config.HeightsSagCapM, warnings), 0f, 25.5f) };
                    break;
                case "heightsOceanMaskDepthM":
                {
                    (float d0, float d1) = ReadDepthPair(key, value, (config.HeightsOceanMaskD0M, config.HeightsOceanMaskD1M), warnings);
                    config = config with { HeightsOceanMaskD0M = d0, HeightsOceanMaskD1M = d1 };
                    break;
                }
                case "heightsLevelBias":
                    config = config with { HeightsLevelBias = Math.Clamp(ReadFloat(key, value, config.HeightsLevelBias, warnings), -4f, 4f) };
                    break;
                case "heightsDebugTint":
                    config = config with { HeightsDebugTint = ReadBool(key, value, config.HeightsDebugTint, warnings) };
                    break;
                case "heightsDebugMarkers":
                    config = config with { HeightsDebugMarkers = ReadBool(key, value, config.HeightsDebugMarkers, warnings) };
                    break;
                case "onDemandHeights":   // section 10.8
                    config = config with { OnDemandHeights = ReadBool(key, value, config.OnDemandHeights, warnings) };
                    break;
                case "bundledGround":
                    config = config with { BundledGround = ReadBool(key, value, config.BundledGround, warnings) };
                    break;
                case "onDemandHeights3dep":   // section 10.9
                    config = config with { OnDemandHeights3dep = ReadBool(key, value, config.OnDemandHeights3dep, warnings) };
                    break;
                case "onDemandHeightsGuardM":
                    config = config with { OnDemandHeightsGuardM = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.OnDemandHeightsGuardM, warnings), 0f, 50000f), 3) };
                    break;
                case "onDemandHeightsGuardAltitudeM":
                    config = config with { OnDemandHeightsGuardAltitudeM = Math.Round(Math.Clamp(ReadFloat(key, value, (float)config.OnDemandHeightsGuardAltitudeM, warnings), 0f, 100000f), 3) };
                    break;
                default:
                    warnings.Add(file == ModPaths.ConfigFileName ? $"unknown key '{key}' in [{TableName}] ignored" : $"unknown key '{key}' in {file} ignored");
                    break;
            }
        }
        return config;
    }

    /// <summary>{ layer = level, ... }: each layer a cache folder name, each level 0..18. Replaces the defaults ({} = keep nothing).</summary>
    private static IReadOnlyDictionary<string, int> ReadKeepLevels(string key, TomlValue value, IReadOnlyDictionary<string, int> fallback, List<string> warnings)
    {
        if (value is not TomlTable table)
        {
            warnings.Add($"'{key}' should be an inline table like {{ ondemand_s2 = 7 }}; keeping the defaults");
            return fallback;
        }
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string layer, TomlValue v) in table)
        {
            if (v is TomlLong l && l.Value is >= 0 and <= 18 && System.Text.RegularExpressions.Regex.IsMatch(layer, "^[A-Za-z0-9_.-]{1,64}$") && !layer.StartsWith('.'))
                result[layer] = (int)l.Value;
            else
                warnings.Add($"'{key}.{layer}' = {v.SerializedValue} is not a level 0..18 of a cache layer; ignored");
        }
        return result;
    }

    public static DebugMode? ParseDebugMode(string text) => text.Trim().ToLowerInvariant() switch
    {
        "off" or "none" => DebugMode.Off,
        "checker" => DebugMode.Checker,
        "faceuv" or "face-uv" or "face_uv" => DebugMode.FaceUv,
        "level" or "levels" or "heat" or "levelheat" => DebugMode.LevelHeat,
        "residency" or "resident" => DebugMode.Residency,
        _ => null,
    };

    public static BuildingsRenderer? ParseBuildingsRenderer(string text) => text.Trim().ToLowerInvariant() switch
    {
        "partmodel" or "part" or "parts" => BuildingsRenderer.PartModel,
        "staticobject" or "static" or "staticobjects" => BuildingsRenderer.StaticObject,
        _ => null,
    };

    public static Sentinel2Source? ParseS2Source(string text) => text.Trim().ToLowerInvariant() switch
    {
        "worldcover" or "worldcover2021" => Sentinel2Source.WorldCover,
        "earthindex" or "earthindexv7" or "earth-index" => Sentinel2Source.EarthIndex,
        _ => null,
    };

    public static ShaderVariant? ParseVariant(string text) => text.Trim().ToLowerInvariant() switch
    {
        "passthrough" => ShaderVariant.Passthrough,
        "overlays" or "debugoverlays" or "debug" => ShaderVariant.DebugOverlays,
        "vt" or "streaming" or "imagery" => ShaderVariant.Streaming,
        _ => null,
    };

    private static int ReadBaseLevel(string key, TomlValue value, int fallback, List<string> warnings)
    {
        if (value is TomlString s && s.Value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
            return BaseLevelAuto;
        if (value is TomlLong l && (l.Value == -1 || (l.Value >= 5 && l.Value <= 18)))
            return (int)l.Value;
        warnings.Add($"'{key}' = {value.SerializedValue} is not \"auto\", -1 or a level 5..18; keeping {(fallback == BaseLevelAuto ? "auto" : fallback.ToString())}");
        return fallback;
    }

    private static bool ReadMagnify(string key, TomlValue value, bool fallback, List<string> warnings)
    {
        string? text = value is TomlString s ? s.Value.Trim().ToLowerInvariant() : null;
        if (text is "bicubic" or "catmull-rom" or "catmullrom") return true;
        if (text is "bilinear" or "linear") return false;
        warnings.Add($"'{key}' = {value.SerializedValue} is not \"bicubic\" or \"bilinear\"; keeping {(fallback ? "bicubic" : "bilinear")}");
        return fallback;
    }

    private static ClutterPolicy ReadClutterPolicy(string key, TomlValue value, ClutterPolicy fallback, List<string> warnings)
    {
        if (value is TomlBoolean b)
            return fallback with { Enabled = b.Value };
        if (value is TomlArray array && array.Count == 3)
        {
            var n = new float[3];
            for (int i = 0; i < 3; i++)
            {
                if (array[i] is TomlDouble d) n[i] = (float)d.Value;
                else if (array[i] is TomlLong l) n[i] = l.Value;
                else { n[0] = float.NaN; break; }
            }
            if (n.All(x => x >= 0f && x <= 1f) && n[1] > n[0])
                return new ClutterPolicy(n[0], n[1], n[2], true);
        }
        warnings.Add($"'{key}' = {value.SerializedValue} is not [lo, hi, cap] (each 0..1, hi > lo) or true/false; keeping {fallback}");
        return fallback;
    }

    private static IReadOnlyDictionary<string, float> ReadLayerStrengths(string key, TomlValue value, IReadOnlyDictionary<string, float> fallback,
        List<string> warnings)
    {
        if (value is not TomlTable table)
        {
            warnings.Add($"'{key}' should be an inline table like {{ gulf_landsat202507 = 0.4 }}; keeping the layers' own strengths");
            return fallback;
        }
        var result = new Dictionary<string, float>(fallback, StringComparer.OrdinalIgnoreCase);
        foreach ((string layer, TomlValue v) in table)
        {
            double? n = v switch { TomlDouble d => d.Value, TomlLong l => l.Value, _ => null };
            if (n is { } x && x >= 0 && x <= 1)
                result[layer] = (float)x;
            else
                warnings.Add($"'{key}.{layer}' = {v.SerializedValue} is not a number 0..1; ignored");
        }
        return result;
    }

    private static IReadOnlyDictionary<string, float> ReadVegetationCaps(string key, TomlValue value, IReadOnlyDictionary<string, float> fallback,
        List<string> warnings)
    {
        if (value is not TomlTable table)
        {
            warnings.Add($"'{key}' should be an inline table like {{ Tree = 1.0, Grass = -1 }}; keeping the defaults");
            return fallback;
        }
        var result = new Dictionary<string, float>(fallback, StringComparer.OrdinalIgnoreCase);
        foreach ((string ecotype, TomlValue v) in table)
        {
            double? n = v switch { TomlDouble d => d.Value, TomlLong l => l.Value, _ => null };
            if (n is { } x && double.IsFinite(x) && x <= 1)
                result[ecotype] = x < 0 ? -1f : (float)x;
            else
                warnings.Add($"'{key}.{ecotype}' = {v.SerializedValue} is not a number up to 1 (negative = ignore the canopy map); ignored");
        }
        return result;
    }

    /// <summary>[d0, d1] in metres with 0 <= d0 < d1, inside what the atlas header can carry (centimetres and decimetres in a byte).</summary>
    private static (float, float) ReadDepthPair(string key, TomlValue value, (float D0, float D1) fallback, List<string> warnings)
    {
        if (value is TomlArray { Count: 2 } array)
        {
            double? d0 = array[0] switch { TomlDouble d => d.Value, TomlLong l => l.Value, _ => null };
            double? d1 = array[1] switch { TomlDouble d => d.Value, TomlLong l => l.Value, _ => null };
            if (d0 is { } a && d1 is { } b && a >= 0 && a <= 2.55 && b > a && b <= 25.5)
                return ((float)a, (float)b);
        }
        warnings.Add($"'{key}' = {value.SerializedValue} is not [d0, d1] in metres (0 <= d0 <= 2.55, d0 < d1 <= 25.5); keeping [{fallback.D0}, {fallback.D1}]");
        return fallback;
    }

    private static string ReadHotkey(string key, TomlValue value, string fallback, List<string> warnings)
    {
        if (value is TomlString s && (Hotkey.IsNone(s.Value) || Hotkey.Parse(s.Value) != null))
            return s.Value.Trim();
        warnings.Add($"'{key}' = {value.SerializedValue} is not a key chord like \"Ctrl+Shift+E\" (or \"none\"); keeping '{fallback}'");
        return fallback;
    }

    private static IReadOnlyList<string> ReadIdList(string key, TomlValue value, IReadOnlyList<string> fallback, List<string> warnings)
    {
        if (value is TomlArray array && array.All(v => v is TomlString t && !string.IsNullOrWhiteSpace(t.Value)))
            return array.Select(v => ((TomlString)v).Value.Trim()).Distinct(StringComparer.Ordinal).ToList();
        warnings.Add($"'{key}' should be a list of ids like [\"A\", \"B\"] ([] = none); keeping {fallback.Count} id(s)");
        return fallback;
    }

    private static string ReadString(string key, TomlValue value, string fallback, List<string> warnings)
    {
        if (value is TomlString s && !string.IsNullOrWhiteSpace(s.Value))
            return s.Value;
        warnings.Add($"'{key}' should be a non-empty string; keeping '{fallback}'");
        return fallback;
    }

    private static bool ReadBool(string key, TomlValue value, bool fallback, List<string> warnings)
    {
        if (value is TomlBoolean b)
            return b.Value;
        warnings.Add($"'{key}' should be true or false; keeping {fallback}");
        return fallback;
    }

    private static int ReadInt(string key, TomlValue value, int fallback, int min, int max, List<string> warnings)
    {
        if (value is TomlLong l)
        {
            if (l.Value >= min && l.Value <= max)
                return (int)l.Value;
            warnings.Add($"'{key}' = {l.Value} is outside {min}..{max}; using {Math.Clamp(l.Value, min, max)}");
            return (int)Math.Clamp(l.Value, min, max);
        }
        warnings.Add($"'{key}' should be a whole number; keeping {fallback}");
        return fallback;
    }

    private static float ReadFloat(string key, TomlValue value, float fallback, List<string> warnings)
    {
        switch (value)
        {
            case TomlDouble d:
                return (float)d.Value;
            case TomlLong l:
                return l.Value;
            default:
                warnings.Add($"'{key}' should be a number; keeping {fallback}");
                return fallback;
        }
    }

    private static T ReadEnum<T>(string key, TomlValue value, T fallback, List<string> warnings, Func<string, T?> parse) where T : struct
    {
        if (value is TomlString s && parse(s.Value) is T parsed)
            return parsed;
        warnings.Add($"'{key}' = {value.SerializedValue} is not a known value; keeping {fallback}");
        return fallback;
    }
}

/// <summary>
/// A key chord from mod.toml: optional Ctrl, Shift and Alt plus one key named as Dear ImGui names it ("E", "F7",
/// "Backslash"...). Pure text handling; the window maps <see cref="Key"/> to the game's ImGuiKey.
/// </summary>
public sealed record Hotkey(bool Ctrl, bool Shift, bool Alt, string Key)
{
    public static bool IsNone(string text) => string.IsNullOrWhiteSpace(text) || text.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses "Ctrl+Shift+E" style text (any case, spaces allowed); null if it is not one key plus modifiers.</summary>
    public static Hotkey? Parse(string text)
    {
        if (IsNone(text))
            return null;
        bool ctrl = false, shift = false, alt = false;
        string? key = null;
        foreach (string raw in text.Split('+'))
        {
            string part = raw.Trim();
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control":
                    ctrl = true;
                    break;
                case "shift":
                    shift = true;
                    break;
                case "alt":
                    alt = true;
                    break;
                default:
                    if (part.Length == 0 || key != null || !part.All(char.IsLetterOrDigit))
                        return null;
                    key = part.Length == 1 ? part.ToUpperInvariant() : char.ToUpperInvariant(part[0]) + part[1..];
                    break;
            }
        }
        return key == null ? null : new Hotkey(ctrl, shift, alt, key);
    }

    public override string ToString() => (Ctrl ? "Ctrl+" : "") + (Shift ? "Shift+" : "") + (Alt ? "Alt+" : "") + Key;
}

/// <summary>The game renderer that draws EarthStream buildings (research 06 §3.4).</summary>
public enum BuildingsRenderer
{
    /// <summary>PartModel (MeshIndirect shaders): casts cascaded shadows, has emissive. The default.</summary>
    PartModel,
    /// <summary>StaticObjectModel (StaticObject shaders): lit like the launch pads, no cascaded shadows.</summary>
    StaticObject,
}

/// <summary>mod.toml <c>s2Source</c> (section 10.9): the 10 m Sentinel-2 source of the on-demand layer. Mirrors
/// <c>EarthStream.Bake.Layers.S2Source</c> (this file also builds into ShaderCheck, which has no Bake reference).</summary>
public enum Sentinel2Source
{
    WorldCover,
    EarthIndex,
}
