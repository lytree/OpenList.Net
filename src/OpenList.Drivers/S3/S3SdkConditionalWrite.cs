using System.Net;
using System.Security.Cryptography;
using OpenList.Core.Drivers;
using OpenList.Vfs;

namespace OpenList.Drivers.S3;

public sealed partial class S3Driver : IStorageNativeConditionalWriter
{
    public bool NativeConditionalWriteEnabled => DirectUploadEnabled;
    public bool NativeMatchVersionEnabled => DirectUploadEnabled && Addition.SdkMatchVersion;

    public async Task<NativeConditionalWriteResult> WriteNativeConditionallyAsync(
        string path, ReadOnlyMemory<byte> content, string? expectedVersion, CancellationToken ct)
    {
        const int Limit = 16 * 1024 * 1024;
        ct.ThrowIfCancellationRequested();
        if (!NativeConditionalWriteEnabled || content.Length > Limit)
            throw new NotSupportedException("Native S3 SDK conditional writes are not enabled or too large.");
        if (expectedVersion is not null && !NativeMatchVersionEnabled)
            throw new NotSupportedException("Native S3 MatchVersion requires a separately verified bucket.");
        if (expectedVersion is not null && expectedVersion != NormalizeETag(expectedVersion))
            throw new ArgumentException("Invalid S3 expected ETag.");
        var fs = (S3FileSystem)System!;
        var key = fs.ToKey(new UPath(path));
        if (key.Split('/').Any(x => x is "" or "." or ".."))
            throw new ArgumentException("Invalid S3 object key.");
        var uploadId = Guid.NewGuid().ToString("N");
        var checksum = Convert.ToBase64String(SHA256.HashData(content.Span));
        var headers = new Dictionary<string, string>
        {
            [expectedVersion is null ? "If-None-Match" : "If-Match"] = expectedVersion ?? "*",
            ["x-amz-checksum-sha256"] = checksum,
            [UploadHeader] = uploadId,
        };
        var escaped = "/" + Uri.EscapeDataString(Addition.Bucket) + "/" +
            string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        var url = Presign(_endpoint!.Authority, escaped, content.Length, headers, DateTimeOffset.UtcNow);
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(content.ToArray()) };
        request.Content.Headers.ContentLength = content.Length;
        foreach (var pair in headers) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        // Existing DirectUploadEnabled is an explicit verified-bucket opt-in. This is an additional
        // server-side SDK route using the same signed checksums and conditions, not a change to uploads.
        bool putAccepted = false;
        try
        {
            using var response = await (Transport ?? RangeTransport).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                return new(true, null);
            // Authentication or denial before the object is written is distinguishable.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new HttpRequestException("Conditional S3 write was denied.", null, response.StatusCode);
            if (!response.IsSuccessStatusCode) throw new NativeWriteOutcomeUnknownException();
            putAccepted = true;
            var responseVersion = NormalizeETag(response.Headers.ETag?.ToString());
            var actual = await fs.StatAsync(new UPath(path), ct);
            var version = NormalizeETag(actual.ETag);
            if (actual.Size != content.Length || version is null ||
                (!Matches(actual.MetaData, uploadId) && !Matches(actual.ExtraHeaders, uploadId)) ||
                (responseVersion is not null && version != responseVersion))
                throw new NativeWriteOutcomeUnknownException();
            return new(false, version);
        }
        catch (HttpRequestException e) when (!putAccepted && (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) { throw; }
        catch (NativeWriteOutcomeUnknownException) { throw; }
        catch (Exception) { throw new NativeWriteOutcomeUnknownException(); }
    }
}
