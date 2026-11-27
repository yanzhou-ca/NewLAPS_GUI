#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$RunPipeline,
    [switch]$VerifyPipelineLock,
    [switch]$VerifyReleaseRules,
    [switch]$VerifyMutexContention,
    [string]$ContentionMarker,
    [string]$MutexRepositoryPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:PayloadNames = @(
    'NewLapsGui.App.exe',
    'NewLapsGui.App.exe.config',
    'NewLapsGui.Core.dll',
    'NewLapsGui.Infrastructure.dll'
)
$script:BinaryNames = @(
    'NewLapsGui.App.exe',
    'NewLapsGui.Core.dll',
    'NewLapsGui.Infrastructure.dll'
)
$script:RepositoryRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$script:DistDirectory = Join-Path $script:RepositoryRoot 'dist'
$script:VersionText = $null
$script:BuildDirectory = $null
$script:TestDirectory = Join-Path $script:RepositoryRoot 'src\NewLapsGui.Tests\bin\Release\net48'
$script:PublishDirectory = $null
$script:StageRoot = $null
$script:BackupRoot = $null
$script:BackupEntries = @()
$script:InstalledPaths = @()
$script:TransactionStarted = $false
$script:KeepBackup = $false
$script:Mutex = $null
$script:MutexAcquired = $false

function Get-RepositoryMutexName {
    param([Parameter(Mandatory = $true)][string]$RepositoryPath)

    $normalized = [IO.Path]::GetFullPath($RepositoryPath).TrimEnd('\').ToUpperInvariant()
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash([Text.Encoding]::UTF8.GetBytes($normalized))
    }
    finally {
        $sha256.Dispose()
    }

    $key = [BitConverter]::ToString($hash).Replace('-', '')
    return 'Global\NewLapsGui.Release.' + $key
}

function Invoke-DotNet {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Invoke-ReleasePipeline {
    Write-Host 'Restoring locked dependencies...'
    Invoke-DotNet -Arguments @('restore', 'NewLapsGui.sln', '--locked-mode', '--nologo')

    Write-Host 'Building Release once (warnings as errors, no debug symbols)...'
    Invoke-DotNet -Arguments @(
        'build', 'NewLapsGui.sln', '-c', 'Release', '--no-restore',
        '-p:DebugType=None', '-p:DebugSymbols=false', '-warnaserror', '--nologo'
    )

    Write-Host 'Testing the exact Release build outputs...'
    Invoke-DotNet -Arguments @(
        'test', 'NewLapsGui.sln', '-c', 'Release', '--no-build', '--no-restore',
        '--filter', 'Category!=Integration', '--nologo'
    )

    $buildDirectory = Join-Path $script:RepositoryRoot 'src\NewLapsGui.App\bin\Release\net48'
    $publishDirectory = Join-Path $buildDirectory 'publish'
    if (Test-Path -LiteralPath $publishDirectory) {
        Remove-Item -LiteralPath $publishDirectory -Recurse -Force
    }

    Write-Host 'Publishing the tested Release build without rebuilding...'
    Invoke-DotNet -Arguments @(
        'publish', 'src\NewLapsGui.App\NewLapsGui.App.csproj', '-c', 'Release',
        '--no-build', '--no-restore', '-p:DebugType=None', '-p:DebugSymbols=false',
        '--nologo', '-o', $publishDirectory
    )

    $executable = Join-Path $buildDirectory 'NewLapsGui.App.exe'
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).FileVersion
    $parsedVersion = $null
    if (-not [version]::TryParse($fileVersion, [ref]$parsedVersion) -or
        ($parsedVersion.Revision -ne 0 -and $parsedVersion.Revision -ne -1)) {
        throw "The built EXE does not have a three-part file version: $fileVersion"
    }
    $env:VERSION = $parsedVersion.ToString(3)
    $env:BUILDDIR = $buildDirectory
    $env:PUBDIR = $publishDirectory
}

function Assert-Throws {
    param([Parameter(Mandatory = $true)][scriptblock]$Action)

    $threw = $false
    try {
        & $Action
    }
    catch {
        $threw = $true
    }
    if (-not $threw) {
        throw 'Expected the release validation to reject the controlled invalid input.'
    }
}

function New-ControlledZip {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string[]]$Names,
        [int]$ExternalAttributes = 32
    )

    $stream = [IO.File]::Open($Path, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
        foreach ($name in $Names) {
            $entry = $archive.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTime]::new(1980, 1, 1, 0, 0, 0)
            $entry.ExternalAttributes = $ExternalAttributes
            $output = $entry.Open()
            try {
                $bytes = [Text.Encoding]::UTF8.GetBytes($name)
                $output.Write($bytes, 0, $bytes.Length)
            }
            finally {
                $output.Dispose()
            }
        }
    }
    finally {
        if ($null -ne $archive) { $archive.Dispose() }
        $stream.Dispose()
    }
}

