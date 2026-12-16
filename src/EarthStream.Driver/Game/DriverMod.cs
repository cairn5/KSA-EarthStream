using System.Globalization;
using EarthStream.Driver.Core;
using KSA;
using StarMap.API;

namespace EarthStream.Driver.Game;

/// <summary>
/// StarMap entry point of the test driver.
///
/// Environment (set by scripts\run-windowed.ps1):
///   EARTHSTREAM_SCENARIO       scenario name; without it the driver stays idle
///   EARTHSTREAM_SCENARIO_FILE  scenarios JSON (default: scenarios.json next to this DLL)
///   EARTHSTREAM_OUT_DIR        where screenshots and driver-result.json go
///                              (default: &lt;profile&gt;\exports\earthstream\&lt;stamp&gt;-&lt;scenario&gt;)
///   EARTHSTREAM_KEEP_OPEN      1/true: do not exit at the end (inspect by hand)
///   EARTHSTREAM_SAVE_TOUR      steps of <see cref="SaveTour"/>, run instead of the scenario
///
/// Every line the driver logs starts with [EarthStream.Driver], the local time and the seconds since
/// the mod loaded. [StarMapImmediateLoad] and [StarMapAllModsLoaded] log (and, for a scripted run,
/// write an early driver-result.json) before the first frame, so a run that stalls during loading
/// still shows how far it got.
///
/// The hook is [StarMapAfterOnFrame] (a postfix on Program.OnFrame), not [StarMapAfterGui]: the GUI
/// hooks only run while Program.DrawUI is true, and a screenshot capture turns DrawUI off, which would
/// freeze the driver in the middle of every capture.
/// </summary>
[StarMapMod]
public sealed class DriverMod
{
    private const string ScenarioVar = "EARTHSTREAM_SCENARIO";
    private const string ScenarioFileVar = "EARTHSTREAM_SCENARIO_FILE";
    private const string OutDirVar = "EARTHSTREAM_OUT_DIR";
    private const string KeepOpenVar = "EARTHSTREAM_KEEP_OPEN";

    private bool _initialized;
    private bool _disabled;
    private ScenarioRunner? _runner;
    private SaveTour? _tour;
    private KsaGameHost? _host;
    private long _frames;

    /// <summary>
    /// First sign of life: StarMap loaded the mod. With a scenario requested, an early
    /// driver-result.json (status "running", step "mod loaded") tells run-windowed.ps1 the game got at
    /// least this far; no file at all means it stopped before mods load (for example at a confirm dialog).
    /// </summary>
    [StarMapImmediateLoad]
    public void OnImmediateLoad(Mod definingMod)
    {
        Announce("mod loaded");
    }

    [StarMapAllModsLoaded]
    public void OnAllModsLoaded()
    {
        Announce("all mods loaded; waiting for the game's first frame");
    }

    [StarMapAfterOnFrame]
    public void AfterOnFrame(double currentPlayerTime, double dtPlayer)
    {
        if (_disabled)
            return;

        try
        {
            _frames++;
            if (!_initialized && Environment.GetEnvironmentVariable("EARTHSTREAM_SAVE_TOUR") is { Length: > 0 } tour)
            {
                _initialized = true;
                _tour = new SaveTour(tour, _host ??= new KsaGameHost(ResolveOutputDir("save-tour")));
            }
            if (_tour is { IsDone: false })
                _tour.Tick(currentPlayerTime);
            if (_tour != null)
                return;
            if (!_initialized)
            {
                _initialized = true;
                _runner = CreateRunner();
                if (_runner is null)
                {
                    _disabled = true;
                    return;
                }
            }

            if (_runner is { IsDone: false } runner)
            {
                runner.Tick();
                if (runner.IsDone)
                    KsaGameHost.Write(DriverLogLevel.Info, $"scenario finished after {_frames} driver frame(s); the driver is now idle");
            }
        }
        catch (Exception ex)
        {
            // Never let an exception escape into the game's frame loop: fail the run and stop.
            KsaGameHost.Write(DriverLogLevel.Error, $"driver failed in frame {_frames}: {ex}");
            try
            {
                _runner?.Abort($"exception: {ex.Message}");
            }
            catch (Exception inner)
            {
                KsaGameHost.Write(DriverLogLevel.Error, $"could not finish the run cleanly: {inner.Message}");
            }
            _disabled = true;
        }
    }

