using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLapsGui.App.Services;

/// <summary>
/// Low-level Win32 clipboard boundary, abstracted so <see cref="ClipboardService"/> can be
/// unit-tested offline without touching the interactive desktop clipboard.
/// </summary>
internal interface INativeClipboardBackend
{
    uint GetSequenceNumber();

    /// <summary>
    /// Atomically empties the clipboard, sets Windows privacy exclusion formats and UTF-16 text,
    /// closes the clipboard, and returns the resulting clipboard sequence number.
    /// </summary>
    uint WriteSecretWithPrivacyFormats(string text);

    /// <summary>
    /// Atomically verifies the sequence number still matches <paramref name="expectedSequenceNumber"/>
    /// and empties the clipboard. Returns <c>false</c> if another program already replaced it.
    /// </summary>
    bool ClearIfSequenceMatches(uint expectedSequenceNumber);
}

/// <summary>
/// M3 (SecureClipboard): lean, privacy-flagged clipboard service (~180 lines vs. the previous
/// 873-line state machine). Sets Microsoft's documented clipboard history/cloud exclusion formats
/// in one <c>OpenClipboard</c> transaction and uses <c>GetClipboardSequenceNumber</c> to avoid
/// wiping newer user copies.
/// </summary>
public sealed class ClipboardService : IClipboardService
{
    private const int MaxTransientAttempts = 3;
    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan NativeAttemptTimeout = TimeSpan.FromSeconds(1);

    private readonly INativeClipboardBackend _backend;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public ClipboardService()
        : this(new Win32ClipboardBackend(), (d, ct) => Task.Delay(d, ct))
    {
    }

    internal ClipboardService(
        INativeClipboardBackend backend,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        => (_backend, _delay) = (backend, delay ?? ((d, ct) => Task.Delay(d, ct)));

    public Task<uint> SetSecretTextAsync(string text, CancellationToken ct = default)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        return ExecuteWithRetriesAsync(
            () => _backend.WriteSecretWithPrivacyFormats(text),
            "Could not write the password to the Windows clipboard.",
            ct);
    }

    public Task<bool> ClearIfSequenceMatchesAsync(uint expectedSequenceNumber, CancellationToken ct = default)
    {
        // Fast path: if the clipboard has already changed, don't even contend for OpenClipboard.
        if (_backend.GetSequenceNumber() != expectedSequenceNumber)
        {
            return Task.FromResult(false);
        }

        return ExecuteWithRetriesAsync(
            () => _backend.ClearIfSequenceMatches(expectedSequenceNumber),
            "Could not clear the Windows clipboard.",
            ct);
    }

    private async Task<T> ExecuteWithRetriesAsync<T>(
        Func<T> operation, string failureMessage, CancellationToken ct)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= MaxTransientAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await RunOnBoundedStaThreadAsync(operation, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Win32Exception ex) when (attempt < MaxTransientAttempts)
            {
                lastError = ex;
                await _delay(RetryPause, ct).ConfigureAwait(false);
            }
            catch (ExternalException ex) when (attempt < MaxTransientAttempts)
            {
                lastError = ex;
                await _delay(RetryPause, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ClipboardUnavailableException)
            {
                throw new ClipboardUnavailableException(failureMessage, ex);
            }
        }

        throw new ClipboardUnavailableException(failureMessage, lastError);
    }

    private static async Task<T> RunOnBoundedStaThreadAsync<T>(Func<T> operation, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(operation());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "NewLapsGui.ClipboardSta",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(NativeAttemptTimeout);
        Task delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
        Task completed = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
        if (completed == tcs.Task)
        {
            return await tcs.Task.ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        throw new ClipboardUnavailableException("Timed out waiting for the Windows clipboard.");
    }

    private sealed class Win32ClipboardBackend : INativeClipboardBackend
    {
        private const uint CfUnicodeText = 13;
        private const uint GmemMoveable = 0x0002;
        private const uint GmemZeroInit = 0x0040;

        // Documented Microsoft Win32 cloud/history exclusion formats + third-party viewer marker.
        private const string ExcludeMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
        private const string CanIncludeHistoryFormat = "CanIncludeInClipboardHistory";
        private const string CanUploadCloudFormat = "CanUploadToCloudClipboard";
        private const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";

        public uint GetSequenceNumber() => GetClipboardSequenceNumber();

        public uint WriteSecretWithPrivacyFormats(string text)
        {
            uint excludeFmt = RegisterRequiredFormat(ExcludeMonitorFormat);
            uint historyFmt = RegisterRequiredFormat(CanIncludeHistoryFormat);
            uint cloudFmt = RegisterRequiredFormat(CanUploadCloudFormat);
            uint viewerIgnoreFmt = RegisterClipboardFormat(ViewerIgnoreFormat);

            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenClipboard failed.");
            }

            bool committed = false;
            try
            {
                if (!EmptyClipboard())
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "EmptyClipboard failed.");
                }

                // Set all privacy exclusion markers before publishing the text in the same transaction.
                SetDwordFormat(excludeFmt, 0);
                SetDwordFormat(historyFmt, 0);
                SetDwordFormat(cloudFmt, 0);
                if (viewerIgnoreFmt != 0)
                {
                    SetDwordFormat(viewerIgnoreFmt, 0);
                }

                SetUnicodeText(text);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    EmptyClipboard();
                }

                CloseClipboard();
            }

            return GetClipboardSequenceNumber();
        }

        public bool ClearIfSequenceMatches(uint expectedSequenceNumber)
        {
            if (GetClipboardSequenceNumber() != expectedSequenceNumber)
            {
                return false;
            }

            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenClipboard failed.");
            }

            try
            {
                if (GetClipboardSequenceNumber() != expectedSequenceNumber)
                {
                    return false;
                }

                if (!EmptyClipboard())
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "EmptyClipboard failed.");
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        private static uint RegisterRequiredFormat(string name)
        {
            uint format = RegisterClipboardFormat(name);
            if (format == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"RegisterClipboardFormat({name}) failed.");
            }

            return format;
        }

        private static void SetDwordFormat(uint format, uint value)
            => SetBytesFormat(format, BitConverter.GetBytes(value));

        private static void SetUnicodeText(string text)
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(text + "\0");
            try
            {
                SetBytesFormat(CfUnicodeText, utf16);
            }
            finally
            {
                Array.Clear(utf16, 0, utf16.Length);
            }
        }

        private static void SetBytesFormat(uint format, byte[] data)
        {
            IntPtr hGlobal = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)data.Length);
            if (hGlobal == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalAlloc failed.");
            }

            bool ownedByClipboard = false;
            try
            {
                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalLock failed.");
                }

                try
                {
                    Marshal.Copy(data, 0, ptr, data.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetClipboardData failed.");
                }

                ownedByClipboard = true;
            }
            finally
            {
                if (!ownedByClipboard)
                {
                    GlobalFree(hGlobal);
                }
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);
    }
}
