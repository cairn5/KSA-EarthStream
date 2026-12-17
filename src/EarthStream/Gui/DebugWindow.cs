using System.Globalization;
using Brutal.ImGuiApi;
using EarthStream.Buildings;
using EarthStream.Clutter;
using EarthStream.Config;
using EarthStream.Core.Clutter;
using EarthStream.Core.Heights;
using EarthStream.Gpu;
using EarthStream.Heights;
using EarthStream.OnDemand;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Params;
using EarthStream.Prediction;
using EarthStream.Streaming;
using EarthStream.Shader;

namespace EarthStream.Gui;

/// <summary>
/// A small window: injection status, the debug view switch, the main viewport's anchor and the imagery streaming's
/// state. Changing a setting only changes what the next parameter block says; nothing is recompiled.
/// </summary>
/// <remarks>
/// Every <c>ImGui.Begin</c> is paired with an <c>ImGui.End</c> in a <c>finally</c>, so an exception while drawing the
/// contents can never leave the window stack unbalanced (Dear ImGui asserts on that, natively). The window's close
/// button only hides it; the configured hotkey (mod.toml <c>windowHotkey</c>, default Ctrl+Shift+E) shows it again,
/// and also brings it back after a drawing error hid it. The "EarthStream on-demand" window (<see cref="OnDemandWindow"/>)
/// is drawn alongside when <c>onDemand = true</c>: same hotkey, same error guard, its own close button.
/// </remarks>
internal static class DebugWindow
{
    private static bool _open = true;
    private static bool _failed;
    private static Hotkey? _hotkey;
    private static ImGuiKey _key;

    /// <summary>Start-up visibility and the toggle chord from mod.toml.</summary>
    public static void Configure(bool showAtStart, string hotkeyText)
    {
        _open = showAtStart;
        _hotkey = Hotkey.Parse(hotkeyText);
        if (_hotkey != null && !TryMapKey(_hotkey.Key, out _key))
        {
            Log.Warning($"windowHotkey '{hotkeyText}': '{_hotkey.Key}' is not a key this game's ImGui knows; the window has no hotkey.");
            _hotkey = null;
        }
        if (_hotkey != null)
            Log.Info($"EarthStream window: {_hotkey} shows or hides it.");
    }

    /// <summary>The windows are shown (the Mods menu entry's tick).</summary>
    public static bool IsOpen => _open && !_failed;

    /// <summary>The hotkey as text for the Mods menu, or empty.</summary>
    public static string HotkeyText => _hotkey?.ToString() ?? "";

    /// <summary>Shows or hides both windows (the Mods menu entry).</summary>
    public static void SetOpen(bool open)
    {
        _open = open;
        if (open)
        {
            _failed = false;
            OnDemandWindow.Open = true;
        }
    }

    public static void Draw()
    {
        PollHotkey();
        if (!_open || _failed)
            return;
        try
        {
            DrawWindow();
            if (OnDemandRuntime.Wanted && !FailSoft.Disabled)
                OnDemandWindow.Draw();
        }
        catch (Exception ex)
        {
            _failed = true; // never take the game's UI down with us
            Log.Error($"EarthStream window failed and is hidden{(_hotkey != null ? $" ({_hotkey} tries again)" : " for this session")}: {ex}");
        }
    }

    private static void PollHotkey()
    {
        if (_hotkey == null)
            return;
        try
        {
            ImGuiIOPtr io = ImGui.GetIO();
            if (io.WantTextInput || !ImGui.IsKeyPressed(_key, false))
                return;
            if (io.KeyCtrl != _hotkey.Ctrl || io.KeyShift != _hotkey.Shift || io.KeyAlt != _hotkey.Alt)
                return;
            if (_failed)
            {
                _failed = false;
                _open = true;
            }
            else
            {
                _open = !_open;
            }
            if (_open)
                OnDemandWindow.Open = true; // the hotkey brings both windows back
        }
        catch (Exception ex)
        {
            _hotkey = null;
            Log.Warning($"EarthStream window hotkey failed and is off for this session: {ex.Message}");
        }
    }

    private static bool TryMapKey(string name, out ImGuiKey key)
    {
        // Letters and F-keys match ImGuiKey names directly; digits may carry a prefix depending on the binding.
        foreach (string candidate in new[] { name, "_" + name, "Key" + name, "Key_" + name })
        {
            if (Enum.TryParse(candidate, ignoreCase: true, out key) && Enum.IsDefined(key))
                return true;
        }
        key = default;
        return false;
    }

    private static void DrawWindow()
    {
        // Begin outside the try: if it throws, it did not push a window, so there is nothing to End.
        bool expanded = ImGui.Begin("EarthStream", ref _open);
        try
        {
            if (expanded)
                DrawContents();
        }
        finally
        {
            ImGui.End(); // required whether or not Begin reported the window as expanded
        }
    }

