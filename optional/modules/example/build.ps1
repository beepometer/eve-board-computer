# Build this module and install it into the board computer's data folder.
# In Settings > Diagnostics > Modules, approve Example, turn on "Enable on restart", then restart the app.
$ErrorActionPreference = 'Stop'
$name = 'Example'
$data = if ($env:EVEBC_DATA) { $env:EVEBC_DATA } else { Join-Path $env:LOCALAPPDATA 'EVE Board Computer' }
$target = Join-Path $data "modules\$name"
dotnet build "$PSScriptRoot\$name.csproj" -c Release -o "$PSScriptRoot\bin\out"
New-Item -ItemType Directory -Force $target | Out-Null
# The module and any libraries it ships (never the module API: the app shares its own copy).
# Every DLL in the folder is part of what you approve.
Get-ChildItem "$PSScriptRoot\bin\out\*.dll" |
    Where-Object Name -ne 'EveBoardComputer.Modules.Abstractions.dll' |
    Copy-Item -Destination $target -Force
Write-Host "Installed to $target"
