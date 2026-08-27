using NewLapsGui.Core;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class FileTimeConverterTests
{
    [Fact]
    public void FromFileTime_RealTimestamp_RoundTripsToSameInstant()
    {
        var expected = new DateTimeOffset(2026, 6, 5, 14, 30, 0, TimeSpan.Zero);
        long fileTime = expected.ToFileTime();

        DateTimeOffset? actual = FileTimeConverter.FromFileTime(fileTime);

        Assert.NotNull(actual);
        Assert.Equal(expected.UtcDateTime, actual.Value.UtcDateTime);
    }

    [Fact]
    public void FromFileTime_Null_ReturnsNull()
    {
        Assert.Null(FileTimeConverter.FromFileTime(null));
    }

    [Fact]
    public void FromFileTime_Zero_ReturnsPastInstant()
    {
        // 0 is the LAPS "expired" sentinel (the value written to force rotation) — it must
        // surface as a past instant ("Expired"), not as null ("Never").
        DateTimeOffset? actual = FileTimeConverter.FromFileTime(0);

        Assert.NotNull(actual);
        Assert.True(actual!.Value < DateTimeOffset.Now);
    }

    [Fact]
    public void FromFileTime_NeverExpiresSentinel_ReturnsNull()
    {
        Assert.Null(FileTimeConverter.FromFileTime(long.MaxValue));
    }

    [Fact]
    public void FromFileTime_OutOfRangeValue_ReturnsNull()
    {
        // Negative FILETIME is invalid; conversion throws and is mapped to null.
        Assert.Null(FileTimeConverter.FromFileTime(-1));
    }

    [Fact]
    public void ToFileTimeUtcNow_IsBetweenSurroundingSamples()
    {
        long before = DateTimeOffset.UtcNow.ToFileTime();
        long now = FileTimeConverter.ToFileTimeUtcNow();
        long after = DateTimeOffset.UtcNow.ToFileTime();

        Assert.InRange(now, before, after);
    }

    [Fact]
    public void ToFileTimeUtcNow_RoundTripsBackToNow()
    {
        long fileTime = FileTimeConverter.ToFileTimeUtcNow();

        DateTimeOffset? roundTripped = FileTimeConverter.FromFileTime(fileTime);

        Assert.NotNull(roundTripped);
        Assert.True((DateTimeOffset.UtcNow - roundTripped.Value).Duration() < TimeSpan.FromMinutes(1));
    }
}
