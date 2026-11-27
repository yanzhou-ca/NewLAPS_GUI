using System.Net;
using System.Net.Sockets;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// Pre-connect reachability probe for the Remote Desktop path. It answers "can a TCP connection
/// to the host's Remote Desktop port be made right now?" so the connector can fail fast with a
/// clear status before launching <c>mstsc.exe</c> into a long connection timeout against an
/// offline or RDP-less host.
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
        if (!RdpSessionTarget.IsSafeHostName(host))
        {
            return false;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            Task<bool> probe = ProbeAsync(host, _port, timeoutCts.Token);
            Task completed = await Task.WhenAny(
                probe,
                Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, probe))
            {
                // DNS has no cancellation overload on .NET Framework. Return at the overall
                // deadline, but keep observing the probe if its pending resolution later faults.
                ObservePendingFault(probe);
                return false;
            }

            return await probe.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A refused/filtered port, an unresolvable name, a disposed client, or a
            // cancellation: all mean "not reachable". The probe must never surface an error —
            // it only gates the connect.
            return false;
        }
    }

    private static async Task<bool> ProbeAsync(string host, int port, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            return false;
        }

        ct.ThrowIfCancellationRequested();

        // Start IPv6 first, but race all resolved addresses (including IPv4 fallback) against
        // the same deadline so an unreachable IPv6 route cannot consume the whole timeout.
        IPAddress[] orderedAddresses = addresses
            .OrderByDescending(static address => address.AddressFamily == AddressFamily.InterNetworkV6)
            .ToArray();
        using var attemptsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<bool>[] attempts = orderedAddresses
            .Select(address => TryConnectAsync(address, port, attemptsCts.Token))
            .ToArray();

        try
        {
            var pending = new List<Task<bool>>(attempts);
            while (pending.Count > 0)
            {
                Task<bool> completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                if (await completed.ConfigureAwait(false))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            // Disposing a still-connecting client below faults its connect task. Let the other
            // attempts observe cancellation and settle before returning so no sockets are left.
            attemptsCts.Cancel();
            await Task.WhenAll(attempts).ConfigureAwait(false);
        }
    }

    private static async Task<bool> TryConnectAsync(
        IPAddress address,
        int port,
        CancellationToken ct)
    {
        TcpClient? client = null;
        try
        {
            client = new TcpClient(address.AddressFamily);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                EnableDualMode(client);
            }

            Task connect = client.ConnectAsync(address, port);
            Task completed = await Task.WhenAny(
                connect,
                Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, connect))
            {
                ObservePendingFault(connect);
                return false;
            }

            await connect.ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            client?.Dispose();
        }
    }

    private static void EnableDualMode(TcpClient client)
    {
        try
        {
            // TcpClient.DualMode is not available on .NET Framework; the underlying socket
            // exposes the same setting. IPv4 still uses its own client when this is unsupported.
            client.Client.DualMode = true;
        }
        catch (NotSupportedException)
        {
        }
        catch (SocketException ex) when (
            ex.SocketErrorCode is SocketError.OperationNotSupported or SocketError.ProtocolNotSupported)
        {
        }
    }

    private static void ObservePendingFault(Task task)
        => _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
}
