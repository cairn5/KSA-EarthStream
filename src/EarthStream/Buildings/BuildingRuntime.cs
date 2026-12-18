using System.Globalization;
using System.Reflection;
using Brutal.Numerics;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using HarmonyLib;
using KSA;
using GltfLoader = Brutal.GltfApi.GltfLoader;

namespace EarthStream.Buildings;

/// <summary>
/// Visual-only buildings (research 06, milestone M7): merged site sets from tools/buildings/merge_buildings.py,
/// drawn through the game's own mesh path, standing on the game's own terrain (datum A).
/// </summary>
/// <remarks>
/// Hooks, each resolved by reflection; if one is missing nothing installs and the game is stock:
/// <list type="bullet">
/// <item>Prefix on <c>ModLibrary.Bind(Renderer)</c>: loads every building mesh with the game's glTF loader
/// (<c>GltfLoader</c> → <c>MeshReference.Load</c> → <c>DeviceMeshInterleaved</c>) and builds one
/// <c>PartModelModule.Template</c> per building and LOD. Interleaved meshes share one vertex and one index buffer that
/// the first binder sizes, so this must run before <c>Bind</c>; if the shared buffer is already built it refuses.</item>
/// <item>Postfix on <c>Celestial.UpdateRenderData(IViewport, int)</c> for the configured body: samples the terrain
/// under every footprint once per session (time-sliced, main viewport), then adds one instance per visible building
/// per viewport with a camera-relative matrix built in double, as the game does for launch-pad static objects.</item>
/// </list>
/// Fail-soft: any exception in a hook switches buildings off for the session; the imagery and the rest of the game
/// carry on. Nothing is written to saves; there is no collider and no landmark (plan D8).
/// </remarks>
internal sealed class BuildingRuntime
{
    private const string HarmonyId = "earthstream.buildings";
    private const double SiteGateM = 60_000;        // nothing is drawn beyond this distance from the site origin
    private const double SampleGateM = 200_000;     // terrain sampling starts within this distance
    private const double NoFrustumCullM = 2_000;    // near tiles are never frustum-culled: their shadows fall into view
    private const int SamplesPerFrame = 300;
    private const int ReadyWarnFrames = 600;
    private const double PadClearanceMarginM = 5.0;

    private static Harmony? _harmony;
    private static EarthStreamConfig _config = new();
    private static BuildingRuntime[] _sites = [];
    public static IReadOnlyList<BuildingRuntime> Sites => _sites;
    public static bool Installed => _sites.Length > 0;
    public static string Status { get; private set; } = "not installed";
    private readonly BuildingMaterials _materials = new();
    private readonly string _dir;
    private readonly bool _prepared;
    internal void AddPhotoLayer(EarthStream.Core.Packs.SitePhotoSource source)
    {
        if (_prepared)
            source.Add(Path.Combine(_dir, "ground"), () => !_failed);
    }

    public string Name => _set.Set;
    private readonly BuildingSet _set;
    private BuildingLodSettings _lod = new();
    private Entry[] _entries = [];
    private TileGroup[] _tiles = [];
    private volatile bool _failed;
    private bool _loaded;
    private int _waitFrames;
    private int _sampleBuilding;
    private bool _placementDone, _refreshing;
    private HashSet<PageKey> _footprintPages = [];
    private int _groundChanged;

    internal static void GroundChanged(IReadOnlyList<PageKey> pages)
    {
        foreach (var site in _sites)
        {
            var affected = Volatile.Read(ref site._footprintPages);
            foreach (var page in pages)
                if (affected.Contains(page))
                {
                    Interlocked.Exchange(ref site._groundChanged, 1);
                    break;
                }
        }
    }
    private List<(double E, double N, double R, string Name)>? _pads;

    /// <summary>User switch (config buildings, window checkbox). Turning it off only stops adding instances.</summary>
    public static bool Enabled { get; set; }

    public string SiteStatus { get; private set; } = "not installed";