    [StarMapUnload]
    public void Unload()
    {
        try
        {
            // A run cut short by the game closing still leaves a final, failed report behind.
            if (_runner is { IsDone: false } runner)
                runner.Abort("the game unloaded before the scenario finished", requestExit: false);
            KsaGameHost.Write(DriverLogLevel.Info, $"unloaded after {_frames} frame(s)");
        }
        catch (Exception ex)
        {
            KsaGameHost.Write(DriverLogLevel.Error, $"unload: {ex.Message}");
        }
        _runner = null;
        _disabled = true;
    }

    private void Announce(string step)
    {
        try
        {
            string? name = Environment.GetEnvironmentVariable(ScenarioVar);
            if (string.IsNullOrWhiteSpace(name))
            {
                KsaGameHost.Write(DriverLogLevel.Info, $"{step}; idle ({ScenarioVar} not set)");
                return;
            }
            name = name.Trim();
            string outDir = ResolveOutputDir(name);
            _host ??= new KsaGameHost(outDir);
            KsaGameHost.Write(DriverLogLevel.Info, $"{step}; scenario '{name}' requested, output {outDir}");
            if (_runner is null)
                _host.WriteResult(new DriverResult { Scenario = name, Step = step });
        }
        catch (Exception ex)
        {
            KsaGameHost.Write(DriverLogLevel.Error, $"{step}: {ex.Message}");
        }
    }

    /// <summary>The runner for the requested scenario, or null when idle or when the request is unusable.</summary>
    private ScenarioRunner? CreateRunner()
    {
        string? name = Environment.GetEnvironmentVariable(ScenarioVar);
        if (string.IsNullOrWhiteSpace(name))
        {
            KsaGameHost.Write(DriverLogLevel.Info, $"idle ({ScenarioVar} not set)");
            return null;
        }
        name = name.Trim();

        string outDir = ResolveOutputDir(name);
        bool keepOpen = IsTrue(Environment.GetEnvironmentVariable(KeepOpenVar));
        var host = _host ??= new KsaGameHost(outDir);
        string file = ResolveScenarioFile();
        KsaGameHost.Write(DriverLogLevel.Info, $"first frame: loading scenario '{name}' from {file} (keep-open {keepOpen})");

        Scenario scenario;
        try
        {
            scenario = ScenarioLoader.Find(File.ReadAllText(file), name);
        }
        catch (Exception ex) when (ex is ScenarioException or IOException or UnauthorizedAccessException)
        {
            // A scripted run was asked for but cannot start: report it and exit, so the outer script
            // gets an answer now instead of at its kill timeout.
            string reason = $"cannot run scenario '{name}' from {file}: {ex.Message}";
            host.Log(DriverLogLevel.Error, reason);
            host.WriteResult(new DriverResult { Scenario = name, Status = "failed", Error = reason, Step = "load scenario" });
            if (!keepOpen)
                host.RequestExit(1);
            return null;
        }

        host.Log(DriverLogLevel.Info, $"running scenario '{scenario.Name}' from {file}");
        return new ScenarioRunner(scenario, host, outDir, keepOpen);
    }

    private static string ResolveScenarioFile()
    {
        string? fromEnv = Environment.GetEnvironmentVariable(ScenarioFileVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim();
        string dir = Path.GetDirectoryName(typeof(DriverMod).Assembly.Location) ?? AppContext.BaseDirectory;
        return Path.Combine(dir, "scenarios.json");
    }

    private static string ResolveOutputDir(string scenario)
    {
        string? fromEnv = Environment.GetEnvironmentVariable(OutDirVar);
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string safe = PoseMath.IsSafeName(scenario) ? scenario : "scenario";
        return Path.Combine(Constants.DocumentsFolderPath, "exports", "earthstream", $"{stamp}-{safe}");
    }

    private static bool IsTrue(string? value)
        => value is not null && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
}
