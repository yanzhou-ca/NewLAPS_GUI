using System.ComponentModel;
using System.Diagnostics;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
    /// Starts a Remote Desktop session with the queried LAPS credential using only in-box
    /// Windows components. Before staging anything it probes the host's Remote Desktop port
    /// (3389) and fails fast with <see cref="LapsErrorCode.RdpHostUnreachable"/> when it is
    /// unreachable, so no credential is staged and no client is launched for a host that cannot
    /// be reached. On clients where saved credentials are usable, it stages both halves
/// of the state mstsc's own "Remember me" would write — the <c>TERMSRV/&lt;host&gt;</c>
/// credential as a <em>Domain Password</em> type entry (the only kind the client's
/// NLA/CredSSP path consumes, written via the credential API so the password travels as an
/// in-memory blob, never on a command line) and the per-server <c>UsernameHint</c> registry
/// value — which makes the sign-in silent: no prompt, no "Remember me" checkbox at all.
///
/// On clients running Windows Defender Credential Guard the OS blocks saved credentials by
/// design, and a stored TERMSRV credential is what makes the unavoidable fallback prompt
/// default "Remember me" to checked. There the connector stages no credential — only the
/// per-server UsernameHint, which pre-fills the LAPS account name in the prompt (without any
/// hint the prompt defaults the user name to the host's current account) while the checkbox
/// stays unchecked; the caller (ViewModel) copies the password for a paste.
///
/// Either way, both halves of any state are removed once the session process ends —
/// including anything a manually checked "Remember me" wrote during the session — so a
/// rotated LAPS password is never left remembered. A displaced pre-existing state is
/// captured first and restored. If the tool exits before the session does, a process-exit
/// hook removes anything still staged.
///
/// Lifecycle: one session is tracked per target. When a second session to the same target
/// starts before the first ends, the newer session owns the cleanup.
/// </summary>
public sealed class WindowsRdpConnector : IRdpConnectService
{
    private static readonly object SessionGate = new();
    private static readonly Dictionary<string, TrackedSession> Sessions = new(StringComparer.OrdinalIgnoreCase);
    private static bool _exitHookRegistered;

    /// <summary>
    /// How long the pre-connect probe waits for a TCP connection to the Remote Desktop port before
    /// concluding the host is unreachable. A LAN RDP connect completes in milliseconds; this only
    /// bounds the wait for a dead or port-filtered host.
    /// </summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    private readonly IRdpPortProbe _probe;

    public WindowsRdpConnector()
        : this(new TcpRdpPortProbe())
    {
    }

    internal WindowsRdpConnector(IRdpPortProbe probe)
        => _probe = probe;

    public async Task<Result> ConnectAsync(
        string computerName, string accountName, string password, CancellationToken ct = default)
    {
        if (!RdpSessionTarget.IsSafeToken(computerName) || !RdpSessionTarget.IsSafeToken(accountName))
        {
            return Result.Failure(
                LapsErrorCode.RdpClientUnavailable,
                "Computer or account name contains characters the RDP command line cannot carry.");
        }

        if (password.Length == 0)
        {
            return Result.Failure(LapsErrorCode.RdpCredentialStoreFailed, "No password to stage.");
        }

        // Preflight: never stage the LAPS credential (or launch the client) for a host that
        // cannot be reached on the Remote Desktop port. This fails fast with a clear status
        // instead of opening mstsc into a connection timeout — and keeps the secret out of the
        // Credential Manager for a host we cannot talk to. The password stays displayed so the
        // user can copy it and connect manually (e.g. via an RD Gateway).
        bool reachable = await _probe.IsReachableAsync(computerName, ProbeTimeout, ct).ConfigureAwait(false);
        if (!reachable)
        {
            return Result.Failure(
                LapsErrorCode.RdpHostUnreachable,
                $"Could not reach {computerName} on the Remote Desktop port (3389).");
        }

        return await Task.Run(() => ConnectCore(computerName, accountName, password), ct)
            .ConfigureAwait(false);
    }

    public bool CanUseSavedCredentials() => !CredentialGuardState.IsRunning();

    private static Result ConnectCore(string computerName, string accountName, string password)
    {
        string target = RdpSessionTarget.TargetName(computerName);
        string userName = RdpSessionTarget.LocalUserName(computerName, accountName);

        NativeCredentialManager.StoredCredential? originalCredential;
        string? originalUsernameHint;
        int generation;
        bool staged = false;
        lock (SessionGate)
        {
            RegisterExitHook();
            if (Sessions.TryGetValue(target, out TrackedSession? active))
            {
                // A session we started is still running: it already captured the user's
                // original state; we only supersede it as the cleanup owner.
                originalCredential = active.OriginalCredential;
                originalUsernameHint = active.OriginalUsernameHint;
                generation = active.Generation + 1;
            }
            else
            {
                originalCredential = TryReadExistingCredential(target);
                originalUsernameHint = TryReadExistingUsernameHint(computerName);
                generation = 1;
            }
        }

        // On Credential Guard clients the OS blocks saved credentials by design, and a
        // stored TERMSRV credential is what makes the unavoidable fallback prompt default
        // "Remember me" to checked. So there we stage no credential — only the UsernameHint,
        // which pre-fills the LAPS account name in the prompt (with no hint at all, CredUI
        // defaults the user name to the host's current account) without storing anything
        // secret. The ViewModel copies the password for a Ctrl+V paste.
        if (CredentialGuardState.IsRunning())
        {
            try
            {
                TerminalServerClientState.SetUsernameHint(computerName, userName);
                staged = true;
            }
            catch (Exception)
            {
                // Best effort: without the hint the prompt simply defaults the user name to
                // the current account; the status line still shows the name to type.
            }
        }
        else
        {
            try
            {
                NativeCredentialManager.Write(
                    target, userName, NativeCredentialManager.ToUnicodeBlob(password),
                    NativeCredentialManager.PersistEnterprise,
                    NativeCredentialManager.CredTypeDomainPassword);
                TerminalServerClientState.SetUsernameHint(computerName, userName);
                staged = true;
            }
            catch (Exception ex) when (ex is Win32Exception or System.Security.SecurityException or System.IO.IOException)
            {
                return Result.Failure(LapsErrorCode.RdpCredentialStoreFailed, ex.Message);
            }
        }

        Process process;
        try
        {
            var startInfo = new ProcessStartInfo("mstsc.exe")
            {
                Arguments = RdpSessionTarget.MstscArguments(computerName),
                UseShellExecute = false,
            };
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start returned null for mstsc.exe.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Never leave staged state behind when no session window came up.
            if (staged)
            {
                Cleanup(computerName, originalCredential, originalUsernameHint);
            }

            return Result.Failure(LapsErrorCode.RdpClientUnavailable, ex.Message);
        }

        lock (SessionGate)
        {
            Sessions[target] = new TrackedSession(generation, originalCredential, originalUsernameHint);
        }

        // The session is tracked even when nothing was staged: its cleanup removes anything a
        // manually checked "Remember me" wrote during the session, so nothing is remembered.
        _ = Task.Run(() => WaitAndCleanup(computerName, target, generation, process));
        return Result.Success();
    }

