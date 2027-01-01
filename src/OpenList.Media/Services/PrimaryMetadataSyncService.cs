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
public interface IPrimaryMetadataConditionalWriter
{
    Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target, CancellationToken ct);
    Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target, byte[] bytes, string? expectedVersion, CancellationToken ct);
}
public sealed record PrimaryTargetObservation(string State, string? Version = null, string? Digest = null);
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
        if (!await LockContextAsync(ctx.Stamp, ct) || !await HasSourceAsync(ctx.Stamp, input.ResourceId, ct) ||
            await db.Set<ResourceCatalogEntry>().Where(x=>x.Id==resource.Id && x.Revision==resource.Revision &&
                x.StorageIdentity==resource.StorageIdentity && x.StorageId==resource.StorageId &&
                x.CurrentPath==resource.CurrentPath && x.Availability=="observed")
                .ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1)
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
        if(record.State is "success" or "verified_content" or "retained" or "superseded") return record;
        var ctx=await primary.CaptureAsync(record.ItemId,ct) ?? throw new InvalidOperationException("primary_unavailable");
        using var lease=MediaLibraryLease.TryAcquire(db,ctx.Stamp.LibraryId) ?? throw new InvalidOperationException("primary_busy");
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        if(!await LockContextAsync(ctx.Stamp,ct) || (await primary.CaptureAsync(record.ItemId,ct))?.Stamp!=ctx.Stamp) throw new InvalidOperationException("primary_context_changed");
        var receipt=await db.Set<WorkMetadataSyncReceipt>().SingleAsync(x=>x.Id==id,ct);
        var target=await db.Set<WorkMetadataSyncTarget>().AsNoTracking().SingleAsync(x=>x.Id==receipt.TargetId,ct);
        var latest=await LatestAsync(receipt.ItemId,ct);
        var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==target.ResourceId,ct);
        if(latest==null || ctx.Stamp.OwnershipRevision!=receipt.AuthorityRevision ||
            ctx.Stamp.PolicyRevision!=receipt.PolicyRevision || target.Revision!=receipt.TargetRevision || !target.Enabled ||
            resource==null || resource.Revision!=target.ResourceRevision || resource.StorageIdentity!=target.StorageIdentity ||
            resource.StorageId!=target.StorageId || !await HasSourceAsync(ctx.Stamp,target.ResourceId,ct))
        {
            if(receipt.State!="unknown") receipt.State="superseded"; receipt.Error="sync_context_changed";
        }
        else if(latest.Revision!=receipt.MetadataRevision)
        {
            if(receipt.State=="unknown" && resource.Availability=="observed" && input.Action=="retry" && !string.IsNullOrEmpty(receipt.DesiredDigest))
            {
                // Historical intent may be inspected, never replayed. This can unblock a newer
                // revision only by proving observed bytes of the prior attempt.
                var observed=await writer.ObserveAsync(target,ct);
                receipt.ActualVersion=observed.Version;receipt.ActualDigest=observed.Digest;
                if(observed.State=="found" && observed.Digest==receipt.DesiredDigest && !string.IsNullOrEmpty(observed.Version))
                {receipt.State="verified_content";receipt.Error="sync_content_matches_author_unknown";}
                else receipt.Error="sync_unresolved_attempt_no_replay";
            }
            else {if(receipt.State!="unknown")receipt.State="superseded";receipt.Error="sync_context_changed";}
        }
        else if(input.Action=="keep" && receipt.State!="unknown") receipt.State="retained";
        else if(resource.Availability!="observed")
        {
            if(receipt.State!="unknown") receipt.State="offline";
            receipt.Error="sync_resource_unavailable";
        }
        else if(receipt.State!="unknown" && await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x=>x.TargetId==target.Id &&
            x.MetadataRevision<receipt.MetadataRevision && x.State=="unknown",ct))
        {
            receipt.State="conflict";receipt.Error="sync_prior_attempt_unresolved";
        }
        else
        {
            var bytes=await BytesAsync(target,latest,ct);
            if(bytes==null) { if(receipt.State!="unknown")receipt.State="read_only"; receipt.Error="sync_asset_missing_or_unsupported"; }
            else
            {
                receipt.DesiredDigest=Digest(bytes);
                var observed=await writer.ObserveAsync(target,ct);
                receipt.ActualVersion=observed.Version; receipt.ActualDigest=observed.Digest;
                var last=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().Where(x=>x.TargetId==target.Id && x.State=="success" && x.MetadataRevision<receipt.MetadataRevision)
                    .OrderByDescending(x=>x.MetadataRevision).FirstOrDefaultAsync(ct);
                if(observed.State=="found" && observed.Digest==receipt.DesiredDigest &&
                    (receipt.State=="unknown" || last?.ActualDigest==observed.Digest) && !string.IsNullOrEmpty(observed.Version))
                { receipt.State=receipt.State=="unknown" ? "verified_content" : "success"; receipt.Error=receipt.State=="verified_content"?"sync_content_matches_author_unknown":null; }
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
                        if(!await LockContextAsync(ctx.Stamp,ct) || (await primary.CaptureAsync(record.ItemId,ct))?.Stamp!=ctx.Stamp ||
                            (await LatestAsync(receipt.ItemId,ct))?.Revision!=receipt.MetadataRevision ||
                            await db.Set<WorkMetadataSyncReceipt>().Where(x=>x.Id==receipt.Id && x.State=="unknown" && x.Revision==receipt.Revision)
                                .ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1 ||
                            await db.Set<WorkMetadataSyncTarget>().Where(x=>x.Id==target.Id && x.Enabled && x.Revision==target.Revision)
                                .ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1 ||
                            await db.Set<ResourceCatalogEntry>().Where(x=>x.Id==target.ResourceId && x.Revision==target.ResourceRevision && x.StorageIdentity==target.StorageIdentity && x.StorageId==target.StorageId && x.Availability=="observed").ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1 ||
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
                else {receipt.State=observed.State is "offline" or "rate_limited" or "read_only" ? observed.State : "offline";receipt.Error="sync_target_unavailable";}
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
            var element = root.TryGetProperty("Type",out var type) && type.ValueKind==JsonValueKind.Number &&
                type.GetInt32()==(int)MediaLibraryType.TvShow ? "tvshow":"movie";
            var nfo = new XElement(element, new XElement("title", root.GetProperty("Title").GetString()),
                new XElement("originaltitle", root.GetProperty("OriginalTitle").GetString()),
                new XElement("plot", root.GetProperty("Overview").GetString()),
                new XElement("year", root.GetProperty("Year").ValueKind==JsonValueKind.Null?null:root.GetProperty("Year").GetInt32()));
            if(root.TryGetProperty("Rating",out var rating)&&rating.ValueKind==JsonValueKind.Number)nfo.Add(new XElement("rating",rating.GetDouble()));
            if(root.TryGetProperty("Genres",out var genres)&&genres.ValueKind==JsonValueKind.Array)
                foreach(var genre in genres.EnumerateArray())if(genre.ValueKind==JsonValueKind.String)nfo.Add(new XElement("genre",genre.GetString()));
            foreach(var field in new[]{"Studio","Series"})
                if(root.TryGetProperty(field,out var value)&&value.ValueKind==JsonValueKind.String)nfo.Add(new XElement(field.ToLowerInvariant(),value.GetString()));
            if(root.TryGetProperty("Persons",out var people)&&people.ValueKind==JsonValueKind.Array)
                foreach(var person in people.EnumerateArray())
                    nfo.Add(new XElement("actor",new XElement("name",person.GetProperty("Name").GetString()),
                        new XElement("role",person.TryGetProperty("Character",out var character)&&character.ValueKind==JsonValueKind.String?character.GetString():null)));
            return Encoding.UTF8.GetBytes(nfo.ToString());
        }
        // Target naming is JPEG only; no misleading extension or conversion. Preserve original PNG separately.
        using var snapshot=JsonDocument.Parse(revision.MetadataJson);
        if(snapshot.RootElement.TryGetProperty("FieldOwners",out var owners) && owners.TryGetProperty(target.Kind=="poster"?"poster_path":"backdrop_path",out var owner) &&
            MediaFieldOwners.Rank(owner.GetString())>=2) return null;
        var asset=await db.Set<WorkMetadataAsset>().AsNoTracking().Where(x=>x.ItemId==revision.ItemId && x.Revision<=revision.Revision &&
            x.Kind==target.Kind).OrderByDescending(x=>x.Revision).FirstOrDefaultAsync(ct);
        return asset?.ContentType=="image/jpeg" && Digest(asset.Bytes)==asset.Digest ? asset.Bytes : null;
    }
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static bool ValidPath(string path)=>path.StartsWith('/') && !path.Contains('\\') && path.Split('/').Skip(1).All(x=>x.Length>0 && x!="." && x!="..");
}
