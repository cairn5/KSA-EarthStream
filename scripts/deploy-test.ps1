<#
.SYNOPSIS
    Copies built mod folders into the EarthStream test profile and enables them in its manifest.

.DESCRIPTION
    Each -ModDir must be a ready mod folder (mod.toml plus DLLs/content), for example the worktree's
    mod\ (EarthStream) or driver-mod\ (EarthStreamDriver, staged by building
    src\EarthStream.Driver). The folder lands at <profile>\mods\<id>, where <id> is the 'name' in its
    mod.toml (KSA uses the folder name as the mod id), replacing any older copy completely.

    Safety: the target must be a profile made by new-test-profile.ps1 (marker file) and must not be
    under Documents or the game install. Paths are compared in full after resolving junctions,
    symbolic links and 8.3 names, so none of them can route a deploy into the real profile; a mods    or mods\<id> that is itself a link is refused. The game must not be running (it would hold the
    DLLs open).

.PARAMETER ModDir
    One or more built mod folders.

.PARAMETER ModId
    Override the mod id (folder name) when deploying a single folder.

.PARAMETER InstancePath
    Test profile. Default: %USERPROFILE%\KSA-TexProfile.

.PARAMETER Disable
    Mod ids to switch off in the manifest (they stay installed).

.PARAMETER GameDir
    Game install; its Content\ mod folders are listed in the manifest too, so none pops a dialog.

.PARAMETER SafeMode
    'true' or 'false': sets safeMode in the [EarthStream] table of the DEPLOYED EarthStream mod.toml
    (the worktree's mod\mod.toml has false). Imagery runs need 'false'.

.PARAMETER Set
    More [EarthStream] keys for the deployed copy, as key=value (repeatable or comma-separated), e.g.
    -Set "pyramid=D:\KSAData\pyramid_blend","debugMode=level". true/false and numbers stay bare;
    anything else is written as a literal string.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "pyramid=D:\KSAData\pyramid_blend"
#>
param(
    [Parameter(Mandatory = $true)][string[]]$ModDir,
    [string]$ModId = '',
    [string]$InstancePath = (Join-Path $env:USERPROFILE 'KSA-TexProfile'),
    [string[]]$Disable = @(),
    [string]$GameDir = 'C:\Program Files\Ahwoo\Games\Kitten Space Agency',
    [ValidateSet('', 'true', 'false')][string]$SafeMode = '',
    [string[]]$Set = @()
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'EarthStreamTest.Common.ps1')

try {
    if ($ModId -and $ModDir.Count -ne 1) { throw '-ModId can only be used with a single -ModDir.' }
    $full = Assert-EsTestProfile $InstancePath
    Assert-EsGameNotRunning 'deploy into the test profile'

    # Parse the key edits before touching anything, so a bad -Set fails the deploy up front.
    $pairs = [ordered]@{}
    # ValidateSet ignores case: write the TOML boolean in lower case ('False' would not parse).
    if ($SafeMode) { $pairs['safeMode'] = $SafeMode.ToLowerInvariant() }
    foreach ($item in $Set) {
        foreach ($kv in ($item -split ',')) {
            if (-not $kv.Trim()) { continue }
            $eq = $kv.IndexOf('=')
            if ($eq -lt 1) { throw "-Set expects key=value, got '$kv'." }
            $pairs[$kv.Substring(0, $eq).Trim()] = ConvertTo-EsTomlValue $kv.Substring($eq + 1)
        }
    }

    $enabled = @()
    foreach ($dir in $ModDir) {
        $id = Install-EsTestMod -InstancePath $full -ModDir $dir -ModId $ModId
        $enabled += $id
        Write-Host "Deployed $dir -> $full\mods\$id"
    }
    # Test flights keep their own page cache: a differing build drops pages from the one the game plays with.
    if ($enabled -contains 'EarthStream' -and -not $pairs.Contains('cacheRoot') -and (Test-Path 'D:\KSAData')) {
        $pairs['cacheRoot'] = ConvertTo-EsTomlValue 'D:\KSAData\cache_test'
    }
    if ($pairs.Count -gt 0) {
        if ($enabled -notcontains 'EarthStream') { throw "-SafeMode / -Set need the EarthStream mod (.\mod) among -ModDir." }
        $toml = Join-Path $full 'mods\EarthStream\mod.toml'
        foreach ($line in (Set-EsModTomlKeys -TomlPath $toml -Table 'EarthStream' -Pairs $pairs)) {
            Write-Host "Deployed mod.toml: $line"
        }
    }
    $entries = Sync-EsManifest -InstancePath $full -Enable $enabled -Disable $Disable -ContentDir (Join-Path $GameDir 'Content')
    Write-Host "Manifest: $((($entries | ForEach-Object { if ($_.Enabled) { $_.Id } else { "$($_.Id) (off)" } }) -join ', '))"
    exit 0
}
catch {
    Write-Host "deploy-test failed: $($_.Exception.Message)"
    exit 2
}
