using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// 暂存分片与会话清单。提交前持久化状态，重启后只核对不重放。
/// </summary>
public sealed partial class MultipartUploadService : IMultipartUploadService, IDisposable
{
    public const int MinChunkSize = 1024 * 1024;          // 1 MB 最小分片
    public const int DefaultChunkSize = 10 * 1024 * 1024; // 10 MB 默认分片上限（multipart_chunk_size 缺省值）
    public const int WindowSize = 8;                      // 缓冲分片的流控窗口

    /// <summary>会话滑动不活动超时（镜像 Go defaultSessionTTL）。</summary>
    public static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromMinutes(30);
    /// <summary>过期会话回收扫描间隔（镜像 Go gcInterval）。</summary>
    public static readonly TimeSpan DefaultGcInterval = TimeSpan.FromMinutes(1);

    private readonly string _root;
    private readonly MountService? _mounts;
    private readonly long _maxBytes;

    /// <summary>会话不活动超时；仅测试用，默认 <see cref="DefaultSessionTtl"/>。</summary>
    internal TimeSpan SessionTtl { get; set; } = DefaultSessionTtl;
    /// <summary>GC 扫描间隔；仅测试用，默认 <see cref="DefaultGcInterval"/>。</summary>
    internal TimeSpan GcInterval { get; set; } = DefaultGcInterval;

    private readonly IFileSystemService _fs;
    private readonly TimeProvider _time;
    private readonly IServiceScopeFactory? _scopes;
    private readonly ConcurrentDictionary<string, MultipartSession> _sessions = new();
    private readonly object _gcGate = new();
    private bool _gcStarted;
    private ITimer? _gcTimer;
    private bool _disposed;

    /// <summary>
    /// 创建分片上传服务实例。
    /// </summary>
    /// <param name="fs">文件系统服务，用于最终写入分片。</param>
    /// <param name="time">时间源（可选，默认系统时区；用于会话活动时间与 GC 判定）。</param>
    /// <param name="scopes">
    /// 作用域工厂（可选）。用于在 <see cref="CompleteAsync"/> 落盘前重新做一次
    /// 「目标目录可写」授权 —— 本服务是单例，无法直接注入 scoped 的
    /// <see cref="FileAccessService"/>。为 null 时跳过该二次校验（仅供单元测试）。
    /// </param>
    public MultipartUploadService(
        IFileSystemService fs, TimeProvider? time = null, IServiceScopeFactory? scopes = null,
        string? root = null, MountService? mounts = null, long maxBytes = 64L << 30)
    {
        _fs = fs;
        _time = time ?? TimeProvider.System;
        _scopes = scopes;
        _root = Path.GetFullPath(root ?? Path.Combine(Path.GetTempPath(), "openlist-multipart", Guid.NewGuid().ToString("N")));
        _mounts = mounts;
        _maxBytes = maxBytes;
    }

    /// <summary>会话是否属于给定用户（Id 相同）。见 <see cref="IMultipartUploadService.IsOwner"/>。</summary>
    public bool IsOwner(string uploadId, long userId)
        => _sessions.TryGetValue(uploadId, out var s) && s.OwnerId == userId;

    /// <summary>
    /// 启动会话 GC：恢复已确认分片并启动周期回收。
    /// 与 <see cref="InitAsync"/> 内部触发的惰性启动共用一次性门闩，可被多次安全调用
    /// （镜像 Go <c>internal/multipart/session.go</c> 的 StartGC/ensureGC）。
    /// </summary>
    public void StartGc() => EnsureGc();

    /// <summary>恢复会话并启动周期回收。</summary>
    private void EnsureGc()
    {
        lock (_gcGate)
        {
            if (_gcStarted) return;
            Recover();
            Gc();
            _gcStarted = true;
            _gcTimer = _time.CreateTimer(
                _ => { try { Gc(); } catch { /* GC 失败不影响上传 */ } },
                null, GcInterval, GcInterval);
        }
    }

