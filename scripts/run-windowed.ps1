<#
.SYNOPSIS
    Runs one EarthStream scenario in a windowed game against the test profile and collects the
    screenshots, the driver report, the game log and the StarMap console log.

.DESCRIPTION
    The run:
      1. checks the profile is an EarthStream test profile (never Documents) with the
         EarthStreamDriver mod deployed and enabled, and that the scenario exists;
      2. takes the machine-wide mutex Global\KSA-EarthStream-Windowed, so two runs never overlap,
         and refuses to start while any StarMap or KSA process is running;
      3. starts StarMap (which hosts KSA in-process) with, for that process only,
         STARMAP_INSTANCE_PATH=<profile>, EARTHSTREAM_SCENARIO, EARTHSTREAM_SCENARIO_FILE and
         EARTHSTREAM_OUT_DIR; the driver mod then poses the camera, takes the screenshots, writes
         driver-result.json and asks the game to exit;
      4. waits up to -TimeoutSec and, on timeout, kills the process it started (and nothing else);
      5. copies everything into <OutRoot>\<yyyyMMdd-HHmmss>-<scenario>\:
           NN-<pose>.png        screenshots, moved there by the driver
           driver-result.json   the driver's report (status, per-shot altitude, sun, offsets, log)
           starmap.log          StarMap's console output (stdout + stderr)
           logs\                game log files written during the run
           unclaimed\           any screenshot the driver did not claim
           run.json             this script's summary

    StarMap ignores the game's exit code, so success is read from driver-result.json.
    Boot takes about 35 s (longer on a profile's first boot, which rebuilds the pipeline cache).

    Exit codes: 0 every shot taken, 1 the driver reported a failure, 2 setup or infrastructure
    failure (no report), 3 timeout (game killed), 4 another run or a game is already running.

.PARAMETER Scenario
    Scenario name from scenarios.json (starbase-checker, starbase-descent, gulf-overview, ...).

.PARAMETER TimeoutSec
    Wall-clock limit for the game process (default 240).

.PARAMETER KeepOpen
    Leave the game open after the last shot (no timeout kill); close the window to finish.

.PARAMETER EnvVars
    Extra "NAME=value;NAME2=value2" variables for the game process only.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario starbase-checker
#>
param(
    [Parameter(Mandatory = $true)][string]$Scenario,
    [string]$InstancePath = (Join-Path $env:USERPROFILE 'KSA-TexProfile'),
    [ValidateRange(10, 7200)][int]$TimeoutSec = 240,
    [string]$OutRoot = 'D:\KSAData\screens',
    [string]$ScenarioFile = '',
    [string]$StarMapExe = '',
    [switch]$KeepOpen,
    [string]$EnvVars = ''
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 leaves $PSScriptRoot empty inside param() defaults, so resolve it here.
if (-not $ScenarioFile) { $ScenarioFile = Join-Path $PSScriptRoot 'scenarios.json' }
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

$DriverId = 'EarthStreamDriver'
$MutexName = 'Global\KSA-EarthStream-Windowed'

# Variables that would turn the launch into something else (headless harness, profiler capture) if
# they leaked in from the calling shell. Removed from the child's environment unless -EnvVars sets them.
$HijackVars = @('KSA_HEADLESS_HARNESS', 'KSA_PROFILE_CAPTURE', 'KSA_PROFILE_CAPTURE_TELEPORT', 'EARTHSTREAM_KEEP_OPEN')

function Fail-Setup([string]$Message) {
    Write-Host "run-windowed: $Message"
    exit 2
}

function Copy-NewFiles([string]$From, [string]$To, [datetime]$Since, [string]$Filter = '*') {
    $copied = @()
    if (-not (Test-Path -LiteralPath $From)) { return $copied }
    $files = @(Get-ChildItem -LiteralPath $From -Filter $Filter -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -ge $Since })
    if ($files.Count -eq 0) { return $copied }
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    foreach ($f in $files) {
        try {
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $To $f.Name) -Force
            $copied += $f.Name
        } catch {
            Write-Host "Could not copy $($f.FullName): $($_.Exception.Message)"
        }
    }
    return $copied
}

# ---- validation (before the mutex, so a typo fails fast) ----
try {
    $profileDir = Assert-EsTestProfile $InstancePath
} catch { Fail-Setup $_.Exception.Message }

