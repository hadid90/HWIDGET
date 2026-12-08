@echo off
copy /y "%~dp0uninstall.ps1" "%TEMP%\hwwidget_uninstall.ps1" >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%TEMP%\hwwidget_uninstall.ps1"