    public int MeshesLoaded { get; private set; }
    public int Placed { get; private set; }
    public int Skipped { get; private set; }
    public double LandmarkHeight { get; private set; } = double.NaN;
    public int[] SpreadHistogram { get; private set; } = new int[BasePlacement.SpreadBinLabels.Length];
    public IReadOnlyList<string> SkippedList => SkippedReasons;
    public IReadOnlyList<string> Attribution => _set.Attribution;
    public FrameCounts Last { get; private set; }

    private readonly List<string> SkippedReasons = [];

    public readonly record struct FrameCounts(int Lod0, int Lod1, int Culled, int TilesDrawn, int TilesCulled, double Milliseconds);

    private sealed class Entry
    {
        public required BuildingInfo Info;
        public PartModelModule.Template? T0, T1;
        public PartModel? P0, P1;
        public StaticObjectModel? S0, S1;
        public SurfaceFrame Frame;
        public Vec3d CentreCcf;
        public BaseResult Base;
        public bool Placed;
        public bool Skip;
        public int PreviousLod = BuildingLod.Culled;
        public double[] Heights = [];
        public int NextSample;
    }

    private sealed class TileGroup
    {
        public required BuildingTile Tile;
        public required Entry[] Entries;
        public Vec3d CentreCcf;
        public double Radius;
    }