function Assert-ReleaseRules {
    $temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ('NewLapsGuiReleaseTests-' + [Guid]::NewGuid().ToString('N'))
    $payload = Join-Path $temporaryRoot 'payload'
    $appOutput = Join-Path $temporaryRoot 'app'
    $testOutput = Join-Path $temporaryRoot 'tests'
    try {
        foreach ($directory in @($payload, $appOutput, $testOutput)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
        foreach ($name in $script:PayloadNames) {
            [IO.File]::WriteAllText((Join-Path $payload $name), $name)
            [IO.File]::WriteAllText((Join-Path $appOutput $name), $name)
            [IO.File]::WriteAllText((Join-Path $testOutput $name), $name)
        }

        $script:BuildDirectory = $appOutput
        $script:TestDirectory = $testOutput
        $expectedHashes = Get-PayloadHashes -PayloadDirectory $payload
        Assert-BuildHashes -PayloadDirectory $payload
        [IO.File]::WriteAllText((Join-Path $testOutput $script:PayloadNames[0]), 'tampered testhost copy')
        Assert-Throws { Assert-BuildHashes -PayloadDirectory $payload }
        [IO.File]::WriteAllText((Join-Path $testOutput $script:PayloadNames[0]), $script:PayloadNames[0])

        foreach ($validVersion in @('3.2.0', '3.2.0.0', '3.2.0+abc123')) {
            Assert-ReleaseVersion -Value $validVersion -Expected '3.2.0' -PropertyName 'FileVersion'
        }
        foreach ($invalidVersion in @('3.2.0.1', '3.2.1', 'not-a-version')) {
            Assert-Throws { Assert-ReleaseVersion -Value $invalidVersion -Expected '3.2.0' -PropertyName 'FileVersion' }
        }

        $validZip = Join-Path $temporaryRoot 'valid.zip'
        New-ReleaseZip -PayloadDirectory $payload -ZipPath $validZip
        Assert-ReleaseZip -ZipPath $validZip -ExpectedHashes $expectedHashes

        $reverseNames = @($script:PayloadNames[($script:PayloadNames.Count - 1)..0])
        $wrongOrderZip = Join-Path $temporaryRoot 'wrong-order.zip'
        New-ControlledZip -Path $wrongOrderZip -Names $reverseNames
        Assert-Throws { Assert-ReleaseZip -ZipPath $wrongOrderZip -ExpectedHashes $expectedHashes }

        $wrongAttributesZip = Join-Path $temporaryRoot 'wrong-attributes.zip'
        New-ControlledZip -Path $wrongAttributesZip -Names $script:PayloadNames -ExternalAttributes 0
        Assert-Throws { Assert-ReleaseZip -ZipPath $wrongAttributesZip -ExpectedHashes $expectedHashes }

        Write-Host 'Verified: testhost hashes, ZIP order/attributes, and four-part version rejection.'
    }
    finally {
        if (Test-Path -LiteralPath $temporaryRoot) {
            Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
        }
    }
}

function Start-MutexContentionProbe {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryPath,
        [Parameter(Mandatory = $true)][string]$MarkerPath
    )

    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argumentList = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" ' +
        '-VerifyMutexContention -MutexRepositoryPath "' + $RepositoryPath + '" ' +
        '-ContentionMarker "' + $MarkerPath + '"'
    $probe = Start-Process -FilePath $powerShell -ArgumentList $argumentList -PassThru -WindowStyle Hidden
    try {
        if (-not $probe.WaitForExit(10000)) {
            $probe.Kill()
            throw 'The repository mutex contention probe did not finish.'
        }
        if ($probe.ExitCode -ne 0) {
            throw "The repository mutex contention probe exited $($probe.ExitCode)."
        }
        return [IO.File]::ReadAllText($MarkerPath).Trim()
    }
    finally {
        $probe.Dispose()
    }
}

function Assert-HeldPipelineLock {
    param([Parameter(Mandatory = $true)][string]$RepositoryPath)

    if (-not $script:MutexAcquired) {
        throw 'Pipeline lock verification requires the top-level pipeline mutex to be held.'
    }
    $marker = [IO.Path]::GetTempFileName()
    try {
        if ((Start-MutexContentionProbe -RepositoryPath $RepositoryPath -MarkerPath $marker) -ne 'blocked') {
            throw 'A concurrent pipeline owner entered while the repository mutex was held.'
        }

        # Exercise the same release path used by the top-level finally block.
        $script:Mutex.ReleaseMutex()
        $script:MutexAcquired = $false
        if ((Start-MutexContentionProbe -RepositoryPath $RepositoryPath -MarkerPath $marker) -ne 'acquired') {
            throw 'The repository mutex was not released after the pipeline owner exited.'
        }
        Write-Host 'Verified: the top-level pipeline mutex excludes concurrent owners and releases cleanly.'
    }
    finally {
        if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker -Force }
    }
}

