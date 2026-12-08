<#
.SYNOPSIS
    Domain-joined end-to-end smoke verification for NewLAPS GUI v4.0.0.
    Pass -ComparePowerShell to verify byte-for-byte parity between NativeDpapiNgDecryptor
    (ncrypt.dll!NCryptUnprotectSecret) and official Get-LapsADPassword -AsPlainText.
.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\smoke-ad.ps1 -ComputerName PC001 -ComparePowerShell
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ComputerName,
    [switch]$ComparePowerShell
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path $PSScriptRoot -Parent
$BinDir = Join-Path $RepoRoot 'src\NewLapsGui.App\bin\Release\net48'

if (-not (Test-Path (Join-Path $BinDir 'NewLapsGui.Infrastructure.dll'))) {
    throw "Release binaries not found at $BinDir. Run .\build.ps1 first."
}

Add-Type -Path (Join-Path $BinDir 'NewLapsGui.Core.dll')
Add-Type -Path (Join-Path $BinDir 'NewLapsGui.Infrastructure.dll')

$dir = New-Object NewLapsGui.Infrastructure.Directory.LdapDirectoryService
$parser = New-Object NewLapsGui.Core.Laps.WindowsLapsJsonParser
$dec = New-Object NewLapsGui.Infrastructure.Laps.NativeDpapiNgDecryptor($parser)
$svc = New-Object NewLapsGui.Core.Laps.LapsService($dir, $dec, $parser)

$domain = $svc.GetCurrentDomain()
Write-Host ("Domain: {0} ({1})" -f $domain.Value.DnsName, $domain.Value.DefaultNamingContext)

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$res = $svc.GetPasswordAsync($ComputerName).GetAwaiter().GetResult()
$sw.Stop()

if (-not $res.IsSuccess) {
    throw "Query failed: $($res.ErrorCode) - $($res.Diagnostic)"
}

Write-Host ("Success in {0} ms | Source: {1} | Account: {2} | Password Length: {3} | Expires: {4}" -f `
    $sw.ElapsedMilliseconds, $res.Value.Source, $res.Value.AccountName, $res.Value.Password.Length, $res.Value.ExpirationTime)

if ($ComparePowerShell -and $res.Value.Source -eq [NewLapsGui.Core.LapsSource]::WindowsLapsEncrypted) {
    $swPs = [System.Diagnostics.Stopwatch]::StartNew()
    $psObj = Get-LapsADPassword -Identity $res.Value.ComputerDistinguishedName -AsPlainText
    $swPs.Stop()
    $match = ($res.Value.AccountName -eq $psObj.Account) -and ($res.Value.Password -eq $psObj.Password)
    Write-Host ("Parity check vs Get-LapsADPassword ({0} ms): ExactMatch={1}" -f $swPs.ElapsedMilliseconds, $match)
    if (-not $match) { throw 'Decrypted credential mismatch against Get-LapsADPassword.' }
}
