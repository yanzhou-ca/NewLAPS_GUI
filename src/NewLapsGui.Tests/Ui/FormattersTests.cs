using NewLapsGui.App;
using Xunit;

namespace NewLapsGui.Tests.Ui;

/// <summary>
/// Consolidated unit tests for expiration and last-logon tri-state/sentinel formatting.
/// </summary>
public sealed class FormattersTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExpirationFormatter_DistinguishesUnknownNeverLegacySentinelAndThresholds()
    {
        Assert.Equal(("Unknown", ExpirationState.Never), ExpirationFormatter.Format(null, Now, isKnown: false));
        Assert.Equal(("Never", ExpirationState.Never), ExpirationFormatter.Format(null, Now, isKnown: true));

        // Legacy reset sentinel (FILETIME 0 -> 1601-01-01) renders as bare "Expired"
        var legacyZero = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(("Expired", ExpirationState.Expired), ExpirationFormatter.Format(legacyZero, Now));

        var soon = ExpirationFormatter.Format(Now.AddDays(2), Now);
        Assert.Equal(ExpirationState.Soon, soon.State);
        Assert.Contains("(at query)", soon.Display);

        var ok = ExpirationFormatter.Format(Now.AddDays(10), Now);
        Assert.Equal(ExpirationState.Ok, ok.State);

        var past = ExpirationFormatter.Format(Now.AddDays(-3), Now);
        Assert.Equal(ExpirationState.Expired, past.State);
        Assert.Contains("3 days ago", past.Display);
    }

    [Fact]
    public void LastLogonFormatter_DistinguishesUnknownNeverAndApproximateDays()
    {
        Assert.Equal("Unknown", LastLogonFormatter.Format(null, Now, isKnown: false));
        Assert.Equal("Never", LastLogonFormatter.Format(null, Now, isKnown: true));
        Assert.Equal("Never", LastLogonFormatter.Format(new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), Now));
        Assert.Equal("today (at query)", LastLogonFormatter.Format(Now.AddHours(-2), Now));
        Assert.Equal("about 5 days ago (at query)", LastLogonFormatter.Format(Now.AddDays(-5), Now));
    }
}
