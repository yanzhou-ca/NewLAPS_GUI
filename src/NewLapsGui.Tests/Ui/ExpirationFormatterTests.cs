using System.Globalization;
using NewLapsGui.App;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class ExpirationFormatterTests
{
    // A fixed "now" so the relative phrase and the cutoff guard are fully deterministic. UTC so
    // the offset is explicit; .ToLocalTime() is applied identically by the formatter and here.
    private static readonly DateTimeOffset Now =
        new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    // The date prefix the formatter emits, computed the same way it does (so the assertion is
    // timezone-stable).
    private static string Local(DateTimeOffset exp)
        => exp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [Fact]
    public void Format_NullExpiration_IsNever()
    {
        var (display, state) = ExpirationFormatter.Format(null, Now);

        Assert.Equal("Never", display);
        Assert.Equal(ExpirationState.Never, state);
    }

    [Fact]
    public void Format_UnknownNullExpiration_IsUnknownAndNeutral()
    {
        var (display, state) = ExpirationFormatter.Format(null, Now, isKnown: false);

        Assert.Equal("Unknown", display);
        Assert.Equal(ExpirationState.Never, state);
    }

    [Fact]
    public void Format_UnknownExpiration_IgnoresSuppliedTimestamp()
    {
        var (display, state) = ExpirationFormatter.Format(Now + TimeSpan.FromDays(30), Now, isKnown: false);

        Assert.Equal("Unknown", display);
        Assert.Equal(ExpirationState.Never, state);
    }

    [Fact]
    public void Format_FarFuture_IsOkWithRelativeDays()
    {
        DateTimeOffset exp = Now + TimeSpan.FromDays(30);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in 30 days (at query)", display);
        Assert.Equal(ExpirationState.Ok, state);
    }

    [Fact]
    public void Format_JustOverSoonThreshold_IsOkStillInThresholdDays()
    {
        DateTimeOffset exp = Now + TimeSpan.FromDays(3) + TimeSpan.FromSeconds(1);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in 3 days (at query)", display);
        Assert.Equal(ExpirationState.Ok, state);
    }

    [Fact]
    public void Format_ExactlySoonThreshold_IsSoon()
    {
        DateTimeOffset exp = Now + TimeSpan.FromDays(3);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in 3 days (at query)", display);
        Assert.Equal(ExpirationState.Soon, state);
    }

    [Fact]
    public void Format_TwoDaysOut_IsSoon()
    {
        DateTimeOffset exp = Now + TimeSpan.FromDays(2);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in 2 days (at query)", display);
        Assert.Equal(ExpirationState.Soon, state);
    }

    [Fact]
    public void Format_OneDayOut_IsSoonSingular()
    {
        DateTimeOffset exp = Now + TimeSpan.FromDays(1);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in 1 day (at query)", display);
        Assert.Equal(ExpirationState.Soon, state);
    }

    [Fact]
    public void Format_UnderADayOut_IsSoonUnderADay()
    {
        DateTimeOffset exp = Now + TimeSpan.FromHours(6);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal($"{Local(exp)} · in under a day (at query)", display);
        Assert.Equal(ExpirationState.Soon, state);
    }

    [Fact]
    public void Format_FiveDaysAgo_IsExpiredWithDaysAgo()
    {
        DateTimeOffset exp = Now - TimeSpan.FromDays(5);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal("Expired · 5 days ago (at query)", display);
        Assert.Equal(ExpirationState.Expired, state);
    }

    [Fact]
    public void Format_OneDayAgo_IsExpiredSingular()
    {
        DateTimeOffset exp = Now - TimeSpan.FromDays(1);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal("Expired · 1 day ago (at query)", display);
        Assert.Equal(ExpirationState.Expired, state);
    }

    [Fact]
    public void Format_UnderADayAgo_IsExpiredUnderADay()
    {
        DateTimeOffset exp = Now - TimeSpan.FromHours(12);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal("Expired · under a day ago (at query)", display);
        Assert.Equal(ExpirationState.Expired, state);
    }

    [Fact]
    public void Format_LegacyZeroSentinelDecodesTo1601_IsBareExpired()
    {
        // The Legacy "0" reset sentinel decodes to the FILETIME epoch (1601-01-01); without the
        // sentinel guard this would render as an absurd "N days ago".
        DateTimeOffset sentinel = DateTimeOffset.FromFileTime(0);
        var (display, state) = ExpirationFormatter.Format(sentinel, Now);

        Assert.Equal("Expired", display);
        Assert.Equal(ExpirationState.Expired, state);
    }

    [Fact]
    public void Format_JustBelowSentinelCutoff_IsBareExpired()
    {
        DateTimeOffset exp = new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var (display, state) = ExpirationFormatter.Format(exp, Now);

        Assert.Equal("Expired", display);
        Assert.Equal(ExpirationState.Expired, state);
    }
}
