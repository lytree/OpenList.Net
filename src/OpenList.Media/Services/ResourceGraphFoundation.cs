using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

// The write service is deliberately not registered in DI. Its experimental caller must
// eventually provide independently verified VFS evidence and authenticated manual confirmation.
// The foundation records database evidence only; its caller must independently verify an actual source.
internal sealed record GraphReceiptBinding(Guid PreviewId, string TokenDigest, string ActorDigest, string Action, long ItemId);
internal sealed record GraphReceiptEnvelope<T>(GraphReceiptBinding Binding, T Result, string? EvidenceDigest = null, string? NativeContentDigest = null);
internal sealed record LegacyAssociationObservation(long StorageId, string StorageIdentity,
    string Path, long Size);
internal sealed record ConfirmLegacyAssociation(Guid RequestId, long ActorId, long ItemId,
    long ExpectedItemRevision, long FileId, long ExpectedFileRevision, long PrimaryLibraryId,
    LegacyAssociationObservation Observation, Guid? ExistingUnitId = null, long? ExpectedUnitRevision = null, GraphReceiptBinding? Binding = null, string? EvidenceDigest = null);
internal sealed record GraphNativeIdentitySpec(string Driver, string ScopeDigest, string ObjectDigest, string? ContentDigest);
internal sealed record GraphNewUnitSpec(string Label, int? Season, int? Episode, int? Segment);
internal sealed record AssociationResult(long ItemId, long FileId, Guid ResourceId, Guid UnitId);
internal sealed record ConfirmLibraryMembership(Guid RequestId, long ActorId, long ItemId,
    long ExpectedOwnershipRevision, long LibraryId, long[] FileIds, GraphReceiptBinding? Binding = null, string? EvidenceDigest = null,
    string Operation = "include", long? ExpectedMembershipRevision = null, GraphPlannedSource[]? ExpectedExistingSources = null);
internal sealed record MembershipResult(long ItemId, long LibraryId, long OwnershipRevision);
internal sealed record GraphPlannedSource(long FileId, long Revision, string Status);
internal sealed record GraphMembershipState(long Revision, string Status, GraphPlannedSource[] Sources);
internal sealed record ConfirmMembershipRemoval(Guid RequestId, long ActorId, long ItemId,
    long ExpectedOwnershipRevision, long LibraryId, long ExpectedMembershipRevision,
    GraphPlannedSource[] ExpectedSources, GraphReceiptBinding? Binding, string? EvidenceDigest);
internal sealed record MembershipRemovalResult(long ItemId, long LibraryId, long OwnershipRevision, long MembershipRevision, string Status);



internal sealed record ConfirmShadowOwnershipTransfer(Guid RequestId, long ActorId, long ItemId,
    long ExpectedOwnershipRevision, long LegacyLibraryId, long FromLibraryId, long ToLibraryId,
    GraphMembershipState ExpectedFrom, GraphMembershipState ExpectedTo, GraphReceiptBinding Binding, string EvidenceDigest);
internal sealed record OwnershipTransferResult(long ItemId, long FromLibraryId, long PrimaryLibraryId,
    long LegacyLibraryId, long OwnershipRevision, string ConsumerStatus);
internal sealed class ResourceGraphFoundation(OpenListDbContext db)
{
    private static string Hash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string PathHash(string path) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    private static bool Canonical(string path) =>
        !string.IsNullOrEmpty(path) && path.Length <= 4096 && path[0] == '/' &&
        !path.Contains('\\') && !path.Contains('\0') &&
        (path == "/" || path[1..].Split('/').All(part => part.Length > 0 && part != "." && part != ".."));
    private static bool Under(string path, string root) => root == "/" ||
        path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static void ValidateBinding(GraphReceiptBinding? binding, string action, long itemId)
    {
        if (binding == null) return; // prior shadow-only commands have no HTTP receipt context.
        Require(binding.PreviewId != Guid.Empty && binding.Action == action && binding.ItemId == itemId &&
            binding.TokenDigest is { Length: 64 } && binding.TokenDigest.All(Uri.IsHexDigit) &&
            binding.ActorDigest is { Length: 64 } && binding.ActorDigest.All(Uri.IsHexDigit),
            "invalid graph API receipt binding");
    }
    private async Task<T?> ReplayAsync<T>(Guid requestId, long actorId, string fingerprint, CancellationToken ct)
        where T : class
    {
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (receipt == null) return null;
        Require(receipt.ActorId == actorId && receipt.Fingerprint == fingerprint, "request receipt binding mismatch");
                return Decode<T>(receipt.ResultJson);
    }

