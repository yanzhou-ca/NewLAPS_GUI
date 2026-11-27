using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace NewLapsGui.App.Services;

/// <summary>Native Windows clipboard access with atomic token, sequence, and text-allocation ownership cleanup.</summary>
public sealed class ClipboardService : IClipboardService
{
    private const int MaxAttempts = 3;
    private const uint CfText = 1;
    private const uint CfOemText = 7;
    private const uint CfUnicodeText = 13;
    private const uint CfLocale = 16;
    private const uint GmemMoveable = 0x0002;
    private const string OwnerFormatName = "NewLapsGui.ClipboardOwner";
    private const string ExcludeMonitorFormatName = "ExcludeClipboardContentFromMonitorProcessing";
    private const string ClipboardHistoryFormatName = "CanIncludeInClipboardHistory";
    private const string CloudClipboardFormatName = "CanUploadToCloudClipboard";

    private static readonly TimeSpan PauseBetweenAttempts = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan NativeAttemptTimeout = TimeSpan.FromSeconds(1);

    private readonly IClipboardNative _native;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _trackingGate = new();
    private readonly ConcurrentDictionary<long, Task> _outstandingNativeWork = new();
    private readonly uint _ownerFormat;
    private readonly uint _excludeMonitorFormat;
    private readonly uint _clipboardHistoryFormat;
    private readonly uint _cloudClipboardFormat;

    private long? _ownedToken;
    private uint _ownedSequence;
    private byte[]? _ownedTextIdentity;
    private int _ownedTextByteLength;
    private long _nativeWorkSequence;
    private Exception? _lateCleanupFailure;

    public ClipboardService() : this(new WindowsClipboardNative())
    {
    }

    internal ClipboardService(IClipboardNative native)
    {
        _native = native ?? throw new ArgumentNullException(nameof(native));
        _ownerFormat = _native.RegisterClipboardFormat(OwnerFormatName);
        _excludeMonitorFormat = _native.RegisterClipboardFormat(ExcludeMonitorFormatName);
        _clipboardHistoryFormat = _native.RegisterClipboardFormat(ClipboardHistoryFormatName);
        _cloudClipboardFormat = _native.RegisterClipboardFormat(CloudClipboardFormatName);
    }

    public async Task<long> SetTextAsync(string text)
    {
        (long token, _) = await SetTextCoreAsync(text, expectedSequence: null).ConfigureAwait(false);
        return token;
    }

    internal Task<(long Token, uint Sequence)> SetTextIfSequenceMatchesAsync(string text, uint expectedSequence)
        => SetTextCoreAsync(text, expectedSequence);

