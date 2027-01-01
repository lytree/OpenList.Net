using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using OpenList.Core.Drivers;
using OpenList.Vfs;

namespace OpenList.Drivers.S3;

public sealed partial class S3Driver : IStorageNativeExactStatReader
{
    /// <summary>
    /// An SDK-only signed HEAD of the exact configured bucket/key. Unlike legacy StatObject or
    /// FileExists, this does not infer absence from listing failures or SDK exception type/message.
    /// No external URL or credential is returned to the SDK caller.
    /// </summary>
    public async Task<NativeStorageExactStat> ReadNativeExactStatAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (path == "/") throw new ArgumentException("A bucket root cannot be probed as an object.");
        var fs = System as S3FileSystem ?? throw new InvalidOperationException("S3 driver not initialized.");
        var endpoint = _endpoint ?? throw new InvalidOperationException("S3 endpoint not initialized.");
        var key = fs.ToKey(new UPath(path));
        if (key.Split('/').Any(x => x is "" or "." or ".."))
            throw new ArgumentException("Invalid S3 exact object key.");
        var escaped = "/" + Uri.EscapeDataString(Addition.Bucket) + "/" +
            string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        var uri = BuildNativeHeadUri(endpoint, escaped, DateTimeOffset.UtcNow);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await (Transport ?? RangeTransport)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.RequestMessage?.RequestUri is Uri returned && returned != uri)
                throw new IOException("S3 exact HEAD response did not match the configured object.");
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // AWS HEAD commonly returns bare 404. An explicit error code, when supplied, must
                // identify an absent object, not an absent bucket, permission denial or unknown error.
                if (response.Headers.TryGetValues("x-amz-error-code", out var codes))
                {
                    var known = codes.ToArray();
                    if (known.Length != 1 || known[0] is not ("NoSuchKey" or "NotFound"))
                        throw new IOException("S3 HEAD error does not establish object absence.");
                }
                return new(false, 0, null, null);
            }
            if (response.StatusCode != HttpStatusCode.OK ||
                !response.Content.Headers.TryGetValues("Content-Length", out var lengths) ||
                lengths.Count() != 1 || !long.TryParse(lengths.Single(), NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0)
                throw new IOException("S3 exact HEAD result is unavailable or its metadata is incomplete.");
            return new(true, size, NormalizeETag(response.Headers.ETag?.ToString()),
                response.Content.Headers.LastModified);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient timeouts are not a caller cancellation and do not establish absence.
            throw new IOException("S3 exact HEAD timed out.");
        }
        catch (HttpRequestException)
        {
            // Do not expose signed URI, credentials or underlying provider error text.
            throw new IOException("S3 exact HEAD transport result is unavailable.");
        }
    }

    private Uri BuildNativeHeadUri(Uri endpoint, string escapedPath, DateTimeOffset now)
    {
        static byte[] Mac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
        var timestamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = timestamp[..8];
        var region = string.IsNullOrWhiteSpace(Addition.Region) ? "us-east-1" : Addition.Region;
        var scope = $"{day}/{region}/s3/aws4_request";
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
            ["X-Amz-Credential"] = Addition.AccessKeyId + "/" + scope,
            ["X-Amz-Date"] = timestamp,
            ["X-Amz-Expires"] = "60",
            ["X-Amz-SignedHeaders"] = "host",
        };
        if (!string.IsNullOrWhiteSpace(Addition.SessionToken))
            fields["X-Amz-Security-Token"] = Addition.SessionToken;
        var query = string.Join("&", fields.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        var canonical = $"HEAD\n{escapedPath}\n{query}\nhost:{endpoint.Authority}\n\nhost\nUNSIGNED-PAYLOAD";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var dateKey = Mac(Encoding.UTF8.GetBytes("AWS4" + Addition.SecretAccessKey), day);
        var signingKey = Mac(Mac(Mac(dateKey, region), "s3"), "aws4_request");
        var signature = Mac(signingKey, $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{hash}");
        return new Uri($"{endpoint.Scheme}://{endpoint.Authority}{escapedPath}?{query}&X-Amz-Signature={Convert.ToHexStringLower(signature)}");
    }
}
