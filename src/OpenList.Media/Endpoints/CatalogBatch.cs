using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

internal static class CatalogBatch
{
    internal record Plan(long[] Ids, string Field, string Name, bool Create);
    internal record Row(long Id, string Title, long Revision, long? Before, string? Owner, string Action, long? Link = null);
    internal record Receipt(Plan Plan, long? Target, Row[] Rows, string State);

    internal static void MapCatalogBatch(this RouteGroupBuilder g)
    {
        g.MapPost("/catalog/batch/preview", (Plan plan, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct)
            => Preview(plan, principal.ToUser(), db, ct));
        g.MapPost("/catalog/batch/{token:guid}/{action}", (Guid token, string action, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct)
            => Apply(token, action, principal.ToUser(), db, ct));
    }

    private static async Task<long[]> Resolve(Plan plan, OpenListDbContext db, CancellationToken ct)
    {
        if (plan.Field == "persons")
        {
            var people = await db.MediaPersons.AsNoTracking().Where(x => x.MergedIntoId == null).ToListAsync(ct);
            return people.Where(x => x.Aliases.Append(x.Name).Contains(plan.Name, StringComparer.OrdinalIgnoreCase))
                .Select(x => x.Id).ToArray();
        }
        var name = plan.Name.ToLowerInvariant();
        return plan.Field == "studio"
            ? await db.MediaStudios.Where(x => x.Name.ToLower() == name).Select(x => x.Id).ToArrayAsync(ct)
            : await db.MediaSeries.Where(x => x.Name.ToLower() == name).Select(x => x.Id).ToArrayAsync(ct);
    }

    private static async Task<Row[]> Inspect(Plan plan, long? target, OpenListDbContext db, CancellationToken ct)
    {
        var items = await db.MediaItems.Where(x => plan.Ids.Contains(x.Id)).OrderBy(x => x.Id).ToListAsync(ct);
        var credits = await db.MediaItemPersons.Where(x => plan.Ids.Contains(x.ItemId)).ToListAsync(ct);
        return items.Select(item =>
        {
            var owner = item.FieldOwners.GetValueOrDefault(plan.Field);
            var before = plan.Field switch { "studio" => item.StudioId, "series" => item.SeriesId, _ => null };
            var exists = plan.Field == "persons" ? credits.Any(c => c.ItemId == item.Id && c.PersonId == target)
                : before != null && before == target;
            var action = exists || owner == MediaFieldOwners.Manual ? "skip" : before == null ? "add" : "replace";
            return new Row(item.Id, item.Title, item.Revision, before, owner, action);
        }).ToArray();
    }

    internal static async Task<Resp<object>> Preview(Plan plan, User user, OpenListDbContext db, CancellationToken ct)
    {
        if (!user.IsAdmin()) return Resp<object>.Fail("forbidden",403);
        if (plan.Ids is not { Length: > 0 and <= 200 } || plan.Field is not ("studio" or "series" or "persons")
            || string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 128) return Resp<object>.Fail("invalid selection",400);
        plan = plan with { Name = plan.Name.Trim(), Ids = plan.Ids.Distinct().ToArray() };
        var targets = await Resolve(plan, db, ct);
        if (targets.Length > 1 || (targets.Length == 0) != plan.Create)
            return Resp<object>.Fail("实体不存在、已存在或同名别名冲突，请复核新建选项",409);
        long? target = targets.Length == 0 ? null : targets[0];
        var rows = await Inspect(plan, target, db, ct);
        if (rows.Length != plan.Ids.Length) return Resp<object>.Fail("selection changed",409);
        var token = Guid.NewGuid();
        db.Add(new MediaDecision { UserId = user.Id, RequestId = "catalog:" + token, Input = "catalog-v1",
            Result = JsonSerializer.Serialize(new Receipt(plan, target, rows, "preview")) });
        await db.SaveChangesAsync(ct);
        return Resp<object>.Ok(new { token, rows });
    }

