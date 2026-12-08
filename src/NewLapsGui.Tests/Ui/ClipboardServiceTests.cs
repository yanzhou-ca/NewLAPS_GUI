using System.ComponentModel;
using NewLapsGui.App.Services;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class ClipboardServiceTests
{
    [Fact]
    public async Task SetSecretTextAsync_ReturnsCommittedSequenceNumber()
    {
        var backend = new FakeClipboardBackend { Sequence = 42 };
        var sut = new ClipboardService(backend, (_, _) => Task.CompletedTask);

        uint seq = await sut.SetSecretTextAsync("S3cr3t!");

        Assert.Equal(43u, seq);
        Assert.Equal("S3cr3t!", backend.LastText);
    }

    [Fact]
    public async Task SetSecretTextAsync_RetriesTransientWin32Failures()
    {
        var backend = new FakeClipboardBackend { FailuresRemaining = 2 };
        var sut = new ClipboardService(backend, (_, _) => Task.CompletedTask);

        uint seq = await sut.SetSecretTextAsync("S3cr3t!");

        Assert.Equal(1u, seq);
        Assert.Equal(3, backend.WriteAttempts);
    }

    [Fact]
    public async Task SetSecretTextAsync_ThrowsClipboardUnavailableWhenRetriesExhausted()
    {
        var backend = new FakeClipboardBackend { FailuresRemaining = 5 };
        var sut = new ClipboardService(backend, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<ClipboardUnavailableException>(() => sut.SetSecretTextAsync("S3cr3t!"));
    }

    [Fact]
    public async Task ClearIfSequenceMatchesAsync_ClearsOnlyWhenSequenceUnchanged()
    {
        var backend = new FakeClipboardBackend { Sequence = 10 };
        var sut = new ClipboardService(backend, (_, _) => Task.CompletedTask);

        uint seq = await sut.SetSecretTextAsync("S3cr3t!");
        bool cleared = await sut.ClearIfSequenceMatchesAsync(seq);

        Assert.True(cleared);
        Assert.True(backend.WasCleared);
    }

    [Fact]
    public async Task ClearIfSequenceMatchesAsync_SkipsClearWhenExternalCopyChangedSequence()
    {
        var backend = new FakeClipboardBackend { Sequence = 10 };
        var sut = new ClipboardService(backend, (_, _) => Task.CompletedTask);

        uint seq = await sut.SetSecretTextAsync("S3cr3t!");
        backend.Sequence++; // another app copied something else

        bool cleared = await sut.ClearIfSequenceMatchesAsync(seq);

        Assert.False(cleared);
        Assert.False(backend.WasCleared);
    }

    private sealed class FakeClipboardBackend : INativeClipboardBackend
    {
        public uint Sequence { get; set; }
        public int FailuresRemaining { get; set; }
        public int WriteAttempts { get; private set; }
        public string? LastText { get; private set; }
        public bool WasCleared { get; private set; }

        public uint GetSequenceNumber() => Sequence;

        public uint WriteSecretWithPrivacyFormats(string text)
        {
            WriteAttempts++;
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new Win32Exception(5, "Clipboard locked.");
            }

            LastText = text;
            Sequence++;
            return Sequence;
        }

        public bool ClearIfSequenceMatches(uint expectedSequenceNumber)
        {
            if (Sequence != expectedSequenceNumber)
            {
                return false;
            }

            WasCleared = true;
            Sequence++;
            return true;
        }
    }
}
