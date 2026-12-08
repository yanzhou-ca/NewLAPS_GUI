using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// M4 (RdpLauncher): validates the target, probes TCP 3389 without side effects, stages only
/// the non-secret <c>UsernameHint</c> (<c>HOST\Account</c>) so <c>mstsc.exe /prompt</c>
/// prefills the LAPS local admin account, and restores the prior hint when <c>mstsc</c> exits.
///
/// Zero password visibility and zero Credential Manager writes.
/// </summary>
public sealed class WindowsRdpConnector : IRdpConnectService
{
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    private readonly IRdpPortProbe _probe;
    private readonly IRdpClientEnvironment _environment;

    public WindowsRdpConnector()
        : this(new TcpRdpPortProbe(), new WindowsRdpClientEnvironment())
    {
    }

    internal WindowsRdpConnector(IRdpPortProbe probe, IRdpClientEnvironment? environment = null)
    {
        _probe = probe;
        _environment = environment ?? new WindowsRdpClientEnvironment();
    }

    public async Task<Result<RdpPreflight>> PreflightAsync(
        string computerName, string accountName, CancellationToken ct = default)
    {
        if (!RdpSessionTarget.IsSafeHostName(computerName)
            || !RdpSessionTarget.IsSafeLocalAccountName(accountName))
        {
            return Result<RdpPreflight>.Failure(
                LapsErrorCode.RdpTargetInvalid,
                "Computer or account name is not safe for the Remote Desktop connection.");
        }

        bool reachable = await _probe.IsReachableAsync(computerName, ProbeTimeout, ct).ConfigureAwait(false);
        if (!reachable)
        {
            return Result<RdpPreflight>.Failure(
                LapsErrorCode.RdpHostUnreachable,
                $"Could not reach {computerName} on the Remote Desktop port (3389).");
        }

        try
        {
            _ = ResolveMstscPath();
        }
        catch (Exception ex)
        {
            return Result<RdpPreflight>.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }

        return Result<RdpPreflight>.Success(new RdpPreflight(computerName, accountName));
    }

    public async Task<Result> LaunchAsync(RdpPreflight preflight, CancellationToken ct = default)
    {
        if (preflight is null
            || !RdpSessionTarget.IsSafeHostName(preflight.ComputerName)
            || !RdpSessionTarget.IsSafeLocalAccountName(preflight.AccountName))
        {
            return Result.Failure(
                LapsErrorCode.RdpTargetInvalid,
                "Computer or account name is not safe for the Remote Desktop connection.");
        }

        string mstscPath;
        try
        {
            mstscPath = ResolveMstscPath();
        }
        catch (Exception ex)
        {
            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }

        return await Task.Run(() => LaunchCore(preflight, mstscPath, ct), ct).ConfigureAwait(false);
    }

    public async Task<Result> ConnectAsync(
        string computerName, string accountName, CancellationToken ct = default)
    {
        Result<RdpPreflight> preflight = await PreflightAsync(computerName, accountName, ct).ConfigureAwait(false);
        return preflight.IsSuccess
            ? await LaunchAsync(preflight.Value!, ct).ConfigureAwait(false)
            : Result.Failure(preflight.ErrorCode, preflight.Diagnostic);
    }

