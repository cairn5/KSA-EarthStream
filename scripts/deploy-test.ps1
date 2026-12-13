<#
.SYNOPSIS
    Copies built mod folders into the EarthStream test profile and enables them in its manifest.

.DESCRIPTION
    Each -ModDir must be a ready mod folder (mod.toml plus DLLs/content), for example the worktree's
    mod\ (EarthStream) or driver-mod\ (EarthStreamDriver, staged by building
    src\EarthStream.Driver). The folder lands at <profile>\mods\<id>, where <id> is the 'name' in its
    mod.toml (KSA uses the folder name as the mod id), replacing any older copy completely.

    Safety: the target must be a profile made by new-test-profile.ps1 (marker file), must not be under
    Documents or the game install, and the game must not be running (it would hold the DLLs open).

.PARAMETER ModDir
    One or more built mod folders.

.PARAMETER ModId
    Override the mod id (folder name) when deploying a single folder.

.PARAMETER InstancePath
    Test profile. Default: %USERPROFILE%\KSA-TexProfile.

.PARAMETER Disable
    Mod ids to switch off in the manifest (they stay installed).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod
#>
param(
    [Parameter(Mandatory = $true)][string[]]$ModDir,
    [string]$ModId = '',
    [string]$InstancePath = (Join-Path $env:USERPROFILE 'KSA-TexProfile'),
    [string[]]$Disable = @()
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

try {
    if ($ModId -and $ModDir.Count -ne 1) { throw '-ModId can only be used with a single -ModDir.' }
    $full = Assert-EsTestProfile $InstancePath
    Assert-EsGameNotRunning 'deploy into the test profile'

    $enabled = @()
    foreach ($dir in $ModDir) {
        $id = Install-EsTestMod -InstancePath $full -ModDir $dir -ModId $ModId
        $enabled += $id
        Write-Host "Deployed $dir -> $full\mods\$id"
    }
    $entries = Sync-EsManifest -InstancePath $full -Enable $enabled -Disable $Disable
    Write-Host "Manifest: $((($entries | ForEach-Object { if ($_.Enabled) { $_.Id } else { "$($_.Id) (off)" } }) -join ', '))"
    exit 0
}
catch {
    Write-Host "deploy-test failed: $($_.Exception.Message)"
    exit 2
}
