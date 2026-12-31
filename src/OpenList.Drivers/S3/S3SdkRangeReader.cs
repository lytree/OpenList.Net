using System.Net;
using System.Net.Http.Headers;
using Minio.DataModel.Args;
using OpenList.Core.Drivers;
using OpenList.Drivers.Cloud;
using OpenList.Vfs;

namespace OpenList.Drivers.S3;

public sealed partial class S3Driver : IStorageNativeRangeReader
{
    private static readonly HttpClient RangeTransport = new(new SocketsHttpHandler { AllowAutoRedirect = false });

    public async Task<Stream> OpenNativeRangeAsync(string path, long offset, long length, long objectSize, CancellationToken ct)
    {
        if (offset < 0 || length < 0 || offset > objectSize || length > objectSize - offset)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return Stream.Null;
        var fs = System as S3FileSystem ?? throw new InvalidOperationException("S3 driver not initialized.");
        var endpoint = _endpoint ?? throw new InvalidOperationException("S3 endpoint not initialized.");
        var signed = await fs.GetReadUriAsync(new UPath(path), ct);
        // Signed address is never exposed to a caller. It must stay on the configured bucket endpoint.
        if (signed.Scheme != endpoint.Scheme || signed.Port != endpoint.Port || signed.UserInfo.Length != 0 ||
            !(signed.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) ||
              signed.IdnHost.Equals(Addition.Bucket + "." + endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("S3 signed read address does not match the configured endpoint.");
        using var request = new HttpRequestMessage(HttpMethod.Get, signed);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        var response = await (Transport ?? RangeTransport).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("S3 native range read failed.", null, response.StatusCode);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (range is null || range.Unit != "bytes" || range.From != offset || range.To != offset + length - 1 ||
                    range.Length != objectSize)
                    throw new IOException("S3 range extent is unverified.");
            }
            else if (response.StatusCode != HttpStatusCode.OK || offset != 0 || length != objectSize ||
                     response.Content.Headers.ContentLength != objectSize)
                throw new IOException("S3 provider did not honor the requested range.");
            if (response.Content.Headers.ContentLength is long actualBytes && actualBytes != length)
                throw new IOException("S3 content length mismatch.");
            if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("S3 range response uses an unexpected content encoding.");
            var stream = await response.Content.ReadAsStreamAsync(ct);
            return new HttpContentStream(response, stream);
        }
        catch { response.Dispose(); throw; }
    }
}
