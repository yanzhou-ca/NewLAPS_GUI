using System.DirectoryServices.Protocols;
using System.Diagnostics;
using System.Reflection;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Directory;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class LdapDirectoryServiceTests
{
    [Fact]
    public void CreateUnboundConnection_RequiresNegotiateWithSigningAndSealing()
    {
        using LdapConnection connection = LdapDirectoryService.CreateUnboundConnection();

        Assert.Equal(AuthType.Negotiate, connection.AuthType);
        Assert.True(connection.SessionOptions.Signing);
        Assert.True(connection.SessionOptions.Sealing);
    }

    [Fact]
    public void CreateUnboundConnection_RetainsServerlessProtocol3AndThirtySecondTimeout()
    {
        using LdapConnection connection = LdapDirectoryService.CreateUnboundConnection();

        var identifier = Assert.IsType<LdapDirectoryIdentifier>(connection.Directory);
        Assert.Empty(identifier.Servers);
        Assert.Equal(3, connection.SessionOptions.ProtocolVersion);
        Assert.Equal(TimeSpan.FromSeconds(30), connection.Timeout);
    }

    [Fact]
    public void SendRequest_PreCanceled_ThrowsBeforeUsingConnection()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using LdapConnection connection = LdapDirectoryService.CreateUnboundConnection();
        connection.Dispose();
        var request = new SearchRequest(
            string.Empty, "(objectClass=*)", SearchScope.Base, "defaultNamingContext");
        OperationCanceledException exception = Assert.ThrowsAny<OperationCanceledException>(
            () => LdapDirectoryService.SendRequest(connection, request, cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    [Fact]
    public void RunBoundedApm_EndFailureIsPreservedAndObserved()
    {
        using var operation = new TestAsyncResult();
        var failure = new InvalidOperationException("End failed");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            LdapDirectoryService.RunBoundedApm<bool>(
                (callback, _) =>
                {
                    operation.Callback = callback;
                    operation.Complete();
                    return operation;
                },
                _ => throw failure,
                _ => throw new ArgumentException("Abort lost the race"),
                () => throw new ObjectDisposedException("connection"),
                CancellationToken.None,
                TimeSpan.FromSeconds(1)));

        Assert.Same(failure, exception);
    }

    [Fact]
    public void RunBoundedApm_CancellationContainsAbortAndDisposeFailures()
    {
        using var cts = new CancellationTokenSource();
        using var operation = new TestAsyncResult();
        int abortCalls = 0;
        int disposeCalls = 0;

        OperationCanceledException exception = Assert.ThrowsAny<OperationCanceledException>(() =>
            LdapDirectoryService.RunBoundedApm<bool>(
                (callback, _) =>
                {
                    operation.Callback = callback;
                    cts.Cancel();
                    return operation;
                },
                _ => throw new InvalidOperationException("End must not run"),
                _ =>
                {
                    abortCalls++;
                    throw new ArgumentException("Abort lost the race");
                },
                () =>
                {
                    disposeCalls++;
                    throw new ObjectDisposedException("connection");
                },
                cts.Token,
                TimeSpan.FromSeconds(1)));

        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.True(abortCalls > 0);
        Assert.Equal(1, disposeCalls);
    }

    [Fact]
    public void RunBoundedApm_TimeoutIsBoundedAndLateEndFailureDoesNotEscape()
    {
        using var operation = new TestAsyncResult();
        var stopwatch = Stopwatch.StartNew();
        int disposeCalls = 0;

        LdapException exception = Assert.Throws<LdapException>(() =>
            LdapDirectoryService.RunBoundedApm<bool>(
                (callback, _) =>
                {
                    operation.Callback = callback;
                    return operation;
                },
                _ => throw new InvalidOperationException("Late End failure"),
                _ => throw new ArgumentException("Abort lost the race"),
                () =>
                {
                    disposeCalls++;
                    throw new ObjectDisposedException("connection");
                },
                CancellationToken.None,
                TimeSpan.FromMilliseconds(50)));

        stopwatch.Stop();
        Assert.Equal(85, exception.ErrorCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(1, disposeCalls);

        // Simulate the native callback arriving after the bounded wait and failed cleanup.
        Exception? callbackException = Record.Exception(operation.Complete);
        Assert.Null(callbackException);
    }

    [Fact]
    public void RunBoundedBind_BlockedBindIsBoundedAndDisposed()
    {
        using var releaseBind = new ManualResetEventSlim(false);
        int disposeCalls = 0;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            LdapException exception = Assert.Throws<LdapException>(() =>
                LdapDirectoryService.RunBoundedBind(
                    () => releaseBind.Wait(),
                    () =>
                    {
                        disposeCalls++;
                        throw new ObjectDisposedException("connection");
                    },
                    CancellationToken.None,
                    TimeSpan.FromMilliseconds(50)));

            Assert.Equal(85, exception.ErrorCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
            Assert.Equal(1, disposeCalls);
        }
        finally
        {
            releaseBind.Set();
        }
    }

    [Fact]
    public void RunBoundedApm_BlockedBeginIsBoundedAndDisposed()
    {
        using var releaseBegin = new ManualResetEventSlim(false);
        using var operation = new TestAsyncResult();
        int disposeCalls = 0;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            LdapException exception = Assert.Throws<LdapException>(() =>
                LdapDirectoryService.RunBoundedApm<bool>(
                    (callback, _) =>
                    {
                        releaseBegin.Wait();
                        operation.Callback = callback;
                        return operation;
                    },
                    _ => true,
                    _ => throw new ArgumentException("Abort lost the race"),
                    () =>
                    {
                        disposeCalls++;
                        throw new ObjectDisposedException("connection");
                    },
                    CancellationToken.None,
                    TimeSpan.FromMilliseconds(50)));

            Assert.Equal(85, exception.ErrorCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
            Assert.Equal(1, disposeCalls);
        }
        finally
        {
            releaseBegin.Set();
        }
    }

    [Theory]
    [InlineData(ResultCode.Success)]
    [InlineData(ResultCode.SizeLimitExceeded)]
    public void ProcessSimilarComputerNamesResponse_UsableEntries_ReturnsNamesUpToMaxResults(
        ResultCode resultCode)
    {
        // These are the sAMAccountName values from response entries; no live LDAP server is needed.
        string?[] entryNames = { "PC001$", null, "PC002", "PC003$" };

        Result<IReadOnlyList<string>> result = LdapDirectoryService.ProcessSimilarComputerNamesResponse(
            resultCode, entryNames, maxResults: 2, diagnostic: null);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal(new[] { "PC001", "PC002" }, result.Value);
    }

    [Fact]
    public void ProcessSimilarComputerNamesResponse_OtherError_PreservesMappedFailure()
    {
        Result<IReadOnlyList<string>> result = LdapDirectoryService.ProcessSimilarComputerNamesResponse(
            ResultCode.InsufficientAccessRights,
            new[] { "PC001$" },
            maxResults: 2,
            diagnostic: "LDAP access denied");

        Assert.False(result.IsSuccess);
        Assert.Null(result.Value);
        Assert.Equal(LapsErrorCode.ReadAccessDenied, result.ErrorCode);
        Assert.Equal("LDAP access denied", result.Diagnostic);
    }

    [Fact]
    public async Task FindComputerAsync_PreCanceled_PreservesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new LdapDirectoryService();

        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.FindComputerAsync("PC01", cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task FindSimilarComputerNamesAsync_PreCanceled_PreservesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new LdapDirectoryService();

        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.FindSimilarComputerNamesAsync("PC", 10, cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task MarkPasswordExpiredAsync_PreCanceled_PreservesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new LdapDirectoryService();

        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.MarkPasswordExpiredAsync(
                "CN=PC01,DC=example,DC=local", LapsSource.LegacyLapsCleartext, cts.Token));

        Assert.Equal(cts.Token, exception.CancellationToken);
    }

    [Theory]
    [InlineData(85)]
    [InlineData(81)]
    public void SendModify_PostSendLdapFailure_ReturnsRotationOutcomeUnknown(int errorCode)
    {
        MethodInfo sendModify = GetSendModifyMethod();
        int sendCalls = 0;

        Result result = InvokeSendModify(sendModify, () =>
        {
            sendCalls++;
            throw new LdapException(errorCode, "connection lost after send");
        });

        Assert.Equal(1, sendCalls);
        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RotationOutcomeUnknown, result.ErrorCode);
        Assert.DoesNotContain("connection lost", result.Diagnostic ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void SendModify_PostSendCancellation_ReturnsRotationOutcomeUnknown()
    {
        MethodInfo sendModify = GetSendModifyMethod();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // The delegate models cancellation observed only after SendRequest began. The helper must
        // not require the token to be canceled before it entered the ambiguous branch.
        Result result = InvokeSendModify(sendModify, () => throw new OperationCanceledException(cts.Token));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RotationOutcomeUnknown, result.ErrorCode);
    }

    [Fact]
    public void SendModify_PreCanceled_ThrowsBeforeSendBegins()
    {
        MethodInfo sendModify = GetSendModifyMethod();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int sendCalls = 0;

        TargetInvocationException exception = Assert.Throws<TargetInvocationException>(() =>
            InvokeSendModify(sendModify, () =>
            {
                sendCalls++;
                return null!;
            }, cts.Token));

        Assert.IsType<OperationCanceledException>(exception.InnerException);
        Assert.Equal(0, sendCalls);
    }

    [Fact]
    public void SendModify_CompletedSend_ReturnsSuccess()
    {
        Result result = InvokeSendModify(GetSendModifyMethod(), () => null!);

        Assert.True(result.IsSuccess);
    }

    private static MethodInfo GetSendModifyMethod()
    {
        MethodInfo? method = typeof(LdapDirectoryService).GetMethod(
            "SendModify", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return method!;
    }

    private static Result InvokeSendModify(
        MethodInfo method, Func<DirectoryResponse> sendModify, CancellationToken ct = default)
        => (Result)method.Invoke(null, new object[] { sendModify, ct })!;

    private sealed class TestAsyncResult : IAsyncResult, IDisposable
    {
        private readonly ManualResetEventSlim completed = new(false);

        public object? AsyncState { get; }
        public WaitHandle AsyncWaitHandle => completed.WaitHandle;
        public bool CompletedSynchronously { get; private set; }
        public bool IsCompleted => completed.IsSet;
        public AsyncCallback? Callback { get; set; }

        public void Complete()
        {
            completed.Set();
            CompletedSynchronously = true;
            Callback?.Invoke(this);
        }

        public void Dispose() => completed.Dispose();
    }
}
