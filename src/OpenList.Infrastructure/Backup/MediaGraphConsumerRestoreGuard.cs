using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

/// <summary>Grant snapshots are not an authority to revive a revoked reader.
/// Preserve every previously recorded revision and disable restored allow rows.</summary>
internal sealed class MediaGraphConsumerRestoreGuard
{
    private const int MaxRecords=10000;
    private readonly Dictionary<(long User,long Library,long Item,Guid Unit,long File),GrantRecord> _previous;
    private sealed record GrantRecord(bool Allowed,long Revision,long Actor,DateTimeOffset ChangedAt);
    private MediaGraphConsumerRestoreGuard(Dictionary<(long,long,long,Guid,long),GrantRecord> rows)=>_previous=rows;
    private static BackupException Refused(string reason)=>new("Media graph ACL restore refused: "+reason,409);
    internal static async Task<MediaGraphConsumerRestoreGuard> CaptureAsync(OpenListDbContext db,CancellationToken ct)
    {
        var rows=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Take(MaxRecords+1).ToListAsync(ct);
        if(rows.Count>MaxRecords||rows.Any(r=>r.Revision<=0||r.Revision==long.MaxValue))
            throw Refused("grant history exceeds safe recovery limits");
        return new(rows.ToDictionary(r=>(r.UserId,r.LibraryId,r.ItemId,r.UnitId,r.FileId),
            r=>new GrantRecord(r.Allowed,r.Revision,r.ChangedBy,r.ChangedAt.ToUniversalTime())));
    }

    internal async Task<bool> VerifyAndDisableAsync(OpenListDbContext db,DateTimeOffset now,CancellationToken ct)
    {
        var restored=await CaptureAsync(db,ct);
        // Restoring a target with prior grants must not remove, alter, or roll back
        // even denied rows. A newly imported grant cannot become active either.
        if(_previous.Any(pair=>!restored._previous.TryGetValue(pair.Key,out var value)||value!=pair.Value))
            throw Refused("backup omits or changes current grant or revocation evidence");
        var affected=await db.Set<MediaGraphConsumerGrant>().Where(g=>g.Allowed)
            .ExecuteUpdateAsync(set=>set.SetProperty(g=>g.Allowed,false)
                .SetProperty(g=>g.Revision,g=>g.Revision+1)
                .SetProperty(g=>g.ChangedBy,0)
                .SetProperty(g=>g.ChangedAt,now.ToUniversalTime()),ct);
        return affected>0;
    }
}
