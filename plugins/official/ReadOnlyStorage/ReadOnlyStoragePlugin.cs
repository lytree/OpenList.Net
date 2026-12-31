using System.Security.Cryptography;
using System.Text;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;

namespace OpenList.Plugin.Official.ReadOnlyStorage;

/// <summary>
/// 只读示例云盘插件：提供固定目录树，验证独立编译、安装、加载、调用、停用与回退。
/// 不实现 <see cref="IStorageWriteSession"/> / <see cref="IStorageMoveSession"/>，因此宿主将其视为只读。
/// </summary>
public sealed class ReadOnlyStoragePlugin : IStoragePlugin
{
    public Task<IStorageMountSession> OpenMountAsync(StorageMountRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IStorageMountSession>(new ReadOnlySession(request.RootPath));
    }
}

internal sealed class ReadOnlySession : IStorageMountSession
{
    private static readonly IReadOnlyDictionary<string, string> FileContents =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["README.txt"] = "OpenList.Net read-only storage sample.\nThis file is served by an in-process plugin.\n",
            ["movies/readme.nfo"] = "<movie>\n  <title>OpenList Plugin Sample</title>\n  <year>2027</year>\n</movie>\n",
        };

    private readonly string _basePath;

    public ReadOnlySession(string rootPath)
    {
        var normalized = (rootPath ?? string.Empty).Replace('\\', '/').Trim();
        while (normalized.EndsWith('/')) normalized = normalized[..^1];
        if (normalized.Length > 0 && !normalized.StartsWith('/')) normalized = "/" + normalized;
        _basePath = normalized;
    }

    public string? StableStorageId => "readonly-sample-root";

    private string FullPath(string relative) => _basePath.Length == 0 ? "/" + relative : _basePath + "/" + relative;

    private string? RelativePath(string path)
    {
        var normalized = (path ?? string.Empty).Replace('\\', '/').Trim();
        if (normalized.Length == 0) normalized = "/";
        if (_basePath.Length > 0)
        {
            if (normalized == _basePath) return string.Empty;
            if (!normalized.StartsWith(_basePath + "/", StringComparison.Ordinal)) return null;
            normalized = normalized[(_basePath.Length + 1)..];
        }
        return normalized.Trim('/');
    }

    public Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rel = RelativePath(request.ParentPath);
        if (rel is null) return Task.FromResult(new StorageListResult { Entries = [], Complete = true });
        rel = rel.Trim('/');
        var entries = new List<StorageObjectInfo>();
        if (rel.Length == 0)
        {
            entries.Add(DirectoryInfo("movies"));
            entries.Add(FileInfo("README.txt"));
        }
        else if (rel == "movies")
        {
            entries.Add(FileInfo("movies/readme.nfo"));
        }
        return Task.FromResult(new StorageListResult { Entries = entries, Complete = true });
    }

    public Task<StorageObjectInfo> StatAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rel = RelativePath(path);
        if (rel is null) throw PluginErrors.NotFound($"Path '{path}' is not under the configured root.");
        rel = rel.Trim('/');
        if (rel.Length == 0 || rel == "movies") return Task.FromResult(DirectoryInfo(rel));
        if (FileContents.ContainsKey(rel)) return Task.FromResult(FileInfo(rel));
        throw PluginErrors.NotFound($"Path '{path}' does not exist.");
    }

    public Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rel = RelativePath(path)?.Trim('/');
        if (rel is null || !FileContents.TryGetValue(rel, out var content))
            throw PluginErrors.NotFound($"File '{path}' does not exist.");
        var bytes = Encoding.UTF8.GetBytes(content);
        var start = Math.Max(0, offset ?? 0);
        if (start > bytes.Length) start = bytes.Length;
        var count = length is { } l ? (int)Math.Min(l, bytes.Length - start) : bytes.Length - (int)start;
        if (count < 0) count = 0;
        return Task.FromResult<Stream>(new MemoryStream(bytes, (int)start, count, writable: false));
    }

    private StorageObjectInfo DirectoryInfo(string rel) => new()
    {
        Path = FullPath(rel),
        Name = rel.Length == 0 ? "root" : rel.Split('/').Last(),
        IsDirectory = true,
        Size = 0,
        Version = "1",
        StableId = "ro:" + FullPath(rel),
    };

    private StorageObjectInfo FileInfo(string rel)
    {
        var bytes = Encoding.UTF8.GetBytes(FileContents[rel]);
        return new StorageObjectInfo
        {
            Path = FullPath(rel),
            Name = rel.Split('/').Last(),
            IsDirectory = false,
            Size = bytes.Length,
            ModifiedAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Version = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16],
            StableId = "ro:" + FullPath(rel),
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