    private Result LaunchCore(RdpPreflight preflight, string mstscPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string computerName = preflight.ComputerName;
        string stagedUserName = RdpSessionTarget.LocalUserName(computerName, preflight.AccountName);
        string? previousHint;
        bool hadPreviousHint;
        try
        {
            (hadPreviousHint, previousHint) = _environment.StageUsernameHint(computerName, stagedUserName);
        }
        catch (Exception ex)
        {
            return Result.Failure(LapsErrorCode.RdpUsernameHintFailed, ex.Message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo(mstscPath)
            {
                Arguments = RdpSessionTarget.MstscArguments(computerName),
                UseShellExecute = false,
            };
            Process? process = _environment.Start(startInfo);
            if (process is null)
            {
                RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
                return Result.Failure(
                    LapsErrorCode.RdpClientUnavailable,
                    "Process.Start returned null for mstsc.exe.");
            }

            AttachCleanupOnExit(process, computerName, stagedUserName, hadPreviousHint, previousHint);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
            throw;
        }
        catch (Win32Exception ex)
        {
            RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }
    }

    private void AttachCleanupOnExit(
        Process process,
        string computerName,
        string stagedUserName,
        bool hadPreviousHint,
        string? previousHint)
    {
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) =>
            {
                try
                {
                    RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
                }
                finally
                {
                    process.Dispose();
                }
            };

            if (process.HasExited)
            {
                RestoreHintBestEffort(computerName, stagedUserName, hadPreviousHint, previousHint);
                process.Dispose();
            }
        }
        catch (Exception)
        {
            // Fake/unstarted test Process instances may not support EnableRaisingEvents;
            // ignore cleanup hook failures after launch succeeded.
            process.Dispose();
        }
    }

    private void RestoreHintBestEffort(
        string computerName, string stagedUserName, bool hadPreviousHint, string? previousHint)
    {
        try
        {
            _environment.RestoreUsernameHint(computerName, stagedUserName, hadPreviousHint, previousHint);
        }
        catch (Exception)
        {
            // Non-secret hint cleanup is best-effort.
        }
    }

    private string ResolveMstscPath()
    {
        string path = _environment.ResolveMstscPath();
        if (string.IsNullOrWhiteSpace(path) || !IsAbsoluteWindowsPath(path)
            || !_environment.FileExists(path))
        {
            throw new InvalidOperationException("The in-box mstsc.exe client is not available.");
        }

        return path;
    }

    private static bool IsAbsoluteWindowsPath(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || path.Length <= root.Length
            || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool driveAbsolute = root.Length >= 3
            && root[1] == Path.VolumeSeparatorChar
            && root[2] == Path.DirectorySeparatorChar;
        bool uncAbsolute = root.StartsWith(@"\\", StringComparison.Ordinal);
        return driveAbsolute || uncAbsolute;
    }
}

internal interface IRdpClientEnvironment
{
    string ResolveMstscPath();
    bool FileExists(string path);
    (bool HadPrevious, string? PreviousValue) StageUsernameHint(string computerName, string userName);
    void RestoreUsernameHint(string computerName, string stagedUserName, bool hadPrevious, string? previousValue);
    Process? Start(ProcessStartInfo startInfo);
}

internal sealed class WindowsRdpClientEnvironment : IRdpClientEnvironment
{
    private const string ServersKeyPath = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string UsernameHintValueName = "UsernameHint";

    public string ResolveMstscPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");

    public bool FileExists(string path) => File.Exists(path);

    public (bool HadPrevious, string? PreviousValue) StageUsernameHint(string computerName, string userName)
    {
        using RegistryKey serverKey = Registry.CurrentUser.CreateSubKey(ServersKeyPath + "\\" + computerName)
            ?? throw new InvalidOperationException("Could not open the Remote Desktop Servers registry key.");
        object? existing = serverKey.GetValue(UsernameHintValueName);
        bool hadPrevious = existing is not null;
        string? previousValue = existing as string;
        serverKey.SetValue(UsernameHintValueName, userName, RegistryValueKind.String);
        return (hadPrevious, previousValue);
    }

    public void RestoreUsernameHint(string computerName, string stagedUserName, bool hadPrevious, string? previousValue)
    {
        using RegistryKey? serverKey = Registry.CurrentUser.OpenSubKey(
            ServersKeyPath + "\\" + computerName, writable: true);
        if (serverKey is null)
        {
            return;
        }

        // Preserve any external change made while mstsc was open.
        if (!string.Equals(serverKey.GetValue(UsernameHintValueName) as string, stagedUserName, StringComparison.Ordinal))
        {
            return;
        }

        if (hadPrevious && previousValue is not null)
        {
            serverKey.SetValue(UsernameHintValueName, previousValue, RegistryValueKind.String);
        }
        else
        {
            serverKey.DeleteValue(UsernameHintValueName, throwOnMissingValue: false);
        }
    }

    public Process? Start(ProcessStartInfo startInfo) => Process.Start(startInfo);
}
