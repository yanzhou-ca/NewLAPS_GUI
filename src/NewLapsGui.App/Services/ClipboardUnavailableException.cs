namespace NewLapsGui.App.Services;

/// <summary>
/// The Windows clipboard remained unavailable during lock retries, timed out, or could not install
/// required privacy exclusion formats.
/// </summary>
public sealed class ClipboardUnavailableException : Exception
{
    public ClipboardUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public ClipboardUnavailableException(Exception innerException)
        : base("The Windows clipboard is in use by another program.", innerException)
    {
    }
}