    public static void Install(EarthStreamConfig config)
    {
        _config = config;
        Enabled = config.Buildings;
        if (!config.Buildings)
        {
            Status = config.SafeMode ? "off (safe mode)" : "off (buildings = false)";
            return;
        }
        MethodInfo? bind = AccessTools.DeclaredMethod(typeof(ModLibrary), nameof(ModLibrary.Bind));
        MethodInfo? update = AccessTools.DeclaredMethod(typeof(Celestial), nameof(Celestial.UpdateRenderData), [typeof(IViewport), typeof(int)]);
        if (bind == null || bind.GetParameters().Length != 1 || update == null)
        {
            Status = "off (game changed: ModLibrary.Bind or Celestial.UpdateRenderData not found)";
            Log.Warning($"Buildings: {Status}.");
            return;
        }
        if (DeviceMeshInterleaved.Shared.IsBuilt)
        {
            Status = "off: the game's shared mesh buffer is already built (EarthStream loaded too late)";
            Log.Error($"Buildings: {Status}.");
            return;
        }

        var sites = new List<BuildingRuntime>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string set, string? found, IReadOnlyList<string> tried) in config.BuildingSetFolders())
        {
            if (found == null)
            {
                Log.Warning($"Buildings: set '{set}' left out: no manifest.json in {string.Join(" or ", tried)}.");
                continue;
            }
            string dir = found;
            if (!seen.Add(dir)) continue;
            string manifest = Path.Combine(dir, "manifest.json");
            if (config.SitePhotoCleanup && config.BuildingsMaterials && Directory.Exists(Path.Combine(dir, "prepared")))
            {
                try
                {
                    using var stream = File.OpenRead(manifest);
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                    string prepared = Path.Combine(dir, "prepared", "v3", hash);
                    if (!File.Exists(Path.Combine(prepared, "ground", "layer.json")))
                        prepared = Path.Combine(dir, "prepared", "v2", hash);
                    if (!File.Exists(Path.Combine(prepared, "ground", "layer.json")))
                        prepared = Path.Combine(dir, "prepared", "v1", hash);
                    if (File.Exists(Path.Combine(prepared, "ground", "layer.json")) &&
                        File.Exists(Path.Combine(prepared, "materials", "materials.json")) && AddSite(prepared, true))
                        continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Log.Warning($"Buildings: ignoring prepared imagery for {dir}: {ex.Message}");
                }
            }
            AddSite(dir, false);
        }

        bool AddSite(string directory, bool prepared)
        {
            var messages = new List<string>();
            BuildingSet? set = BuildingSet.Load(Path.Combine(directory, "manifest.json"), messages);
            foreach (string m in messages.Take(20))
                Log.Warning($"Buildings {directory}: {m}");
            if (set == null || set.Buildings.Count == 0 || sites.Any(site => site._set.Material == set.Material)
                || set.Tiles.Any(t => !File.Exists(Path.Combine(directory, t.File))))
            {
                Log.Warning($"Buildings: incomplete or duplicate site in {directory}, skipping.");
                return false;
            }
            sites.Add(new BuildingRuntime(config, directory, set, prepared));
            return true;
        }
        if (sites.Count == 0)
        {
            Status = "off: no usable site packs";
            return;
        }
        _sites = sites.ToArray();
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(bind, prefix: new HarmonyMethod(typeof(BuildingRuntime), nameof(BindPrefix)));
        _harmony.Patch(update, postfix: new HarmonyMethod(typeof(BuildingRuntime), nameof(UpdateRenderDataPostfix)));
        Status = string.Join(", ", sites.Select(s => s.Name));
    }

    private BuildingRuntime(EarthStreamConfig config, string dir, BuildingSet set, bool prepared)
    {
        _prepared = prepared;
        _dir = dir;
        _set = set;
        const double margin = 0.002; // about 200 m
        var replacements = set.Buildings.Where(b => !b.Supplement).ToArray();
        if (replacements.Length > 0)
            _area = new Area(replacements.Min(b => b.Anchor.Lat) - margin, replacements.Max(b => b.Anchor.Lat) + margin,
                replacements.Min(b => b.Anchor.Lon) - margin, replacements.Max(b => b.Anchor.Lon) + margin);
        _lod = new BuildingLodSettings(
            config.BuildingsLod0M > 0 ? config.BuildingsLod0M : set.Lod.Lod0MaxM,
            set.Lod.Hysteresis,
            config.BuildingsMinPixels > 0 ? config.BuildingsMinPixels : set.Lod.MinPixels,
            config.BuildingsMaxKm > 0 ? config.BuildingsMaxKm * 1000 : set.Lod.MaxDistanceM);
        Log.Info($"Buildings: {set.Buildings.Count} buildings, {set.Tiles.Count} tiles from {dir}; renderer {config.BuildingsRenderer}, "
                 + $"LOD0 to {_lod.Lod0MaxM:F0} m, cull under {_lod.MinPixels:F1} px or beyond {_lod.MaxDistanceM / 1000:F0} km.");
    }

    /// <summary>
    /// Whether a place lies in this set's area (the box of its buildings): there the set is the truth, with its own
    /// exclusions, and the on-demand buildings stay away. Any thread.
    /// </summary>
    public static bool Covers(LatLon at, bool landmark = false)
    {
        foreach (var site in _sites)
            if (site.Contains(at, landmark))
                return true;
        return false;
    }

    private bool Contains(LatLon at, bool landmark) =>
        (!landmark || !_set.KeepLandmarks) &&
        !_failed && _area != null && at.Lat >= _area.South && at.Lat <= _area.North &&
        at.Lon >= _area.West && at.Lon <= _area.East;

    private sealed record Area(double South, double North, double West, double East);
    private readonly Area? _area;

    public static void Shutdown()
    {
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
        }
        catch (Exception ex)
        {
            Log.Warning($"Buildings: unpatching failed: {ex.Message}");
        }
        _harmony = null;
        _sites = [];
    }

    private void Fail(string where, Exception ex)
    {
        _failed = true;
        SiteStatus = $"off after an error in {where} ({ex.GetType().Name}); see the log";
        Log.Error($"Buildings: {where} threw; {Name} is off for this session, everything else carries on. {ex}");
    }

    // ---- loading (ModLibrary.Bind prefix) ----------------------------------------------------------------------

    private static void BindPrefix()
    {
        foreach (var site in _sites)
            site.Bind();
    }

    private void Bind()
    {
        if (_failed || _loaded)
            return;
        try
        {
            LoadMeshes(_set);
        }
        catch (Exception ex)
        {
            Fail("the mesh load (ModLibrary.Bind prefix)", ex);
        }
    }

    private void LoadMeshes(BuildingSet set)
    {
        _loaded = true;
        if (DeviceMeshInterleaved.Shared.IsBuilt)
        {
            // A game update moved Bind or the buffer build: adding meshes now would overrun the shared buffer.
            _failed = true;
            SiteStatus = "off: the shared mesh buffer was already built at Bind";
            Log.Error($"Buildings: {SiteStatus}; no meshes loaded.");
            return;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string dir = _dir;
        PbrMaterialReference plain = MakeMaterial(set.Material);
        PbrMaterialReference material = plain;
        if (_config.BuildingsMaterials)
            material = _materials.TryMake(dir, set.Material, plain) ?? plain;
        else
            Log.Info("Buildings: materials: default (M7a): buildingsMaterials = false.");
        var byTile = set.Buildings.GroupBy(b => b.Tile).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var entries = new List<Entry>();
        var tiles = new List<TileGroup>();
        int meshes = 0;
        foreach (BuildingTile tile in set.Tiles)
        {
            if (!byTile.TryGetValue(tile.Id, out List<BuildingInfo>? members))
                continue;
            string path = Path.Combine(dir, tile.File);
            if (!File.Exists(path))
            {
                Log.Warning($"Buildings: {path} is missing; its {members.Count} buildings are left out.");
                continue;
            }
            var tileEntries = new List<Entry>();
            using (var loader = new GltfLoader(path))
            {
                var index = new Dictionary<string, int>(StringComparer.Ordinal);
                var gltfMeshes = loader.GltfJson.Meshes;
                for (int i = 0; i < gltfMeshes.Length; i++)
                    if (gltfMeshes[i].Name is { Length: > 0 } n)
                        index[n] = i;
                foreach (BuildingInfo b in members)
                {
                    if (b.Meshes.Any(m => !index.ContainsKey(m.Mesh)))
                    {
                        Log.WarnOnce("buildings-mesh-" + b.Osm, $"Buildings: {b.Osm}: a mesh is missing from {tile.File}; left out.");
                        continue;
                    }
                    var e = new Entry { Info = b };
                    foreach (BuildingMesh m in b.Meshes)
                    {
                        var mesh = new MeshReference { Id = m.Mesh, Simple = false, Interleaved = true };
                        mesh.Load(loader, index[m.Mesh], createDeviceMesh: true); // registers the binder, reserves shared space
                        meshes++;
                        var template = new PartModelModule.Template
                        {
                            Key = m.Key, // before anything reads Hash
                            Mesh = new DataReference<MeshReference> { Value = mesh },
                            Material = new DataReference<PbrMaterialReference> { Value = material },
                            ShadowCaster = m.Shadow && _config.BuildingsShadows,
                        };
                        if (m.Lod == 0)
                            e.T0 = template;
                        else
                            e.T1 = template;
                    }
                    if (_config.BuildingsRenderer == BuildingsRenderer.StaticObject)
                    {
                        e.S0 = StaticObjectModel.Get(e.T0!);
                        e.S1 = e.T1 != null ? StaticObjectModel.Get(e.T1) : null;
                    }
                    else
                    {
                        e.P0 = PartModel.Get(e.T0!);
                        e.P1 = e.T1 != null ? PartModel.Get(e.T1) : null;
                    }
                    e.Heights = new double[b.TerrainSamples.Count];
                    tileEntries.Add(e);
                }
            }
            if (tileEntries.Count == 0)
                continue;
            entries.AddRange(tileEntries);
            tiles.Add(new TileGroup { Tile = tile, Entries = tileEntries.ToArray() });
        }
        if (entries.Count != set.Buildings.Count)
            throw new InvalidDataException($"Incomplete mesh set in {dir}");
        // Only pages containing footprint samples can change a building's base.
        var footprintPages = new HashSet<PageKey>();
        foreach (var entry in entries)
            foreach (var sample in entry.Info.TerrainSamples)
            {
                var key = PageKey.FromDirection(SurfaceFrame.DirCcf(sample.Lat, sample.Lon), Core.Heights.ClipmapLayout.MaxLevel);
                for (; key.Level >= Core.Heights.ClipmapLayout.MinLevel; key = key.Parent)
                    footprintPages.Add(key);
            }
        Volatile.Write(ref _footprintPages, footprintPages);
        _entries = entries.ToArray();
        _tiles = tiles.ToArray();
        MeshesLoaded = meshes;
        SiteStatus = $"{meshes} meshes loaded for {entries.Count} buildings; waiting for terrain";
        Log.Info($"Buildings: {meshes} meshes for {entries.Count} buildings in {tiles.Count} tiles loaded before Bind in "
                 + $"{watch.ElapsedMilliseconds} ms (material {material.Id}: {material.DiffuseReference?.Value?.Id}, "
                 + $"{material.NormalReference?.Value?.Id}, {material.PBRMap?.Value?.Id}).");
    }

    /// <summary>
    /// M7a material, code only: the game's plain default textures (the ones it uses for its own part-model arrows), so
    /// buildings are a uniform light grey with AO 1 and roughness 0.7. The site atlas (M7b, BuildingMaterials) replaces
    /// it when the set has one, and this stays the fall-back.
    /// </summary>
    internal static PbrMaterialReference MakeMaterial(string id)
    {
        TextureReference diffuse = TryTexture("DefaultAlbedo") ?? TextureReference.EmptyWhite;
        TextureReference normal = TryTexture("DefaultNormalMap") ?? TextureReference.EmptyNormal;
        TextureReference pbr = TryTexture("DefaultPbrMap") ?? TryTexture("EmptyAoRoughMetallic") ?? TextureReference.EmptyWhite;
        if (diffuse == null || normal == null || pbr == null)
            throw new InvalidOperationException("the game's default textures are not loaded yet");
        return new PbrMaterialReference
        {
            Id = id + "_M7a",
            DiffuseReference = new DataReference<TextureReference> { Value = diffuse },
            NormalReference = new DataReference<TextureReference> { Value = normal },
            PBRMap = new DataReference<TextureReference> { Value = pbr },
        };
    }

    private static TextureReference? TryTexture(string id)
    {
        try
        {
            return ModLibrary.Get<TextureReference>(id);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- per frame (Celestial.UpdateRenderData postfix) --------------------------------------------------------

    internal static bool PlateVisible { get; private set; }
    private bool _submittedPlate;

    private static void UpdateRenderDataPostfix(Celestial __instance, IViewport viewport, int frameIndex)
    {
        using var probe = FrameProbe.Time(FrameProbe.Section.Buildings);
        bool main = viewport.Type == ViewportType.Main && __instance.Id == _config.Body;
        bool plate = false;
        foreach (var site in _sites)
        {
            if (main) site._submittedPlate = false;
            site.Render(__instance, viewport, frameIndex);
            plate |= site._submittedPlate;
        }
        if (main && plate != PlateVisible)
        {
            PlateVisible = plate;
            Log.Info($"Buildings: LC-39A deck visible: {plate}.");
        }
    }

    private void Render(Celestial __instance, IViewport viewport, int frameIndex)
    {
        if (_failed || !Enabled || _entries.Length == 0 || FailSoft.Disabled)
            return;
        try
        {
            if (__instance.Id != _config.Body)
                return;
            Frame(__instance, viewport, frameIndex);
        }
        catch (Exception ex)
        {
            Fail("Celestial.UpdateRenderData postfix", ex);
        }
    }

    private void Frame(Celestial body, IViewport viewport, int frameIndex)
    {
        if (!viewport.HasAny(ViewportOptionFlags.RenderTerrain) || viewport.Mode == CameraMode.Map)
            return;
        if (viewport.Type == ViewportType.ReflectionProbe && !_config.BuildingsInProbes)
            return;
        if (viewport.Type is ViewportType.PartThumbnail or ViewportType.CharacterPortrait)
            return;
        Camera camera = viewport.GetCamera();
        if (camera.NearbyCelestial != body || camera.Orthographic)
            return;
        bool main = viewport.Type == ViewportType.Main;
        double3 camCcfD = body.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
        var cameraCcf = new Vec3d(camCcfD.X, camCcfD.Y, camCcfD.Z);
        double radius = body.MeanRadius;
        Vec3d siteCcf = SurfaceFrame.DirCcf(_set.Origin.Lat, _set.Origin.Lon) * radius;
        double siteDistance = (cameraCcf - siteCcf).Length;

        // The terrain can change again when a finer page arrives.
        if (main && siteDistance < SampleGateM && Heights.HeightRuntime.Settled)
        {
            // Continue drawing each old transform until its replacement is ready. Finish
            // the current pass before processing changes that arrived during sampling.
            if (_placementDone && Interlocked.Exchange(ref _groundChanged, 0) != 0)
            {
                _placementDone = false;
                _refreshing = true;
                _sampleBuilding = 0;
                _pads = FindPads(body);
                SkippedReasons.Clear();
                foreach (Entry entry in _entries) entry.NextSample = 0;
            }
            if (!_placementDone) SampleTerrain(body);
        }
        if (Placed == 0 || siteDistance > SiteGateM + 5_000)
        {
            if (main)
                Last = default;
            return;
        }

        _materials.VerifyBound();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        doubleQuat ccf2Cce = body.GetCcf2Cce();
        double pixelsPerRadian = Math.Max(1, viewport.Height) / Math.Max(1e-3, (double)camera.GetFieldOfView());
        int lod0 = 0, lod1 = 0, culled = 0, tilesDrawn = 0, tilesCulled = 0;
        foreach (TileGroup tile in _tiles)
        {
            if (tile.Radius <= 0)
                continue; // nothing placed in it yet
            double tileDistance = (cameraCcf - tile.CentreCcf).Length;
            if (tileDistance - tile.Radius > _lod.MaxDistanceM
                || !BuildingLod.AboveHorizon(cameraCcf, tile.CentreCcf, tile.Radius, radius))
            {
                tilesCulled++;
                continue;
            }
            if (tileDistance > NoFrustumCullM + tile.Radius)
            {
                double3 centreEgo = camera.EclToEgo(body.GetPositionEclFromCce(ToD(tile.CentreCcf).Transform(ccf2Cce)));
                if (camera.IsSphereOutsideFov(centreEgo, tile.Radius))
                {
                    tilesCulled++;
                    continue;
                }
            }
            tilesDrawn++;
            foreach (Entry e in tile.Entries)
            {
                if (!e.Placed || e.Skip)
                    continue;
                bool plate = e.Info.Osm == "site/lc39a-deck";
                if (plate && !(Heights.HeightRuntime.Armed && Heights.OnDemandHeights.CapeActive && Heights.PadPosePatch.Detached)) continue;
                double distance = (cameraCcf - e.CentreCcf).Length;
                int lod = BuildingLod.Select(distance, e.Info.RadiusM, pixelsPerRadian, e.PreviousLod, e.T1 != null, _lod);
                if (main)
                    e.PreviousLod = lod;
                if (lod == BuildingLod.Culled)
                {
                    culled++;
                    continue;
                }
                float4x4 model = ModelMatrix(body, camera, ccf2Cce, e.Frame);
                if (lod == 0)
                    lod0++;
                else
                    lod1++;
                if (_config.BuildingsRenderer == BuildingsRenderer.StaticObject)
                {
                    StaticObjectModel? s = lod == 0 ? e.S0 : e.S1;
                    s?.AddInstance(new StaticObjectModel.PerInstanceData { ModelMatrix = model }, viewport);
                }
                else
                {
                    PartModel? p = lod == 0 ? e.P0 : e.P1;
                    p?.AddInstance(new PartModel.PerInstanceData { ModelMatrix = model, StateBitFlag = 0, EmissiveColor = 0, Wetness = 0f },
                        viewport, frameIndex);
                }
                if (main && plate) _submittedPlate = true;
            }
        }
        if (main)
            Last = new FrameCounts(lod0, lod1, culled, tilesDrawn, tilesCulled, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// Asmb → Ego for one building, as LocationReference.UpdateStaticObjectRenderData builds it for the pads: rows up,
    /// east, north (rotated planet-fixed → planet-centred ecliptic) and the base point relative to the camera, in
    /// double, then packed to float. No terrain is sampled per frame.
    /// </summary>
    internal static float4x4 ModelMatrix(Celestial body, Camera camera, doubleQuat ccf2Cce, SurfaceFrame f)
    {
        double3 up = ToD(f.Up).Transform(ccf2Cce);
        double3 east = ToD(f.East).Transform(ccf2Cce);
        double3 north = ToD(f.North).Transform(ccf2Cce);
        double3 origin = camera.EclToEgo(body.GetPositionEclFromCce(ToD(f.OriginCcf).Transform(ccf2Cce)));
        var m = new double4x4(up.X, up.Y, up.Z, 0.0, east.X, east.Y, east.Z, 0.0, north.X, north.Y, north.Z, 0.0,
            origin.X, origin.Y, origin.Z, 1.0);
        return float4x4.Pack(in m);
    }

    private static double3 ToD(Vec3d v) => new(v.X, v.Y, v.Z);

    // ---- datum A: the base of every building on the game terrain (research 06 §4) ------------------------------

    private void SampleTerrain(Celestial body)
    {
        if (!body.HasTerrainHeightmap)
            return;
        if (double.IsNaN(LandmarkHeight) || LandmarkHeight == 0)
        {
            double h = body.GetTerrainHeightFromDirCcf(ToD(SurfaceFrame.DirCcf(_set.Origin.Lat, _set.Origin.Lon)), accurate: true);
            if (!double.IsFinite(h) || h == 0.0)
            {
                if (++_waitFrames == ReadyWarnFrames)
                    Log.Warning($"Buildings: the terrain at the site still reads {h} m after {ReadyWarnFrames} frames; still waiting.");
                return;
            }
            LandmarkHeight = h;
            if (Heights.HeightRuntime.Armed)
            {
                if (BasePlacement.LandmarkReadyAnyDatum(h))
                    Log.Info($"Buildings: terrain ready, site origin at {h:F2} m on the real ground; sampling footprints.");
            }
            else if (!BasePlacement.LandmarkReady(h))
                Log.Warning($"Buildings: terrain at the site origin is {h:F2} m, outside the 40-120 m expected under datum A; placing anyway.");
            else
                Log.Info($"Buildings: terrain ready, site origin at {h:F2} m above the mean radius; sampling footprints.");
            _pads = FindPads(body);
            SiteStatus = "sampling the terrain under the footprints";
        }

        int budget = SamplesPerFrame;
        while (budget > 0 && _sampleBuilding < _entries.Length)
        {
            Entry e = _entries[_sampleBuilding];
            IReadOnlyList<LatLon> samples = e.Info.TerrainSamples;
            while (budget > 0 && e.NextSample < samples.Count)
            {
                LatLon s = samples[e.NextSample];
                e.Heights[e.NextSample] = body.GetTerrainHeightFromDirCcf(ToD(SurfaceFrame.DirCcf(s.Lat, s.Lon)), accurate: true);
                e.NextSample++;
                budget--;
            }
            if (e.NextSample < samples.Count)
                break;
            if (e.Placed) Placed--;
            if (e.Skip) Skipped--;
            e.Placed = e.Skip = false;
            PlaceOne(e, body.MeanRadius);
            _sampleBuilding++;
        }
        if (_sampleBuilding >= _entries.Length)
            FinishPlacement(body.MeanRadius);
    }

    private void PlaceOne(Entry e, double meanRadius)
    {
        // Real tidal flats lie at 0.3-0.5 m: under the stock datum's sea cut-off, above the real one.
        e.Base = BasePlacement.Compute(e.Heights, _set.PlinthM,
            Heights.HeightRuntime.Armed ? BasePlacement.MinBaseHeightsM : BasePlacement.MinBaseM);
        if (e.Base.Status != BaseStatus.Ok)
        {
            Skip(e, e.Base.Status == BaseStatus.UnderSea ? $"under the game's sea (base {e.Base.Base:F1} m)" : $"terrain {e.Base.Status}");
            return;
        }
        e.Frame = SurfaceFrame.At(e.Info.Anchor, meanRadius, e.Base.Base);
        if (_pads != null)
        {
            foreach ((double pe, double pn, double pr, string name) in _pads)
            {
                // Pad centre in the building's own east/north (pads are given in the site frame; re-project exactly).
                Vec3d padCcf = PadCcf(pe, pn, meanRadius + e.Base.Base);
                EastNorth c = e.Frame.ProjectEastNorth(padCcf);
                if (PadClearance.Intersects(e.Info.Footprint, c, pr))
                {
                    Skip(e, $"within {pr:F0} m of launch pad {name}");
                    return;
                }
            }
        }
        e.CentreCcf = e.Frame.ToCcf(0.5 * e.Info.HeightM, 0, 0);
        e.Placed = true;
        Placed++;
    }

    private Vec3d PadCcf(double padE, double padN, double r)
    {
        // Pads are stored as east/north on the site origin's tangent plane; lift back onto the sphere of radius r.
        SurfaceFrame site = SurfaceFrame.At(_set.Origin, r, 0);
        Vec3d p = site.OriginCcf + site.East * padE + site.North * padN;
        return p.Normalized() * r;
    }

    private void Skip(Entry e, string why)
    {
        e.Skip = true;
        Skipped++;
        SkippedReasons.Add($"{e.Info.Osm} {e.Info.Name}: {why}");
    }

    private List<(double, double, double, string)> FindPads(Celestial body)
    {
        var pads = new List<(double, double, double, string)>();
        try
        {
            SurfaceFrame site = SurfaceFrame.At(_set.Origin, body.MeanRadius, 0);
            foreach (LocationReference loc in body.BodyTemplate.Locations)
            {
                if (!loc.ShowGroundMarker || loc.GetStaticObject() is not { } so)
                    continue;
                double3 d = loc.ForwardCcf;
                EastNorth en = site.ProjectEastNorth(new Vec3d(d.X, d.Y, d.Z) * body.MeanRadius);
                double keep = so.FootprintRadius + PadClearanceMarginM;
                if (Math.Sqrt(en.East * en.East + en.North * en.North) < SiteGateM)
                {
                    pads.Add((en.East, en.North, keep, loc.Key));
                    Log.Info(string.Create(CultureInfo.InvariantCulture,
                        $"Buildings: launch pad '{loc.Key}' at {en.East:F0} m E, {en.North:F0} m N of the site origin; keep-out {keep:F1} m."));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Buildings: launch pads could not be read ({ex.Message}); only exclusions.json keeps buildings off them.");
        }
        return pads;
    }

    private void FinishPlacement(double meanRadius)
    {
        _placementDone = true;
        foreach (TileGroup t in _tiles)
        {
            Entry[] placed = t.Entries.Where(e => e.Placed && !e.Skip).ToArray();
            if (placed.Length == 0)
                continue;
            Vec3d centre = placed.Aggregate(Vec3d.Zero, (acc, e) => acc + e.CentreCcf) / placed.Length;
            t.CentreCcf = centre;
            t.Radius = placed.Max(e => (e.CentreCcf - centre).Length + e.Info.RadiusM);
        }
        var spreads = _entries.Where(e => e.Placed).Select(e => e.Base.Spread).ToList();
        SpreadHistogram = BasePlacement.SpreadHistogram(spreads);
        SiteStatus = $"drawing {Placed} buildings ({Skipped} skipped); material: {_materials.Status}";
        if (_refreshing)
        {
            _refreshing = false;
            Log.Info($"Buildings: refreshed {Name} after terrain changed, {Placed} placed and {Skipped} skipped.");
            return;
        }
        Log.Info($"Buildings: placed {Placed} of {_entries.Length} ({Skipped} skipped); base spread "
                 + string.Join(", ", BasePlacement.SpreadBinLabels.Select((l, i) => $"{l}: {SpreadHistogram[i]}")) + ".");
        foreach (string s in SkippedReasons.Take(20))
            Log.Info("Buildings: skipped " + s);
        foreach (Entry e in _entries.Where(e => e.Placed).OrderByDescending(e => e.Base.Spread).Take(15))
            Log.Info(string.Create(CultureInfo.InvariantCulture,
                $"Buildings: spread {e.Base.Spread:F1} m (min {e.Base.Min:F1}, median {e.Base.Median:F1}, max {e.Base.Max:F1}, base {e.Base.Base:F1}) {e.Info.Osm} {e.Info.Name}"));
        if (_entries.Length > 0)
        {
            Entry first = _entries.Where(e => e.Placed).OrderBy(e => (e.CentreCcf - SurfaceFrame.DirCcf(_set.Origin.Lat, _set.Origin.Lon) * meanRadius).Length).FirstOrDefault()!;
            if (first != null)
                Log.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Buildings: nearest to the site origin: {first.Info.Osm} {first.Info.Name}, base {first.Base.Base:F2} m."));
        }
    }
}