    internal static async Task<Resp<object>> Apply(Guid token, string action, User user, OpenListDbContext db, CancellationToken ct)
    {
        if (!user.IsAdmin()) return Resp<object>.Fail("forbidden",403);
        if (action is not ("confirm" or "undo")) return Resp<object>.Fail("bad action",400);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var key = "catalog:" + token;
        var entry = await db.Set<MediaDecision>().SingleOrDefaultAsync(x => x.UserId == user.Id && x.RequestId == key && x.Input == "catalog-v1", ct);
        if (entry == null) return Resp<object>.Fail("batch not found",404);
        var receipt = JsonSerializer.Deserialize<Receipt>(entry.Result)!;
        if (receipt.State == action) return Resp<object>.Ok(receipt);
        var undo = action == "undo";
        if (receipt.State != (undo ? "confirm" : "preview") ||
            (!undo && entry.CreatedAt.AddMinutes(10) < DateTimeOffset.UtcNow)) return Resp<object>.Fail("expired",409);
        var plan = receipt.Plan;
        var targets = await Resolve(plan, db, ct);
        if (targets.Length > 1 || targets.SingleOrDefault() != (receipt.Target ?? 0)) return Resp<object>.Fail("target changed",409);
        var rows = receipt.Rows;
        if (!undo && !Enumerable.SequenceEqual(rows, await Inspect(plan, receipt.Target, db, ct)))
            return Resp<object>.Fail("selection changed",409);
        var target = receipt.Target;
        if (target == null && rows.Any(r => r.Action != "skip"))
        {
            var now = DateTimeOffset.UtcNow;
            object created = plan.Field switch {
                "persons" => new MediaPerson { Name = plan.Name, CreatedAt = now, UpdatedAt = now },
                "studio" => new MediaStudio { Name = plan.Name, CreatedAt = now },
                _ => new MediaSeries { Name = plan.Name, CreatedAt = now }
            };
            db.Add(created);
            await db.SaveChangesAsync(ct);
            target = (long)db.Entry(created).Property("Id").CurrentValue!;
        }
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.Action == "skip") continue;
            var item = await db.MediaItems.FindAsync([row.Id], ct);
            if (item == null || item.Revision != row.Revision ||
                (undo && (item.FieldOwners.GetValueOrDefault(plan.Field) != MediaFieldOwners.Manual ||
                    (plan.Field == "studio" && item.StudioId != target) || (plan.Field == "series" && item.SeriesId != target))))
            { rows[i] = row with { Action = "skip" }; continue; }
            if (plan.Field == "persons")
            {
                if (undo)
                {
                    var link = await db.MediaItemPersons.SingleOrDefaultAsync(x => x.Id == row.Link && x.ItemId == row.Id &&
                        x.PersonId == target && x.Role == "actor" && x.Character == null && x.Order == 0, ct);
                    if (link == null) { rows[i] = row with { Action = "skip" }; continue; }
                    db.Remove(link);
                }
                else
                {
                    var link = new MediaItemPerson { ItemId = row.Id, PersonId = target!.Value, Role = "actor" };
                    db.Add(link);
                    await db.SaveChangesAsync(ct);
                    row = row with { Link = link.Id };
                }
            }
            else if (plan.Field == "studio") item.StudioId = undo ? row.Before : target;
            else item.SeriesId = undo ? row.Before : target;
            var owners = new Dictionary<string,string>(item.FieldOwners);
            if (undo && row.Owner == null) owners.Remove(plan.Field);
            else owners[plan.Field] = undo ? row.Owner! : MediaFieldOwners.Manual;
            item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
            item.Revision++;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            rows[i] = row with { Revision = item.Revision };
        }
        await db.SaveChangesAsync(ct);
        receipt = receipt with { Target = target, State = action };
        entry.Result = JsonSerializer.Serialize(receipt);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Resp<object>.Ok(receipt);
    }
}
