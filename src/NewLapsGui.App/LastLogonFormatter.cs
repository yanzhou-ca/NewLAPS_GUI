namespace NewLapsGui.App;

/// <summary>
/// Formats a computer's last domain logon for the result card's "Last AD logon" row.
/// <c>lastLogonTimestamp</c> is a replicated attribute that can lag the true last logon by up to
/// ~14 days, so the phrasing is deliberately approximate ("about N days ago") and no absolute
/// date is shown (it would look falsely precise). Relative wording is marked as a query-time
/// snapshot. Pure and takes <paramref name="now"/> so it is deterministically unit-testable without
/// a clock.
/// </summary>
public static class LastLogonFormatter
{
    /// <summary>
    /// Anything older than this in the past is the "0" never-logged-on sentinel (which
    /// <c>FileTimeConverter</c> decodes to 1601-01-01), not a meaningful logon date; it is shown
    /// as "Never". Real logon timestamps postdate ~2015, so this cutoff safely separates the
    /// sentinel from real history.
    /// </summary>
    private static readonly DateTimeOffset SentinelCutoff =
        new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Returns the display string for a last-logon time. A known <c>null</c> means "Never"; an
    /// unknown timestamp is shown as "Unknown". Never throws.
    /// </summary>
    public static string Format(DateTimeOffset? lastLogon, DateTimeOffset now, bool isKnown = true)
    {
        if (!isKnown)
        {
            return "Unknown";
        }

        if (lastLogon is null)
        {
            return "Never";
        }

        DateTimeOffset logon = lastLogon.Value;
        if (logon < SentinelCutoff)
        {
            return "Never"; // the "0" never-logged-on sentinel
        }

        TimeSpan ago = now - logon;
        int days = (int)ago.TotalDays; // truncates toward zero (the floor for a positive span)
        string relative = days switch
        {
            <= 0 => "today",
            1 => "about 1 day ago",
            _ => $"about {days} days ago",
        };
        return relative + " (at query)";
    }
}
