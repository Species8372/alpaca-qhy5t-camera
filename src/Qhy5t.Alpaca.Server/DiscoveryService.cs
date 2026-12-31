using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Qhy5t.Alpaca.Server;

internal sealed class DiscoveryService(int alpacaPort, int discoveryPort) : BackgroundService
{
    private static readonly byte[] Request = "alpacadiscovery1"u8.ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.ExclusiveAddressUse = false;
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        var response = Encoding.UTF8.GetBytes($"{{\"AlpacaPort\":{alpacaPort}}}");
        while (!stoppingToken.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await socket.ReceiveAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                if (stoppingToken.IsCancellationRequested)
                    break;
                continue;
            }

            if (packet.Buffer.AsSpan().StartsWith(Request))
                await socket.SendAsync(response, packet.RemoteEndPoint, stoppingToken);
        }
    }
}
