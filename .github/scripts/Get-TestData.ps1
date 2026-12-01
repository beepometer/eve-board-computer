param([switch] $SdeOnly)

$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:RUNNER_TEMP 'evebc-fixtures'
New-Item -ItemType Directory -Force $folder | Out-Null

function Download($Url, $File) {
    curl.exe --fail --location --retry 3 --silent --show-error --output $File $Url
    if ($LASTEXITCODE -ne 0) { throw "Fixture download failed for $Url" }
}

$build = 3754864
$archive = Join-Path $folder 'sde.zip'
Download "https://data.everef.net/ccp/sde/2026/eve-online-static-data-${build}-jsonl.zip" $archive
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $reader = [IO.StreamReader]::new($zip.GetEntry('_sde.jsonl').Open())
    try {
        $builds = while ($null -ne ($line = $reader.ReadLine())) {
            if ($line.Trim()) { ($line | ConvertFrom-Json).buildNumber }
        }
        if ($build -notin $builds) { throw 'Unexpected SDE build' }
    } finally { $reader.Dispose() }
} finally { $zip.Dispose() }
"EVEBC_SDE_ZIP=$archive" >> $env:GITHUB_ENV

if ($SdeOnly) { return }
$csv = Join-Path $folder 'system_static.csv'
Download 'https://raw.githubusercontent.com/exodus4d/pathfinder/62dc991760e3d0bfde078affde20a3fcc6ed2360/export/csv/system_static.csv' $csv
# This revision uses the effect-table layout read by WormholeData.
$wormholes = 'https://raw.githubusercontent.com/wormholesystems/wormholesystems/2209e82e4de9ba294a3a8d08c931089e47e6e7d0/data/static'
foreach ($table in @('wormhole_systems.json', 'wormholes.json', 'wormhole_effects.json', 'signatures.json')) {
    Download "$wormholes/$table" (Join-Path $folder $table)
}
"EVEBC_WORMHOLES_CSV=$csv" >> $env:GITHUB_ENV
"EVEBC_WORMHOLES_DIR=$folder" >> $env:GITHUB_ENV
