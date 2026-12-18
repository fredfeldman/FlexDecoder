using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Signal.Flex;

/// <summary>
/// Listens for FlexRadio discovery broadcasts. FlexRadio's documentation names both UDP 4992
/// and 4991 for these, so both are watched.
/// </summary>
public sealed class FlexDiscoveryListener(ILogger<FlexDiscoveryListener> logger) : IAsyncDisposable
{
    public static readonly int[] DiscoveryPorts = [4992, 4991];

    private readonly ConcurrentDictionary<string, (FlexRadioInfo Info, DateTimeOffset LastSeen)> _radios = new();
    private CancellationTokenSource? _cts;
    private readonly List<Task> _loops = [];

    /// <summary>Raised when a radio is first seen or its details change.</summary>
    public event EventHandler<FlexRadioInfo>? RadioSeen;

    public bool IsRunning => _cts is not null;

    /// <summary>Radios heard in the last 10 seconds.</summary>
    public IReadOnlyList<FlexRadioInfo> Radios =>
        [.. _radios.Values.Where(r => DateTimeOffset.UtcNow - r.LastSeen < TimeSpan.FromSeconds(10)).Select(r => r.Info)];

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        foreach (var port in DiscoveryPorts)
        {
            _loops.Add(Task.Run(() => ListenAsync(port, _cts.Token)));
        }
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _loops.Clear();
        _cts.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task ListenAsync(int port, CancellationToken ct)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient { ExclusiveAddressUse = false };
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch (SocketException ex)
        {
            logger.LogWarning(ex, "Cannot listen for FlexRadio discovery on UDP {Port}", port);
            return;
        }

        logger.LogInformation("Listening for FlexRadio discovery on UDP {Port}", port);
        using (udp)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    logger.LogDebug(ex, "Discovery receive error on UDP {Port}", port);
                    continue;
                }

                if (!FlexRadioInfo.TryParseDiscovery(result.Buffer, result.RemoteEndPoint.Address, out var info) || info is null)
                {
                    continue;
                }

                var key = string.IsNullOrEmpty(info.Serial) ? info.Address.ToString() : info.Serial;
                // Compare everything except the raw field dictionary, which differs by reference every time.
                var isNewOrChanged = !_radios.TryGetValue(key, out var existing) || existing.Info with { Fields = info.Fields } != info;
                _radios[key] = (info, DateTimeOffset.UtcNow);
                if (isNewOrChanged)
                {
                    logger.LogInformation("FlexRadio discovered on UDP {Port}: {Model} {Serial} v{Version} at {Address}",
                        port, info.Model, info.Serial, info.Version, info.Address);
                    RadioSeen?.Invoke(this, info);
                }
            }
        }
    }
}
