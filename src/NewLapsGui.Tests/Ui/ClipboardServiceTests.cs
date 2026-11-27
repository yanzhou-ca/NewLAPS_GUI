using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using NewLapsGui.App.Services;
using Xunit;

namespace NewLapsGui.Tests.Ui;

/// <summary>
/// The retry policy that keeps a transiently locked Windows clipboard (another program — a
/// clipboard manager, <c>rdpclip</c>, Win+V history — has it open) from failing a Copy.
/// </summary>
public sealed class ClipboardServiceTests
{
    private const int CantOpenClipboard = unchecked((int)0x800401D0); // CLIPBRD_E_CANT_OPEN

    private static COMException Locked() => new("Clipboard is locked.", CantOpenClipboard);

    [Fact]
    public async Task RetryAsync_FirstAttemptSucceeds_RunsOnceWithoutPausing()
    {
        int attempts = 0, pauses = 0;

        string result = await ClipboardService.RetryAsync(
            () => { attempts++; return Task.FromResult("ok"); },
            maxAttempts: 3,
            pause: () => { pauses++; return Task.CompletedTask; });

        Assert.Equal("ok", result);
        Assert.Equal(1, attempts);
        Assert.Equal(0, pauses);
    }

    [Fact]
    public async Task RetryAsync_TransientLock_RetriesUntilItSucceeds()
    {
        int attempts = 0, pauses = 0;

        string result = await ClipboardService.RetryAsync(
            () =>
            {
                attempts++;
                return attempts < 3 ? Task.FromException<string>(Locked()) : Task.FromResult("ok");
            },
            maxAttempts: 3,
            pause: () => { pauses++; return Task.CompletedTask; });

        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
        Assert.Equal(2, pauses);
    }

    [Fact]
    public async Task RetryAsync_LockNeverClears_ThrowsClipboardUnavailableAfterMaxAttempts()
    {
        int attempts = 0, pauses = 0;

        ClipboardUnavailableException ex = await Assert.ThrowsAsync<ClipboardUnavailableException>(
            () => ClipboardService.RetryAsync<string>(
                () => { attempts++; return Task.FromException<string>(Locked()); },
                maxAttempts: 3,
                pause: () => { pauses++; return Task.CompletedTask; }));

        Assert.Equal(3, attempts);
        Assert.Equal(2, pauses); // no pause after the final failed attempt
        Assert.IsType<COMException>(ex.InnerException);
    }

