<#
.SYNOPSIS
    Builds the EarthStream release zip with the launch sites: the mod folder plus each site's ground plate, plants,
    pads and building sets, under EarthStream\Sites.

.DESCRIPTION
    Run locally, on the machine that holds the site data. CI cannot: the data is not in Git (about 0.9 GB, most of it
    binary), so attach the zip to the GitHub release by hand.

    The zip holds one folder, EarthStream, to unpack into a profile's mods folder:

        EarthStream\                       the mod as the build leaves mod\: EarthStream's own four DLLs and the
                                           tracked content (mod.toml, Shaders, Ground, Biomes, Meshes, Textures ...)
        EarthStream\Sites\sitegen\<site>\  site.esmat, plants.esmk, pads.json           (tools\buildings\sitegen)
        EarthStream\Sites\buildings\<set>\ manifest.json, tiles\, materials\ and the one prepared\v<n>\<key>\ the
                                           mod reads (PreparedFolder: the first 16 hex digits of manifest.json's
                                           SHA-256, v3 then v2 then v1, with ground\layer.json and
                                           materials\materials.json in it)

    Left out on purpose: mod.local.toml, user-settings.json, logs and any cache; .pdb and .deps.json; other DLLs in
    mod\ (the game's own must never ship); building reports, CSVs, review pictures, previews (*.jpg), trim\ (the
    texturing tool's source tiles, which the mod does not read) and older prepared hashes.

    Every source is only read. Plates are checked (header, size, SHA-256) before they go in.

.PARAMETER DataRoot
    Where the installed site data is read from: <DataRoot>\sitegen and <DataRoot>\buildings. Defaults to EARTHSTREAM_DATA, then D:\KSAData.

.PARAMETER SitegenRoot
    Where sitegen\<site> is read from instead, e.g. a staging root with freshly packed plates. Default DataRoot.

.PARAMETER OutDir
    Where the zip (and its .sha256) go. Default <DataRoot>\release.

.PARAMETER Sites
    Ground plates to include. Default lc39a, starbase.

.PARAMETER BuildingSets
    Building sets to include. Default lc39a, starbase_merged2.

.PARAMETER Name
    Zip file name. Default EarthStream-sites-<yyyyMMdd>.zip.

.PARAMETER SiteDataOnly
    Pack only the launch-site data, laid out as a data root (sitegen\<site>, buildings\<set>), for the site data
    release that CI builds from (tools\release\publish_sitedata.ps1). No mod files, no DLLs.

.PARAMETER Build
    Build src\EarthStream (Release, no deploy) first. Without it mod\ is taken as it is, and must hold the DLLs.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\release\pack_release.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\release\pack_release.ps1 -SitegenRoot D:\KSAData\work\sites-next -OutDir D:\KSAData\release
#>
param(
    [string]$DataRoot = $env:EARTHSTREAM_DATA,
    [string]$SitegenRoot = '',
    [string]$OutDir = '',
    [string[]]$Sites = @('lc39a', 'starbase'),
    [string[]]$BuildingSets = @('lc39a', 'starbase_merged2'),
    [string]$Name = '',
    [switch]$SiteDataOnly,
    [switch]$Build
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$modDir = Join-Path $repo 'mod'
if (-not $DataRoot) { $DataRoot = 'D:\KSAData' }
if (-not $OutDir) { $OutDir = Join-Path $DataRoot 'release' }
if (-not $SitegenRoot) { $SitegenRoot = $DataRoot }
if (-not $Name) { $Name = '{0}-{1}.zip' -f ($(if ($SiteDataOnly) { 'EarthStream-sitedata' } else { 'EarthStream-sites' }), (Get-Date -Format 'yyyyMMdd')) }
# Where the site data goes in the zip: under the mod's Sites folder, or at the top for a site data zip.
$sitesTarget = if ($SiteDataOnly) { '' } else { 'EarthStream\Sites\' }
$ownDlls = 'EarthStream.dll', 'EarthStream.Core.dll', 'EarthStream.Predict.dll', 'EarthStream.Bake.dll'

if ($Build -and -not $SiteDataOnly) {
    & dotnet build (Join-Path $repo 'src\EarthStream\EarthStream.csproj') -c Release -p:DeployToMods=false
    if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)." }
}

# --- what goes in: a list of (source file, path in the zip) -------------------------------------------------
$entries = New-Object System.Collections.Generic.List[object]
function Add-Entry([string]$Source, [string]$Target) {
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) { throw "Missing $Source" }
    $entries.Add([pscustomobject]@{ Source = $Source; Target = ($Target -replace '\\', '/') })
}
function Add-Tree([string]$Folder, [string]$Target, [string[]]$Skip = @()) {
    if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "Missing $Folder" }
    $root = (Resolve-Path -LiteralPath $Folder).Path.TrimEnd('\')
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
        $relative = $file.FullName.Substring($root.Length + 1)
        if ($Skip | Where-Object { $relative -like $_ }) { continue }
        Add-Entry $file.FullName (Join-Path $Target $relative)
    }
}