    private static void DrawContents()
    {
        ImGui.Text($"Planet.frag: {PlanetShaderSwap.Status}");
        DrawBuildings();
        DrawHeights(); // before the fail-soft line: the heights do not go down with the imagery
        if (FailSoft.Disabled)
        {
            ImGui.Text($"EarthStream is off after an error ({FailSoft.Reason ?? "unknown"}); see the log. Restart the game to retry.");
            return;
        }

        int mode = (int)ParamsChannel.DebugMode;
        bool changed = ImGui.RadioButton("Off", ref mode, (int)DebugMode.Off);
        ImGui.SameLine();
        changed |= ImGui.RadioButton("Checker 1/10/100 m", ref mode, (int)DebugMode.Checker);
        ImGui.SameLine();
        changed |= ImGui.RadioButton("Face uv / pages", ref mode, (int)DebugMode.FaceUv);
        changed |= ImGui.RadioButton("Level heat", ref mode, (int)DebugMode.LevelHeat);
        ImGui.SameLine();
        changed |= ImGui.RadioButton("Residency", ref mode, (int)DebugMode.Residency);
        if (changed)
            ParamsChannel.DebugMode = (DebugMode)mode;

        float opacity = ParamsChannel.DebugOpacity;
        if (ImGui.SliderFloat("Opacity", ref opacity, 0f, 1f))
            ParamsChannel.DebugOpacity = opacity;

        if (ParamsChannel.LastMain is { } main)
        {
            if (main.Active)
                ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                    $"{main.Body}: face {main.Face}  uv ({main.U:F7}, {main.V:F7})  alt {main.AltitudeM:F1} m"));
            else
                ImGui.Text($"Nearby body '{main.Body}' is not '{ParamsChannel.BodyId}': overlays off");
        }

        DrawStreaming();
        DrawClutter();
    }

    private static void DrawBuildings()
    {
        if (!BuildingRuntime.Installed)
        {
            ImGui.Text($"Buildings: {BuildingRuntime.Status}");
            ImGui.Text($"Ground override: {GroundOverride.Status}");
            return;
        }
        ImGui.Separator();
        ImGui.Text($"Buildings: {BuildingRuntime.Status}");
        ImGui.Text($"Ground override: {GroundOverride.Status}");
        bool on = BuildingRuntime.Enabled;
        if (ImGui.Checkbox("Draw buildings", ref on))
            BuildingRuntime.Enabled = on;
        foreach (var site in BuildingRuntime.Sites)
            DrawSite(site);
    }

    private static void DrawSite(BuildingRuntime site)
    {
        ImGui.Text($"{site.Name}: {site.SiteStatus}");
        BuildingRuntime.FrameCounts f = site.Last;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"meshes {site.MeshesLoaded}  placed {site.Placed}  skipped {site.Skipped}  "
            + $"site ground {site.LandmarkHeight:F1} m"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"this frame: LOD0 {f.Lod0}  LOD1 {f.Lod1}  culled {f.Culled}  tiles {f.TilesDrawn} drawn, {f.TilesCulled} culled  {f.Milliseconds:F2} ms"));
        int[] h = site.SpreadHistogram;
        ImGui.Text("base spread: " + string.Join("  ", Core.Buildings.BasePlacement.SpreadBinLabels.Select((l, i) => $"{l} {h[i]}")));
        foreach (string s in site.SkippedList.Take(5))
            ImGui.Text("  skipped " + s);
        foreach (string a in site.Attribution.Take(1))
            ImGui.Text(a); // ODbL: OpenStreetMap credit while buildings are drawn
    }

    private static readonly HeightRuntime.WindowInfo[] HeightWindows = new HeightRuntime.WindowInfo[ClipmapLayout.LevelCount];

    private static void DrawHeights()
    {
        if (!HeightRuntime.Installed)
        {
            ImGui.Text($"Heights: {HeightRuntime.Status}");
            return;
        }
        ImGui.Separator();
        ImGui.Text($"Heights: {HeightRuntime.State.ToString().ToLowerInvariant()} ({HeightRuntime.Status})");
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"  slot {HeightRuntime.Slot}  slot drift {HeightRuntime.SlotDrift}  splices: {HeightPipelines.Summary()}"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"  height calls at load {HeightRuntime.EvaluatesAtLoad}, at arming {HeightRuntime.EvaluatesAtArming}  errors {HeightRuntime.EvaluateErrors}  "
            + $"vehicles inside coverage at arming {HeightRuntime.VehiclesInsideAtArming}"));
        if (HeightRuntime.Store is { } store)
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  pages: {store.PinnedPages} pinned, {store.CachedPages}/{HeightPageStore.LruCapacity} cached, composer {store.ComposerPages}/{HeightPageStore.ComposerCapacity}  "
                + $"sync loads {store.SyncLoads} (worst {store.WorstSyncLoadMs:F1} ms)  failures {store.Failures}"));
        ImGui.Text($"  land is not sea: {LandNotSea.Status}  O1 {LandNotSea.O1Hits} (Floating skipped {LandNotSea.O1FloatingSkips})  "
                   + $"O2 {LandNotSea.O2Hits}  O3 {LandNotSea.O3Hits}");
        ImGui.Text($"  ocean mask: Ocean.frag {OceanShaderSwap.Status}  handle writes {OceanMaskHandle.Writes}");
        if (!HeightRuntime.Armed)
            return;

        if (KSA.Program.ControlledVehicle is { } vehicle && HeightRuntime.Body is { } body && vehicle.Parent == body && HeightRuntime.Field is { } field)
        {
            vehicle.GetPhysicsStates().GetStatesCcf(out var p, out _, out _);
            var dir = new Vec3d(p.X, p.Y, p.Z);
            ImGui.Text($"  under the active vessel: GPU window L{HeightRuntime.GpuLevelAt(dir)}  CPU L{field.FinestLevelAt(dir)}");
        }
        (int ready, int composing) = HeightRuntime.ComposerQueue;
        HeightGpu? gpu = HeightRuntime.Gpu;
        ImGui.Text($"  window face {HeightRuntime.WindowFace}  tiles uploaded {gpu?.TilesUploaded ?? 0}  headers {gpu?.HeadersUploaded ?? 0}  "
                   + $"ready {ready}  composing {(composing < 0 ? "-" : "L" + composing)}");
        HeightRuntime.CopyWindows(HeightWindows);
        foreach (HeightRuntime.WindowInfo w in HeightWindows)
            ImGui.Text($"    L{w.Level}: origin ({w.OriginX}, {w.OriginY})  {(w.Valid ? "valid" : "invalid")}"
                       + $"{(w.Anchored ? "  anchored" : "")}{(w.Wanted ? "" : "  not wanted")}");

        float bias = HeightRuntime.LevelBias;
        if (ImGui.SliderFloat("Height level bias", ref bias, -2f, 1f))
        {
            HeightRuntime.LevelBias = MathF.Round(bias * 8f) / 8f; // the header carries eighths of a level
            HeightRuntime.MarkHeaderDirty();
        }
        bool markers = HeightRuntime.DebugMarkers;
        if (ImGui.Checkbox("Terrain-height markers (CPU height function)", ref markers))
            HeightRuntime.DebugMarkers = markers;
    }

    private static void DrawClutter()
    {
        if (!ClutterRuntime.Installed)
            return;
        ImGui.Separator();
        ImGui.Text($"Clutter mask: {ClutterRuntime.Status}");
        bool on = ClutterRuntime.Enabled;
        if (ImGui.Checkbox("Thin trees/shrubs/grass under imagery", ref on))
            ClutterRuntime.SetEnabled(on); // regenerates clutter on the next frame
        foreach (ClutterRegion r in ClutterRuntime.Regions)
            ImGui.Text(string.Create(CultureInfo.InvariantCulture, $"  {r.Name}: L{r.Level} {r.Width}x{r.Height} (priority {r.Priority}, strength {r.ClampedStrength:0.##}{(r.Vegetation ? ", canopy map" : "")})"));
        bool vegetation = VegetationRuntime.Scheduler != null;
        if (vegetation)
            ImGui.Text($"Tree mask on demand: {VegetationRuntime.Status}");
        foreach ((string ecotype, ClutterPolicy p) in ClutterRuntime.CurrentPolicies.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            float cap = p.Cap;
            if (ImGui.SliderFloat($"{ecotype} cap##clutter", ref cap, 0f, 1f))
                ClutterRuntime.SetPolicy(ecotype, p with { Cap = cap }, regenerate: false);
            if (ImGui.IsItemDeactivatedAfterEdit()) // apply once, on release
                ClutterRuntime.SetPolicy(ecotype, ClutterRuntime.CurrentPolicies[ecotype], regenerate: true);
            if (!vegetation || p.SkipsVegetation)
                continue;
            // The cap under the canopy map: the share of the stock trees kept where the map has full canopy.
            float vcap = p.VegetationCap;
            if (ImGui.SliderFloat($"{ecotype} cap under the canopy map##clutterveg", ref vcap, 0f, 1f))
                ClutterRuntime.SetPolicy(ecotype, p with { VegetationCap = vcap }, regenerate: false);
            if (ImGui.IsItemDeactivatedAfterEdit())
                ClutterRuntime.SetPolicy(ecotype, ClutterRuntime.CurrentPolicies[ecotype], regenerate: true);
        }
    }

    private static void DrawStreaming()
    {
        ImGui.Separator();
        ImGui.Text($"Imagery: {VtRuntime.Status}");
        if (VtRuntime.Engine is not { } engine || VtRuntime.Gpu is not { } gpu)
            return;

        float opacity = VtRuntime.Opacity;
        if (ImGui.SliderFloat("Imagery opacity", ref opacity, 0f, 1f))
            VtRuntime.Opacity = opacity;
        float bias = VtRuntime.LevelBias;
        if (ImGui.SliderFloat("Level bias", ref bias, -2f, 2f))
            VtRuntime.LevelBias = bias;
        float match = VtRuntime.ColourMatch;
        if (ImGui.SliderFloat("Colour match", ref match, 0f, 1f))
            VtRuntime.ColourMatch = match;
        float suppress = VtRuntime.MaterialSuppression;
        if (ImGui.SliderFloat("Stock material suppression", ref suppress, 0f, 1f))
            VtRuntime.MaterialSuppression = suppress;
        bool bicubic = VtRuntime.BicubicMagnify;
        if (ImGui.Checkbox("Bicubic magnification", ref bicubic))
            VtRuntime.BicubicMagnify = bicubic;
        bool baseComposite = VtRuntime.BaseComposite;
        if (ImGui.Checkbox("Base layer under detail (shader)", ref baseComposite))
            VtRuntime.BaseComposite = baseComposite;
        if (OnDemandRuntime.Wanted)
        {
            bool onDemandWindow = OnDemandWindow.Open;
            if (ImGui.Checkbox("On-demand window", ref onDemandWindow))
                OnDemandWindow.Open = onDemandWindow;
        }

        var pool = engine.Residency.Pool;
        VtRuntime.FrameStats last = VtRuntime.Last;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"pool {pool.ResidentCount}/{pool.SlotCount} ({pool.PinnedCount} pinned)  loading {engine.Residency.OutstandingCount}  "
            + $"wanted {last.Wanted}"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"face {last.Face}  nadir level {last.NadirLevel}  uploads {last.Uploads}/frame  deferred {last.Deferred}  "
            + $"over capacity {last.OverCapacity}  waiting for bakes {last.WaitingForBake}"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"tick {last.TickMs:F2} ms  uploaded {gpu.PagesUploaded} pages, {gpu.TablesUploaded} tables  "
            + $"edge fills {VtRuntime.Source?.FilledPages ?? 0}"));
        ClipStack clip = engine.Clip;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"face slots {clip.SlotFace(0)}/{clip.SlotFace(1)}/{clip.SlotFace(2)} (of {clip.ActiveSlots})  secondary tables {clip.LastSecondaryValid}  "
            + $"slot changes {clip.SlotChanges}"));
        DrawPredictor(engine);
    }

    private static void DrawPredictor(StreamingEngine engine)
    {
        ImGui.Text($"Predictor: {PredictorRuntime.Status}  source {PredictorRuntime.Source}");
        PrefetchMerger merger = engine.Prefetch;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"  floor {merger.Floor}  prefetch wanted {merger.LastAdded} (lead {merger.LastWithinLead}, kept {merger.LastKeptAlive})  "
            + $"camera {engine.LastCameraWanted}/{engine.LastCameraBudget}  lane {engine.Residency.PrefetchOutstandingCount}  "
            + $"latency {engine.Residency.LatencyEstimateSeconds:F2} s"));
        if (PredictorRuntime.Aero is { } aero)
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  CdA {aero.CdA:F2} m2  L/D {aero.LiftToDrag:F2}  bank {aero.Bank * 180 / Math.PI:F0} deg  "
                + $"{(aero.FromMeasurement ? "measured" : "guessed")}  last sample {PredictorRuntime.LastVerdict}  accepted {PredictorRuntime.AcceptedSamples}"));
        if (PredictorRuntime.LastResult is { } r && PredictorRuntime.LastSet is { } set)
        {
            var (lat, lon) = set.ImpactDirection is { } d ? CubeMap.DirectionToLatLon(d) : (double.NaN, double.NaN);
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  #{r.Sequence} {set.Outcome}  impact {lat:F4}, {lon:F4} in {set.ImpactTime - set.ReferenceTime:F0} s  "
                + $"ellipse {set.EllipseSemiMajor:F0} x {set.EllipseSemiMinor:F0} m{(set.LowConfidence ? " (low confidence)" : "")}"));
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  {set.Entries.Length} pages planned  run {r.ComputeMilliseconds:F1} ms + expand {set.BuildMilliseconds:F1} ms  runs {PredictorRuntime.Runs}"));
        }
        if (PredictorRuntime.LastError is { } error)
            ImGui.Text("  last error: " + error);
        if (PredictorRuntime.LastImpactSummary is { } impact)
            ImGui.Text("  last " + impact);
    }
}
