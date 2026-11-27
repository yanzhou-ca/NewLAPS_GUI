using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsLapsProcessRunnerTests
{
    private const string DistinguishedName = "CN=PC001,OU=Workstations,DC=corp,DC=local";
    private const uint HandleFlagInherit = 0x00000001;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void CreateStartInfo_WhenPowerShellOrModuleIsMissing_ReturnsNull(
        bool createPowerShell, bool createModule)
    {
        WithSystemDirectory(createPowerShell, createModule, systemDirectory =>
            Assert.Null(WindowsLapsPowerShellDecryptor.CreateStartInfo(DistinguishedName, systemDirectory)));
    }

    [Fact]
    public void CreateStartInfo_PassesDistinguishedNameAndModuleThroughChildEnvironment()
    {
        const string dn = "CN=PC001;$(Write-Output 'not-code'),OU=Workstations,DC=corp,DC=local";
        WithSystemDirectory(true, true, systemDirectory =>
        {
            string modulePath = Path.Combine(
                systemDirectory, "WindowsPowerShell", "v1.0", "Modules", "LAPS", "LAPS.psd1");
            ProcessStartInfo? startInfo = WindowsLapsPowerShellDecryptor.CreateStartInfo(dn, systemDirectory);

            Assert.NotNull(startInfo);
            Assert.Equal(
                Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                startInfo.FileName);
            Assert.DoesNotContain(dn, startInfo.Arguments);
            Assert.DoesNotContain(modulePath, startInfo.Arguments);
            Assert.Contains("Import-Module -Name $env:NEWLAPS_DECRYPT_MODULE", startInfo.Arguments);
            Assert.Contains("Get-LapsADPassword -Identity $env:NEWLAPS_DECRYPT_DN", startInfo.Arguments);
            Assert.Equal(dn, startInfo.EnvironmentVariables["NEWLAPS_DECRYPT_DN"]);
            Assert.Equal(modulePath, startInfo.EnvironmentVariables["NEWLAPS_DECRYPT_MODULE"]);
        });
    }

    [Fact]
    public void CreateStartInfo_ProjectsLapsEnumsToStringsWithCasts()
    {
        WithSystemDirectory(true, true, systemDirectory =>
        {
            ProcessStartInfo? startInfo = WindowsLapsPowerShellDecryptor.CreateStartInfo(
                DistinguishedName, systemDirectory);

            Assert.NotNull(startInfo);
            Assert.Contains("Name = 'Source'; Expression = { [string]$_.Source }", startInfo.Arguments);
            Assert.Contains("Name = 'DecryptionStatus'; Expression = { [string]$_.DecryptionStatus }", startInfo.Arguments);
        });
    }

    [Fact]
    public void CreateStartInfo_ScriptAvoidsConstructsBlockedByConstrainedLanguage()
    {
        WithSystemDirectory(true, true, systemDirectory =>
        {
            ProcessStartInfo? startInfo = WindowsLapsPowerShellDecryptor.CreateStartInfo(
                DistinguishedName, systemDirectory);

            Assert.NotNull(startInfo);
            Assert.DoesNotContain("New-Object", startInfo.Arguments);
            Assert.DoesNotContain("[Console]", startInfo.Arguments);
            Assert.DoesNotContain("[Text.Encoding]", startInfo.Arguments);
            Assert.DoesNotContain("[Convert]", startInfo.Arguments);
        });
    }

    [Fact]
    public void CreateStartInfo_WithSeparateChildSystemDirectory_LaunchesFromHostViewAndPassesChildModulePath()
    {
        WithSystemDirectory(true, true, launchDirectory =>
        {
            string childDirectory = Path.Combine(Path.GetTempPath(), "NewLapsGuiTests", "child-view", "System32");
            ProcessStartInfo? startInfo = WindowsLapsPowerShellDecryptor.CreateStartInfo(
                DistinguishedName, launchDirectory, childDirectory);

            Assert.NotNull(startInfo);
            Assert.Equal(
                Path.Combine(launchDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                startInfo.FileName);
            Assert.Equal(
                Path.Combine(childDirectory, "WindowsPowerShell", "v1.0", "Modules", "LAPS", "LAPS.psd1"),
                startInfo.EnvironmentVariables["NEWLAPS_DECRYPT_MODULE"]);
        });
    }

    [Fact]
    public void ResolveSystemDirectories_For32BitProcessOn64BitWindows_UsesSysnativeAndChildSystem32()
    {
        (string launch, string child) = WindowsLapsPowerShellDecryptor.ResolveSystemDirectories(
            is64BitOperatingSystem: true, is64BitProcess: false, @"C:\Windows", @"C:\Windows\system32");

        Assert.Equal(@"C:\Windows\Sysnative", launch);
        Assert.Equal(@"C:\Windows\System32", child);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ResolveSystemDirectories_WithoutWow64_UsesSystemDirectoryForBoth(
        bool is64BitOperatingSystem, bool is64BitProcess)
    {
        (string launch, string child) = WindowsLapsPowerShellDecryptor.ResolveSystemDirectories(
            is64BitOperatingSystem, is64BitProcess, @"C:\Windows", @"C:\Windows\system32");

        Assert.Equal(@"C:\Windows\system32", launch);
        Assert.Equal(@"C:\Windows\system32", child);
    }

    [Fact]
    public void CreateStartInfo_WithRelativeSystemDirectory_ReturnsNull()
        => Assert.Null(WindowsLapsPowerShellDecryptor.CreateStartInfo(DistinguishedName, "relative-system"));

    [Fact]
    public void BuildEnvironmentBlock_SortsCaseInsensitivelyAndTerminatesEachEntry()
    {
        var variables = new System.Collections.Specialized.StringDictionary
        {
            ["Zeta"] = "z",
            ["alpha"] = "a=b",
            ["=C:"] = @"C:\work",
        };

        string block = WindowsLapsProcessRunner.BuildEnvironmentBlock(variables);

        // StringDictionary stores names lower-cased; Windows environment names are case-insensitive.
        Assert.Equal("=c:=C:\\work\0alpha=a=b\0zeta=z\0\0", block);
    }

    [Theory]
    [InlineData("BAD=NAME", "value")]
    [InlineData("NAME", "bad\0value")]
    public void BuildEnvironmentBlock_RejectsAmbiguousEntries(string name, string value)
    {
        var variables = new System.Collections.Specialized.StringDictionary { [name] = value };

        Assert.Throws<ArgumentException>(() => WindowsLapsProcessRunner.BuildEnvironmentBlock(variables));
    }

    [Fact]
    public async Task RunAsync_PassesStartInfoEnvironmentToChild()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo("[Console]::Out.Write($env:NEWLAPS_TEST_VALUE)");
        startInfo.EnvironmentVariables["NEWLAPS_TEST_VALUE"] = "passed via environment";

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10));

        Assert.Equal(0, output.ExitCode);
        Assert.Equal("passed via environment", output.StandardOutput);
    }

    [Fact]
    public async Task RunAsync_InvalidUtf8OnStandardError_IsDecodedLenientlyAndKeepsExitCode()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(
            "[Console]::OpenStandardError().Write([byte[]](0x61, 0xC3, 0x28), 0, 3); exit 3");

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10));

        Assert.Equal(3, output.ExitCode);
        Assert.StartsWith("a", output.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDecryptedPasswordAsync_WithEmptyDistinguishedName_ReturnsDecryptionFailed()
    {
        var result = await new WindowsLapsPowerShellDecryptor().GetDecryptedPasswordAsync(" ");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Fact]
    public async Task WaitForCompletionAsync_WhenDeadlineExpires_SettlesPromptlyDespiteCleanupFailure()
    {
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        bool cleanupAttempted = false;
        Action cleanup = () =>
        {
            cleanupAttempted = true;
            throw new InvalidOperationException("Simulated job cleanup failure.");
        };

        Task waitTask = WindowsLapsProcessRunner.WaitForCompletionAsync(
            completion.Task, deadline.Token, cleanup);

        await AssertSettlesPromptlyAsync(waitTask);
        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waitTask);
        Assert.Equal(deadline.Token, exception.CancellationToken);
        Assert.True(cleanupAttempted);
        Assert.False(completion.Task.IsCompleted);
    }

    [Fact]
    public async Task WaitForCompletionAsync_WhenCallerCancels_SettlesPromptlyAndPreservesToken()
    {
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        bool cleanupAttempted = false;
        Action cleanup = () =>
        {
            cleanupAttempted = true;
            throw new InvalidOperationException("Simulated job cleanup failure.");
        };

        Task waitTask = WindowsLapsProcessRunner.WaitForCompletionAsync(
            completion.Task, cancellation.Token, cleanup);
        Assert.False(waitTask.IsCompleted);
        cancellation.Cancel();

        await AssertSettlesPromptlyAsync(waitTask);
        OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waitTask);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.True(cleanupAttempted);
        Assert.False(completion.Task.IsCompleted);
    }

    [Fact]
    public async Task RunAsync_BlockedStartup_HonorsDeadlineAndCleansLateReturnedProcess()
    {
        using var releaseStartup = new ManualResetEventSlim(false);
        var startupEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateStart = new TaskCompletionSource<WindowsLapsProcessRunner.ProcessStartResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsLapsProcessRunner.ProcessStartResult? lateResult = null;
        ProcessStartInfo startInfo = CreatePowerShellStartInfo("Start-Sleep -Seconds 30");

        Task<WindowsLapsProcessRunner.ProcessOutput> run = WindowsLapsProcessRunner.RunAsync(
            startInfo,
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None,
            startupToken =>
            {
                startupEntered.TrySetResult(true);
                releaseStartup.Wait();
                WindowsLapsProcessRunner.ProcessStartResult result = WindowsLapsProcessRunner.StartSuspended(
                    startInfo, out _, out _);
                Volatile.Write(ref lateResult, result);
                lateStart.TrySetResult(result);
                return result;
            });

        try
        {
            await AssertSettlesPromptlyAsync(startupEntered.Task);
            Task settled = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(run, settled);
            await Assert.ThrowsAsync<TimeoutException>(() => run);

            releaseStartup.Set();
            WindowsLapsProcessRunner.ProcessStartResult result = await AssertSettlesPromptlyAsync(lateStart.Task);
            using Process? process = FindProcess(result.ProcessId);
            Assert.True(process is null || process.WaitForExit(5000), "The late-started process was not terminated.");
            Assert.True(result.ProcessHandle.IsClosed || result.ProcessHandle.IsInvalid);
            Assert.True(result.ThreadHandle.IsClosed || result.ThreadHandle.IsInvalid);
            Assert.True(result.StandardOutput.IsClosed || result.StandardOutput.IsInvalid);
            Assert.True(result.StandardError.IsClosed || result.StandardError.IsInvalid);
        }
        finally
        {
            releaseStartup.Set();
            WindowsLapsProcessRunner.ProcessStartResult? result = Volatile.Read(ref lateResult);
            if (result is not null)
            {
                try
                {
                    if (!result.ProcessHandle.IsClosed && !result.ProcessHandle.IsInvalid)
                    {
                        TerminateProcess(result.ProcessHandle.DangerousGetHandle(), 1);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Production cleanup already closed the retained handle.
                }
            }
        }
    }

    [Fact]
    public async Task RunAsync_WithMissingExecutable_ThrowsGenericProcessStartException()
    {
        string missingExecutable = Path.Combine(
            Path.GetTempPath(), "NewLapsGuiTests", Guid.NewGuid().ToString("N"), "missing.exe");

        ProcessStartInfo startInfo = CreateExecutableStartInfo(missingExecutable);
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WindowsLapsProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(3)));

        Assert.Equal("The child process could not be started.", exception.Message);
        Assert.DoesNotContain(missingExecutable, exception.Message);
    }

    [Fact]
    public void StartupInfoEx_UsesExtendedStartupInfoAndOnlyStandardHandles()
    {
        string path = Path.GetTempFileName();
        try
        {
            using FileStream input = OpenInheritableFile(path);
            using FileStream output = OpenInheritableFile(path);
            using FileStream error = OpenInheritableFile(path);
            IntPtr inputHandle = input.SafeFileHandle.DangerousGetHandle();
            IntPtr outputHandle = output.SafeFileHandle.DangerousGetHandle();
            IntPtr errorHandle = error.SafeFileHandle.DangerousGetHandle();

            using var startup = new WindowsLapsProcessRunner.StartupInfoEx(
                input.SafeFileHandle, output.SafeFileHandle, error.SafeFileHandle);
            WindowsLapsProcessRunner.STARTUPINFOEXW native = startup.Value;

            Assert.Equal((uint)Marshal.SizeOf<WindowsLapsProcessRunner.STARTUPINFOEXW>(), native.StartupInfo.cb);
            Assert.Equal(0x00000100u, native.StartupInfo.dwFlags);
            Assert.Equal(inputHandle, native.StartupInfo.hStdInput);
            Assert.Equal(outputHandle, native.StartupInfo.hStdOutput);
            Assert.Equal(errorHandle, native.StartupInfo.hStdError);
            Assert.NotEqual(IntPtr.Zero, native.lpAttributeList);
            Assert.Equal(3, startup.InheritedHandles.Length);
            Assert.Equal(inputHandle, startup.InheritedHandles[0]);
            Assert.Equal(outputHandle, startup.InheritedHandles[1]);
            Assert.Equal(errorHandle, startup.InheritedHandles[2]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("-NoProfile -NonInteractive -Command \"[Console]::Out.Write('argument with spaces'); \"", "argument with spaces")]
    [InlineData("-NoProfile -NonInteractive -Command \"[Console]::Out.Write('quoted \\\"value\\\"'); \"", "quoted \"value\"")]
    [InlineData("-NoProfile -NonInteractive -Command \"[Console]::Out.Write('C:\\temp\\file'); \"", "C:\\temp\\file")]
    public async Task RunAsync_NativeCreationPreservesPowerShellArguments(string arguments, string expected)
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo();
        startInfo.Arguments = arguments;

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10));

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(expected, output.StandardOutput);
        Assert.False(output.WasTruncated);
    }

    [Theory]
    [InlineData("(Get-Date -Date '2026-12-01T15:00:00Z')", true)]
    [InlineData("$null", false)]
    public async Task DecryptorOutputPipeline_UnderConstrainedLanguage_RoundTripsThroughRealPowerShell(
        string expirationExpression, bool hasExpiration)
    {
        // Runs the decryptor's real preamble, projection, and ASCII-escaping statements in Windows
        // PowerShell 5.1 under Constrained Language mode (as WDAC/AppLocker enforce), with a stand-in
        // for the Get-LapsADPassword object. Exercises the PS 5.1 DateTime/JSON behavior, the
        // environment block, and non-ASCII values end to end, then parses with the production parser.
        const string dn = "CN=B\u00FCro-PC,OU=\u03A9mega,DC=corp,DC=local";
        const string account = "J\u00E4rjestelm\u00E4nvalvoja";
        const string password = "P\u20ACss-\u4E2D\u6587-1";
        string script =
            "$ExecutionContext.SessionState.LanguageMode = 'ConstrainedLanguage'; " +
            WindowsLapsPowerShellDecryptor.ScriptPreamble +
            "$json = [string](New-Object PSObject -Property @{ " +
            "DistinguishedName = $env:" + WindowsLapsPowerShellDecryptor.DistinguishedNameEnvironmentVariable + "; " +
            "Account = $env:NEWLAPS_TEST_ACCOUNT; Password = $env:NEWLAPS_TEST_PASSWORD; " +
            "ExpirationTimestamp = " + expirationExpression + "; " +
            "Source = 'EncryptedPassword'; DecryptionStatus = 'Success' } | " +
            WindowsLapsPowerShellDecryptor.ProjectionPipeline + "); " +
            WindowsLapsPowerShellDecryptor.AsciiJsonOutputStatement;
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(script);
        startInfo.EnvironmentVariables[WindowsLapsPowerShellDecryptor.DistinguishedNameEnvironmentVariable] = dn;
        startInfo.EnvironmentVariables["NEWLAPS_TEST_ACCOUNT"] = account;
        startInfo.EnvironmentVariables["NEWLAPS_TEST_PASSWORD"] = password;

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(20));

        Assert.True(output.ExitCode == 0, output.StandardError);
        Assert.All(output.StandardOutput, character => Assert.True(character <= 127, "stdout must be ASCII."));
        Result<LapsCredential> parsed = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            output.StandardOutput, dn);
        Assert.True(parsed.IsSuccess, parsed.Diagnostic);
        Assert.Equal(account, parsed.Value!.AccountName);
        Assert.Equal(password, parsed.Value.Password);
        Assert.Equal(
            hasExpiration ? new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero) : null,
            parsed.Value.ExpirationTime);
    }

    [Fact]
    public async Task RunAsync_InvalidUtf8_ThrowsDecoderFallbackException()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(
            "[Console]::OpenStandardOutput().Write([byte[]](0x61, 0xC3, 0x28), 0, 3)");

        await Assert.ThrowsAsync<DecoderFallbackException>(() => WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task RunAsync_Utf16BomOutput_ThrowsDecoderFallbackException()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(
            "[Console]::OpenStandardOutput().Write([byte[]](0xFF, 0xFE, 0x61, 0x00), 0, 4)");

        await Assert.ThrowsAsync<DecoderFallbackException>(() => WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_DrainsBothStreamsConcurrently()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(
            "[Console]::Out.Write('x' * 49152); [Console]::Error.Write('y' * 49152)");

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10));

        Assert.Equal(0, output.ExitCode);
        Assert.Equal(49152, output.StandardOutput.Length);
        Assert.Equal(49152, output.StandardError.Length);
        Assert.All(output.StandardOutput, character => Assert.Equal('x', character));
        Assert.All(output.StandardError, character => Assert.Equal('y', character));
        Assert.False(output.WasTruncated);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_CapsBothStreamsAndKeepsDraining()
    {
        ProcessStartInfo startInfo = CreatePowerShellStartInfo(
            "[Console]::Out.Write('x' * 262144); [Console]::Error.Write('y' * 262144)");

        WindowsLapsProcessRunner.ProcessOutput output = await WindowsLapsProcessRunner.RunAsync(
            startInfo, TimeSpan.FromSeconds(10));

        Assert.Equal(0, output.ExitCode);
        Assert.True(output.WasTruncated);
        Assert.InRange(output.StandardOutput.Length, 1, WindowsLapsProcessRunner.MaxOutputCharacters);
        Assert.InRange(output.StandardError.Length, 1, WindowsLapsProcessRunner.MaxOutputCharacters);
        Assert.All(output.StandardOutput, character => Assert.Equal('x', character));
        Assert.All(output.StandardError, character => Assert.Equal('y', character));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_AssignsJobBeforeChildCreatesDescendant()
    {
        string directory = CreateTemporaryDirectory();
        string pidFile = Path.Combine(directory, "early-child.txt");
        ProcessReference? parent = null;
        ProcessReference? child = null;
        try
        {
            string pidFileLiteral = PowerShellLiteral(pidFile);
            ProcessStartInfo startInfo = CreatePowerShellStartInfo(
                "$child = Start-Process -FilePath $env:ComSpec -ArgumentList '/c ping -n 30 127.0.0.1 > nul' -PassThru -WindowStyle Hidden; " +
                "[IO.File]::WriteAllText(" + pidFileLiteral + ", [string]::Concat($PID, ' ', (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks, ' ', $child.Id, ' ', (Get-Process -Id $child.Id).StartTime.ToUniversalTime().Ticks)); " +
                "Start-Sleep -Seconds 30");

            await Assert.ThrowsAsync<TimeoutException>(() => WindowsLapsProcessRunner.RunAsync(
                startInfo, TimeSpan.FromSeconds(3)));

            (parent, child) = await ReadPidsWhenReadyAsync(pidFile);
            await AssertTreeStoppedAsync(parent, child);
        }
        finally
        {
            KillIfRunning(parent);
            KillIfRunning(child);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_TimeoutTerminatesChildTree()
    {
        string directory = CreateTemporaryDirectory();
        string pidFile = Path.Combine(directory, "pids.txt");
        ProcessReference? parent = null;
        ProcessReference? child = null;
        try
        {
            ProcessStartInfo startInfo = CreateTreeStartInfo(pidFile);
            await Assert.ThrowsAsync<TimeoutException>(() => WindowsLapsProcessRunner.RunAsync(
                startInfo, TimeSpan.FromSeconds(3)));

            (parent, child) = await ReadPidsWhenReadyAsync(pidFile);
            await AssertTreeStoppedAsync(parent, child);
        }
        finally
        {
            KillIfRunning(parent);
            KillIfRunning(child);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_CancellationTerminatesChildTreeAndPreservesOperationCanceledException()
    {
        string directory = CreateTemporaryDirectory();
        string pidFile = Path.Combine(directory, "pids.txt");
        ProcessReference? parent = null;
        ProcessReference? child = null;
        try
        {
            using var cts = new CancellationTokenSource();
            ProcessStartInfo startInfo = CreateTreeStartInfo(pidFile);
            Task<WindowsLapsProcessRunner.ProcessOutput> runTask = WindowsLapsProcessRunner.RunAsync(
                startInfo, TimeSpan.FromSeconds(30), cts.Token);

            (parent, child) = await ReadPidsWhenReadyAsync(pidFile, runTask);
            cts.Cancel();

            OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => runTask);
            Assert.Equal(cts.Token, exception.CancellationToken);
            await AssertTreeStoppedAsync(parent, child);
        }
        finally
        {
            KillIfRunning(parent);
            KillIfRunning(child);
            Directory.Delete(directory, true);
        }
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string? script = null)
    {
        string powerShellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        return new ProcessStartInfo(powerShellPath)
        {
            Arguments = script is null
                ? string.Empty
                : "-NoProfile -NonInteractive -Command \"" + script + "\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
    }

    private static ProcessStartInfo CreateExecutableStartInfo(string path)
        => new(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };

    private static ProcessStartInfo CreateTreeStartInfo(string pidFile)
    {
        string pidFileLiteral = PowerShellLiteral(pidFile);
        return CreatePowerShellStartInfo(
            "$child = Start-Process -FilePath $env:ComSpec -ArgumentList '/c ping -n 30 127.0.0.1 > nul' -PassThru -WindowStyle Hidden; " +
            "Set-Content -LiteralPath " + pidFileLiteral + " -Value ([string]::Concat($PID, ' ', (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks, ' ', $child.Id, ' ', (Get-Process -Id $child.Id).StartTime.ToUniversalTime().Ticks)); " +
            "Start-Sleep -Seconds 30");
    }

    private static string PowerShellLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    private static async Task AssertSettlesPromptlyAsync(Task task)
    {
        Task settled = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(task, settled);
    }

    private static async Task<T> AssertSettlesPromptlyAsync<T>(Task<T> task)
    {
        await AssertSettlesPromptlyAsync((Task)task);
        return await task;
    }

    private static async Task<(ProcessReference Parent, ProcessReference Child)> ReadPidsWhenReadyAsync(
        string pidFile, Task? runTask = null)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (File.Exists(pidFile))
            {
                string[] parts = File.ReadAllText(pidFile).Split(new[] { ' ', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4
                    && int.TryParse(parts[0], out int parentId)
                    && long.TryParse(parts[1], out long parentStartTicks)
                    && int.TryParse(parts[2], out int childId)
                    && long.TryParse(parts[3], out long childStartTicks))
                {
                    return (ProcessReference.Capture(parentId, parentStartTicks), ProcessReference.Capture(childId, childStartTicks));
                }
            }

            if (runTask is not null && runTask.IsCompleted)
            {
                await runTask;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The test process tree did not report its process identities.");
    }

    private static async Task AssertTreeStoppedAsync(ProcessReference parent, ProcessReference child)
    {
        try
        {
            Assert.True(await parent.WaitForExitAsync(5000), "The PowerShell parent is still running.");
            Assert.True(await child.WaitForExitAsync(5000), "The child process is still running.");
        }
        finally
        {
            parent.Dispose();
            child.Dispose();
        }
    }

    private static void KillIfRunning(ProcessReference? reference)
    {
        if (reference is null)
        {
            return;
        }

        try
        {
            reference.Kill();
        }
        finally
        {
            reference.Dispose();
        }
    }

    private sealed class ProcessReference
    {
        private ProcessReference(int processId, long startTicks, Process? process)
            => (ProcessId, StartTicks, Handle) = (processId, startTicks, process);

        public int ProcessId { get; }

        public long StartTicks { get; }

        public Process? Handle { get; }

        public static ProcessReference Capture(int processId, long startTicks)
        {
            if (processId <= 0 || startTicks <= 0)
            {
                throw new InvalidOperationException("The test process did not report a positive identity.");
            }

            try
            {
                Process process = Process.GetProcessById(processId);
                try
                {
                    if (process.StartTime.ToUniversalTime().Ticks == startTicks)
                    {
                        return new ProcessReference(processId, startTicks, process);
                    }

                    process.Dispose();
                    return new ProcessReference(processId, startTicks, null);
                }
                catch
                {
                    process.Dispose();
                    throw;
                }
            }
            catch (ArgumentException)
            {
                return new ProcessReference(processId, startTicks, null);
            }
        }

        public async Task<bool> WaitForExitAsync(int milliseconds)
        {
            if (Handle is null)
            {
                return true;
            }

            try
            {
                return await Task.Run(() => Handle.WaitForExit(milliseconds));
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        public void Kill()
        {
            if (Handle is null)
            {
                return;
            }

            try
            {
                if (!Handle.HasExited)
                {
                    Handle.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
            {
                // The retained handle belongs to the captured process; never fall back to a PID lookup.
            }
        }

        public void Dispose() => Handle?.Dispose();
    }

    private static Process? FindProcess(int processId)
    {
        try
        {
            return Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static FileStream OpenInheritableFile(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (!SetHandleInformation(
            stream.SafeFileHandle.DangerousGetHandle(), HandleFlagInherit, HandleFlagInherit))
        {
            int error = Marshal.GetLastWin32Error();
            stream.Dispose();
            throw new Win32Exception(error);
        }

        return stream;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    private static void WithSystemDirectory(bool createPowerShell, bool createModule, Action<string> test)
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string powerShellPath = Path.Combine(directory, "WindowsPowerShell", "v1.0", "powershell.exe");
            string modulePath = Path.Combine(directory, "WindowsPowerShell", "v1.0", "Modules", "LAPS", "LAPS.psd1");
            if (createPowerShell || createModule)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(powerShellPath)!);
            }

            if (createModule)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(modulePath)!);
                File.WriteAllText(modulePath, string.Empty);
            }

            if (createPowerShell)
            {
                File.WriteAllText(powerShellPath, string.Empty);
            }

            test(directory);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "NewLapsGuiTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
