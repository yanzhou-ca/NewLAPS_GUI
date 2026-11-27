using System.Diagnostics;
using Microsoft.Win32;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>One transactional, per-process RDP username-hint session.</summary>
internal sealed record RdpHintSession(Guid Id, string Server, string StagedHint);

/// <summary>Temporary mstsc username hint used to prefill the interactive sign-in prompt.</summary>
internal static class TerminalServerClientState
{
    private sealed record SessionRecord(
        string Path,
        string? StagedHint,
        long CreatedTicks,
        int OwnerPid,
        long OwnerStartTicks,
        int ClientPid,
        long ClientStartTicks,
        bool Complete);

    internal readonly record struct ProcessIdentity(bool Running, long StartTicks);

    private const string ServersKeyPath = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string UsernameHintValueName = "UsernameHint";
    private const string SessionsKeyName = "NewLapsGuiSessions";
    private const string OwnerPidValueName = "OwnerPid";
    private const string OwnerStartTicksValueName = "OwnerStartTicks";
    private const string ClientPidValueName = "ClientPid";
    private const string ClientStartTicksValueName = "ClientStartTicks";
    private const string CreatedTicksValueName = "CreatedTicks";
    private const string CompleteValueName = "Complete";
    private const string StagedUsernameHintValueName = "StagedUsernameHint";
    private const string OriginalHintExistsValueName = "NewLapsGuiOriginalHintExists";
    private const string OriginalHintValueName = "NewLapsGuiOriginalHint";
    private const string MutexPrefix = @"Global\NewLapsGui.RdpHint.";
    private static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClientLaunchLease = TimeSpan.FromSeconds(60);

