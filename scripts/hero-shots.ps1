<#
.SYNOPSIS
    Takes the hero shots for the repository's pages: every scenario of scenarios-hero.json, one game start each.

.DESCRIPTION
    Deploys the built mod and test driver to the test profile (never Documents), runs the scenarios one after the other
    with run-windowed.ps1, and copies every picture into one folder. A scenario that fails does not stop the others.

    It starts the game and takes over the screen: each run needs Oliver's go-ahead (README.md). Build first:
        dotnet build EarthStream.slnx -p:DeployToMods=false

.PARAMETER Only
    Scenario names to run, comma-separated. Default: all, in the order of the file.

.PARAMETER SkipDeploy
    Use the copy that is already in the test profile.

.PARAMETER TimeoutSec
    Limit for each game start. A first visit to a city fetches and bakes its pages, so leave room.

.PARAMETER List
    Print the scenarios and their shots, and start nothing.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\hero-shots.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\hero-shots.ps1 -SkipDeploy -Only hero-canyon-afternoon,hero-cape
#>
param(
    [string]$Only = '',
    [switch]$SkipDeploy,
    [ValidateRange(60, 7200)][int]$TimeoutSec = 1500,
    [string]$OutRoot = 'D:\KSAData\screens',
    [switch]$List
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$scenarioFile = Join-Path $PSScriptRoot 'scenarios-hero.json'

$all = @((Get-Content -LiteralPath $scenarioFile -Raw -Encoding UTF8 | ConvertFrom-Json).scenarios)
$chosen = $all
if ($Only) {
    $names = @($Only -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $unknown = @($names | Where-Object { $all.name -notcontains $_ })
    if ($unknown) { Write-Host "No scenario named $($unknown -join ', '). There are: $($all.name -join ', ')"; exit 2 }
    $chosen = @($all | Where-Object { $names -contains $_.name })
}
if ($List) {
    foreach ($s in $chosen) { Write-Host ("{0}: {1}" -f $s.name, ($s.poses.name -join ', ')) }
    exit 0
}

if (-not $SkipDeploy) {
    & (Join-Path $PSScriptRoot 'deploy-test.ps1') -ModDir (Join-Path $repo 'mod'), (Join-Path $repo 'driver-mod') -SafeMode false
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$gallery = Join-Path $OutRoot "$stamp-hero-shots"
New-Item -ItemType Directory -Force -Path $gallery | Out-Null

$failed = @()
foreach ($s in $chosen) {
    Write-Host "== $($s.name): $($s.poses.Count) shot(s)"
    $started = Get-Date
    & (Join-Path $PSScriptRoot 'run-windowed.ps1') -Scenario $s.name -ScenarioFile $scenarioFile -TimeoutSec $TimeoutSec -OutRoot $OutRoot
    $code = $LASTEXITCODE
    if ($code) { $failed += "$($s.name) (exit $code)" }
    # The run's own folder, with the report and logs, stays as it is.
    $run = Get-ChildItem -LiteralPath $OutRoot -Directory -Filter "*-$($s.name)" |
        Where-Object { $_.CreationTime -ge $started.AddSeconds(-2) } | Sort-Object CreationTime | Select-Object -Last 1
    if ($run) { Get-ChildItem -LiteralPath $run.FullName -Filter '??-*.png' | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $gallery ($_.Name.Substring(3))) } }
    # 4: a game is already running. The others would be refused too.
    if ($code -eq 4) { break }
}

Write-Host "Pictures: $gallery ($(@(Get-ChildItem -LiteralPath $gallery -Filter *.png).Count) of $(($chosen | ForEach-Object { $_.poses.Count } | Measure-Object -Sum).Sum))"
if ($failed) { Write-Host "Not clean: $($failed -join '; ')"; exit 1 }
exit 0
