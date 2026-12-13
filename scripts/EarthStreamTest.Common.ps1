# Shared helpers for the EarthStream test-profile scripts (new-test-profile.ps1, deploy-test.ps1,
# run-windowed.ps1). Dot-source it; it defines functions only and changes nothing on load.
# Written for Windows PowerShell 5.1 as well as PowerShell 7.
#
# How KSA picks its profile folder (verified against the decompiled 2026.12.7.6067 build and
# StarMap 0.5.4): KSA itself always uses Documents\My Games\Kitten Space Agency
# (KSA.Constants.DocumentsFolderPath). StarMap.Core's DocumentsPathOverride prefixes that getter and
# returns the value after a '-InstancePath' command-line argument, else the STARMAP_INSTANCE_PATH
# environment variable. Everything profile-relative follows it: settings.toml, manifest.toml, mods\,
# logs\, saves\, exports\screenshots\, PipelineCache.bin.

Set-StrictMode -Version 2.0

$script:EsDefaultInstance = Join-Path $env:USERPROFILE 'KSA-TexProfile'
$script:EsDefaultGameDir = 'C:\Program Files\Ahwoo\Games\Kitten Space Agency'
$script:EsMarkerName = '.earthstream-test-profile'
$script:EsUtf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Get-EsFullPath([string]$Path) {
    return [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
}

function Test-EsPathUnder([string]$Path, [string]$Root) {
    if ([string]::IsNullOrWhiteSpace($Root)) { return $false }
    $p = (Get-EsFullPath $Path) + '\'
    $r = (Get-EsFullPath $Root) + '\'
    return $p.StartsWith($r, [StringComparison]::OrdinalIgnoreCase)
}

# Refuses any instance path that could be Oliver's real profile or the game install. Several checks
# on purpose: Documents can be redirected (OneDrive), so the known folder, the literal segment and the
# KSA profile name are each enough to refuse.
function Assert-EsSafeInstancePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'No instance path given.' }
    $full = Get-EsFullPath $Path
    if ($full.Length -le 3) { throw "Refusing a drive root as a game profile: $full" }

    $docs = [Environment]::GetFolderPath('MyDocuments')
    if (Test-EsPathUnder $full $docs) { throw "Refusing $full : it is under Documents ($docs). The test profile must live elsewhere." }
    if ($full -match '(?i)\\Documents(\\|$)') { throw "Refusing $full : it contains a Documents folder." }
    if ($full -match '(?i)\\My Games\\Kitten Space Agency(\\|$)') { throw "Refusing $full : that is the game's default profile location." }
    if (Test-EsPathUnder $full $script:EsDefaultGameDir) { throw "Refusing $full : it is inside the game install." }
    if (Test-EsPathUnder $full ${env:ProgramFiles}) { throw "Refusing $full : it is under Program Files." }
    return $full
}

# The marker file proves a folder was made by new-test-profile.ps1, so deploy/run never write into an
# arbitrary folder someone mistyped.
function Assert-EsTestProfile([string]$InstancePath) {
    $full = Assert-EsSafeInstancePath $InstancePath
    if (-not (Test-Path -LiteralPath (Join-Path $full $script:EsMarkerName))) {
        throw "$full is not an EarthStream test profile (no $script:EsMarkerName). Create it with scripts\new-test-profile.ps1 first."
    }
    return $full
}

# Game processes that could hold the profile or the deployed DLLs. StarMap hosts KSA in-process, so
# a modded run shows up as StarMap; a plain launch as KSA.
function Get-EsGameProcesses {
    return @(Get-Process -Name 'StarMap', 'KSA' -ErrorAction SilentlyContinue)
}

function Assert-EsGameNotRunning([string]$Action) {
    $running = @(Get-EsGameProcesses)
    if ($running.Count -gt 0) {
        $list = ($running | ForEach-Object { "$($_.ProcessName).exe pid $($_.Id)" }) -join ', '
        throw "The game is running ($list). Close it before you $Action."
    }
}

# Property of a ConvertFrom-Json object, or $null when absent (strict mode throws on a missing one,
# and the driver omits null fields).
function Get-EsProp($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return $prop.Value
}

function Write-EsTextFile([string]$Path, [string]$Text) {
    # UTF-8 without BOM, like the game's own writers (Set-Content -Encoding utf8 adds a BOM in 5.1).
    [IO.File]::WriteAllText($Path, $Text, $script:EsUtf8NoBom)
}

# The mod id is the folder name under mods\. Prefer the 'name' in mod.toml (our mods keep the two
# equal), fall back to the source folder's own name.
function Get-EsModId([string]$ModDir) {
    $toml = Join-Path $ModDir 'mod.toml'
    if (-not (Test-Path -LiteralPath $toml)) { throw "$ModDir has no mod.toml, so it is not a KSA mod folder." }
    foreach ($line in [IO.File]::ReadAllLines($toml)) {
        $t = $line.Trim()
        if ($t.StartsWith('[')) { break }  # only top-level keys
        if ($t -match '^name\s*=\s*"([^"]+)"') { return $Matches[1] }
    }
    return Split-Path -Leaf (Get-EsFullPath $ModDir)
}

function Assert-EsModId([string]$Id) {
    if ([string]::IsNullOrWhiteSpace($Id) -or $Id -in @('.', '..') -or $Id -match '[\\/]' -or
        $Id.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw "'$Id' is not usable as a mod folder name."
    }
}