    public static RdpHintSession BeginHintSession(string server, string stagedHint, int ownerProcessId)
    {
        ValidateServer(server);
        if (stagedHint is null)
        {
            throw new ArgumentNullException(nameof(stagedHint));
        }

        if (ownerProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ownerProcessId));
        }

        using Mutex mutex = AcquireServerMutex(server);
        try
        {
            using RegistryKey servers = Registry.CurrentUser.CreateSubKey(ServersKeyPath);
            using RegistryKey serverKey = servers.CreateSubKey(server);
            ReconcileStaleSessions(serverKey);
            List<SessionRecord> activeSessions = ReadSessionRecords(serverKey);

            // Read even when another session is active so a wrong type or read failure fails closed
            // instead of being silently replaced by the new staged value.
            string? previousHint = ReadHint(serverKey);
            bool hasActiveSessions = activeSessions.Count > 0;
            bool originalExists;
            string? originalHint;
            if (hasActiveSessions)
            {
                (originalExists, originalHint) = ReadOriginalHint(serverKey);
            }
            else
            {
                originalExists = previousHint is not null;
                originalHint = previousHint;
            }

            Guid sessionId = Guid.NewGuid();
            var session = new RdpHintSession(sessionId, server, stagedHint);
            string sessionPath = SessionsKeyName + @"\" + sessionId.ToString("D");
            long createdTicks = NextCreatedTicks(activeSessions);
            ProcessIdentity ownerIdentity = GetProcessIdentity(ownerProcessId);
            if (!ownerIdentity.Running || ownerIdentity.StartTicks <= 0)
            {
                throw new InvalidOperationException("The RDP hint owner process identity could not be captured.");
            }

            long ownerStartTicks = ownerIdentity.StartTicks;
            try
            {
                if (!hasActiveSessions)
                {
                    WriteOriginalHint(serverKey, originalExists, originalHint);
                }

                // Complete is the commit marker: partial initialization is safe to reconcile away.
                using (RegistryKey sessionKey = serverKey.CreateSubKey(sessionPath))
                {
                    sessionKey.SetValue(OwnerPidValueName, ownerProcessId, RegistryValueKind.DWord);
                    sessionKey.SetValue(OwnerStartTicksValueName, ownerStartTicks, RegistryValueKind.QWord);
                    sessionKey.SetValue(ClientPidValueName, 0, RegistryValueKind.DWord);
                    sessionKey.SetValue(ClientStartTicksValueName, 0L, RegistryValueKind.QWord);
                    sessionKey.SetValue(CreatedTicksValueName, createdTicks, RegistryValueKind.QWord);
                    sessionKey.SetValue(StagedUsernameHintValueName, stagedHint, RegistryValueKind.String);
                    sessionKey.Flush();
                    sessionKey.SetValue(CompleteValueName, 1, RegistryValueKind.DWord);
                    sessionKey.Flush();
                }

                serverKey.SetValue(UsernameHintValueName, stagedHint, RegistryValueKind.String);
                return session;
            }
            catch
            {
                RollbackFailedBegin(
                    serverKey, sessionPath, stagedHint, previousHint, hasActiveSessions);
                throw;
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    public static void AttachClientProcess(RdpHintSession session, int clientProcessId)
        => AttachClientProcess(session, clientProcessId, processId =>
        {
            ProcessIdentity identity = GetProcessIdentity(processId);
            if (!identity.Running)
            {
                throw new InvalidOperationException("The RDP client process is not running.");
            }

            return identity.StartTicks;
        });

    internal static void AttachClientProcess(
        RdpHintSession session, int clientProcessId, Func<int, long> captureClientStartTicks)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        if (clientProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clientProcessId));
        }

        if (captureClientStartTicks is null)
        {
            throw new ArgumentNullException(nameof(captureClientStartTicks));
        }

        using Mutex mutex = AcquireServerMutex(session.Server);
        try
        {
            using RegistryKey? servers = Registry.CurrentUser.OpenSubKey(ServersKeyPath, writable: true);
            using RegistryKey? serverKey = servers?.OpenSubKey(session.Server, writable: true);
            if (serverKey is null)
            {
                throw new InvalidOperationException("The RDP hint session no longer exists.");
            }

            string sessionPath = SessionsKeyName + @"\" + session.Id.ToString("D");
            using RegistryKey? sessionKey = serverKey.OpenSubKey(sessionPath, writable: true);
            if (sessionKey is null)
            {
                throw new InvalidOperationException("The RDP hint session no longer exists.");
            }

            EnsureComplete(sessionKey);
            int ownerPid = ReadRequiredInt(sessionKey, OwnerPidValueName);
            long ownerStartTicks = ReadRequiredInt64(sessionKey, OwnerStartTicksValueName);
            int existingClientPid = ReadRequiredInt(sessionKey, ClientPidValueName);
            long existingClientStartTicks = ReadRequiredInt64(sessionKey, ClientStartTicksValueName);
            long createdTicks = ReadRequiredInt64(sessionKey, CreatedTicksValueName);
            string? stagedHint = ReadRequiredString(sessionKey, StagedUsernameHintValueName);
            if (ownerPid <= 0 || ownerStartTicks <= 0 || existingClientPid < 0
                || existingClientStartTicks < 0
                || (existingClientPid > 0 && existingClientStartTicks <= 0)
                || createdTicks <= 0
                || !string.Equals(stagedHint, session.StagedHint, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The RDP hint session record is invalid.");
            }

            if (existingClientPid != 0 && existingClientPid != clientProcessId)
            {
                throw new InvalidOperationException("The RDP hint session already has another client process.");
            }

            // Persist identity before publishing the PID. A failed attach remains bounded by the
            // clientPid=0 launch lease and can still be ended through its complete record.
            long clientStartTicks = captureClientStartTicks(clientProcessId);
            if (clientStartTicks <= 0)
            {
                throw new InvalidOperationException("The RDP client process identity could not be captured.");
            }
            sessionKey.SetValue(ClientStartTicksValueName, clientStartTicks, RegistryValueKind.QWord);
            sessionKey.SetValue(ClientPidValueName, clientProcessId, RegistryValueKind.DWord);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    public static void EndHintSession(RdpHintSession session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        using Mutex mutex = AcquireServerMutex(session.Server);
        try
        {
            using RegistryKey? servers = Registry.CurrentUser.OpenSubKey(ServersKeyPath, writable: true);
            using RegistryKey? serverKey = servers?.OpenSubKey(session.Server, writable: true);
            if (serverKey is null)
            {
                return;
            }

            string sessionPath = SessionsKeyName + @"\" + session.Id.ToString("D");
            string stagedHint;
            using (RegistryKey? sessionKey = serverKey.OpenSubKey(sessionPath, writable: false))
            {
                if (sessionKey is null)
                {
                    return;
                }

                EnsureComplete(sessionKey);
                stagedHint = ReadRequiredString(sessionKey, StagedUsernameHintValueName);
                if (!string.Equals(stagedHint, session.StagedHint, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("The RDP hint session record does not match its staged hint.");
                }
            }

            // A failed End can leave phantom records. Remove them before choosing the next hint so
            // an older live session never reinstates a newer stale session's username.
            ReconcileStaleSessions(serverKey);
            using (RegistryKey? remainingSessionKey = serverKey.OpenSubKey(sessionPath, writable: false))
            {
                if (remainingSessionKey is null)
                {
                    return;
                }
            }

            List<SessionRecord> remainingSessions = ReadSessionRecords(serverKey)
                .Where(record => !string.Equals(record.Path, sessionPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            string? currentHint = ReadHint(serverKey);
            if (string.Equals(currentHint, stagedHint, StringComparison.Ordinal))
            {
                if (remainingSessions.Count > 0)
                {
                    RestoreNewestHint(serverKey, remainingSessions);
                }
                else
                {
                    // Restore before deleting the last record so a failed write remains retryable.
                    (bool originalExists, string? originalHint) = ReadOriginalHint(serverKey);
                    RestoreOriginalHint(serverKey, originalExists, originalHint);
                }
            }

            serverKey.DeleteSubKey(sessionPath, throwOnMissingSubKey: false);
            if (remainingSessions.Count == 0)
            {
                CleanPrivateState(serverKey);
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void ReconcileStaleSessions(RegistryKey serverKey)
        => ReconcileStaleSessions(serverKey, GetProcessIdentity);

    internal static void ReconcileStaleSessions(
        RegistryKey serverKey,
        Func<int, ProcessIdentity> inspectProcess)
    {
        List<SessionRecord> sessions = ReadSessionRecords(serverKey);
        if (sessions.Count == 0)
        {
            CleanPrivateState(serverKey);
            return;
        }

        List<SessionRecord> staleSessions = sessions
            .Where(session => IsSessionStale(session, inspectProcess))
            .ToList();
        if (staleSessions.Count == 0)
        {
            return;
        }

        List<SessionRecord> remainingSessions = sessions
            .Where(session => !staleSessions.Contains(session))
            .ToList();
        string? currentHint = ReadHint(serverKey);
        bool currentHintWasRemoved = staleSessions.Any(session =>
            session.StagedHint is not null
            && string.Equals(currentHint, session.StagedHint, StringComparison.Ordinal));

        // Restore before deleting ownership records so a failed registry write remains retryable.
        // An unrelated current hint is external state and must never be overwritten.
        if (currentHintWasRemoved)
        {
            if (remainingSessions.Count > 0)
            {
                RestoreNewestHint(serverKey, remainingSessions);
            }
            else
            {
                (bool originalExists, string? originalHint) = ReadOriginalHint(serverKey);
                RestoreOriginalHint(serverKey, originalExists, originalHint);
            }
        }

        foreach (SessionRecord staleSession in staleSessions)
        {
            serverKey.DeleteSubKey(staleSession.Path, throwOnMissingSubKey: false);
        }

        if (remainingSessions.Count == 0)
        {
            CleanPrivateState(serverKey);
        }
    }

    private static List<SessionRecord> ReadSessionRecords(RegistryKey serverKey)
    {
        using RegistryKey? sessionsKey = serverKey.OpenSubKey(SessionsKeyName, writable: false);
        if (sessionsKey is null)
        {
            return [];
        }

        var sessions = new List<SessionRecord>();
        foreach (string sessionName in sessionsKey.GetSubKeyNames())
        {
            if (!Guid.TryParseExact(sessionName, "D", out _))
            {
                throw new InvalidDataException("The RDP hint session registry contains an invalid session ID.");
            }

            string sessionPath = SessionsKeyName + @"\" + sessionName;
            using RegistryKey? sessionKey = serverKey.OpenSubKey(sessionPath, writable: false);
            if (sessionKey is not null)
            {
                sessions.Add(ReadSessionRecord(sessionKey, sessionPath));
            }
        }

        return sessions;
    }

    private static SessionRecord ReadSessionRecord(RegistryKey sessionKey, string sessionPath)
    {
        bool complete = IsComplete(sessionKey);
        bool hasStagedHint = TryReadOptionalString(
            sessionKey, StagedUsernameHintValueName, out string? stagedHint);
        bool hasOwnerPid = TryReadOptionalInt(sessionKey, OwnerPidValueName, out int ownerPid);
        bool hasOwnerStartTicks = TryReadOptionalInt64(
            sessionKey, OwnerStartTicksValueName, out long ownerStartTicks);
        bool hasClientPid = TryReadOptionalInt(sessionKey, ClientPidValueName, out int clientPid);
        bool hasClientStartTicks = TryReadOptionalInt64(
            sessionKey, ClientStartTicksValueName, out long clientStartTicks);
        bool hasCreatedTicks = TryReadOptionalInt64(
            sessionKey, CreatedTicksValueName, out long createdTicks);

        // A missing commit marker means initialization was interrupted. Read whatever hint is
        // recoverable, but never make missing process fields fatal to reconciliation.
        if (!complete)
        {
            return new SessionRecord(
                sessionPath,
                hasStagedHint ? stagedHint : null,
                hasCreatedTicks ? createdTicks : 0,
                hasOwnerPid ? ownerPid : 0,
                hasOwnerStartTicks ? ownerStartTicks : 0,
                hasClientPid ? clientPid : 0,
                hasClientStartTicks ? clientStartTicks : 0,
                Complete: false);
        }

        if (!hasStagedHint || stagedHint is null || !hasOwnerPid || ownerPid <= 0
            || !hasOwnerStartTicks || ownerStartTicks < 0 || !hasClientPid || clientPid < 0
            || !hasClientStartTicks || clientStartTicks < 0 || !hasCreatedTicks || createdTicks <= 0)
        {
            throw new InvalidDataException("The complete RDP hint session record is invalid.");
        }

        return new SessionRecord(
            sessionPath,
            stagedHint,
            createdTicks,
            ownerPid,
            ownerStartTicks,
            clientPid,
            clientStartTicks,
            Complete: true);
    }

    private static bool IsSessionStale(SessionRecord session)
        => IsSessionStale(session, GetProcessIdentity);

    private static bool IsSessionStale(SessionRecord session, Func<int, ProcessIdentity> inspectProcess)
    {
        if (!session.Complete)
        {
            return true;
        }

        if (session.ClientPid > 0)
        {
            if (session.OwnerStartTicks <= 0 || session.ClientStartTicks <= 0)
            {
                return true;
            }

            ProcessIdentity client = inspectProcess(session.ClientPid);
            return !client.Running || ProcessStartTimeMismatch(session.ClientStartTicks, client.StartTicks);
        }

        ProcessIdentity owner = inspectProcess(session.OwnerPid);
        return !owner.Running
            || ProcessStartTimeMismatch(session.OwnerStartTicks, owner.StartTicks)
            || DateTime.UtcNow.Ticks - session.CreatedTicks > ClientLaunchLease.Ticks;
    }

    private static bool ProcessStartTimeMismatch(long recordedStartTicks, long actualStartTicks)
        // A zero actual value means inspection failed; it is not evidence of PID reuse.
        => recordedStartTicks > 0 && actualStartTicks > 0 && recordedStartTicks != actualStartTicks;

    private static void RestoreNewestHint(RegistryKey serverKey, IReadOnlyCollection<SessionRecord> sessions)
    {
        SessionRecord newest = sessions.OrderByDescending(session => session.CreatedTicks).First();
        RestoreHint(serverKey, newest.StagedHint!);
    }

    private static long NextCreatedTicks(IReadOnlyCollection<SessionRecord> activeSessions)
    {
        long latestCreatedTicks = activeSessions.Count == 0
            ? 0
            : activeSessions.Max(session => session.CreatedTicks);
        if (latestCreatedTicks == long.MaxValue)
        {
            throw new InvalidDataException("The RDP hint session creation timestamp is exhausted.");
        }

        // Remain strictly newer even when multiple launches share a clock tick or the clock moves back.
        return Math.Max(DateTime.UtcNow.Ticks, latestCreatedTicks + 1);
    }

    private static bool HasActiveSessions(RegistryKey serverKey)
        => ReadSessionRecords(serverKey).Count > 0;

    private static string? ReadHint(RegistryKey serverKey)
        => ReadOptionalString(serverKey, UsernameHintValueName);

    private static (bool Exists, string? Hint) ReadOriginalHint(RegistryKey serverKey)
    {
        int? exists = ReadOptionalInt(serverKey, OriginalHintExistsValueName);
        string? hint = ReadOptionalString(serverKey, OriginalHintValueName);
        if (exists is null)
        {
            throw new InvalidDataException("The RDP hint original-state marker is missing.");
        }

        if (exists is not 0 and not 1)
        {
            throw new InvalidDataException("The RDP hint original-state marker is invalid.");
        }

        if ((exists == 1) != (hint is not null))
        {
            throw new InvalidDataException("The RDP hint original-state values are inconsistent.");
        }

        return (exists == 1, hint);
    }

    private static void WriteOriginalHint(RegistryKey serverKey, bool exists, string? hint)
    {
        // Write the payload before its marker so an interrupted first capture can be repeated safely.
        if (exists)
        {
            serverKey.SetValue(OriginalHintValueName, hint!, RegistryValueKind.String);
        }
        else
        {
            serverKey.DeleteValue(OriginalHintValueName, throwOnMissingValue: false);
        }

        serverKey.SetValue(OriginalHintExistsValueName, exists ? 1 : 0, RegistryValueKind.DWord);
    }

    private static void RestoreOriginalHint(RegistryKey serverKey, bool exists, string? hint)
        => RestoreHint(serverKey, exists ? hint : null);

    private static void RestoreHint(RegistryKey serverKey, string? hint)
    {
        if (hint is null)
        {
            serverKey.DeleteValue(UsernameHintValueName, throwOnMissingValue: false);
        }
        else
        {
            serverKey.SetValue(UsernameHintValueName, hint, RegistryValueKind.String);
        }
    }

    private static void RollbackFailedBegin(
        RegistryKey serverKey,
        string sessionPath,
        string stagedHint,
        string? previousHint,
        bool hadActiveSessions)
    {
        try
        {
            if (string.Equals(ReadHint(serverKey), stagedHint, StringComparison.Ordinal))
            {
                RestoreHint(serverKey, previousHint);
            }
        }
        catch (Exception)
        {
            // Preserve the staging exception; the next launch will fail closed on the same read.
        }

        try
        {
            serverKey.DeleteSubKey(sessionPath, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
            // A leftover record is safer than losing the only ownership information.
        }

        if (!hadActiveSessions)
        {
            try
            {
                if (!HasActiveSessions(serverKey))
                {
                    CleanPrivateState(serverKey);
                }
            }
            catch (Exception)
            {
                // Best-effort rollback; the original exception is surfaced to the caller.
            }
        }
    }

    private static void CleanPrivateState(RegistryKey serverKey)
    {
        serverKey.DeleteSubKeyTree(SessionsKeyName, throwOnMissingSubKey: false);
        serverKey.DeleteValue(OriginalHintExistsValueName, throwOnMissingValue: false);
        serverKey.DeleteValue(OriginalHintValueName, throwOnMissingValue: false);
    }

    private static void EnsureComplete(RegistryKey sessionKey)
    {
        if (!IsComplete(sessionKey))
        {
            throw new InvalidDataException("The RDP hint session record is incomplete.");
        }
    }

    private static bool IsComplete(RegistryKey sessionKey)
        => TryReadOptionalInt(sessionKey, CompleteValueName, out int complete) && complete == 1;

    private static bool TryReadOptionalString(RegistryKey key, string valueName, out string? value)
    {
        value = null;
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)
            || key.GetValueKind(valueName) != RegistryValueKind.String)
        {
            return false;
        }

        value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        return value is not null;
    }

    private static bool TryReadOptionalInt(RegistryKey key, string valueName, out int value)
    {
        value = 0;
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)
            || key.GetValueKind(valueName) != RegistryValueKind.DWord)
        {
            return false;
        }

        value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as int? ?? 0;
        return true;
    }

    private static bool TryReadOptionalInt64(RegistryKey key, string valueName, out long value)
    {
        value = 0;
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)
            || key.GetValueKind(valueName) != RegistryValueKind.QWord)
        {
            return false;
        }

        value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as long? ?? 0;
        return true;
    }

    private static string? ReadOptionalString(RegistryKey key, string valueName)
    {
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        RegistryValueKind kind = key.GetValueKind(valueName);
        if (kind != RegistryValueKind.String)
        {
            throw new InvalidDataException($"Registry value {valueName} must be a string.");
        }

        return key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
            ?? throw new InvalidDataException($"Registry value {valueName} could not be read as a string.");
    }

    private static string ReadRequiredString(RegistryKey key, string valueName)
        => ReadOptionalString(key, valueName)
            ?? throw new InvalidDataException($"Registry value {valueName} is missing.");

    private static int? ReadOptionalInt(RegistryKey key, string valueName)
    {
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        RegistryValueKind kind = key.GetValueKind(valueName);
        if (kind != RegistryValueKind.DWord)
        {
            throw new InvalidDataException($"Registry value {valueName} must be a DWORD.");
        }

        return key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as int?
            ?? throw new InvalidDataException($"Registry value {valueName} could not be read as a DWORD.");
    }

    private static long? ReadOptionalInt64(RegistryKey key, string valueName)
    {
        if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        if (key.GetValueKind(valueName) != RegistryValueKind.QWord)
        {
            throw new InvalidDataException($"Registry value {valueName} must be a QWORD.");
        }

        return key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as long?
            ?? throw new InvalidDataException($"Registry value {valueName} could not be read as a QWORD.");
    }

    private static int ReadRequiredInt(RegistryKey key, string valueName)
        => ReadOptionalInt(key, valueName)
            ?? throw new InvalidDataException($"Registry value {valueName} is missing.");

    private static long ReadRequiredInt64(RegistryKey key, string valueName)
        => ReadOptionalInt64(key, valueName)
            ?? throw new InvalidDataException($"Registry value {valueName} is missing.");

    private static ProcessIdentity GetProcessIdentity(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return new ProcessIdentity(Running: false, StartTicks: 0);
            }

            try
            {
                return new ProcessIdentity(Running: true, process.StartTime.ToUniversalTime().Ticks);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process exists, but PID-only identity is not safe against PID reuse.
                return new ProcessIdentity(Running: true, StartTicks: 0);
            }
        }
        catch (ArgumentException)
        {
            return new ProcessIdentity(Running: false, StartTicks: 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Failure to inspect a process is not proof that it is gone.
            return new ProcessIdentity(Running: true, StartTicks: 0);
        }
    }

    private static Mutex AcquireServerMutex(string server)
    {
        ValidateServer(server);
        string userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        string hash;
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            byte[] bytes = sha256.ComputeHash(
                System.Text.Encoding.UTF8.GetBytes(userSid + "\n" + server.ToUpperInvariant()));
            hash = BitConverter.ToString(bytes).Replace("-", string.Empty);
        }

        var mutex = new Mutex(false, MutexPrefix + hash);
        try
        {
            try
            {
                if (!mutex.WaitOne(MutexTimeout))
                {
                    throw new TimeoutException("Timed out waiting for the RDP hint registry mutex.");
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous owner crashed. Its registry session records are reconciled below.
            }

            return mutex;
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private static void ValidateServer(string server)
    {
        if (!RdpSessionTarget.IsSafeHostName(server))
        {
            throw new ArgumentException("The server name is not a safe RDP host.", nameof(server));
        }
    }
}
