using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NewLapsGui.Infrastructure.Laps;

/// <summary>Runs a bounded child process inside a kill-on-close Job Object.</summary>
internal static class WindowsLapsProcessRunner
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    internal const int MaxOutputCharacters = 64 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding LenientUtf8 = new UTF8Encoding(false, false);

    internal sealed class ProcessOutput
    {
        public ProcessOutput(int exitCode, string standardOutput, string standardError, bool wasTruncated)
            => (ExitCode, StandardOutput, StandardError, WasTruncated) =
                (exitCode, standardOutput, standardError, wasTruncated);

        public int ExitCode { get; }
        public string StandardOutput { get; }
        public string StandardError { get; }
        public bool WasTruncated { get; }
    }

    public static Task<ProcessOutput> RunAsync(
        ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken ct = default)
        => RunAsync(startInfo, timeout, ct, token => StartSuspended(startInfo, out _, out _, token));

    internal static async Task<ProcessOutput> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken ct,
        Func<CancellationToken, ProcessStartResult> startSuspended)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        ct.ThrowIfCancellationRequested();
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        CancellationToken combinedToken = linkedCts.Token;
        using var job = new WindowsJobObject();

        SafeFileHandle? processHandle = null;
        SafeFileHandle? threadHandle = null;
        SafeFileHandle? standardOutput = null;
        SafeFileHandle? standardError = null;

        void CleanupProcess()
        {
            if (processHandle is not null)
            {
                DisposeSafely(() => NativeMethods.TerminateProcess(processHandle, 1));
            }

            DisposeSafely(job.Dispose);
            DisposeSafely(() => threadHandle?.Dispose());
            DisposeSafely(() => processHandle?.Dispose());
            DisposeSafely(() => standardOutput?.Dispose());
            DisposeSafely(() => standardError?.Dispose());
        }

        bool startupObserved = false;
        Task<ProcessStartResult>? startupTask = null;
        try
        {
            combinedToken.ThrowIfCancellationRequested();
            startupTask = Task.Run(() => startSuspended(combinedToken));
            ObserveFault(startupTask);
            ProcessStartResult started = await WaitForCompletionAsync(
                startupTask, combinedToken, static () => { }).ConfigureAwait(false);
            startupObserved = true;
            processHandle = started.ProcessHandle;
            threadHandle = started.ThreadHandle;
            standardOutput = started.StandardOutput;
            standardError = started.StandardError;

            try
            {
                combinedToken.ThrowIfCancellationRequested();
                job.AssignProcess(processHandle.DangerousGetHandle());
                if (NativeMethods.ResumeThread(threadHandle) == uint.MaxValue)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "The child process thread could not be resumed.");
                }
            }
            catch (Exception) when (combinedToken.IsCancellationRequested)
            {
                combinedToken.ThrowIfCancellationRequested();
                throw;
            }

            combinedToken.ThrowIfCancellationRequested();
            // stdout carries the parsed payload and must be exact UTF-8 (ASCII for the decryptor).
            // stderr is diagnostic only and may be in the child's OEM code page (for example a
            // localized error), so it is decoded leniently instead of failing the whole run.
            Task<CapturedText> stdoutTask = ReadCappedAsync(standardOutput, StrictUtf8);
            ObserveFault(stdoutTask);
            Task<CapturedText> stderrTask = ReadCappedAsync(standardError, LenientUtf8);
            ObserveFault(stderrTask);
            Task exitTask = Task.Run(() => WaitForExit(processHandle));
            ObserveFault(exitTask);
            Task completion = Task.WhenAll(exitTask, stdoutTask, stderrTask);
            ObserveFault(completion);

            await WaitForCompletionAsync(completion, combinedToken, CleanupProcess).ConfigureAwait(false);
            combinedToken.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (!NativeMethods.GetExitCodeProcess(processHandle, out int exitCode))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The child process exit code could not be read.");
            }

            CapturedText stdout = await stdoutTask.ConfigureAwait(false);
            CapturedText stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessOutput(
                exitCode, stdout.Text, stderr.Text, stdout.WasTruncated || stderr.WasTruncated);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("The child process exceeded its execution time limit.");
        }
        finally
        {
            if (!startupObserved && startupTask is not null)
            {
                _ = startupTask.ContinueWith(
                    task =>
                    {
                        if (task.Status == TaskStatus.RanToCompletion)
                        {
                            CleanupLateStart(task.Result);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            CleanupProcess();
        }
    }

    internal static async Task<T> WaitForCompletionAsync<T>(
        Task<T> completion, CancellationToken cancellationToken, Action cleanup)
    {
        await WaitForCompletionAsync((Task)completion, cancellationToken, cleanup).ConfigureAwait(false);
        return await completion.ConfigureAwait(false);
    }

    private static void CleanupLateStart(ProcessStartResult started)
    {
        // A native CreateProcess that returns after the deadline never reaches ResumeThread. Kill
        // the retained process handle and close every handle it returned; do not abandon the task.
        DisposeSafely(() => NativeMethods.TerminateProcess(started.ProcessHandle, 1));
        DisposeSafely(started.ThreadHandle.Dispose);
        DisposeSafely(started.ProcessHandle.Dispose);
        DisposeSafely(started.StandardOutput.Dispose);
        DisposeSafely(started.StandardError.Dispose);
    }

    internal static async Task WaitForCompletionAsync(
        Task completion, CancellationToken cancellationToken, Action cleanup)
    {
        Task cancellation = Task.Delay(Timeout.Infinite, cancellationToken);
        if (await Task.WhenAny(completion, cancellation).ConfigureAwait(false) == completion
            && !cancellationToken.IsCancellationRequested)
        {
            await completion.ConfigureAwait(false);
            return;
        }

        DisposeSafely(cleanup);
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static ProcessStartResult StartSuspended(
        ProcessStartInfo startInfo,
        out SafeFileHandle standardOutput,
        out SafeFileHandle standardError,
        CancellationToken cancellationToken = default)
    {
        ValidateStartInfo(startInfo);
        string applicationName = Path.GetFullPath(startInfo.FileName);
        SafeFileHandle? outputRead = null;
        SafeFileHandle? outputWrite = null;
        SafeFileHandle? errorRead = null;
        SafeFileHandle? errorWrite = null;
        SafeFileHandle? standardInput = null;
        SafeFileHandle? createdProcess = null;
        SafeFileHandle? createdThread = null;
        IntPtr environmentBlock = IntPtr.Zero;

        try
        {
            // Pass ProcessStartInfo.EnvironmentVariables explicitly (it starts as a copy of this
            // process's environment), so callers can hand values to the child without placing them
            // on the command line.
            environmentBlock = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(startInfo.EnvironmentVariables));

            var inputSecurity = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true,
            };
            IntPtr inputHandle = NativeMethods.CreateFile(
                "NUL", GenericRead, FileShareRead | FileShareWrite, ref inputSecurity, OpenExisting, 0, IntPtr.Zero);
            if (inputHandle == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The child input handle could not be created.");
            }

            standardInput = new SafeFileHandle(inputHandle, ownsHandle: true);
            NativeMethods.SetHandleInformation(inputHandle, HandleFlagInherit, HandleFlagInherit);
            CreatePipe(out outputRead, out outputWrite);
            CreatePipe(out errorRead, out errorWrite);

            using var startupInfo = new StartupInfoEx(standardInput!, outputWrite!, errorWrite!);
            StringBuilder arguments = new("\"" + applicationName + "\" " + startInfo.Arguments);
            uint creationFlags = CreateSuspended | ExtendedStartupInfoPresent | CreateUnicodeEnvironment;
            if (startInfo.CreateNoWindow)
            {
                creationFlags |= CreateNoWindowFlag;
            }

            if (!NativeMethods.CreateProcess(
                applicationName,
                arguments,
                IntPtr.Zero,
                IntPtr.Zero,
                true,
                creationFlags,
                environmentBlock,
                string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory,
                ref startupInfo.Value,
                out PROCESS_INFORMATION processInformation))
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    "The child process could not be started.", new Win32Exception(error));
            }

            createdProcess = new SafeFileHandle(processInformation.Process, ownsHandle: true);
            createdThread = new SafeFileHandle(processInformation.Thread, ownsHandle: true);
            cancellationToken.ThrowIfCancellationRequested();
            standardOutput = outputRead;
            standardError = errorRead;
            outputRead = null;
            errorRead = null;
            return new ProcessStartResult(
                createdProcess, createdThread, standardOutput, standardError, unchecked((int)processInformation.ProcessId));
        }
        catch
        {
            if (createdProcess is not null)
            {
                NativeMethods.TerminateProcess(createdProcess, 1);
                DisposeSafely(createdProcess.Dispose);
            }

            DisposeSafely(() => createdThread?.Dispose());
            throw;
        }
        finally
        {
            DisposeSafely(() => outputWrite?.Dispose());
            DisposeSafely(() => errorWrite?.Dispose());
            DisposeSafely(() => outputRead?.Dispose());
            DisposeSafely(() => errorRead?.Dispose());
            DisposeSafely(() => standardInput?.Dispose());
            if (environmentBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(environmentBlock);
            }
        }
    }

    /// <summary>
    /// Builds a CREATE_UNICODE_ENVIRONMENT block: <c>name=value</c> entries sorted
    /// case-insensitively, each null-terminated, followed by a final null (the marshaled string's
    /// own terminator supplies the second one for an empty block).
    /// </summary>
    internal static string BuildEnvironmentBlock(StringDictionary variables)
    {
        var names = new string[variables.Count];
        variables.Keys.CopyTo(names, 0);
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);

        var block = new StringBuilder();
        foreach (string name in names)
        {
            string value = variables[name] ?? string.Empty;
            // A leading '=' is legal (per-drive "=C:" entries); any other '=' or a null is not.
            if (name.Length == 0
                || name.IndexOf('\0') >= 0
                || name.IndexOf('=', 1) >= 0
                || value.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("The child process environment is invalid.");
            }

            block.Append(name).Append('=').Append(value).Append('\0');
        }

        block.Append('\0');
        return block.ToString();
    }

    private static void ValidateStartInfo(ProcessStartInfo startInfo)
    {
        if (startInfo.UseShellExecute
            || startInfo.RedirectStandardInput
            || !startInfo.RedirectStandardOutput
            || !startInfo.RedirectStandardError)
        {
            throw new NotSupportedException("The LAPS runner requires redirected output and error without standard input.");
        }

        if (string.IsNullOrWhiteSpace(startInfo.FileName)
            || startInfo.Arguments.IndexOf('\0') >= 0
            || (!string.IsNullOrEmpty(startInfo.WorkingDirectory) && startInfo.WorkingDirectory.IndexOf('\0') >= 0))
        {
            throw new ArgumentException("The child process start information is invalid.");
        }
    }

    private static void CreatePipe(out SafeFileHandle readHandle, out SafeFileHandle writeHandle)
    {
        var securityAttributes = new SECURITY_ATTRIBUTES
        {
            nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
            lpSecurityDescriptor = IntPtr.Zero,
        };
        if (!NativeMethods.CreatePipe(
            out IntPtr read, out IntPtr write, ref securityAttributes, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "A child output pipe could not be created.");
        }

        readHandle = new SafeFileHandle(read, ownsHandle: true);
        try
        {
            writeHandle = new SafeFileHandle(write, ownsHandle: true);
            if (!NativeMethods.SetHandleInformation(read, HandleFlagInherit, 0)
                || !NativeMethods.SetHandleInformation(write, HandleFlagInherit, HandleFlagInherit))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "A child output pipe could not be configured.");
            }
        }
        catch
        {
            readHandle.Dispose();
            throw;
        }
    }

    private static Task<CapturedText> ReadCappedAsync(SafeFileHandle handle, Encoding encoding)
        => Task.Run(() =>
        {
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
            using var reader = new StreamReader(
                stream, encoding, detectEncodingFromByteOrderMarks: false);
            var text = new StringBuilder(MaxOutputCharacters);
            bool wasTruncated = false;
            char[] buffer = new char[4096];
            while (true)
            {
                int read = reader.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                int remaining = MaxOutputCharacters - text.Length;
                int retained = Math.Min(read, remaining);
                if (retained > 0)
                {
                    text.Append(buffer, 0, retained);
                }

                if (retained < read)
                {
                    wasTruncated = true;
                }
            }

            return new CapturedText(text.ToString(), wasTruncated);
        });

    private static void WaitForExit(SafeFileHandle processHandle)
    {
        uint result = NativeMethods.WaitForSingleObject(processHandle, uint.MaxValue);
        if (result == WaitFailed)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The child process could not be waited on.");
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

    private static void DisposeSafely(Action? dispose)
    {
        try
        {
            dispose?.Invoke();
        }
        catch (Exception)
        {
            // Cleanup must not replace the operation's result, timeout, or cancellation.
        }
    }

    internal sealed class ProcessStartResult
    {
        public ProcessStartResult(
            SafeFileHandle processHandle,
            SafeFileHandle threadHandle,
            SafeFileHandle standardOutput,
            SafeFileHandle standardError,
            int processId)
            => (ProcessHandle, ThreadHandle, StandardOutput, StandardError, ProcessId) =
                (processHandle, threadHandle, standardOutput, standardError, processId);

        public int ProcessId { get; }

        public SafeFileHandle ProcessHandle { get; }
        public SafeFileHandle ThreadHandle { get; }
        public SafeFileHandle StandardOutput { get; }
        public SafeFileHandle StandardError { get; }
    }

    internal sealed class StartupInfoEx : IDisposable
    {
        private IntPtr _attributeList;
        private bool _attributeListInitialized;
        private GCHandle _handleList;
        private STARTUPINFOEXW _value;

        internal StartupInfoEx(
            SafeFileHandle standardInput, SafeFileHandle standardOutput, SafeFileHandle standardError)
        {
            InheritedHandles = new[]
            {
                standardInput.DangerousGetHandle(),
                standardOutput.DangerousGetHandle(),
                standardError.DangerousGetHandle(),
            };
            _handleList = GCHandle.Alloc(InheritedHandles, GCHandleType.Pinned);

            try
            {
                IntPtr size = IntPtr.Zero;
                NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                int error = Marshal.GetLastWin32Error();
                if (error != ErrorInsufficientBuffer || size == IntPtr.Zero)
                {
                    throw new Win32Exception(error, "The process attribute list size could not be determined.");
                }

                _attributeList = Marshal.AllocHGlobal(size);
                if (!NativeMethods.InitializeProcThreadAttributeList(_attributeList, 1, 0, ref size))
                {
                    throw new Win32Exception(
                        Marshal.GetLastWin32Error(), "The process attribute list could not be initialized.");
                }

                _attributeListInitialized = true;
                if (!NativeMethods.UpdateProcThreadAttribute(
                    _attributeList,
                    0,
                    new UIntPtr(ProcThreadAttributeHandleList),
                    _handleList.AddrOfPinnedObject(),
                    new UIntPtr((uint)(InheritedHandles.Length * IntPtr.Size)),
                    IntPtr.Zero,
                    IntPtr.Zero))
                {
                    throw new Win32Exception(
                        Marshal.GetLastWin32Error(), "The process handle list could not be configured.");
                }

                _value = new STARTUPINFOEXW
                {
                    StartupInfo = new STARTUPINFOW
                    {
                        cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>(),
                        dwFlags = StartfUseStdHandles,
                        hStdInput = InheritedHandles[0],
                        hStdOutput = InheritedHandles[1],
                        hStdError = InheritedHandles[2],
                    },
                    lpAttributeList = _attributeList,
                };
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal ref STARTUPINFOEXW Value => ref _value;
        internal IntPtr[] InheritedHandles { get; }

        public void Dispose()
        {
            if (_attributeListInitialized)
            {
                NativeMethods.DeleteProcThreadAttributeList(_attributeList);
                _attributeListInitialized = false;
            }

            if (_attributeList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_attributeList);
                _attributeList = IntPtr.Zero;
            }

            if (_handleList.IsAllocated)
            {
                _handleList.Free();
            }

            GC.SuppressFinalize(this);
        }
    }

    private sealed class CapturedText
    {
        public CapturedText(string text, bool wasTruncated) => (Text, WasTruncated) = (text, wasTruncated);
        public string Text { get; }
        public bool WasTruncated { get; }
    }

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindowFlag = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint ProcThreadAttributeHandleList = 0x00020002;
    private const int ErrorInsufficientBuffer = 122;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint WaitFailed = 0xFFFFFFFF;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct STARTUPINFOW
    {
        public uint cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_INFORMATION
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
        public IntPtr lpSecurityDescriptor;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcess(
            string? applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string? currentDirectory,
            ref STARTUPINFOEXW startupInfo,
            out PROCESS_INFORMATION createdProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InitializeProcThreadAttributeList(
            IntPtr attributeList, int attributeCount, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateProcThreadAttribute(
            IntPtr attributeList, uint flags, UIntPtr attribute, IntPtr value, UIntPtr size,
            IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        public static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(SafeFileHandle threadHandle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFile(
            string fileName, uint desiredAccess, uint shareMode, ref SECURITY_ATTRIBUTES securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreatePipe(
            out IntPtr readHandle, out IntPtr writeHandle, ref SECURITY_ATTRIBUTES securityAttributes, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeFileHandle process, out int exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
    }
}
