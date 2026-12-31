using OpenList.Core.Drivers;
using OpenList.Vfs;

namespace OpenList.Drivers.S3;

public sealed partial class S3Driver : IStorageNativeIdentityReader
{
    // A bucket name/access key is not an immutable account or object identifier.
    public string? StableStorageIdentity => null;

    public async Task<NativeStorageIdentity?> ReadNativeIdentityAsync(string path, bool isDirectory, long size, CancellationToken ct)
    {
        if (isDirectory) return null;
        var fs = System as S3FileSystem ?? throw new InvalidOperationException("S3 driver not initialized.");
        var stat = await fs.StatAsync(new UPath(path), ct);
        if (stat.Size != size) return null;
        var version = NormalizeETag(stat.ETag);
        return version is null ? null : new(null, version);
    }

    internal static string? NormalizeETag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("W/", StringComparison.OrdinalIgnoreCase)) return null;
        value = value.Trim('"');
        // S3 and compatible multipart ETags are bounded opaque hexadecimal/hyphen validators.
        if (value.Length is < 1 or > 128 || value.Any(c => !Uri.IsHexDigit(c) && c != '-')) return null;
        return "\"" + value + "\"";
    }
}
