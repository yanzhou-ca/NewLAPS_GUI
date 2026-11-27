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

    [Theory]
    [InlineData(0L, true)]
    [InlineData(long.MaxValue, true)]
    [InlineData(null, false)]
    [InlineData(-1L, false)]
    [InlineData(long.MaxValue - 1, false)]
    public void IsValidFileTime_RecognizesSentinelsAndRejectsMissingOrOutOfRangeValues(
        long? fileTime, bool expected)
    {
        Assert.Equal(expected, FileTimeConverter.IsValidFileTime(fileTime));
    }

    [Fact]
    public void IsValidFileTime_ConvertibleTimestamp_ReturnsTrue()
    {
        long fileTime = new DateTimeOffset(2026, 6, 5, 14, 30, 0, TimeSpan.Zero).ToFileTime();

        Assert.True(FileTimeConverter.IsValidFileTime(fileTime));
    }

    [Fact]
    public void IsValidFileTime_JustAboveDateTimeOffsetRange_ReturnsFalse()
    {
        long fileTime = DateTimeOffset.MaxValue.ToFileTime() + 1;

        Assert.False(FileTimeConverter.IsValidFileTime(fileTime));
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
