using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>Launches mstsc in credential-prompt mode with only the username hint staged.</summary>
public sealed class WindowsRdpConnector : IRdpConnectService
{
    private static readonly ConcurrentDictionary<Guid, TrackedSession> Sessions = new();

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

    private Result LaunchCore(RdpPreflight preflight, string mstscPath, CancellationToken ct)
    {
        string computerName = preflight.ComputerName;
        string userName = RdpSessionTarget.LocalUserName(computerName, preflight.AccountName);
        RdpHintSession hintSession;
        try
        {
            using Process ownerProcess = Process.GetCurrentProcess();
            hintSession = _environment.BeginHintSession(
                computerName, userName, ownerProcess.Id);
        }
        catch (Exception ex)
        {
            // A failed transaction must not launch a client or register cleanup.
            return Result.Failure(LapsErrorCode.RdpUsernameHintFailed, ex.Message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            EndSessionBestEffort(hintSession);
            throw;
        }

        Process process;
        try
        {
            ct.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo(mstscPath)
            {
                Arguments = RdpSessionTarget.MstscArguments(computerName),
                UseShellExecute = false,
            };
            process = _environment.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start returned null for mstsc.exe.");
        }
        catch (OperationCanceledException)
        {
            EndSessionBestEffort(hintSession);
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            EndSessionBestEffort(hintSession);
            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            throw;
        }

        try
        {
            _environment.AttachClientProcess(hintSession, process.Id);
        }
        catch (Exception ex)
        {
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            return Result.Failure(LapsErrorCode.RdpUsernameHintFailed, ex.Message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            throw;
        }

        var tracked = new TrackedSession(hintSession, process, _environment);
        if (!Sessions.TryAdd(hintSession.Id, tracked))
        {
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            return Result.Failure(
                LapsErrorCode.RdpUsernameHintFailed,
                "Could not uniquely track the RDP client process.");
        }

        try
        {
            process.Exited += tracked.OnExited;
            process.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            process.Exited -= tracked.OnExited;
            Sessions.TryRemove(hintSession.Id, out _);
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            process.Exited -= tracked.OnExited;
            Sessions.TryRemove(hintSession.Id, out _);
            TerminateStartedProcess(process);
            EndSessionBestEffort(hintSession);
            throw;
        }

        return Result.Success();
    }

    private void EndSessionBestEffort(RdpHintSession session)
    {
        try
        {
            _environment.EndHintSession(session);
        }
        catch (Exception)
        {
            // Leave the session record for stale reconciliation; the hint contains no secret.
        }
    }

    private static void TerminateStartedProcess(Process process)
    {
        EventHandler disposeOnExit = (_, _) => process.Dispose();
        bool watchingForExit = false;
        bool terminationRequested = false;
        try
        {
            if (!process.HasExited)
            {
                process.Exited += disposeOnExit;
                process.EnableRaisingEvents = true;
                watchingForExit = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
        {
            // Event setup is best effort; termination must still be attempted below.
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                terminationRequested = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
        {
            // The process may already have exited or may no longer be accessible.
        }

        if (!watchingForExit || !terminationRequested)
        {
            process.Dispose();
        }
    }

    private sealed class TrackedSession
    {
        public TrackedSession(
            RdpHintSession hintSession, Process process, IRdpClientEnvironment environment)
            => (HintSession, Process, Environment) = (hintSession, process, environment);

        public RdpHintSession HintSession { get; }

        public Process Process { get; }

        public IRdpClientEnvironment Environment { get; }

        public void OnExited(object? sender, EventArgs e)
        {
            if (!Sessions.TryGetValue(HintSession.Id, out TrackedSession? active)
                || !ReferenceEquals(active, this))
            {
                return;
            }

            if (!Sessions.TryRemove(HintSession.Id, out _))
            {
                return;
            }

            try
            {
                Environment.EndHintSession(HintSession);
            }
            catch (Exception)
            {
                // Stale reconciliation on the next launch is the fallback for registry failures.
            }
            finally
            {
                Process.Dispose();
            }
        }
    }

    private sealed class WindowsRdpClientEnvironment : IRdpClientEnvironment
    {
        public string ResolveMstscPath()
        {
            string systemDirectory = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64")
                : Environment.SystemDirectory;
            return Path.Combine(systemDirectory, "mstsc.exe");
        }

        public bool FileExists(string path) => File.Exists(path);

        public RdpHintSession BeginHintSession(string server, string stagedHint, int ownerProcessId)
            => TerminalServerClientState.BeginHintSession(server, stagedHint, ownerProcessId);

        public void AttachClientProcess(RdpHintSession session, int clientProcessId)
            => TerminalServerClientState.AttachClientProcess(session, clientProcessId);

        public void EndHintSession(RdpHintSession session)
            => TerminalServerClientState.EndHintSession(session);

        public Process Start(ProcessStartInfo startInfo) => Process.Start(startInfo)!;
    }
}

internal interface IRdpClientEnvironment
{
    string ResolveMstscPath();

    bool FileExists(string path);

    RdpHintSession BeginHintSession(string server, string stagedHint, int ownerProcessId);

    void AttachClientProcess(RdpHintSession session, int clientProcessId);

    void EndHintSession(RdpHintSession session);

    Process Start(ProcessStartInfo startInfo);
}
