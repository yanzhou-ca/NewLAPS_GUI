using System.Globalization;

namespace NewLapsGui.App;

/// <summary>
/// The attention state of a queried password's expiration, so the View can colour it. The Expires
/// text itself always carries the meaning ("in 6 days", "Expired · 3 days ago", "Never"); the
/// colour is only reinforcement and is never the sole cue.
/// </summary>
public enum ExpirationState
{
    /// <summary>No expiration (the "never expires" sentinel). Neutral colour.</summary>
    Never,

    /// <summary>Expires in the future, beyond the "soon" threshold. Neutral colour.</summary>
    Ok,

    /// <summary>Expires within the "soon" threshold — caution (amber) colour.</summary>
    Soon,

    /// <summary>Already expired and not yet rotated — attention (red) colour.</summary>
    Expired,
}

/// <summary>
/// Formats a LAPS password expiration for the result card's "Expires" row, pairing the precise
/// local timestamp with a glance-ready relative phrase, and classifying it for colour. Pure and
/// takes <paramref name="now"/> so it is deterministically unit-testable without a clock.
/// </summary>
public static class ExpirationFormatter
{
    /// <summary>
    /// How close to expiry counts as "soon" (caution colour). A single tunable constant; LAPS
    /// defaults to a 30-day rotation, so this is roughly the last 10%.
    /// </summary>
    public static readonly TimeSpan SoonThreshold = TimeSpan.FromDays(3);

    private const string QuerySnapshotSuffix = " (at query)";

    /// <summary>
    /// Anything older than this in the past is the Legacy "0" reset sentinel (which
    /// <c>FileTimeConverter</c> decodes to 1601-01-01), not a meaningful expiration date; it is
    /// reported as a bare "Expired" rather than an absurd "N days ago". Real LAPS values postdate
    /// ~2015, so this cutoff safely separates the sentinel from real history.
    /// </summary>
    private static readonly DateTimeOffset SentinelCutoff =
        new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Returns the display string and attention state for an expiration. A known <c>null</c> means
    /// "never expires"; an unknown expiration is shown as "Unknown" with a neutral state. Never throws.
    /// </summary>
    public static (string Display, ExpirationState State) Format(
        DateTimeOffset? expiration, DateTimeOffset now, bool isKnown = true)
    {
        if (!isKnown)
        {
            return ("Unknown", ExpirationState.Never);
        }

        if (expiration is null)
        {
            return ("Never", ExpirationState.Never);
        }

        DateTimeOffset exp = expiration.Value;
        if (exp < now)
        {
            if (exp < SentinelCutoff)
            {
                return ("Expired", ExpirationState.Expired);
            }

            return ($"Expired · {DescribeAgo(now - exp)}{QuerySnapshotSuffix}", ExpirationState.Expired);
        }

        TimeSpan remaining = exp - now;
        ExpirationState state = remaining <= SoonThreshold ? ExpirationState.Soon : ExpirationState.Ok;
        return ($"{exp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · {DescribeIn(remaining)}{QuerySnapshotSuffix}", state);
    }

    private static string DescribeIn(TimeSpan remaining)
    {
        // (int)TotalDays truncates toward zero (the floor for a positive span), so "in N days"
        // counts whole days remaining.
        int days = (int)remaining.TotalDays;
        return days switch
        {
            0 => "in under a day",
            1 => "in 1 day",
            _ => $"in {days} days",
        };
    }

    private static string DescribeAgo(TimeSpan overdue)
    {
        int days = (int)overdue.TotalDays;
        return days switch
        {
            0 => "under a day ago",
            1 => "1 day ago",
            _ => $"{days} days ago",
        };
    }
}