if ($Scenario -notmatch '^[A-Za-z0-9_-]{1,64}$') { Fail-Setup "'$Scenario' is not a valid scenario name." }
if (-not (Test-Path -LiteralPath $ScenarioFile)) { Fail-Setup "Scenario file not found: $ScenarioFile" }
$ScenarioFile = Get-EsFullPath $ScenarioFile
try {
    $scenarioDoc = Get-Content -LiteralPath $ScenarioFile -Raw | ConvertFrom-Json
} catch { Fail-Setup "Cannot parse $ScenarioFile : $($_.Exception.Message)" }
$scenarioEntry = @($scenarioDoc.scenarios | Where-Object { $_.name -ieq $Scenario }) | Select-Object -First 1
if (-not $scenarioEntry) {
    Fail-Setup "No scenario '$Scenario' in $ScenarioFile (known: $((@($scenarioDoc.scenarios) | ForEach-Object { $_.name }) -join ', '))."
}
$Scenario = $scenarioEntry.name

$manifest = Read-EsManifest (Join-Path $profileDir 'manifest.toml')
$driverEntry = $manifest | Where-Object { $_.Id -ieq $DriverId } | Select-Object -First 1
if (-not (Test-Path -LiteralPath (Join-Path $profileDir "mods\$DriverId\EarthStream.Driver.dll")) -or -not $driverEntry -or -not $driverEntry.Enabled) {
    Fail-Setup "The $DriverId mod is not deployed and enabled in $profileDir. Build src\EarthStream.Driver, then: scripts\deploy-test.ps1 -ModDir <worktree>\driver-mod"
}

$starmap = $StarMapExe
if (-not $starmap) { $starmap = $env:KSA_STARMAP }
if (-not $starmap) { $starmap = Join-Path $env:USERPROFILE 'StarMap\StarMap.exe' }
if (-not (Test-Path -LiteralPath $starmap)) { Fail-Setup "StarMap not found at $starmap (pass -StarMapExe or set KSA_STARMAP)." }

