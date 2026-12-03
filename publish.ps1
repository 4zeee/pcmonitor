# Builds the release: a self-contained PC Monitor (no .NET install needed) and a portable zip of it.
#   powershell -ExecutionPolicy Bypass -File publish.ps1
# Output: dist\PCMonitor\ (the app folder, with PresentMon in tools), dist\PCMonitor-<version>-win-x64.zip, and the single exe with its .sig
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

[xml]$proj = Get-Content PCMonitor.csproj
$version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$out = Join-Path $PSScriptRoot 'dist\PCMonitor'
$zip = Join-Path $PSScriptRoot "dist\PCMonitor-$version-win-x64.zip"

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# PresentMon for FPS (Intel, MIT licence) goes in the zip's tools folder with its licence, so FPS works out of the box.
# Pinned to the version the app's own download uses, and only used if it matches the SHA-256 in Install.cs.
$pmVer = ([regex]'Version = "([\d.]+)"').Match((Get-Content Install.cs -Raw)).Groups[1].Value
$pmSha = ([regex]'Sha256 = "([0-9a-f]{64})"').Match((Get-Content Install.cs -Raw)).Groups[1].Value
$cache = Join-Path $PSScriptRoot 'dist\cache'
New-Item -ItemType Directory -Force $cache | Out-Null
$pmExe = Join-Path $cache "PresentMon-$pmVer-x64.exe"
if (-not (Test-Path $pmExe)) {
    Invoke-WebRequest -UseBasicParsing "https://github.com/GameTechDev/PresentMon/releases/download/v$pmVer/PresentMon-$pmVer-x64.exe" -OutFile $pmExe
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/GameTechDev/PresentMon/v$pmVer/LICENSE.txt" -OutFile (Join-Path $cache "PresentMon-LICENSE.txt")
}
if ((Get-FileHash $pmExe -Algorithm SHA256).Hash -ne $pmSha) { Remove-Item $pmExe; throw "PresentMon download doesn't match the pinned SHA-256" }
New-Item -ItemType Directory -Force (Join-Path $out 'tools') | Out-Null
Copy-Item $pmExe, (Join-Path $cache 'PresentMon-LICENSE.txt') (Join-Path $out 'tools')

# Quick check before packing: the logic self-tests must pass.
$report = Join-Path $env:TEMP "pcmonitor-selftest.txt"
$p = Start-Process (Join-Path $out 'PCMonitor.exe') -ArgumentList '--selftest', "`"$report`"" -Wait -PassThru
if ($p.ExitCode -ne 0) { Get-Content $report | Select-String FAIL; throw "self-test failed" }

# Sign the single-file exe for the in-app updater. The private key lives outside the repo; without it the release
# can still be published, but the app will only link to it instead of installing it.
$key = Join-Path $env:USERPROFILE '.pcmonitor-signing\update.key'
$asset = Join-Path $PSScriptRoot "dist\PCMonitor-$version-win-x64.exe"
Copy-Item (Join-Path $out 'PCMonitor.exe') $asset -Force
if (Test-Path $key) {
    $s = Start-Process (Join-Path $out 'PCMonitor.exe') -ArgumentList '--sign', "`"$asset`"", "`"$key`"" -Wait -PassThru
    if ($s.ExitCode -ne 0 -or -not (Test-Path "$asset.sig")) { throw "signing failed" }
    Write-Host "Signed $asset"
} else { Write-Warning "No signing key at ${key}: the app won't self-update to this release." }

if (Test-Path $zip) { Remove-Item $zip -Force }
# Zip the folder itself, so "Extract here" makes a PCMonitor folder instead of spilling files.
# Antivirus often scans the fresh exe for a few seconds and locks it; retry instead of shipping a zip without it.
for ($i = 1; ; $i++) {
    try { Compress-Archive -Path $out -DestinationPath $zip -ErrorAction Stop; break }
    catch { if (Test-Path $zip) { Remove-Item $zip -Force }; if ($i -ge 5) { throw }; Write-Host "Zip failed ($($_.Exception.Message)), retrying..."; Start-Sleep 15 }
}
Write-Host "Built $zip"
