<#
.SYNOPSIS
    Creates (or refreshes) the dedicated EarthStream KSA test profile, by default
    C:\Users\<you>\KSA-TexProfile. Never touches Documents\My Games\Kitten Space Agency.

.DESCRIPTION
    A KSA "profile" is the folder the game treats as Documents\My Games\Kitten Space Agency: it holds
    settings.toml, manifest.toml, mods\, logs\, saves\ and exports\screenshots\. StarMap redirects
    the game to another folder through the STARMAP_INSTANCE_PATH environment variable (or a
    '-InstancePath <dir>' argument), which run-windowed.ps1 sets for the game process only.

    This script:
      - creates the folder layout and a marker file (deploy-test.ps1 and run-windowed.ps1 refuse
        folders without it);
      - writes settings.toml for unattended windowed runs: Windowed 1920x1080, no welcome popup, no
        changelog, no update check, no system-selection screen (the game boots straight into a new
        Sandbox game in Sol), and no warp-stop conditions that would interrupt a scripted time warp;
      - copies the mod folders given with -Mods into mods\ and writes manifest.toml with Core plus
        those mods enabled. Every folder under mods\ gets a manifest entry, since an unlisted mod
        makes the game and StarMap stop at a confirm dialog.

    An existing settings.toml is kept unless -ResetSettings is given, so hand-tuned graphics
    settings survive a refresh. The first boot of a new profile rebuilds the Vulkan pipeline
    cache and is noticeably slower.

.PARAMETER InstancePath
    Profile folder. Default: %USERPROFILE%\KSA-TexProfile.

.PARAMETER Mods
    Built mod folders to copy in and enable (each must contain mod.toml), for example
    ...\streaming-engine\mod and ...\streaming-engine\driver-mod.

.PARAMETER Width
.PARAMETER Height
    Window size (default 1920x1080).

.PARAMETER ResetSettings
    Rewrite settings.toml even if it exists.

.PARAMETER GameDir
    Game install, used to read the game version for settings.toml and to list its Content\ mod
    folders in the manifest.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\new-test-profile.ps1 -Mods .\driver-mod
#>
param(
    [string]$InstancePath = (Join-Path $env:USERPROFILE 'KSA-TexProfile'),
    [string[]]$Mods = @(),
    [ValidateRange(640, 7680)][int]$Width = 1920,
    [ValidateRange(480, 4320)][int]$Height = 1080,
    [switch]$ResetSettings,
    [string]$GameDir = 'C:\Program Files\Ahwoo\Games\Kitten Space Agency'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

function Get-GameVersionString([string]$Dir) {
    # settings.toml stores VersionInfo.Current.VersionString ("v2026.12.7.6067"); a mismatch only
    # queues the changelog, which displayChangelogOnChange=false suppresses anyway.
    $dll = Join-Path $Dir 'KSA.dll'
    if (-not (Test-Path -LiteralPath $dll)) { return '' }
    return 'v' + (Get-Item -LiteralPath $dll).VersionInfo.FileVersion
}

function New-SettingsToml([int]$W, [int]$H, [string]$Version) {
    # Only the keys that matter for unattended runs; the game fills every other key with its
    # default and rewrites the file in its own layout on first start.
    return @"
[display]
width = $W
height = $H
posX = 0
posY = 32
mode = "Windowed"
alwaysOnTop = false
vsync = false
fpslimit = 60

[interface]
welcomePopup = false

[simulation]
warpStopProbePowerLow = false
warpStopProbeControlLost = false
warpStopLifeSupportLow = false
warpStopKittenCondition = false
warpStopNearLethalRadiation = false

[system]
selectSystemOnStart = false
displayChangelogOnChange = false
checkForUpdates = false
lastSystemId = "Sol"
lastVersion = "$Version"
startGameType = "Sandbox"
startRadiation = false
startLifeSupport = false
startRequireSignal = false
"@
}

try {
    $full = Assert-EsSafeInstancePath $InstancePath
    $marker = Join-Path $full $script:EsMarkerName

    if ((Test-Path -LiteralPath $full) -and -not (Test-Path -LiteralPath $marker)) {
        $existing = @(Get-ChildItem -LiteralPath $full -Force)
        if ($existing.Count -gt 0) {
            throw "$full exists, is not empty and was not made by this script. Pick another -InstancePath or empty it yourself."
        }
    }
    Assert-EsGameNotRunning 'change the test profile'

    foreach ($sub in @('', 'mods', 'logs', 'saves', 'Vehicles', 'exports\screenshots')) {
        New-Item -ItemType Directory -Force -Path (Join-Path $full $sub) | Out-Null
    }
    Write-EsTextFile $marker ("EarthStream test profile, created $((Get-Date).ToString('u')) by scripts\new-test-profile.ps1.`n" +
        "Launch with STARMAP_INSTANCE_PATH=$full (scripts\run-windowed.ps1 does this).`n")

    $settings = Join-Path $full 'settings.toml'
    if ($ResetSettings -or -not (Test-Path -LiteralPath $settings)) {
        Write-EsTextFile $settings (New-SettingsToml $Width $Height (Get-GameVersionString $GameDir))
        Write-Host "Wrote $settings (Windowed ${Width}x${Height}, no popups, boots into Sandbox/Sol)."
    } else {
        Write-Host "Kept the existing $settings (pass -ResetSettings to rewrite it)."
    }

    $enabled = @()
    foreach ($m in $Mods) {
        $id = Install-EsTestMod -InstancePath $full -ModDir $m
        $enabled += $id
        Write-Host "Installed $m -> $full\mods\$id"
    }
    $entries = Sync-EsManifest -InstancePath $full -Enable $enabled -ContentDir (Join-Path $GameDir 'Content')
    Write-Host "Manifest: $((($entries | ForEach-Object { if ($_.Enabled) { $_.Id } else { "$($_.Id) (off)" } }) -join ', '))"
    Write-Host ""
    Write-Host "Test profile ready: $full"
    Write-Host "Next: scripts\deploy-test.ps1 -ModDir <built mod folder>, then scripts\run-windowed.ps1 -Scenario <name>."
    exit 0
}
catch {
    Write-Host "new-test-profile failed: $($_.Exception.Message)"
    exit 2
}
