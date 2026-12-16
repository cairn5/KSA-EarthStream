<#
.SYNOPSIS
    Runs one EarthStream scenario in a windowed game against the test profile and collects the
    screenshots, the driver report, the game log and the StarMap console log.

.DESCRIPTION
    The run:
      1. checks the profile is an EarthStream test profile (never Documents) with the
         EarthStreamDriver mod deployed, and that the scenario exists;
      2. takes the machine-wide mutex Global\KSA-EarthStream-Windowed, so two runs never overlap,
         and refuses to start while any StarMap or KSA process is running;
      3. syncs the profile's manifest.toml with the mod folders the game will find (profile mods\
         and the game's Content\): an unlisted folder would open a blocking "MOD FOUND" dialog before
         the game loads. Unlisted folders are added disabled; EarthStreamDriver is enabled;
      4. starts StarMap (which hosts KSA in-process) with, for that process only,
         STARMAP_INSTANCE_PATH=<profile>, EARTHSTREAM_SCENARIO, EARTHSTREAM_SCENARIO_FILE and
         EARTHSTREAM_OUT_DIR; the driver mod then poses the camera, takes the screenshots, rewrites
         driver-result.json after every step and shot, and asks the game to exit;
      5. every -StatusEverySec prints the driver's current step, the shots so far and the game's
         window titles, and warns when the run looks stuck (no driver report yet, driver silent,
         a native dialog, console lines about new mods or restarts);
      6. on timeout, first collects everything (driver report, game logs, console tail, window
         titles, an image of the game window), then kills the process it started and that process's
         own children, and nothing else;
      7. copies everything into <OutRoot>\<yyyyMMdd-HHmmss>-<scenario>\:
           NN-<pose>.png        screenshots, moved there by the driver
           driver-result.json   the driver's report (status, step, sun, per-shot data, notes, log);
                                partial if the run timed out
           starmap.log          StarMap's console output, written live
           logs\                game log files written during the run
           unclaimed\           any screenshot the driver did not claim
           window-at-timeout.png  the game window when the timeout hit (if it could be captured)
           run.json             this script's summary

    StarMap ignores the game's exit code, so success is read from driver-result.json.
    Boot takes about 35 s (longer on a profile's first boot, which rebuilds the pipeline cache).

    Exit codes: 0 every shot taken, 1 the driver reported a failure, 2 setup or infrastructure
    failure (no final report), 3 timeout (game killed), 4 another run or a game is already running.

.PARAMETER Scenario
    Scenario name from scenarios.json (smoke, starbase-checker, starbase-descent, gulf-overview, ...).
    'smoke' is the shortest: one screenshot, no time warp.

.PARAMETER TimeoutSec
    Wall-clock limit for the game process (default 240).

.PARAMETER KeepOpen
    Leave the game open after the last shot (no timeout kill); close the window to finish.

.PARAMETER EnvVars
    Extra "NAME=value;NAME2=value2" variables for the game process only.

.PARAMETER StatusEverySec
    Seconds between progress lines (default 15).

.PARAMETER NoReportWarnSec
    Warn when the driver has not reached the game's first frame after this long (default 120).

.PARAMETER StallWarnSec
    Warn when driver-result.json has not been rewritten for this long (default 60; the driver
    rewrites it at least every 10 s while it runs).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\run-windowed.ps1 -Scenario smoke -TimeoutSec 180
#>
param(
    [Parameter(Mandatory = $true)][string]$Scenario,
    [string]$InstancePath = (Join-Path $env:USERPROFILE 'KSA-TexProfile'),
    [ValidateRange(10, 7200)][int]$TimeoutSec = 240,
    [string]$OutRoot = 'D:\KSAData\screens',
    [string]$ScenarioFile = '',
    [string]$StarMapExe = '',
    [switch]$KeepOpen,
    [string]$EnvVars = '',
    [ValidateRange(5, 600)][int]$StatusEverySec = 15,
    [ValidateRange(10, 3600)][int]$NoReportWarnSec = 120,
    [ValidateRange(15, 3600)][int]$StallWarnSec = 60
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 leaves $PSScriptRoot empty inside param() defaults, so resolve it here.
if (-not $ScenarioFile) { $ScenarioFile = Join-Path $PSScriptRoot 'scenarios.json' }
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

$DriverId = 'EarthStreamDriver'
$DriverMarker = '[EarthStream.Driver]'
$MutexName = 'Global\KSA-EarthStream-Windowed'

# Console lines worth surfacing at once: they mean a dialog is (or will be) waiting for a click, or
# something broke. "orphaned mod" is the game's log line for a mod folder missing from the manifest.
$WatchFragments = @('orphaned mod', 'MOD FOUND', 'requires restart', 'Unhandled exception', 'Fatal', 'StarMap - Failed')

# Variables that would turn the launch into something else (headless harness, profiler capture) if
# they leaked in from the calling shell. Removed from the child's environment unless -EnvVars sets them.
$HijackVars = @('KSA_HEADLESS_HARNESS', 'KSA_PROFILE_CAPTURE', 'KSA_PROFILE_CAPTURE_TELEPORT', 'EARTHSTREAM_KEEP_OPEN')

function Fail-Setup([string]$Message) {
    Write-Host "run-windowed: $Message"
    exit 2
}

# Copies this run's files (written since $Since) out of a game folder, even ones still open.
function Copy-NewFiles([string]$From, [string]$To, [datetime]$Since, [string]$Filter = '*') {
    $copied = @()
    if (-not (Test-Path -LiteralPath $From)) { return $copied }
    $files = @(Get-ChildItem -LiteralPath $From -Filter $Filter -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -ge $Since })
    if ($files.Count -eq 0) { return $copied }
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    foreach ($f in $files) {
        try {
            Copy-EsSharedFile $f.FullName (Join-Path $To $f.Name)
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

if (-not (Test-Path -LiteralPath (Join-Path $profileDir "mods\$DriverId\EarthStream.Driver.dll"))) {
    Fail-Setup "The $DriverId mod is not deployed in $profileDir. Build src\EarthStream.Driver, then: scripts\deploy-test.ps1 -ModDir <worktree>\driver-mod"
}

$starmap = $StarMapExe
if (-not $starmap) { $starmap = $env:KSA_STARMAP }
if (-not $starmap) { $starmap = Join-Path $env:USERPROFILE 'StarMap\StarMap.exe' }
if (-not (Test-Path -LiteralPath $starmap)) { Fail-Setup "StarMap not found at $starmap (pass -StarMapExe or set KSA_STARMAP)." }
$gameDir = Get-EsGameDir $starmap

$extraEnv = [ordered]@{}
foreach ($pair in ($EnvVars -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $kv = $pair -split '=', 2
    if ($kv.Count -ne 2 -or $kv[0].Trim() -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { Fail-Setup "-EnvVars entry '$pair' is not NAME=value." }
    $extraEnv[$kv[0].Trim()] = $kv[1]
}

try { Initialize-EsNative } catch { Fail-Setup "Could not compile the window/console helpers: $($_.Exception.Message)" }

# ---- run-time state shared by the helpers below ----
$script:Warnings = New-Object System.Collections.Generic.List[object]
$script:WarnedKinds = @{}
$script:FlaggedSeen = 0
$script:LastTitles = ''
$script:LastTree = @()

function Add-RunWarning([string]$Kind, [string]$Text, [int]$Elapsed) {
    if ($script:WarnedKinds.ContainsKey($Kind)) { return }
    $script:WarnedKinds[$Kind] = $true
    $script:Warnings.Add([ordered]@{ atSeconds = $Elapsed; kind = $Kind; text = $Text })
    Write-Host "  WARNING ($Kind): $Text"
}

function Format-Step($Result) {
    if ($null -eq $Result) { return 'no driver report yet' }
    $shots = @(Get-EsProp $Result 'shots' | Where-Object { $_ })
    $ok = @($shots | Where-Object { Get-EsProp $_ 'ok' }).Count
    $planned = Get-EsProp $Result 'shotsPlanned'
    $text = "driver $(Get-EsProp $Result 'status'), step '$(Get-EsProp $Result 'step')', shots $ok/$planned"
    $flight = Get-EsProp $Result 'flight'
    if ($flight) {
        $text += ", flight $(Get-EsProp $flight 'outcome')"
        $vehicle = Get-EsProp $flight 'vehicleId'
        if ($vehicle) { $text += " ($vehicle)" }
        $track = @(Get-EsProp $flight 'track' | Where-Object { $_ })
        if ($track.Count -gt 0) {
            $last = $track[$track.Count - 1]
            $text += (", AGL {0:F0} m at {1:F0} m/s" -f [double](Get-EsProp $last 'aglM'), [double](Get-EsProp $last 'speedMps'))
        }
    }
    return $text
}

# One look at the running game: its process tree, visible windows and the driver's report.
function Get-RunSnapshot($Proc, [string]$ResultPath) {
    $ids = @($Proc.Id)
    try {
        $tree = @(Get-EsProcessTree $Proc.Id)
        if ($tree.Count -gt 0) { $script:LastTree = $tree; $ids = @($tree | ForEach-Object { $_.Id }) }
    } catch { }
    $windows = @()
    try { $windows = @(Get-EsWindows $ids | Where-Object { $_.Visible }) } catch { }
    $result = Read-EsDriverResult $ResultPath
    $age = $null
    if (Test-Path -LiteralPath $ResultPath) {
        $age = [int]((Get-Date).ToUniversalTime() - (Get-Item -LiteralPath $ResultPath).LastWriteTimeUtc).TotalSeconds
    }
    return [pscustomobject]@{ Windows = $windows; Result = $result; ResultAgeSec = $age; Ids = $ids }
}

function Get-WindowTitles($Windows) {
    return (@($Windows | ForEach-Object { "'$($_.Title)' [$($_.ClassName)]" }) -join ', ')
}

# Looks for the signs of a stuck run and warns once per kind.
function Test-RunStall($Snap, $Sink, [int]$Elapsed) {
    $result = $Snap.Result
    $lastConsole = @($Sink.Tail(1)) -join ''
    $titles = Get-WindowTitles $Snap.Windows

    if ($null -eq $result -and $Elapsed -ge $NoReportWarnSec) {
        Add-RunWarning 'no-driver-report' ("no driver report after ${Elapsed}s: the game has not loaded mods yet. " +
            "Likely a modal before mod loading (a 'MOD FOUND' confirm for an unlisted mod, a StarMap prompt) or a slow first boot. " +
            "Windows: $titles. Last console line: $lastConsole") $Elapsed
    }
    if ($null -ne $result) {
        $step = [string](Get-EsProp $result 'step')
        $status = [string](Get-EsProp $result 'status')
        if ($status -eq 'running' -and $step -match 'mods loaded|mod loaded' -and $Elapsed -ge $NoReportWarnSec) {
            Add-RunWarning 'no-first-frame' "mods loaded but the driver has had no game frame after ${Elapsed}s: still loading, or a dialog blocks the game. Windows: $titles. Last console line: $lastConsole" $Elapsed
        }
        if ($status -eq 'running' -and $null -ne $Snap.ResultAgeSec -and $Snap.ResultAgeSec -ge $StallWarnSec -and $step -notmatch 'mods loaded|mod loaded') {
            Add-RunWarning "driver-silent:$step" "driver silent for $($Snap.ResultAgeSec)s in step '$step': the game's frame loop is not advancing (hang, or a blocking dialog). Last driver line: $($Sink.LastMarkedLine)" $Elapsed
        }
    }
    foreach ($w in $Snap.Windows) {
        if ($w.ClassName -eq '#32770') {
            Add-RunWarning "dialog:$($w.Title)" "a native dialog is open: '$($w.Title)' (pid $($w.ProcessId))" $Elapsed
        }
    }
    $flagged = @($Sink.Flagged())
    for ($i = $script:FlaggedSeen; $i -lt $flagged.Count; $i++) {
        Write-Host "  console: $($flagged[$i])"
    }
    $script:FlaggedSeen = $flagged.Count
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

    # ---- manifest sync: no folder the game finds may be missing from manifest.toml ----
    $manifestPath = Join-Path $profileDir 'manifest.toml'
    $before = Read-EsManifest $manifestPath
    try {
        $after = Sync-EsManifest -InstancePath $profileDir -Enable @($DriverId) -ContentDir (Join-Path $gameDir 'Content')
    } catch {
        Write-Host "run-windowed: could not sync $manifestPath : $($_.Exception.Message)"
        $script:RunExit = 2
        return
    }
    $manifestChanges = @(Compare-EsManifest $before $after)
    $manifestText = (($after | ForEach-Object { if ($_.Enabled) { $_.Id } else { "$($_.Id) (off)" } }) -join ', ')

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
    Write-Host "  manifest $manifestText"
    if ($manifestChanges.Count -gt 0) { Write-Host "  manifest synced before launch: $($manifestChanges -join ', ')" }
    Write-Host "  scenario $Scenario ($limitText)"
    Write-Host "  output   $runDir"

    # Stamped a little early: file timestamps are compared against it to find this run's logs.
    $launchedAt = (Get-Date).AddSeconds(-2)
    $resultPath = Join-Path $runDir 'driver-result.json'
    $sink = New-Object EarthStreamTest.LineSink((Join-Path $runDir 'starmap.log'), $DriverMarker, [string[]]$WatchFragments)
    $proc = $null
    $timedOut = $false
    $killed = @()
    $timeoutInfo = $null
    $windowsSeen = New-Object System.Collections.Generic.List[string]
    try {
        $proc = [System.Diagnostics.Process]::Start($psi)
        # Lines go to starmap.log as they arrive, so a killed run keeps its console output.
        $sink.Attach($proc)
        Write-Host "  pid      $($proc.Id)"

        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $nextReport = $StatusEverySec
        while (-not $proc.WaitForExit(1000)) {
            $elapsed = [int]$watch.Elapsed.TotalSeconds
            if (-not $KeepOpen -and $elapsed -ge $TimeoutSec) {
                $timedOut = $true
                break
            }
            if ($elapsed -ge $nextReport) {
                $nextReport += $StatusEverySec
                $snap = Get-RunSnapshot $proc $resultPath
                $titles = Get-WindowTitles $snap.Windows
                if ($titles -ne $script:LastTitles) {
                    Write-Host "  ${elapsed}s: windows: $(if ($titles) { $titles } else { '(none visible)' })"
                    $script:LastTitles = $titles
                    if ($titles) { $windowsSeen.Add("${elapsed}s: $titles") }
                }
                $age = if ($null -ne $snap.ResultAgeSec) { ", updated $($snap.ResultAgeSec)s ago" } else { '' }
                Write-Host ("  {0}s: {1}{2}" -f $elapsed, (Format-Step $snap.Result), $age)
                Test-RunStall $snap $sink $elapsed
            }
        }

        if ($timedOut) {
            # Collect first, while the game still shows whatever it is stuck on; then kill.
            $elapsed = [int]$watch.Elapsed.TotalSeconds
            $snap = Get-RunSnapshot $proc $resultPath
            $stepText = Format-Step $snap.Result
            Write-Host "Timeout after ${elapsed}s ($stepText). Collecting diagnostics before killing StarMap pid $($proc.Id)."
            Test-RunStall $snap $sink $elapsed
            $image = $null
            $main = $snap.Windows | Sort-Object -Property { $_.Width * $_.Height } -Descending | Select-Object -First 1
            if ($main) {
                try {
                    $imagePath = Join-Path $runDir 'window-at-timeout.png'
                    if (Save-EsWindowImage $main $imagePath) { $image = $imagePath }
                } catch { Write-Host "  could not capture the game window: $($_.Exception.Message)" }
            }
            $preLogs = @(Copy-NewFiles (Join-Path $profileDir 'logs') (Join-Path $runDir 'logs') $launchedAt)
            $stepAtTimeout = $null
            if ($snap.Result) { $stepAtTimeout = [string](Get-EsProp $snap.Result 'step') }
            $timeoutInfo = [ordered]@{
                atSeconds = $elapsed
                driverStep = $stepAtTimeout
                driverResultAgeSeconds = $snap.ResultAgeSec
                windows = @($snap.Windows | ForEach-Object { [ordered]@{ title = $_.Title; class = $_.ClassName; pid = $_.ProcessId; width = $_.Width; height = $_.Height } })
                windowImage = $image
                processTree = @($script:LastTree | ForEach-Object { "$($_.Name) pid $($_.Id)" })
                lastDriverLine = $sink.LastMarkedLine
                consoleTail = @($sink.Tail(40))
                logsCopiedBeforeKill = $preLogs
            }

            $killed = @(Stop-EsProcessTree $proc.Id)
            Write-Host "  killed: $(if ($killed.Count) { $killed -join ', ' } else { 'nothing (already gone)' })"
            # Kill only signals; wait so the game's files are closed before they are copied again.
            [void]$proc.WaitForExit(15000)
        }
        $duration = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
    }
    finally {
        # Let the last console lines arrive, then close the log. A grandchild holding the pipe open
        # must not hang the script, so this is a short wait, not an unbounded WaitForExit().
        Start-Sleep -Milliseconds 500
        $sink.Dispose()
    }

    $starmapExit = $null
    if ($proc.HasExited) { try { $starmapExit = $proc.ExitCode } catch { } }

    # Processes the game started that outlived it (not killed on a normal exit; reported only).
    $leftover = @()
    foreach ($node in $script:LastTree) {
        if ($node.Id -eq $proc.Id) { continue }
        $alive = Get-Process -Id $node.Id -ErrorAction SilentlyContinue
        if (-not $alive) { continue }
        # Same pid and the same start time, or it is a different process that reused the id.
        $same = $true
        try { if ($null -ne $node.Created) { $same = [Math]::Abs(($alive.StartTime - $node.Created).TotalSeconds) -lt 2 } } catch { }
        if ($same) { $leftover += "$($node.Name) pid $($node.Id)" }
    }

    # ---- collect ----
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
        $result = Read-EsDriverResult $resultPath
        $driverStatus = if ($result) { [string](Get-EsProp $result 'status') } else { 'unreadable' }
    }

    if ($timedOut) { $exitCode = 3 }
    elseif ($driverStatus -eq 'ok') { $exitCode = 0 }
    elseif ($driverStatus -eq 'failed') { $exitCode = 1 }
    else { $exitCode = 2 }
    $script:RunExit = $exitCode

    $finalStep = $null
    if ($result) { $finalStep = [string](Get-EsProp $result 'step') }
    $summary = [ordered]@{
        scenario = $Scenario
        profile = $profileDir
        scenarioFile = $ScenarioFile
        gameDir = $gameDir
        launchedAt = $launchedAt.ToString('o')
        durationSeconds = $duration
        timedOut = $timedOut
        starmapPid = $proc.Id
        starmapExitCode = $starmapExit
        driverStatus = $driverStatus
        driverStep = $finalStep
        exitCode = $exitCode
        manifest = $manifestText
        manifestChanges = $manifestChanges
        warnings = $script:Warnings.ToArray()   # not @(list): an empty generic List in a hashtable literal trips Windows PowerShell 5.1
        windowsSeen = $windowsSeen.ToArray()
        consoleLines = $sink.LineCount
        flaggedConsoleLines = @($sink.Flagged())
        lastDriverLine = $sink.LastMarkedLine
        timeout = $timeoutInfo
        killed = $killed
        leftoverProcesses = $leftover
        gameLogs = $logs
        unclaimedScreenshots = $unclaimed
        crashDumps = $dumps
    }
    Write-EsTextFile (Join-Path $runDir 'run.json') ($summary | ConvertTo-Json -Depth 6)

    # ---- report ----
    Write-Host ""
    Write-Host "===== $Scenario : driver $driverStatus, ${duration}s, exit $exitCode ====="
    if ($result) {
        Write-Host "step: $(Get-EsProp $result 'step')"
        $err = Get-EsProp $result 'error'
        if ($err) { Write-Host "error: $err" }
        $sun = Get-EsProp $result 'sun'
        if ($sun) {
            Write-Host ("sun: target {0} deg {1}, achieved {2} deg, outcome {3}{4}" -f (Get-EsProp $sun 'targetDeg'), (Get-EsProp $sun 'phase'),
                $(if ($null -ne (Get-EsProp $sun 'achievedDeg')) { [Math]::Round([double](Get-EsProp $sun 'achievedDeg'), 2) } else { '?' }),
                (Get-EsProp $sun 'outcome'), $(if (Get-EsProp $sun 'fallback') { " ($(Get-EsProp $sun 'fallback'))" } else { '' }))
        }
        $flight = Get-EsProp $result 'flight'
        if ($flight) {
            Write-Host "flight: $(Get-EsProp $flight 'outcome'), vehicle $(Get-EsProp $flight 'vehicleId')"
            $spawn = Get-EsProp $flight 'spawn'
            if ($spawn) {
                foreach ($attempt in @(Get-EsProp $spawn 'attempts')) {
                    if ($attempt) { Write-Host ("  spawn {0}: {1} - {2}" -f (Get-EsProp $attempt 'candidate'), (Get-EsProp $attempt 'outcome'), (Get-EsProp $attempt 'detail')) }
                }
            }
            $launch = Get-EsProp $flight 'launch'
            if ($launch) {
                Write-Host ("  launch: {0} after {1} teleport(s), altitude error {2:F0} m" -f (Get-EsProp $launch 'outcome'), (Get-EsProp $launch 'attempts'), [double](Get-EsProp $launch 'errorM'))
            }
            $impact = Get-EsProp $flight 'impact'
            if ($impact) {
                Write-Host ("  end: {0} at {1:F5},{2:F5}, last AGL {3:F0} m" -f (Get-EsProp $impact 'how'), [double](Get-EsProp $impact 'latitude'), [double](Get-EsProp $impact 'longitude'), [double](Get-EsProp $impact 'lastAglM'))
            }
            $predictor = Get-EsProp $flight 'predictor'
            if ($predictor) {
                Write-Host "  predictor: $(Get-EsProp $predictor 'status')"
                $planError = Get-EsProp $predictor 'lastPlanErrorKm'
                if ($null -ne $planError) { Write-Host ("  last plan error: {0:F3} km" -f [double]$planError) }
            }
        }
        foreach ($shot in @(Get-EsProp $result 'shots')) {
            if (-not $shot) { continue }
            if (Get-EsProp $shot 'ok') { Write-Host ("  ok    {0}  -> {1}" -f (Get-EsProp $shot 'pose'), (Get-EsProp $shot 'file')) }
            elseif (Get-EsProp $shot 'error') { Write-Host ("  FAIL  {0}  {1}" -f (Get-EsProp $shot 'pose'), (Get-EsProp $shot 'error')) }
            else { Write-Host ("  ...   {0}  (in progress when the run ended)" -f (Get-EsProp $shot 'pose')) }
        }
        foreach ($note in @(Get-EsProp $result 'notes')) { if ($note) { Write-Host "  note: $note" } }
        if ($driverStatus -eq 'running' -and -not $timedOut) {
            Write-Host "The game exited while the driver was still in step '$(Get-EsProp $result 'step')'. Check logs\ and crash dumps."
        }
    } elseif (-not $timedOut) {
        Write-Host "No driver-result.json: the driver never loaded. Check starmap.log and logs\ in $runDir."
    } else {
        Write-Host "No driver-result.json: the game never loaded mods before the timeout (see warnings, window-at-timeout.png and starmap.log)."
    }
    foreach ($w in $script:Warnings) { Write-Host "  warning: $($w.text)" }
    if ($unclaimed.Count -gt 0) { Write-Host "  $($unclaimed.Count) unclaimed screenshot(s) copied to unclaimed\" }
    if ($dumps.Count -gt 0) { Write-Host "  crash dump(s): $($dumps -join ', ')" }
    if ($leftover.Count -gt 0) { Write-Host "  still running after the game exited (left alone): $($leftover -join ', ')" }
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
    Write-Host "run-windowed failed: $($_.Exception.Message) ($($_.InvocationInfo.PositionMessage))"
    $script:RunExit = 2
}
finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
exit $script:RunExit
