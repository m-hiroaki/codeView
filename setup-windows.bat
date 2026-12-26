@echo off
setlocal EnableExtensions DisableDelayedExpansion
where powershell.exe >nul 2>&1
if not errorlevel 1 (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\setup-windows.ps1" %*
    exit /b %ERRORLEVEL%
)
where pwsh.exe >nul 2>&1
if not errorlevel 1 (
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\setup-windows.ps1" %*
    exit /b %ERRORLEVEL%
)
echo ERROR: PowerShell (powershell.exe or pwsh.exe) is required to run setup-windows.bat. 1>&2
exit /b 1
