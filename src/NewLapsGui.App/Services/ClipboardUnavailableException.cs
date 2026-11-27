namespace NewLapsGui.App.Services;

/// <summary>
/// The Windows clipboard remained unavailable during lock retries or an attempt deadline expired.
/// Distinct from unexpected failures so the ViewModel can tell the user what happened and that
/// trying again is likely to work.
/// </summary>
public sealed class ClipboardUnavailableException : Exception
{
    public ClipboardUnavailableException(Exception innerException)
        : base("The Windows clipboard is in use by another program.", innerException)
    {
    }
}

/// <summary>
/// Windows could not install the privacy formats that keep a password out of clipboard history
/// and cloud synchronization. No password text from this write may remain on the clipboard.
/// </summary>
public sealed class ClipboardSecurityException : Exception
{
    public ClipboardSecurityException(Exception innerException)
        : base("Windows could not install the required clipboard privacy formats. The password was not copied.", innerException)
    {
    }
}

/// <summary>
/// A partial clipboard write could not be rolled back. Unlike a transient clipboard lock, this
/// is terminal: the password may remain on the clipboard without an ownership marker.
/// </summary>
public sealed class ClipboardCleanupException : Exception
{
    public ClipboardCleanupException(Exception innerException)
        : base("Clipboard cleanup could not be verified; the password may remain on the clipboard.", innerException)
    {
    }
}