    /// <summary>
    /// 回收超时会话（镜像 Go gc）：把最后活跃时间早于 now - SessionTtl 的会话移除并清理临时目录。
    /// 仅测试用直接调用；生产路径由定时器触发。
    /// </summary>
    internal void Gc()
    {
        var deadline = _time.GetUtcNow() - SessionTtl;
        foreach (var kv in _sessions)
        {
            var s = kv.Value;
            lock (s.Sync)
            {
                if (s.LastActive >= deadline || s.State is "backending" or "pending_verification"
                    || s.Writing.Count != 0 || !_sessions.TryRemove(kv.Key, out _)) continue;
                s.State = "aborted";
                TryCleanup(s);
            }
        }
    }

    /// <summary>当前活跃会话数（仅测试用）。</summary>
    internal int SessionCount => _sessions.Count;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gcTimer?.Dispose();
    }

    /// <summary>
    /// 按所有者、挂载身份、路径、大小和 SHA-256 恢复分片会话。
    /// </summary>
    /// <param name="req">分片上传初始化参数（路径、总大小、分片大小）。</param>
    /// <param name="user">发起上传的用户。</param>
    /// <param name="chunkSizeCeilingBytes">分片大小上限（字节）；缺省用默认 10 MB，镜像 Go multipartChunkSize。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>包含上传会话信息的 <c>MultipartInitResp</c>。</returns>
    public Task<Resp<MultipartInitResp>> InitAsync(MultipartInitRequest req, User user, long? chunkSizeCeilingBytes = null, CancellationToken ct = default)
    {
        EnsureGc();
        if (string.IsNullOrWhiteSpace(req.Path) || req.Size < 0)
            return Task.FromResult(Resp<MultipartInitResp>.Fail("invalid path or size", 400));
        var hash = string.IsNullOrEmpty(req.Sha256) ? null : req.Sha256.ToUpperInvariant();
        if (hash is not null && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
            return Task.FromResult(Resp<MultipartInitResp>.Fail("invalid SHA-256", 400));
        var identity = Identity(req.Path);
        if (!user.IsAdmin() || identity is null)
            return Task.FromResult(Resp<MultipartInitResp>.Fail("upload forbidden", 403));
        var chunkSize = ResolveChunkSize(req.ChunkSize, chunkSizeCeilingBytes);
        var count = req.Size == 0 ? 1 : (req.Size - 1) / chunkSize + 1;
        if (count > 100_000 || req.Size > _maxBytes)
            return Task.FromResult(Resp<MultipartInitResp>.Fail("staging limit exceeded", 507));

        lock (_gcGate)
        {
            long remaining = _maxBytes;
            foreach (var s in _sessions.Values)
            {
                lock (s.Sync)
                {
                    if (s.State == "completed") continue;
                    remaining -= s.Size;
                    if (s.State == "aborted") continue;
                    if (s.OwnerId != user.Id || s.Path != req.Path) continue;
                    if (s.Identity != identity)
                        return Task.FromResult(Resp<MultipartInitResp>.Fail("mount changed; abort old session or wait for expiry", 409));
                    if (hash is not null && s.Sha256 == hash && req.Size == s.Size)
                    {
                        if (s.State == "backending")
                            return Task.FromResult(Resp<MultipartInitResp>.Fail("commit in progress", 409));
                        if (s.State == "receiving") s.Overwrite = req.Overwrite;
                        s.LastActive = _time.GetUtcNow();
                        try { Save(s); }
                        catch (IOException) { return Task.FromResult(Resp<MultipartInitResp>.Fail("staging unavailable", 507)); }
                        return Task.FromResult(Resp<MultipartInitResp>.Ok(ToInitResp(s, true)));
                    }
                    if (s.State is "pending_verification" or "backending")
                        return Task.FromResult(Resp<MultipartInitResp>.Fail("previous upload needs verification", 409));
                }
            }
            if (req.Size > remaining || _sessions.Count >= 4096)
                return Task.FromResult(Resp<MultipartInitResp>.Fail("staging limit exceeded", 507));

            var id = Guid.NewGuid().ToString("N");
            var session = new MultipartSession
            {
                UploadId = id, OwnerId = user.Id, Path = req.Path, Size = req.Size,
                Identity = identity, Sha256 = hash, Overwrite = req.Overwrite,
                ChunkSize = chunkSize, TotalChunks = (int)count, LastActive = _time.GetUtcNow(),
                TempDir = Path.Combine(_root, id),
            };
            try
            {
                Directory.CreateDirectory(session.TempDir);
                Save(session);
            }
            catch (IOException) { return Task.FromResult(Resp<MultipartInitResp>.Fail("staging unavailable", 507)); }
            _sessions[id] = session;
            return Task.FromResult(Resp<MultipartInitResp>.Ok(ToInitResp(session, false)));
        }
    }

    /// <summary>
    /// 解析生效的分片大小。镜像 Go <c>server/handles/multipart.go</c> 的 multipartChunkSize：
    /// 管理员设置的 <c>multipart_chunk_size</c>（MB，此处已换算为字节）为上界，且不低于 1 MB；
    /// 客户端可请求更小分片，但永远不允许更大 —— 服务端每会话缓冲一个分片窗口，
    /// 无上限的客户端建议会直接转化为服务端磁盘占用。
    /// </summary>
    public static long ResolveChunkSize(long requested, long? ceilingBytes)
    {
        var ceiling = ceilingBytes ?? DefaultChunkSize;
        if (ceiling < MinChunkSize) ceiling = MinChunkSize;
        var size = ceiling;
        if (requested > 0 && requested < ceiling)
            size = Math.Max(requested, MinChunkSize);
        return size;
    }

    /// <summary>
    /// 上传单个分片：写入临时文件并登记已收到的分片编号。受缓冲窗口流控（满则返回 429）。
    /// </summary>
    /// <remarks>
    /// 读取请求体必须是异步的：body 在 Kestrel 下是 <c>RateLimitedReadStream</c> 包装的请求流，
    /// 同步 Read 会触发 Kestrel 的 AllowSynchronousIO 异常。因此校验（持锁）→ 异步拷贝（不持锁）
    /// → 登记（持锁）三段式：拷贝期间不占用会话锁，避免并发分片互相阻塞。
    /// </remarks>
    /// <param name="uploadId">上传会话 ID。</param>
    /// <param name="chunkIndex">分片在文件中的序号（从 0 开始）。</param>
    /// <param name="body">分片内容流。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>当前上传快照；会话不存在、窗口已满或分片越界时返回对应错误。</returns>
    public async Task<Resp<MultipartSnapshot>> UploadChunkAsync(string uploadId, int chunkIndex, Stream body, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return Resp<MultipartSnapshot>.Fail("session not found", RespCodes.NotFound);

        lock (session.Sync)
        {
            if (session.State == "completed") return Resp<MultipartSnapshot>.Ok(ToSnapshot(session));
            if (session.State != "receiving" || chunkIndex < 0 || chunkIndex >= session.TotalChunks)
                return Resp<MultipartSnapshot>.Fail("invalid chunk or state", 409);
            if (session.Identity != Identity(session.Path)) return Resp<MultipartSnapshot>.Fail("mount changed", 403);
            if (session.Received.Contains(chunkIndex)) return Resp<MultipartSnapshot>.Ok(ToSnapshot(session));
            if ((chunkIndex != session.Frontier && session.Received.Count - session.Frontier >= WindowSize)
                || session.Writing.Count >= WindowSize || !session.Writing.Add(chunkIndex))
                return Resp<MultipartSnapshot>.Fail("upload window full", 429);
        }

        var part = PartFile(session, chunkIndex);
        var temp = part + ".tmp";
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var length = LengthOf(session, chunkIndex);
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long written = 0;
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) != 0)
                {
                    if ((written += n) > length) return Resp<MultipartSnapshot>.Fail("chunk too large", 400);
                    digest.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                if (written != length) return Resp<MultipartSnapshot>.Fail("incomplete chunk", 400);
                output.Flush(true);
            }
            lock (session.Sync)
            {
                if (session.State != "receiving") return Resp<MultipartSnapshot>.Fail("session closed", 409);
                File.Move(temp, part, true);
                session.Hashes[chunkIndex] = Convert.ToHexString(digest.GetHashAndReset());
                session.LastActive = _time.GetUtcNow();
                try { Save(session); }
                catch { session.Hashes.Remove(chunkIndex); throw; }
                session.Received.Add(chunkIndex);
                session.ReceivedBytes += length;
                session.RecomputeFrontier();
                return Resp<MultipartSnapshot>.Ok(ToSnapshot(session));
            }
        }
        catch (IOException) { return Resp<MultipartSnapshot>.Fail("staging write failed", 507); }
        finally
        {
            TryDeleteQuietly(temp);
            lock (session.Sync)
            {
                session.Writing.Remove(chunkIndex);
                if (session.State == "aborted" && session.Writing.Count == 0) TryCleanup(session);
            }
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); } catch { /* 尽力而为 */ }
    }

    /// <summary>
    /// 查询上传会话的当前状态。
    /// </summary>
    public Task<Resp<MultipartSnapshot>> StatusAsync(string uploadId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return Task.FromResult(Resp<MultipartSnapshot>.Fail("session not found", RespCodes.NotFound));
        lock (session.Sync)
        {
            var now = _time.GetUtcNow();
            var persist = now - session.LastActive >= TimeSpan.FromSeconds(30);
            session.LastActive = now;
            if (persist && session.State == "receiving") Save(session);
            return Task.FromResult(Resp<MultipartSnapshot>.Ok(ToSnapshot(session)));
        }
    }

    /// <summary>
    /// 完成上传：确认分片齐全后，把临时分片按顺序合并成一个流并写入存储。
    /// </summary>
    /// <param name="uploadId">上传会话 ID。</param>
    /// <param name="user">发起上传的用户。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>成功返回完成快照；分片不全或写入失败时返回错误并置为可重试状态。</returns>
    public async Task<Resp<MultipartSnapshot>> CompleteAsync(string uploadId, User user, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return Resp<MultipartSnapshot>.Fail("session not found", RespCodes.NotFound);
        // 会话归属：非本人一律按「不存在」处理，避免跨用户完成别人正在进行的上传。
        if (session.OwnerId != user.Id)
            return Resp<MultipartSnapshot>.Fail("session not found", RespCodes.NotFound);

        bool reconcile;
        lock (_gcGate)
        lock (session.Sync)
        {
            if (session.State == "completed") return Resp<MultipartSnapshot>.Ok(ToSnapshot(session));
            reconcile = session.State == "pending_verification";
            if (_sessions.Values.Any(other => other != session &&
                other.Path.Equals(session.Path, StringComparison.OrdinalIgnoreCase) &&
                other.State is "backending" or "pending_verification"))
                return Resp<MultipartSnapshot>.Fail("previous upload needs verification", 409);
            if (!reconcile && (session.State != "receiving" || session.Writing.Count != 0))
                return Resp<MultipartSnapshot>.Fail("session busy or closed", 409);
            if (!reconcile && session.Received.Count != session.TotalChunks)
                return Resp<MultipartSnapshot>.Fail("incomplete upload", 400);
            session.State = "backending";
            session.LastActive = _time.GetUtcNow();
        }
        var uncertain = reconcile;
        try
        {
            if (!user.IsAdmin() || session.Identity != Identity(session.Path)
                || !await CanWriteTargetAsync(user, session.Path, ct))
                return Resp<MultipartSnapshot>.Fail("permission or mount changed", 403);

            if (reconcile)
            {
                if (!await TargetMatchesAsync(session, ct))
                    return Resp<MultipartSnapshot>.Fail("pending_verification", 409);
            }
            else
            {
                var hash = await ValidatePartsAsync(session, ct);
                if (hash is null) return Resp<MultipartSnapshot>.Fail("chunk checksum mismatch", 409);
                if (session.Sha256 is not null && session.Sha256 != hash)
                {
                    // 每片与落盘时一致，但组合内容与声明不符，不能再沿用这些确认记录。
                    lock (session.Sync)
                    {
                        session.Hashes.Clear();
                        session.Received.Clear();
                        session.ReceivedBytes = session.Frontier = 0;
                    }
                    return Resp<MultipartSnapshot>.Fail("source checksum mismatch", 409);
                }
                if (Identity(session.Path) != session.Identity)
                    return Resp<MultipartSnapshot>.Fail("mount changed", 403);
                if (!session.Overwrite && _mounts?.Root.FileExists(new OpenList.Vfs.UPath(session.Path)) == true)
                    return Resp<MultipartSnapshot>.Fail("target exists", 409);
                lock (session.Sync)
                {
                    session.Sha256 = hash;
                    Save(session);
                }
                uncertain = true;
                using var combined = new MultiStream(Enumerable.Range(0, session.TotalChunks)
                    .Select(i => File.OpenRead(PartFile(session, i))));
                var result = await WriteTargetAsync(session, combined, user, ct);
                if (result.Code != 200) return Resp<MultipartSnapshot>.Fail("pending_verification", 409);
            }

            lock (session.Sync)
            {
                session.State = "completed";
                session.StorageProgress = 100;
                session.Error = null;
                session.LastActive = _time.GetUtcNow();
                Save(session);
                foreach (var index in session.Received) TryDeleteQuietly(PartFile(session, index));
                return Resp<MultipartSnapshot>.Ok(ToSnapshot(session));
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Resp<MultipartSnapshot>.Fail(uncertain ? "pending_verification" : "staging read failed", 409);
        }
        finally
        {
            lock (session.Sync)
            {
                if (session.State == "backending")
                {
                    session.State = uncertain ? "pending_verification" : "receiving";
                    session.Error = uncertain ? "pending_verification" : null;
                    Save(session);
                }
            }
        }
    }

    /// <summary>
    /// 目标文件父目录是否可写。经独立作用域解析 scoped 的 <see cref="FileAccessService"/>，
    /// 避免单例服务持有 scoped 依赖；未配置作用域工厂（单元测试）时放行。
    /// </summary>
    private async Task<bool> CanWriteTargetAsync(User user, string targetPath, CancellationToken ct)
    {
        if (_scopes is null) return true;
        using var scope = _scopes.CreateScope();
        var access = scope.ServiceProvider.GetService<FileAccessService>();
        if (access is null) return true;
        var decision = await access.AuthorizeAsync(
            user, MetaAccess.Parent(targetPath), FileOperation.ContentWrite, null, ct);
        return decision.Allowed;
    }

    /// <summary>
    /// 中止上传会话并清理临时分片文件。
    /// </summary>
    public Task<Resp> AbortAsync(string uploadId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return Task.FromResult(Resp.Fail("session not found", 404));
        lock (session.Sync)
        {
            if (session.State == "backending") return Task.FromResult(Resp.Fail("commit in progress", 409));
            _sessions.TryRemove(uploadId, out _);
            session.State = "aborted";
            if (session.Writing.Count == 0) TryCleanup(session);
        }
        return Task.FromResult(Resp.Ok());
    }

    // --- 辅助方法 ---

    /// <summary>分片在临时目录中的落盘路径。</summary>
    private static string PartFile(MultipartSession s, int index) =>
        Path.Combine(s.TempDir, $"{index}.part");

    /// <summary>尽力删除会话临时目录（忽略删除失败）。</summary>
    private static void TryCleanup(MultipartSession s)
    {
        try
        {
            if (Directory.Exists(s.TempDir)) Directory.Delete(s.TempDir, recursive: true);
        }
        catch { /* 尽力而为 */ }
    }

    /// <summary>将会话内部状态转换为对外快照。</summary>
    private static MultipartSnapshot ToSnapshot(MultipartSession s) => new()
    {
        UploadId = s.UploadId,
        State = s.State,
        Attempt = s.Attempt,
        Path = s.Path,
        Size = s.Size,
        ChunkSize = s.ChunkSize,
        TotalChunks = s.TotalChunks,
        Received = ToRanges(s.Received),
        ReceivedBytes = s.ReceivedBytes,
        Frontier = s.Frontier,
        StorageProgress = s.StorageProgress,
        Error = s.Error,
    };

    /// <summary>转换为带断点续传标记的初始化响应。</summary>
    private static MultipartInitResp ToInitResp(MultipartSession s, bool resumed) => new()
    {
        UploadId = s.UploadId,
        State = s.State,
        Attempt = s.Attempt,
        Path = s.Path,
        Size = s.Size,
        ChunkSize = s.ChunkSize,
        TotalChunks = s.TotalChunks,
        Received = ToRanges(s.Received),
        ReceivedBytes = s.ReceivedBytes,
        Frontier = s.Frontier,
        StorageProgress = s.StorageProgress,
        Error = s.Error,
        Resumed = resumed,
    };

    /// <summary>把已收到的分片编号集合压缩为包含式区间 [lo, hi] 列表。</summary>
    private static List<int[]> ToRanges(SortedSet<int> received)
    {
        var ranges = new List<int[]>();
        int? start = null, prev = null;
        foreach (var idx in received)
        {
            if (start is null) { start = idx; prev = idx; continue; }
            if (idx == prev + 1) { prev = idx; continue; }
            ranges.Add([start.Value, prev!.Value]);
            start = idx; prev = idx;
        }
        if (start is not null) ranges.Add([start.Value, prev!.Value]);
        return ranges;
    }

    /// <summary>单个分片上传会话的内部状态。</summary>
    private sealed class MultipartSession
    {
        public readonly object Sync = new();
        public string UploadId { get; init; } = "";
        /// <summary>会话创建者；chunk / status / complete / abort 都要校验归属。</summary>
        public long OwnerId { get; init; }
        public string Path { get; init; } = "";
        public long Size { get; init; }
        public long ChunkSize { get; init; }
        public int TotalChunks { get; init; }
        [JsonIgnore] public string TempDir { get; set; } = "";
        public string Identity { get; init; } = "";
        public string? Sha256 { get; set; }
        public bool Overwrite { get; set; }
        public Dictionary<int, string> Hashes { get; init; } = new();
        [JsonIgnore] public HashSet<int> Writing { get; } = new();
        public string State { get; set; } = "receiving";
        public int Attempt { get; set; } = 1;
        [JsonIgnore] public SortedSet<int> Received { get; } = new();
        public long ReceivedBytes { get; set; }
        public int Frontier { get; set; }
        public int StorageProgress { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset LastActive { get; set; }

        /// <summary>重算连续前沿（从 0 开始第一个缺失的分片编号）。</summary>
        public void RecomputeFrontier()
        {
            while (Received.Contains(Frontier)) Frontier++;
        }
    }

    /// <summary>按顺序把多个子流拼接为单一可读流。</summary>
    private sealed class MultiStream : Stream
    {
        private readonly IEnumerator<Stream> _parts;
        private Stream? _current;
        private bool _disposed;

        public MultiStream(IEnumerable<Stream> parts)
        {
            _parts = parts.GetEnumerator();
            Advance();
        }

        /// <summary>前移到底下一个子流；返回 false 表示已无更多子流。</summary>
        private bool Advance()
        {
            _current?.Dispose();
            if (!_parts.MoveNext()) { _current = null; return false; }
            _current = _parts.Current;
            return true;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_current is null) return 0;
            var n = _current.Read(buffer, offset, count);
            if (n > 0) return n;
            return Advance() ? Read(buffer, offset, count) : 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            if (disposing) { _current?.Dispose(); _parts.Dispose(); }
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
