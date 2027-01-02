using System.IO.Enumeration;
using System.Text.Json.Serialization;
using OpenList.Core.Drivers;
using OpenList.Core.Drivers.Base;
using OpenList.Infrastructure.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Storage;
using OpenList.Vfs;

namespace OpenList.Server.Services;

public sealed class PluginStorageDriver(PluginStorageProvider provider) : DriverBase, IFileSystemUploader
{
    public static void Register(MountService mounts, PluginHost host)
    {
        foreach (var id in host.StorageProviders.Keys)
            mounts.RegisterProvider("plugin:" + id, () =>
                host.TryGetStorageProvider(id, out var current) ? new PluginStorageDriver(current) : null);
    }

    private sealed class Settings
    {
        [JsonPropertyName("instance_id")] public string Instance { get; set; } = "default";
        [JsonPropertyName("root_folder_path")] public string Root { get; set; } = "/";
    }

    public override string DriverName => "plugin:" + provider.ProviderId;
    public override bool IsCloudDriver => true;
    public override bool OnlyProxy => true;
    public override bool NoCache => true;
    public override bool ReadOnly => System is PluginFileSystem fs && !fs.Writable;
    public override string DefaultRoot => "/";
    public override IEnumerable<DriverItemAttributes> ConfigItems =>
    [
        new() { Name = "instance_id", Default = "default", Required = true, Help = "Plugin settings instance" },
        new() { Name = "root_folder_path", Default = "/", Required = true }
    ];

    public override async Task InitAsync(DriverConfig config, CancellationToken ct = default)
    {
        var settings = config.GetAddition<Settings>();
        var root = new UPath("/" + settings.Root.Trim('/')).ToString();
        var session = await provider.OpenMountAsync(settings.Instance, root, ct);
        System = new PluginFileSystem(session, root.TrimEnd('/'));
    }

    public Task PutAsync(string path, Stream stream, CancellationToken ct = default) =>
        ((PluginFileSystem)System!).UploadAsync(new UPath("/" + path.TrimStart('/')), stream, ct);

    public Task PutFormAsync(string path, Stream stream, string fileName, CancellationToken ct = default)
        => PutAsync(path, stream, ct);
}

internal sealed class PluginFileSystem(IStorageMountSession session, string root) : OpenList.Vfs.FileSystem
{
    private int _closed;
    public bool Writable => session is IStorageWriteSession;
    private string Remote(UPath path) => root + "/" + path.ToString().TrimStart('/');
    private StorageObjectInfo? Stat(UPath path)
    {
        try { return session.StatAsync(Remote(path), CancellationToken.None).GetAwaiter().GetResult(); }
        catch (PluginException ex) when (ex.Kind == PluginErrorKind.NotFound) { return null; }
    }

    protected override bool DirectoryExistsImpl(UPath path) => Stat(path)?.IsDirectory == true;
    protected override bool FileExistsImpl(UPath path) => Stat(path)?.IsDirectory == false;
    protected override long GetFileLengthImpl(UPath path) => Stat(path)?.Size ?? throw new FileNotFoundException();
    protected override DateTime GetLastWriteTimeImpl(UPath path) => Stat(path)?.ModifiedAt?.UtcDateTime ?? DateTime.UnixEpoch;
    protected override void CreateDirectoryImpl(UPath path) => throw new NotSupportedException();
    protected override void DeleteDirectoryImpl(UPath path, bool isRecursive) => throw new NotSupportedException();
    protected override void DeleteFileImpl(UPath path) => throw new NotSupportedException();
    protected override void SetLastWriteTimeImpl(UPath path, DateTime time) => throw new NotSupportedException();
    protected override Stream OpenFileImpl(UPath path, FileMode mode, FileAccess access, FileShare share)
    {
        if (mode != FileMode.Open || access != FileAccess.Read) throw new NotSupportedException();
        return session.OpenReadAsync(Remote(path), null, null, CancellationToken.None).GetAwaiter().GetResult();
    }

    protected override IEnumerable<UPath> EnumeratePathsImpl(UPath path, string searchPattern,
        SearchDepth searchOption, SearchTarget searchTarget)
    {
        var pending = new Stack<UPath>();
        pending.Push(path);
        while (pending.TryPop(out var parent))
        {
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var page = session.ListAsync(new StorageListRequest { ParentPath = Remote(parent), Cursor = cursor },
                    CancellationToken.None).GetAwaiter().GetResult();
                foreach (var entry in page.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name) || entry.Name is "." or ".." ||
                        entry.Name.IndexOfAny(['/', '\\', '\0']) >= 0 || !names.Add(entry.Name))
                        throw new IOException("Invalid or duplicate storage entry");
                    var child = parent / entry.Name;
                    if (entry.IsDirectory && searchOption == SearchDepth.AllDirectories) pending.Push(child);
                    if (searchTarget == SearchTarget.File && entry.IsDirectory ||
                        searchTarget == SearchTarget.Directory && !entry.IsDirectory) continue;
                    if (FileSystemName.MatchesSimpleExpression(searchPattern, entry.Name, ignoreCase: false)) yield return child;
                }
                cursor = string.IsNullOrEmpty(page.NextCursor) ? null : page.NextCursor;
                if (cursor is null ? !page.Complete : !cursors.Add(cursor) || cursors.Count > 10000)
                    throw new IOException("Incomplete or repeating directory listing");
            } while (cursor != null);
        }
    }

    public async Task UploadAsync(UPath path, Stream stream, CancellationToken ct)
    {
        if (session is not IStorageWriteSession writer) throw new NotSupportedException();
        var result = await writer.WriteAsync(new StorageWriteRequest
        {
            Path = Remote(path), Content = stream, Mode = StorageWriteMode.CreateOnly,
            Length = stream.CanSeek ? stream.Length - stream.Position : null
        }, ct);
        if (result.Outcome != StorageWriteOutcome.Created) throw new IOException($"Upload failed: {result.Outcome}");
    }

    protected override void MoveDirectoryImpl(UPath srcPath, UPath destPath) => MoveFileImpl(srcPath, destPath);

    protected override void MoveFileImpl(UPath srcPath, UPath destPath)
    {
        if (session is not IStorageMoveSession mover) throw new NotSupportedException();
        var result = mover.MoveAsync(new StorageMoveRequest
        {
            SourcePath = Remote(srcPath), DestinationPath = Remote(destPath)
        }, CancellationToken.None).GetAwaiter().GetResult();
        if (!result.Moved) throw new IOException("Storage move failed");
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose();
    }
}
