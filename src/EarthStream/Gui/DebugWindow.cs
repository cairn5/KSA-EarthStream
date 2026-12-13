using System.Globalization;
using Brutal.ImGuiApi;
using EarthStream.Gpu;
using EarthStream.Params;
using EarthStream.Shader;

namespace EarthStream.Gui;

/// <summary>
/// A small always-available window: injection status, the debug view switch, the main viewport's anchor and the
/// imagery streaming's state. Changing a setting only changes what the next parameter block says; nothing is
/// recompiled.
/// </summary>
internal static class DebugWindow
{
    private static bool _open = true;
    private static bool _failed;

    public static bool Enabled { get; set; }

    public static void Draw()
    {
        if (!Enabled || !_open || _failed)
            return;
        try
        {
            DrawContents();
        }
        catch (Exception ex)
        {
            _failed = true; // never take the game's UI down with us
            Log.Error($"EarthStream window failed and is hidden for this session: {ex}");
        }
    }

    private static void DrawContents()
    {
        if (!ImGui.Begin("EarthStream", ref _open))
        {
            ImGui.End();
            return;
        }

        ImGui.Text($"Planet.frag: {PlanetShaderSwap.Status}");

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
        ImGui.End();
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

        var pool = engine.Residency.Pool;
        VtRuntime.FrameStats last = VtRuntime.Last;
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"pool {pool.ResidentCount}/{pool.SlotCount} ({pool.PinnedCount} pinned)  loading {engine.Residency.OutstandingCount}  "
            + $"wanted {last.Wanted}"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"face {last.Face}  nadir level {last.NadirLevel}  uploads {last.Uploads}/frame  deferred {last.Deferred}  "
            + $"over capacity {last.OverCapacity}"));
        ImGui.Text(string.Create(CultureInfo.InvariantCulture,
            $"tick {last.TickMs:F2} ms  uploaded {gpu.PagesUploaded} pages, {gpu.TablesUploaded} tables  "
            + $"edge fills {VtRuntime.Source?.FilledPages ?? 0}"));
    }
}