# The mod, filtered as a release build packs it.
if (-not $SiteDataOnly) {
$newestSource = Get-ChildItem (Join-Path $repo 'src') -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | Sort-Object LastWriteTime | Select-Object -Last 1
foreach ($dll in $ownDlls) {
    $path = Join-Path $modDir $dll
    if (-not (Test-Path -LiteralPath $path)) { throw "mod\$dll is missing: build src\EarthStream first (or pass -Build)." }
    if ((Get-Item -LiteralPath $path).LastWriteTime -lt $newestSource.LastWriteTime) {
        Write-Warning "mod\$dll is older than $($newestSource.FullName): rebuild (or pass -Build) if that change belongs in the release."
    }
    Add-Entry $path "EarthStream\$dll"
}
Add-Tree $modDir 'EarthStream' -Skip @('*.dll', '*.pdb', '*.deps.json', '.gitignore', 'mod.local.toml', 'user-settings.json',
                                        '*.log', 'cache\*', 'Sites\*')
}

# Ground plates, plants and pads. A plate must be whole: header, size and SHA-256 of its layers.
function Test-Plate([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $reader = New-Object System.IO.BinaryReader($stream)
        $magic = [System.Text.Encoding]::ASCII.GetString($reader.ReadBytes(4))
        $version = $reader.ReadInt32(); $side = $reader.ReadInt32(); $layers = $reader.ReadInt32()
        if ($magic -ne 'ESMT' -or $version -ne 3 -or $side -ne 8192 -or $layers -ne 2) { throw "$Path is not a version 3 site plate." }
        [long]$blocks = 0
        for ($s = $side; ; $s = [int]($s / 2)) { $b = [Math]::Max(1, [int]($s / 4)); $blocks += [long]$b * $b; if ($s -eq 1) { break } }
        $payload = 2 * 16 * $blocks
        if ($stream.Length -ne 64 + $payload + 32) { throw "$Path is incomplete." }
        $stream.Position = 64
        $sha = [System.Security.Cryptography.SHA256]::Create()
        $buffer = New-Object byte[] (1MB); [long]$left = $payload
        while ($left -gt 0) {
            $n = $stream.Read($buffer, 0, [int][Math]::Min($buffer.Length, $left))
            if ($n -le 0) { throw "$Path ended early." }
            [void]$sha.TransformBlock($buffer, 0, $n, $null, 0); $left -= $n
        }
        [void]$sha.TransformFinalBlock($buffer, 0, 0)
        $stored = $reader.ReadBytes(32)
        if ([Convert]::ToBase64String($stored) -ne [Convert]::ToBase64String($sha.Hash)) { throw "$Path fails its SHA-256." }
    }
    finally { $stream.Dispose() }
}
foreach ($site in $Sites) {
    $folder = Join-Path $SitegenRoot "sitegen\$site"
    Test-Plate (Join-Path $folder 'site.esmat')
    foreach ($file in 'site.esmat', 'plants.esmk', 'pads.json') {
        Add-Entry (Join-Path $folder $file) "${sitesTarget}sitegen\$site\$file"
    }
}

