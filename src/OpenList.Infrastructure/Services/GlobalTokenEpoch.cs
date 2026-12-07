using System.Globalization;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// 进程级 + 磁盘持久化的全局 JWT 失效边界。
/// 完整恢复后推进 epoch：所有早于该时刻签发的 token 均失效，包括已被备份删除的用户，
/// 且服务重启或显式配置固定 JwtSecret 也不能让旧 token 复活。
/// 文件位于数据库目录，不属于备份内容；恢复旧备份不会把它回滚。
/// </summary>
public sealed class GlobalTokenEpoch
{
    private readonly string? _file;
    private readonly object _gate = new();
    private DateTime _utc;

    public GlobalTokenEpoch(string? filePath)
    {
        _file = filePath;
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
        var text = File.ReadAllText(filePath).Trim();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
            _utc = new DateTime(ticks, DateTimeKind.Utc);
    }

    public DateTime Utc
    {
        get { lock (_gate) return _utc; }
    }

    public bool IsStale(DateTime issuedAtUtc)
    {
        lock (_gate) return _utc != default && issuedAtUtc.ToUniversalTime() < _utc;
    }

    public void InvalidateAll(DateTimeOffset at)
    {
        // JWT nbf 只有秒级精度，向上取整一秒；与 UserTokenCutoffRegistry 一致，
        // 代价是同一秒内签发的新 token 也可能被判 stale（fail-closed，≤1 秒）。
        var ticks = (at.UtcDateTime.Ticks / TimeSpan.TicksPerSecond + 1) * TimeSpan.TicksPerSecond;
        var cutoff = new DateTime(ticks, DateTimeKind.Utc);
        lock (_gate)
        {
            if (cutoff <= _utc) return;
            _utc = cutoff;
            if (!string.IsNullOrEmpty(_file))
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(_file));
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var temporary = _file + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(temporary, ticks.ToString(CultureInfo.InvariantCulture));
                File.Move(temporary, _file, overwrite: true);
            }
        }
    }
}
