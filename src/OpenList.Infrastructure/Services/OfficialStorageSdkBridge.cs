using OpenList.Core.Drivers;
using OpenList.Core.Drivers.Base;
using OpenList.Core.Models;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;
using OpenList.Vfs;
using System.Net;

namespace OpenList.Infrastructure.Services;

/// <summary>SDK projection of a single already-mounted built-in driver. Never creates another mount or writes credentials.</summary>
public sealed class OfficialStorageSdkBridge : IStoragePlugin
{
    public static IReadOnlyList<string> SupportedDrivers { get; } =
        Array.AsReadOnly(new[] { "Local", "WebDAV", "S3", "FTP", "SFTP", "SMB", "AliyundriveOpen", "115", "PikPak" });
    private readonly MountService _mount;
    private readonly long _id;
    private readonly string _mountPath, _driverName, _configurationIdentity;
    private readonly DriverBase _driver;
    private readonly long _revision;
    private readonly Func<CancellationToken, Task<Storage?>> _current;
    private readonly Func<string, CancellationToken, Task<bool>> _authorize;
    public string InstanceId => $"storage:{_id}";

    public OfficialStorageSdkBridge(MountService mount, Storage storage, long revision,
        Func<CancellationToken, Task<Storage?>> current, Func<string, CancellationToken, Task<bool>> authorize)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(authorize);
        if (!SupportedDrivers.Contains(storage.Driver, StringComparer.OrdinalIgnoreCase) || storage.Disabled || revision <= 0 || storage.Id <= 0)
            throw PluginErrors.NotConfigured("Official storage is not available.");
        _mount = mount;
        _id = storage.Id;
        _mountPath = Canonical(storage.MountPath);
        _driverName = storage.Driver;
        _configurationIdentity = MountService.ConfiguredIdentity(storage.Id, storage.MountPath, storage.Driver, storage.Addition);
        _driver = mount.FindMountedDriver(_mountPath) ?? throw PluginErrors.NotConfigured("Official storage is not mounted.");
        if (!string.Equals(_driver.DriverName, _driverName, StringComparison.OrdinalIgnoreCase) || _driver.System is null)
            throw PluginErrors.Conflict("Official storage driver does not match the configured mount.");
        _revision = revision;
        _current = current;
        _authorize = authorize;
    }

    private void CheckContext(PluginInvocationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.InstanceId != InstanceId || context.ConfigurationRevision != _revision || context.Settings.Count != 0)
            throw PluginErrors.Conflict("Official storage invocation binding changed.");
    }

    private async Task CheckAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = await _current(ct);
        if (current is null || current.Disabled || current.Id != _id ||
            MountService.ConfiguredIdentity(current.Id, current.MountPath, current.Driver, current.Addition) != _configurationIdentity ||
            _mount.UploadIdentity(_mountPath) != _configurationIdentity ||
            !ReferenceEquals(_mount.FindMountedDriver(_mountPath), _driver))
            throw PluginErrors.Conflict("Official storage mount or configuration changed.");
        var absolute = Join(_mountPath, path);
        if (!await _authorize(absolute, ct) || !ReferenceEquals(_mount.FindDriverForPath(absolute), _driver))
            throw PluginErrors.InvalidRequest("Path is outside the authorized mount.");
        if (_driverName.Equals("Local", StringComparison.OrdinalIgnoreCase))
        {
            if (_driver is not IFileSystemLocalPath local || !local.TryMapLocalPath(path, out var physical))
                throw PluginErrors.Unavailable("Local path could not be verified.");
            // Legacy VFS is not a native locked-handle traversal; reject all observed reparse components.
            // Callers still require the existing host path lease and authorization gate.
            for (var p = Path.GetFullPath(physical); p is not null; p = Path.GetDirectoryName(p))
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw PluginErrors.InvalidRequest("Local reparse path is not supported.");
            }
        }
    }

    public async Task<IStorageMountSession> OpenMountAsync(StorageMountRequest request, CancellationToken cancellationToken)
    {
        CheckContext(request.Context);
        var root = Canonical(string.IsNullOrEmpty(request.RootPath) ? "/" : request.RootPath);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Context.CancellationToken, cancellationToken);
        await Safe(async () =>
        {
            await CheckAsync(root, linked.Token);
            if (!_driver.System!.DirectoryExists(new UPath(root))) throw PluginErrors.Unavailable("Storage root cannot be verified.");
            return true;
        });
        return new Session(this, root, request.Context.CancellationToken);
    }

    private static string Canonical(string path)
    {
        if (path == "/") return "/";
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.Length > 4096 ||
            path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) ||
            path.Split('/').Skip(1).Any(x => x is "" or "." or ".."))
            throw PluginErrors.InvalidRequest("Storage path must be canonical.");
        return path;
    }
    private static string Join(string root, string path) => root == "/" ? path : path == "/" ? root : root + path;
    private static string Parent(string path) => path.LastIndexOf('/') <= 0 ? "/" : path[..path.LastIndexOf('/')];
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static async Task<T> Safe<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (PluginException) { throw; }
        catch (OperationCanceledException) { throw PluginErrors.Cancelled(); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { throw PluginErrors.AuthExpired("Official storage authentication failed."); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
        { throw PluginErrors.RateLimited("Official storage rate limited."); }
        catch (Exception) { throw PluginErrors.Unavailable("Official storage result unavailable."); }
    }

    private sealed class Session(OfficialStorageSdkBridge bridge, string root, CancellationToken sessionToken) : IStorageMountSession
    {
        private sealed record Page(string Parent, StorageObjectInfo[] Rows, int Next, bool Complete, DateTimeOffset Expiry);
        private readonly Dictionary<string, Page> _cursors = new(StringComparer.Ordinal);
        private volatile bool _disposed;
        private const int MaxRows = 10000;
        private IFileSystem FileSystem => bridge._driver.System!;
        private async Task Check(string path, CancellationToken ct)
        {
            if (_disposed) throw PluginErrors.Conflict("Storage session is closed.");
            sessionToken.ThrowIfCancellationRequested();
            await bridge.CheckAsync(Join(root, Canonical(path)), ct);
        }

        private async Task<(StorageObjectInfo[] Rows, bool Complete)> ReadDirectory(string path, CancellationToken ct)
        {
            await Check(path, ct);
            var relative = Join(root, path);
            if (!FileSystem.DirectoryExists(new UPath(relative)))
                throw PluginErrors.Unavailable("Directory cannot be verified.");
            var rows = new List<StorageObjectInfo>();
            bool complete = bridge._driverName.Equals("Local", StringComparison.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var count = 0;
            foreach (var item in FileSystem.EnumerateItems(new UPath(relative)))
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MaxRows) { complete = false; break; }
                string logical;
                try
                {
                    var physical = Canonical(item.Path.FullName);
                    if (Parent(physical) != relative || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    { complete = false; continue; }
                    logical = Join(path, "/" + Name(physical));
                    if (!seen.Add(logical)) { complete = false; continue; }
                    await Check(logical, ct);
                }
                catch (PluginException e) when (e.Kind == PluginErrorKind.InvalidRequest)
                { complete = false; continue; }
                rows.Add(new StorageObjectInfo { Path = logical, Name = Name(logical), IsDirectory = item.IsDirectory,
                    Size = item.IsDirectory ? 0 : item.Length, ModifiedAt = item.LastWriteTime == default ? null :
                        new DateTimeOffset(item.LastWriteTime.ToUniversalTime()) });
            }
            await Check(path, ct);
            return (rows.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray(), complete);
        }

        public Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken cancellationToken) => Safe(async () =>
        {
            if (request.Context is { } context) bridge.CheckContext(context);
            var cancellation = request.Context?.CancellationToken ?? default;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken, cancellation);
            var ct = linked.Token;
            var path = Canonical(string.IsNullOrEmpty(request.ParentPath) ? "/" : request.ParentPath);
            await Check(path, ct);
            if (request.Limit is < 1 or > 1000) throw PluginErrors.InvalidRequest("Invalid page limit.");
            Page state;
            if (request.Cursor is { } cursor)
            {
                lock (_cursors)
                {
                    if (!_cursors.Remove(cursor, out var found) || found.Parent != path || found.Expiry < DateTimeOffset.UtcNow)
                        throw PluginErrors.Conflict("Storage cursor expired or does not match this directory.");
                    state = found;
                }
            }
            else
            {
                var result = await ReadDirectory(path, ct);
                state = new(path, result.Rows, 0, result.Complete, DateTimeOffset.UtcNow.AddMinutes(2));
            }
            var rows = state.Rows.Skip(state.Next).Take(request.Limit).ToArray();
            foreach (var row in rows) await Check(row.Path, ct);
            string? next = null;
            int index = state.Next + rows.Length;
            if (index < state.Rows.Length)
            {
                next = Guid.NewGuid().ToString("N");
                lock (_cursors)
                {
                    if (_cursors.Count >= 16) _cursors.Clear();
                    _cursors[next] = state with { Next = index };
                }
            }
            return new StorageListResult { Entries = rows, NextCursor = next, Complete = state.Complete && next is null };
        });

        public Task<StorageObjectInfo> StatAsync(string path, CancellationToken cancellationToken) => Safe(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
            var ct = linked.Token;
            path = Canonical(path);
            await Check(path, ct);
            if (path == "/")
            {
                if (!FileSystem.DirectoryExists(new UPath(root))) throw PluginErrors.Unavailable("Storage root cannot be verified.");
                return new StorageObjectInfo { Path = "/", Name = "", IsDirectory = true };
            }
            var result = await ReadDirectory(Parent(path), ct);
            var row = result.Rows.FirstOrDefault(x => x.Path == path);
            return row ?? throw PluginErrors.Unavailable("Storage object absence is not authoritative.");
        });

        public Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken cancellationToken) => Safe(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
            var ct = linked.Token;
            if (offset is < 0 || length is < 0) throw PluginErrors.InvalidRequest("Invalid read range.");
            var row = await StatAsync(path, ct);
            long start = offset ?? 0;
            if (row.IsDirectory || start > row.Size || (length is long l && l > row.Size - start))
                throw PluginErrors.InvalidRequest("Read range is outside the object.");
            await Check(path, ct);
            Stream? stream = null;
            try
            {
                var relative = Join(root, path);
                var count = length ?? row.Size - start;
                if (count == 0) stream = Stream.Null;
                else if (bridge._driver is IStorageNativeRangeReader native)
                    stream = await native.OpenNativeRangeAsync(relative, start, count, row.Size, ct);
                else if (bridge._driverName.Equals("AliyundriveOpen", StringComparison.OrdinalIgnoreCase) &&
                    bridge._driver is IFileSystemLinkProvider provider &&
                    await provider.GetFileLinkAsync(Join(bridge._mountPath, relative), proxy: true, ct) is { RangeReader: { } range })
                {
                    // Only the provider-owned byte reader is used. Never return URLs or signed credentials.
                    await Check(path, ct);
                    stream = await range(start, count, ct);
                }
                else
                {
                    if (bridge._driverName.Equals("S3", StringComparison.OrdinalIgnoreCase) && row.Size > 16 * 1024 * 1024)
                        throw PluginErrors.NotSupported("Legacy S3 buffers whole objects; a native range reader is required for large objects.");
                    stream = FileSystem.OpenFile(new UPath(relative), FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (start > 0)
                    {
                        if (!stream.CanSeek) throw PluginErrors.NotSupported("Legacy read does not support a nonzero range offset.");
                        stream.Seek(start, SeekOrigin.Begin);
                    }
                }
                await Check(path, ct);
                var bounded = new AuthorizedReadStream(stream, length ?? row.Size - start, token => Check(path, token));
                stream = null;
                return (Stream)bounded;
            }
            finally { if (stream is not null) await stream.DisposeAsync(); }
        });

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            lock (_cursors) _cursors.Clear();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AuthorizedReadStream(Stream source, long remaining, Func<CancellationToken, Task> validate) : Stream
    {
        private long _remaining = remaining;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await validate(cancellationToken);
                int count = (int)Math.Min(buffer.Length, _remaining);
                if (count <= 0) return 0;
                int read = await source.ReadAsync(buffer[..count], cancellationToken);
                await validate(cancellationToken);
                if (read == 0) throw PluginErrors.Unavailable("Official storage stream ended before the requested extent.");
                _remaining -= read;
                return read;
            }
            catch (PluginException) { throw; }
            catch (OperationCanceledException) { throw PluginErrors.Cancelled(); }
            catch (Exception) { throw PluginErrors.Unavailable("Official read failed."); }
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
