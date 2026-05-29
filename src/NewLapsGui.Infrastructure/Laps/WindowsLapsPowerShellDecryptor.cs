using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Web.Script.Serialization;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Laps;

/// <summary>
/// Retrieves and decrypts an encrypted Windows LAPS password by invoking the in-box LAPS
/// tooling through the in-box <c>powershell.exe</c> as a child process (proposal §8.3's
/// smaller-executable option; still "Approach A" — the official in-box tooling, no hand-rolled
/// DPAPI-NG). Decryption uses the current user's AD identity; no credentials are collected.
///
/// Security: the host name is passed via an environment variable and referenced as
/// <c>$env:…</c> in the script, so it is never parsed as PowerShell code (injection-safe). The
/// decrypted password arrives only on the child's redirected stdout (in memory) and is never
/// written to disk, a log, or any diagnostic string.
/// </summary>
public sealed class WindowsLapsPowerShellDecryptor : ILapsDecryptor
{
    private const string TargetEnvironmentVariable = "NEWLAPS_DECRYPT_TARGET";

    private const string Script =
        "Get-LapsADPassword -Identity $env:" + TargetEnvironmentVariable +
        " -AsPlainText -ErrorAction Stop | ConvertTo-Json -Compress -Depth 3";

    public async Task<Result<LapsCredential>> GetDecryptedPasswordAsync(
        string shortHostName, CancellationToken ct = default)
    {
        try
        {
            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // The script contains no double quotes, so wrapping -Command in quotes is safe.
            startInfo.Arguments =
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + Script + "\"";
            startInfo.EnvironmentVariables[TargetEnvironmentVariable] = shortHostName;

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.LapsToolingUnavailable, "Could not start powershell.exe.");
            }

            // Best-effort cancellation: kill the child if the caller cancels.
            using (ct.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (Exception)
                {
                    // The process may have exited between the check and Kill().
                }
            }))
            {
                // Read both streams concurrently to avoid a pipe-buffer deadlock, then wait.
                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                if (process.ExitCode != 0 || stdout.Trim().Length == 0)
                {
                    return Result<LapsCredential>.Failure(LapsDecryptorErrorMapper.Map(stderr), DescribeError(stderr));
                }

                return ParseDecryptedPasswordJson(stdout);
            }
        }
        catch (Win32Exception ex)
        {
            // powershell.exe could not be found / launched.
            return Result<LapsCredential>.Failure(LapsErrorCode.LapsToolingUnavailable, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<LapsCredential>.Failure(LapsErrorCode.DecryptionFailed, ex.Message);
        }
    }

    /// <summary>
    /// Extracts <c>Account</c> + <c>Password</c> from the <c>Get-LapsADPassword | ConvertTo-Json</c>
    /// output (an object, or an array when there are several results). Diagnostics never echo the
    /// JSON (it carries the password). Uses the in-box <see cref="JavaScriptSerializer"/>.
    /// </summary>
    internal static Result<LapsCredential> ParseDecryptedPasswordJson(string json)
    {
        try
        {
            object? parsed = new JavaScriptSerializer().DeserializeObject(json);

            if (parsed is object[] array)
            {
                if (array.Length == 0)
                {
                    return Result<LapsCredential>.Failure(LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned no result.");
                }

                parsed = array[0];
            }

            if (parsed is Dictionary<string, object> map
                && map.TryGetValue("Account", out object? accountValue) && accountValue is string account
                && map.TryGetValue("Password", out object? passwordValue) && passwordValue is string password)
            {
                return Result<LapsCredential>.Success(new LapsCredential(account, password));
            }

            return Result<LapsCredential>.Failure(LapsErrorCode.DecryptionFailed, "Get-LapsADPassword returned no account/password.");
        }
        catch (Exception)
        {
            return Result<LapsCredential>.Failure(LapsErrorCode.DecryptionFailed, "Could not parse Get-LapsADPassword output.");
        }
    }

    private static string DescribeError(string stderr)
        => stderr.Trim().Length == 0 ? "Get-LapsADPassword failed." : stderr.Trim();
}
