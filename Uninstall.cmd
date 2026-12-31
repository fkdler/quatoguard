@echo off
setlocal
set "setup=%~dp0scripts\setup-windows.ps1"
cd /d "%SystemRoot%"
(
  "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%setup%" -Uninstall
  if errorlevel 1 (
    echo Could not uninstall Quota Guard. Please check the error above.
    pause
    exit /b 1
  )
  exit /b 0
)
