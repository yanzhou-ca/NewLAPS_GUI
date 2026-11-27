namespace NewLapsGui.Core;

/// <summary>
/// Converts LAPS expiration values, stored as Windows FILETIME (Int64, 100-ns ticks since
/// 1601-01-01 UTC), to/from <see cref="DateTimeOffset"/>. Centralizes the sentinel handling
/// (detailed-design §4.4 / §9.3): <c>0</c> is the LAPS "expired" value (the value written to
/// force rotation) and converts to a past instant so the UI shows "Expired", while
/// <see cref="long.MaxValue"/> means "never expires".
/// </summary>
public static class FileTimeConverter
{
    /// <summary>
    /// Returns the expiration instant, or <c>null</c> for null / never-expires
    /// (<see cref="long.MaxValue"/>) or any out-of-range FILETIME. A value of <c>0</c> is the
    /// LAPS "expired" sentinel and converts to the FILETIME epoch (1601-01-01), a past instant,
    /// so the UI shows "Expired" — not "Never".
    /// </summary>
    public static DateTimeOffset? FromFileTime(long? fileTime)
    {
        if (fileTime is null || !IsValidFileTime(fileTime))
        {
            return null;
        }

        if (fileTime.Value == long.MaxValue)
        {
            return null; // "never expires" sentinel
        }

        return DateTimeOffset.FromFileTime(fileTime.Value);
    }

    /// <summary>
    /// Whether a raw FILETIME is present and representable. <c>0</c> is the valid expired sentinel
    /// and <see cref="long.MaxValue"/> is the valid never-expires sentinel; null and values outside
    /// the <see cref="DateTimeOffset"/> range are invalid.
    /// </summary>
    public static bool IsValidFileTime(long? fileTime)
    {
        if (fileTime is null)
        {
            return false;
        }

        if (fileTime.Value == long.MaxValue)
        {
            return true;
        }

        try
        {
            _ = DateTimeOffset.FromFileTime(fileTime.Value);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Current UTC instant as a FILETIME — used to force "expire now" on Windows LAPS.</summary>
    public static long ToFileTimeUtcNow() => DateTimeOffset.UtcNow.ToFileTime();
}
