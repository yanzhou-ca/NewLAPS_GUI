using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;
using NewLapsGui.Core;
using NewLapsGui.Core.Laps;

namespace NewLapsGui.Infrastructure.Laps;

/// <summary>
/// Retrieves and decrypts an encrypted Windows LAPS password by invoking the in-box LAPS
/// tooling through the in-box <c>powershell.exe</c> as a child process (proposal §8.3's
/// smaller-executable option; still "Approach A" — the official in-box tooling, no hand-rolled
/// DPAPI-NG). Decryption uses the current user's AD identity; no credentials are collected.
///
/// Security: the exact AD distinguished name and trusted module path reach the child only through
/// its environment block and are read as <c>$env:</c> values, so neither is parsed as PowerShell
/// code. Only absolute in-box paths are launched. The decrypted password arrives on redirected
/// stdout (in memory) and is never written to disk, a log, or any diagnostic string.
///
/// Compatibility: the script must run under PowerShell Constrained Language mode, which
/// WDAC/AppLocker script enforcement applies to <c>-Command</c> text. It therefore uses only
/// cmdlets, <c>$env:</c>, preference variables, core-type casts/methods, and operators — no
/// <c>New-Object</c> of .NET types and no static .NET calls. Instead of changing the console
/// encoding (not allowed there), it escapes every non-ASCII character in the JSON as <c>\uXXXX</c>,
/// so stdout is pure ASCII whatever code page the child writes in.
/// </summary>
public sealed class WindowsLapsPowerShellDecryptor : ILapsDecryptor
{
    internal const string DistinguishedNameEnvironmentVariable = "NEWLAPS_DECRYPT_DN";
    internal const string ModuleEnvironmentVariable = "NEWLAPS_DECRYPT_MODULE";

    /// <summary>Stops on the first error and keeps warning/progress records out of stdout.</summary>
    internal const string ScriptPreamble =
        "$ErrorActionPreference = 'Stop'; " +
        "$WarningPreference = 'SilentlyContinue'; " +
        "$ProgressPreference = 'SilentlyContinue'; ";

    /// <summary>
    /// Projects only the fields the parser reads. Enums are cast to their names and the expiration
    /// is rendered as UTC ISO 8601, both with Constrained-Language-safe core-type conversions.
    /// </summary>
    internal const string ProjectionPipeline =
        "Select-Object DistinguishedName, Account, Password, " +
        "@{ Name = 'ExpirationTimestamp'; Expression = { if ($null -eq $_.ExpirationTimestamp) { $null } " +
        "else { ([datetime]$_.ExpirationTimestamp).ToUniversalTime().ToString('o') } } }, " +
        "@{ Name = 'Source'; Expression = { [string]$_.Source } }, " +
        "@{ Name = 'DecryptionStatus'; Expression = { [string]$_.DecryptionStatus } } " +
        "| ConvertTo-Json -Compress -Depth 3";

    /// <summary>
    /// Writes <c>$json</c> with every non-ASCII UTF-16 code unit escaped as <c>\uXXXX</c>. Such
    /// characters only occur inside JSON strings, so the result is equivalent, valid JSON.
    /// </summary>
    internal const string AsciiJsonOutputStatement =
        "-join ($json.ToCharArray() | ForEach-Object { if ([int]$_ -gt 127) { '\\u{0:x4}' -f [int]$_ } else { [string]$_ } })";

    private const string Script =
        ScriptPreamble +
        "$null = Import-Module -Name $env:" + ModuleEnvironmentVariable + " -Force -ErrorAction Stop; " +
        "$json = [string](Get-LapsADPassword -Identity $env:" + DistinguishedNameEnvironmentVariable +
        " -AsPlainText -ErrorAction Stop | " + ProjectionPipeline + "); " +
        AsciiJsonOutputStatement;

