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

    [StarMapAfterOnFrame]
    public void AfterOnFrame(double currentPlayerTime, double dtPlayer)
    {
        if (_disabled)
            return;

        try
        {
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
                runner.Tick();
        }
        catch (Exception ex)
        {
            // Never let an exception escape into the game's frame loop: fail the run and stop.
            KsaGameHost.Write(DriverLogLevel.Error, $"driver failed: {ex}");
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
        _runner = null;
        _disabled = true;
    }

    /// <summary>The runner for the requested scenario, or null when idle or when the request is unusable.</summary>
    private static ScenarioRunner? CreateRunner()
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
        var host = new KsaGameHost(outDir);
        string file = ResolveScenarioFile();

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
            host.WriteResult(new DriverResult { Scenario = name, Status = "failed", Error = reason });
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
