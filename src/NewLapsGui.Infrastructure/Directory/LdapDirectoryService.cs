using System.DirectoryServices.Protocols;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Directory;

/// <summary>
/// Talks to Active Directory over LDAP as the current Windows user (integrated/Negotiate auth)
/// using <see cref="System.DirectoryServices.Protocols"/> (detailed-design §5). It reads raw
/// LAPS attributes and writes the expiration attribute to force rotation; it performs no
/// decryption and applies no source-selection policy. Expected failures are returned as
/// <see cref="Result"/>s; LDAP exceptions are mapped via <see cref="LdapErrorMapper"/>.
/// </summary>
public sealed class LdapDirectoryService : IDirectoryService
{
    private const string LegacyPasswordAttribute = "ms-Mcs-AdmPwd";
    private const string LegacyExpirationAttribute = "ms-Mcs-AdmPwdExpirationTime";
    private const string WindowsPasswordAttribute = "msLAPS-Password";
    private const string WindowsEncryptedPasswordAttribute = "msLAPS-EncryptedPassword";
    private const string WindowsExpirationAttribute = "msLAPS-PasswordExpirationTime";
    private const string DefaultNamingContextAttribute = "defaultNamingContext";

    // General (non-LAPS) computer attributes that enrich the result card. All are standard,
    // non-confidential, and readable by default.
    private const string OperatingSystemAttribute = "operatingSystem";
    private const string OperatingSystemVersionAttribute = "operatingSystemVersion";
    private const string LastLogonTimestampAttribute = "lastLogonTimestamp";
    private const string UserAccountControlAttribute = "userAccountControl";

    private static readonly TimeSpan LdapOperationTimeout = TimeSpan.FromSeconds(30);

    // Cached once RootDSE succeeds so subsequent queries and suggestions avoid a second
    // RootDSE round-trip on every lookup.
    private volatile string? _cachedDefaultNamingContext;

    public Result<DomainInfo> DetectCurrentDomain()
    {
        // Distinguish "no domain" from "DC unreachable" up front (proposal §6.1 / design §5.4).
        if (!IsDomainJoined())
        {
            return Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined);
        }

        try
        {
            using LdapConnection connection = CreateConnection();
            string? namingContext = ReadRootDseValue(
                connection, DefaultNamingContextAttribute, CancellationToken.None);
            if (string.IsNullOrEmpty(namingContext))
            {
                return Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined);
            }

