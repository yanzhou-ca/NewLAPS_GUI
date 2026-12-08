<#
.SYNOPSIS
    Build, test, publish, and package NewLAPS GUI (v4.0.0) into dist/.
.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
#>
[CmdletBinding()]
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$Sln = Join-Path $PSScriptRoot 'NewLapsGui.sln'
$AppProj = Join-Path $PSScriptRoot 'src\NewLapsGui.App\NewLapsGui.App.csproj'
[xml]$props = Get-Content (Join-Path $PSScriptRoot 'Directory.Build.props')
$Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)

dotnet build $Sln -c Release -p:DebugType=None -p:DebugSymbols=false -warnaserror
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipTests) {
    dotnet test $Sln -c Release --no-build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$OutDir = Join-Path $PSScriptRoot "dist\NewLapsGui-v$Version"
$ZipPath = Join-Path $PSScriptRoot "dist\NewLapsGui-v$Version.zip"
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

dotnet publish $AppProj -c Release --no-build -o $OutDir -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Compress-Archive -Path (Join-Path $OutDir '*') -DestinationPath $ZipPath -Force
Write-Host "Packaged: $ZipPath"
