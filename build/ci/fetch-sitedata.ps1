<#
.SYNOPSIS
    Downloads the launch-site data that tools/release/sitedata.json pins, checks its SHA-256 and unpacks it as a data
    root (sitegen/<site>, buildings/<set>) for tools/release/pack_release.ps1.

.DESCRIPTION
    The data is a zip on a pre-release of this repository (tools/release/publish_sitedata.ps1 makes it). Needs gh and
    GH_TOKEN with read access to the repository's releases.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Destination,
    [string]$Repository = $env:GITHUB_REPOSITORY
)

$ErrorActionPreference = 'Stop'
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\..\tools\release\sitedata.json') -Raw | ConvertFrom-Json
if (-not $pin.tag -or -not $pin.asset -or $pin.sha256 -notmatch '^[0-9a-f]{64}$') { throw 'tools/release/sitedata.json is incomplete.' }
if (-not $Repository) { $Repository = 'cairn5/KSA-EarthStream' }

$download = Join-Path ([IO.Path]::GetTempPath()) "sitedata-download"
New-Item -ItemType Directory -Force -Path $download | Out-Null
& gh release download $pin.tag --repo $Repository --pattern $pin.asset --dir $download --clobber
if ($LASTEXITCODE) { throw "Downloading $($pin.asset) from $($pin.tag) failed." }
$zip = Join-Path $download $pin.asset
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($sha -ne $pin.sha256) { throw "$($pin.asset) has SHA-256 $sha, but tools/release/sitedata.json pins $($pin.sha256)." }

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
Expand-Archive -LiteralPath $zip -DestinationPath $Destination -Force
Remove-Item -LiteralPath $zip -Force
"Site data $($pin.tag) ($sha) unpacked into $Destination."
