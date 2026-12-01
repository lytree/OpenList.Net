using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 创作者身份治理实现：别名与合并。
/// <para>
/// 合并的三件事：把来源的条目关联迁到目标（同条目同角色去重）、把来源姓名与别名
/// 记进目标别名、把来源的「关注」迁移或清理。来源行保留并写入
/// <see cref="MediaPerson.MergedIntoId"/>，这样旧 id 的深链与外部引用仍然可用。
/// </para>
/// </summary>
public sealed class MediaPersonService : IMediaPersonService
{
    /// <summary>别名数量上限（防止误粘贴超长清单）。</summary>
    private const int MaxAliases = 50;
    /// <summary>单个别名长度上限。</summary>
    private const int AliasMaxLength = 256;
    /// <summary>合并链的最大解析深度（数据异常时不至于死循环）。</summary>
    private const int MaxMergeHops = 16;

    private readonly OpenListDbContext _db;
    private readonly TimeProvider _time;

    /// <summary>创建人物治理服务实例。</summary>
    public MediaPersonService(OpenListDbContext db, TimeProvider? time = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Resp<MediaPerson>> SetAliasesAsync(
        long personId, IReadOnlyList<string> aliases, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaPerson>.Fail("permission denied", 403);

        var person = await ResolveEntityAsync(personId, ct);
        if (person is null) return Resp<MediaPerson>.Fail("person not found", RespCodes.NotFound);

        var normalized = new List<string>();
        foreach (var raw in aliases)
        {
            var alias = (raw ?? string.Empty).Trim();
            if (alias.Length == 0) continue;
            if (alias.Length > AliasMaxLength)
                return Resp<MediaPerson>.Fail($"alias must be at most {AliasMaxLength} characters", RespCodes.BadRequest);
            if (string.Equals(alias, person.Name, StringComparison.OrdinalIgnoreCase)) continue;
            normalized.Add(alias);
        }
        if (normalized.Count > MaxAliases)
            return Resp<MediaPerson>.Fail($"at most {MaxAliases} aliases", RespCodes.BadRequest);

        person.SetAliases(normalized);
        person.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        return Resp<MediaPerson>.Ok(person);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaPerson>> MergeAsync(
        long targetId, long sourceId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaPerson>.Fail("permission denied", 403);
        if (targetId == sourceId)
            return Resp<MediaPerson>.Fail("cannot merge a person into itself", RespCodes.BadRequest);

        var target = await ResolveEntityAsync(targetId, ct);
        var source = await _db.MediaPersons.FirstOrDefaultAsync(p => p.Id == sourceId, ct);
        if (target is null || source is null)
            return Resp<MediaPerson>.Fail("person not found", RespCodes.NotFound);
        if (source.MergedIntoId is not null)
            return Resp<MediaPerson>.Fail("source person is already merged", RespCodes.BadRequest);

        // 关联迁移：同条目同角色在目标上已存在时删来源那条，否则改指向目标。
        var sourceLinks = await _db.MediaItemPersons.Where(r => r.PersonId == source.Id).ToListAsync(ct);
        var targetLinks = await _db.MediaItemPersons.Where(r => r.PersonId == target.Id).ToListAsync(ct);
        var existing = targetLinks
            .Select(r => (r.ItemId, r.Role))
            .ToHashSet();
        foreach (var link in sourceLinks)
        {
            if (existing.Contains((link.ItemId, link.Role)))
            {
                _db.MediaItemPersons.Remove(link);
            }
            else
            {
                link.PersonId = target.Id;
                existing.Add((link.ItemId, link.Role));
            }
        }

        // 身份补齐：目标缺 TMDB id / 头像时沿用来源的（不覆盖已有值）。
        if (string.IsNullOrWhiteSpace(target.TmdbId) && !string.IsNullOrWhiteSpace(source.TmdbId))
            target.TmdbId = source.TmdbId;
        if (string.IsNullOrWhiteSpace(target.ProfilePath) && !string.IsNullOrWhiteSpace(source.ProfilePath))
            target.ProfilePath = source.ProfilePath;

        // 来源的名字本身就是最有价值的别名，连同它已有的别名一起并入目标。
        target.AliasesJson = MediaAliases.Merge(
            target.Aliases,
            source.Aliases.Append(source.Name),
            target.Name);

        await MoveFollowAsync(source, target.Id, ct);

        var now = _time.GetUtcNow();
        source.MergedIntoId = target.Id;
        source.UpdatedAt = now;
        target.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return Resp<MediaPerson>.Ok(target);
    }

    /// <summary>
    /// 沿合并链解析到最终的人物行（不跟踪，用于只读路径）。
    /// 数据异常形成环时在 <see cref="MaxMergeHops"/> 后停下并返回 nullptr。
    /// </summary>
    internal static async Task<MediaPerson?> ResolveAsync(
        OpenListDbContext db, long personId, CancellationToken ct)
    {
        var person = await db.MediaPersons.AsNoTracking().FirstOrDefaultAsync(p => p.Id == personId, ct);
        var hops = 0;
        while (person?.MergedIntoId is long next && hops++ < MaxMergeHops)
            person = await db.MediaPersons.AsNoTracking().FirstOrDefaultAsync(p => p.Id == next, ct);
        return person;
    }

    /// <summary>解析到最终人物（跟踪态，用于写操作）；已合并的来源会返回目标行。</summary>
    private async Task<MediaPerson?> ResolveEntityAsync(long personId, CancellationToken ct)
    {
        var person = await _db.MediaPersons.FirstOrDefaultAsync(p => p.Id == personId, ct);
        var hops = 0;
        while (person?.MergedIntoId is long next && hops++ < MaxMergeHops)
            person = await _db.MediaPersons.FirstOrDefaultAsync(p => p.Id == next, ct);
        return person;
    }

    /// <summary>
    /// 迁移关注：目标没被关注时把关注行改指向目标并同步更新流条目；
    /// 目标已被关注时清理来源的关注行与更新流（两边作品在目标侧会重新拉一遍）。
    /// </summary>
    private async Task MoveFollowAsync(MediaPerson source, long targetId, CancellationToken ct)
    {
        var sourceFollow = await _db.MediaFollows.FirstOrDefaultAsync(f => f.PersonId == source.Id, ct);
        if (sourceFollow is null) return;

        var targetFollow = await _db.MediaFollows.FirstOrDefaultAsync(f => f.PersonId == targetId, ct);
        var entries = await _db.MediaFollowEntries
            .Where(e => e.FollowId == sourceFollow.Id)
            .ToListAsync(ct);

        if (targetFollow is null)
        {
            sourceFollow.PersonId = targetId;
            foreach (var entry in entries) entry.PersonId = targetId;
        }
        else
        {
            _db.MediaFollowEntries.RemoveRange(entries);
            _db.MediaFollows.Remove(sourceFollow);
        }
    }
}