function Remove-OwnedDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Prefix
    )

    $fullPath = [IO.Path]::GetFullPath($Path)
    $parent = [IO.Path]::GetDirectoryName($fullPath)
    $name = [IO.Path]::GetFileName($fullPath)
    $expectedParent = $script:DistDirectory.TrimEnd('\')

    if (-not [string]::Equals($parent, $expectedParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a directory outside dist: $fullPath"
    }
    if (-not $name.StartsWith($Prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a directory without the expected prefix: $fullPath"
    }
    if (-not (Test-Path -LiteralPath $fullPath)) {
        return
    }

    $item = Get-Item -LiteralPath $fullPath -Force
    if (-not $item.PSIsContainer) {
        throw "Refusing to remove a non-directory staging path: $fullPath"
    }
    Remove-Item -LiteralPath $fullPath -Recurse -Force
}

function Assert-ExactPayload {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    $items = @(Get-ChildItem -LiteralPath $PayloadDirectory -Force)
    if ($items.Count -ne $script:PayloadNames.Count) {
        throw "Payload must contain exactly $($script:PayloadNames.Count) files."
    }
    foreach ($item in $items) {
        if (-not $item.PSIsContainer) {
            continue
        }
        throw "Payload contains an unexpected directory: $($item.Name)"
    }

    $actualNames = @($items | ForEach-Object { $_.Name })
    $differences = @(Compare-Object -ReferenceObject $script:PayloadNames -DifferenceObject $actualNames -CaseSensitive)
    if ($differences.Count -ne 0) {
        throw 'Payload file names do not exactly match the four-file release contract.'
    }
}

function Get-PayloadHashes {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    $hashes = @{}
    foreach ($name in $script:PayloadNames) {
        $path = Join-Path $PayloadDirectory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing payload file: $name"
        }
        $hashes[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    }
    return $hashes
}

function Assert-PayloadHashes {
    param(
        [Parameter(Mandatory = $true)][string]$PayloadDirectory,
        [Parameter(Mandatory = $true)][hashtable]$ExpectedHashes
    )

    $actualHashes = Get-PayloadHashes -PayloadDirectory $PayloadDirectory
    foreach ($name in $script:PayloadNames) {
        if (-not [string]::Equals($actualHashes[$name], $ExpectedHashes[$name], [StringComparison]::OrdinalIgnoreCase)) {
            throw "Payload SHA-256 mismatch for $name"
        }
    }
}

function Assert-BuildHashes {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    $payloadHashes = Get-PayloadHashes -PayloadDirectory $PayloadDirectory
    foreach ($testedDirectory in @($script:BuildDirectory, $script:TestDirectory)) {
        foreach ($name in $script:PayloadNames) {
            $testedPath = Join-Path $testedDirectory $name
            if (-not (Test-Path -LiteralPath $testedPath -PathType Leaf)) {
                throw "Missing tested Release output: $testedPath"
            }
            $testedHash = (Get-FileHash -LiteralPath $testedPath -Algorithm SHA256).Hash
            if (-not [string]::Equals($payloadHashes[$name], $testedHash, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Staged $name does not match the tested Release output: $testedPath"
            }
        }
    }
    Write-Host 'Verified: all four staged files match both App and testhost Release output copies.'
}

function Get-PeArchitecture {
    param([Parameter(Mandatory = $true)][string]$Path)

    # Read and close the file instead of loading the assembly. Windows keeps
    # ReflectionOnlyLoadFrom assemblies locked, which prevents timestamping.
    $bytes = [IO.File]::ReadAllBytes($Path)
    $fileName = [IO.Path]::GetFileName($Path)
    if ($bytes.Length -lt 64) {
        throw "$fileName is too small to contain a PE header."
    }

    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ([int64]$peOffset + 24) -gt $bytes.Length) {
        throw "$fileName has an invalid PE header offset."
    }
    if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) {
        throw "$fileName does not have a PE signature."
    }

    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    $sectionCount = [BitConverter]::ToUInt16($bytes, $peOffset + 6)
    $optionalHeaderSize = [BitConverter]::ToUInt16($bytes, $peOffset + 20)
    $optionalHeaderOffset = [int64]$peOffset + 24
    if ($sectionCount -eq 0 -or $optionalHeaderSize -lt 224 -or
        ($optionalHeaderOffset + $optionalHeaderSize) -gt $bytes.Length) {
        throw "$fileName has an invalid PE32 optional header or section table."
    }
    if ([BitConverter]::ToUInt16($bytes, [int]$optionalHeaderOffset) -ne 0x010B) {
        throw "$fileName is not a PE32/MSIL assembly."
    }

    $directoryCount = [BitConverter]::ToUInt32($bytes, [int]$optionalHeaderOffset + 92)
    if ($directoryCount -lt 15) {
        throw "$fileName has no COM descriptor data directory."
    }
    $comDirectoryOffset = [int64]$optionalHeaderOffset + 96 + (14 * 8)
    if (($comDirectoryOffset + 8) -gt $bytes.Length) {
        throw "$fileName has a truncated COM descriptor data directory."
    }
    $comRva = [int64][BitConverter]::ToUInt32($bytes, [int]$comDirectoryOffset)
    $comSize = [int64][BitConverter]::ToUInt32($bytes, [int]($comDirectoryOffset + 4))
    if ($comRva -eq 0 -or $comSize -lt 72) {
        throw "$fileName has no valid CLR header."
    }

    $sectionTableOffset = $optionalHeaderOffset + $optionalHeaderSize
    if (($sectionTableOffset + ($sectionCount * 40)) -gt $bytes.Length) {
        throw "$fileName has a truncated PE section table."
    }

    $comFileOffset = $null
    for ($index = 0; $index -lt $sectionCount; $index++) {
        $sectionOffset = [int]($sectionTableOffset + ($index * 40))
        $virtualAddress = [int64][BitConverter]::ToUInt32($bytes, $sectionOffset + 12)
        $virtualSize = [int64][BitConverter]::ToUInt32($bytes, $sectionOffset + 8)
        $rawSize = [int64][BitConverter]::ToUInt32($bytes, $sectionOffset + 16)
        $rawPointer = [int64][BitConverter]::ToUInt32($bytes, $sectionOffset + 20)
        $span = [Math]::Max($virtualSize, $rawSize)
        if ($span -le 0 -or $comRva -lt $virtualAddress) {
            continue
        }

        $delta = $comRva - $virtualAddress
        if ($delta -ge $span) {
            continue
        }
        $candidate = $rawPointer + $delta
        if ($candidate -lt 0 -or ($candidate + 72) -gt $bytes.Length) {
            throw "$fileName has a truncated CLR header."
        }
        $comFileOffset = $candidate
        break
    }
    if ($null -eq $comFileOffset) {
        throw "$fileName has an unmapped CLR header."
    }

    $flags = [BitConverter]::ToUInt32($bytes, [int]($comFileOffset + 16))
    return [pscustomobject]@{
        Machine = $machine
        IlOnly = (($flags -band 0x00000001) -ne 0)
        Requires32Bit = (($flags -band 0x00000002) -ne 0)
    }
}

function Assert-ReleaseVersion {
    param(
        [Parameter(Mandatory = $true)][string]$Value,
        [Parameter(Mandatory = $true)][string]$Expected,
        [string]$PropertyName = 'version'
    )

    $comparisonValue = $Value
    if ($Value -match '^(\d+\.\d+\.\d+(?:\.\d+)?)\+[0-9A-Fa-f]+$') {
        $comparisonValue = $Matches[1]
    }
    $parsed = $null
    if (-not [version]::TryParse($comparisonValue, [ref]$parsed)) {
        throw "Invalid $PropertyName value: $Value"
    }
    if ($parsed.Revision -ne 0 -and $parsed.Revision -ne -1) {
        throw "$PropertyName $Value has a nonzero four-part revision and does not match $Expected."
    }
    if (-not [string]::Equals($parsed.ToString(3), $Expected, [StringComparison]::Ordinal)) {
        throw "$PropertyName $Value does not match expected release version $Expected."
    }
}

function Assert-BinaryMetadata {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    foreach ($name in $script:BinaryNames) {
        $path = Join-Path $PayloadDirectory $name
        $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($path)

        foreach ($property in @('FileVersion', 'ProductVersion')) {
            $value = $versionInfo.$property
            if ([string]::IsNullOrWhiteSpace($value)) {
                throw "$name has no $property metadata."
            }

            Assert-ReleaseVersion -Value $value -Expected $script:VersionText -PropertyName "$name $property"
        }

        $pe = Get-PeArchitecture -Path $path
        if (-not $pe.IlOnly) {
            throw "$name is not an IL-only/MSIL assembly."
        }
        if ($pe.Requires32Bit) {
            throw "$name requires 32-bit Windows instead of AnyCPU."
        }
        if ($pe.Machine -ne 0x014C) {
            throw "$name has unexpected PE machine type 0x$($pe.Machine.ToString('X4')) instead of AnyCPU/I386."
        }
    }
    Write-Host "Verified: EXE/DLL file and product versions are $script:VersionText; PE type is MSIL/AnyCPU."
}

function Assert-ReleaseConfiguration {
    param([Parameter(Mandatory = $true)][string]$ConfigPath)

    [xml]$configuration = Get-Content -LiteralPath $ConfigPath -Raw
    $runtime = $configuration.SelectSingleNode('/configuration/startup/supportedRuntime[@version="v4.0"]')
    if ($null -eq $runtime -or $runtime.GetAttribute('sku') -ne '.NETFramework,Version=v4.8') {
        throw 'App config does not target .NET Framework 4.8.'
    }

    $dpiSwitch = $configuration.SelectSingleNode('/configuration/runtime/AppContextSwitchOverrides[@value="Switch.System.Windows.DoNotScaleForDpiChanges=false"]')
    if ($null -eq $dpiSwitch) {
        throw 'App config is missing the WPF DPI switch.'
    }
    Write-Host 'Verified: app config targets net48 and contains the WPF DPI switch.'
}

function Resolve-SigningCertificate {
    param(
        [Parameter(Mandatory = $true)][string]$Selector,
        [AllowEmptyString()][string]$Password
    )

    $selector = $Selector.Trim()
    if (Test-Path -LiteralPath $selector -PathType Leaf) {
        $certificatePath = (Resolve-Path -LiteralPath $selector).ProviderPath
        $securePassword = $null
        try {
            if ([string]::IsNullOrEmpty($Password)) {
                $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
            }
            else {
                $securePassword = ConvertTo-SecureString -String $Password -AsPlainText -Force
                $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
                    $certificatePath,
                    $securePassword,
                    [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
                )
            }
        }
        finally {
            if ($null -ne $securePassword) {
                $securePassword.Dispose()
            }
        }
    }
    else {
        $isThumbprint = $selector -match '^[0-9A-Fa-f]{40}$'
        # Not $matches: that is PowerShell's automatic variable, set by the -match above.
        $candidates = @()
        $locations = @(
            [Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser,
            [Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine
        )
        foreach ($location in $locations) {
            $store = [Security.Cryptography.X509Certificates.X509Store]::new('My', $location)
            try {
                $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
                $candidates += @($store.Certificates | Where-Object {
                    $_.HasPrivateKey -and $(
                        if ($isThumbprint) {
                            $_.Thumbprint -ieq $selector
                        }
                        else {
                            $_.Subject -ieq $selector
                        }
                    )
                })
            }
            finally {
                $store.Dispose()
            }
        }
        if ($candidates.Count -ne 1) {
            throw "NEWLAPS_SIGN_CERTIFICATE must identify exactly one certificate with a private key."
        }
        $certificate = $candidates[0]
    }

    if ($null -eq $certificate -or -not $certificate.HasPrivateKey) {
        throw 'The signing certificate does not contain a private key.'
    }
    return $certificate
}

function Set-ReleaseSignatures {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    $selector = $env:NEWLAPS_SIGN_CERTIFICATE
    $password = $env:NEWLAPS_SIGN_PASSWORD
    $signingConfigured = -not [string]::IsNullOrWhiteSpace($selector)
    $signatureRequired = $env:NEWLAPS_REQUIRE_SIGNATURE -eq '1'
    $certificate = $null

    try {
        if ($signingConfigured) {
            $certificate = Resolve-SigningCertificate -Selector $selector -Password $password
            foreach ($name in $script:BinaryNames) {
                $path = Join-Path $PayloadDirectory $name
                [void](Set-AuthenticodeSignature -FilePath $path -Certificate $certificate -HashAlgorithm SHA256)
            }
        }

        $validCount = 0
        foreach ($name in $script:BinaryNames) {
            $path = Join-Path $PayloadDirectory $name
            $signature = Get-AuthenticodeSignature -FilePath $path
            if ($signature.Status -eq [Management.Automation.SignatureStatus]::Valid) {
                $validCount++
                continue
            }

            if ($signingConfigured -or $signatureRequired -or $signature.Status -ne [Management.Automation.SignatureStatus]::NotSigned) {
                throw "$name has no valid Authenticode signature (status: $($signature.Status))."
            }
        }

        if (($signingConfigured -or $signatureRequired) -and $validCount -ne $script:BinaryNames.Count) {
            throw "A valid Authenticode signature is required for all release binaries ($validCount/$($script:BinaryNames.Count) valid)."
        }
        if (-not $signingConfigured -and $validCount -gt 0 -and $validCount -lt $script:BinaryNames.Count) {
            throw 'Release payload is only partially signed.'
        }

        if ($validCount -eq $script:BinaryNames.Count) {
            Write-Host 'Verified: every release binary has a valid Authenticode signature.'
        }
        else {
            Write-Host 'Signing: not requested; release binaries are unsigned.'
        }
    }
    finally {
        if ($null -ne $certificate) {
            $certificate.Dispose()
        }
    }
}

function Set-PayloadTimestamps {
    param([Parameter(Mandatory = $true)][string]$PayloadDirectory)

    $timestamp = [DateTime]::new(1980, 1, 1, 0, 0, 0, [DateTimeKind]::Local)
    foreach ($name in $script:PayloadNames) {
        $file = Get-Item -LiteralPath (Join-Path $PayloadDirectory $name)
        $file.LastWriteTime = $timestamp
        $file.LastWriteTimeUtc = $timestamp.ToUniversalTime()
        $file.Refresh()
        if ($file.LastWriteTime.ToString('yyyy-MM-dd') -ne '1980-01-01') {
            throw "Could not normalize the staged timestamp for $name."
        }
    }
}

function New-ReleaseZip {
    param(
        [Parameter(Mandatory = $true)][string]$PayloadDirectory,
        [Parameter(Mandatory = $true)][string]$ZipPath
    )

    $stream = [IO.File]::Open($ZipPath, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
        foreach ($name in $script:PayloadNames) {
            $source = Join-Path $PayloadDirectory $name
            $entry = $archive.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTime]::new(1980, 1, 1, 0, 0, 0)
            $entry.ExternalAttributes = 32

            $input = [IO.File]::OpenRead($source)
            $output = $null
            try {
                $output = $entry.Open()
                $input.CopyTo($output)
            }
            finally {
                if ($null -ne $output) {
                    $output.Dispose()
                }
                $input.Dispose()
            }
        }
    }
    finally {
        if ($null -ne $archive) {
            $archive.Dispose()
        }
        $stream.Dispose()
    }
}

function Get-ZipEntryHash {
    param([Parameter(Mandatory = $true)][IO.Compression.ZipArchiveEntry]$Entry)

    $stream = $Entry.Open()
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash($stream)
        return [BitConverter]::ToString($hash).Replace('-', '')
    }
    finally {
        $sha256.Dispose()
        $stream.Dispose()
    }
}

function Assert-ReleaseZip {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][hashtable]$ExpectedHashes
    )

    $archive = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $entries = @($archive.Entries)
        if ($entries.Count -ne $script:PayloadNames.Count) {
            throw "ZIP must contain exactly $($script:PayloadNames.Count) entries."
        }
        for ($index = 0; $index -lt $script:PayloadNames.Count; $index++) {
            $expectedName = $script:PayloadNames[$index]
            $entry = $entries[$index]
            if (-not [string]::Equals($entry.FullName, $expectedName, [StringComparison]::Ordinal)) {
                throw "ZIP entry order mismatch at position $index; expected $expectedName."
            }
            if ($entry.ExternalAttributes -ne 32) {
                throw "ZIP entry $expectedName has unexpected external attributes: $($entry.ExternalAttributes)."
            }
        }

        foreach ($name in $script:PayloadNames) {
            $entry = @($entries | Where-Object { $_.FullName -ceq $name })[0]
            $hash = Get-ZipEntryHash -Entry $entry
            if (-not [string]::Equals($hash, $ExpectedHashes[$name], [StringComparison]::OrdinalIgnoreCase)) {
                throw "ZIP entry SHA-256 mismatch for $name"
            }
            if ($entry.LastWriteTime.ToString('yyyy-MM-dd') -ne '1980-01-01') {
                throw "ZIP entry $name does not have the deterministic 1980-01-01 timestamp."
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Write-ReleaseSidecar {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$SidecarPath
    )

    $zipHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipName = [IO.Path]::GetFileName($ZipPath)
    $content = $zipHash + '  ' + $zipName + "`r`n"
    [IO.File]::WriteAllText($SidecarPath, $content, [Text.UTF8Encoding]::new($false))
    return $zipHash
}

function Backup-ReleaseTarget {
    param([Parameter(Mandatory = $true)][string]$TargetPath)

    if (-not (Test-Path -LiteralPath $TargetPath)) {
        return
    }

    $script:TransactionStarted = $true
    $backupPath = Join-Path $script:BackupRoot ([IO.Path]::GetFileName($TargetPath))
    $entry = [pscustomobject]@{
        TargetPath = $TargetPath
        BackupPath = $backupPath
        Moved = $false
    }
    $script:BackupEntries += $entry
    Move-Item -LiteralPath $TargetPath -Destination $backupPath
    $entry.Moved = $true
}

function Install-ReleasePath {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$TargetPath
    )

    $script:TransactionStarted = $true
    Move-Item -LiteralPath $SourcePath -Destination $TargetPath
    $script:InstalledPaths += $TargetPath
}