# manifest.toml as the game writes it (ModManifest.Save): repeated [[mods]] tables with id and enabled.
function Read-EsManifest([string]$Path) {
    $entries = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $Path)) { return ,$entries }
    $current = $null
    foreach ($line in [IO.File]::ReadAllLines($Path)) {
        $t = $line.Trim()
        if ($t -eq '' -or $t.StartsWith('#')) { continue }
        if ($t -eq '[[mods]]') {
            $current = [pscustomobject]@{ Id = ''; Enabled = $true }
            $entries.Add($current)
            continue
        }
        if ($null -eq $current) { continue }
        if ($t -match '^id\s*=\s*"([^"]*)"') { $current.Id = $Matches[1] }
        elseif ($t -match '^enabled\s*=\s*(true|false)') { $current.Enabled = ($Matches[1] -eq 'true') }
    }
    $clean = New-Object System.Collections.Generic.List[object]
    foreach ($e in $entries) { if ($e.Id) { $clean.Add($e) } }
    return ,$clean
}

function Write-EsManifest([string]$Path, $Entries) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($e in $Entries) {
        [void]$sb.Append("[[mods]]`n")
        [void]$sb.Append("id = `"$($e.Id)`"`n")
        [void]$sb.Append("enabled = $(([string]$e.Enabled).ToLowerInvariant())`n`n")
    }
    Write-EsTextFile $Path $sb.ToString()
}

# Brings manifest.toml in line with the mods folder:
# - Core first and enabled;
# - every mod folder listed, because the game flags an unlisted folder as "new", and a new mod pops a
#   blocking confirm dialog (KSA ConfirmMods, StarMap ConfirmRestart) that would stall a scripted run;
# - the ids in -Enable switched on, those in -Disable off, other existing entries keep their state and
#   unlisted folders are added disabled;
# - entries whose folder is gone are dropped (the game would drop them with a warning anyway).
function Sync-EsManifest([string]$InstancePath, [string[]]$Enable = @(), [string[]]$Disable = @()) {
    $manifestPath = Join-Path $InstancePath 'manifest.toml'
    $modsDir = Join-Path $InstancePath 'mods'
    $old = Read-EsManifest $manifestPath

    $folders = @()
    if (Test-Path -LiteralPath $modsDir) {
        $folders = @(Get-ChildItem -LiteralPath $modsDir -Directory |
            Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'mod.toml') } |
            ForEach-Object { $_.Name })
    }

    $result = New-Object System.Collections.Generic.List[object]
    $result.Add([pscustomobject]@{ Id = 'Core'; Enabled = $true })
    $seen = @{ 'core' = $true }

    foreach ($e in $old) {
        $key = $e.Id.ToLowerInvariant()
        if ($seen.ContainsKey($key)) { continue }
        $folder = $folders | Where-Object { $_ -ieq $e.Id } | Select-Object -First 1
        if (-not $folder) { continue }
        $seen[$key] = $true
        $result.Add([pscustomobject]@{ Id = $folder; Enabled = $e.Enabled })
    }
    foreach ($f in $folders) {
        $key = $f.ToLowerInvariant()
        if ($seen.ContainsKey($key)) { continue }
        $seen[$key] = $true
        $result.Add([pscustomobject]@{ Id = $f; Enabled = $false })
    }

    foreach ($id in $Enable) {
        $hit = $result | Where-Object { $_.Id -ieq $id } | Select-Object -First 1
        if (-not $hit) { throw "Cannot enable '$id': there is no mods\$id folder with a mod.toml in $InstancePath." }
        $hit.Enabled = $true
    }
    foreach ($id in $Disable) {
        if ($id -ieq 'Core') { throw 'Core cannot be disabled.' }
        $hit = $result | Where-Object { $_.Id -ieq $id } | Select-Object -First 1
        if ($hit) { $hit.Enabled = $false }
    }

    Write-EsManifest $manifestPath $result
    return ,$result
}

# Copies a built mod folder to <instance>\mods\<id>, replacing an older copy completely so no stale
# DLL survives. Returns the id.
function Install-EsTestMod([string]$InstancePath, [string]$ModDir, [string]$ModId = '') {
    if (-not (Test-Path -LiteralPath $ModDir -PathType Container)) { throw "Mod folder not found: $ModDir" }
    $source = Get-EsFullPath $ModDir
    if (-not $ModId) { $ModId = Get-EsModId $source }
    Assert-EsModId $ModId
    if ($ModId -ieq 'Core') { throw "Refusing to install a mod named Core." }
    if (@(Get-ChildItem -LiteralPath $source -Filter '*.dll' -File).Count -eq 0) {
        Write-Host "Note: $source has no DLL (content-only mod?)."
    }

    $modsDir = Join-Path $InstancePath 'mods'
    $target = Join-Path $modsDir $ModId
    if ((Test-EsPathUnder $target $source) -or (Test-EsPathUnder $source $target)) {
        throw "Source $source and target $target overlap."
    }
    New-Item -ItemType Directory -Force -Path $modsDir | Out-Null
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse -Force

    $stamp = @(
        $source,
        "deployed = $((Get-Date).ToUniversalTime().ToString('u'))",
        '# Written by EarthStream deploy-test.ps1. The first line is the folder this copy came from.'
    ) -join "`n"
    Write-EsTextFile (Join-Path $target '.deployed-from') ($stamp + "`n")
    return $ModId
}
