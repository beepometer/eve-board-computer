# Adds (or removes with -Remove) a Windows startup entry that runs the EVE board computer
# hidden at logon (conhost --headless: no console window). Re-run after publishing to a new folder.
param(
    [string]$Exe = 'C:\Tools\eve-mcp-server\publish-v9\eve-mcp-server.exe',
    [switch]$Remove
)
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'EVE Board Computer.lnk'
if ($Remove) {
    Remove-Item $lnk -ErrorAction SilentlyContinue
    Get-CimInstance Win32_Process -Filter "Name='eve-mcp-server.exe'" | Where-Object { $_.CommandLine -match '--computer' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    "Removed startup entry and stopped the standalone board computer."
    return
}
if (-not (Test-Path $Exe)) { throw "Not found: $Exe" }
$shell = New-Object -ComObject WScript.Shell
$s = $shell.CreateShortcut($lnk)
$s.TargetPath = "$env:WINDIR\System32\conhost.exe"
$s.Arguments = "--headless `"$Exe`" --computer"
$s.WorkingDirectory = Split-Path $Exe
$s.Description = 'EVE board computer: voice intel and alerts'
$s.Save()
Start-Process -FilePath $lnk
"Installed: $lnk (started now; runs at every logon)."