function Restore-Release {
    $errors = @()

    for ($index = $script:InstalledPaths.Count - 1; $index -ge 0; $index--) {
        $installedPath = $script:InstalledPaths[$index]
        try {
            if (Test-Path -LiteralPath $installedPath) {
                Remove-Item -LiteralPath $installedPath -Recurse -Force
            }
        }
        catch {
            $errors += "Could not remove partial release path '$installedPath': $($_.Exception.Message)"
        }
    }

    for ($index = $script:BackupEntries.Count - 1; $index -ge 0; $index--) {
        $entry = $script:BackupEntries[$index]
        if (-not $entry.Moved) {
            continue
        }
        try {
            if (Test-Path -LiteralPath $entry.TargetPath) {
                throw "The original target path is unexpectedly occupied: $($entry.TargetPath)"
            }
            Move-Item -LiteralPath $entry.BackupPath -Destination $entry.TargetPath
        }
        catch {
            $errors += "Could not restore '$($entry.TargetPath)' from '$($entry.BackupPath)': $($_.Exception.Message)"
        }
    }

    if ($errors.Count -ne 0) {
        throw ($errors -join [Environment]::NewLine)
    }
    Write-Host 'Rollback complete: the previous same-version release was restored.'
}

function Assert-FinalRelease {
    param(
        [Parameter(Mandatory = $true)][string]$PayloadDirectory,
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$SidecarPath,
        [Parameter(Mandatory = $true)][hashtable]$ExpectedPayloadHashes,
        [Parameter(Mandatory = $true)][string]$ExpectedZipHash
    )

    Assert-ExactPayload -PayloadDirectory $PayloadDirectory
    Assert-PayloadHashes -PayloadDirectory $PayloadDirectory -ExpectedHashes $ExpectedPayloadHashes
    Assert-ReleaseZip -ZipPath $ZipPath -ExpectedHashes $ExpectedPayloadHashes

    $actualZipHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualZipHash, $ExpectedZipHash, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Final ZIP SHA-256 does not match the verified staged ZIP.'
    }

    $zipName = [IO.Path]::GetFileName($ZipPath)
    $expectedSidecar = $ExpectedZipHash.ToLowerInvariant() + '  ' + $zipName + "`r`n"
    $actualSidecar = [IO.File]::ReadAllText($SidecarPath)
    if (-not [string]::Equals($actualSidecar, $expectedSidecar, [StringComparison]::Ordinal)) {
        throw 'Final SHA-256 sidecar does not match the verified ZIP.'
    }
}