$extraEnv = [ordered]@{}
foreach ($pair in ($EnvVars -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $kv = $pair -split '=', 2
    if ($kv.Count -ne 2 -or $kv[0].Trim() -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { Fail-Setup "-EnvVars entry '$pair' is not NAME=value." }
    $extraEnv[$kv[0].Trim()] = $kv[1]
}

# The launch-and-collect body. Runs only while this script owns the mutex; reports its exit code
# through $script:RunExit so stray pipeline output can never be mistaken for it.
function Invoke-WindowedRun {
    $running = @(Get-EsGameProcesses)
    if ($running.Count -gt 0) {
        Write-Host "run-windowed: the game is already running ($(($running | ForEach-Object { "$($_.ProcessName).exe pid $($_.Id)" }) -join ', ')); not starting."
        $script:RunExit = 4
        return
    }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $runDir = Join-Path $OutRoot "$stamp-$Scenario"
    New-Item -ItemType Directory -Force -Path $runDir | Out-Null

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $starmap
    $psi.WorkingDirectory = Split-Path -Parent $starmap   # StarMap reads ./StarMapConfig.json
    $psi.UseShellExecute = $false                         # needed for a per-process environment
    $psi.CreateNoWindow = $true                           # no console window; the game window still opens
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($name in $HijackVars) { if ($psi.EnvironmentVariables.ContainsKey($name)) { $psi.EnvironmentVariables.Remove($name) } }
    $psi.EnvironmentVariables['STARMAP_INSTANCE_PATH'] = $profileDir
    $psi.EnvironmentVariables['EARTHSTREAM_SCENARIO'] = $Scenario
    $psi.EnvironmentVariables['EARTHSTREAM_SCENARIO_FILE'] = $ScenarioFile
    $psi.EnvironmentVariables['EARTHSTREAM_OUT_DIR'] = $runDir
    if ($KeepOpen) { $psi.EnvironmentVariables['EARTHSTREAM_KEEP_OPEN'] = '1' }
    foreach ($k in $extraEnv.Keys) { $psi.EnvironmentVariables[$k] = $extraEnv[$k] }

    $limitText = if ($KeepOpen) { 'no timeout (-KeepOpen)' } else { "timeout ${TimeoutSec}s" }
    Write-Host "Launching $starmap"
    Write-Host "  profile  $profileDir"
    Write-Host "  scenario $Scenario ($limitText)"
    Write-Host "  output   $runDir"

    # Stamped a little early: file timestamps are compared against it to find this run's logs.
    $launchedAt = (Get-Date).AddSeconds(-2)
    $proc = [System.Diagnostics.Process]::Start($psi)
    # Drain both pipes asynchronously from the start, or a chatty child blocks on a full pipe.
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()

    $resultPath = Join-Path $runDir 'driver-result.json'
    $timedOut = $false
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $nextReport = 30
    while (-not $proc.WaitForExit(1000)) {
        $elapsed = [int]$watch.Elapsed.TotalSeconds
        if (-not $KeepOpen -and $elapsed -ge $TimeoutSec) {
            $timedOut = $true
            Write-Host "Timeout after ${elapsed}s - killing StarMap pid $($proc.Id) (the process this script started)."
            try { $proc.Kill() } catch { Write-Host "Kill failed: $($_.Exception.Message)" }
            # Kill only signals; wait so the game's files are closed before they are copied.
            [void]$proc.WaitForExit(15000)
            break
        }
        if ($elapsed -ge $nextReport) {
            $shots = @(Get-ChildItem -LiteralPath $runDir -Filter '*.png' -File -ErrorAction SilentlyContinue).Count
            Write-Host ("  {0}s: running, {1} screenshot(s) so far" -f $elapsed, $shots)
            $nextReport += 30
        }
    }
    $duration = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
    $starmapExit = $null
    if ($proc.HasExited) { try { $starmapExit = $proc.ExitCode } catch { } }

    # ---- collect ----
    $consoleText = ''
    if ($stdoutTask.Wait(10000)) { $consoleText += $stdoutTask.Result }
    if ($stderrTask.Wait(5000) -and $stderrTask.Result) { $consoleText += "`n----- stderr -----`n" + $stderrTask.Result }
    Write-EsTextFile (Join-Path $runDir 'starmap.log') $consoleText

    $logs = @(Copy-NewFiles (Join-Path $profileDir 'logs') (Join-Path $runDir 'logs') $launchedAt)
    $unclaimed = @(Copy-NewFiles (Join-Path $profileDir 'exports\screenshots') (Join-Path $runDir 'unclaimed') $launchedAt '*.png')
    $dumps = @()
    $dumpDir = Join-Path $profileDir 'crashdumps'
    if (Test-Path -LiteralPath $dumpDir) {
        $dumps = @(Get-ChildItem -LiteralPath $dumpDir -File | Where-Object { $_.LastWriteTime -ge $launchedAt } | ForEach-Object { $_.FullName })
    }

    $driverStatus = 'missing'
    $result = $null
    if (Test-Path -LiteralPath $resultPath) {
        try {
            $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
            $driverStatus = [string](Get-EsProp $result 'status')
        } catch { $driverStatus = 'unreadable' }
    }

    if ($timedOut) { $exitCode = 3 }
    elseif ($driverStatus -eq 'ok') { $exitCode = 0 }
    elseif ($driverStatus -eq 'failed') { $exitCode = 1 }
    else { $exitCode = 2 }
    $script:RunExit = $exitCode

    $summary = [ordered]@{
        scenario = $Scenario
        profile = $profileDir
        scenarioFile = $ScenarioFile
        launchedAt = $launchedAt.ToString('o')
        durationSeconds = $duration
        timedOut = $timedOut
        starmapExitCode = $starmapExit
        driverStatus = $driverStatus
        exitCode = $exitCode
        gameLogs = $logs
        unclaimedScreenshots = $unclaimed
        crashDumps = $dumps
    }
    Write-EsTextFile (Join-Path $runDir 'run.json') ($summary | ConvertTo-Json -Depth 4)

    # ---- report ----
    Write-Host ""
    Write-Host "===== $Scenario : driver $driverStatus, ${duration}s, exit $exitCode ====="
    if ($result) {
        $err = Get-EsProp $result 'error'
        if ($err) { Write-Host "error: $err" }
        foreach ($shot in @(Get-EsProp $result 'shots')) {
            if (-not $shot) { continue }
            if (Get-EsProp $shot 'ok') { Write-Host ("  ok    {0}  -> {1}" -f (Get-EsProp $shot 'pose'), (Get-EsProp $shot 'file')) }
            else { Write-Host ("  FAIL  {0}  {1}" -f (Get-EsProp $shot 'pose'), (Get-EsProp $shot 'error')) }
        }
        foreach ($note in @(Get-EsProp $result 'notes')) { if ($note) { Write-Host "  note: $note" } }
    } elseif (-not $timedOut) {
        Write-Host "No driver-result.json: the driver did not run. Check starmap.log and logs\ in $runDir."
    }
    if ($unclaimed.Count -gt 0) { Write-Host "  $($unclaimed.Count) unclaimed screenshot(s) copied to unclaimed\" }
    if ($dumps.Count -gt 0) { Write-Host "  crash dump(s): $($dumps -join ', ')" }
    Write-Host "Output: $runDir"
}

# ---- exclusive section ----
$mutex = New-Object System.Threading.Mutex($false, $MutexName)
$owned = $false
try { $owned = $mutex.WaitOne(0) }
catch [System.Threading.AbandonedMutexException] { $owned = $true }  # a killed earlier run; the lock is ours now
if (-not $owned) {
    $mutex.Dispose()
    Write-Host "run-windowed: another windowed run holds $MutexName; not starting."
    exit 4
}

$script:RunExit = 2
try {
    Invoke-WindowedRun
}
catch {
    Write-Host "run-windowed failed: $($_.Exception.Message)"
    $script:RunExit = 2
}
finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
exit $script:RunExit
