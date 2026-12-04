param(
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $Output
)

$ErrorActionPreference = 'Stop'
$version = & "$PSScriptRoot/Get-ReleaseVersion.ps1" $Tag
$outputPath = (New-Item -ItemType Directory -Force $Output).FullName
$stage = [IO.Directory]::CreateTempSubdirectory('evebc-publish-')
Push-Location "$PSScriptRoot/../.."
try {
    $publish = Join-Path $stage.FullName 'publish'
    dotnet publish src/EveBoardComputer/EveBoardComputer.csproj `
        --configuration Release --runtime win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none "-p:Version=$version" --output $publish
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed' }

    Copy-Item README.md, LICENSE, packaging/COPYING, NOTICE.md, CHANGELOG.md $publish
    $zipName = 'eve-board-computer-win-x64.zip'
    $zip = Join-Path $outputPath $zipName
    Compress-Archive -Path "$publish/*" -DestinationPath $zip -Force
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $zipName`n" | Set-Content "$zip.sha256" -NoNewline

    $bundle = $stage.CreateSubdirectory('mcpb').FullName
    Copy-Item "$publish/eve-board-computer.exe", "$publish/eve-board-computer-mcp.exe", `
        "$publish/appsettings.json", "$publish/NOTICE.md", LICENSE, "$publish/COPYING" $bundle
    Copy-Item src/EveBoardComputer/Assets/app-256.png "$bundle/icon.png"
    (Get-Content packaging/mcpb/manifest.json -Raw).Replace('"0.0.0"', "`"$version`"") | Set-Content "$bundle/manifest.json"
    $bundleZip = Join-Path $stage.FullName 'eve-board-computer.zip'
    Compress-Archive -Path "$bundle/*" -DestinationPath $bundleZip
    $bundleName = 'eve-board-computer.mcpb'
    $mcpb = Join-Path $outputPath $bundleName
    Move-Item $bundleZip $mcpb -Force
    $mhash = (Get-FileHash -LiteralPath $mcpb -Algorithm SHA256).Hash.ToLowerInvariant()
    "$mhash  $bundleName`n" | Set-Content "$mcpb.sha256" -NoNewline

    $server = Get-Content server.json -Raw | ConvertFrom-Json
    $server.version = $version
    $server.packages[0].identifier = "$env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/releases/download/$Tag/$bundleName"
    $server.packages[0].fileSha256 = $mhash
    $server | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $outputPath 'server.json')
    Get-ChildItem $outputPath | Select-Object Name, Length
} finally {
    Pop-Location
    $stage.Delete($true)
}
