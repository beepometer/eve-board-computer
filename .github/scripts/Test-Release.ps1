param(
    [string] $WindowsZip = 'eve-board-computer-win-x64.zip',
    [string] $Bundle = 'eve-board-computer.mcpb',
    [string] $RegistryManifest,
    [string] $Tag = $env:GITHUB_REF_NAME,
    [string] $Screenshots
)

$ErrorActionPreference = 'Stop'

function Assert-ReleaseTagValidation {
    $versionScript = "$PSScriptRoot/Get-ReleaseVersion.ps1"
    if ((& $versionScript 'v1.2.3') -cne '1.2.3') { throw 'Valid release version rejected' }
    foreach ($tag in @('v1.2', 'v01.2.3', 'v1.2.3"extra', "v1.2.3`n", 'V1.2.3')) {
        $rejected = $false
        try { & $versionScript $tag | Out-Null } catch { $rejected = $true }
        if (-not $rejected) { throw 'Invalid release tag accepted' }
    }
}

Assert-ReleaseTagValidation
if ($RegistryManifest) {
    $server = Get-Content -LiteralPath $RegistryManifest -Raw | ConvertFrom-Json
    $version = & "$PSScriptRoot/Get-ReleaseVersion.ps1" $Tag
    $bundleName = Split-Path -Leaf $Bundle
    $url = "$env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/releases/download/v$version/$bundleName"
    $hash = (Get-FileHash -LiteralPath $Bundle -Algorithm SHA256).Hash.ToLowerInvariant()
    $package = $server.packages[0]
    if ($server.version -cne $version -or $package.registryType -cne 'mcpb' -or
        $package.identifier -cne $url -or $package.fileSha256 -cne $hash -or $package.transport.type -cne 'stdio') {
        throw 'MCP registry metadata does not match the release tag and bundle'
    }
}

$temp = [IO.Directory]::CreateTempSubdirectory('evebc-release-')
try {
    foreach ($archive in @($WindowsZip, $Bundle)) {
        $folder = Join-Path $temp.FullName ([IO.Path]::GetExtension($archive).TrimStart('.'))
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        $assetName = Split-Path -Leaf $archive
        if ((Get-Content -LiteralPath "$archive.sha256" -Raw).Trim() -cne "$hash  $assetName") {
            throw "Invalid checksum for $archive"
        }
        [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $archive).Path, $folder)
        foreach ($name in @('LICENSE', 'COPYING', 'NOTICE.md')) {
            if (-not (Test-Path -LiteralPath (Join-Path $folder $name) -PathType Leaf)) { throw "$name missing from $archive" }
        }
        $copying = Get-Content -LiteralPath (Join-Path $folder 'COPYING') -Raw
        if (-not $copying.Contains('GNU GENERAL PUBLIC LICENSE') -or -not $copying.Contains('Version 3, 29 June 2007')) {
            throw "GPL-3.0 text missing from $archive"
        }
        $notice = Get-Content -LiteralPath (Join-Path $folder 'NOTICE.md') -Raw
        foreach ($source in @('EVE Ref', 'Fuzzwork', 'Pyfa', 'fit-alias-sources.json')) {
            if (-not $notice.Contains($source)) { throw "$source attribution missing from $archive" }
        }
        $launcher = 'eve-board-computer-mcp.exe'
        if ($archive -eq $Bundle) {
            $manifest = Get-Content -LiteralPath (Join-Path $folder 'manifest.json') -Raw | ConvertFrom-Json
            if ($manifest.license -cne 'GPL-3.0-or-later') { throw 'Incorrect binary license in the bundle manifest' }
            $launcher = $manifest.server.entry_point
            if ($manifest.server.mcp_config.command -cne ('${__dirname}/' + $launcher)) {
                throw 'The manifest MCP command and entry point differ'
            }
        }
        $smoke = @('--executable', (Join-Path $folder 'eve-board-computer.exe'), '--launcher', (Join-Path $folder $launcher))
        if ($Screenshots) { $smoke += @('--screenshots', (Join-Path $Screenshots $assetName)) }
        python "$PSScriptRoot/Smoke-Package.py" @smoke
        if ($LASTEXITCODE -ne 0) { throw "Smoke test failed for $archive" }
        Write-Host "Validated $archive"
    }
} finally { $temp.Delete($true) }
