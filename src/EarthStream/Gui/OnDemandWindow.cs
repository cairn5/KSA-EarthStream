using System.Globalization;
using Brutal.ImGuiApi;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Clutter;
using EarthStream.Core;
using EarthStream.Gpu;
using EarthStream.OnDemand;

namespace EarthStream.Gui;

/// <summary>
/// "EarthStream on-demand": per on-demand layer, whether it is on, the levels under the camera, what is cached, the bake
/// counters and the bytes fetched; an offline toggle; buttons that delete the caches (each needs a second click to
/// confirm); the attribution lines. Shown and hidden with the EarthStream window (same hotkey), with its own close button.
/// </summary>
/// <remarks>Drawn from <see cref="DebugWindow.Draw"/>, inside its error guard; Begin/End are paired in a finally.</remarks>
internal static class OnDemandWindow
{
    private const double ConfirmSeconds = 5;
    private static bool _open = true;
    private static string? _armed;      // which delete button waits for its confirming click
    private static double _armedAt;
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    // Every number that needs the cache's or the scheduler's lock is read on a pool thread, a few times a second: the lock
    // on the fetchers is held while a new one lists its block cache on disk, which stopped a frame for 37 ms (15 Dec).
    private const double RefreshSeconds = 0.25;
    private static volatile Dictionary<string, string[]>? _numbers; // cache layer name, or "" for the totals -> lines
    private static Task? _refresh;
    private static double _refreshedAt = double.NegativeInfinity;

    /// <summary>Visible (the main window's hotkey brings it back too).</summary>
    public static bool Open { get => _open; set => _open = value; }

    public static void Draw()
    {
        if (!_open)
            return;
        bool expanded = ImGui.Begin("EarthStream on-demand", ref _open);
        try
        {
            if (expanded)
                DrawContents();
        }
        finally
        {
            ImGui.End();
        }
    }

