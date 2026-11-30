# Builds the release: a self-contained PC Monitor (no .NET install needed) and a portable zip of it.
#   powershell -ExecutionPolicy Bypass -File publish.ps1
# Output: dist\PCMonitor\ (the app folder), dist\PCMonitor-<version>-win-x64.zip, and the single exe with its .sig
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
Compress-Archive -Path $out -DestinationPath $zip
Write-Host "Built $zip"
