using EarthStream.Clutter;
using EarthStream.Gpu;
using EarthStream.Params;
using EarthStream.Shader;

namespace EarthStream;

/// <summary>
/// The session-wide off switch. Every Harmony prefix and postfix EarthStream installs runs its body inside a
/// try/catch that calls <see cref="Trip"/>, so no exception of ours ever reaches the game's render loop. The first
/// trip logs the exception in full, stops the imagery streaming and puts Core's Planet.frag back; from then on every
/// hook returns straight away (the parameter channel only keeps writing "EarthStream off" blocks, see
/// <see cref="ParamsChannel"/>), and the game is stock until it is restarted.
/// </summary>
/// <remarks>
/// Harmony patches stay installed: unpatching from inside a patched method that is running on the render thread
/// is riskier than leaving a hook that does nothing.
/// </remarks>
internal static class FailSoft
{
    private static int _tripped;

    /// <summary>True once anything has tripped. Read by every hook on every call, so it is a plain volatile flag.</summary>
    public static bool Disabled => Volatile.Read(ref _tripped) != 0;

    /// <summary>The first failure, for the EarthStream window.</summary>
    public static string? Reason { get; private set; }

    /// <summary>
    /// Turns EarthStream off for the session. Safe to call from any hook and more than once; it never throws.
    /// </summary>
    /// <param name="where">Which hook failed, e.g. "PlanetRenderer.OnPreRender prefix".</param>
    public static void Trip(string where, Exception ex)
    {
        try
        {
            if (Interlocked.Exchange(ref _tripped, 1) != 0)
            {
                Log.WarnOnce("failsoft-again-" + where, $"{where} failed again while EarthStream is already off: {ex.Message}");
                return;
            }
            Reason = $"{where}: {ex.GetType().Name}";
            Log.Error($"{where} threw; EarthStream is now off for this session and the planet falls back to stock. {ex}");
        }
        catch
        {
            // Logging itself failed; carry on switching off.
        }

        TryStep("stopping imagery streaming", () => VtRuntime.Stop("EarthStream switched off after an error"));
        TryStep("restoring Planet.frag", PlanetShaderSwap.Restore);
        TryStep("restoring stock clutter", ClutterRuntime.OnFailSoft);
    }

    private static void TryStep(string what, Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            try
            {
                Log.Warning($"While switching off, {what} failed too: {ex.Message}");
            }
            catch
            {
                // Nothing more can be done without risking the render loop.
            }
        }
    }
}