if ($VerifyMutexContention) {
    if ([string]::IsNullOrWhiteSpace($ContentionMarker)) {
        throw 'ContentionMarker is required for mutex contention verification.'
    }
    $repositoryPath = if ([string]::IsNullOrWhiteSpace($MutexRepositoryPath)) {
        $script:RepositoryRoot
    }
    else {
        [IO.Path]::GetFullPath($MutexRepositoryPath)
    }
    $mutexName = Get-RepositoryMutexName -RepositoryPath $repositoryPath
    $probeMutex = [Threading.Mutex]::new($false, $mutexName)
    $acquired = $false
    try {
        $acquired = $probeMutex.WaitOne(0)
        [IO.File]::WriteAllText($ContentionMarker, $(if ($acquired) { 'acquired' } else { 'blocked' }))
    }
    finally {
        if ($acquired) { $probeMutex.ReleaseMutex() }
        $probeMutex.Dispose()
    }
    exit 0
}
if ($VerifyReleaseRules) {
    Assert-ReleaseRules
    exit 0
}

Set-Location -LiteralPath $script:RepositoryRoot
$mutexRepositoryPath = if ($VerifyPipelineLock -and -not [string]::IsNullOrWhiteSpace($MutexRepositoryPath)) {
    [IO.Path]::GetFullPath($MutexRepositoryPath)
}
else {
    $script:RepositoryRoot
}
$mutexName = Get-RepositoryMutexName -RepositoryPath $mutexRepositoryPath
$script:Mutex = [Threading.Mutex]::new($false, $mutexName)
try {
    try {
        $script:MutexAcquired = $script:Mutex.WaitOne()
    }
    catch [Threading.AbandonedMutexException] {
        $script:MutexAcquired = $true
        Write-Host 'Warning: a previous release owner exited without releasing the repository mutex.'
    }
    if (-not $script:MutexAcquired) {
        throw 'Could not acquire the repository release mutex.'
    }
}
catch {
    [Console]::Error.WriteLine('[ERROR] Could not acquire the repository release mutex: ' + $_.Exception.Message)
    $script:Mutex.Dispose()
    exit 1
}

