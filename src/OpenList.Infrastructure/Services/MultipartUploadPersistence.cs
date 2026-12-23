using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Core.Models;
using OpenList.Vfs;

namespace OpenList.Infrastructure.Services;

public sealed partial class MultipartUploadService
{
    private string? Identity(string path) => _mounts is null ? "standalone"
        : _mounts.CanUpload(path) ? _mounts.UploadIdentity(path) : null;

    private static long LengthOf(MultipartSession s, int index) =>
        Math.Min(s.ChunkSize, s.Size - index * s.ChunkSize);

    private static void Save(MultipartSession s)
    {
        var path = Path.Combine(s.TempDir, "session.json");
        using (var output = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, s);
            output.Flush(true);
        }
        File.Move(path + ".new", path, true);
    }

    private void Recover()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var directory in new DirectoryInfo(_root).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(directory.Name, "N", out _) || directory.LinkTarget is not null) continue;
            try
            {
                var manifest = Path.Combine(directory.FullName, "session.json");
                if (!File.Exists(manifest)) continue;
                var s = JsonSerializer.Deserialize<MultipartSession>(File.ReadAllBytes(manifest));
                if (s is null || s.UploadId != directory.Name || s.Size < 0 || s.OwnerId <= 0 ||
                    s.ChunkSize < MinChunkSize || s.TotalChunks is < 1 or > 100_000 ||
                    s.TotalChunks != (s.Size == 0 ? 1 : (s.Size - 1) / s.ChunkSize + 1) ||
                    s.Hashes is null || s.Hashes.Keys.Any(i => i < 0 || i >= s.TotalChunks) ||
                    string.IsNullOrEmpty(s.Path) || string.IsNullOrEmpty(s.Identity)) continue;
                s.TempDir = directory.FullName;
                if (s.State == "backending") s.State = "pending_verification";
                if (s.State is not ("pending_verification" or "completed" or "receiving")) continue;
                if (s.State != "pending_verification" && s.LastActive < _time.GetUtcNow() - SessionTtl)
                {
                    TryCleanup(s);
                    continue;
                }
                if (s.State == "receiving")
                {
                    if (s.Sha256 is null)
                    {
                        // 旧客户端没有文件身份，保留到 TTL，但不允许复用。
                        s.State = "aborted";
                    }
                    else
                    {
                        foreach (var (index, digest) in s.Hashes.ToArray())
                        {
                            if (!PartMatches(s, index, digest)) s.Hashes.Remove(index);
                        }
                        Save(s);
                    }
                }
                s.Received.UnionWith(s.Hashes.Keys);
                s.ReceivedBytes = s.Received.Sum(i => LengthOf(s, i));
                s.Frontier = 0;
                s.RecomputeFrontier();
                _sessions[s.UploadId] = s;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 清单不明时保留现场，避免影响其他会话。
            }
        }
    }

    private static bool PartMatches(MultipartSession s, int index, string expected)
    {
        var file = new FileInfo(PartFile(s, index));
        if (!file.Exists || file.LinkTarget is not null || file.Length != LengthOf(s, index)) return false;
        using var input = file.OpenRead();
        return Convert.ToHexString(SHA256.HashData(input)) == expected;
    }

    private static async Task<string?> ValidatePartsAsync(MultipartSession s, CancellationToken ct)
    {
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var chunk = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (var i = 0; i < s.TotalChunks; i++)
        {
            var file = new FileInfo(PartFile(s, i));
            if (file.Exists && file.LinkTarget is null && file.Length == LengthOf(s, i))
            {
                await using var input = file.OpenRead();
                int n;
                while ((n = await input.ReadAsync(buffer, ct)) > 0)
                {
                    whole.AppendData(buffer, 0, n);
                    chunk.AppendData(buffer, 0, n);
                }
                if (Convert.ToHexString(chunk.GetHashAndReset()) == s.Hashes[i]) continue;
            }
            lock (s.Sync)
            {
                s.Hashes.Remove(i);
                s.Received.Remove(i);
                s.ReceivedBytes -= LengthOf(s, i);
                s.Frontier = i;
            }
            return null;
        }
        return Convert.ToHexString(whole.GetHashAndReset());
    }

    private async Task<bool> TargetMatchesAsync(MultipartSession s, CancellationToken ct)
    {
        if (_mounts is null || s.Sha256 is null) return false;
        var target = new UPath(s.Path);
        if (!_mounts.Root.FileExists(target) || _mounts.Root.GetFileEntry(target).Length != s.Size) return false;
        await using var input = _mounts.Root.OpenFile(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct)) == s.Sha256;
    }

    private async Task<Resp> WriteTargetAsync(MultipartSession s, Stream input, User user, CancellationToken ct)
    {
        if (_mounts is null || _mounts.FindDriverForPath(s.Path) is not OpenList.Core.Drivers.IFileSystemLocalPath local)
            return await _fs.PutStreamAsync(s.Path, input, user, ct);

        var path = new UPath(s.Path);
        var parent = path.GetDirectory();
        if (!_mounts.Root.DirectoryExists(parent)) _mounts.Root.CreateDirectory(parent);
        // 同目录暂存后再改名，避免中断时破坏原文件。
        var temp = parent / (".openlist-" + s.UploadId + ".tmp");
        var relative = _mounts.ToDriverRelativePath(temp.FullName);
        if (Identity(s.Path) != s.Identity) return Resp.Fail("mount changed", 409);
        await using (var output = _mounts.Root.OpenFile(temp, FileMode.CreateNew, FileAccess.Write))
        {
            await input.CopyToAsync(output, ct);
            await output.FlushAsync(ct);
        }
        if (Identity(s.Path) != s.Identity || !local.TryGetLocalPath(relative, out var staged))
            return Resp.Fail("mount changed", 409);
        File.Move(staged, Path.Combine(Path.GetDirectoryName(staged)!, path.GetName()), s.Overwrite);
        return Resp.Ok();
    }
}