    private async Task<(long Token, uint Sequence)> SetTextCoreAsync(string text, uint? expectedSequence)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ClipboardOwnership ownership = await RunAsync(
                cancellationToken => SetText(text, expectedSequence, cancellationToken),
                ownership => CleanupLateSetTextAsync(ownership)).ConfigureAwait(false);
            _ownedToken = ownership.Token;
            _ownedSequence = ownership.Sequence;
            _ownedTextIdentity = ownership.TextIdentity;
            _ownedTextByteLength = ownership.TextByteLength;
            return (ownership.Token, ownership.Sequence);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<bool> ClearIfOwnershipMatchesAsync(long token)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_ownedToken != token)
            {
                return false;
            }

            bool cleared = await RunAsync(
                cancellationToken => ClearIfOwnershipMatches(
                    token,
                    _ownedSequence,
                    _ownedTextIdentity!,
                    _ownedTextByteLength,
                    cancellationToken))
                .ConfigureAwait(false);
            _ownedToken = null;
            _ownedSequence = 0;
            _ownedTextIdentity = null;
            _ownedTextByteLength = 0;
            return cleared;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private ClipboardOwnership SetText(
        string text,
        uint? expectedSequence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (_ownerFormat == 0)
        {
            throw new InvalidOperationException("The clipboard ownership format could not be registered.");
        }

        if (_excludeMonitorFormat == 0 || _clipboardHistoryFormat == 0 || _cloudClipboardFormat == 0)
        {
            throw new ClipboardSecurityException(
                new InvalidOperationException("A required clipboard privacy format could not be registered."));
        }

        long token = CreateToken();
        byte[] textIdentity = CreateTextIdentity();
        byte[] textBytes = Encoding.Unicode.GetBytes(text + "\0");
        var unicodeData = new byte[textBytes.Length + textIdentity.Length + sizeof(char)];
        Buffer.BlockCopy(textBytes, 0, unicodeData, 0, textBytes.Length);
        Buffer.BlockCopy(textIdentity, 0, unicodeData, textBytes.Length, textIdentity.Length);
        var allocations = new List<ClipboardAllocation>(8);

        ClipboardAllocation Allocate(uint format, byte[] bytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allocation = new ClipboardAllocation(format, AllocBytes(bytes));
            allocations.Add(allocation);
            cancellationToken.ThrowIfCancellationRequested();
            return allocation;
        }

        bool Transfer(ClipboardAllocation allocation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IntPtr clipboardMemory = _native.SetClipboardData(allocation.Format, allocation.Memory);
            if (clipboardMemory == IntPtr.Zero)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            allocation.Transferred = true;
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        try
        {
            ClipboardAllocation textData = Allocate(CfUnicodeText, unicodeData);
            ClipboardAllocation locale = Allocate(CfLocale, BitConverter.GetBytes((uint)CultureInfo.CurrentCulture.LCID));
            ClipboardAllocation ansiText = Allocate(CfText, new byte[] { 0 });
            ClipboardAllocation oemText = Allocate(CfOemText, new byte[] { 0 });
            ClipboardAllocation excludeMonitor = Allocate(_excludeMonitorFormat, new byte[sizeof(uint)]);
            ClipboardAllocation clipboardHistory = Allocate(_clipboardHistoryFormat, new byte[sizeof(uint)]);
            ClipboardAllocation cloudClipboard = Allocate(_cloudClipboardFormat, new byte[sizeof(uint)]);
            ClipboardAllocation owner = Allocate(_ownerFormat, BitConverter.GetBytes(token));

            cancellationToken.ThrowIfCancellationRequested();
            if (!_native.OpenClipboard(IntPtr.Zero))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new Win32Exception(_native.GetLastWin32Error());
            }

            ClipboardOwnership ownership = default;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (expectedSequence.HasValue
                    && _native.GetClipboardSequenceNumber() != expectedSequence.Value)
                {
                    throw new InvalidOperationException(
                        "The clipboard changed after the test snapshot; refusing to overwrite it.");
                }

                if (!EmptyClipboard(cancellationToken))
                {
                    throw new Win32Exception(_native.GetLastWin32Error());
                }

                try
                {
                    // Install every required privacy exclusion before exposing any password text.
                    // All formats are committed under this one OpenClipboard transaction.
                    if (!Transfer(excludeMonitor)
                        || !Transfer(clipboardHistory)
                        || !Transfer(cloudClipboard))
                    {
                        throw new ClipboardSecurityException(new Win32Exception(_native.GetLastWin32Error()));
                    }

                    if (!Transfer(textData))
                    {
                        throw new Win32Exception(_native.GetLastWin32Error());
                    }

                    // Windows can synthesize locale/ANSI/OEM formats after CloseClipboard. Write them
                    // explicitly so the sequence remains stable, but keep ANSI/OEM as empty placeholders:
                    // an external Unicode-only replacement must not leave a legacy copy of the password.
                    if (!Transfer(locale) || !Transfer(ansiText) || !Transfer(oemText) || !Transfer(owner))
                    {
                        throw new Win32Exception(_native.GetLastWin32Error());
                    }

                    uint sequence = _native.GetClipboardSequenceNumber();
                    cancellationToken.ThrowIfCancellationRequested();
                    ownership = new ClipboardOwnership(token, sequence, textIdentity, textBytes.Length);
                }
                catch (Exception ex)
                {
                    // A cancelled or failed marker write can leave password text without an ownership
                    // marker. Roll back while the transaction is still open; never retry uncertain state.
                    if (!EmptyClipboard(CancellationToken.None) && textData.Transferred)
                    {
                        throw new ClipboardCleanupException(ex);
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    throw;
                }
            }
            finally
            {
                _native.CloseClipboard();
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException ex) when (textData.Transferred)
            {
                // Cancellation can arrive during CloseClipboard. Reopen only if the complete ownership
                // identity still matches, so a concurrent external replacement is never cleared. If
                // our marker is already gone, the clipboard was emptied (no API removes a single
                // format), so the password went with it: a benign outcome, not a cleanup failure.
                // Only a still-present marker that cannot be verified and cleared is uncertain.
                if (!ClearIfOwnershipMatches(
                        ownership.Token,
                        ownership.Sequence,
                        ownership.TextIdentity,
                        ownership.TextByteLength,
                        CancellationToken.None,
                        out bool ownershipMarkerMatched)
                    && ownershipMarkerMatched)
                {
                    throw new ClipboardCleanupException(ex);
                }

                throw;
            }

            return ownership;
        }
        finally
        {
            foreach (ClipboardAllocation allocation in allocations)
            {
                if (!allocation.Transferred)
                {
                    _native.GlobalFree(allocation.Memory);
                }
            }
        }
    }

    private readonly struct ClipboardOwnership
    {
        public ClipboardOwnership(long token, uint sequence, byte[] textIdentity, int textByteLength)
        {
            Token = token;
            Sequence = sequence;
            TextIdentity = textIdentity;
            TextByteLength = textByteLength;
        }

        public long Token { get; }
        public uint Sequence { get; }
        public byte[] TextIdentity { get; }
        public int TextByteLength { get; }
    }

    private sealed class ClipboardAllocation
    {
        public ClipboardAllocation(uint format, IntPtr memory)
        {
            Format = format;
            Memory = memory;
        }

        public uint Format { get; }
        public IntPtr Memory { get; }
        public bool Transferred { get; set; }
    }

    private bool ClearIfOwnershipMatches(
        long token,
        uint expectedSequence,
        byte[] expectedTextIdentity,
        int expectedTextByteLength,
        CancellationToken cancellationToken)
        => ClearIfOwnershipMatches(
            token, expectedSequence, expectedTextIdentity, expectedTextByteLength, cancellationToken, out _);

    /// <param name="ownershipMarkerMatched">
    /// Whether the clipboard still carried this write's ownership token, whatever the final decision.
    /// </param>
    private bool ClearIfOwnershipMatches(
        long token,
        uint expectedSequence,
        byte[] expectedTextIdentity,
        int expectedTextByteLength,
        CancellationToken cancellationToken,
        out bool ownershipMarkerMatched)
    {
        ownershipMarkerMatched = false;
        if (_ownerFormat == 0)
        {
            throw new InvalidOperationException("The clipboard ownership format could not be registered.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_native.OpenClipboard(IntPtr.Zero))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new Win32Exception(_native.GetLastWin32Error());
        }

        bool clear = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            IntPtr marker = _native.GetClipboardData(_ownerFormat);
            cancellationToken.ThrowIfCancellationRequested();
            if (marker != IntPtr.Zero)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UIntPtr markerSize = _native.GlobalSize(marker);
                cancellationToken.ThrowIfCancellationRequested();
                if (markerSize.ToUInt64() >= sizeof(long))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IntPtr locked = _native.GlobalLock(marker);
                    if (locked == IntPtr.Zero)
                    {
                        throw new Win32Exception(_native.GetLastWin32Error());
                    }

                    long current;
                    try
                    {
                        current = BitConverter.ToInt64(ReadBytes(locked, sizeof(long)), 0);
                    }
                    finally
                    {
                        _native.GlobalUnlock(marker);
                    }

                    ownershipMarkerMatched = current == token;
                    cancellationToken.ThrowIfCancellationRequested();
                    uint currentSequence = _native.GetClipboardSequenceNumber();
                    cancellationToken.ThrowIfCancellationRequested();
                    clear = ownershipMarkerMatched
                        && currentSequence == expectedSequence
                        && TextIdentityMatches(expectedTextIdentity, expectedTextByteLength, cancellationToken);
                }
            }

            if (clear && !EmptyClipboard(cancellationToken))
            {
                throw new Win32Exception(_native.GetLastWin32Error());
            }
        }
        finally
        {
            _native.CloseClipboard();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return clear;
    }

    private bool TextIdentityMatches(
        byte[] expectedIdentity,
        int textByteLength,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IntPtr text = _native.GetClipboardData(CfUnicodeText);
        cancellationToken.ThrowIfCancellationRequested();
        if (text == IntPtr.Zero)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        UIntPtr size = _native.GlobalSize(text);
        cancellationToken.ThrowIfCancellationRequested();
        int identityLength = expectedIdentity.Length;
        if (identityLength == 0
            || textByteLength < sizeof(char)
            || textByteLength > int.MaxValue - identityLength - sizeof(char)
            || size.ToUInt64() < (ulong)(textByteLength + identityLength + sizeof(char)))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        IntPtr locked = _native.GlobalLock(text);
        if (locked == IntPtr.Zero)
        {
            throw new Win32Exception(_native.GetLastWin32Error());
        }

        bool matches;
        try
        {
            // Windows may return a fresh temporary HGLOBAL for text reads. The random identity
            // appended after CF_UNICODETEXT's null terminator follows the allocation and its copies.
            var actual = new byte[identityLength];
            Marshal.Copy(IntPtr.Add(locked, textByteLength), actual, 0, actual.Length);
            matches = true;
            for (int index = 0; index < actual.Length; index++)
            {
                if (actual[index] != expectedIdentity[index])
                {
                    matches = false;
                    break;
                }
            }
        }
        finally
        {
            _native.GlobalUnlock(text);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return matches;
    }

    private bool EmptyClipboard(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool emptied = _native.EmptyClipboard();
        cancellationToken.ThrowIfCancellationRequested();
        return emptied;
    }

    private static long CreateToken()
    {
        byte[] bytes = new byte[sizeof(long)];
        using var random = new RNGCryptoServiceProvider();
        random.GetBytes(bytes);
        long token = BitConverter.ToInt64(bytes, 0);
        return token == 0 ? 1 : token;
    }

    private static byte[] CreateTextIdentity()
    {
        // Leave the final UTF-16 code unit zero: Windows normalizes CF_UNICODETEXT's terminator.
        var identity = new byte[14];
        using var random = new RNGCryptoServiceProvider();
        random.GetBytes(identity);
        for (int index = 0; index < identity.Length; index += sizeof(char))
        {
            if (identity[index] == 0 && identity[index + 1] == 0)
            {
                identity[index] = 1;
            }
        }

        return identity;
    }

    private IntPtr AllocBytes(byte[] bytes)
    {
        IntPtr memory = _native.GlobalAlloc(GmemMoveable, new UIntPtr((uint)bytes.Length));
        if (memory == IntPtr.Zero)
        {
            throw new Win32Exception(_native.GetLastWin32Error());
        }

        IntPtr locked = _native.GlobalLock(memory);
        if (locked == IntPtr.Zero)
        {
            _native.GlobalFree(memory);
            throw new Win32Exception(_native.GetLastWin32Error());
        }

        try
        {
            Marshal.Copy(bytes, 0, locked, bytes.Length);
        }
        finally
        {
            _native.GlobalUnlock(memory);
        }

        return memory;
    }

    private static byte[] ReadBytes(IntPtr source, int count)
    {
        var bytes = new byte[count];
        Marshal.Copy(source, bytes, 0, count);
        return bytes;
    }

    private Task CleanupLateSetTextAsync(ClipboardOwnership ownership)
        => OnStaThreadAsync(
            _ => ClearIfOwnershipMatches(
                ownership.Token,
                ownership.Sequence,
                ownership.TextIdentity,
                ownership.TextByteLength,
                CancellationToken.None),
            CancellationToken.None);

    private Task<T> RunAsync<T>(Func<CancellationToken, T> operation, Func<T, Task>? lateResultCleanup = null)
        => RetryAsync(
            () => RunAttemptAsync(operation, lateResultCleanup),
            MaxAttempts,
            () => Task.Delay(PauseBetweenAttempts));

    private async Task<T> RunAttemptAsync<T>(
        Func<CancellationToken, T> operation,
        Func<T, Task>? lateResultCleanup)
    {
        using var cancellation = new CancellationTokenSource();
        TrackedAttempt tracked = BeginTrackedAttempt();
        bool lateWorkHandedOff = false;
        try
        {
            Task<T> attempt = OnStaThreadAsync(
                cancellationToken => operation(cancellationToken), cancellation.Token);
            Task timeout = Task.Delay(NativeAttemptTimeout, cancellation.Token);
            if (await Task.WhenAny(attempt, timeout).ConfigureAwait(false) == attempt)
            {
                cancellation.Cancel();
                T result = await attempt.ConfigureAwait(false);
                CompleteTrackedAttempt(tracked, null);
                return result;
            }

            cancellation.Cancel();
            lateWorkHandedOff = true;
            _ = ObserveTrackedLateResultAsync(attempt, lateResultCleanup, tracked);
            throw new ClipboardUnavailableException(
                new TimeoutException("The Windows clipboard did not respond within the attempt deadline."));
        }
        catch
        {
            if (!lateWorkHandedOff)
            {
                CompleteTrackedAttempt(tracked, null);
            }

            throw;
        }
    }

    private TrackedAttempt BeginTrackedAttempt()
    {
        long id = Interlocked.Increment(ref _nativeWorkSequence);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_trackingGate)
        {
            _outstandingNativeWork.TryAdd(id, completion.Task);
        }

        return new TrackedAttempt(id, completion);
    }

    private void CompleteTrackedAttempt(TrackedAttempt tracked, Exception? failure)
    {
        lock (_trackingGate)
        {
            if (failure is null)
            {
                tracked.Completion.TrySetResult(true);
            }
            else
            {
                Volatile.Write(ref _lateCleanupFailure, failure);
                tracked.Completion.TrySetException(failure);
            }

            _outstandingNativeWork.TryRemove(tracked.Id, out _);
        }
    }

    private async Task ObserveTrackedLateResultAsync<T>(
        Task<T> attempt, Func<T, Task>? cleanup, TrackedAttempt tracked)
    {
        try
        {
            await ObserveLateResultAsync(attempt, cleanup).ConfigureAwait(false);
            CompleteTrackedAttempt(tracked, null);
        }
        catch (Exception ex)
        {
            // Record the terminal failure and remove the pending entry atomically for Quiesce.
            CompleteTrackedAttempt(tracked, ex);
        }
    }

    private static async Task ObserveLateResultAsync<T>(Task<T> attempt, Func<T, Task>? cleanup)
    {
        try
        {
            T result = await attempt.ConfigureAwait(false);
            if (cleanup != null)
            {
                await cleanup(result).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The public deadline canceled this attempt. SetText rolls back a partial transaction
            // before throwing, and Clear's cancellation checks either precede mutation or follow a
            // completed clear, so this is a safe terminal state rather than a blind retry.
        }
        catch (ClipboardCleanupException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ClipboardCleanupException(ex);
        }
    }

    public Task QuiesceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => QuiesceAsync(timeout, cancellationToken, afterSnapshot: null);

    internal async Task QuiesceAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action? afterSnapshot)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Exception? lateFailure;
            Task[] outstanding;
            lock (_trackingGate)
            {
                lateFailure = _lateCleanupFailure;
                outstanding = _outstandingNativeWork.Values.ToArray();
            }

            if (lateFailure is not null)
            {
                throw lateFailure is ClipboardCleanupException
                    ? lateFailure
                    : new ClipboardCleanupException(lateFailure);
            }

            afterSnapshot?.Invoke();
            if (outstanding.Length == 0)
            {
                return;
            }

            TimeSpan remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("Timed out waiting for outstanding Windows clipboard work to quiesce.");
            }

            using var delayCancellation = new CancellationTokenSource();
            Task all = Task.WhenAll(outstanding);
            Task delay = Task.Delay(remaining, delayCancellation.Token);
            Task completed = await Task.WhenAny(all, delay).ConfigureAwait(false);
            delayCancellation.Cancel();
            if (completed == all)
            {
                try
                {
                    await all.ConfigureAwait(false);
                }
                catch
                {
                    lock (_trackingGate)
                    {
                        lateFailure = _lateCleanupFailure;
                    }

                    if (lateFailure is not null)
                    {
                        throw lateFailure is ClipboardCleanupException
                            ? lateFailure
                            : new ClipboardCleanupException(lateFailure);
                    }

                    throw;
                }

                // A new attempt may have started, or a late observer may have recorded a failure.
                // Recheck both pieces of state together instead of treating this snapshot as final.
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out waiting for outstanding Windows clipboard work to quiesce.");
        }
    }

    private sealed class TrackedAttempt
    {
        public TrackedAttempt(long id, TaskCompletionSource<bool> completion)
            => (Id, Completion) = (id, completion);

        public long Id { get; }

        public TaskCompletionSource<bool> Completion { get; }
    }

    internal static async Task<T> RetryAsync<T>(Func<Task<T>> attempt, int maxAttempts, Func<Task> pause)
    {
        for (int attemptNumber = 1; ; attemptNumber++)
        {
            try
            {
                return await attempt().ConfigureAwait(false);
            }
            catch (ExternalException ex)
            {
                if (attemptNumber >= maxAttempts)
                {
                    throw new ClipboardUnavailableException(ex);
                }
            }

            await pause().ConfigureAwait(false);
        }
    }

    private static Task<T> OnStaThreadAsync<T>(Func<CancellationToken, T> operation, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(operation(cancellationToken));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Clipboard",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    internal interface IClipboardNative
    {
        uint RegisterClipboardFormat(string format);
        bool OpenClipboard(IntPtr owner);
        bool CloseClipboard();
        bool EmptyClipboard();
        IntPtr SetClipboardData(uint format, IntPtr memory);
        IntPtr GetClipboardData(uint format);
        uint GetClipboardSequenceNumber();
        IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        UIntPtr GlobalSize(IntPtr memory);
        IntPtr GlobalLock(IntPtr memory);
        bool GlobalUnlock(IntPtr memory);
        IntPtr GlobalFree(IntPtr memory);
        int GetLastWin32Error();
    }

    private sealed class WindowsClipboardNative : IClipboardNative
    {
        public uint RegisterClipboardFormat(string format) => NativeMethods.RegisterClipboardFormat(format);
        public bool OpenClipboard(IntPtr owner) => NativeMethods.OpenClipboard(owner);
        public bool CloseClipboard() => NativeMethods.CloseClipboard();
        public bool EmptyClipboard() => NativeMethods.EmptyClipboard();
        public IntPtr SetClipboardData(uint format, IntPtr memory) => NativeMethods.SetClipboardData(format, memory);
        public IntPtr GetClipboardData(uint format) => NativeMethods.GetClipboardData(format);
        public uint GetClipboardSequenceNumber() => NativeMethods.GetClipboardSequenceNumber();
        public IntPtr GlobalAlloc(uint flags, UIntPtr bytes) => NativeMethods.GlobalAlloc(flags, bytes);
        public UIntPtr GlobalSize(IntPtr memory) => NativeMethods.GlobalSize(memory);
        public IntPtr GlobalLock(IntPtr memory) => NativeMethods.GlobalLock(memory);
        public bool GlobalUnlock(IntPtr memory) => NativeMethods.GlobalUnlock(memory);
        public IntPtr GlobalFree(IntPtr memory) => NativeMethods.GlobalFree(memory);
        public int GetLastWin32Error() => Marshal.GetLastWin32Error();

        private static class NativeMethods
        {
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool OpenClipboard(IntPtr hWndNewOwner);

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseClipboard();

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool EmptyClipboard();

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr SetClipboardData(uint format, IntPtr memory);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr GetClipboardData(uint format);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern uint GetClipboardSequenceNumber();

            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern uint RegisterClipboardFormat(string format);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern UIntPtr GlobalSize(IntPtr memory);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr GlobalLock(IntPtr memory);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GlobalUnlock(IntPtr memory);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr GlobalFree(IntPtr memory);
        }
    }
}
