using NewLapsGui.App;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class LastLogonFormatterTests
{
    // A fixed "now" so the relative phrase and the sentinel guard are fully deterministic.
    private static readonly DateTimeOffset Now =
        new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Format_NullLastLogon_IsNever()
        => Assert.Equal("Never", LastLogonFormatter.Format(null, Now));

    [Fact]
    public void Format_UnknownNullLastLogon_IsUnknown()
        => Assert.Equal("Unknown", LastLogonFormatter.Format(null, Now, isKnown: false));

    [Fact]
    public void Format_UnknownLastLogon_IgnoresSuppliedTimestamp()
        => Assert.Equal("Unknown", LastLogonFormatter.Format(Now, Now, isKnown: false));

    [Fact]
    public void Format_ZeroSentinelDecodesTo1601_IsNever()
        // The "0" never-logged-on value decodes to the FILETIME epoch (1601-01-01); without the
        // sentinel guard it would render as an absurd "about N days ago".
        => Assert.Equal("Never", LastLogonFormatter.Format(DateTimeOffset.FromFileTime(0), Now));

    [Fact]
    public void Format_JustBelowSentinelCutoff_IsNever()
    {
        var logon = new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero);
        Assert.Equal("Never", LastLogonFormatter.Format(logon, Now));
    }

    [Fact]
    public void Format_SameDay_IsToday()
    {
        DateTimeOffset logon = Now - TimeSpan.FromHours(6);
        Assert.Equal("today (at query)", LastLogonFormatter.Format(logon, Now));
    }

    [Fact]
    public void Format_ExactlyNow_IsToday()
        => Assert.Equal("today (at query)", LastLogonFormatter.Format(Now, Now));

    [Fact]
    public void Format_OneDayAgo_IsSingular()
    {
        DateTimeOffset logon = Now - TimeSpan.FromDays(1);
        Assert.Equal("about 1 day ago (at query)", LastLogonFormatter.Format(logon, Now));
    }

    [Fact]
    public void Format_FiveDaysAgo_IsPlural()
    {
        DateTimeOffset logon = Now - TimeSpan.FromDays(5);
        Assert.Equal("about 5 days ago (at query)", LastLogonFormatter.Format(logon, Now));
    }
}
