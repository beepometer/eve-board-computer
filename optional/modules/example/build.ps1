# Build this module and install it into the board computer's data folder.
# Then switch on "Load optional modules" (board computer window, Data page) and restart the app.
$ErrorActionPreference = 'Stop'
$name = 'Example'
$data = if ($env:EVEBC_DATA) { $env:EVEBC_DATA } else { Join-Path $env:LOCALAPPDATA 'EVE Board Computer' }
$target = Join-Path $data "modules\$name"
dotnet build "$PSScriptRoot\$name.csproj" -c Release -o "$PSScriptRoot\bin\out"
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item "$PSScriptRoot\bin\out\$name.dll" $target -Force
Write-Host "Installed to $target"
