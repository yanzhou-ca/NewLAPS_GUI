using System.Net.Sockets;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// Pre-connect reachability probe for the Remote Desktop path. It answers "can a TCP connection
/// to the host's Remote Desktop port be made right now?" so the connector can fail fast with a
/// clear status — and, importantly, without staging the queried LAPS credential — instead of
/// launching <c>mstsc.exe</c> into a long connection timeout against an offline or
/// RDP-less host.
/// </summary>
internal interface IRdpPortProbe
{
    /// <summary>
    /// True when a TCP connection to <paramref name="host"/> completes within
    /// <paramref name="timeout"/>. Never throws: an unresolvable name, a refused or filtered
    /// port, a cancellation, and a timeout all read as "not reachable", so a <c>false</c> here
    /// simply means the caller should not launch the RDP client.
    /// </summary>
    Task<bool> IsReachableAsync(string host, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>
/// <see cref="IRdpPortProbe"/> over a plain <see cref="TcpClient"/> connect. The port is
/// injectable (production uses the standard Remote Desktop port, <see cref="RdpPort"/>) so the
/// probe can be exercised against an ephemeral loopback listener in tests.
/// </summary>
internal sealed class TcpRdpPortProbe : IRdpPortProbe
{
    /// <summary>The standard Remote Desktop listening port the in-box client connects to.</summary>
    internal const int RdpPort = 3389;

    private readonly int _port;

    public TcpRdpPortProbe()
        : this(RdpPort)
    {
    }

    internal TcpRdpPortProbe(int port)
        => _port = port;

    public async Task<bool> IsReachableAsync(string host, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!RdpSessionTarget.IsSafeToken(host))
        {
            return false;
        }

        using var client = new TcpClient();
        try
        {
            Task connect = client.ConnectAsync(host, _port);
            Task completed = await Task.WhenAny(connect, Task.Delay(timeout, ct)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, connect))
            {
                // Timed out (or cancelled): the client's disposal below will fault the still
                // pending connect — observe it so the fault is never left unhandled.
                _ = connect.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                return false;
            }

            await connect.ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            // A refused/filtered port, an unresolvable name, a disposed client, or a
            // cancellation: all mean "not reachable". The probe must never surface an error —
            // it only gates the connect.
            return false;
        }
    }
}
