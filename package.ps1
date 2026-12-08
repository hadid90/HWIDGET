# Builds HWIDGET and makes the install package dist\HWIDGET-<version>.zip
# (program + install/uninstall scripts + README). Usage: powershell -ExecutionPolicy Bypass -File package.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'build.ps1')
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
$exe = Join-Path $root 'build\HWWidget.exe'
$ver = (Get-Item $exe).VersionInfo.ProductVersion -replace '(\.0)+$', ''
$name = "HWIDGET-$ver"
$dist = Join-Path $root 'dist'; $stage = Join-Path $dist $name; $zip = Join-Path $dist "$name.zip"
Remove-Item $stage, $zip -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item $exe, (Join-Path $root 'build\hwwidget.ico') $stage
Copy-Item (Join-Path $root 'installer\*') $stage
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Compress-Archive -Path $stage -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $stage -Recurse -Force
Write-Host "Package: $zip"
