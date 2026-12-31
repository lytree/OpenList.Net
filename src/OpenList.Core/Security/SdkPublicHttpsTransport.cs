using System.Net;
using System.Net.Sockets;

namespace OpenList.Core.Security;

/// <summary>
/// SDK-only public HTTPS transport. Resolve once, reject non-public answers, connect to that address,
/// disable redirects/proxy/cookies. Not used for explicitly configured private mount endpoints.
/// </summary>
public static class SdkPublicHttpsTransport
{
    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectCallback = ConnectPublicAsync
    }) { Timeout = TimeSpan.FromSeconds(30) };

    public static bool IsPermitted(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && uri.Port == 443 && !uri.IsLoopback &&
        !IPAddress.TryParse(uri.IdnHost, out _) && !uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase);

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (addresses.Length == 0 || addresses.Any(x => !IsPublicAddress(x)))
            throw new IOException("SDK external host resolved to a non-public address.");
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) { socket.Dispose(); throw; }
            catch (SocketException) { socket.Dispose(); }
        }
        throw new IOException("Unable to connect to SDK external host.");
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            int a = bytes[0], b = bytes[1], c = bytes[2];
            return a is > 0 and < 224 && a is not (10 or 127) &&
                !(a == 100 && b is >= 64 and <= 127) && !(a == 169 && b == 254) &&
                !(a == 172 && b is >= 16 and <= 31) && !(a == 192 && (b == 168 || b == 0)) &&
                !(a == 192 && b == 88 && c == 99) && !(a == 198 && (b is 18 or 19 || b == 51 && c == 100)) &&
                !(a == 203 && b == 0 && c == 113);
        }
        // Conservative global unicast policy: disallow special, transition, documentation ranges.
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
            (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] < 2) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x02);
    }
}
