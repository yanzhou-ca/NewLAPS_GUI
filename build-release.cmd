@echo off
rem ============================================================================
rem  build-release.cmd  -  Build, test, verify, and package the no-install release.
rem  package-release.ps1 holds the repository mutex across the entire pipeline.
rem  Requires: the .NET SDK and Windows PowerShell on PATH.
rem ============================================================================
setlocal EnableExtensions DisableDelayedExpansion
title Build NewLAPS GUI release
set "EXITCODE=0"
set "PUSHED=0"

rem Always run from this script's folder (the repo root), even when double-clicked.
pushd "%~dp0"
if errorlevel 1 goto :pushdfail
set "PUSHED=1"

echo.
echo ===============================================
echo   Building the NewLAPS GUI release package
echo ===============================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 goto :nodotnet
where powershell.exe >nul 2>&1
if errorlevel 1 goto :nopowershell

rem Started from a PowerShell 7 terminal, PSModulePath points at PowerShell 7 modules, which
rem Windows PowerShell 5.1 cannot load (e.g. Get-FileHash). Clearing it lets 5.1, and every child
rem it starts, rebuild its own default module path.
set "PSModulePath="

rem One PowerShell process owns the named repository mutex from locked restore through
rem build, Release unit tests, publish, verification, and atomic package installation.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0package-release.ps1" -RunPipeline
if errorlevel 1 goto :pipelinefail

echo.
echo ===============================================
echo   Done. The verified ZIP and SHA-256 sidecar are in dist\.
echo ===============================================
goto :end

:nodotnet
set "EXITCODE=1"
echo [ERROR] The .NET SDK was not found on PATH.
echo         Install it from https://dotnet.microsoft.com/download
goto :end

:nopowershell
set "EXITCODE=1"
echo [ERROR] Windows PowerShell was not found on PATH.
goto :end

:pushdfail
set "EXITCODE=1"
echo [ERROR] Could not enter the repository directory: "%~dp0"
goto :end

:pipelinefail
set "EXITCODE=1"
echo [ERROR] Restore, build, test, publish, verification, or packaging failed.
echo         No partial release was installed; see the messages above.
goto :end

:end
echo.
if "%PUSHED%"=="1" (
    popd
    if errorlevel 1 set "EXITCODE=1"
)
if not "%NEWLAPS_NONINTERACTIVE%"=="1" pause
exit /b %EXITCODE%
