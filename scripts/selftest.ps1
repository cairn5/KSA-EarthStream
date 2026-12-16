<#
.SYNOPSIS
    Offline checks of the test-profile helpers in EarthStreamTest.Common.ps1. Never starts the game,
    never deploys, never touches Documents.

.DESCRIPTION
    Everything happens in a fresh scratch folder under %TEMP%, removed at the end (junctions are
    unlinked first, so cleaning up can never reach through one). Checks:
      - the profile guard: Documents by path comparison (not substring), '..', drive roots, the game
        install, and a junction and an 8.3 short name pointing into a protected folder;
      - Install-EsTestMod refuses a mods\<id> junction and leaves its target alone;
      - Sync-EsManifest lists every mod folder the game would find (profile mods\ and Content\);
      - Get-EsProcessTree / Stop-EsProcessTree kill a process and its child and nothing else;
      - the live console sink, shared reads of open files and the window probe;
      - scenarios.json parses in this PowerShell and has the smoke scenario.

    Exit code 0 when every check passes, 1 otherwise.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\selftest.ps1
#>
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

$script:Failures = 0
$script:Checks = 0
function Check([string]$Name, [bool]$Condition, [string]$Detail = '') {
    $script:Checks++
    if ($Condition) { Write-Host "  pass  $Name" }
    else { $script:Failures++; Write-Host "  FAIL  $Name $Detail" }
}
function Refuses([scriptblock]$Action) {
    try { & $Action | Out-Null; return $false } catch { return $true }
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ("earthstream-selftest-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$junctions = New-Object System.Collections.Generic.List[string]
$started = New-Object System.Collections.Generic.List[object]
function New-Junction([string]$Link, [string]$Target) {
    New-Item -ItemType Junction -Path $Link -Value $Target | Out-Null
    $junctions.Add($Link)
}

try {
    New-Item -ItemType Directory -Force -Path $scratch | Out-Null
    Initialize-EsNative

    # ---------------------------------------------------------------- guard
    Write-Host 'Profile guard'
    $docs = [Environment]::GetFolderPath('MyDocuments')
    Check 'refuses a path under Documents' (Refuses { Assert-EsSafeInstancePath (Join-Path $docs 'KSA-Test') })
    Check 'refuses Documents itself' (Refuses { Assert-EsSafeInstancePath $docs })
    Check "refuses a '..' route into Documents" (Refuses { Assert-EsSafeInstancePath (Join-Path $docs '..\Documents\My Games\Kitten Space Agency') })
    Check 'accepts a sibling whose name only starts with Documents' (-not (Refuses { Assert-EsSafeInstancePath ($docs.TrimEnd('\') + '2\KSA-Test') }))
    Check 'accepts a folder named Documents elsewhere' (-not (Refuses { Assert-EsSafeInstancePath (Join-Path $scratch 'Documents\profile') }))
    Check 'refuses a drive root' (Refuses { Assert-EsSafeInstancePath 'C:\' })
    Check 'refuses the game install' (Refuses { Assert-EsSafeInstancePath (Join-Path $script:EsDefaultGameDir 'x') })
    Check 'accepts the default test profile' (-not (Refuses { Assert-EsSafeInstancePath $script:EsDefaultInstance }))

    # A scratch stand-in for Documents: protected for this run only.
    $protected = Join-Path $scratch 'ProtectedFolderWithALongName'
    New-Item -ItemType Directory -Force -Path (Join-Path $protected 'inner') | Out-Null
    $script:EsExtraProtectedRoots = @($protected)
    $link = Join-Path $scratch 'innocent-link'
    New-Junction $link $protected
    Check 'Resolve-EsRealPath follows a junction' ((Resolve-EsRealPath (Join-Path $link 'inner\new')) -ieq (Join-Path $protected 'inner\new')) (Resolve-EsRealPath (Join-Path $link 'inner\new'))
    Check 'refuses a junction into a protected folder' (Refuses { Assert-EsSafeInstancePath (Join-Path $link 'profile') })
    Check 'refuses the junction itself' (Refuses { Assert-EsSafeInstancePath $link })

    $short = $null
    try { $short = (New-Object -ComObject Scripting.FileSystemObject).GetFolder($protected).ShortPath } catch { }
    if ($short -and ($short -ine $protected)) {
        Check "refuses an 8.3 name of a protected folder ($short)" (Refuses { Assert-EsSafeInstancePath (Join-Path $short 'profile') })
    } else {
        Write-Host '  skip  8.3 short names are off on this volume'
    }

    # ---------------------------------------------------------------- install into a junction
    Write-Host 'Install guard'
    $profileDir = Join-Path $scratch 'profile'
    New-Item -ItemType Directory -Force -Path (Join-Path $profileDir 'mods') | Out-Null
    Write-EsTextFile (Join-Path $profileDir $script:EsMarkerName) "selftest`n"
    $elsewhere = Join-Path $scratch 'elsewhere\Foo'
    New-Item -ItemType Directory -Force -Path $elsewhere | Out-Null
    Write-EsTextFile (Join-Path $elsewhere 'keep.txt') 'must survive'
    New-Junction (Join-Path $profileDir 'mods\Foo') $elsewhere
    $src = Join-Path $scratch 'src\Foo'
    New-Item -ItemType Directory -Force -Path $src | Out-Null
    Write-EsTextFile (Join-Path $src 'mod.toml') "name = `"Foo`"`n"
    Check 'Install-EsTestMod refuses a mods\<id> junction' (Refuses { Install-EsTestMod -InstancePath $profileDir -ModDir $src })
    Check 'the junction target is untouched' (Test-Path -LiteralPath (Join-Path $elsewhere 'keep.txt'))
    $src2 = Join-Path $scratch 'src\Bar'
    New-Item -ItemType Directory -Force -Path $src2 | Out-Null
    Write-EsTextFile (Join-Path $src2 'mod.toml') "name = `"Bar`"`n"
    $id = Install-EsTestMod -InstancePath $profileDir -ModDir $src2
    Check 'Install-EsTestMod installs a normal mod' (($id -eq 'Bar') -and (Test-Path -LiteralPath (Join-Path $profileDir 'mods\Bar\mod.toml')))

    # ---------------------------------------------------------------- manifest sync
    Write-Host 'Manifest sync'
    $syncProfile = Join-Path $scratch 'sync'
    foreach ($m in @('Listed', 'Unlisted', 'EarthStreamDriver')) {
        New-Item -ItemType Directory -Force -Path (Join-Path $syncProfile "mods\$m") | Out-Null
        Write-EsTextFile (Join-Path $syncProfile "mods\$m\mod.toml") "name = `"$m`"`n"
    }
    New-Item -ItemType Directory -Force -Path (Join-Path $syncProfile 'mods\NoToml') | Out-Null
    $content = Join-Path $scratch 'game\Content'
    foreach ($m in @('Core', 'ContentExtra')) {
        New-Item -ItemType Directory -Force -Path (Join-Path $content $m) | Out-Null
        Write-EsTextFile (Join-Path $content "$m\mod.toml") "name = `"$m`"`n"
    }
    Write-EsTextFile (Join-Path $content 'manifest.toml') "[[mods]]`nid = `"Core`"`nenabled = true`n"
    Write-EsTextFile (Join-Path $syncProfile 'manifest.toml') "[[mods]]`nid = `"Core`"`nenabled = true`n`n[[mods]]`nid = `"listed`"`nenabled = true`n`n[[mods]]`nid = `"Gone`"`nenabled = true`n"
    $before = Read-EsManifest (Join-Path $syncProfile 'manifest.toml')
    $after = Sync-EsManifest -InstancePath $syncProfile -Enable @('EarthStreamDriver') -ContentDir $content
    $map = @{}
    foreach ($e in $after) { $map[$e.Id] = $e.Enabled }
    Check 'Core first and on' ($after[0].Id -eq 'Core' -and $after[0].Enabled)
    Check 'listed mod keeps its state under the folder''s exact case' ($map.ContainsKey('Listed') -and $map['Listed'])
    Check 'unlisted folder added, disabled' ($map.ContainsKey('Unlisted') -and -not $map['Unlisted'])
    Check 'Content folder outside the game''s own manifest added, disabled' ($map.ContainsKey('ContentExtra') -and -not $map['ContentExtra'])
    Check 'driver enabled' ($map['EarthStreamDriver'] -eq $true)
    Check 'missing mod dropped, folder without mod.toml ignored' (-not $map.ContainsKey('Gone') -and -not $map.ContainsKey('NoToml'))
    $changes = @(Compare-EsManifest $before $after)
    Check 'changes are reported' (($changes -contains '+Unlisted (off)') -and ($changes -contains '-Gone')) ($changes -join ', ')
    $again = Sync-EsManifest -InstancePath $syncProfile -Enable @('EarthStreamDriver') -ContentDir $content
    Check 'a second sync changes nothing' (@(Compare-EsManifest $after $again).Count -eq 0)

    # ---------------------------------------------------------------- process tree
    Write-Host 'Process tree'
    $hidden = [Diagnostics.ProcessWindowStyle]::Hidden
    $parent = Start-Process -FilePath 'powershell.exe' -WindowStyle $hidden -PassThru -ArgumentList @(
        '-NoProfile', '-Command', "Start-Process -FilePath ping.exe -ArgumentList '-n','60','127.0.0.1' -WindowStyle Hidden; Start-Sleep -Seconds 60")
    $started.Add($parent)
    $bystander = Start-Process -FilePath 'ping.exe' -ArgumentList '-n', '60', '127.0.0.1' -WindowStyle $hidden -PassThru
    $started.Add($bystander)
    $tree = @()
    for ($i = 0; $i -lt 40 -and $tree.Count -lt 2; $i++) {
        Start-Sleep -Milliseconds 250
        $tree = @(Get-EsProcessTree $parent.Id | Where-Object { $_.Name -ne 'conhost.exe' })
    }
    Check 'tree has the process and its child' ($tree.Count -ge 2 -and ($tree | Where-Object { $_.Name -eq 'ping.exe' })) (($tree | ForEach-Object { "$($_.Name):$($_.Id)" }) -join ' ')
    Check 'tree lists the child before the root' ($tree.Count -ge 2 -and $tree[-1].Id -eq $parent.Id)
    Check 'tree does not include the bystander' (-not ($tree | Where-Object { $_.Id -eq $bystander.Id }))
    $childIds = @($tree | Where-Object { $_.Id -ne $parent.Id } | ForEach-Object { $_.Id })
    $killedList = @(Stop-EsProcessTree $parent.Id)
    Start-Sleep -Milliseconds 500
    Check 'root killed' ($null -eq (Get-Process -Id $parent.Id -ErrorAction SilentlyContinue)) ($killedList -join ', ')
    Check 'child killed' (@($childIds | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }).Count -eq 0)
    Check 'bystander still running' ($null -ne (Get-Process -Id $bystander.Id -ErrorAction SilentlyContinue))

    # ---------------------------------------------------------------- console sink
    Write-Host 'Console sink and shared files'
    $logPath = Join-Path $scratch 'sink.log'
    $sink = New-Object EarthStreamTest.LineSink($logPath, '[EarthStream.Driver]', [string[]]@('orphaned mod'))
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'cmd.exe'
    $psi.Arguments = '/c echo hello& echo [EarthStream.Driver] step: wait for game& echo Found local orphaned mod Foo 1>&2'
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $sink.Attach($p)
    $p.WaitForExit()
    Start-Sleep -Milliseconds 300
    Check 'sink counted the lines' ($sink.LineCount -eq 3) "($($sink.LineCount))"
    Check 'sink kept the last driver line' ($sink.LastMarkedLine -like '*step: wait for game*')
    Check 'sink flagged the orphaned-mod line from stderr' (@($sink.Flagged()).Count -eq 1 -and $sink.Flagged()[0].StartsWith('[stderr] '))
    Check 'console log is readable while the sink is open' ((Read-EsSharedText $logPath) -like '*hello*')
    $sink.Dispose()

    $held = Join-Path $scratch 'held.json'
    $writer = New-Object IO.FileStream($held, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes('{"status":"running","step":"wait for game"}')
        $writer.Write($bytes, 0, $bytes.Length)
        $writer.Flush()
        Copy-EsSharedFile $held (Join-Path $scratch 'held-copy.json')
        Check 'copies a file another process still writes' ((Get-Content -LiteralPath (Join-Path $scratch 'held-copy.json') -Raw) -like '*running*')
    } catch {
        Check 'copies a file another process still writes' $false $_.Exception.Message
    } finally {
        $writer.Dispose()
    }
    $r = Read-EsDriverResult $held
    Check 'reads driver-result.json' ($r -and (Get-EsProp $r 'step') -eq 'wait for game')
    Check 'missing driver-result.json reads as null' ($null -eq (Read-EsDriverResult (Join-Path $scratch 'nope.json')))
    $own = @(Get-EsWindows @($PID))
    Check 'window probe runs' ($null -ne $own)

    # ---------------------------------------------------------------- scenarios
    Write-Host 'Scenarios'
    $doc = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'scenarios.json') -Raw | ConvertFrom-Json
    $smoke = @($doc.scenarios | Where-Object { $_.name -eq 'smoke' })
    Check 'scenarios.json has smoke with one pose' ($smoke.Count -eq 1 -and @($smoke[0].poses).Count -eq 1)
}
catch {
    $script:Failures++
    Write-Host "  FAIL  unexpected: $($_.Exception.Message) $($_.InvocationInfo.PositionMessage)"
}
finally {
    foreach ($p in $started) { try { if (-not $p.HasExited) { $p.Kill() } } catch { } }
    # Unlink junctions first (Directory.Delete without recursion removes only the link), so the
    # recursive delete below can never reach through one.
    foreach ($j in $junctions) { try { if (Test-Path -LiteralPath $j) { [IO.Directory]::Delete($j, $false) } } catch { Write-Host "could not unlink $j : $($_.Exception.Message)" } }
    $leftLinks = @()
    if (Test-Path -LiteralPath $scratch) {
        $leftLinks = @(Get-ChildItem -LiteralPath $scratch -Recurse -Force -Attributes ReparsePoint -ErrorAction SilentlyContinue)
    }
    if ($leftLinks.Count -eq 0) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
    else { Write-Host "Left $scratch in place: it still holds links ($($leftLinks.FullName -join ', '))." }
}

Write-Host ''
Write-Host "$($script:Checks - $script:Failures)/$($script:Checks) checks passed"
if ($script:Failures -gt 0) { exit 1 }
exit 0
