using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Win32;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.RemoteDesktop;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsRdpConnectorTests : IAsyncLifetime
{
    private const string MstscPath = @"C:\Windows\System32\mstsc.exe";

    private readonly IRdpPortProbe _probe = Substitute.For<IRdpPortProbe>();
    private readonly FakeRdpClientEnvironment _environment = new();

    public WindowsRdpConnectorTests()
    {
        GivenReachableHost();
    }

    [Fact]
    public async Task Connect_HostUnreachable_FailsFastWithRdpHostUnreachable()
    {
        GivenReachableHost(reachable: false);
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.ConnectAsync("PC001", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpHostUnreachable, result.ErrorCode);
        await _probe.Received(1)
            .IsReachableAsync("PC001", WindowsRdpConnector.ProbeTimeout, Arg.Any<CancellationToken>());
        Assert.Empty(_environment.StartInfos);
    }

    [Fact]
    public async Task Preflight_ReachableHostAndAvailableMstsc_ReturnsValidatedPreflight()
    {
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result<RdpPreflight> result = await connector.PreflightAsync("PC001", "Administrator");

        Assert.True(result.IsSuccess);
        Assert.Equal(new RdpPreflight("PC001", "Administrator"), result.Value);
        Assert.Empty(_environment.StartInfos);
        Assert.Equal(0, _environment.BeginCallCount);
    }

    [Theory]
    [InlineData("PC001", "CORP\\Administrator")]
    [InlineData("PC001", "administrator@corp.local")]
    [InlineData("CORP\\PC001", "Administrator")]
    [InlineData("PC..001", "Administrator")]
    public async Task Preflight_UnsafeName_IsRejectedBeforeProbing(string computerName, string accountName)
    {
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result<RdpPreflight> result = await connector.PreflightAsync(computerName, accountName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpTargetInvalid, result.ErrorCode);
        await _probe.DidNotReceive()
            .IsReachableAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preflight_LocalAccountWithSpaces_IsAccepted()
    {
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result<RdpPreflight> result = await connector.PreflightAsync("PC001", "Local User");

        Assert.True(result.IsSuccess);
        Assert.Equal(new RdpPreflight("PC001", "Local User"), result.Value);
    }

    [Fact]
    public async Task Preflight_MissingMstsc_ReturnsClientUnavailable()
    {
        _environment.FileExistsResult = false;
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result<RdpPreflight> result = await connector.PreflightAsync("PC001", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpClientUnavailable, result.ErrorCode);
        Assert.Empty(_environment.StartInfos);
    }

    [Theory]
    [InlineData("mstsc.exe")]
    [InlineData(@"C:mstsc.exe")]
    [InlineData(@"\mstsc.exe")]
    public async Task Preflight_NonAbsoluteMstscPath_ReturnsClientUnavailable(string path)
    {
        _environment.MstscPath = path;
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result<RdpPreflight> result = await connector.PreflightAsync("PC001", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpClientUnavailable, result.ErrorCode);
        Assert.Empty(_environment.StartInfos);
    }

    [Fact]
    public async Task Launch_UsesAbsoluteMstscPathAndValidatedArguments()
    {
        var connector = new WindowsRdpConnector(_probe, _environment);
        Result<RdpPreflight> preflight = await connector.PreflightAsync("PC001", "Local User");

        Result result = await connector.LaunchAsync(preflight.Value!);

        Assert.True(result.IsSuccess);
        ProcessStartInfo started = Assert.Single(_environment.StartInfos);
        Assert.Equal(MstscPath, started.FileName);
        Assert.Equal("/v:PC001 /prompt", started.Arguments);
        Assert.False(started.UseShellExecute);
        Assert.Equal("PC001\\Local User", _environment.UsernameHint);
        RdpHintSession session = Assert.Single(_environment.BegunSessions);
        Assert.Equal("PC001", session.Server);
        Assert.Equal("PC001\\Local User", session.StagedHint);
        Assert.NotEqual(Guid.Empty, session.Id);
        Assert.Equal(1, _environment.AttachCallCount);
        Assert.Equal(1, _environment.ActiveSessionCount);
        Assert.Equal(0, _environment.EndCallCount);
    }

    [Theory]
    [InlineData("CORP\\PC001", "Administrator")]
    [InlineData("PC..001", "Administrator")]
    [InlineData("PC001", "CORP\\Administrator")]
    public async Task Launch_UnsafePreflight_IsRejectedBeforeStaging(string computerName, string accountName)
    {
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.LaunchAsync(new RdpPreflight(computerName, accountName));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpTargetInvalid, result.ErrorCode);
        Assert.Equal(0, _environment.BeginCallCount);
        Assert.Empty(_environment.StartInfos);
    }

    [Fact]
    public async Task Launch_BeginHintSessionFailure_FailsClosedWithoutStartingOrRegisteringCleanup()
    {
        _environment.BeginException = new UnauthorizedAccessException("registry denied");
        _environment.UsernameHint = "PC001\\ExistingUser";
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpUsernameHintFailed, result.ErrorCode);
        Assert.Equal(1, _environment.BeginCallCount);
        Assert.Empty(_environment.StartInfos);
        Assert.Equal(0, _environment.EndCallCount);
        Assert.Equal(0, _environment.ActiveSessionCount);
        Assert.Equal("PC001\\ExistingUser", _environment.UsernameHint);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("type")]
    public async Task Launch_RegistryReadFailureOrWrongType_FailsClosed(string failure)
    {
        _environment.BeginException = failure == "read"
            ? new IOException("registry read failed")
            : new InvalidDataException("UsernameHint has the wrong registry type");
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpUsernameHintFailed, result.ErrorCode);
        Assert.Empty(_environment.StartInfos);
        Assert.Equal(0, _environment.EndCallCount);
        Assert.Equal(0, _environment.ActiveSessionCount);
    }

    [Fact]
    public async Task Launch_ProcessStartFailure_RollsBackTheHintSession()
    {
        _environment.UsernameHint = "PC001\\ExistingUser";
        _environment.StartException = new Win32Exception("mstsc denied");
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpClientUnavailable, result.ErrorCode);
        Assert.Equal(1, _environment.BeginCallCount);
        Assert.Equal(1, _environment.StartCallCount);
        Assert.Equal(1, _environment.EndCallCount);
        Assert.Equal(0, _environment.ActiveSessionCount);
        Assert.Equal("PC001\\ExistingUser", _environment.UsernameHint);
    }

    [Fact]
    public async Task Launch_AttachClientProcessFailure_TerminatesClientAndRollsBackSession()
    {
        _environment.UsernameHint = "PC001\\ExistingUser";
        _environment.AttachException = new IOException("could not record the client PID");
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpUsernameHintFailed, result.ErrorCode);
        Assert.Equal(1, _environment.BeginCallCount);
        Assert.Equal(1, _environment.StartCallCount);
        Assert.Equal(1, _environment.AttachCallCount);
        Assert.Equal(1, _environment.EndCallCount);
        Assert.Equal(0, _environment.ActiveSessionCount);
        Assert.Equal("PC001\\ExistingUser", _environment.UsernameHint);
        await AssertCompletesAsync(_environment.WaitForClientExitAsync(0));
    }

    [Fact]
    public async Task Launch_SameHintOverlappingSessions_LastExitRestoresOriginal()
    {
        _environment.UsernameHint = "PC001\\ExistingUser";
        var firstConnector = new WindowsRdpConnector(_probe, _environment);
        var secondConnector = new WindowsRdpConnector(_probe, _environment);

        Result first = await firstConnector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));
        Result second = await secondConnector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        RdpHintSession[] sessions = _environment.BegunSessions;
        Assert.Equal(2, sessions.Length);
        Assert.NotEqual(sessions[0].Id, sessions[1].Id);

        _environment.KillClient(1);
        await AssertCompletesAsync(_environment.WaitForSessionEndAsync(sessions[1]));
        Assert.Equal("PC001\\Administrator", _environment.UsernameHint);
        Assert.Equal(1, _environment.ActiveSessionCount);

        _environment.KillClient(0);
        await AssertCompletesAsync(_environment.WaitForSessionEndAsync(sessions[0]));
        Assert.Equal("PC001\\ExistingUser", _environment.UsernameHint);
        Assert.Equal(0, _environment.ActiveSessionCount);
    }

    [Fact]
    public async Task Launch_OlderSessionExitsAfterNewerSession_NewerHintRemains()
    {
        _environment.UsernameHint = "PC001\\ExistingUser";
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result first = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));
        Result second = await connector.LaunchAsync(new RdpPreflight("PC001", "Local User"));

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        RdpHintSession[] sessions = _environment.BegunSessions;

        _environment.KillClient(0);
        await AssertCompletesAsync(_environment.WaitForSessionEndAsync(sessions[0]));
        Assert.Equal("PC001\\Local User", _environment.UsernameHint);
        Assert.Equal(1, _environment.ActiveSessionCount);

        _environment.KillClient(1);
        await AssertCompletesAsync(_environment.WaitForSessionEndAsync(sessions[1]));
        Assert.Equal("PC001\\ExistingUser", _environment.UsernameHint);
        Assert.Equal(0, _environment.ActiveSessionCount);
    }

    [Fact]
    public async Task Launch_ExternalHintChangeBeforeLastExit_IsPreserved()
    {
        _environment.UsernameHint = "PC001\\ExistingUser";
        var connector = new WindowsRdpConnector(_probe, _environment);
        Result result = await connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"));
        Assert.True(result.IsSuccess);
        RdpHintSession session = Assert.Single(_environment.BegunSessions);

        _environment.UsernameHint = "PC001\\ExternallyChanged";
        _environment.KillClient(0);
        await AssertCompletesAsync(_environment.WaitForSessionEndAsync(session));

        Assert.Equal("PC001\\ExternallyChanged", _environment.UsernameHint);
        Assert.Equal(0, _environment.ActiveSessionCount);
    }

    [Fact]
    public async Task Connect_Convenience_PreflightsThenBeginsStartsAndAttaches()
    {
        _probe.IsReachableAsync("PC001", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _environment.RecordProbe();
                return Task.FromResult(true);
            });
        var connector = new WindowsRdpConnector(_probe, _environment);

        Result result = await connector.ConnectAsync("PC001", "Administrator");

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "probe", "begin", "start", "attach" }, _environment.Operations);
        await _probe.Received(1)
            .IsReachableAsync("PC001", WindowsRdpConnector.ProbeTimeout, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Launch_CanceledDuringHintSession_RollsBackWithoutStartingClient()
    {
        using var cts = new CancellationTokenSource();
        _environment.BeginCallback = cts.Cancel;
        var connector = new WindowsRdpConnector(_probe, _environment);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"), cts.Token));

        Assert.Empty(_environment.StartInfos);
        Assert.Equal(1, _environment.EndCallCount);
        Assert.Equal(0, _environment.ActiveSessionCount);
    }

    [Fact]
    public async Task Launch_CanceledAfterProcessStart_TerminatesClientAndRollsBackSession()
    {
        using var cts = new CancellationTokenSource();
        _environment.StartCallback = cts.Cancel;
        var connector = new WindowsRdpConnector(_probe, _environment);

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => connector.LaunchAsync(new RdpPreflight("PC001", "Administrator"), cts.Token));

            Assert.Equal(1, _environment.StartCallCount);
            Assert.Equal(1, _environment.EndCallCount);
            Assert.Equal(0, _environment.ActiveSessionCount);
            await AssertCompletesAsync(_environment.WaitForClientExitAsync(0));
        }
        finally
        {
            _environment.KillAllClients();
        }
    }

    [Fact]
    public void Launch_ParentProcessExit_DoesNotRegisterHintCleanup()
    {
        var methods = GetAllMethods(typeof(WindowsRdpConnector)).ToArray();

        Assert.DoesNotContain(methods, method => CallsMethod(method, "ProcessExit", "add_ProcessExit"));
        Assert.DoesNotContain(methods, method => CallsMethod(method, "WaitForExit"));
        Assert.Contains(methods, method => CallsMethod(method, "Exited", "add_Exited"));
        Assert.Contains(methods, method => CallsMethod(method, "EnableRaisingEvents", "set_EnableRaisingEvents"));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            _environment.KillAllClients();
            Task[] completions = _environment.AllCompletionTasks;
            await Task.WhenAny(Task.WhenAll(completions), Task.Delay(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            _environment.DisposeClients();
        }
    }

    private void GivenReachableHost(bool reachable = true)
        => _probe.IsReachableAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(reachable));

    private static async Task AssertCompletesAsync(Task task)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(task, completed);
        await task;
    }

    private static IEnumerable<MethodBase> GetAllMethods(Type type)
    {
        foreach (MethodBase method in type.GetMethods(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        {
            yield return method;
        }

        foreach (Type nestedType in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (MethodBase method in GetAllMethods(nestedType))
            {
                yield return method;
            }
        }
    }

    private static bool CallsMethod(MethodBase method, params string[] names)
    {
        byte[]? body = method.GetMethodBody()?.GetILAsByteArray();
        if (body is null)
        {
            return false;
        }

        var opCodes = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(opCode => unchecked((ushort)opCode.Value));

        for (int offset = 0; offset < body.Length;)
        {
            ushort value = body[offset++];
            if (value == 0xfe)
            {
                value = (ushort)(0xfe00 | body[offset++]);
            }

            OpCode opCode = opCodes[value];
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField
                or OperandType.InlineType or OperandType.InlineTok)
            {
                int token = BitConverter.ToInt32(body, offset);
                try
                {
                    MemberInfo? member = method.Module.ResolveMember(token);
                    if (member is not null && names.Contains(member.Name, StringComparer.Ordinal))
                    {
                        return true;
                    }
                }
                catch (ArgumentException)
                {
                    // A token in another operand is not a call made by this method.
                }
            }

            offset += OperandSize(opCode.OperandType, body, offset);
        }

        return false;
    }

    private static int OperandSize(OperandType operandType, byte[] body, int offset)
        => operandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(body, offset),
            _ => 4,
        };

    private sealed class FakeRdpClientEnvironment : IRdpClientEnvironment
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, FakeSession> _sessions = new();
        private readonly List<RdpHintSession> _begunSessions = new();
        private readonly List<StartedClient> _clients = new();
        private readonly Dictionary<Guid, Task> _sessionEndTasks = new();
        private readonly List<string> _operations = new();
        private readonly List<ProcessStartInfo> _startInfos = new();
        private string? _usernameHint;
        private bool _hasBaseOriginal;
        private string? _baseOriginal;

        public string MstscPath { get; set; } = WindowsRdpConnectorTests.MstscPath;

        public bool FileExistsResult { get; set; } = true;

        public Exception? BeginException { get; set; }

        public Exception? StartException { get; set; }

        public Exception? AttachException { get; set; }

        public Action? BeginCallback { get; set; }

        public Action? StartCallback { get; set; }

        public int BeginCallCount { get; private set; }

        public int StartCallCount { get; private set; }

        public int AttachCallCount { get; private set; }

        public int EndCallCount { get; private set; }

        public int ActiveSessionCount
        {
            get
            {
                lock (_gate)
                {
                    return _sessions.Count;
                }
            }
        }

        public string? UsernameHint
        {
            get
            {
                lock (_gate)
                {
                    return _usernameHint;
                }
            }
            set
            {
                lock (_gate)
                {
                    _usernameHint = value;
                }
            }
        }

        public RdpHintSession[] BegunSessions
        {
            get
            {
                lock (_gate)
                {
                    return _begunSessions.ToArray();
                }
            }
        }

        public ProcessStartInfo[] StartInfos
        {
            get
            {
                lock (_gate)
                {
                    return _startInfos.ToArray();
                }
            }
        }

        public IReadOnlyList<string> Operations
        {
            get
            {
                lock (_gate)
                {
                    return _operations.ToArray();
                }
            }
        }

        public void RecordProbe()
        {
            lock (_gate)
            {
                _operations.Add("probe");
            }
        }

        public Task[] AllCompletionTasks
        {
            get
            {
                lock (_gate)
                {
                    return _clients.Select(client => client.Exited)
                        .Concat(_sessionEndTasks.Values)
                        .ToArray();
                }
            }
        }

        public string ResolveMstscPath() => MstscPath;

        public bool FileExists(string path) => FileExistsResult;

        public RdpHintSession BeginHintSession(string server, string stagedHint, int ownerProcessId)
        {
            lock (_gate)
            {
                BeginCallCount++;
                _operations.Add("begin");
                BeginCallback?.Invoke();
                if (BeginException is not null)
                {
                    throw BeginException;
                }

                var hint = new RdpHintSession(Guid.NewGuid(), server, stagedHint);
                if (_sessions.Count == 0 && !_hasBaseOriginal)
                {
                    _hasBaseOriginal = true;
                    _baseOriginal = _usernameHint;
                }

                var session = new FakeSession(hint);
                _begunSessions.Add(hint);
                _sessions.Add(hint.Id, session);
                _sessionEndTasks.Add(hint.Id, session.Ended);
                _usernameHint = stagedHint;
                return hint;
            }
        }

        public void AttachClientProcess(RdpHintSession session, int clientProcessId)
        {
            lock (_gate)
            {
                AttachCallCount++;
                _operations.Add("attach");
                if (AttachException is not null)
                {
                    throw AttachException;
                }

                if (!_sessions.TryGetValue(session.Id, out FakeSession? tracked)
                    || tracked.ClientProcessId != 0)
                {
                    throw new InvalidOperationException("The hint session is not attachable.");
                }

                tracked!.ClientProcessId = clientProcessId;
            }
        }

        public void EndHintSession(RdpHintSession session)
        {
            FakeSession? tracked;
            lock (_gate)
            {
                EndCallCount++;
                if (!_sessions.TryGetValue(session.Id, out tracked))
                {
                    return;
                }

                _sessions.Remove(session.Id);

                if (_sessions.Count == 0)
                {
                    if (string.Equals(_usernameHint, session.StagedHint, StringComparison.Ordinal))
                    {
                        _usernameHint = _baseOriginal;
                    }

                    _hasBaseOriginal = false;
                    _baseOriginal = null;
                }

                tracked.EndedCompletion.TrySetResult(true);
            }
        }

        public Process Start(ProcessStartInfo startInfo)
        {
            lock (_gate)
            {
                StartCallCount++;
                _operations.Add("start");
                _startInfos.Add(startInfo);
                StartCallback?.Invoke();
                if (StartException is not null)
                {
                    throw StartException;
                }

                var pingInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"))
                {
                    Arguments = "-t 127.0.0.1",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                var client = new StartedClient(Process.Start(pingInfo)
                    ?? throw new InvalidOperationException("Could not start the test client process."));
                _clients.Add(client);
                return client.Process;
            }
        }

        public Task WaitForSessionEndAsync(RdpHintSession session)
        {
            lock (_gate)
            {
                return _sessionEndTasks[session.Id];
            }
        }

        public Task WaitForClientExitAsync(int index)
        {
            lock (_gate)
            {
                return _clients[index].Exited;
            }
        }

        public void KillClient(int index)
        {
            lock (_gate)
            {
                _clients[index].Kill();
            }
        }

        public void KillAllClients()
        {
            lock (_gate)
            {
                foreach (StartedClient client in _clients)
                {
                    client.Kill();
                }
            }
        }

        public void DisposeClients()
        {
            lock (_gate)
            {
                foreach (StartedClient client in _clients)
                {
                    client.Dispose();
                }
            }
        }

        private sealed class FakeSession(RdpHintSession hint)
        {
            public RdpHintSession Hint { get; } = hint;

            public int ClientProcessId { get; set; }

            public Task Ended => EndedCompletion.Task;

            public TaskCompletionSource<bool> EndedCompletion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class StartedClient
        {
            public StartedClient(Process process)
            {
                Process = process;
                ExitedCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                process.Exited += (_, _) => ExitedCompletion.TrySetResult(true);
                process.EnableRaisingEvents = true;
            }

            public Process Process { get; }

            public Task Exited => ExitedCompletion.Task;

            private TaskCompletionSource<bool> ExitedCompletion { get; }

            public void Kill()
            {
                try
                {
                    if (!Process.HasExited)
                    {
                        Process.Kill();
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
                {
                    // Test cleanup is best effort; the connector owns normal process disposal.
                }
            }

            public void Dispose() => Process.Dispose();
        }
    }
}

public sealed class TerminalServerClientStateTests : IDisposable
{
    private const string ServersKeyPath = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string SessionsKeyName = "NewLapsGuiSessions";
    private const string OwnerPidValueName = "OwnerPid";
    private const string ClientPidValueName = "ClientPid";
    private const string OwnerStartTicksValueName = "OwnerStartTicks";
    private const string ClientStartTicksValueName = "ClientStartTicks";
    private const string CreatedTicksValueName = "CreatedTicks";
    private const string StagedHintValueName = "StagedUsernameHint";
    private const string OriginalHintExistsValueName = "NewLapsGuiOriginalHintExists";
    private const string OriginalHintValueName = "NewLapsGuiOriginalHint";

    private readonly RegistryFixture _registry = new();

    public void Dispose() => _registry.Dispose();

    [Fact]
    public void EndHintSession_NewerDifferentAccountExitsFirst_ReinstallsOlderHint()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession older = _registry.Begin("Administrator");
        RdpHintSession newer = _registry.Begin("Local User");

        TerminalServerClientState.EndHintSession(newer);

        Assert.Equal(_registry.Hint("Administrator"), _registry.UsernameHint);
        Assert.Equal(older.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(older);

        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
        Assert.Empty(_registry.SessionNames);
    }

    [Fact]
    public void EndHintSession_PartialStaleCleanup_ReinstallsNewestRemainingHint()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession oldest = _registry.Begin("Administrator");
        RdpHintSession newestActive = _registry.Begin("Local User");
        RdpHintSession staleNewest = _registry.Begin("Remote User");
        _registry.ExpireLaunchLease(staleNewest);

        TerminalServerClientState.EndHintSession(oldest);

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(newestActive.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(newestActive);

        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
        Assert.Empty(_registry.SessionNames);
    }

    [Fact]
    public void BeginHintSession_DeadClientWithLiveOwner_ReconcilesPhantomSession()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession phantom = _registry.Begin("Administrator");
        using Process client = StartLongRunningClient();
        try
        {
            TerminalServerClientState.AttachClientProcess(phantom, client.Id);
            client.Kill();
            Assert.True(client.WaitForExit(10_000));

            RdpHintSession replacement = _registry.Begin("Local User");

            Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
            Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));

            TerminalServerClientState.EndHintSession(replacement);
            Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
        }
        finally
        {
            // Retain and terminate this exact process handle even if attach/reconciliation/assertions fail.
            TerminateRetainedClient(client);
        }
    }

    [Fact]
    public void BeginHintSession_ClientPidZeroAfterLaunchLease_ReconcilesPendingSession()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession pending = _registry.Begin("Administrator");
        _registry.ExpireLaunchLease(pending);

        RdpHintSession replacement = _registry.Begin("Local User");

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(replacement);
        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BeginHintSession_ProcessStartTimeMismatch_ReconcilesSessionAsStale(bool mismatchOwner)
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession session = _registry.Begin("Administrator");
        int currentProcessId = CurrentProcessId;
        if (!mismatchOwner)
        {
            TerminalServerClientState.AttachClientProcess(session, currentProcessId);
        }

        using Process currentProcess = Process.GetCurrentProcess();
        long actualStartTicks = currentProcess.StartTime.ToUniversalTime().Ticks;
        Assert.Equal(actualStartTicks, _registry.ReadSessionInt64(session, OwnerStartTicksValueName));
        if (!mismatchOwner)
        {
            Assert.Equal(actualStartTicks, _registry.ReadSessionInt64(session, ClientStartTicksValueName));
        }

        _registry.SetSessionInt64(
            session,
            mismatchOwner ? OwnerStartTicksValueName : ClientStartTicksValueName,
            DateTime.UtcNow.Ticks);
        RdpHintSession replacement = _registry.Begin("Local User");

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(replacement);
        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconcileStaleSessions_IdentityInspectionFailure_RetainsLiveSession(bool clientAttached)
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession session = _registry.Begin("Administrator");
        int processId = CurrentProcessId;
        if (clientAttached)
        {
            TerminalServerClientState.AttachClientProcess(session, processId);
        }

        string stagedHint = _registry.UsernameHint!;
        _registry.ReconcileSessions(_ => new TerminalServerClientState.ProcessIdentity(
            Running: true,
            StartTicks: 0));

        Assert.Equal(stagedHint, _registry.UsernameHint);
        Assert.Equal(session.Id.ToString("D"), Assert.Single(_registry.SessionNames));
    }

    [Theory]
    [InlineData(OwnerStartTicksValueName)]
    [InlineData(ClientStartTicksValueName)]
    public void BeginHintSession_AttachedRecordWithZeroIdentityTicks_IsReconciled(string valueName)
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession session = _registry.Begin("Administrator");
        TerminalServerClientState.AttachClientProcess(session, CurrentProcessId);
        _registry.SetSessionInt64(session, valueName, 0L);

        RdpHintSession replacement = _registry.Begin("Local User");

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));
        TerminalServerClientState.EndHintSession(replacement);
        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
    }

    [Fact]
    public void AttachClientProcess_OwnerIdentityTicksAreZero_FailsWithoutPublishingClientPid()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession session = _registry.Begin("Administrator");
        _registry.SetSessionInt64(session, OwnerStartTicksValueName, 0L);

        Assert.Throws<InvalidDataException>(() =>
            TerminalServerClientState.AttachClientProcess(session, CurrentProcessId));

        Assert.Equal(0, _registry.ReadSessionInt32(session, ClientPidValueName));
        Assert.Equal(0L, _registry.ReadSessionInt64(session, ClientStartTicksValueName));
    }

    [Fact]
    public void AttachClientProcess_IdentityCaptureFails_KeepsClientPidZeroUnderLaunchLease()
    {
        _registry.SetUsernameHint(_registry.OriginalHint);
        RdpHintSession session = _registry.Begin("Administrator");
        Assert.Throws<InvalidOperationException>(() =>
            TerminalServerClientState.AttachClientProcess(session, CurrentProcessId, _ => 0L));
        Assert.Equal(0, _registry.ReadSessionInt32(session, ClientPidValueName));
        Assert.Equal(0L, _registry.ReadSessionInt64(session, ClientStartTicksValueName));
    }

    [Fact]
    public void BeginHintSession_IncompleteRecordWithMatchingHint_RecoversOriginal()
    {
        string stagedHint = _registry.Hint("Interrupted");
        _registry.SetOriginalHint(_registry.OriginalHint);
        _registry.SetUsernameHint(stagedHint);
        _registry.SeedIncompleteSession(stagedHint);

        RdpHintSession replacement = _registry.Begin("Local User");

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(replacement);
        Assert.Equal(_registry.OriginalHint, _registry.UsernameHint);
        Assert.Empty(_registry.SessionNames);
    }

    [Fact]
    public void BeginHintSession_IncompleteRecordWithUnrelatedHint_PreservesExternalHint()
    {
        string externalHint = _registry.Hint("ExternallyChanged");
        _registry.SetOriginalHint(_registry.OriginalHint);
        _registry.SetUsernameHint(externalHint);
        _registry.SeedIncompleteSession(_registry.Hint("Interrupted"));

        RdpHintSession replacement = _registry.Begin("Local User");

        Assert.Equal(_registry.Hint("Local User"), _registry.UsernameHint);
        Assert.Equal(replacement.Id.ToString("D"), Assert.Single(_registry.SessionNames));

        TerminalServerClientState.EndHintSession(replacement);
        Assert.Equal(externalHint, _registry.UsernameHint);
        Assert.Empty(_registry.SessionNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionMutation_MissingCompleteMarker_IsRejected(bool endSession)
    {
        string stagedHint = _registry.Hint("Interrupted");
        _registry.SetOriginalHint(_registry.OriginalHint);
        _registry.SetUsernameHint(stagedHint);
        RdpHintSession session = _registry.SeedSessionWithoutCompleteMarker(stagedHint);

        if (endSession)
        {
            Assert.Throws<InvalidDataException>(() => TerminalServerClientState.EndHintSession(session));
        }
        else
        {
            Assert.Throws<InvalidDataException>(() =>
                TerminalServerClientState.AttachClientProcess(session, CurrentProcessId));
        }
    }

    private static int CurrentProcessId
    {
        get
        {
            using Process process = Process.GetCurrentProcess();
            return process.Id;
        }
    }

    private static Process StartLongRunningClient()
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"))
        {
            Arguments = "-t 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the test client process.");
    }

    private static void TerminateRetainedClient(Process client)
    {
        try
        {
            if (!client.HasExited)
            {
                client.Kill();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
        {
            // The process may have exited between the check and Kill; the retained handle still waits safely.
        }

        Assert.True(client.WaitForExit(10_000), "The reconciliation test client could not be terminated.");
    }

    private sealed class RegistryFixture : IDisposable
    {
        private readonly RegistryKey _serverKey;
        private readonly bool _createdServersParent;

        public RegistryFixture()
        {
            Server = "rdp-txn-" + Guid.NewGuid().ToString("N") + ".invalid";
            using (RegistryKey? existing = Registry.CurrentUser.OpenSubKey(ServersKeyPath))
            {
                _createdServersParent = existing is null;
            }

            using RegistryKey servers = Registry.CurrentUser.CreateSubKey(ServersKeyPath);
            _serverKey = servers.CreateSubKey(Server);
        }

        public string Server { get; }

        public string OriginalHint => Hint("ExistingUser");

        public string? UsernameHint
            => _serverKey.GetValue(
                "UsernameHint", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        public string[] SessionNames
        {
            get
            {
                using RegistryKey? sessions = _serverKey.OpenSubKey(SessionsKeyName);
                return sessions?.GetSubKeyNames() ?? [];
            }
        }

        public string Hint(string account) => Server + @"\" + account;

        public RdpHintSession Begin(string account)
            => TerminalServerClientState.BeginHintSession(Server, Hint(account), CurrentProcessId);

        public void SetUsernameHint(string hint)
            => _serverKey.SetValue("UsernameHint", hint, RegistryValueKind.String);

        public void SetOriginalHint(string hint)
        {
            _serverKey.SetValue(OriginalHintValueName, hint, RegistryValueKind.String);
            _serverKey.SetValue(OriginalHintExistsValueName, 1, RegistryValueKind.DWord);
        }

        public void SeedIncompleteSession(string stagedHint)
        {
            using RegistryKey sessionKey = _serverKey.CreateSubKey(
                SessionsKeyName + @"\" + Guid.NewGuid().ToString("D"));
            sessionKey.SetValue(StagedHintValueName, stagedHint, RegistryValueKind.String);
        }

        public RdpHintSession SeedSessionWithoutCompleteMarker(string stagedHint)
        {
            Guid id = Guid.NewGuid();
            using RegistryKey sessionKey = _serverKey.CreateSubKey(
                SessionsKeyName + @"\" + id.ToString("D"));
            using Process owner = Process.GetCurrentProcess();
            sessionKey.SetValue(OwnerPidValueName, owner.Id, RegistryValueKind.DWord);
            sessionKey.SetValue(ClientPidValueName, 0, RegistryValueKind.DWord);
            sessionKey.SetValue(
                OwnerStartTicksValueName, owner.StartTime.ToUniversalTime().Ticks, RegistryValueKind.QWord);
            sessionKey.SetValue(ClientStartTicksValueName, 0L, RegistryValueKind.QWord);
            sessionKey.SetValue(CreatedTicksValueName, DateTime.UtcNow.Ticks, RegistryValueKind.QWord);
            sessionKey.SetValue(StagedHintValueName, stagedHint, RegistryValueKind.String);
            return new RdpHintSession(id, Server, stagedHint);
        }

        public int ReadSessionInt32(RdpHintSession session, string valueName)
        {
            using RegistryKey sessionKey = OpenSessionKey(session, writable: false);
            return sessionKey.GetValue(
                valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as int? ?? 0;
        }

        public long? ReadSessionInt64(RdpHintSession session, string valueName)
        {
            using RegistryKey sessionKey = OpenSessionKey(session, writable: false);
            return sessionKey.GetValue(
                valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as long?;
        }

        public void SetSessionInt64(RdpHintSession session, string valueName, long value)
        {
            using RegistryKey sessionKey = OpenSessionKey(session, writable: true);
            sessionKey.SetValue(valueName, value, RegistryValueKind.QWord);
        }

        public void ExpireLaunchLease(RdpHintSession session)
            => SetSessionInt64(
                session, CreatedTicksValueName, DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(61)).Ticks);

        public void ReconcileSessions(Func<int, TerminalServerClientState.ProcessIdentity> inspectProcess)
            => TerminalServerClientState.ReconcileStaleSessions(_serverKey, inspectProcess);

        public void Dispose()
        {
            try
            {
                _serverKey.Dispose();
                using RegistryKey? servers = Registry.CurrentUser.OpenSubKey(ServersKeyPath, writable: true);
                if (servers is null)
                {
                    return;
                }

                servers.DeleteSubKeyTree(Server, throwOnMissingSubKey: false);
                if (_createdServersParent
                    && servers.GetSubKeyNames().Length == 0
                    && servers.GetValueNames().Length == 0)
                {
                    Registry.CurrentUser.DeleteSubKey(ServersKeyPath, throwOnMissingSubKey: false);
                }
            }
            finally
            {
                _serverKey.Dispose();
            }
        }

        private RegistryKey OpenSessionKey(RdpHintSession session, bool writable)
            => _serverKey.OpenSubKey(SessionsKeyName + @"\" + session.Id.ToString("D"), writable: writable)
                ?? throw new InvalidOperationException("The test session record no longer exists.");
    }
}
