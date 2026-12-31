using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Only adapters proving identity and atomic destination preconditions may implement this boundary.
/// A missing adapter never falls back to unconditional VFS upload.</summary>
internal interface IPrimaryMetadataConditionalWriter
{
    Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target, CancellationToken ct);
    Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target, byte[] bytes, string? expectedVersion, CancellationToken ct);
}
internal sealed record PrimaryTargetObservation(string State, string? Version = null, string? Digest = null);
internal sealed record PrimaryTargetInput(Guid ResourceId, string Kind);
internal sealed record PrimarySyncResolveInput(string Action, string? ObservedVersion = null, string? ObservedDigest = null);
internal sealed class ClosedPrimaryMetadataWriter : IPrimaryMetadataConditionalWriter
{
    public Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target, CancellationToken ct)
        => Task.FromResult(new PrimaryTargetObservation("read_only"));
    public Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target, byte[] bytes, string? expectedVersion, CancellationToken ct)
        => Task.FromResult(new PrimaryTargetObservation("read_only"));
}

internal sealed class PrimaryMetadataSyncService(OpenListDbContext db, PrimaryMetadataService primary,
    IPrimaryMetadataConditionalWriter writer, TimeProvider clock)
{
    internal async Task<WorkMetadataSyncTarget> CreateTargetAsync(long itemId, PrimaryTargetInput input, CancellationToken ct)
    {
        var ctx = await primary.CaptureAsync(itemId, ct) ?? throw new InvalidOperationException("primary_unavailable");
        if (input.Kind is not ("nfo" or "poster" or "backdrop")) throw new InvalidOperationException("sync_kind_invalid");
        using var lease = MediaLibraryLease.TryAcquire(db, ctx.Stamp.LibraryId) ?? throw new InvalidOperationException("primary_busy");
        var resource = await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.ResourceId, ct);
        if (resource == null || resource.Availability != "observed" ||
            !await HasSourceAsync(ctx.Stamp, input.ResourceId, ct) || !ValidPath(resource.CurrentPath))
            throw new InvalidOperationException("sync_resource_unverified");
        // File-specific safe name avoids shared-directory poster.jpg collisions. Never accepts arbitrary paths.
        var basePath = resource.CurrentPath;
        var slash = basePath.LastIndexOf('/');
        var dot = basePath.LastIndexOf('.');
        if (dot <= slash + 1) throw new InvalidOperationException("sync_resource_name_invalid");
        var extension = input.Kind switch { "nfo" => ".nfo", "poster" => "-poster.jpg", _ => "-fanart.jpg" };
        var path = basePath[..dot] + extension;
        var digest = Digest(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        var existing = await db.Set<WorkMetadataSyncTarget>().SingleOrDefaultAsync(x => x.StorageIdentity == resource.StorageIdentity && x.PathDigest == digest, ct);
        if (existing != null)
        {
            if (existing.ItemId != itemId || existing.ResourceId != resource.Id || existing.Kind != input.Kind ||
                existing.ResourceRevision != resource.Revision || existing.Path != path)
                throw new InvalidOperationException("sync_naming_conflict");
            return existing;
        }
        var target = new WorkMetadataSyncTarget {Id=Guid.NewGuid(), ItemId=itemId, ResourceId=resource.Id,
            ResourceRevision=resource.Revision, StorageId=resource.StorageId, StorageIdentity=resource.StorageIdentity,
            Path=path, PathDigest=digest, Kind=input.Kind};
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await LockContextAsync(ctx.Stamp, ct) || !await HasSourceAsync(ctx.Stamp, input.ResourceId, ct))
            throw new InvalidOperationException("primary_context_changed");
        db.Add(target);
        var current = await LatestAsync(itemId, ct);
        if (current != null && current.AuthorityRevision == ctx.Stamp.OwnershipRevision && current.PolicyRevision == ctx.Stamp.PolicyRevision)
            db.Add(NewReceipt(target, current, clock.GetUtcNow()));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return target;
    }

    internal static WorkMetadataSyncReceipt NewReceipt(WorkMetadataSyncTarget target, WorkMetadataRevision revision, DateTimeOffset now) =>
        new() {Id=Guid.NewGuid(), TargetId=target.Id, ItemId=target.ItemId, MetadataRevision=revision.Revision,
            AuthorityRevision=revision.AuthorityRevision, PolicyRevision=revision.PolicyRevision, TargetRevision=target.Revision, UpdatedAt=now};

    private Task<WorkMetadataRevision?> LatestAsync(long itemId, CancellationToken ct) =>
        db.Set<WorkMetadataRevision>().AsNoTracking().Where(x=>x.ItemId==itemId).OrderByDescending(x=>x.Revision).FirstOrDefaultAsync(ct);

    private Task<bool> HasSourceAsync(PrimaryMetadataStamp stamp, Guid resource, CancellationToken ct) =>
        (from link in db.Set<MediaFileResourceLink>() join member in db.Set<MediaLibrarySourceLink>()
         on new {link.ItemId,link.FileId} equals new {member.ItemId,member.FileId}
         where link.ItemId==stamp.ItemId && link.ResourceId==resource && member.LibraryId==stamp.LibraryId &&
            member.Status=="included" select link.FileId).AnyAsync(ct);

    private async Task<bool> LockContextAsync(PrimaryMetadataStamp stamp,CancellationToken ct) =>
        await db.Set<MediaWorkOwnership>().Where(x=>x.ItemId==stamp.ItemId && x.PrimaryLibraryId==stamp.LibraryId && !x.Archived &&
            x.Revision==stamp.OwnershipRevision).ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)==1 &&
        await db.Set<PrimaryMetadataPolicy>().Where(x=>x.LibraryId==stamp.LibraryId && x.Revision==stamp.PolicyRevision)
            .ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)==1;

    internal async Task<WorkMetadataSyncReceipt> ResolveAsync(Guid id, PrimarySyncResolveInput input, CancellationToken ct)
    {
        if(input.Action is not ("retry" or "keep" or "overwrite")) throw new InvalidOperationException("sync_action_invalid");
        var record=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct)
            ?? throw new InvalidOperationException("sync_missing");
        if(record.State is "success" or "retained" or "superseded") return record;
        var ctx=await primary.CaptureAsync(record.ItemId,ct) ?? throw new InvalidOperationException("primary_unavailable");
        using var lease=MediaLibraryLease.TryAcquire(db,ctx.Stamp.LibraryId) ?? throw new InvalidOperationException("primary_busy");
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        if(!await LockContextAsync(ctx.Stamp,ct)) throw new InvalidOperationException("primary_context_changed");
        var receipt=await db.Set<WorkMetadataSyncReceipt>().SingleAsync(x=>x.Id==id,ct);
        var target=await db.Set<WorkMetadataSyncTarget>().AsNoTracking().SingleAsync(x=>x.Id==receipt.TargetId,ct);
        var latest=await LatestAsync(receipt.ItemId,ct);
        var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==target.ResourceId,ct);
        if(latest==null || latest.Revision!=receipt.MetadataRevision || ctx.Stamp.OwnershipRevision!=receipt.AuthorityRevision ||
            ctx.Stamp.PolicyRevision!=receipt.PolicyRevision || target.Revision!=receipt.TargetRevision || !target.Enabled ||
            resource==null || resource.Revision!=target.ResourceRevision || resource.StorageIdentity!=target.StorageIdentity ||
            resource.StorageId!=target.StorageId || !await HasSourceAsync(ctx.Stamp,target.ResourceId,ct))
        {
            if(receipt.State!="unknown") receipt.State="superseded"; receipt.Error="sync_context_changed";
        }
        else if(input.Action=="keep" && receipt.State!="unknown") receipt.State="retained";
        else
        {
            var bytes=await BytesAsync(target,latest,ct);
            if(bytes==null) { receipt.State="read_only"; receipt.Error="sync_asset_missing_or_unsupported"; }
            else
            {
                receipt.DesiredDigest=Digest(bytes);
                var observed=await writer.ObserveAsync(target,ct);
                receipt.ActualVersion=observed.Version; receipt.ActualDigest=observed.Digest;
                var last=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().Where(x=>x.TargetId==target.Id && x.State=="success" && x.MetadataRevision<receipt.MetadataRevision)
                    .OrderByDescending(x=>x.MetadataRevision).FirstOrDefaultAsync(ct);
                if(observed.State=="found" && observed.Digest==receipt.DesiredDigest &&
                    (receipt.State=="unknown" || last?.ActualDigest==observed.Digest) && !string.IsNullOrEmpty(observed.Version))
                { receipt.State="success"; receipt.Error=null; }
                else if(receipt.State=="unknown")
                { receipt.State="unknown"; receipt.Error="sync_unresolved_attempt_no_replay"; }
                else if(observed.State=="found" && (string.IsNullOrEmpty(observed.Version) ||
                    (input.Action=="overwrite"
                        ? input.ObservedVersion!=observed.Version || input.ObservedDigest!=observed.Digest
                        : last==null || last.ActualVersion!=observed.Version || last.ActualDigest!=observed.Digest)))
                { receipt.State="conflict"; receipt.Error="sync_target_changed"; }
                else if(observed.State is "found" or "missing")
                {
                    if(input.Action=="overwrite" && observed.State!="found") {receipt.State="conflict";receipt.Error="sync_target_changed";}
                    else
                    {
                        receipt.ExpectedVersion=observed.Version; receipt.ExpectedDigest=observed.Digest;
                        // Durable intent precedes physical IO; transaction must commit first.
                        receipt.State="unknown"; receipt.Attempts++; receipt.Error="sync_attempt_unconfirmed";
                        receipt.UpdatedAt=clock.GetUtcNow(); receipt.Revision++;
                        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
                        // Same in-process library lease still holds. Reacquire database owner/policy fence before IO.
                        await using var writeTransaction=await db.Database.BeginTransactionAsync(ct);
                        if(!await LockContextAsync(ctx.Stamp,ct) || (await LatestAsync(receipt.ItemId,ct))?.Revision!=receipt.MetadataRevision ||
                            await db.Set<ResourceCatalogEntry>().Where(x=>x.Id==target.ResourceId && x.Revision==target.ResourceRevision && x.StorageIdentity==target.StorageIdentity && x.StorageId==target.StorageId).ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1 ||
                            !await HasSourceAsync(ctx.Stamp,target.ResourceId,ct))
                            throw new InvalidOperationException("primary_context_changed");
                        var written=await writer.WriteAsync(target,bytes,observed.State=="missing"?null:observed.Version,ct);
                        receipt.State=written.State=="found" && written.Digest==receipt.DesiredDigest && !string.IsNullOrEmpty(written.Version)
                            ? "success" : written.State is "conflict" or "read_only" ? written.State : "unknown";
                        receipt.ActualVersion=written.Version; receipt.ActualDigest=written.Digest;
                        receipt.Error=receipt.State=="success"?null:"sync_attempt_unconfirmed";
                        receipt.UpdatedAt=clock.GetUtcNow();receipt.Revision++;
                        await db.SaveChangesAsync(ct); await writeTransaction.CommitAsync(ct);
                        return receipt;
                    }
                }
                else {receipt.State=observed.State is "offline" or "rate_limited" or "read_only" ? observed.State : "unknown";receipt.Error="sync_target_unavailable";}
            }
        }
        receipt.UpdatedAt=clock.GetUtcNow();receipt.Revision++;
        await db.SaveChangesAsync(ct);await transaction.CommitAsync(ct);return receipt;
    }

    private async Task<byte[]?> BytesAsync(WorkMetadataSyncTarget target,WorkMetadataRevision revision,CancellationToken ct)
    {
        if(target.Kind=="nfo")
        {
            using var doc=JsonDocument.Parse(revision.MetadataJson);
            var root=doc.RootElement;
            var nfo=new XElement("movie", new XElement("title", root.GetProperty("Title").GetString()),
                new XElement("originaltitle", root.GetProperty("OriginalTitle").GetString()),
                new XElement("plot", root.GetProperty("Overview").GetString()),
                new XElement("year", root.GetProperty("Year").ValueKind==JsonValueKind.Null?null:root.GetProperty("Year").GetInt32()));
            return Encoding.UTF8.GetBytes(nfo.ToString());
        }
        // Target naming is JPEG only; no misleading extension or conversion. Preserve original PNG separately.
        return await db.Set<WorkMetadataAsset>().AsNoTracking().Where(x=>x.ItemId==revision.ItemId && x.Revision<=revision.Revision &&
            x.Kind==target.Kind && x.ContentType=="image/jpeg").OrderByDescending(x=>x.Revision).Select(x=>x.Bytes).FirstOrDefaultAsync(ct);
    }
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidPath(string path)=>path.StartsWith('/') && !path.Contains('\\') && path.Split('/').Skip(1).All(x=>x.Length>0 && x!="." && x!="..");
}
