@echo off
rem ============================================================================
rem  build-release.cmd  -  Double-click to build the no-install release package.
rem  Quality gate first (unit tests must pass), then publishes and packages:
rem  dist\NewLapsGui-v<version>.zip  (exe + 2 DLLs + .config)
rem  Requires: the .NET SDK on PATH.
rem ============================================================================
setlocal
title Build NewLAPS GUI release
rem Always run from this script's folder (the repo root), even when double-clicked.
pushd "%~dp0"

echo.
echo ===============================================
echo   Building the NewLAPS GUI release package
echo ===============================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 goto :nodotnet

echo Running the unit-test quality gate (integration tests excluded)...
dotnet test NewLapsGui.sln --filter Category!=Integration --nologo
if errorlevel 1 goto :testfail

set "PUBDIR=src\NewLapsGui.App\bin\Release\net48\publish"
if exist "%PUBDIR%" rmdir /s /q "%PUBDIR%"

echo Building Release (no debug symbols)...
dotnet publish src\NewLapsGui.App -c Release -p:DebugType=none -p:DebugSymbols=false --nologo
if errorlevel 1 goto :buildfail

rem Read the product version straight from the freshly built exe. No hard-coded fallback: if the
rem read fails we abort rather than stamping the package with a stale or wrong version number.
set "VERSION="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([version](Get-Item '%PUBDIR%\NewLapsGui.App.exe').VersionInfo.FileVersion).ToString(3)"`) do set "VERSION=%%v"
if not defined VERSION goto :verfail

echo Packaging version %VERSION%...
powershell -NoProfile -Command "$p='%PUBDIR%'; $s='dist\NewLapsGui-v%VERSION%'; if (Test-Path 'dist') { Remove-Item 'dist' -Recurse -Force }; New-Item -ItemType Directory -Force $s | Out-Null; Copy-Item ($p + '\*') $s -Recurse; Compress-Archive -Path $s -DestinationPath ('dist\NewLapsGui-v%VERSION%.zip') -Force"
if errorlevel 1 goto :packfail

echo.
echo ===============================================
echo   Done.
echo   Package:  %CD%\dist\NewLapsGui-v%VERSION%.zip
echo.
echo   Next: create a GitHub Release with tag v%VERSION%
echo   and upload that .zip as the release asset.
echo ===============================================
goto :end

:nodotnet
echo [ERROR] The .NET SDK was not found on PATH.
echo         Install it from https://dotnet.microsoft.com/download
goto :end

:buildfail
echo [ERROR] Build failed - see the messages above.
goto :end

:testfail
echo [ERROR] Unit tests failed - the release was NOT built. Fix the failures above and retry.
goto :end

:packfail
echo [ERROR] Packaging failed - see the messages above.
goto :end

:verfail
echo [ERROR] Could not read the product version from the built exe.
goto :end

:end
echo.
popd
pause