    private static T Decode<T>(string resultJson) where T : class
    {
        using var doc = JsonDocument.Parse(resultJson);
        return (doc.RootElement.TryGetProperty("Binding", out _)
            ? JsonSerializer.Deserialize<GraphReceiptEnvelope<T>>(resultJson)?.Result
            : JsonSerializer.Deserialize<T>(resultJson)) ?? throw new InvalidOperationException("invalid graph receipt");
    }

    internal async Task<T?> ReplayApiReceiptAsync<T>(Guid requestId, long actorId, GraphReceiptBinding binding,
        CancellationToken ct) where T : class
    {
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (receipt == null) return null;
        using var doc = JsonDocument.Parse(receipt.ResultJson);
        Require(receipt.ActorId == actorId && doc.RootElement.TryGetProperty("Binding", out _), "request receipt binding mismatch");
        var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<T>>(receipt.ResultJson);
        Require(envelope != null && envelope.Binding == binding, "request receipt binding mismatch");
        return envelope!.Result;
    }

    internal async Task<string?> ReadConfirmedSourceEvidenceAsync(long itemId, long fileId, Guid resourceId, CancellationToken ct)
    {
        var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==resourceId,ct);
        if(resource==null)return null;
        // Every successful rebind advances the resource revision once. Evidence must
        // describe its current path and revision; ambiguous or missing histories are not grants.
        var rebound=await db.Set<ResourceLocationHistory>().AsNoTracking().Where(x=>x.ResourceId==resourceId&&x.Result=="resource-rebound"&&x.CurrentPath==resource.CurrentPath).Take(65).ToArrayAsync(ct);
        if(rebound.Length>64)return null;
        rebound=rebound.OrderByDescending(x=>x.RecordedAt).ToArray();
        if(rebound.Length>0)
        {
            if(rebound.Length>=2&&rebound[0].RecordedAt==rebound[1].RecordedAt)return null;
            var rr=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==rebound[0].OperationId,ct);
            if(rr==null)return null;
            try
            {
                using var document=JsonDocument.Parse(rr.ResultJson);
                if(document.RootElement.TryGetProperty("Binding",out var b)&&b.TryGetProperty("Action",out var a)&&a.GetString()=="identity_directory_rebind")
                {var dir=JsonSerializer.Deserialize<GraphReceiptEnvelope<OpenList.Media.Endpoints.GraphDirectoryIdentityResult>>(rr.ResultJson);if(dir?.Binding?.ItemId!=itemId||dir.Result?.ItemId!=itemId||dir.Result.Status!="directory_rebound")return null;var matches=dir.Result.Rows.Where(x=>x.FileId==fileId&&x.ResourceId==resourceId&&x.ResourceRevision==resource.Revision).Take(2).ToArray();return matches.Length==1&&matches[0].EvidenceDigest is {Length:64} proof&&proof.All(Uri.IsHexDigit)?proof:null;}
                var e=JsonSerializer.Deserialize<GraphReceiptEnvelope<OpenList.Media.Endpoints.GraphIdentityResult>>(rr.ResultJson);
                return e?.Binding?.Action=="identity_rebind"&&e.Binding.ItemId==itemId&&e.Result?.ItemId==itemId&&e.Result.FileId==fileId&&e.Result.ResourceId==resourceId&&e.Result.ResourceRevision==resource.Revision&&e.Result.Status=="rebound"&&e.EvidenceDigest is {Length:64} d&&d.All(Uri.IsHexDigit)?d:null;
            }
            catch(Exception ex)when(ex is JsonException or InvalidOperationException){return null;}
        }
        if(resource.Revision!=1)return null;
        var history = await db.Set<ResourceLocationHistory>().AsNoTracking().Where(x => x.ResourceId == resourceId &&
            x.Result == "initial-observation").Take(2).ToArrayAsync(ct);
        if (history.Length != 1 || history[0].CurrentPath!=resource.CurrentPath) return null;
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == history[0].OperationId, ct);
        if (receipt == null) return null;
        using var doc = JsonDocument.Parse(receipt.ResultJson);
        if (!doc.RootElement.TryGetProperty("Binding", out _)) return null;
        var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<AssociationResult>>(receipt.ResultJson);
        if (envelope == null || envelope.Binding == null || envelope.Result == null || envelope.Binding.Action != "association" || envelope.Binding.ItemId != itemId ||
            envelope.Result.ItemId != itemId || envelope.Result.FileId != fileId || envelope.Result.ResourceId != resourceId ||
            envelope.EvidenceDigest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)) return null;
        return digest;
    }
    private void Receipt<T>(Guid requestId, long actorId, string fingerprint, T result, GraphReceiptBinding? binding, string? evidenceDigest, string? nativeContentDigest = null) =>
        db.Add(new ResourceGraphReceipt { RequestId = requestId, ActorId = actorId,
            Fingerprint = fingerprint, ResultJson = binding == null ? JsonSerializer.Serialize(result) : JsonSerializer.Serialize(new GraphReceiptEnvelope<T>(binding, result, evidenceDigest, nativeContentDigest)), RecordedAt = DateTimeOffset.UtcNow });

    public async Task<AssociationResult> ConfirmLegacyAssociationAsync(ConfirmLegacyAssociation confirmation,
        CancellationToken ct = default, bool joinTransaction = false, GraphNewUnitSpec? newUnit = null, GraphNativeIdentitySpec? nativeIdentity = null)
    {
        Require(confirmation.RequestId != Guid.Empty && confirmation.ActorId > 0, "manual command identity required");
        ValidateBinding(confirmation.Binding, "association", confirmation.ItemId);
        Require(confirmation.Binding == null || confirmation.EvidenceDigest is { Length: 64 } && confirmation.EvidenceDigest.All(Uri.IsHexDigit), "verified native observation digest required");
        Require(!joinTransaction || db.Database.CurrentTransaction != null, "explicit transaction required");
        Require(newUnit == null || confirmation.ExistingUnitId == null && newUnit.Label.Length <= 256 && newUnit.Season is null or >= 0 && newUnit.Episode is null or > 0 && newUnit.Segment is null or > 0, "invalid new playback unit");
        Require(nativeIdentity==null||confirmation.Binding!=null&&nativeIdentity.Driver=="Local:NTFS"&&nativeIdentity.ScopeDigest.Length==64&&nativeIdentity.ScopeDigest.All(Uri.IsHexDigit)&&nativeIdentity.ObjectDigest.Length==64&&nativeIdentity.ObjectDigest.All(Uri.IsHexDigit)&&(nativeIdentity.ContentDigest==null||nativeIdentity.ContentDigest.Length==64&&nativeIdentity.ContentDigest.All(Uri.IsHexDigit)),"invalid verified native identity");
        var fingerprint = nativeIdentity!=null ? Hash(new { Action="legacy-association",Command=confirmation,Unit=newUnit,Native=nativeIdentity }) : newUnit == null ? Hash(new { Action = "legacy-association", Command = confirmation }) : Hash(new { Action = "legacy-association", Command = confirmation, Unit = newUnit });
        await using var tx = joinTransaction ? null : await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        Require(!await PluginLandingQuarantine.BlocksExactPathAsync(db,confirmation.Observation.Path,ct),"plugin_landing_path_review_required");
        if (await ReplayAsync<AssociationResult>(confirmation.RequestId, confirmation.ActorId, fingerprint, ct) is { } replay)
        {
            if (tx != null) await tx.CommitAsync(ct);
            return replay;
        }

        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == confirmation.ItemId, ct);
        var file = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == confirmation.FileId, ct);
        var obs = confirmation.Observation;
        Require(item.Revision == confirmation.ExpectedItemRevision && file.Revision == confirmation.ExpectedFileRevision &&
            item.LibraryId == confirmation.PrimaryLibraryId && file.ItemId == item.Id, "legacy item/file revision or ownership changed");
        Require(DirectoryWork.IsDirectory(item) && item.SourceRootDraftId == null && file.SourceRootDraftId == null &&
            file.Availability == MediaAvailability.Available && file.Path == obs.Path && file.Size == obs.Size &&
            obs.Size >= 0 && Canonical(obs.Path) && obs.Path != "/", "legacy source observation is not current primary evidence");
        var library = await db.MediaLibraries.AsNoTracking().SingleAsync(x => x.Id == item.LibraryId, ct);
        Require(Canonical(library.Path) && Under(file.Path, library.Path), "legacy primary root no longer contains file");
        var storages = await db.Storages.AsNoTracking().ToListAsync(ct);
        var candidates = storages.Where(s => Canonical(s.MountPath) && Under(obs.Path, s.MountPath))
            .OrderByDescending(s => s.MountPath.Length).ToList();
        Require(candidates.Count > 0 && (candidates.Count == 1 || candidates[0].MountPath.Length > candidates[1].MountPath.Length),
            "ambiguous or unavailable mount observation");
        var storage = candidates[0];
        Require(!storage.Disabled && storage.Id == obs.StorageId &&
            storage.Driver.Equals("Local", StringComparison.OrdinalIgnoreCase) &&
            MountService.ConfiguredIdentity(storage.Id, storage.MountPath, storage.Driver, storage.Addition) == obs.StorageIdentity,
            "storage identity/configuration changed or unsupported");
        Require(!await db.Set<MediaFileResourceLink>().AnyAsync(x => x.FileId == file.Id, ct), "legacy file is already linked; review required");
        var pathDigest = PathHash(obs.Path);
        Require(!await db.Set<ResourceCatalogEntry>().AnyAsync(x => x.StorageIdentity == obs.StorageIdentity &&
            x.ActivePathDigest == pathDigest, ct), "resource path already occupied; explicit continuity review required");
        var prior = await db.UserMediaFileStates.AsNoTracking().Where(x => x.FileId == file.Id).ToListAsync(ct);
        Require(prior.All(x => x.ItemId == item.Id && x.PositionSeconds >= 0 &&
            (!x.DurationSeconds.HasValue || x.DurationSeconds.Value >= 0)), "inconsistent legacy progress needs review");
        var work = await db.Set<MediaWorkOwnership>().SingleOrDefaultAsync(x => x.ItemId == item.Id, ct);
        if (work != null)
            Require(!work.Archived && work.PrimaryLibraryId == library.Id &&
                await db.Set<MediaLibraryItemLink>().AnyAsync(x => x.LibraryId == library.Id && x.ItemId == item.Id && x.Status == "included", ct),
                "shadow work ownership no longer matches legacy primary");
        var unit = confirmation.ExistingUnitId == null ? null :
            await db.Set<MediaPlaybackUnit>().SingleOrDefaultAsync(x => x.Id == confirmation.ExistingUnitId, ct);
        if (confirmation.ExistingUnitId != null)
            Require(unit != null && work != null && unit.ItemId == item.Id &&
                confirmation.ExpectedUnitRevision == unit.Revision && prior.Count == 0,
                "same edition requires explicit current unit; pre-existing second-source progress needs separate review");
        else
            Require(confirmation.ExpectedUnitRevision == null, "unexpected playback unit revision");

        if (work == null)
        {
            db.Add(new MediaWorkOwnership { ItemId = item.Id, PrimaryLibraryId = library.Id });
            db.Add(new MediaLibraryItemLink { ItemId = item.Id, LibraryId = library.Id });
        }
        if (unit == null)
        {
            unit = new MediaPlaybackUnit { Id = Guid.NewGuid(), ItemId = item.Id, VersionLabel = newUnit?.Label ?? "", Season = newUnit?.Season, Episode = newUnit?.Episode, Segment = newUnit?.Segment };
            db.Add(unit);
            foreach (var old in prior)
                db.Add(new MediaUnitProgress { UnitId = unit.Id, UserId = old.UserId,
                    PositionSeconds = old.PositionSeconds, DurationSeconds = old.DurationSeconds,
                    Watched = old.Watched, LastPlayedAt = old.LastPlayedAt, UpdatedAt = old.UpdatedAt });
        }
        else unit.Revision++;
        var resource = new ResourceCatalogEntry { Id = Guid.NewGuid(), StorageId = storage.Id,
            StorageIdentity = obs.StorageIdentity, CurrentPath = obs.Path, ActivePathDigest = pathDigest, Size = obs.Size };
        db.Add(resource);
        if(nativeIdentity!=null){Require(!await db.Set<ResourceNativeIdentity>().AnyAsync(x=>x.Driver==nativeIdentity.Driver&&x.ScopeDigest==nativeIdentity.ScopeDigest&&x.NativeObjectDigest==nativeIdentity.ObjectDigest,ct),"native resource already observed; continuity review required");db.Add(new ResourceNativeIdentity {ResourceId=resource.Id,Driver=nativeIdentity.Driver,ScopeDigest=nativeIdentity.ScopeDigest,NativeObjectDigest=nativeIdentity.ObjectDigest});}
        db.Add(new ResourceLocationHistory { OperationId = confirmation.RequestId, ResourceId = resource.Id,
            CurrentPath = obs.Path, Result = "initial-observation", RecordedAt = DateTimeOffset.UtcNow });
        db.Add(new MediaFileResourceLink { FileId = file.Id, ItemId = item.Id, UnitId = unit.Id, ResourceId = resource.Id });
        db.Add(new MediaLibrarySourceLink { LibraryId = library.Id, ItemId = item.Id, FileId = file.Id });
        var result = new AssociationResult(item.Id, file.Id, resource.Id, unit.Id);
        Receipt(confirmation.RequestId, confirmation.ActorId, fingerprint, result, confirmation.Binding, confirmation.EvidenceDigest, nativeIdentity?.ContentDigest);
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return result;
    }

    internal async Task<GraphMembershipState?> ReadMembershipStateAsync(long itemId, long libraryId, CancellationToken ct)
    {
        var row = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.ItemId == itemId && x.LibraryId == libraryId, ct);
        if (row == null) return null;
        var sources = await db.Set<MediaLibrarySourceLink>().AsNoTracking().Where(x => x.ItemId == itemId && x.LibraryId == libraryId)
            .OrderBy(x => x.FileId).Take(1001).Select(x => new GraphPlannedSource(x.FileId, x.Revision, x.Status)).ToArrayAsync(ct);
        Require(sources.Length <= 1000 && sources.All(x => x.Status is "included" or "excluded") &&
            row.Status is "included" or "excluded", "invalid membership state");
        return new GraphMembershipState(row.Revision, row.Status, sources);
    }

    internal static bool SameMembershipState(GraphMembershipState? a, GraphMembershipState? b) =>
        a == null ? b == null : b != null && a.Revision == b.Revision && a.Status == b.Status && a.Sources.SequenceEqual(b.Sources);

    public async Task<MembershipResult> ConfirmMembershipAsync(ConfirmLibraryMembership confirmation, CancellationToken ct = default)
    {
        Require(confirmation.RequestId != Guid.Empty && confirmation.ActorId > 0, "manual command identity required");
        Require(confirmation.Operation is "include" or "reinclude" or "replace_sources", "invalid membership operation");
        ValidateBinding(confirmation.Binding, confirmation.Operation == "replace_sources" ? "membership_scope" : "membership", confirmation.ItemId);
        Require(confirmation.Binding == null || confirmation.EvidenceDigest is { Length: 64 } && confirmation.EvidenceDigest.All(Uri.IsHexDigit), "verified membership evidence digest required");
        var ids = confirmation.FileIds.Distinct().Order().ToArray();
        Require(ids.Length == confirmation.FileIds.Length && ids.Length <= 1000, "ambiguous or oversized source list");
        var fingerprint = Hash(new { Action = "library-membership", Command = confirmation with { FileIds = ids } });
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await ReplayAsync<MembershipResult>(confirmation.RequestId, confirmation.ActorId, fingerprint, ct) is { } replay)
        {
            await tx.CommitAsync(ct);
            return replay;
        }
        var work = await db.Set<MediaWorkOwnership>().SingleAsync(x => x.ItemId == confirmation.ItemId, ct);
        Require(!work.Archived && work.PrimaryLibraryId.HasValue && work.Revision == confirmation.ExpectedOwnershipRevision &&
            work.PrimaryLibraryId != confirmation.LibraryId, "shadow ownership changed");
        Require(await DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters()).AnyAsync(x => x.Id == work.ItemId && x.LibraryId == work.PrimaryLibraryId &&
            x.SourceRootDraftId == null, ct) && await db.MediaLibraries.AnyAsync(x => x.Id == confirmation.LibraryId, ct),
            "legacy work or target library unavailable");
        Require(await db.Set<MediaLibraryItemLink>().AnyAsync(x => x.ItemId == work.ItemId && x.LibraryId == work.PrimaryLibraryId && x.Status == "included", ct), "primary membership no longer current");
        var row = await db.Set<MediaLibraryItemLink>().SingleOrDefaultAsync(x => x.ItemId == work.ItemId && x.LibraryId == confirmation.LibraryId, ct);
        var old = await db.Set<MediaLibrarySourceLink>().Where(x => x.ItemId == work.ItemId && x.LibraryId == confirmation.LibraryId)
            .OrderBy(x => x.FileId).ToListAsync(ct);
        var oldMatrix = old.Select(x => new GraphPlannedSource(x.FileId, x.Revision, x.Status)).ToArray();
        Require(oldMatrix.SequenceEqual(confirmation.ExpectedExistingSources ?? []) &&
            (confirmation.Operation == "include" ? row == null && confirmation.ExpectedMembershipRevision == null
                : row != null && row.Revision == confirmation.ExpectedMembershipRevision &&
                    row.Status == (confirmation.Operation == "reinclude" ? "excluded" : "included")),
            "membership or source matrix changed");
        Require(confirmation.Operation != "replace_sources" ||
            !ids.SequenceEqual(old.Where(x => x.Status == "included").Select(x => x.FileId)), "membership scope unchanged");
        var domainFiles = await db.Set<MediaFileResourceLink>().Where(x => x.ItemId == work.ItemId && ids.Contains(x.FileId))
            .Select(x => x.FileId).ToListAsync(ct);
        Require(domainFiles.Count == ids.Length && await db.MediaFiles.IgnoreQueryFilters()
            .CountAsync(x => x.ItemId == work.ItemId && ids.Contains(x.Id) && x.SourceRootDraftId == null, ct) == ids.Length,
            "selected source is not a current legacy work file");
        if (row == null)
            db.Add(new MediaLibraryItemLink { LibraryId = confirmation.LibraryId, ItemId = work.ItemId });
        else
        {
            row.Status = "included";
            row.Revision++;
        }
        // A removed source remains a historical relationship row. No resource,
        // legacy file, unit progress or other library's source row is deleted.
        foreach (var link in old)
        {
            var desired = ids.Contains(link.FileId) ? "included" : "excluded";
            if (link.Status == desired) continue;
            link.Status = desired;
            link.Revision++;
        }
        foreach (var id in ids.Where(id => old.All(x => x.FileId != id)))
            db.Add(new MediaLibrarySourceLink { LibraryId = confirmation.LibraryId, ItemId = work.ItemId, FileId = id });
        work.Revision++;
        var result = new MembershipResult(work.ItemId, confirmation.LibraryId, work.Revision);
        Receipt(confirmation.RequestId, confirmation.ActorId, fingerprint, result, confirmation.Binding, confirmation.EvidenceDigest);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<MembershipRemovalResult> ConfirmMembershipRemovalAsync(ConfirmMembershipRemoval confirmation,
        CancellationToken ct = default)
    {
        Require(confirmation.RequestId != Guid.Empty && confirmation.ActorId > 0, "manual command identity required");
        ValidateBinding(confirmation.Binding, "membership_remove", confirmation.ItemId);
        Require(confirmation.Binding == null || confirmation.EvidenceDigest is { Length: 64 } && confirmation.EvidenceDigest.All(Uri.IsHexDigit), "verified membership removal evidence required");
        var fingerprint = Hash(new { Action = "library-membership-remove", Command = confirmation });
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await ReplayAsync<MembershipRemovalResult>(confirmation.RequestId, confirmation.ActorId, fingerprint, ct) is { } replay)
        {
            await tx.CommitAsync(ct);
            return replay;
        }
        var work = await db.Set<MediaWorkOwnership>().SingleAsync(x => x.ItemId == confirmation.ItemId, ct);
        Require(!work.Archived && work.PrimaryLibraryId.HasValue && work.Revision == confirmation.ExpectedOwnershipRevision &&
            work.PrimaryLibraryId != confirmation.LibraryId, "primary library removal requires transfer");
        Require(await db.MediaItems.IgnoreQueryFilters().AnyAsync(x => x.Id == work.ItemId &&
            x.LibraryId == work.PrimaryLibraryId && x.SourceRootDraftId == null, ct), "legacy primary no longer current");
        Require(await db.Set<MediaLibraryItemLink>().AnyAsync(x => x.ItemId == work.ItemId && x.LibraryId == work.PrimaryLibraryId && x.Status == "included", ct), "primary membership no longer current");
        var row = await db.Set<MediaLibraryItemLink>().SingleAsync(x => x.ItemId == work.ItemId && x.LibraryId == confirmation.LibraryId, ct);
        var links = await db.Set<MediaLibrarySourceLink>().Where(x => x.ItemId == work.ItemId && x.LibraryId == confirmation.LibraryId)
            .OrderBy(x => x.FileId).ToListAsync(ct);
        Require(row.Status == "included" && row.Revision == confirmation.ExpectedMembershipRevision &&
            links.Select(x => new GraphPlannedSource(x.FileId, x.Revision, x.Status)).SequenceEqual(confirmation.ExpectedSources),
            "membership or source matrix changed");
        row.Status = "excluded"; row.Revision++;
        foreach (var link in links.Where(x => x.Status != "excluded"))
        {
            link.Status = "excluded";
            link.Revision++;
        }
        work.Revision++;
        var result = new MembershipRemovalResult(work.ItemId, confirmation.LibraryId, work.Revision, row.Revision, row.Status);
        Receipt(confirmation.RequestId, confirmation.ActorId, fingerprint, result, confirmation.Binding, confirmation.EvidenceDigest);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    // Changes the shadow graph only. The legacy item and all production consumers
    // remain authoritative until a separately validated migration is implemented.
    public async Task<OwnershipTransferResult> ConfirmShadowOwnershipTransferAsync(
        ConfirmShadowOwnershipTransfer confirmation, CancellationToken ct = default)
    {
        Require(confirmation.RequestId != Guid.Empty && confirmation.ActorId > 0 &&
            confirmation.FromLibraryId != confirmation.ToLibraryId &&
            (confirmation.FromLibraryId == confirmation.LegacyLibraryId || confirmation.ToLibraryId == confirmation.LegacyLibraryId),
            "explicit shadow transfer or revert required");
        ValidateBinding(confirmation.Binding, "ownership_transfer", confirmation.ItemId);
        Require(confirmation.EvidenceDigest is { Length: 64 } && confirmation.EvidenceDigest.All(Uri.IsHexDigit),
            "verified ownership evidence required");
        var fingerprint = Hash(new { Action = "shadow-ownership-transfer", Command = confirmation });
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await ReplayAsync<OwnershipTransferResult>(confirmation.RequestId, confirmation.ActorId, fingerprint, ct) is { } replay)
        {
            await tx.CommitAsync(ct);
            return replay;
        }
        var work = await db.Set<MediaWorkOwnership>().SingleAsync(x => x.ItemId == confirmation.ItemId, ct);
        Require(!work.Archived && work.PrimaryLibraryId == confirmation.FromLibraryId &&
            work.Revision == confirmation.ExpectedOwnershipRevision, "shadow ownership changed");
        Require(await db.MediaItems.IgnoreQueryFilters().AnyAsync(x => x.Id == work.ItemId &&
            x.LibraryId == confirmation.LegacyLibraryId && x.SourceRootDraftId == null, ct),
            "legacy work authority changed");
        Require(await db.MediaLibraries.CountAsync(x => x.Id == confirmation.FromLibraryId ||
            x.Id == confirmation.ToLibraryId, ct) == 2, "transfer library unavailable");
        var from = await ReadMembershipStateAsync(work.ItemId, confirmation.FromLibraryId, ct);
        var to = await ReadMembershipStateAsync(work.ItemId, confirmation.ToLibraryId, ct);
        Require(from?.Status == "included" && to?.Status == "included" &&
            SameMembershipState(from, confirmation.ExpectedFrom) && SameMembershipState(to, confirmation.ExpectedTo),
            "transfer membership changed");
        work.PrimaryLibraryId = confirmation.ToLibraryId;
        work.Revision++;
        var result = new OwnershipTransferResult(work.ItemId, confirmation.FromLibraryId, confirmation.ToLibraryId,
            confirmation.LegacyLibraryId, work.Revision, confirmation.ToLibraryId == confirmation.LegacyLibraryId
                ? "legacy_authority" : "shadow_only_not_migrated");
        Receipt(confirmation.RequestId, confirmation.ActorId, fingerprint, result, confirmation.Binding, confirmation.EvidenceDigest);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
