using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpenList.Core.Drivers;
using OpenList.Vfs;

namespace OpenList.Drivers.S3;

public sealed partial class S3Driver
{
    private Uri? _endpoint;
    internal const long MaxDirectBytes = 5L * 1024 * 1024 * 1024;
    internal const string UploadHeader = "x-amz-meta-openlist-id";
    public bool DirectUploadEnabled => Addition.DirectUpload && Addition.UseSSL
        && _endpoint?.Scheme == "https" && System is S3FileSystem
        && string.IsNullOrWhiteSpace(Addition.SessionToken);

    public Task<DirectUploadInfo> GetDirectUploadInfoAsync(string path, long size, CancellationToken ct = default, string? sha256 = null)
        => SignAsync(path, size, sha256 ?? "", ct);

    internal Task<DirectUploadInfo> SignAsync(string path, long size, string checksum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!DirectUploadEnabled || size is < 0 or > MaxDirectBytes || checksum.Length != 64 || !checksum.All(Uri.IsHexDigit))
            throw new ArgumentException("invalid S3 upload");
        var key = ((S3FileSystem)System!).ToKey(new UPath(path));
        if (key.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("invalid S3 key");
        var headers = new Dictionary<string, string>
        {
            ["If-None-Match"] = "*",
            ["x-amz-checksum-sha256"] = Convert.ToBase64String(Convert.FromHexString(checksum)),
            [UploadHeader] = Guid.NewGuid().ToString("N"),
        };
        var escaped = "/" + Uri.EscapeDataString(Addition.Bucket) + "/" +
            string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        var url = Presign(_endpoint!.Authority, escaped, size, headers, DateTimeOffset.UtcNow);
        return Task.FromResult(new DirectUploadInfo { Method = "PUT", Headers = headers, Url = url });
    }

    // Minio 7 的 PresignedPutObjectAsync 只签 host。条件头必须参与签名，否则去掉它即可覆盖同名对象。
    // https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html
    internal string Presign(string host, string path, long size, Dictionary<string, string> headers, DateTimeOffset now)
    {
        static byte[] Mac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
        var timestamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = timestamp[..8];
        var region = string.IsNullOrWhiteSpace(Addition.Region) ? "us-east-1" : Addition.Region;
        var scope = $"{day}/{region}/s3/aws4_request";
        // 浏览器自行发送 Host 和 Content-Length，不允许脚本设置这两个头。
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["content-length"] = size.ToString(CultureInfo.InvariantCulture),
        };
        foreach (var (name, value) in headers) signed.Add(name.ToLowerInvariant(), value);
        var names = string.Join(";", signed.Keys);
        var canonical = string.Concat(signed.Select(h => $"{h.Key}:{h.Value}\n"));
        var query = "X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=" +
            Uri.EscapeDataString(Addition.AccessKeyId + "/" + scope) +
            $"&X-Amz-Date={timestamp}&X-Amz-Expires=300&X-Amz-SignedHeaders={Uri.EscapeDataString(names)}";
        var request = $"PUT\n{path}\n{query}\n{canonical}\n{names}\nUNSIGNED-PAYLOAD";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
        var dateKey = Mac(Encoding.UTF8.GetBytes("AWS4" + Addition.SecretAccessKey), day);
        var signingKey = Mac(Mac(Mac(dateKey, region), "s3"), "aws4_request");
        var signature = Mac(signingKey, $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{hash}");
        return $"https://{host}{path}?{query}&X-Amz-Signature={Convert.ToHexStringLower(signature)}";
    }

    public async Task<bool> VerifyAsync(string path, long size, string uploadId, CancellationToken ct)
    {
        if (System is not S3FileSystem fs || !Guid.TryParseExact(uploadId, "N", out _)) return false;
        var stat = await fs.StatAsync(new UPath(path), ct);
        return stat.Size == size && (Matches(stat.MetaData, uploadId) || Matches(stat.ExtraHeaders, uploadId));
    }

    internal static bool Matches(Dictionary<string, string>? metadata, string id) =>
        metadata?.Any(pair => (pair.Key.Equals(UploadHeader, StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("openlist-id", StringComparison.OrdinalIgnoreCase)) && pair.Value == id) == true;
}