    [Fact]
    public async Task RetryAsync_NonClipboardFailure_PropagatesWithoutRetrying()
    {
        int attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ClipboardService.RetryAsync<string>(
                () => { attempts++; return Task.FromException<string>(new InvalidOperationException("bug")); },
                maxAttempts: 3,
                pause: () => Task.CompletedTask));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task SetTextAsync_NativeWritePlan_IncludesPrivacyFormatsTextAndOwnerInOneTransaction()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);

        long token = await service.SetTextAsync("unit-test-value");

        Assert.Equal(
            new[] { "NewLapsGui.ClipboardOwner", "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" },
            native.RegisteredFormats);
        Assert.Equal(
            new[]
            {
                native.Id("ExcludeClipboardContentFromMonitorProcessing"),
                native.Id("CanIncludeInClipboardHistory"),
                native.Id("CanUploadToCloudClipboard"),
                13u,
                16u,
                1u,
                7u,
                native.Id("NewLapsGui.ClipboardOwner"),
            },
            native.Writes);
        Assert.All(native.WriteWhileOpen, Assert.True);
        Assert.Equal(1, native.OpenCount);
        Assert.Equal(1, native.EmptyCount);
        Assert.Equal(1, native.CloseCount);
        Assert.Equal(new byte[4], native.Data[native.Id("ExcludeClipboardContentFromMonitorProcessing")]);
        Assert.Equal(new byte[4], native.Data[native.Id("CanIncludeInClipboardHistory")]);
        Assert.Equal(new byte[4], native.Data[native.Id("CanUploadToCloudClipboard")]);
        int unicodeTextByteLength = Encoding.Unicode.GetByteCount("unit-test-value\0");
        Assert.True(native.Data[13].Length > unicodeTextByteLength);
        Assert.Equal(
            "unit-test-value",
            Encoding.Unicode.GetString(native.Data[13], 0, unicodeTextByteLength).TrimEnd('\0'));
        Assert.Equal(BitConverter.GetBytes((uint)CultureInfo.CurrentCulture.LCID), native.Data[16]);
        Assert.Equal(new byte[] { 0 }, native.Data[1]);
        Assert.Equal(new byte[] { 0 }, native.Data[7]);
        Assert.Equal(BitConverter.GetBytes(token), native.Data[native.Id("NewLapsGui.ClipboardOwner")]);
    }

    [Theory]
    [InlineData(true)]  // ClearIfOwnershipMatches's marker lock
    [InlineData(false)] // TextIdentityMatches's Unicode text lock
    public async Task NativeLockSite_CancellationAtLockReturn_UnlocksExactlyOnce(bool inspectMarker)
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        long owned = await service.SetTextAsync("owned password");
        byte[] unicodeData = native.Data[13];
        int textByteLength = Encoding.Unicode.GetByteCount("owned password\0");
        byte[] textIdentity = unicodeData.Skip(textByteLength).Take(14).ToArray();
        native.Unlocks.Clear();
        using var cancellation = new CancellationTokenSource();
        native.GlobalLockCallback = cancellation.Cancel;
        string methodName = inspectMarker ? "ClearIfOwnershipMatches" : "TextIdentityMatches";
        Type[] parameterTypes = inspectMarker
            ? [typeof(long), typeof(uint), typeof(byte[]), typeof(int), typeof(CancellationToken)]
            : [typeof(byte[]), typeof(int), typeof(CancellationToken)];
        MethodInfo method = typeof(ClipboardService).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            parameterTypes,
            modifiers: null)
            ?? throw new InvalidOperationException($"The native method {methodName} could not be found.");
        object?[] arguments = inspectMarker
            ? [owned, native.Sequence, textIdentity, textByteLength, cancellation.Token]
            : [textIdentity, textByteLength, cancellation.Token];
        IntPtr expectedHandle = native.GetClipboardData(
            inspectMarker ? native.Id("NewLapsGui.ClipboardOwner") : 13u);
        Assert.NotEqual(IntPtr.Zero, expectedHandle);
        Assert.Equal(
            inspectMarker ? sizeof(long) : (ulong)(textByteLength + textIdentity.Length + sizeof(char)),
            native.GlobalSize(expectedHandle).ToUInt64());
        int lockCountBefore = native.GlobalLockCount;

        TargetInvocationException invocation = Assert.Throws<TargetInvocationException>(() =>
            method.Invoke(service, arguments));

        Assert.IsType<OperationCanceledException>(invocation.InnerException);
        Assert.Equal(lockCountBefore + 1, native.GlobalLockCount);
        Assert.Equal(expectedHandle, Assert.Single(native.Unlocks));
        Assert.Equal(inspectMarker ? 2 : 1, native.CloseCount);
    }

    [Fact]
    public async Task SetTextIfSequenceMatchesAsync_SequenceChangedBeforeOpen_PreservesExternalContent()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        await service.SetTextAsync("original test value");
        uint expectedSequence = native.Sequence;
        native.ReplaceTextWithoutEmpty("external winner");
        int emptyCount = native.EmptyCount;
        int writeCount = native.Writes.Count;
        int closeCount = native.CloseCount;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetTextIfSequenceMatchesAsync("must not overwrite", expectedSequence));

        Assert.Equal(
            "external winner",
            Encoding.Unicode.GetString(native.Data[13]).TrimEnd('\0'));
        Assert.Equal(emptyCount, native.EmptyCount);
        Assert.Equal(writeCount, native.Writes.Count);
        Assert.Equal(closeCount + 1, native.CloseCount); // guard failure still releases the exclusive open
    }

    [Fact]
    public async Task SetTextAsync_FreshUnicodeReadHandles_ClearsTheOwnedAllocation()
    {
        using var native = new FakeClipboardNative();
        native.ReturnFreshUnicodeHandleOnGet = true;
        var service = new ClipboardService(native);

        long owned = await service.SetTextAsync("unit-test-value");

        Assert.True(await service.ClearIfOwnershipMatchesAsync(owned));
        Assert.Empty(native.Data);
    }

    [Fact]
    public async Task SetTextAsync_ExternalUnicodeReplacement_DoesNotExposePasswordInAnsiOrOemFormats()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        await service.SetTextAsync("unit-test-value");

        native.ReplaceTextWithoutEmpty("external replacement");

        Assert.Equal("external replacement", Encoding.Unicode.GetString(native.Data[13]).TrimEnd('\0'));
        Assert.Equal(new byte[] { 0 }, native.Data[1]);
        Assert.Equal(new byte[] { 0 }, native.Data[7]);
    }

    [Fact]
    public async Task SetTextAsync_RecordsSequenceAfterWindowsTextFormatSynthesis()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        native.SynthesizeTextFormatsOnClose = true;

        long token = await service.SetTextAsync("unit-test-value");
        uint recordedSequence = native.Sequence;

        Assert.NotEqual(0u, recordedSequence);
        Assert.True(await service.ClearIfOwnershipMatchesAsync(token));
        Assert.Empty(native.Data);
    }

    [Fact]
    public async Task SetTextAsync_RequiredExclusionRegistrationFails_DoesNotOpenOrWriteClipboard()
    {
        using var native = new FakeClipboardNative();
        native.RegistrationFailures.Add("CanUploadToCloudClipboard");
        var service = new ClipboardService(native);

        ClipboardSecurityException ex = await Assert.ThrowsAsync<ClipboardSecurityException>(
            () => service.SetTextAsync("unit-test-value"));

        Assert.Contains("privacy", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, native.OpenCount);
        Assert.Equal(0, native.EmptyCount);
        Assert.Empty(native.Writes);
        Assert.DoesNotContain("unit-test-value", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetTextAsync_RequiredExclusionWriteFails_RollsBackWithoutEverWritingPassword()
    {
        using var native = new FakeClipboardNative();
        uint historyFormat = native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
        var service = new ClipboardService(native);
        native.FailSetFormats.Add(historyFormat);

        ClipboardSecurityException ex = await Assert.ThrowsAsync<ClipboardSecurityException>(
            () => service.SetTextAsync("unit-test-value"));

        Assert.DoesNotContain(13u, native.Writes);
        Assert.Empty(native.Data);
        Assert.Equal(2, native.EmptyCount); // initial clear + verified rollback
        Assert.Equal(1, native.CloseCount);
        Assert.DoesNotContain("unit-test-value", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetTextAsync_MarkerFailureWithSuccessfulRollback_NeverLeavesUnmarkedText()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        native.FailSetFormats.Add(native.Id("NewLapsGui.ClipboardOwner"));

        await Assert.ThrowsAsync<ClipboardUnavailableException>(
            () => service.SetTextAsync("unit-test-value"));

        Assert.Empty(native.Data);
        Assert.Equal(6, native.EmptyCount); // each of three attempts clears and rolls back
        Assert.Equal(3, native.Writes.Count(format => format == 13));
    }

    [Fact]
    public async Task SetTextAsync_RollbackEmptyFailsAfterTextWrite_ThrowsSpecificPasswordMayRemainFailure()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        native.FailSetFormats.Add(native.Id("NewLapsGui.ClipboardOwner"));
        native.EmptyResults.Enqueue(true);
        native.EmptyResults.Enqueue(false); // rollback after the text write

        ClipboardCleanupException ex = await Assert.ThrowsAsync<ClipboardCleanupException>(
            () => service.SetTextAsync("unit-test-value"));

        Assert.Contains("may remain", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unit-test-value", ex.Message, StringComparison.Ordinal);
        Assert.True(native.Data.ContainsKey(13)); // the fake faithfully models the unverified cleanup
        Assert.False(native.Data.ContainsKey(native.Id("NewLapsGui.ClipboardOwner")));
        Assert.Equal(1, native.OpenCount); // terminal security failure: no blind retry
    }

    [Fact]
    public async Task SetTextAsync_EmptyClipboardBlocksPastDeadline_TimesOutWithoutWritingPassword()
    {
        using var native = new FakeClipboardNative();
        using var release = new ManualResetEventSlim(false);
        native.EmptyClipboardGate = release;
        native.BlockNextEmptyClipboard = true;
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("timed-out password");
        try
        {
            Assert.True(native.EmptyClipboardEntered.Wait(TimeSpan.FromSeconds(5)), "The fake did not reach EmptyClipboard.");
            Task firstCompleted = await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(firstCompleted == write, "SetTextAsync did not honor the per-attempt deadline.");

            ClipboardUnavailableException ex = await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
            Assert.IsType<TimeoutException>(ex.InnerException);
            Assert.Equal(1, native.OpenCount); // an uncertain timed-out write must not be retried
            Assert.DoesNotContain(13u, native.Writes);
        }
        finally
        {
            release.Set();
            try
            {
                await write;
            }
            catch (ClipboardUnavailableException)
            {
                // The public call already reported the timeout; the late STA result is observed above.
            }

            Assert.True(native.ClipboardClosed.Wait(TimeSpan.FromSeconds(5)), "The late native operation did not close.");
        }

        Assert.Empty(native.Data);
        Assert.DoesNotContain(13u, native.Writes);
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_EmptyClipboardBlocksPastDeadline_TimesOutWithoutRetrying()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        long owned = await service.SetTextAsync("owned password");
        using var release = new ManualResetEventSlim(false);
        native.EmptyClipboardEntered.Reset();
        native.ClipboardClosed.Reset();
        native.EmptyClipboardGate = release;
        native.BlockNextEmptyClipboard = true;
        int openCountBeforeClear = native.OpenCount;

        Task<bool> clear = service.ClearIfOwnershipMatchesAsync(owned);
        try
        {
            Assert.True(native.EmptyClipboardEntered.Wait(TimeSpan.FromSeconds(5)), "The fake did not reach EmptyClipboard.");
            Task firstCompleted = await Task.WhenAny(clear, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(firstCompleted == clear, "ClearIfOwnershipMatchesAsync did not honor the per-attempt deadline.");

            ClipboardUnavailableException ex = await Assert.ThrowsAsync<ClipboardUnavailableException>(() => clear);
            Assert.IsType<TimeoutException>(ex.InnerException);
            Assert.Equal(openCountBeforeClear + 1, native.OpenCount);
        }
        finally
        {
            release.Set();
            try
            {
                await clear;
            }
            catch (ClipboardUnavailableException)
            {
                // The public call already reported the timeout; the late STA result is observed above.
            }

            Assert.True(native.ClipboardClosed.Wait(TimeSpan.FromSeconds(5)), "The late native operation did not close.");
        }

        Assert.Empty(native.Data);
    }

    [Fact]
    public async Task QuiesceAsync_BlockedLateCommit_WaitsForLateWriteAndOwnershipCleanup()
    {
        using var native = new FakeClipboardNative();
        using var release = new ManualResetEventSlim(false);
        native.BlockNextSetClipboardFormat = 13;
        native.SetClipboardDataGate = release;
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("late commit secret");
        Assert.True(native.SetClipboardDataEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        Task quiesce = service.QuiesceAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(quiesce.IsCompleted);
            release.Set();
            await quiesce;
            Assert.Empty(native.Data);
        }
        finally
        {
            release.Set();
            await quiesce;
        }
    }

    [Fact]
    public async Task QuiesceAsync_BlockedLateRollback_WaitsForVerifiedRollback()
    {
        using var native = new FakeClipboardNative();
        using var release = new ManualResetEventSlim(false);
        native.BlockEmptyClipboardNumber = 2; // initial empty, then rollback after the text write
        native.EmptyClipboardGate = release;
        var service = new ClipboardService(native);
        native.FailSetFormats.Add(native.Id("NewLapsGui.ClipboardOwner"));

        Task<long> write = service.SetTextAsync("late rollback secret");
        Assert.True(native.EmptyClipboardEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        Task quiesce = service.QuiesceAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(quiesce.IsCompleted);
            release.Set();
            await quiesce;
            Assert.Empty(native.Data);
            Assert.Equal(1, native.CloseCount);
        }
        finally
        {
            release.Set();
            await quiesce;
        }
    }

    [Fact]
    public async Task QuiesceAsync_BlockedLateCleanup_WaitsUntilOwnershipClearFinishes()
    {
        using var native = new FakeClipboardNative();
        using var releaseClose = new ManualResetEventSlim(false);
        using var releaseClear = new ManualResetEventSlim(false);
        native.BlockNextCloseClipboard = true;
        native.CloseClipboardGate = releaseClose;
        native.BlockEmptyClipboardNumber = 2; // late ownership cleanup after CloseClipboard returns
        native.EmptyClipboardGate = releaseClear;
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("late cleanup secret");
        Assert.True(native.CloseClipboardEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        Task quiesce = service.QuiesceAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(quiesce.IsCompleted);
            releaseClose.Set();
            Assert.True(native.EmptyClipboardEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(quiesce.IsCompleted);
            releaseClear.Set();
            await quiesce;
            Assert.Empty(native.Data);
        }
        finally
        {
            releaseClose.Set();
            releaseClear.Set();
            await quiesce;
        }
    }

    [Fact]
    public async Task QuiesceAsync_LateCancellationAfterExternalReplacement_IsBenignAndPreservesNewContent()
    {
        using var native = new FakeClipboardNative();
        using var releaseClose = new ManualResetEventSlim(false);
        native.BlockNextCloseClipboard = true;
        native.CloseClipboardGate = releaseClose;
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("replaced late secret");
        Assert.True(native.CloseClipboardEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);

        // Another program empties and replaces the clipboard before the late cancellation path can
        // reopen it. The password went with the empty, so there is nothing left to clean up.
        native.AfterNextClose = () => native.ExternalCopy("someone else's text");
        Task quiesce = service.QuiesceAsync(TimeSpan.FromSeconds(5));
        try
        {
            releaseClose.Set();
            await quiesce;
            await service.QuiesceAsync(TimeSpan.FromSeconds(5)); // no sticky cleanup failure

            Assert.Equal(
                "someone else's text\0",
                Encoding.Unicode.GetString(native.Data[13]));
        }
        finally
        {
            releaseClose.Set();
            await quiesce;
        }
    }

    [Fact]
    public async Task QuiesceAsync_LateCleanupFailure_IsSurfacedAsTerminalCleanupFailure()
    {
        using var native = new FakeClipboardNative();
        using var release = new ManualResetEventSlim(false);
        native.BlockNextSetClipboardFormat = 13;
        native.SetClipboardDataGate = release;
        native.EmptyResults.Enqueue(true);
        native.EmptyResults.Enqueue(false); // late ownership cleanup cannot verify the empty clipboard
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("late cleanup failure secret");
        Assert.True(native.SetClipboardDataEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        Task quiesce = service.QuiesceAsync(TimeSpan.FromSeconds(5));
        try
        {
            release.Set();
            await Assert.ThrowsAsync<ClipboardCleanupException>(() => quiesce);
            Assert.True(native.Data.ContainsKey(13));
        }
        finally
        {
            release.Set();
            try
            {
                await quiesce;
            }
            catch (ClipboardCleanupException)
            {
                // Expected terminal state; retained for any later shutdown quiescence call.
            }
        }
    }

    [Fact]
    public async Task QuiesceAsync_LateFailureBetweenSnapshotReads_IsNotLost()
    {
        using var native = new FakeClipboardNative();
        using var releaseLateWrite = new ManualResetEventSlim(false);
        using var snapshotEntered = new ManualResetEventSlim(false);
        using var releaseSnapshot = new ManualResetEventSlim(false);
        native.BlockNextSetClipboardFormat = 13;
        native.SetClipboardDataGate = releaseLateWrite;
        native.EmptyResults.Enqueue(true);
        native.EmptyResults.Enqueue(false); // the late rollback cannot verify that the clipboard is empty
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("late snapshot failure secret");
        Assert.True(native.SetClipboardDataEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        Task quiesce = Task.Run(() => service.QuiesceAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None,
            () =>
            {
                snapshotEntered.Set();
                Assert.True(releaseSnapshot.Wait(TimeSpan.FromSeconds(5)), "The snapshot checkpoint stalled.");
            }));
        try
        {
            Assert.True(snapshotEntered.Wait(TimeSpan.FromSeconds(5)), "Quiesce did not reach the snapshot checkpoint.");
            releaseLateWrite.Set();
            await WaitForNoOutstandingNativeWorkAsync(service);
            releaseSnapshot.Set();

            await Assert.ThrowsAsync<ClipboardCleanupException>(() => quiesce);
            Assert.True(native.Data.ContainsKey(13));
        }
        finally
        {
            releaseLateWrite.Set();
            releaseSnapshot.Set();
            try
            {
                await quiesce;
            }
            catch (ClipboardCleanupException)
            {
                // Expected terminal state; retained for any later shutdown quiescence call.
            }
        }
    }

    [Fact]
    public async Task QuiesceAsync_BoundedTimeout_DoesNotForgetTheOutstandingAttempt()
    {
        using var native = new FakeClipboardNative();
        using var release = new ManualResetEventSlim(false);
        native.BlockNextEmptyClipboard = true;
        native.EmptyClipboardGate = release;
        var service = new ClipboardService(native);

        Task<long> write = service.SetTextAsync("bounded quiesce secret");
        Assert.True(native.EmptyClipboardEntered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => write);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => service.QuiesceAsync(TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            release.Set();
        }

        await service.QuiesceAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(native.Data);
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_NewerSequenceWithMarkerPreserved_DoesNotClear()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        long owned = await service.SetTextAsync("owned password");
        byte[] marker = native.Data[native.Id("NewLapsGui.ClipboardOwner")].ToArray();
        uint ownedSequence = native.Sequence;
        int emptyCount = native.EmptyCount;

        native.ReplaceTextWithoutEmpty("external replacement");

        Assert.NotEqual(ownedSequence, native.Sequence);
        Assert.Equal(marker, native.Data[native.Id("NewLapsGui.ClipboardOwner")]);
        Assert.False(await service.ClearIfOwnershipMatchesAsync(owned));
        Assert.Equal("external replacement", Encoding.Unicode.GetString(native.Data[13]).TrimEnd('\0'));
        Assert.Equal(marker, native.Data[native.Id("NewLapsGui.ClipboardOwner")]);
        Assert.Equal(emptyCount, native.EmptyCount);
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_TextHandleReplacedWithoutSequenceChange_DoesNotClear()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        long owned = await service.SetTextAsync("owned password");
        byte[] marker = native.Data[native.Id("NewLapsGui.ClipboardOwner")].ToArray();
        IntPtr ownedText = native.GetClipboardData(13);
        uint ownedSequence = native.Sequence;
        int emptyCount = native.EmptyCount;

        native.ReplaceTextWithoutEmpty("owned password", advanceSequence: false);
        IntPtr replacementText = native.GetClipboardData(13);

        Assert.NotEqual(ownedText, replacementText);
        Assert.Equal(ownedSequence, native.Sequence);
        Assert.False(await service.ClearIfOwnershipMatchesAsync(owned));
        Assert.Equal("owned password", Encoding.Unicode.GetString(native.Data[13]).TrimEnd('\0'));
        Assert.Equal(marker, native.Data[native.Id("NewLapsGui.ClipboardOwner")]);
        Assert.Equal(emptyCount, native.EmptyCount);
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_SameServiceRecopy_PreservesNewerTokenAndSequence()
    {
        using var native = new FakeClipboardNative();
        var service = new ClipboardService(native);
        long first = await service.SetTextAsync("same text");
        long second = await service.SetTextAsync("same text");

        Assert.NotEqual(first, second);
        Assert.False(await service.ClearIfOwnershipMatchesAsync(first));
        Assert.True(native.Data.ContainsKey(13));
        Assert.True(await service.ClearIfOwnershipMatchesAsync(second));
        Assert.Empty(native.Data);
    }

    [Fact]
    public void CanRestore_MatchingSequence_AllowsRestoration()
    {
        Assert.True(ClipboardServiceIntegrationTests.ClipboardTestSession.CanRestore(100, 100));
    }

    [Fact]
    public void CanRestore_ChangedSequence_PreventsRestoration()
    {
        Assert.False(ClipboardServiceIntegrationTests.ClipboardTestSession.CanRestore(100, 101));
    }

    private static async Task WaitForNoOutstandingNativeWorkAsync(ClipboardService service)
    {
        FieldInfo field = typeof(ClipboardService).GetField(
            "_outstandingNativeWork",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The native work registry could not be found.");
        var outstanding = Assert.IsType<ConcurrentDictionary<long, Task>>(field.GetValue(service));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (outstanding.Count != 0)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class FakeClipboardNative : ClipboardService.IClipboardNative, IDisposable
    {
        private const uint CfUnicodeText = 13;
        private readonly Dictionary<string, uint> _ids = new();
        private readonly Dictionary<IntPtr, int> _allocations = new();

        public List<string> RegisteredFormats { get; } = new();
        public List<uint> Writes { get; } = new();
        public List<bool> WriteWhileOpen { get; } = new();
        public List<IntPtr> Unlocks { get; } = new();
        public Action? GlobalLockCallback { get; set; }
        public int GlobalLockCount { get; private set; }
        public Dictionary<uint, byte[]> Data { get; } = new();
        public HashSet<string> RegistrationFailures { get; } = new();
        public HashSet<uint> FailSetFormats { get; } = new();
        public Queue<bool> EmptyResults { get; } = new();
        public bool SynthesizeTextFormatsOnClose { get; set; }
        public bool ReturnFreshUnicodeHandleOnGet { get; set; }
        public bool BlockNextEmptyClipboard { get; set; }
        public int? BlockEmptyClipboardNumber { get; set; }
        public ManualResetEventSlim? EmptyClipboardGate { get; set; }
        public ManualResetEventSlim EmptyClipboardEntered { get; } = new(false);
        public uint? BlockNextSetClipboardFormat { get; set; }
        public ManualResetEventSlim? SetClipboardDataGate { get; set; }
        public ManualResetEventSlim SetClipboardDataEntered { get; } = new(false);
        public bool BlockNextCloseClipboard { get; set; }
        public ManualResetEventSlim? CloseClipboardGate { get; set; }
        public ManualResetEventSlim CloseClipboardEntered { get; } = new(false);
        public ManualResetEventSlim ClipboardClosed { get; } = new(false);
        public uint Sequence { get; private set; } = 100;
        public int OpenCount { get; private set; }
        public int EmptyCount { get; private set; }
        public int CloseCount { get; private set; }
        public int LastError { get; set; } = 5;
        private bool IsOpen { get; set; }

        public uint Id(string name) => _ids[name];

        public uint RegisterClipboardFormat(string format)
        {
            RegisteredFormats.Add(format);
            if (RegistrationFailures.Contains(format))
            {
                return 0;
            }

            if (_ids.TryGetValue(format, out uint existing))
            {
                return existing;
            }

            uint id = 0xC000u + (uint)_ids.Count;
            _ids.Add(format, id);
            return id;
        }

        public bool OpenClipboard(IntPtr owner)
        {
            if (IsOpen)
            {
                return false;
            }

            IsOpen = true;
            OpenCount++;
            return true;
        }

        public bool CloseClipboard()
        {
            if (BlockNextCloseClipboard)
            {
                BlockNextCloseClipboard = false;
                CloseClipboardEntered.Set();
                CloseClipboardGate?.Wait();
            }

            if (IsOpen && SynthesizeTextFormatsOnClose && Data.ContainsKey(CfUnicodeText))
            {
                Synthesize(16, new byte[sizeof(uint)]);
                Synthesize(1, Data[CfUnicodeText]);
                Synthesize(7, Data[CfUnicodeText]);
            }

            IsOpen = false;
            CloseCount++;
            ClipboardClosed.Set();
            Action? afterClose = AfterNextClose;
            AfterNextClose = null;
            afterClose?.Invoke();
            return true;
        }

        /// <summary>Runs once, right after the next CloseClipboard releases the clipboard.</summary>
        public Action? AfterNextClose { get; set; }

        /// <summary>Models another program replacing the clipboard (EmptyClipboard + new text).</summary>
        public void ExternalCopy(string text)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new InvalidOperationException("Fake clipboard is already open.");
            }

            try
            {
                EmptyClipboard();
                byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                IntPtr memory = GlobalAlloc(0x0002, new UIntPtr((uint)bytes.Length));
                Marshal.Copy(bytes, 0, memory, bytes.Length);
                SetClipboardData(CfUnicodeText, memory);
            }
            finally
            {
                CloseClipboard();
            }
        }

        private void Synthesize(uint format, byte[] bytes)
        {
            if (Data.ContainsKey(format))
            {
                return;
            }

            IntPtr memory = GlobalAlloc(0x0002, new UIntPtr((uint)bytes.Length));
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Data[format] = bytes.ToArray();
            DataHandles[format] = memory;
            Sequence++;
        }

        public bool EmptyClipboard()
        {
            if (!IsOpen)
            {
                return false;
            }

            EmptyCount++;
            if (BlockNextEmptyClipboard || BlockEmptyClipboardNumber == EmptyCount)
            {
                BlockNextEmptyClipboard = false;
                EmptyClipboardEntered.Set();
                EmptyClipboardGate?.Wait();
            }

            if (EmptyResults.Count > 0 && !EmptyResults.Dequeue())
            {
                return false;
            }

            foreach (uint format in Data.Keys.ToList())
            {
                GlobalFree(DataHandles[format]);
            }

            Data.Clear();
            DataHandles.Clear();
            Sequence++;
            return true;
        }

        private Dictionary<uint, IntPtr> DataHandles { get; } = new();

        public IntPtr SetClipboardData(uint format, IntPtr memory)
        {
            if (BlockNextSetClipboardFormat == format)
            {
                BlockNextSetClipboardFormat = null;
                SetClipboardDataEntered.Set();
                SetClipboardDataGate?.Wait();
            }

            Writes.Add(format);
            WriteWhileOpen.Add(IsOpen);
            if (FailSetFormats.Contains(format))
            {
                return IntPtr.Zero;
            }

            byte[] bytes = ReadAllocation(memory);
            if (DataHandles.TryGetValue(format, out IntPtr previous))
            {
                GlobalFree(previous);
            }

            Data[format] = bytes;
            DataHandles[format] = memory;
            Sequence++;
            return memory;
        }

        public IntPtr GetClipboardData(uint format)
        {
            if (!DataHandles.TryGetValue(format, out IntPtr memory))
            {
                return IntPtr.Zero;
            }

            if (format == CfUnicodeText && ReturnFreshUnicodeHandleOnGet)
            {
                byte[] bytes = Data[format];
                IntPtr copy = GlobalAlloc(0x0002, new UIntPtr((uint)bytes.Length));
                Marshal.Copy(bytes, 0, copy, bytes.Length);
                return copy;
            }

            return memory;
        }

        public uint GetClipboardSequenceNumber() => Sequence;

        public IntPtr GlobalAlloc(uint flags, UIntPtr bytes)
        {
            IntPtr memory = Marshal.AllocHGlobal(checked((int)bytes.ToUInt32()));
            _allocations.Add(memory, (int)bytes.ToUInt32());
            return memory;
        }

        public UIntPtr GlobalSize(IntPtr memory)
            => _allocations.TryGetValue(memory, out int size) ? new UIntPtr((uint)size) : UIntPtr.Zero;

        public IntPtr GlobalLock(IntPtr memory)
        {
            GlobalLockCount++;
            GlobalLockCallback?.Invoke();
            return memory;
        }

        public bool GlobalUnlock(IntPtr memory)
        {
            Unlocks.Add(memory);
            return true;
        }

        public IntPtr GlobalFree(IntPtr memory)
        {
            if (_allocations.Remove(memory))
            {
                Marshal.FreeHGlobal(memory);
            }

            return IntPtr.Zero;
        }

        public int GetLastWin32Error() => LastError;

        public void ReplaceTextWithoutEmpty(string text, bool advanceSequence = true)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new InvalidOperationException("Fake clipboard is already open.");
            }

            try
            {
                byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                IntPtr memory = GlobalAlloc(0x0002, new UIntPtr((uint)bytes.Length));
                Marshal.Copy(bytes, 0, memory, bytes.Length);
                if (advanceSequence)
                {
                    if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                    {
                        GlobalFree(memory);
                        throw new InvalidOperationException("Fake replacement failed.");
                    }

                    return;
                }

                if (DataHandles.TryGetValue(CfUnicodeText, out IntPtr previous))
                {
                    GlobalFree(previous);
                }

                Data[CfUnicodeText] = bytes;
                DataHandles[CfUnicodeText] = memory;
            }
            finally
            {
                CloseClipboard();
            }
        }

        private byte[] ReadAllocation(IntPtr memory)
        {
            byte[] bytes = new byte[_allocations[memory]];
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            return bytes;
        }

        public void Dispose()
        {
            foreach (IntPtr memory in _allocations.Keys.ToList())
            {
                GlobalFree(memory);
            }

            EmptyClipboardEntered.Dispose();
            SetClipboardDataEntered.Dispose();
            CloseClipboardEntered.Dispose();
            ClipboardClosed.Dispose();
        }
    }
}

/// <summary>
/// Exercises <see cref="ClipboardService"/> against the real Windows clipboard while another
/// thread holds it open, plus the ownership-marker contract. Tagged <c>Integration</c>
/// because it temporarily overwrites the machine's clipboard. Original text and WPF metadata are
/// restored with privacy exclusions retained only while the expected clipboard sequence is unchanged;
/// locked, unsupported, or newer external content is left untouched.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClipboardServiceIntegrationTests
{
    [Fact]
    public async Task SetTextAsync_ClipboardHeldPastTheFirstAttempt_SucceedsOnALaterAttempt()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            // Native OpenClipboard fails immediately while locked; the bounded retry policy
            // tries again after 300 ms, so a 500 ms lock survives the first attempt only.
            using ClipboardHolder holder = ClipboardHolder.HoldFor(TimeSpan.FromMilliseconds(500));
            Assert.True(holder.Opened, $"ClipboardHolder failed to open clipboard: {holder.OpenError}");

            long token = await session.SetTextAsync("integration-test-value");

            Assert.NotEqual(0, token);
            await AssertClipboardTextAsync("integration-test-value");
            Assert.Equal(new byte[] { 0 }, await ReadFormatBytesAsync(CfText));
            Assert.Equal(new byte[] { 0 }, await ReadFormatBytesAsync(CfOemText));
            Assert.True(await session.ClearAsync(token));
            await AssertClipboardEmptyAsync();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetTextAsync_ClipboardHeldLongerThanTheRetryWindow_ThrowsClipboardUnavailable()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            using ClipboardHolder holder = ClipboardHolder.HoldFor(TimeSpan.FromSeconds(2));
            Assert.True(holder.Opened, $"ClipboardHolder failed to open clipboard: {holder.OpenError}");

            await Assert.ThrowsAsync<ClipboardUnavailableException>(
                () => session.SetTextAsync("integration-test-value"));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_NewerText_PreservesTheNewerClipboardContent()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            long owned = await session.SetTextAsync("owned password");
            long newer = await session.SetTextAsync("content copied by the user");

            Assert.NotEqual(owned, newer);
            Assert.False(await session.ClearAsync(owned));
            await AssertClipboardTextAsync("content copied by the user");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_SameTextRecopy_PreservesTheNewerWrite()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            long first = await session.SetTextAsync("same text");
            long recopy = await session.SetTextAsync("same text");

            Assert.NotEqual(first, recopy);
            Assert.False(await session.ClearAsync(first));
            await AssertClipboardTextAsync("same text");
            Assert.True(await session.ClearAsync(recopy));
            await AssertClipboardEmptyAsync();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_ExternalSetDataPreservesMarkerButChangesSequence_DoesNotClear()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }

        try
        {
            long owned = await session.SetTextAsync("owned password");
            Assert.True(await session.ReplaceTextExternallyAsync("external replacement"));
            Assert.True(await HasFormatAsync(OwnerFormatName));

            Assert.False(await session.ClearAsync(owned));
            await AssertClipboardTextAsync("external replacement");
            Assert.True(await HasFormatAsync(OwnerFormatName));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_ClipboardLocked_RetriesAndClearsTheOwnedToken()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            long owned = await session.SetTextAsync("owned password");
            using ClipboardHolder holder = ClipboardHolder.HoldFor(TimeSpan.FromMilliseconds(500));

            Assert.True(holder.Opened, $"ClipboardHolder failed to open clipboard: {holder.OpenError}");
            Assert.True(await session.ClearAsync(owned));
            holder.Dispose(); // the retry succeeds after the holder releases the clipboard
            await AssertClipboardEmptyAsync();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearIfOwnershipMatchesAsync_ClipboardLockedPastRetryWindow_ThrowsAndPreservesText()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return; // Unsafe to proceed: a locked clipboard or non-text content must remain untouched.
        }
        try
        {
            long owned = await session.SetTextAsync("owned password");
            using ClipboardHolder holder = ClipboardHolder.HoldFor(TimeSpan.FromSeconds(2));
            Assert.True(holder.Opened, $"ClipboardHolder failed to open clipboard: {holder.OpenError}");

            await Assert.ThrowsAsync<ClipboardUnavailableException>(
                () => session.ClearAsync(owned));
            holder.Dispose(); // release the native lock before reading the preserved text
            await AssertClipboardTextAsync("owned password");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClipboardTestSession_ChangedSequenceBeforeWrite_PreservesExternalContent()
    {
        var service = new ClipboardService();
        ClipboardTestSession? session = await ClipboardTestSession.TryCreateAsync(service);
        if (session is null)
        {
            return;
        }

        try
        {
            long owned = await session.SetTextAsync("test-owned value");
            Assert.True(await ReplaceClipboardExternallyAsync("external winner"));

            Assert.False(await session.ReplaceTextExternallyAsync("must not overwrite"));
            Assert.False(await session.ClearAsync(owned));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.SetTextAsync("must not overwrite"));
            await AssertClipboardTextAsync("external winner");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static async Task<bool> ReplaceClipboardExternallyAsync(string text)
        => await OnStaThreadAsync(() =>
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            IntPtr memory = IntPtr.Zero;
            try
            {
                if (!EmptyClipboard())
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                memory = GlobalAlloc(GmemMoveable, new UIntPtr((uint)bytes.Length));
                if (memory == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                IntPtr locked = GlobalLock(memory);
                if (locked == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                try
                {
                    Marshal.Copy(bytes, 0, locked, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(memory);
                }

                if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                memory = IntPtr.Zero;
                return true;
            }
            finally
            {
                if (memory != IntPtr.Zero)
                {
                    GlobalFree(memory);
                }

                CloseClipboard();
            }
        });

    internal sealed class ClipboardTestSession
    {
        private readonly ClipboardService _service;
        private readonly ClipboardSnapshot _original;
        private uint _expectedSequence;
        private long? _ownedToken;
        private bool _restoreAllowed = true;

        private ClipboardTestSession(ClipboardService service, ClipboardSnapshot original)
        {
            _service = service;
            _original = original;
            _expectedSequence = original.Sequence;
        }

        public static async Task<ClipboardTestSession?> TryCreateAsync(ClipboardService service)
        {
            ClipboardSnapshot? original = await TrySnapshotAsync();
            return original is null ? null : new ClipboardTestSession(service, original);
        }

        public async Task<long> SetTextAsync(string text)
        {
            // The service checks this expected sequence after OpenClipboard and before EmptyClipboard.
            (long token, uint sequence) = await _service.SetTextIfSequenceMatchesAsync(text, _expectedSequence);
            _ownedToken = token;
            _expectedSequence = sequence;
            return token;
        }

        public async Task<bool> ClearAsync(long token)
        {
            // ClearIfOwnershipMatches performs its own sequence check under the exclusive open.
            bool cleared = await _service.ClearIfOwnershipMatchesAsync(token);
            if (!cleared)
            {
                if (_ownedToken == token)
                {
                    // The current test token no longer matches. Even a same-sequence replacement is
                    // external content now, so restoration must not overwrite it.
                    _ownedToken = null;
                    _restoreAllowed = false;
                }

                return false;
            }

            if (_ownedToken == token)
            {
                _ownedToken = null;
            }

            uint? emptySequence = await ReadSequenceIfEmptyAsync();
            if (emptySequence is null)
            {
                // Another app copied content between the clear and this observation. It is newer
                // than the test snapshot and must win, so do not adopt its sequence for restoration.
                _restoreAllowed = false;
                return true;
            }

            _expectedSequence = emptySequence.Value;
            return true;
        }

        public async Task<bool> ReplaceTextExternallyAsync(string text)
        {
            uint expectedSequence = _expectedSequence;
            uint sequence = 0;
            bool replaced = await OnStaThreadAsync(() =>
            {
                if (!OpenClipboard(IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                IntPtr memory = IntPtr.Zero;
                try
                {
                    // Guard the replacement under the same exclusive open that performs SetClipboardData.
                    if (!CanRestore(expectedSequence, GetClipboardSequenceNumber()))
                    {
                        _restoreAllowed = false;
                        return false;
                    }

                    byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                    memory = GlobalAlloc(GmemMoveable, new UIntPtr((uint)bytes.Length));
                    if (memory == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }

                    IntPtr locked = GlobalLock(memory);
                    if (locked == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }

                    try
                    {
                        Marshal.Copy(bytes, 0, locked, bytes.Length);
                    }
                    finally
                    {
                        GlobalUnlock(memory);
                    }

                    if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }

                    memory = IntPtr.Zero; // ownership transferred to Windows
                    sequence = GetClipboardSequenceNumber();
                    return true;
                }
                finally
                {
                    if (memory != IntPtr.Zero)
                    {
                        GlobalFree(memory);
                    }

                    CloseClipboard();
                }
            });

            if (!replaced)
            {
                return false;
            }

            // This replacement is deliberately test-owned. Track it like the other test writes so
            // cleanup can restore the snapshot; a later untracked copy still fails the sequence guard.
            _ownedToken = null;
            _expectedSequence = sequence;
            _restoreAllowed = true;
            return true;
        }

        public async Task DisposeAsync()
        {
            if (_ownedToken is long token)
            {
                try
                {
                    await ClearAsync(token);
                }
                catch (ClipboardUnavailableException)
                {
                    // A lock may have prevented token cleanup. The guarded restore below can still
                    // run if the sequence is unchanged; a newer sequence is always left untouched.
                }
            }

            if (!_restoreAllowed)
            {
                return;
            }

            uint currentSequence = await ReadClipboardSequenceAsync();
            if (!CanRestore(_expectedSequence, currentSequence)
                || _expectedSequence == _original.Sequence)
            {
                return;
            }

            await RestoreAsync(_original, _expectedSequence);
        }

        internal static bool CanRestore(uint expectedSequence, uint currentSequence)
            => expectedSequence == currentSequence;
    }

    private const string OwnerFormatName = "NewLapsGui.ClipboardOwner";
    private const string ExcludeMonitorFormatName = "ExcludeClipboardContentFromMonitorProcessing";
    private const string ClipboardHistoryFormatName = "CanIncludeInClipboardHistory";
    private const string CloudClipboardFormatName = "CanUploadToCloudClipboard";
    private const uint CfText = 1;
    private const uint CfOemText = 7;
    private const uint CfUnicodeText = 13;
    private const uint CfLocale = 16;
    private const uint GmemMoveable = 0x0002;

    private static Task<string?> ReadTextAsync()
        => OnStaThreadAsync(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);

    private static Task<uint> ReadClipboardSequenceAsync()
        => OnStaThreadAsync(GetClipboardSequenceNumber);

    private static Task<uint?> ReadSequenceIfEmptyAsync()
        => ClipboardService.RetryAsync(
            () => OnStaThreadAsync(ReadSequenceIfEmpty),
            maxAttempts: 3,
            pause: () => Task.Delay(TimeSpan.FromMilliseconds(100)));

    private static uint? ReadSequenceIfEmpty()
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            SetLastError(0);
            if (EnumClipboardFormats(0) != 0)
            {
                return null;
            }

            if (Marshal.GetLastWin32Error() != 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return GetClipboardSequenceNumber();
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static async Task AssertClipboardTextAsync(string expected)
    {
        string? actual = await ReadTextAsync();
        Assert.True(actual == expected, "Clipboard text did not match the expected test value.");
    }

    private static async Task AssertClipboardEmptyAsync()
    {
        string? actual = await ReadTextAsync();
        Assert.True(actual is null, "Clipboard text remained after the owned token was cleared.");
    }

    private static async Task<ClipboardSnapshot?> TrySnapshotAsync()
    {
        try
        {
            return await OnStaThreadAsync(Snapshot);
        }
        catch (ExternalException)
        {
            return null;
        }
    }

    private static ClipboardSnapshot? Snapshot()
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            return null;
        }

        try
        {
            var formats = new List<ClipboardFormat>();
            uint format = 0;
            while (true)
            {
                SetLastError(0);
                format = EnumClipboardFormats(format);
                if (format == 0)
                {
                    if (Marshal.GetLastWin32Error() != 0)
                    {
                        return null; // incomplete enumeration: never modify an uncertain snapshot
                    }

                    break;
                }

                if (format is not (CfText or CfOemText or CfUnicodeText or CfLocale)
                    && !IsWpfTextMetadataFormat(format)
                    && !IsPrivacyFormat(format))
                {
                    return null; // images, files, rich text, and arbitrary private data stay untouched
                }

                IntPtr handle = GetClipboardData(format);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                UIntPtr size = GlobalSize(handle);
                if (size == UIntPtr.Zero || size.ToUInt64() > int.MaxValue)
                {
                    return null;
                }

                IntPtr locked = GlobalLock(handle);
                if (locked == IntPtr.Zero)
                {
                    return null;
                }

                byte[] bytes;
                try
                {
                    bytes = new byte[(int)size.ToUInt32()];
                    Marshal.Copy(locked, bytes, 0, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(handle);
                }

                formats.Add(new ClipboardFormat(format, bytes));
            }

            return new ClipboardSnapshot(formats, GetClipboardSequenceNumber());
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool IsWpfTextMetadataFormat(uint format)
    {
        string name = GetFormatName(format);
        return name == "DataObject" || name == "Ole Private Data";
    }

    private static bool IsPrivacyFormat(uint format)
    {
        string name = GetFormatName(format);
        return name == ExcludeMonitorFormatName
            || name == ClipboardHistoryFormatName
            || name == CloudClipboardFormatName;
    }

    private static string GetFormatName(uint format)
    {
        var name = new StringBuilder(256);
        int length = GetClipboardFormatName(format, name, name.Capacity);
        return length > 0 ? name.ToString() : string.Empty;
    }

    private static async Task RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence)
    {
        Exception? failure = null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                bool restored = await OnStaThreadAsync(() => Restore(snapshot, expectedSequence));
                if (!restored && failure is not null)
                {
                    // A previous attempt may have changed the sequence before failing. Do not let
                    // the guard turn that partial restore into an apparent success.
                    throw new ClipboardUnavailableException(failure);
                }

                return;
            }
            catch (ExternalException ex)
            {
                failure ??= ex;
                if (attempt >= 3)
                {
                    throw new ClipboardUnavailableException(failure);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
        }
    }

    private static bool Restore(ClipboardSnapshot snapshot, uint expectedSequence)
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            // Check under the same exclusive open that protects EmptyClipboard, so a copy between
            // the session's final check and this attempt cannot be overwritten.
            if (!ClipboardTestSession.CanRestore(expectedSequence, GetClipboardSequenceNumber()))
            {
                return false;
            }

            if (!EmptyClipboard())
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var restoredIds = snapshot.Formats.Select(format => format.Id).ToHashSet();
            foreach (string name in new[] { ExcludeMonitorFormatName, ClipboardHistoryFormatName, CloudClipboardFormatName })
            {
                uint id = RegisterClipboardFormat(name);
                if (id != 0 && !restoredIds.Contains(id))
                {
                    SetRestoredFormat(id, new byte[sizeof(uint)]);
                }
            }

            foreach (ClipboardFormat format in snapshot.Formats)
            {
                SetRestoredFormat(format.Id, format.Data);
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }

        void SetRestoredFormat(uint format, byte[] data)
        {
            IntPtr memory = GlobalAlloc(GmemMoveable, new UIntPtr((uint)data.Length));
            if (memory == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            IntPtr locked = GlobalLock(memory);
            if (locked == IntPtr.Zero)
            {
                GlobalFree(memory);
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                Marshal.Copy(data, 0, locked, data.Length);
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (SetClipboardData(format, memory) == IntPtr.Zero)
            {
                GlobalFree(memory);
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }

    private static Task<bool> HasFormatAsync(string name)
        => OnStaThreadAsync(() => IsClipboardFormatAvailable(RegisterClipboardFormat(name)));

    private static Task<byte[]> ReadFormatBytesAsync(uint format)
        => OnStaThreadAsync(() =>
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                IntPtr handle = GetClipboardData(format);
                if (handle == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                UIntPtr size = GlobalSize(handle);
                if (size == UIntPtr.Zero || size.ToUInt64() > int.MaxValue)
                {
                    throw new InvalidOperationException("Unexpected clipboard format size.");
                }

                IntPtr locked = GlobalLock(handle);
                if (locked == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                var bytes = new byte[(int)size.ToUInt32()];
                try
                {
                    Marshal.Copy(locked, bytes, 0, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(handle);
                }

                return bytes;
            }
            finally
            {
                CloseClipboard();
            }
        });

    private sealed record ClipboardFormat(uint Id, byte[] Data);
    private sealed record ClipboardSnapshot(IReadOnlyList<ClipboardFormat> Formats, uint Sequence);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);


    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, StringBuilder name, int maxLength);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll")]
    private static extern void SetLastError(uint error);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);

    private static Task<T> OnStaThreadAsync<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(operation());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Clipboard test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <summary>Holds the system clipboard open from a background thread, like another program does.</summary>
    private sealed class ClipboardHolder : IDisposable
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly Thread _thread;

        public bool Opened { get; private set; }
        public int OpenError { get; private set; }

        private ClipboardHolder(TimeSpan duration)
        {
            var opened = new ManualResetEventSlim(false);
            _thread = new Thread(() =>
            {
                Opened = OpenClipboard(GetDesktopWindow());
                OpenError = Marshal.GetLastWin32Error();
                opened.Set();
                if (Opened)
                {
                    _release.Wait(duration);
                    CloseClipboard();
                }
            })
            {
                IsBackground = true,
                Name = "Clipboard lock test",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            opened.Wait();
        }

        public static ClipboardHolder HoldFor(TimeSpan duration) => new(duration);

        public void Dispose()
        {
            _release.Set();
            _thread.Join();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();
    }
}
