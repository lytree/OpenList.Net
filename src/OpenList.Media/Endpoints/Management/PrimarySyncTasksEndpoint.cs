using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static class PrimarySyncTasksEndpoint
{
    private static readonly string[] Kinds = ["nfo", "poster", "backdrop"];
    private static readonly string[] States = ["pending", "success", "verified_content", "retained", "superseded",
        "unknown", "conflict", "offline", "read_only", "rate_limited"];

    // Numeric internal revisions and version presence are useful to the operator. External
    // version strings, source paths, resource identity, errors and content digests are not.
    internal sealed record Row(Guid Id, long ItemId, string Title, Guid TargetId, string Kind, bool TargetEnabled,
        string State, long MetadataRevision, long AuthorityRevision, long PolicyRevision, long TargetRevision,
        long CurrentTargetRevision, long ReceiptRevision, int Attempts, DateTimeOffset UpdatedAt,
        bool HasExpectedVersion, bool HasActualVersion);

    internal static async Task<Resp<object>> ListAsync(HttpContext http, OpenListDbContext db,
        long? workId = null, Guid? targetId = null, string? kind = null, string? state = null,
        int page = 1, int pageSize = 25)
    {
        if (!PrimaryMetadataEndpoints.Enabled(http) ||
            await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null)
            return Resp<object>.Fail("primary_metadata_closed", 403);
        if (workId is <= 0 || targetId == Guid.Empty || kind != null && !Kinds.Contains(kind) ||
            state != null && state != "unrecognized" && !States.Contains(state) ||
            page is < 1 or > 10000 || pageSize is < 1 or > 100)
            return Resp<object>.Fail("sync_query_invalid", 400);

        var ct = http.RequestAborted;
        try
        {
            // Count and data share one snapshot; an incomplete or unavailable snapshot is not an
            // empty successful listing. Current work qualification precedes every pagination step.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var query =
                from item in PrimaryMetadataService.EligibleItems(db)
                join receipt in db.Set<WorkMetadataSyncReceipt>().AsNoTracking() on item.Id equals receipt.ItemId
                join target in db.Set<WorkMetadataSyncTarget>().AsNoTracking()
                    on new { receipt.TargetId, receipt.ItemId } equals new { TargetId = target.Id, target.ItemId }
                where Kinds.Contains(target.Kind)
                select new { item, receipt, target };
            if (workId.HasValue) query = query.Where(x => x.item.Id == workId);
            if (targetId.HasValue) query = query.Where(x => x.target.Id == targetId);
            if (kind != null) query = query.Where(x => x.target.Kind == kind);
            if (state == "unrecognized") query = query.Where(x => !States.Contains(x.receipt.State));
            else if (state != null) query = query.Where(x => x.receipt.State == state);

            var total = await query.LongCountAsync(ct);
            var rows = await query.OrderBy(x => x.item.Id).ThenByDescending(x => x.receipt.MetadataRevision)
                .ThenBy(x => x.target.Id).ThenBy(x => x.receipt.Id)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(x => new Row(x.receipt.Id, x.item.Id, x.item.Title.Length > 160 ? x.item.Title.Substring(0, 160) : x.item.Title,
                    x.target.Id, x.target.Kind, x.target.Enabled, States.Contains(x.receipt.State) ? x.receipt.State : "unrecognized",
                    x.receipt.MetadataRevision, x.receipt.AuthorityRevision, x.receipt.PolicyRevision, x.receipt.TargetRevision,
                    x.target.Revision, x.receipt.Revision, x.receipt.Attempts, x.receipt.UpdatedAt,
                    x.receipt.ExpectedVersion != null && x.receipt.ExpectedVersion != "",
                    x.receipt.ActualVersion != null && x.receipt.ActualVersion != ""))
                .ToArrayAsync(ct);
            foreach (var id in rows.Select(x => x.ItemId).Distinct())
                if (await PrimaryMetadataService.CaptureAsync(db, id, ct) is null)
                    return Resp<object>.Fail("primary_unavailable", 409);
            await transaction.CommitAsync(ct);
            if (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null)
                return Resp<object>.Fail("primary_metadata_closed", 403);
            return Resp<object>.Ok(new { rows, total, page, pageSize });
        }
        catch (DbException)
        {
            return Resp<object>.Fail("sync_list_unavailable", 409);
        }
    }
}