    public async Task<Result<LapsCredential>> GetDecryptedPasswordAsync(
        string computerDistinguishedName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(computerDistinguishedName))
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed, "An Active Directory distinguished name is required.");
        }

        (string launchSystemDirectory, string childSystemDirectory) = ResolveSystemDirectories(
            Environment.Is64BitOperatingSystem,
            Environment.Is64BitProcess,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System));
        ProcessStartInfo? startInfo = CreateStartInfo(
            computerDistinguishedName, launchSystemDirectory, childSystemDirectory);
        if (startInfo is null)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.LapsToolingUnavailable, "The in-box Windows PowerShell or LAPS module is unavailable.");
        }

        try
        {
            WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
                startInfo, WindowsLapsProcessRunner.DefaultTimeout, ct).ConfigureAwait(false);

            if (output.WasTruncated)
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword output exceeded the safety limit.");
            }

            if (output.ExitCode != 0 || output.StandardOutput.Trim().Length == 0)
            {
                LapsErrorCode code = LapsDecryptorErrorMapper.Map(output.StandardError);
                return Result<LapsCredential>.Failure(code, "Get-LapsADPassword failed.");
            }

            return ParseDecryptedPasswordJson(output.StandardOutput, computerDistinguishedName);
        }
        catch (Win32Exception)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.LapsToolingUnavailable, "Could not start the in-box Windows PowerShell.");
        }
        catch (TimeoutException)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed, "Get-LapsADPassword exceeded the 30-second time limit.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed, "Could not execute the in-box LAPS tooling.");
        }
    }

    /// <summary>
    /// Chooses where the in-box tooling is looked up (<c>Launch</c>) and how the child sees the
    /// module path (<c>Child</c>). A 32-bit process on 64-bit Windows has System32 redirected to
    /// SysWOW64, which has no LAPS module; <c>Sysnative</c> reaches the native System32, and the
    /// 64-bit child it starts sees that same directory as System32.
    /// </summary>
    internal static (string Launch, string Child) ResolveSystemDirectories(
        bool is64BitOperatingSystem, bool is64BitProcess, string windowsDirectory, string systemDirectory)
    {
        if (is64BitOperatingSystem && !is64BitProcess && !string.IsNullOrWhiteSpace(windowsDirectory))
        {
            return (Path.Combine(windowsDirectory, "Sysnative"), Path.Combine(windowsDirectory, "System32"));
        }

        return (systemDirectory, systemDirectory);
    }

    /// <summary>
    /// Builds the fixed child command only after both trusted in-box files exist. The DN and module
    /// path are environment values, never command text. A null result means no process was started.
    /// </summary>
    internal static ProcessStartInfo? CreateStartInfo(string distinguishedName, string systemDirectory)
        => CreateStartInfo(distinguishedName, systemDirectory, systemDirectory);

    /// <param name="launchSystemDirectory">Where this process finds powershell.exe and the module.</param>
    /// <param name="childSystemDirectory">The same directory as the launched child sees it.</param>
    internal static ProcessStartInfo? CreateStartInfo(
        string distinguishedName, string launchSystemDirectory, string childSystemDirectory)
    {
        if (string.IsNullOrWhiteSpace(distinguishedName)
            || distinguishedName.IndexOf('\0') >= 0
            || !IsAbsolutePath(launchSystemDirectory)
            || !IsAbsolutePath(childSystemDirectory))
        {
            return null;
        }

        try
        {
            string powerShellPath = Path.Combine(
                launchSystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            string launchModulePath = Path.Combine(
                launchSystemDirectory, "WindowsPowerShell", "v1.0", "Modules", "LAPS", "LAPS.psd1");
            string childModulePath = Path.Combine(
                childSystemDirectory, "WindowsPowerShell", "v1.0", "Modules", "LAPS", "LAPS.psd1");
            if (!File.Exists(powerShellPath) || !File.Exists(launchModulePath))
            {
                return null;
            }

            var startInfo = new ProcessStartInfo(powerShellPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // The fixed script has no double quotes, so wrapping -Command in quotes is safe.
            startInfo.Arguments =
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + Script + "\"";
            startInfo.EnvironmentVariables[DistinguishedNameEnvironmentVariable] = distinguishedName;
            startInfo.EnvironmentVariables[ModuleEnvironmentVariable] = childModulePath;
            return startInfo;
        }
        catch (Exception ex) when (
            ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsAbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(path);
            return string.Equals(
                fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (
            ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts <c>Account</c>, <c>Password</c>, and optional <c>ExpirationTimestamp</c> from exactly
    /// one successful encrypted <c>Get-LapsADPassword | ConvertTo-Json</c> result and verifies its AD
    /// distinguished name.
    /// Diagnostics never echo the JSON or credential values. Uses the in-box
    /// <see cref="JavaScriptSerializer"/>.
    /// </summary>
    internal static Result<LapsCredential> ParseDecryptedPasswordJson(
        string json, string requestedDistinguishedName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(requestedDistinguishedName))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "An Active Directory distinguished name is required.");
            }

            UniqueMemberJsonValidator.Validate(json);
            object? parsed = new JavaScriptSerializer().DeserializeObject(json);
            if (parsed is object[] array)
            {
                if (array.Length != 1)
                {
                    return Result<LapsCredential>.Failure(
                        LapsErrorCode.DecryptionFailed, "Get-LapsADPassword did not return exactly one result.");
                }

                parsed = array[0];
            }

            if (parsed is not Dictionary<string, object> map
                || !map.TryGetValue("DistinguishedName", out object? dnValue)
                || dnValue is not string resultDistinguishedName
                || !string.Equals(
                    resultDistinguishedName, requestedDistinguishedName, StringComparison.OrdinalIgnoreCase))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed,
                    "Get-LapsADPassword returned a missing or mismatching distinguished name.");
            }

            if (!map.TryGetValue("DecryptionStatus", out object? statusValue))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned no decryption status.");
            }

            // Windows PowerShell 5.1 serializes the real enums as numbers: Success=1, Unauthorized=2.
            string? status = statusValue switch
            {
                string value => value,
                int value when value == 1 => "Success",
                int value when value == 2 => "Unauthorized",
                _ => null,
            };
            if (status is null)
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned no decryption status.");
            }

            if (!string.Equals(status, "Success", StringComparison.Ordinal))
            {
                LapsErrorCode code = LapsDecryptorErrorMapper.Map(status);
                return Result<LapsCredential>.Failure(
                    code,
                    code == LapsErrorCode.NotAuthorizedDecryptor
                        ? "The current user is not authorized to decrypt this LAPS password."
                        : "Get-LapsADPassword did not successfully decrypt the password.");
            }

            if (!map.TryGetValue("Source", out object? sourceValue))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned an unsupported password source.");
            }

            // Windows PowerShell 5.1 serializes EncryptedPassword as 3.
            string? source = sourceValue switch
            {
                string value => value,
                int value when value == 3 => "EncryptedPassword",
                _ => null,
            };
            if (!string.Equals(source, "EncryptedPassword", StringComparison.Ordinal))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned an unsupported password source.");
            }

            if (!map.TryGetValue("Account", out object? accountValue)
                || accountValue is not string account
                || string.IsNullOrWhiteSpace(account)
                || !map.TryGetValue("Password", out object? passwordValue)
                || passwordValue is not string password
                || string.IsNullOrWhiteSpace(password))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned no account/password.");
            }

            DateTimeOffset? expiration = null;
            if (map.TryGetValue("ExpirationTimestamp", out object? expirationValue)
                && expirationValue is not null)
            {
                if (!TryParseExpiration(expirationValue, out DateTimeOffset parsedExpiration))
                {
                    return Result<LapsCredential>.Failure(
                        LapsErrorCode.DecryptionFailed,
                        "Get-LapsADPassword returned an invalid expiration timestamp.");
                }

                expiration = parsedExpiration;
            }

            return Result<LapsCredential>.Success(new LapsCredential(account, password, expiration));
        }
        catch (Exception)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed, "Could not parse Get-LapsADPassword output.");
        }
    }

    /// <summary>
    /// Accepts the script's ISO 8601 projection and, defensively, a raw Windows PowerShell 5.1
    /// <c>ConvertTo-Json</c> DateTime (<c>"\/Date(ms)\/"</c>), which JavaScriptSerializer
    /// deserializes as a UTC <see cref="DateTime"/> rather than a string.
    /// </summary>
    private static bool TryParseExpiration(object value, out DateTimeOffset expiration)
    {
        switch (value)
        {
            case DateTime dateTime:
                DateTime utc = dateTime.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                    : dateTime.ToUniversalTime();
                expiration = new DateTimeOffset(utc);
                return true;
            case string text:
                return DateTimeOffset.TryParse(
                    text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out expiration);
            default:
                expiration = default;
                return false;
        }
    }
}
