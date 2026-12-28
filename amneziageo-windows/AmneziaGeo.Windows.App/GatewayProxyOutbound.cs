using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// The gateway decides each session by explicit CIDR, then application, then the remaining ranges.
/// Pinning the outgoing socket prevents a session from returning to the gateway adapter.
/// </summary>
internal sealed class GatewayProxyOutbound(
    Func<uint, bool?>? owner,
    bool unknownRidesTunnel,
    RoutingCache routing,
    Func<uint> tunnelInterface,
    Func<uint> physicalInterface,
    ILogger logger) : IProxyOutbound, IDatagramOutbound
{
    private const int ConnectTimeoutMs = 8000;

    /// <inheritdoc/>
    public Task<(IProxyLink? Link, ProxyOutcome Outcome)> ConnectAsync(string host, int port, CancellationToken ct) =>
        ConnectAsync(host, port, null, ct);

    /// <inheritdoc/>
    public async Task<(IProxyLink? Link, ProxyOutcome Outcome)> ConnectAsync(string host, int port, IPEndPoint? source, CancellationToken ct)
    {
        var addresses = await ResolveAsync(host, ct).ConfigureAwait(false);
        foreach (var address in addresses)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                continue;
            }

            var numeric = Numeric(address);
            var pid = source is null || owner is null ? (uint?)null : TcpTableProbe.OwnerOf(source, new IPEndPoint(address, port));
            var verdict = Decide(numeric, pid);
            if (verdict == RouteVerdict.Block)
            {
                return (null, ProxyOutcome.Blocked);
            }

            var link = await OpenAsync(address, port, verdict == RouteVerdict.Proxy, ct).ConfigureAwait(false);
            if (link is not null)
            {
                return (link, ProxyOutcome.Ok);
            }
        }

        return (null, ProxyOutcome.Failed);
    }

    internal RouteVerdict Decide(uint address, uint? pid)
    {
        var domain = routing.PriorityDomain(address);
        if (domain != RouteVerdict.None)
        {
            return domain;
        }

        var range = routing.ClassifyRanges(address, out var priority);
        if (!priority && pid is { } process && owner?.Invoke(process) is { } tunnelled)
        {
            logger.LogDebug("pid {Pid} is of a program the rules name, so its session {Verdict}", process,
                tunnelled ? "rides the tunnel" : "leaves past it");
            return tunnelled ? RouteVerdict.Proxy : RouteVerdict.Direct;
        }

        if (range != RouteVerdict.None)
        {
            return range;
        }

        if (pid is not { } id)
        {
            return RouteVerdict.Direct;
        }

        logger.LogDebug("nothing names the program behind pid {Pid}, so its traffic {Verdict}", id,
            unknownRidesTunnel ? "rides the tunnel" : "leaves past it");
        return unknownRidesTunnel ? RouteVerdict.Proxy : RouteVerdict.Direct;
    }

    // Opens the destination on the interface the verdict names.
    private async Task<IProxyLink?> OpenAsync(IPAddress address, int port, bool tunnelled, CancellationToken ct)
    {
        var index = tunnelled ? tunnelInterface() : physicalInterface();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (index > 0)
            {
                UnicastInterface.Pin(socket, index);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeoutMs);
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token).ConfigureAwait(false);
            return new GatewayProxyLink(socket);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "the session to {Address}:{Port} did not open on interface {Index}", address, port, index);
            socket.Dispose();
            return null;
        }
    }

    /// <inheritdoc/>
    public Socket? Open(IPEndPoint? source, IPEndPoint destination)
    {
        if (destination.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var numeric = Numeric(destination.Address);
        var pid = source is null || owner is null ? (uint?)null : TcpTableProbe.OwnerOfDatagram(source);
        var verdict = Decide(numeric, pid);
        if (verdict == RouteVerdict.Block)
        {
            return null;
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            var index = verdict == RouteVerdict.Proxy ? tunnelInterface() : physicalInterface();
            if (index > 0)
            {
                UnicastInterface.Pin(socket, index);
            }

            return socket;
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "the flow to {Destination} did not open", destination);
            socket.Dispose();
            return null;
        }
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        try
        {
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static uint Numeric(IPAddress address)
    {
        var octets = address.GetAddressBytes();
        return ((uint)octets[0] << 24) | ((uint)octets[1] << 16) | ((uint)octets[2] << 8) | octets[3];
    }

    /// <summary>
    /// Socket the session runs on; the proxy counts what it carries on its own.
    /// </summary>
    private sealed class GatewayProxyLink(Socket socket) : IProxyLink
    {
        /// <inheritdoc/>
        public Socket Socket { get; } = socket;

        /// <inheritdoc/>
        public void Count(int bytes)
        {
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Socket.Dispose();
        }
    }
}
