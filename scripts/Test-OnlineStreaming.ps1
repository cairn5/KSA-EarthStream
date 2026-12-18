# Run from this release checkout with PowerShell. Never reuse a profile or clear an existing cache.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
# The newest release zip in out/ (EarthStream-<version>.zip, beside its .sha256).
$zip = (Get-ChildItem (Join-Path $root 'out') -Filter 'EarthStream-*.zip' | Sort-Object LastWriteTime | Select-Object -Last 1).FullName
if (-not $zip) { throw 'No EarthStream-<version>.zip in out/.' }
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne ((Get-Content "$zip.sha256" -Raw) -split '\s+')[0]) { throw 'Release checksum mismatch.' }
Add-Type -AssemblyName System.Net.Http
$client = [System.Net.Http.HttpClient]::new()
$client.DefaultRequestHeaders.UserAgent.ParseAdd('EarthStream-mod/0.1')
$client.Timeout = [TimeSpan]::FromSeconds(15)
try {
    foreach ($url in 'https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/ESA_WorldCover_10m_2021_v200_N24W099_Map.tif','https://planetarycomputer.microsoft.com/api/stac/v1','https://stac.overturemaps.org/catalog.json') {
        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get,$url)
        $response = $null
        try {
            if ($url.EndsWith('.tif')) { $request.Headers.Range = [System.Net.Http.Headers.RangeHeaderValue]::new(0,15) }
            $response = $client.SendAsync($request,[System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
            [void]$response.EnsureSuccessStatusCode()
            if ($url.EndsWith('.tif') -and [int]$response.StatusCode -ne 206) { throw 'Imagery byte ranges unavailable' }
            if ($response.Content.ReadAsStreamAsync().GetAwaiter().GetResult().ReadByte() -lt 0) { throw 'Empty response' }
        } catch {
            $reason = $_.Exception.GetBaseException().Message
            if ($request.RequestUri.Host -eq 'stac.overturemaps.org') {
                Write-Warning "Overture catalogue unavailable ($reason). Continuing the imagery test. Streamed roads and buildings may be missing."
            } else {
                throw "Cannot read $url. No flight started. $reason"
            }
        }
        finally { if ($response) { $response.Dispose() }; $request.Dispose() }
    }
} finally { $client.Dispose() }
# Keep native texture paths short even with the prepared manifest hash.
$run = Join-Path $env:USERPROFILE ("ES-Test-" + [guid]::NewGuid().ToString('N').Substring(0,10))
$p = Join-Path $run 'profile'
New-Item -ItemType Directory -Path $run | Out-Null
& "$root/scripts/new-test-profile.ps1" -InstancePath $p -Mods "$root/driver-mod"
if ($LASTEXITCODE) { throw 'Profile setup failed.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($entry in $archive.Entries) {
        if ((Join-Path "$p/mods" $entry.FullName).Length -ge 260) { throw "Test path too long for native texture loading." }
    }
} finally { $archive.Dispose() }
Expand-Archive -LiteralPath $zip -DestinationPath "$p/mods"
Add-Content "$p/manifest.toml" '
[[mods]]
id = "EarthStream"
enabled = true
'
foreach ($item in 'cache','mod.local.toml','user-settings.json') {
    if (Test-Path "$p/mods/EarthStream/$item") { throw "Unexpected $item in test profile." }
}
Set-Content "$p/mods/EarthStream/mod.local.toml" -Value '[EarthStream]','cacheRoot = "cache"' -Encoding ascii
Write-Host "Test files under $run"
& "$root/scripts/run-windowed.ps1" -InstancePath $p -OutRoot "$run/shots" -Scenario ondemand-starbase -TimeoutSec 1200
if ($LASTEXITCODE) { throw 'Flight did not complete. See the driver log.' }
if (Select-String -Path "$run/shots/*/starmap.log" -Pattern 'Buildings: materials: .*could not be read') {
    Write-Warning 'A building texture could not be loaded. Check starmap.log.'
}
$report = Get-Content "$run/shots/*/driver-result.json" -Raw | ConvertFrom-Json
$report.shots | Select-Object pose,onDemandIdle,onDemandStatus | Format-List
foreach ($layer in 'ondemand_s2','ondemand_aerial') {
    $pages = @(Get-ChildItem "$p/mods/EarthStream/cache/pages/$layer" -Filter *.espg -Recurse -File -ErrorAction SilentlyContinue)
    Write-Host "$layer wrote $($pages.Count) pages"
    if (!$pages.Count -or !(($report.shots.onDemandStatus -join ' ') -match ($layer + ':[^;]*fetched [0-9.]*[1-9][0-9.]* MB'))) {
        throw "Could not verify downloads and page writes for $layer. Check the counters."
    }
}
Write-Host 'Both imagery layers downloaded data and wrote pages. Inspect the screenshots for gaps and seams.'