# Building sets: the set itself (the mod's fallback) and the one prepared folder it reads.
$noPreviews = @('*.jpg')
foreach ($set in $BuildingSets) {
    $dir = Join-Path $DataRoot "buildings\$set"
    $target = "${sitesTarget}buildings\$set"
    $manifest = Join-Path $dir 'manifest.json'
    Add-Entry $manifest "$target\manifest.json"
    Add-Tree (Join-Path $dir 'tiles') "$target\tiles"
    Add-Tree (Join-Path $dir 'materials') "$target\materials" -Skip $noPreviews
    $hash = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToUpperInvariant()
    # The release always names it by the short key (src\EarthStream.Core\Buildings\PreparedFolder.cs): the full
    # hash put the deepest texture paths over Windows' 260-character limit on long mod folders. A data root
    # prepared before the key was shortened still has full-hash folders; they are packed under the short name.
    $key = $hash.Substring(0, 16)
    $prepared = $null
    foreach ($v in 'v3', 'v2', 'v1') {
        foreach ($folderName in $key, $hash) {
            $candidate = Join-Path $dir "prepared\$v\$folderName"
            if (Test-Path -LiteralPath (Join-Path $candidate 'ground\layer.json')) { $prepared = $candidate; $version = $v; break }
        }
        if ($prepared) { break }
    }
    if (-not $prepared -or -not (Test-Path -LiteralPath (Join-Path $prepared 'materials\materials.json'))) {
        throw "$set has no complete prepared folder for its manifest ($hash)."
    }
    $inner = "$target\prepared\$version\$key"
    Add-Entry (Join-Path $prepared 'manifest.json') "$inner\manifest.json"
    foreach ($sub in 'tiles', 'materials', 'ground') { Add-Tree (Join-Path $prepared $sub) "$inner\$sub" -Skip $noPreviews }
}

# Windows' texture and file APIs stop at 259 characters. A mods folder can be long: Borea's is
# C:\Users\<name>\AppData\Local\Borea\Instances\<guid>\mods\, 87 characters for a five-letter name. Allow
# 120 for it, so nothing under EarthStream\ may be longer than 139.
$installRootBudget = 120
$longest = $entries | ForEach-Object {
    $installed = if ($SiteDataOnly) { "EarthStream/Sites/$($_.Target)" } else { $_.Target }
    [pscustomobject]@{ Path = $installed; Length = $installed.Length }
} | Sort-Object Length -Descending | Select-Object -First 1
if ($longest -and $longest.Length -gt 259 - $installRootBudget) {
    throw "$($longest.Path) is $($longest.Length) characters: in a $installRootBudget-character mods folder it passes Windows' 260-character path limit, where the game cannot open it."
}

$forbidden = $entries | Where-Object { $_.Target -match '(^|/)(mod\.local\.toml|user-settings\.json)$|(^|/)cache/' }
if ($forbidden) { throw "Refusing to pack: $($forbidden.Target -join ', ')" }

# --- write ----------------------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$zipPath = Join-Path (Resolve-Path $OutDir).Path $Name
$partPath = "$zipPath.part"
if (Test-Path -LiteralPath $partPath) { Remove-Item -LiteralPath $partPath -Force }
$zip = [System.IO.Compression.ZipFile]::Open($partPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($e in $entries) {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $e.Source, $e.Target,
            [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
finally { $zip.Dispose() }
Move-Item -LiteralPath $partPath -Destination $zipPath -Force
$digest = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$zipPath.sha256" -Value "$digest *$Name" -Encoding ascii

[long]$raw = ($entries | ForEach-Object { (Get-Item -LiteralPath $_.Source).Length } | Measure-Object -Sum).Sum
'{0}: {1} files, {2:N0} MB unpacked, {3:N0} MB zipped' -f $zipPath, $entries.Count, ($raw / 1MB), ((Get-Item $zipPath).Length / 1MB)
$entries | Group-Object { ($_.Target -split '/')[0..([Math]::Min(3, ($_.Target -split '/').Count - 2))] -join '/' } |
    Sort-Object Name | ForEach-Object {
        [long]$bytes = ($_.Group | ForEach-Object { (Get-Item -LiteralPath $_.Source).Length } | Measure-Object -Sum).Sum
        '  {0,-60} {1,5} files {2,8:N1} MB' -f $_.Name, $_.Count, ($bytes / 1MB)
    }