            _cachedDefaultNamingContext = namingContext!;
            return Result<DomainInfo>.Success(
                new DomainInfo(DomainDnsFromNamingContext(namingContext!), namingContext!));
        }
        catch (LdapException ex)
        {
            return Result<DomainInfo>.Failure(LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    public Task<Result<ComputerLapsAttributes>> FindComputerAsync(
        string shortHostName, CancellationToken ct = default)
        => Task.Run(() => FindComputer(shortHostName, ct), ct);

    public Task<Result<IReadOnlyList<string>>> FindSimilarComputerNamesAsync(
        string namePrefix, int maxResults, CancellationToken ct = default)
        => Task.Run(() => FindSimilarComputerNames(namePrefix, maxResults, ct), ct);

    private Result<IReadOnlyList<string>> FindSimilarComputerNames(
        string namePrefix, int maxResults, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using LdapConnection connection = CreateConnection(ct);
            ct.ThrowIfCancellationRequested();
            string? baseDn = GetOrReadDefaultNamingContext(connection, ct);
            if (string.IsNullOrEmpty(baseDn))
            {
                return Result<IReadOnlyList<string>>.Failure(LapsErrorCode.NotDomainJoined);
            }

            // Prefix-only (no *x* substring): sAMAccountName is indexed, so a leading-substring
            // match is fast even on large domains, whereas a substring would be an unindexed full
            // scan and would turn this into a directory browser. objectCategory=computer keeps
            // it to computer accounts; the user's input is RFC 4515-escaped so a typed '*' or
            // '(' cannot alter the filter — the '*' wildcard is added by the code.
            string filter =
                $"(&(objectCategory=computer)(sAMAccountName={LdapFilterEscaper.Escape(namePrefix)}*))";

            var request = new SearchRequest(
                baseDn, filter, SearchScope.Subtree, "sAMAccountName");
            // Server-side cap (one extra so the caller can detect truncation); the loop below
            // also caps client-side in case the server ignores SizeLimit.
            request.SizeLimit = maxResults;

            var response = (SearchResponse)SendRequest(connection, request, ct);
            return ProcessSimilarComputerNamesResponse(
                response.ResultCode,
                response.Entries.Cast<SearchResultEntry>()
                    .Select(entry => GetString(entry, "sAMAccountName")),
                maxResults,
                diagnostic: null);
        }
        catch (DirectoryOperationException ex)
        {
            ct.ThrowIfCancellationRequested();
            if (ex.Response is SearchResponse { ResultCode: ResultCode.SizeLimitExceeded } partialResponse)
            {
                // SizeLimitExceeded still carries the entries collected before the server cap.
                // Treat them as a successful bounded suggestion list instead of discarding them.
                return ProcessSimilarComputerNamesResponse(
                    partialResponse.ResultCode,
                    partialResponse.Entries.Cast<SearchResultEntry>()
                        .Select(entry => GetString(entry, "sAMAccountName")),
                    maxResults,
                    diagnostic: null);
            }

            return Result<IReadOnlyList<string>>.Failure(MapOperation(ex, LdapOperation.Read), ex.Message);
        }
        catch (LdapException ex)
        {
            ct.ThrowIfCancellationRequested();
            return Result<IReadOnlyList<string>>.Failure(
                LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    internal static Result<IReadOnlyList<string>> ProcessSimilarComputerNamesResponse(
        ResultCode resultCode,
        IEnumerable<string?> samAccountNames,
        int maxResults,
        string? diagnostic)
    {
        if (resultCode is not (ResultCode.Success or ResultCode.SizeLimitExceeded))
        {
            return Result<IReadOnlyList<string>>.Failure(
                LdapErrorMapper.MapResultCode(resultCode, LdapOperation.Read), diagnostic);
        }

        var names = new List<string>();
        foreach (string? sam in samAccountNames)
        {
            if (names.Count >= maxResults)
            {
                break;
            }

            if (sam is null)
            {
                continue;
            }

            // Computer sAMAccountNames end in '$'; strip it to get the short name the user types.
            names.Add(sam.EndsWith("$", StringComparison.Ordinal)
                ? sam.Substring(0, sam.Length - 1)
                : sam);
        }

        return Result<IReadOnlyList<string>>.Success(names);
    }

    private Result<ComputerLapsAttributes> FindComputer(string shortHostName, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using LdapConnection connection = CreateConnection(ct);
            ct.ThrowIfCancellationRequested();
            string? baseDn = GetOrReadDefaultNamingContext(connection, ct);
            if (string.IsNullOrEmpty(baseDn))
            {
                return Result<ComputerLapsAttributes>.Failure(LapsErrorCode.NotDomainJoined);
            }

            // RFC 4515-escaped to keep the host name from altering the filter (design §9.2).
            string filter =
                $"(&(objectCategory=computer)(sAMAccountName={LdapFilterEscaper.Escape(shortHostName)}$))";

            var request = new SearchRequest(
                baseDn, filter, SearchScope.Subtree,
                LegacyPasswordAttribute, LegacyExpirationAttribute,
                WindowsPasswordAttribute, WindowsEncryptedPasswordAttribute,
                WindowsExpirationAttribute, "distinguishedName",
                OperatingSystemAttribute, OperatingSystemVersionAttribute,
                LastLogonTimestampAttribute, UserAccountControlAttribute);

            var response = (SearchResponse)SendRequest(connection, request, ct);
            if (response.Entries.Count == 0)
            {
                return Result<ComputerLapsAttributes>.Failure(LapsErrorCode.ComputerNotFound);
            }

            SearchResultEntry entry = response.Entries[0];

            // HasWindowsEncryptedPassword is set from attribute presence only; the encrypted
            // blob bytes are never returned (decryption is delegated — design §5.3).
            var attributes = new ComputerLapsAttributes(
                ComputerName: shortHostName,
                DistinguishedName: entry.DistinguishedName,
                LegacyPassword: GetString(entry, LegacyPasswordAttribute),
                LegacyExpirationFileTime: GetLong(entry, LegacyExpirationAttribute),
                WindowsCleartextJson: GetString(entry, WindowsPasswordAttribute),
                EncryptedPasswordBlob: GetBytes(entry, WindowsEncryptedPasswordAttribute),
                WindowsExpirationFileTime: GetLong(entry, WindowsExpirationAttribute),
                OperatingSystem: GetString(entry, OperatingSystemAttribute),
                OperatingSystemVersion: GetString(entry, OperatingSystemVersionAttribute),
                LastLogonFileTime: GetLong(entry, LastLogonTimestampAttribute),
                UserAccountControl: GetLong(entry, UserAccountControlAttribute));

            return Result<ComputerLapsAttributes>.Success(attributes);
        }
        catch (DirectoryOperationException ex)
        {
            ct.ThrowIfCancellationRequested();
            return Result<ComputerLapsAttributes>.Failure(MapOperation(ex, LdapOperation.Read), ex.Message);
        }
        catch (LdapException ex)
        {
            ct.ThrowIfCancellationRequested();
            return Result<ComputerLapsAttributes>.Failure(
                LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    public Task<Result> MarkPasswordExpiredAsync(
        string computerDistinguishedName, LapsSource source, CancellationToken ct = default)
        => Task.Run(() => MarkPasswordExpired(computerDistinguishedName, source, ct), ct);

    private static Result MarkPasswordExpired(
        string distinguishedName, LapsSource source, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using LdapConnection connection = CreateConnection(ct);
            ct.ThrowIfCancellationRequested();

            // Legacy expires by writing 0; Windows LAPS expires by writing "now" (design §5.3).
            (string attributeName, string value) = source == LapsSource.LegacyLapsCleartext
                ? (LegacyExpirationAttribute, "0")
                : (WindowsExpirationAttribute,
                   FileTimeConverter.ToFileTimeUtcNow().ToString(CultureInfo.InvariantCulture));

            var modification = new DirectoryAttributeModification
            {
                Name = attributeName,
                Operation = DirectoryAttributeOperation.Replace,
            };
            modification.Add(value);

            // Once SendRequest begins, abort cannot establish whether the server applied the
            // modify. SendModify preserves that ambiguity instead of mapping it to an ordinary
            // connection failure or throwing cancellation as though nothing changed.
            return SendModify(
                () => SendRequest(connection, new ModifyRequest(distinguishedName, modification), ct), ct);
        }
        catch (DirectoryOperationException ex)
        {
            ct.ThrowIfCancellationRequested();
            return Result.Failure(MapOperation(ex, LdapOperation.Modify), ex.Message);
        }
        catch (LdapException ex)
        {
            ct.ThrowIfCancellationRequested();
            return Result.Failure(LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    internal static Result SendModify(Func<DirectoryResponse> sendModify, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool sendBegan = false;
        try
        {
            sendBegan = true;
            sendModify();
            ct.ThrowIfCancellationRequested();
            return Result.Success();
        }
        catch (DirectoryOperationException)
        {
            // A server response is definitive and is mapped by the outer operation handler.
            throw;
        }
        catch (OperationCanceledException) when (sendBegan)
        {
            return Result.Failure(
                LapsErrorCode.RotationOutcomeUnknown,
                "The LDAP modify was sent, but cancellation prevented confirming its outcome.");
        }
        catch (LdapException) when (sendBegan)
        {
            return Result.Failure(
                LapsErrorCode.RotationOutcomeUnknown,
                "The LDAP modify was sent, but a timeout or connection loss prevented confirming its outcome.");
        }
    }

    private static LapsErrorCode MapOperation(DirectoryOperationException ex, LdapOperation operation)
        => LdapErrorMapper.MapResultCode(ex.Response?.ResultCode ?? ResultCode.Other, operation);

    private static LdapConnection CreateConnection(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        LdapConnection connection = CreateUnboundConnection();
        try
        {
            // .NET Framework's LdapConnection has no BeginBind/EndBind. Run the synchronous native
            // bind on an observed worker with an explicit deadline instead of letting ldap_bind_s
            // block the caller. Disposal happens on the waiting thread, never a cancel callback.
            RunBoundedBind(connection.Bind, connection.Dispose, ct, LdapOperationTimeout);
            return connection;
        }
        catch
        {
            DisposeSafely(connection.Dispose);
            throw;
        }
    }

    internal static LdapConnection CreateUnboundConnection()
    {
        // Serverless bind: the DC locator picks a DC. AuthType.Negotiate with no credentials
        // uses the current Windows logon identity (Kerberos/NTLM) — design §5.2.
        var connection = new LdapConnection(new LdapDirectoryIdentifier(null!));
        try
        {
            connection.AuthType = AuthType.Negotiate;
            connection.AutoBind = true;
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.Signing = true;
            connection.SessionOptions.Sealing = true;
            if (!connection.SessionOptions.Signing || !connection.SessionOptions.Sealing)
            {
                throw new LdapException("LDAP signing and sealing could not be enabled.");
            }

            // Retained for the protocol's own deadlines. RunBoundedBind and RunBoundedApm enforce
            // the same 30-second caller-side policy independently on .NET Framework.
            connection.Timeout = LdapOperationTimeout;
            return connection;
        }
        catch
        {
            // Never bind a connection whose required transport security could not be configured.
            DisposeSafely(connection.Dispose);
            throw;
        }
    }

    private static string? ReadRootDseValue(
        LdapConnection connection, string attributeName, CancellationToken ct)
    {
        var request = new SearchRequest(string.Empty, "(objectClass=*)", SearchScope.Base, attributeName);
        var response = (SearchResponse)SendRequest(connection, request, ct);
        return response.Entries.Count == 0 ? null : GetString(response.Entries[0], attributeName);
    }

    internal static DirectoryResponse SendRequest(
        LdapConnection connection, DirectoryRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return RunBoundedApm(
            (callback, _) => connection.BeginSendRequest(
                request, PartialResultProcessing.NoPartialResultSupport, callback, null),
            connection.EndSendRequest,
            connection.Abort,
            connection.Dispose,
            ct,
            LdapOperationTimeout);
    }

    /// <summary>
    /// .NET Framework fallback for the unavailable BeginBind/EndBind APIs. The native bind runs on
    /// an observed worker; the caller has an explicit deadline and performs contained disposal.
    /// </summary>
    internal static void RunBoundedBind(
        Action bind, Action dispose, CancellationToken ct, TimeSpan timeout)
    {
        ct.ThrowIfCancellationRequested();
        Task bindTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            bind();
        });
        ObserveFault(bindTask);

        try
        {
            int signaled = WaitHandle.WaitAny(
                new[] { ((IAsyncResult)bindTask).AsyncWaitHandle, ct.WaitHandle }, timeout);
            if (signaled == 0)
            {
                bindTask.GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                return;
            }

            ct.ThrowIfCancellationRequested();
            throw new LdapException(85, "LDAP bind exceeded the 30-second timeout.");
        }
        catch
        {
            DisposeSafely(dispose);
            throw;
        }
    }

    /// <summary>
    /// Starts Begin* on an observed worker, executes End* only in the APM completion callback, and
    /// bounds the caller's total wait independently of the native LDAP timeout. This also covers
    /// synchronous startup inside BeginSendRequest. Cleanup is best effort: Abort can lose a race
    /// with End*, and a canceled modify may already have reached the server.
    /// </summary>
    internal static T RunBoundedApm<T>(
        Func<AsyncCallback, object?, IAsyncResult> begin,
        Func<IAsyncResult, T> end,
        Action<IAsyncResult> abort,
        Action dispose,
        CancellationToken ct,
        TimeSpan timeout)
    {
        ct.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        // A timeout/cancellation can return before the native callback. Observe any later fault so
        // it cannot become an unobserved Task exception; End* itself never runs on this waiter.
        ObserveFault(completion.Task);

        AsyncCallback callback = asyncResult =>
        {
            try
            {
                completion.TrySetResult(end(asyncResult));
            }
            catch (Exception ex)
            {
                // The callback must not throw into the LDAP/thread-pool infrastructure.
                completion.TrySetException(ex);
            }
        };

        // BeginSendRequest can synchronously connect (and auto-bind after a reconnect) on .NET
        // Framework. Starting it here keeps that native section off the caller while the same
        // deadline covers startup and completion. The Begin task is observed even on early return.
        Task<IAsyncResult> beginTask = Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return begin(callback, null);
        });
        ObserveFault(beginTask);
        IAsyncResult? asyncResult = null;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            int started = WaitHandle.WaitAny(
                new[] { ((IAsyncResult)beginTask).AsyncWaitHandle, ct.WaitHandle }, timeout);
            if (started == 0)
            {
                asyncResult = beginTask.GetAwaiter().GetResult();
            }

            TimeSpan remaining = timeout - stopwatch.Elapsed;
            if (started != 0 || remaining <= TimeSpan.Zero)
            {
                ct.ThrowIfCancellationRequested();
                throw new LdapException(85, "LDAP operation exceeded the 30-second timeout.");
            }

            // Abort is contained because End* may already have removed the async result. Disposal
            // deliberately does not happen inside this cancellation callback.
            if (asyncResult is null)
            {
                throw new InvalidOperationException("LDAP request startup did not return an async result.");
            }

            IAsyncResult startedResult = asyncResult;
            using (ct.Register(() => AbortSafely(startedResult, abort)))
            {
                int signaled = WaitHandle.WaitAny(
                    new[] { ((IAsyncResult)completion.Task).AsyncWaitHandle, ct.WaitHandle }, remaining);
                if (signaled == 0)
                {
                    T result = completion.Task.GetAwaiter().GetResult();
                    ct.ThrowIfCancellationRequested();
                    return result;
                }

                ct.ThrowIfCancellationRequested();
                throw new LdapException(85, "LDAP operation exceeded the 30-second timeout.");
            }
        }
        catch
        {
            if (asyncResult is not null)
            {
                AbortSafely(asyncResult, abort);
            }

            DisposeSafely(dispose);
            throw;
        }
        finally
        {
            // If cancellation/timeout happened before Begin* returned, abort the eventual request
            // on its own continuation rather than blocking cleanup or losing the handle.
            if (asyncResult is null)
            {
                _ = beginTask.ContinueWith(
                    task =>
                    {
                        if (task.Status == TaskStatus.RanToCompletion)
                        {
                            AbortSafely(task.Result, abort);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void AbortSafely(IAsyncResult asyncResult, Action<IAsyncResult> abort)
    {
        try
        {
            abort(asyncResult);
        }
        catch (Exception)
        {
            // Best effort only. In particular, End* winning the race can make Abort throw
            // ArgumentException; the explicit wait above still bounds the caller.
        }
    }

    private static void DisposeSafely(Action dispose)
    {
        try
        {
            dispose();
        }
        catch (Exception)
        {
            // Cleanup must not replace the operation's result, timeout, or cancellation.
        }
    }

    private string? GetOrReadDefaultNamingContext(LdapConnection connection, CancellationToken ct)
    {
        string? cached = _cachedDefaultNamingContext;
        if (!string.IsNullOrEmpty(cached))
        {
            return cached;
        }

        string? value = ReadRootDseValue(connection, DefaultNamingContextAttribute, ct);
        if (!string.IsNullOrEmpty(value))
        {
            _cachedDefaultNamingContext = value;
        }

        return value;
    }

    internal static byte[]? GetBytes(SearchResultEntry entry, string name)
    {
        if (!entry.Attributes.Contains(name))
        {
            return null;
        }

        DirectoryAttribute attribute = entry.Attributes[name];
        if (attribute.Count == 0)
        {
            return null;
        }

        object[]? rawValues = attribute.GetValues(typeof(byte[]));
        if (rawValues is { Length: > 0 } && rawValues[0] is byte[] { Length: > 0 } bytes)
        {
            return bytes;
        }

        return attribute[0] is byte[] { Length: > 0 } direct ? direct : null;
    }

    private static string? GetString(SearchResultEntry entry, string name)
    {
        if (!entry.Attributes.Contains(name))
        {
            return null;
        }

        DirectoryAttribute attribute = entry.Attributes[name];
        if (attribute.Count == 0)
        {
            return null;
        }

        return attribute[0] switch
        {
            string s => s,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            object other => other.ToString(),
            _ => null,
        };
    }

    private static long? GetLong(SearchResultEntry entry, string name)
        => long.TryParse(GetString(entry, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
            ? value
            : null;

    private static string DomainDnsFromNamingContext(string namingContext)
        // "DC=corp,DC=local" -> "corp.local"
        => string.Join(".", namingContext
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
            .Select(part => part.Substring(3)));

    private static bool IsDomainJoined()
    {
        int result = NetGetJoinInformation(null, out IntPtr buffer, out NetJoinStatus status);
        if (buffer != IntPtr.Zero)
        {
            NetApiBufferFree(buffer);
        }

        return result == 0 && status == NetJoinStatus.NetSetupDomainName;
    }

    private enum NetJoinStatus
    {
        NetSetupUnknownStatus = 0,
        NetSetupUnjoined,
        NetSetupWorkgroupName,
        NetSetupDomainName,
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out NetJoinStatus status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
