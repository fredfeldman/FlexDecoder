using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FlexDecoder.Signal.OpenHpsdr;

/// <summary>Finds OpenHPSDR radios, Protocol 1 and 2: discovery packets broadcast on every IPv4 network, or sent to one address.</summary>
public static class OpenHpsdrDiscovery
{
    /// <summary>Broadcasts on every IPv4 network this PC is on and gathers the replies for <paramref name="listen"/>.</summary>
    public static Task<IReadOnlyList<OpenHpsdrRadioInfo>> DiscoverAsync(TimeSpan listen, CancellationToken ct = default) =>
        QueryAsync([.. BroadcastAddresses().Select(a => new IPEndPoint(a, OpenHpsdrProtocol.Port))], listen, ct);

    /// <summary>Asks one radio directly (a radio on another network, or behind a VPN). Null when it does not answer.</summary>
    public static async Task<OpenHpsdrRadioInfo?> QueryAsync(IPEndPoint radio, TimeSpan wait, CancellationToken ct = default) =>
        (await QueryAsync([radio], wait, ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Sends discovery to each target and gathers the replies, one per radio.</summary>
    public static async Task<IReadOnlyList<OpenHpsdrRadioInfo>> QueryAsync(IReadOnlyList<IPEndPoint> targets, TimeSpan listen, CancellationToken ct = default)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        OpenHpsdrSockets.IgnoreConnectionResets(socket);
        // Each radio answers the request for the protocol its firmware speaks.
        byte[][] requests = [OpenHpsdrProtocol.DiscoveryRequest(), OpenHpsdrProtocol2.DiscoveryRequest()];
        foreach (var target in targets)
        {
            try
            {
                foreach (var request in requests)
                {
                    await socket.SendToAsync(request, SocketFlags.None, target, ct).ConfigureAwait(false);
                }
            }
            catch (SocketException)
            {
                // A network that is down or refuses broadcasts: try the others.
            }
        }

        var found = new Dictionary<string, OpenHpsdrRadioInfo>();
        var buffer = new byte[256];
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(listen);
        try
        {
            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), window.Token).ConfigureAwait(false);
                if (result.RemoteEndPoint is IPEndPoint from
                    && OpenHpsdrProtocol.ParseDiscoveryReply(buffer.AsSpan(0, result.ReceivedBytes), from) is { } radio)
                {
                    found.TryAdd(radio.Mac, radio);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
            // The network went away while listening: report what answered.
        }

        return [.. found.Values.OrderBy(r => r.Address.Address.ToString(), StringComparer.Ordinal)];
    }

    /// <summary>The limited broadcast, then each up IPv4 network's directed broadcast (Windows sends the limited one out of one network only).</summary>
    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                {
                    continue;
                }

                var address = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                var broadcast = new byte[4];
                for (var i = 0; i < 4; i++)
                {
                    broadcast[i] = (byte)(address[i] | ~mask[i]);
                }

                yield return new IPAddress(broadcast);
            }
        }
    }
}

/// <summary>Socket settings the OpenHPSDR code shares.</summary>
internal static class OpenHpsdrSockets
{
    private const int SioUdpConnReset = -1744830452;

    /// <summary>
    /// Stops Windows turning an ICMP "port unreachable" (a target with nothing listening) into a
    /// reset that fails the next receive on this socket.
    /// </summary>
    public static void IgnoreConnectionResets(Socket socket)
    {
        if (OperatingSystem.IsWindows())
        {
            socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        }
    }
}
