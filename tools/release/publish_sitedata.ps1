<#
.SYNOPSIS
    Uploads the launch sites' baked data as a GitHub pre-release, for CI to build the release from, and pins it.

.DESCRIPTION
    The release zip carries each launch site's ground plate, plants, pads and building sets. They are baked on this
    PC into the data root and are too big for git (one ground plate is 179 MB; GitHub refuses files over 100 MB). So
    they are kept as one zip on a release of their own, tagged sitedata-<yyyyMMdd>, and tools\release\sitedata.json
    names that release and the zip's SHA-256. CI (build\ci\fetch-sitedata.ps1) downloads it, checks the SHA-256 and
    packs the mod release around it with tools\release\pack_release.ps1.

    Run this after rebaking a site, then commit tools\release\sitedata.json in a PR. Its CI run builds the new zip.

    The release is a pre-release, never Latest, and its tag does not start with "v": the Borea listing's
    tag_prefix = "v" keeps it out of the mod's versions.

.PARAMETER DataRoot
    Where the sites are read from: <DataRoot>\sitegen and <DataRoot>\buildings. Defaults to EARTHSTREAM_DATA, then
    D:\KSAData.

.PARAMETER SitegenRoot
    Where sitegen\<site> is read from instead, e.g. a staging root with freshly packed plates. Default DataRoot.

.PARAMETER Tag
    Default sitedata-<yyyyMMdd>, with -2, -3 ... when that is taken.

.PARAMETER NoUpload
    Pack and print the SHA-256 only.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\release\publish_sitedata.ps1
#>
param(
    [string]$DataRoot = $env:EARTHSTREAM_DATA,
    [string]$SitegenRoot = '',
    [string]$Tag = '',
    [switch]$NoUpload
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$pin = Join-Path $PSScriptRoot 'sitedata.json'
$slug = 'cairn5/KSA-EarthStream'
if (-not $DataRoot) { $DataRoot = 'D:\KSAData' }

function Test-TagTaken([string]$Name) {
    # gh's "not found" goes to stderr, which Windows PowerShell makes an error under "Stop": the exit code decides.
    $ErrorActionPreference = 'Continue'
    & gh api "repos/$slug/git/ref/tags/$Name" --silent 2>$null
    if ($LASTEXITCODE -eq 0) { return $true }
    & gh release view $Name --repo $slug --json tagName 2>$null | Out-Null
    return $LASTEXITCODE -eq 0
}

if (-not $Tag) {
    $base = 'sitedata-' + (Get-Date -Format 'yyyyMMdd')
    $Tag = $base
    for ($n = 2; -not $NoUpload -and (Test-TagTaken $Tag); $n++) { $Tag = "$base-$n" }
}
elseif (-not $NoUpload -and (Test-TagTaken $Tag)) { throw "$Tag is taken. A site data release is never replaced: use a new tag." }
if ($Tag -like 'v*') { throw "A site data tag must not start with 'v', or Borea reads it as a version of the mod." }

$asset = "EarthStream-$Tag.zip"
$out = Join-Path ([IO.Path]::GetTempPath()) "earthstream-$Tag"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$pack = @{ DataRoot = $DataRoot; OutDir = $out; Name = $asset; SiteDataOnly = $true }
if ($SitegenRoot) { $pack.SitegenRoot = $SitegenRoot }
& (Join-Path $PSScriptRoot 'pack_release.ps1') @pack
$zip = Join-Path $out $asset
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$asset  $sha"
if ($NoUpload) { return }

$commit = (& git -C $repo rev-parse HEAD).Trim()
$notes = @"
Baked launch-site data that CI packs into the EarthStream release: each site's ground plate, plants and pads
(sitegen\<site>) and its building sets (buildings\<set>). Not a release of the mod: install EarthStream from a v* release.

Made by tools/release/publish_sitedata.ps1 at $commit. SHA-256 of ${asset}: ``$sha``
"@
& gh release create $Tag $zip --repo $slug --target $commit --title "Site data $Tag" --notes $notes --prerelease --latest=false
if ($LASTEXITCODE) { throw "Creating the release $Tag failed." }

[ordered]@{ tag = $Tag; asset = $asset; sha256 = $sha } | ConvertTo-Json | Set-Content -LiteralPath $pin -Encoding ascii
"Pinned $Tag in $pin. Commit it in a PR: its CI run packs the release from this data."
Remove-Item -LiteralPath $out -Recurse -Force
