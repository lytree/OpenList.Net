using System.Net;
using System.Net.Http.Headers;
using OpenList.Core.Security;
using OpenList.Plugin.Abstractions;

namespace OpenList.Media.Providers;

/// <summary>Bound to host-owned artwork tickets, never accepts a caller-supplied URL directly.</summary>
public static class OfficialCodeArtworkSdkReader
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly HttpClient PublicClient = SdkPublicHttpsTransport.CreateClient();
    public static Task<byte[]?> ReadAsync(string providerOwnedUrl, CancellationToken ct)
        => ReadCoreAsync(providerOwnedUrl, PublicClient, ct);

    internal static async Task<byte[]?> ReadCoreAsync(string providerOwnedUrl, HttpClient transport, CancellationToken ct)
    {
        if (!Uri.TryCreate(providerOwnedUrl, UriKind.Absolute, out var uri) || !SdkPublicHttpsTransport.IsPermitted(uri))
            throw PluginErrors.InvalidRequest("Code artwork URL is outside the permitted public HTTPS policy.");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.Referrer = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        request.Headers.UserAgent.ParseAdd("OpenList.Net");
        using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Code artwork request failed.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength is long bytes && bytes > Limit)
            throw PluginErrors.Unavailable("Code artwork exceeds the size limit.");
        if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw PluginErrors.Unavailable("Code artwork content encoding is unverified.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var result = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) break;
            if (result.Length + count > Limit) throw PluginErrors.Unavailable("Code artwork exceeds the size limit.");
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }
}