    private static NativeCredentialManager.StoredCredential? TryReadExistingCredential(string target)
    {
        try
        {
            return NativeCredentialManager.TryReadAny(target);
        }
        catch (Win32Exception)
        {
            // Best effort: a credential we cannot read is treated as absent, so the staged
            // one is removed (rather than restored) when the session ends.
            return null;
        }
    }

    private static string? TryReadExistingUsernameHint(string computerName)
    {
        try
        {
            return TerminalServerClientState.GetUsernameHint(computerName);
        }
        catch (Exception)
        {
            // Best effort: unreadable state is treated as absent and removed afterwards.
            return null;
        }
    }

    private static void WaitAndCleanup(string computerName, string target, int generation, Process process)
    {
        try
        {
            process.WaitForExit();
        }
        catch (Exception)
        {
            // WaitForExit can fault if the process handle is in an odd state; the cleanup
            // below is best effort regardless.
        }
        finally
        {
            process.Dispose();
        }

        NativeCredentialManager.StoredCredential? originalCredential;
        string? originalUsernameHint;
        lock (SessionGate)
        {
            if (!Sessions.TryGetValue(target, out TrackedSession? session) || session.Generation != generation)
            {
                return; // superseded by a newer session; that session owns the cleanup
            }

            Sessions.Remove(target);
            originalCredential = session.OriginalCredential;
            originalUsernameHint = session.OriginalUsernameHint;
        }

        Cleanup(computerName, originalCredential, originalUsernameHint);
    }

    /// <summary>
    /// Restores the user's original state when some was displaced, else deletes the staged
    /// credential and UsernameHint — including anything mstsc wrote during the session, so a
    /// rotated LAPS password is never left remembered.
    /// </summary>
    private static void Cleanup(
        string computerName, NativeCredentialManager.StoredCredential? originalCredential, string? originalUsernameHint)
    {
        string target = RdpSessionTarget.TargetName(computerName);
        try
        {
            if (originalCredential is { Type: NativeCredentialManager.CredTypeDomainPassword })
            {
                // The user's own RDP-saved credential was displaced; restore it exactly.
                NativeCredentialManager.Write(
                    target, originalCredential.UserName, originalCredential.Blob,
                    originalCredential.Persist, originalCredential.Type);
            }
            else
            {
                // Nothing was stored, or only a Generic entry (which staging never touches):
                // remove what we staged.
                NativeCredentialManager.Delete(target, NativeCredentialManager.CredTypeDomainPassword);
            }
        }
        catch (Win32Exception)
        {
            // Best effort; the staged entry then remains until the next connect replaces it
            // or the user removes it in the Windows credential settings.
        }

        try
        {
            if (originalUsernameHint is null)
            {
                TerminalServerClientState.DeleteUsernameHint(computerName);
            }
            else
            {
                TerminalServerClientState.SetUsernameHint(computerName, originalUsernameHint);
            }
        }
        catch (Exception)
        {
            // Best effort, same as above.
        }
    }

    private static void RegisterExitHook()
    {
        if (_exitHookRegistered)
        {
            return;
        }

        _exitHookRegistered = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupAll();
    }

    /// <summary>Best-effort removal of everything this tool staged (the tool exiting while sessions run).</summary>
    private static void CleanupAll()
    {
        KeyValuePair<string, TrackedSession>[] pending;
        lock (SessionGate)
        {
            pending = Sessions.ToArray();
            Sessions.Clear();
        }

        foreach (KeyValuePair<string, TrackedSession> entry in pending)
        {
            Cleanup(
                RdpSessionTarget.HostFromTargetName(entry.Key),
                entry.Value.OriginalCredential,
                entry.Value.OriginalUsernameHint);
        }
    }

    private sealed class TrackedSession
    {
        public TrackedSession(
            int generation,
            NativeCredentialManager.StoredCredential? originalCredential,
            string? originalUsernameHint)
            => (Generation, OriginalCredential, OriginalUsernameHint)
                = (generation, originalCredential, originalUsernameHint);

        public int Generation { get; }

        public NativeCredentialManager.StoredCredential? OriginalCredential { get; }

        public string? OriginalUsernameHint { get; }
    }
}
