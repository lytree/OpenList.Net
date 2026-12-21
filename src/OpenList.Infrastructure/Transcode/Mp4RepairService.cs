using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Infrastructure.Services;

namespace OpenList.Infrastructure.Transcode;

/// <summary>只在授权后的本地原画播放请求中使用，下载与 VFS 保留原始字节。</summary>
public sealed class Mp4RepairService(ILogger<Mp4RepairService> log) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 128L << 20 });
    private readonly SemaphoreSlim _scan = new(1);
    private sealed record Source(string Path, long Length, DateTime Modified);
    private static Source Identity(FileStream file) =>
        new(file.Name, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));

    public Task<Stream?> OpenAsync(MountService mount, string path, CancellationToken ct)
    {
        if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            && mount.FindDriverForPath(path) is IFileSystemLocalPath local
            && local.TryGetLocalPath(mount.ToDriverRelativePath(path), out var physical))
            return OpenLocalAsync(physical, ct);
        return Task.FromResult<Stream?>(null);
    }

    internal async Task<Stream?> OpenLocalAsync(string physical, CancellationToken ct)
    {
        FileStream? file = null;
        try
        {
            file = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            var key = Identity(file);
            if (!_cache.TryGetValue(key, out Mp4Timing? patch))
            {
                // 同一视频的并发 Range 只扫描一次，同时限制不同视频的随机读与内存峰值。
                await _scan.WaitAsync(ct);
                try
                {
                    if (!_cache.TryGetValue(key, out patch))
                    {
                        try
                        {
                            patch = await Task.Run(() => Mp4Timing.Inspect(file, ct), ct);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                            or ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
                        {
                            // 不支持的封装也缓存判定，避免每次拖动都重新扫描。临时 I/O 错误不缓存。
                            log.LogDebug(ex, "Unsupported MP4 timing layout");
                            patch = null;
                        }
                        if (Identity(file) != key) return null;
                        _cache.Set(key, patch, new MemoryCacheEntryOptions()
                            .SetSize(1024L + (patch?.Header.Length ?? 0))
                            .SetSlidingExpiration(TimeSpan.FromHours(6)));
                        if (patch != null)
                            log.LogInformation("MP4 playback: restored composition offsets ({Bytes} bytes)", patch.Header.Length);
                    }
                }
                finally { _scan.Release(); }
            }
            if (patch == null) return null;
            var result = new Mp4PlaybackStream(file, patch);
            file = null;
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogDebug(ex, "MP4 timing unavailable, using original stream");
            return null;
        }
        finally { file?.Dispose(); }
    }

    public void Dispose()
    {
        _cache.Dispose();
        _scan.Dispose();
    }
}
