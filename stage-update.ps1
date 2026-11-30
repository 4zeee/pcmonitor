# Copies the freshly built publish\PCMonitor.exe into the Program Files install's update folder (needs admin).
# The running app then offers "Restart to update".
$ErrorActionPreference = 'Stop'
$dest = 'C:\Program Files\PCMonitor\update'
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'publish\PCMonitor.exe') $dest -Force
Write-Host "Staged $((Get-Item (Join-Path $dest 'PCMonitor.exe')).VersionInfo.FileVersion)"
