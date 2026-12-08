# HWIDGET installer - installs for the current user only (admin only needed to close/repoint an old admin copy).
$ErrorActionPreference = 'Stop'
$src  = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $env:LOCALAPPDATA 'HWWidget'
$exe  = Join-Path $dest 'HWWidget.exe'
$ver  = (Get-Item (Join-Path $src 'HWWidget.exe')).VersionInfo.ProductVersion -replace '(\.0)+$',''

Write-Host "Installing HWIDGET $ver to $dest ..."

# close a running copy; one running as administrator (Lenovo laptops) needs an elevated kill
Get-Process HWWidget -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
if (Get-Process HWWidget -ErrorAction SilentlyContinue) {
  Write-Host "HWIDGET is running as administrator. Windows will ask for permission to close it."
  try { Start-Process taskkill.exe -Verb RunAs -ArgumentList '/F /IM HWWidget.exe' -WindowStyle Hidden -Wait } catch { }
  Start-Sleep -Milliseconds 800
  if (Get-Process HWWidget -ErrorAction SilentlyContinue) { Write-Host "Close HWIDGET (tray icon > Exit), then run install.cmd again."; exit 1 }
}
New-Item -ItemType Directory -Force $dest | Out-Null

# files downloaded in a zip are marked "from the internet"; clear that so Windows doesn't block them
Get-ChildItem $src -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
Copy-Item "$src\HWWidget.exe", "$src\hwwidget.ico", "$src\uninstall.ps1", "$src\uninstall.cmd", "$src\README.txt" $dest -Force
# keep an existing hwwidget.cfg (layout, position, size) when upgrading

# Start menu shortcut
$programs = [Environment]::GetFolderPath('Programs')
Remove-Item (Join-Path $programs 'HW Widget.lnk') -Force -ErrorAction SilentlyContinue  # name used before 7.2
$sm = Join-Path $programs 'HWIDGET.lnk'
$ws = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut($sm); $lnk.TargetPath = $exe; $lnk.WorkingDirectory = $dest
$lnk.IconLocation = "$dest\hwwidget.ico"; $lnk.Description = 'Hardware monitor widget'; $lnk.Save()

# "Installed apps" entry so it can be removed from Windows Settings
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HWWidget'
New-Item $key -Force | Out-Null
$un = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dest\uninstall.ps1`""
@{ DisplayName='HWIDGET'; DisplayVersion=$ver; Publisher='HadiD90'; URLInfoAbout='https://github.com/hadid90/HWIDGET'; DisplayIcon="$dest\hwwidget.ico";
   InstallLocation=$dest; UninstallString=$un; QuietUninstallString="$un -Quiet"; NoModify=1; NoRepair=1 }.GetEnumerator() |
  ForEach-Object { if ($_.Value -is [int]) { New-ItemProperty $key -Name $_.Key -Value $_.Value -PropertyType DWord -Force | Out-Null }
                   else { New-ItemProperty $key -Name $_.Key -Value $_.Value -PropertyType String -Force | Out-Null } }
$kb = [int]((Get-ChildItem $dest -File | Measure-Object Length -Sum).Sum / 1KB)
New-ItemProperty $key -Name EstimatedSize -Value $kb -PropertyType DWord -Force | Out-Null

# a Run entry from an older install that points somewhere else -> repoint it here
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$old = (Get-ItemProperty $run -Name HWWidget -ErrorAction SilentlyContinue).HWWidget
if ($old -and $old -notlike "*$dest*") { Set-ItemProperty $run -Name HWWidget -Value ("`"$exe`"" + $(if ($old -like '*--minimized*') {' --minimized'} else {''})) }

# a logon task from an older install (Lenovo laptops) that starts a copy somewhere else -> repoint it here (needs admin)
$tx = (cmd.exe /c "schtasks /Query /TN HWWidget /XML 2>nul") -join "`r`n"
if ($tx -match '<Command>' -and $tx -notlike "*$exe*") {
  Write-Host "Updating the HWIDGET startup task. Windows will ask for permission."
  $new = [regex]::Replace($tx, '<Command>.*?</Command>', '<Command>' + [Security.SecurityElement]::Escape($exe) + '</Command>')
  $tmp = Join-Path $env:TEMP 'hwwidget_task.xml'
  [IO.File]::WriteAllText($tmp, $new, [Text.Encoding]::Unicode)
  try { Start-Process schtasks.exe -Verb RunAs -ArgumentList "/Create /F /TN HWWidget /XML `"$tmp`"" -WindowStyle Hidden -Wait }
  catch { Write-Host "Startup task not updated. Turn Start with Windows off and on again from the widget's menu." }
  Remove-Item $tmp -Force -ErrorAction SilentlyContinue
}

Start-Process $exe
Write-Host ""
Write-Host "Done. HWIDGET is running (tray icon near the clock)."
Write-Host "Right-click the tray icon > Start with Windows to launch it at logon."
Write-Host "Uninstall: Settings > Apps > Installed apps > HWIDGET, or run uninstall.cmd."
