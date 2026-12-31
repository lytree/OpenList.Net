using System.Net;
using System.Net.Http.Headers;
using OpenList.Core.Security;

namespace OpenList.Drivers.Cloud;

/// <summary>SDK-only read transport for provider-owned external CDN URLs; no credentials or redirects.</summary>
internal static class CloudSdkRangeTransport
{
    private static readonly HttpClient Direct = SdkPublicHttpsTransport.CreateClient();

    internal static async Task<Stream> OpenAsync(Uri uri, long offset, long length, long objectSize,
        HttpClient? fixtureHttp, CancellationToken ct)
    {
        if (offset < 0 || length < 0 || offset > objectSize || length > objectSize - offset)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return Stream.Null;
        if (!SdkPublicHttpsTransport.IsPermitted(uri))
            throw new IOException("Cloud CDN address is not a verified HTTPS endpoint.");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        var response = await (fixtureHttp ?? Direct).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Cloud range read failed.", null, response.StatusCode);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (range is null || range.Unit != "bytes" || range.From != offset || range.To != offset + length - 1 ||
                    range.Length != objectSize) throw new IOException("Cloud range response is unverified.");
            }
            else if (response.StatusCode != HttpStatusCode.OK || offset != 0 || length != objectSize ||
                response.Content.Headers.ContentLength != objectSize)
                throw new IOException("Cloud endpoint did not honor the range.");
            if (response.Content.Headers.ContentLength is long actual && actual != length)
                throw new IOException("Cloud range length mismatch.");
            if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Cloud range encoding is unverified.");
            return new HttpContentStream(response, await response.Content.ReadAsStreamAsync(ct));
        }
        catch { response.Dispose(); throw; }
    }

}