    private static void DrawContents()
    {
        ImGui.TextWrapped($"On-demand imagery: {OnDemandRuntime.Status}");
        foreach (string warning in OnDemandRuntime.CacheWarnings)
            ImGui.TextWrapped(warning);
        if (OnDemandRuntime.Cache is not { } cache || OnDemandRuntime.Scheduler is not { } scheduler)
            return;

        VtRuntime.FrameStats last = VtRuntime.Last;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"camera: resident L{(last.NadirLevel < 0 ? "-" : last.NadirLevel.ToString(CultureInfo.InvariantCulture))} under the nadir, "
            + $"wants L{(VtRuntime.NadirWantedLevel < 0 ? "-" : VtRuntime.NadirWantedLevel.ToString(CultureInfo.InvariantCulture))}  "
            + $"waiting for bakes {last.WaitingForBake}"));

        bool vegetation = cache.Groups.Contains(VegetationLayer.Group, StringComparer.OrdinalIgnoreCase);
        if (_refresh is null or { IsCompleted: true } && Clock.Elapsed.TotalSeconds - _refreshedAt >= RefreshSeconds)
        {
            _refreshedAt = Clock.Elapsed.TotalSeconds;
            _refresh = Task.Run(() => ReadNumbers(cache, scheduler, vegetation));
        }

        foreach (OnDemandPageSource source in OnDemandRuntime.Sources)
        {
            IOnDemandLayer layer = source.Layer;
            ImGui.Separator();
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"{Title(layer)}: {(OnDemandRuntime.Active ? "on" : "off")}  L{layer.MinLevel}..L{layer.MaxLevel}  priority {layer.Priority}"));
            DrawNumbers(layer.Name);
        }

        if (vegetation)
        {
            ImGui.Separator();
            ImGui.Text($"Tree mask ({VegetationLayer.LayerName}): {VegetationRuntime.Status}");
            DrawNumbers(VegetationLayer.LayerName);
        }

        ImGui.Separator();
        ImGui.Text($"Buildings: {Buildings.CityRuntime.Status}");
        bool city = Buildings.CityRuntime.Enabled;
        if (Buildings.CityRuntime.Installed && ImGui.Checkbox("Draw on-demand buildings", ref city))
            Buildings.CityRuntime.Enabled = city;

        ImGui.Separator();
        ImGui.Text($"Night lights: {Night.NightRuntime.Status}");
        bool night = Night.NightRuntime.Enabled;
        if (ImGui.Checkbox("Draw night lights", ref night))
            Night.NightRuntime.Enabled = night;
        float gain = Night.NightRuntime.Gain;
        if (ImGui.SliderFloat("Night brightness", ref gain, 0f, 4f))
            Night.NightRuntime.Gain = gain;

        ImGui.Separator();
        bool offline = OnDemandRuntime.Offline;
        if (ImGui.Checkbox("Offline (cached pages only, no network)", ref offline))
            OnDemandRuntime.Offline = offline;
        DrawNumbers("");
        DrawCacheSize();

        if (OnDemandRuntime.Deleting is { } deleting)
        {
            ImGui.Text($"deleting {deleting} ...");
        }
        else
        {
            if (_armed != null && Clock.Elapsed.TotalSeconds - _armedAt > ConfirmSeconds)
                _armed = null; // a confirmation expires
            DeleteButton("Delete Sentinel-2 cache", "worldcover");
            if (OnDemandRuntime.Sources.Any(s => s.Layer.CacheGroup == "aerials"))
            {
                ImGui.SameLine();
                DeleteButton("Delete aerial cache", "aerials");
            }
            if (OnDemandRuntime.Sources.Any(s => s.Layer.CacheGroup == "maps"))
            {
                ImGui.SameLine();
                DeleteButton("Delete road cache", "maps");
            }
            if (vegetation)
            {
                ImGui.SameLine();
                DeleteButton("Delete tree mask cache", VegetationLayer.Group);
            }
            ImGui.SameLine();
            DeleteButton("Delete all caches", "all");
            if (_armed != null)
                ImGui.Text("Click the same button again within 5 s to delete (pages are fetched and baked again).");
        }
        if (OnDemandRuntime.LastDelete is { } done)
            ImGui.Text(done);

        ImGui.Separator();
        foreach (OnDemandPageSource source in OnDemandRuntime.Sources)
            ImGui.Text(source.Layer.Attribution);
        if (ForestEcotypes.Attribution is { } plants)
            ImGui.Text(plants);
        if (VegetationRuntime.Attribution is { } veg)
            ImGui.Text(veg);
        foreach (string line in Night.NightRuntime.Attributions)
            ImGui.Text(line);
    }

    private static float _pageGB = -1, _blockGB = -1;
    private static bool _sizeSaved = true;
    private static bool _sizeEdited;

    /// <summary>Cache section: the most disk for baked pages (applies at once) and for source blocks (next start). Saved when a slider is let go.</summary>
    private static void DrawCacheSize()
    {
        EarthStream.Config.EarthStreamConfig? config = OnDemandRuntime.Config;
        if (config == null)
            return;
        if (_pageGB < 0)
        {
            _pageGB = (float)UserCacheSettings.ClampPage(config.CacheMaxGB);
            _blockGB = (float)UserCacheSettings.ClampBlock(config.BlockCacheMaxGB);
        }
        ImGui.Separator();
        ImGui.Text("Cache");
        ImGui.SetNextItemWidth(220f);
        _sizeEdited |= ImGui.SliderFloat("Baked pages, most disk (GB)##cachePages", ref _pageGB, (float)UserCacheSettings.MinPageGB, (float)UserCacheSettings.MaxPageGB, "%.0f GB");
        if (ImGui.IsItemDeactivatedAfterEdit())
            ApplySize();
        ImGui.SetNextItemWidth(220f);
        _sizeEdited |= ImGui.SliderFloat("Source blocks per group (GB)##cacheBlocks", ref _blockGB, (float)UserCacheSettings.MinBlockGB, (float)UserCacheSettings.MaxBlockGB, "%.1f GB");
        if (ImGui.IsItemDeactivatedAfterEdit())
            ApplySize();
        ImGui.TextDisabled("Baked pages: least recently used pages go first once the limit is reached; a new limit applies now.");
        ImGui.TextDisabled("The whole Earth's coarse imagery (Sentinel-2 to L7, about 6 GB) is never deleted by the limit.");
        ImGui.TextDisabled("Source blocks: a new limit applies the next time the game starts.");
        if (_sizeEdited)
            ImGui.TextDisabled(_sizeSaved ? "Saved." : "Could not be saved (the cache folder is read-only); the page limit applies this session only.");
    }

    private static void ApplySize()
    {
        _sizeSaved = OnDemandRuntime.SetCacheLimits(_pageGB, _blockGB);
        _sizeEdited = true;
    }

    private static void DrawNumbers(string name)
    {
        if (_numbers is { } numbers && numbers.TryGetValue(name, out string[]? lines))
            foreach (string line in lines)
                ImGui.Text(line);
    }

    /// <summary>Pool thread: the lines <see cref="DrawNumbers"/> shows until the next reading.</summary>
    private static void ReadNumbers(OnDemandCache cache, BakeScheduler scheduler, bool vegetation)
    {
        try
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            var numbers = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (OnDemandPageSource source in OnDemandRuntime.Sources)
            {
                IOnDemandLayer layer = source.Layer;
                BakeCounters c = scheduler.CountersFor(layer.Name);
                PageCacheLayerStats st = cache.Pages.Stats(layer.Name);
                (int finest, int wanted) = OnDemandRuntime.Lods(layer);
                numbers[layer.Name] =
                [
                    string.Create(inv, $"  under the camera: cached L{Level(finest)}, wants L{Level(wanted)}"),
                    string.Create(inv, $"  cached {st.Pages} pages, {st.Bytes / 1048576.0:F1} MB on disk, {st.NoData} no-data"),
                    string.Create(inv, $"  queued {c.Queued}  in flight {c.InFlight}  baked {c.Baked}  failed {c.Failed}  no-data {c.NoData}  retried {c.Retried}"),
                    string.Create(inv, $"  fetched {cache.BytesFetched(layer.CacheGroup) / 1048576.0:F1} MB this session ({layer.CacheGroup}), "
                        + $"block cache {cache.BlockCacheBytes(layer.CacheGroup) / 1048576.0:F0} MB"),
                ];
            }
            if (vegetation)
            {
                PageCacheLayerStats st = cache.Pages.Stats(VegetationLayer.LayerName);
                numbers[VegetationLayer.LayerName] =
                [
                    string.Create(inv, $"  cached {st.Pages} pages, {st.Bytes / 1048576.0:F1} MB on disk, {st.NoData} no-data; "
                        + $"fetched {cache.BytesFetched(VegetationLayer.Group) / 1048576.0:F1} MB this session, "
                        + $"block cache {cache.BlockCacheBytes(VegetationLayer.Group) / 1048576.0:F0} MB"),
                ];
            }
            numbers[""] = [string.Create(inv, $"cache {cache.Root}: {cache.Pages.TotalBytes / 1048576.0:F0} MB of {cache.Pages.CapBytes / 1073741824.0:F0} GB pages, "
                + $"{cache.Pages.KeptBytes / 1048576.0:F0} MB of them the whole Earth's coarse imagery, kept for good")];
            _numbers = numbers;
        }
        catch (Exception ex)
        {
            Log.WarnOnce("on-demand-window", $"On-demand window: reading the numbers failed, the last ones stay: {ex.Message}");
        }
    }

    private static void DeleteButton(string label, string group)
    {
        bool armed = _armed == group;
        if (!ImGui.Button(armed ? $"Confirm: {label}##{group}" : $"{label}##{group}"))
            return;
        if (!armed)
        {
            _armed = group;
            _armedAt = Clock.Elapsed.TotalSeconds;
            return;
        }
        _armed = null;
        OnDemandRuntime.RequestDelete(group == "all" ? null : group);
    }

    private static string Title(IOnDemandLayer layer) => layer.CacheGroup switch
    {
        "worldcover" => $"Sentinel-2 ({layer.Name})",
        "aerials" => $"Aerials ({layer.Name})",
        "maps" => $"Roads ({layer.Name})",
        _ => layer.Name,
    };

    private static string Level(int level) => level < 0 ? "-" : level.ToString(CultureInfo.InvariantCulture);
}