try {
    if ($VerifyPipelineLock) {
        Assert-HeldPipelineLock -RepositoryPath $mutexRepositoryPath
        exit 0
    }

    if ($RunPipeline) {
        # The same mutex acquired above remains held across restore, build, test, publish, and
        # packaging. No concurrent invocation can replace outputs underneath another pipeline.
        Invoke-ReleasePipeline
    }

    foreach ($name in @('PUBDIR', 'BUILDDIR', 'VERSION')) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ([string]::IsNullOrWhiteSpace($value)) {
            throw "Required environment variable $name is not set."
        }
    }

    $script:VersionText = $env:VERSION
    Assert-ReleaseVersion -Value $script:VersionText -Expected $script:VersionText -PropertyName 'VERSION'
    $script:BuildDirectory = [IO.Path]::GetFullPath($env:BUILDDIR)
    $script:PublishDirectory = [IO.Path]::GetFullPath($env:PUBDIR)

    if (-not (Test-Path -LiteralPath $script:DistDirectory)) {
        New-Item -ItemType Directory -Path $script:DistDirectory -Force | Out-Null
    }
    $distItem = Get-Item -LiteralPath $script:DistDirectory -Force
    if (-not $distItem.PSIsContainer) {
        throw 'dist exists but is not a directory.'
    }
    if (($distItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'dist must be a real directory on the repository volume, not a junction or symlink.'
    }
    if (-not [string]::Equals(
        [IO.Path]::GetPathRoot($script:DistDirectory),
        [IO.Path]::GetPathRoot($script:RepositoryRoot),
        [StringComparison]::OrdinalIgnoreCase
    )) {
        throw 'dist is not on the repository volume.'
    }

    $releaseName = 'NewLapsGui-v' + $script:VersionText
    $stageId = [Guid]::NewGuid().ToString('N')
    $backupId = [Guid]::NewGuid().ToString('N')
    $script:StageRoot = Join-Path $script:DistDirectory ('.newlaps-stage-' + $stageId)
    $script:BackupRoot = Join-Path $script:DistDirectory ('.newlaps-backup-' + $backupId)
    $stagePayload = Join-Path $script:StageRoot $releaseName
    $stageZip = Join-Path $script:StageRoot ($releaseName + '.zip')
    $stageSidecar = $stageZip + '.sha256'
    $targetPayload = Join-Path $script:DistDirectory $releaseName
    $targetZip = Join-Path $script:DistDirectory ($releaseName + '.zip')
    $targetSidecar = $targetZip + '.sha256'

    New-Item -ItemType Directory -Path $stagePayload -Force | Out-Null
    foreach ($name in $script:PayloadNames) {
        $source = Join-Path $script:PublishDirectory $name
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Missing published release file: $name"
        }
        Copy-Item -LiteralPath $source -Destination (Join-Path $stagePayload $name) -Force
    }

    Assert-ExactPayload -PayloadDirectory $stagePayload
    Assert-BuildHashes -PayloadDirectory $stagePayload
    Assert-BinaryMetadata -PayloadDirectory $stagePayload
    Assert-ReleaseConfiguration -ConfigPath (Join-Path $stagePayload 'NewLapsGui.App.exe.config')
    Set-ReleaseSignatures -PayloadDirectory $stagePayload
    Set-PayloadTimestamps -PayloadDirectory $stagePayload

    $payloadHashes = Get-PayloadHashes -PayloadDirectory $stagePayload
    New-ReleaseZip -PayloadDirectory $stagePayload -ZipPath $stageZip
    Assert-ReleaseZip -ZipPath $stageZip -ExpectedHashes $payloadHashes
    $zipHash = Write-ReleaseSidecar -ZipPath $stageZip -SidecarPath $stageSidecar
    Write-Host "Verified staged ZIP SHA-256: $zipHash"

    New-Item -ItemType Directory -Path $script:BackupRoot -Force | Out-Null
    Backup-ReleaseTarget -TargetPath $targetPayload
    Backup-ReleaseTarget -TargetPath $targetZip
    Backup-ReleaseTarget -TargetPath $targetSidecar

    Install-ReleasePath -SourcePath $stagePayload -TargetPath $targetPayload
    Install-ReleasePath -SourcePath $stageZip -TargetPath $targetZip
    Install-ReleasePath -SourcePath $stageSidecar -TargetPath $targetSidecar

    Assert-FinalRelease -PayloadDirectory $targetPayload -ZipPath $targetZip -SidecarPath $targetSidecar `
        -ExpectedPayloadHashes $payloadHashes -ExpectedZipHash $zipHash

    Write-Host "Release installed: $targetZip"
    Write-Host "SHA-256 sidecar:  $targetSidecar"
    exit 0
}
catch {
    $message = $_.Exception.Message
    if ($script:TransactionStarted) {
        try {
            Restore-Release
        }
        catch {
            $script:KeepBackup = $true
            $message += [Environment]::NewLine + 'Rollback failed. The last known good files remain in: ' + $script:BackupRoot
            $message += [Environment]::NewLine + $_.Exception.Message
        }
    }
    [Console]::Error.WriteLine('[ERROR] Release packaging failed: ' + $message)
    exit 1
}
finally {
    if (-not [string]::IsNullOrEmpty($script:StageRoot)) {
        try {
            Remove-OwnedDirectory -Path $script:StageRoot -Prefix '.newlaps-stage-'
        }
        catch {
            [Console]::Error.WriteLine('[WARN] Could not clean owned staging directory: ' + $_.Exception.Message)
        }
    }
    if (-not $script:KeepBackup -and -not [string]::IsNullOrEmpty($script:BackupRoot)) {
        try {
            Remove-OwnedDirectory -Path $script:BackupRoot -Prefix '.newlaps-backup-'
        }
        catch {
            [Console]::Error.WriteLine('[WARN] Could not clean owned backup directory: ' + $_.Exception.Message)
        }
    }
    if ($script:MutexAcquired -and $null -ne $script:Mutex) {
        try {
            $script:Mutex.ReleaseMutex()
        }
        catch {
            [Console]::Error.WriteLine('[WARN] Could not release the repository mutex: ' + $_.Exception.Message)
        }
    }
    if ($null -ne $script:Mutex) {
        $script:Mutex.Dispose()
    }
}
