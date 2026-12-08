# HWIDGET uninstaller - removes the app, its shortcut, autostart entries and settings.
param([switch]$Quiet)
$dest = Join-Path $env:LOCALAPPDATA 'HWWidget'

# can't delete the folder we are running from: rerun from a temp copy
$me = $MyInvocation.MyCommand.Path
if ($me -and $me.StartsWith($dest, [StringComparison]::OrdinalIgnoreCase)) {
  $tmp = Join-Path $env:TEMP 'hwwidget_uninstall.ps1'
  Copy-Item $me $tmp -Force
  $a = "-NoProfile -ExecutionPolicy Bypass -File `"$tmp`"" + $(if ($Quiet) {' -Quiet'} else {''})
  Start-Process powershell -ArgumentList $a -WorkingDirectory $env:TEMP
  exit
}

if (-not $Quiet) {
  $r = Read-Host "Remove HWIDGET and its settings? (Y/N)"
  if ($r -notmatch '^[Yy]') { Write-Host "Cancelled."; Start-Sleep 2; exit }
}
Get-Process HWWidget -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
if (Get-Process HWWidget -ErrorAction SilentlyContinue) { # running as administrator (Lenovo laptops)
  Write-Host "HWIDGET is running as administrator. Windows will ask for permission to close it."
  try { Start-Process taskkill.exe -Verb RunAs -ArgumentList '/F /IM HWWidget.exe' -WindowStyle Hidden -Wait } catch { }
  Start-Sleep -Milliseconds 800
}

Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name HWWidget -ErrorAction SilentlyContinue
# logon task (only created on Lenovo laptops); may need admin to remove
cmd.exe /c "schtasks /Query /TN HWWidget >nul 2>nul"
if ($LASTEXITCODE -eq 0) {
  cmd.exe /c "schtasks /Delete /F /TN HWWidget >nul 2>nul"
  if ($LASTEXITCODE -ne 0) { try { Start-Process schtasks.exe -Verb RunAs -ArgumentList '/Delete /F /TN HWWidget' -WindowStyle Hidden -Wait } catch { } }
}
foreach ($n in 'HWIDGET.lnk', 'HW Widget.lnk') { Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) $n) -Force -ErrorAction SilentlyContinue }
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HWWidget' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue

if (Test-Path $dest) { Write-Host "Some files in $dest could not be removed; delete that folder by hand." }
else { Write-Host "HWIDGET removed." }
if (-not $Quiet) { Start-Sleep 3 }
if ($MyInvocation.MyCommand.Path -like "$env:TEMP*") { Remove-Item $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue }
