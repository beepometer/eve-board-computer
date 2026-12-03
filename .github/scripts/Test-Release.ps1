param(
    [string] $WindowsZip = 'eve-board-computer-win-x64.zip',
    [string] $Bundle = 'eve-board-computer.mcpb',
    [string] $RegistryManifest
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

function Test-Launcher($Executable, $WorkingDirectory) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.WorkingDirectory = $WorkingDirectory
    $info.Environment['EVEBC_DATA'] = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(45))
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.AutoFlush = $true
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"Release smoke test","version":"1"}}}')
        $init = $process.StandardOutput.ReadLineAsync($timeout.Token).AsTask().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($init.id -ne 1 -or $init.result.protocolVersion -ne '2025-06-18') { throw 'MCP initialize failed' }
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"ping"}')
        $ping = $process.StandardOutput.ReadLineAsync($timeout.Token).AsTask().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($ping.id -ne 2 -or $null -eq $ping.result -or $ping.error) { throw 'MCP ping failed' }
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":3,"method":"tools/list"}')
        $tools = $process.StandardOutput.ReadLineAsync($timeout.Token).AsTask().GetAwaiter().GetResult() | ConvertFrom-Json
        if ($tools.id -ne 3 -or $tools.error -or 'eve_computer' -notin $tools.result.tools.name) { throw 'MCP tools/list failed' }
        $process.StandardInput.Close()
        $process.WaitForExitAsync($timeout.Token).GetAwaiter().GetResult() | Out-Null
        if ($process.ExitCode -ne 0) { throw "MCP launcher exited with $($process.ExitCode) ($($stderr.GetAwaiter().GetResult()))" }
    } finally {
        if (-not $process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit()
        }
        $process.Dispose()
        $timeout.Dispose()
    }
}

Assert-ReleaseTagValidation
if ($RegistryManifest) {
    $server = Get-Content -LiteralPath $RegistryManifest -Raw | ConvertFrom-Json
    $version = & "$PSScriptRoot/Get-ReleaseVersion.ps1"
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
    $cwd = $temp.CreateSubdirectory('working directory').FullName
    foreach ($archive in @($WindowsZip, $Bundle)) {
        $folder = Join-Path $temp.FullName ([IO.Path]::GetExtension($archive).TrimStart('.'))
        [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $archive).Path, $folder)
        foreach ($name in @('LICENSE', 'COPYING', 'NOTICE.md', 'ABYSS-ROOMS-LICENSE.txt')) {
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
        Test-Launcher (Join-Path $folder $launcher) $cwd
        Write-Host "Validated $archive"
    }
} finally { $temp.Delete($true) }
