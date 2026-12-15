using System.Globalization;
using Brutal.ImGuiApi;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Clutter;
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
        ImGui.Text($"On-demand imagery: {OnDemandRuntime.Status}");
        if (OnDemandRuntime.Cache is not { } cache || OnDemandRuntime.Scheduler is not { } scheduler)
            return;

        VtRuntime.FrameStats last = VtRuntime.Last;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"camera: resident L{(last.NadirLevel < 0 ? "-" : last.NadirLevel.ToString(CultureInfo.InvariantCulture))} under the nadir, "
            + $"wants L{(VtRuntime.NadirWantedLevel < 0 ? "-" : VtRuntime.NadirWantedLevel.ToString(CultureInfo.InvariantCulture))}  "
            + $"waiting for bakes {last.WaitingForBake}"));

        foreach (OnDemandPageSource source in OnDemandRuntime.Sources)
        {
            IOnDemandLayer layer = source.Layer;
            ImGui.Separator();
            BakeCounters c = scheduler.CountersFor(layer.Name);
            PageCacheLayerStats st = cache.Pages.Stats(layer.Name);
            (int finest, int wanted) = OnDemandRuntime.Lods(layer);
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"{Title(layer)}: {(OnDemandRuntime.Active ? "on" : "off")}  L{layer.MinLevel}..L{layer.MaxLevel}  priority {layer.Priority}"));
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  under the camera: cached L{Level(finest)}, wants L{Level(wanted)}"));
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  cached {st.Pages} pages, {st.Bytes / 1048576.0:F1} MB on disk, {st.NoData} no-data"));
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  queued {c.Queued}  in flight {c.InFlight}  baked {c.Baked}  failed {c.Failed}  no-data {c.NoData}  retried {c.Retried}"));
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  fetched {cache.BytesFetched(layer.CacheGroup) / 1048576.0:F1} MB this session ({layer.CacheGroup}), "
                + $"block cache {cache.BlockCacheBytes(layer.CacheGroup) / 1048576.0:F0} MB"));
        }

        bool vegetation = cache.Groups.Contains(VegetationLayer.Group, StringComparer.OrdinalIgnoreCase);
        if (vegetation)
        {
            ImGui.Separator();
            PageCacheLayerStats st = cache.Pages.Stats(VegetationLayer.LayerName);
            ImGui.Text($"Tree mask ({VegetationLayer.LayerName}): {VegetationRuntime.Status}");
            ImGui.Text(string.Create(CultureInfo.InvariantCulture,
                $"  cached {st.Pages} pages, {st.Bytes / 1048576.0:F1} MB on disk, {st.NoData} no-data; "
                + $"fetched {cache.BytesFetched(VegetationLayer.Group) / 1048576.0:F1} MB this session, "
                + $"block cache {cache.BlockCacheBytes(VegetationLayer.Group) / 1048576.0:F0} MB"));
        }

        ImGui.Separator();
        bool offline = OnDemandRuntime.Offline;
        if (ImGui.Checkbox("Offline (cached pages only, no network)", ref offline))
            OnDemandRuntime.Offline = offline;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"cache {cache.Root}: {cache.Pages.TotalBytes / 1048576.0:F0} MB of {cache.Pages.CapBytes / 1073741824.0:F0} GB pages"));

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
        if (VegetationRuntime.Attribution is { } veg)
            ImGui.Text(veg);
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
        _ => layer.Name,
    };

    private static string Level(int level) => level < 0 ? "-" : level.ToString(CultureInfo.InvariantCulture);
}
