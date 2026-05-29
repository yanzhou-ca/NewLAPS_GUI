namespace NewLapsGui.Core;

/// <summary>
/// Converts LAPS expiration values, stored as Windows FILETIME (Int64, 100-ns ticks since
/// 1601-01-01 UTC), to/from <see cref="DateTimeOffset"/>. Centralizes the "0 / never-expires"
/// sentinels (detailed-design §4.4 / §9.3).
/// </summary>
public static class FileTimeConverter
{
    /// <summary>
    /// Returns the expiration instant, or <c>null</c> for null/0/never-expires
    /// (<see cref="long.MaxValue"/>) or any out-of-range FILETIME.
    /// </summary>
    public static DateTimeOffset? FromFileTime(long? fileTime)
    {
        if (fileTime is null or 0)
        {
            return null;
        }

        if (fileTime.Value == long.MaxValue)
        {
            return null; // "never expires" sentinel
        }

        try
        {
            return DateTimeOffset.FromFileTime(fileTime.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Current UTC instant as a FILETIME — used to force "expire now" on Windows LAPS.</summary>
    public static long ToFileTimeUtcNow() => DateTimeOffset.UtcNow.ToFileTime();
}
