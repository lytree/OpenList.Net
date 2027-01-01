using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;

namespace OpenList.Media.Services;

internal sealed record PrimaryMetadataRuntime(bool IsolatedEnabled, bool AutoRunEnabled = false);
internal sealed record PrimaryPolicyInput(long ExpectedRevision, string Mode, string[] Sources, string Language);
internal sealed record PrimaryScrapeInput(string? Source = null, string? ExternalId = null);
internal sealed record PrimaryApplyInput(Guid OperationId);
internal sealed record PrimaryPreviewResult(string Source, Guid? OperationId, string? ExternalId, MediaMetadata? Candidate, IReadOnlyList<MetadataSearchResult>? Candidates, bool RequiresSelection, string[] ProtectedFields, object Current, PrimaryMetadataStamp Stamp);
internal sealed record PrimaryMetadataStamp(long ItemId, long LibraryId, long OwnershipRevision, long PolicyRevision, long ItemRevision, string ItemFingerprint);
internal sealed record PrimaryMetadataCandidate(MediaMetadata Metadata, string ItemFingerprint);
internal sealed record PrimaryMetadataContext(PrimaryMetadataStamp Stamp, MediaItem Item, PrimaryMetadataPolicy Policy);

/// <summary>Separate, revision-fenced primary metadata path. No source directory is written by scraping.</summary>
internal sealed class PrimaryMetadataService(OpenListDbContext db, TimeProvider clock, IPrimaryMetadataProviderResolver? resolver = null)
{
    private async Task<IMetadataProvider?> ResolveProviderAsync(PrimaryMetadataStamp stamp,string source,CancellationToken ct)
    {
        if(resolver==null) return null; // missing trusted host is closed, never falls back to legacy
        var result=await resolver.ResolveAsync(new(stamp.ItemId,stamp.LibraryId,stamp.OwnershipRevision,
            stamp.PolicyRevision,stamp.ItemRevision,stamp.ItemFingerprint),source,ct);
        return result?.Name==source?result:null;
    }
    internal async Task<IReadOnlyList<PrimaryMetadataSourceStatus>?> SourceCatalogAsync(long library, CancellationToken ct) =>
        resolver == null ? null : await resolver.ListSourcesAsync(library, ct);

    internal static string[] Sources(PrimaryMetadataPolicy p) =>
        JsonSerializer.Deserialize<string[]>(p.SourcesJson) ?? [];

    internal static Task<bool> OwnedByPrimaryPipelineAsync(OpenListDbContext db, long id, CancellationToken ct) =>
        (from owner in db.Set<MediaWorkOwnership>() join item in db.MediaItems.IgnoreQueryFilters() on owner.ItemId equals item.Id
         where owner.ItemId == id && (owner.Archived || owner.PrimaryLibraryId != item.LibraryId ||
         db.Set<PrimaryMetadataPolicy>().Any(policy=>policy.LibraryId==owner.PrimaryLibraryId)) select owner.ItemId).AnyAsync(ct);
    internal Task<PrimaryMetadataContext?> CaptureAsync(long id, CancellationToken ct) => CaptureAsync(db, id, ct);

    // The set query is shared with paginated receipt browsing. Keep ordinary global query
    // filters; do not use a receipt or historical target as evidence of current eligibility.
    internal static IQueryable<MediaItem> EligibleItems(OpenListDbContext db) =>
        from item in DirectoryWork.Query(db.MediaItems.AsNoTracking())
        join owner in db.Set<MediaWorkOwnership>() on item.Id equals owner.ItemId
        where item.SourceRootDraftId == null && !owner.Archived && owner.PrimaryLibraryId.HasValue
        where db.Set<MediaLibraryItemLink>().Any(x => x.ItemId == item.Id &&
            x.LibraryId == owner.PrimaryLibraryId && x.Status == "included")
        where db.Set<PrimaryMetadataPolicy>().Any(x => x.LibraryId == owner.PrimaryLibraryId)
        where db.MediaLibraries.Any(x => x.Id == owner.PrimaryLibraryId)
        where !db.Set<LibraryProfile>().Any(x => x.LibraryId == owner.PrimaryLibraryId && x.Offline)
        where !db.MediaContentPublications.Any(x => x.LibraryId == owner.PrimaryLibraryId || x.LibraryId == item.LibraryId)
        where !db.MediaContentPublicationStates.Any(x => x.LibraryId == owner.PrimaryLibraryId || x.LibraryId == item.LibraryId)
        where !db.MediaContentPublicationHistories.Any(x => x.LibraryId == owner.PrimaryLibraryId || x.LibraryId == item.LibraryId)
        where !db.MediaContentDrafts.Any(x => x.LibraryId == owner.PrimaryLibraryId || x.LibraryId == item.LibraryId)
        select item;
    internal static async Task<PrimaryMetadataContext?> CaptureAsync(OpenListDbContext db, long id, CancellationToken ct)
    {
        var item = await EligibleItems(db).SingleOrDefaultAsync(x => x.Id == id, ct);
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        if (item == null || !DirectoryWork.IsDirectory(item) || item.AdditionalReadOnly || owner is not { Archived: false, PrimaryLibraryId: long library })
            return null;
        if (!await db.Set<MediaLibraryItemLink>().AnyAsync(x => x.ItemId == id && x.LibraryId == library && x.Status == "included", ct))
            return null;
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.LibraryId == library, ct);
        if (policy == null || !await db.MediaLibraries.AnyAsync(x => x.Id == library, ct) ||
            await db.Set<LibraryProfile>().AnyAsync(x => x.LibraryId == library && x.Offline, ct))
            return null;
        // Protected content uses its established publication workflow, never this experiment.
        foreach (var lib in new[] {library, item.LibraryId}.Distinct())
            if (await db.MediaContentPublications.AnyAsync(x => x.LibraryId == lib, ct) ||
                await db.MediaContentPublicationStates.AnyAsync(x => x.LibraryId == lib, ct) ||
                await db.MediaContentPublicationHistories.AnyAsync(x => x.LibraryId == lib, ct) ||
                await db.MediaContentDrafts.AnyAsync(x => x.LibraryId == lib, ct)) return null;
        return new(new(id, library, owner.Revision, policy.Revision, item.Revision, Fingerprint(item)), item, policy);
    }

    internal async Task<PrimaryMetadataPolicy> SavePolicyAsync(long library, PrimaryPolicyInput input, CancellationToken ct)
    {
        if (!new[] {"manual", "confirm_first", "automatic"}.Contains(input.Mode) ||
            input.Sources == null || input.Sources.Length is < 1 or > 16 ||
            input.Sources.Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.Sources.Length ||
            input.Sources.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 128 || x != x.Trim() || MediaFieldOwners.Rank(x) >= 2) ||
            string.IsNullOrWhiteSpace(input.Language) || input.Language.Length > 32 ||
            !input.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidOperationException("primary_policy_invalid");
        foreach(var source in input.Sources)
            if(resolver==null || !await resolver.IsKnownSourceAsync(library,source,ct))
                throw new InvalidOperationException("primary_policy_source_unknown");
        using var lease = MediaLibraryLease.TryAcquire(db, library) ?? throw new InvalidOperationException("primary_busy");
        if (!await db.MediaLibraries.AnyAsync(x => x.Id == library, ct))
            throw new InvalidOperationException("primary_library_missing");
        var policy = await db.Set<PrimaryMetadataPolicy>().SingleOrDefaultAsync(x => x.LibraryId == library, ct);
        if ((policy?.Revision ?? 0) != input.ExpectedRevision) throw new InvalidOperationException("primary_policy_changed");
        if (policy == null)
        {
            policy = new() { LibraryId = library };
            db.Add(policy);
        }
        else policy.Revision++;
        policy.Mode = input.Mode;
        policy.SourcesJson = JsonSerializer.Serialize(input.Sources);
        policy.Language = input.Language;
        await db.SaveChangesAsync(ct);
        return policy;
    }

    internal async Task<PrimaryPreviewResult> PreviewAsync(long id, long actor, string session, PrimaryScrapeInput input, CancellationToken ct)
    {
        var context = await CaptureAsync(id, ct) ?? throw new InvalidOperationException("primary_unavailable");
        var (stamp, item, policy) = context;
        if (input.ExternalId is { Length: > 256 } || input.Source is { Length: > 128 })
            throw new InvalidOperationException("primary_input_invalid");
        var sources = Sources(policy);
        if (input.Source != null && !sources.Contains(input.Source)) throw new InvalidOperationException("primary_source_not_selected");
        if (input.ExternalId != null && input.Source == null) throw new InvalidOperationException("primary_source_required");
        if (input.Source == null && policy.Mode != "manual" && item.Type == MediaLibraryType.Mixed)
            throw new InvalidOperationException("primary_mixed_type_requires_review");
        var pool = input.Source == null ? sources : [input.Source];
        foreach (var source in pool)
        {
            var provider = await ResolveProviderAsync(stamp,source,ct);
            // Do not silently fall through disabled/unconfigured selected source.
            if (provider == null || !await provider.IsConfiguredAsync(ct))
                throw new InvalidOperationException("primary_source_unavailable");
            MediaMetadata? result;
            if (input.ExternalId == null)
            {
                var candidates = await provider.SearchAsync(item.Title, item.Year, item.Type, policy.Language, ct);
                if ((await CaptureAsync(id, ct))?.Stamp != stamp) throw new InvalidOperationException("primary_context_changed");
                if (candidates.Count == 0) continue;
                if (candidates.Count > 500 || candidates.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 256 || string.IsNullOrWhiteSpace(c.Title)))
                    throw new InvalidOperationException("primary_search_result_invalid");
                // Manual search returns candidates only. Automatic matching requires a unique exact title/year.
                var exact = candidates.Where(c => string.Equals(c.Title.Trim(), item.Title.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    (item.Year == null || c.Year == item.Year)).ToArray();
                if (policy.Mode == "manual" || exact.Length != 1)
                    return new(source,null,null,null,candidates.Take(50).ToArray(),true,[],new {item.Title},stamp);
                result = await provider.GetAsync(exact[0].Id, item.Type, policy.Language, ct);
                if (result != null && result.Id != exact[0].Id) throw new InvalidOperationException("primary_detail_identity_changed");
            }
            else result = await provider.GetAsync(input.ExternalId, item.Type, policy.Language, ct);
            if (result == null || string.IsNullOrWhiteSpace(result.Id) || result.Id.Length > 256 || string.IsNullOrWhiteSpace(result.Title)) throw new InvalidOperationException("primary_detail_unavailable");
            if (input.ExternalId != null && result.Id != input.ExternalId) throw new InvalidOperationException("primary_detail_identity_changed");
            var json = JsonSerializer.Serialize(new PrimaryMetadataCandidate(result, stamp.ItemFingerprint));
            if (json.Length > 1_000_000) throw new InvalidOperationException("primary_detail_limit");
            if ((await CaptureAsync(id, ct))?.Stamp != stamp) throw new InvalidOperationException("primary_context_changed");
            var op = new WorkMetadataOperation { Id = Guid.NewGuid(), ActorId = actor, SessionDigest = session, ItemId = id,
                LibraryId = stamp.LibraryId, ItemRevision = stamp.ItemRevision, OwnershipRevision = stamp.OwnershipRevision,
                PolicyRevision = stamp.PolicyRevision, Source = source, ExternalId = result.Id, CandidateJson = json,
                CreatedAt = clock.GetUtcNow() };
            db.Add(op);
            await db.SaveChangesAsync(ct);
            return new(source,op.Id,result.Id,result,null,false,item.FieldOwners.Where(x => MediaFieldOwners.Rank(x.Value) >= 2).Select(x => x.Key).ToArray(), new {item.Title,item.OriginalTitle,item.Year,item.Overview,item.Rating},stamp);
        }
        throw new InvalidOperationException("primary_no_match");
    }

    /// <summary>Explicitly trigger policy-controlled refresh. In confirm-first mode only an existing accepted
    /// external identity is reused; automatic initial match still requires unambiguous title/year and confidence.</summary>
    internal async Task<object> RefreshAsync(long id, long actor, string session, CancellationToken ct)
    {
        var current=await CaptureAsync(id,ct) ?? throw new InvalidOperationException("primary_unavailable");
        var policy=current.Policy;
        var previous=await db.Set<WorkMetadataRevision>().AsNoTracking().Where(x=>x.ItemId==id)
            .OrderByDescending(x=>x.Revision).FirstOrDefaultAsync(ct);
        if(policy.Mode=="manual" || (policy.Mode=="confirm_first" && previous==null))
            return await PreviewAsync(id,actor,session,new(),ct);
        PrimaryScrapeInput input=previous!=null && previous.AuthorityRevision==current.Stamp.OwnershipRevision && previous.PolicyRevision==current.Stamp.PolicyRevision && Sources(policy).Contains(previous.Provider)
            ? new(previous.Provider,previous.ExternalId) : new();
        if(policy.Mode=="confirm_first" && input.ExternalId==null) throw new InvalidOperationException("primary_confirm_required");
        var preview=await PreviewAsync(id,actor,session,input,ct);
        if(preview.OperationId==null || preview.Candidate==null) return preview;
        var candidate=preview.Candidate;
        if(input.ExternalId==null &&
            (candidate.Confidence is double confidence && (!double.IsFinite(confidence) || confidence<0.9 || confidence>1) ||
            !string.Equals(candidate.Title.Trim(),current.Item.Title.Trim(),StringComparison.OrdinalIgnoreCase) ||
            current.Item.Year==null || candidate.Year!=current.Item.Year))
            return preview;
        var applied=await ApplyAsync(id,preview.OperationId.Value,actor,session,ct);
        return new {operationId=applied.Id,applied.State,applied.AppliedRevision,applied.Error};
    }
    internal async Task<WorkMetadataOperation> ApplyAsync(long id, Guid opId, long actor, string session, CancellationToken ct)
    {
        var op = await db.Set<WorkMetadataOperation>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == opId && x.ItemId == id, ct)
            ?? throw new InvalidOperationException("primary_operation_missing");
        if (op.ActorId != actor || op.SessionDigest != session) throw new InvalidOperationException("primary_session_changed");
        if (op.State == "applied") return op;
        if (op.State != "awaiting_confirmation" || clock.GetUtcNow() - op.CreatedAt > TimeSpan.FromMinutes(15))
            throw new InvalidOperationException("primary_preview_expired");
        var candidate = JsonSerializer.Deserialize<PrimaryMetadataCandidate>(op.CandidateJson) ?? throw new InvalidOperationException("primary_candidate_invalid");
        var expected = new PrimaryMetadataStamp(id, op.LibraryId, op.OwnershipRevision, op.PolicyRevision, op.ItemRevision, candidate.ItemFingerprint);
        var current = await CaptureAsync(id, ct);
        if (current?.Stamp != expected) throw new InvalidOperationException("primary_context_changed");
        var provider = await ResolveProviderAsync(expected,op.Source,ct);
        if (provider == null || !await provider.IsConfiguredAsync(ct)) throw new InvalidOperationException("primary_source_unavailable");
        var meta = await provider.GetAsync(op.ExternalId,current.Item.Type,current.Policy.Language,ct);
        if(meta==null || meta.Id!=op.ExternalId || JsonSerializer.Serialize(meta)!=JsonSerializer.Serialize(candidate.Metadata))
            throw new InvalidOperationException("primary_detail_changed_repreview_required");
        if((await CaptureAsync(id,ct))?.Stamp!=expected)throw new InvalidOperationException("primary_context_changed");
        var overwrite = current.Policy.Mode != "confirm_first" ||
            !await db.Set<WorkMetadataRevision>().AnyAsync(x => x.ItemId == id, ct);
        var assets = new List<WorkMetadataAsset>();
        foreach (var (kind, path, field) in new[] { ("poster", meta.PosterPath, "poster_path"), ("backdrop", meta.BackdropPath, "backdrop_path") })
        {
            if (string.IsNullOrWhiteSpace(path) || !MediaFieldOwners.CanWrite(current.Item.FieldOwners, field, op.Source)) continue;
            if (!overwrite && (await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == id && x.Kind == kind, ct) ||
                (kind == "poster" ? current.Item.PosterPath : current.Item.BackdropPath) != null)) continue;
            byte[]? bytes;
            try { bytes = await provider.GetImageAsync(path, ct); }
            catch (HttpRequestException) { bytes = null; }
            catch (TimeoutException) { bytes = null; }
            catch (PluginException e) when (e.Kind is PluginErrorKind.NotFound or PluginErrorKind.TemporarilyUnavailable or PluginErrorKind.RateLimited) { bytes = null; }
            var content = TypeOf(bytes);
            if (content != null) assets.Add(new() { ItemId = id, Kind = kind, Source = op.Source, ContentType = content,
                Bytes = bytes!, Digest = Convert.ToHexString(SHA256.HashData(bytes!)) });
        }

        // The same lease is acquired by ownership transfer before it can change either library.
        using var lease = MediaLibraryLease.TryAcquire(db, op.LibraryId) ?? throw new InvalidOperationException("primary_busy");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // A row write lock (not a mere read) fences ownership and policy across processes.
        if (await db.Set<MediaWorkOwnership>().Where(x => x.ItemId == id && x.PrimaryLibraryId == op.LibraryId &&
            x.Revision == op.OwnershipRevision && !x.Archived).ExecuteUpdateAsync(x => x.SetProperty(y => y.Revision, y => y.Revision), ct) != 1 ||
            await db.Set<PrimaryMetadataPolicy>().Where(x => x.LibraryId == op.LibraryId && x.Revision == op.PolicyRevision)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Revision, y => y.Revision), ct) != 1)
            throw new InvalidOperationException("primary_context_changed");
        if (await db.MediaItems.Where(x => x.Id == id && x.Revision == op.ItemRevision).ExecuteUpdateAsync(x => x.SetProperty(y => y.Revision, y => y.Revision), ct) != 1 ||
            (await CaptureAsync(id, ct))?.Stamp != expected) throw new InvalidOperationException("primary_context_changed");
        var item = await db.MediaItems.SingleAsync(x => x.Id == id, ct);
        var trackedOp = await db.Set<WorkMetadataOperation>().SingleAsync(x => x.Id == op.Id, ct);
        if (trackedOp.State != "awaiting_confirmation") throw new InvalidOperationException("primary_operation_changed");
        var revision = (await db.Set<WorkMetadataRevision>().Where(x => x.ItemId == id).MaxAsync(x => (long?)x.Revision, ct) ?? 0) + 1;
        ApplyFields(item, meta, op.Source, overwrite);
        await ApplyRelatedFieldsAsync(item, meta, op.Source, overwrite, ct);
        // Asset bytes are the master references, not physical source paths. An unavailable
        // replacement never erases the previously accepted image.
        var fieldOwners = new Dictionary<string,string>(item.FieldOwners, StringComparer.Ordinal);
        foreach (var asset in assets) fieldOwners[asset.Kind == "poster" ? "poster_path" : "backdrop_path"] = op.Source;
        item.FieldOwnersJson = MediaFieldOwners.Serialize(fieldOwners);
        var persons = await (from link in db.MediaItemPersons.AsNoTracking()
            join person in db.MediaPersons.AsNoTracking() on link.PersonId equals person.Id
            where link.ItemId == item.Id orderby link.Order, link.Id
            select new { person.Name, link.Role, link.Character, link.Order }).ToArrayAsync(ct);
        var studio = await db.MediaStudios.Where(x=>x.Id==item.StudioId).Select(x=>x.Name).SingleOrDefaultAsync(ct);
        var series = await db.MediaSeries.Where(x=>x.Id==item.SeriesId).Select(x=>x.Name).SingleOrDefaultAsync(ct);
        item.UpdatedAt = clock.GetUtcNow();
        item.Revision++;
        var metadataRevision = new WorkMetadataRevision { ItemId = id, Revision = revision, AuthorityRevision = op.OwnershipRevision,
            PolicyRevision = op.PolicyRevision, LibraryId = op.LibraryId, Provider = op.Source, ExternalId = op.ExternalId,
            MetadataJson = JsonSerializer.Serialize(new { item.Title, item.OriginalTitle, item.Year, item.Overview, item.Rating, item.Genres,
                Persons=persons, Studio=studio, Series=series, item.Type, item.FieldOwners }), CreatedAt = clock.GetUtcNow() };
        db.Add(metadataRevision);
        var targets = await db.Set<WorkMetadataSyncTarget>().AsNoTracking().Where(x => x.ItemId == id && x.Enabled).Take(101).ToArrayAsync(ct);
        if (targets.Length > 100) throw new InvalidOperationException("sync_target_limit");
        foreach (var target in targets) db.Add(PrimaryMetadataSyncService.NewReceipt(target, metadataRevision, clock.GetUtcNow()));
        foreach (var asset in assets) { asset.Revision = revision; db.Add(asset); }
        trackedOp.AppliedRevision = revision; trackedOp.State = "applied"; trackedOp.Revision++;
        if ((!string.IsNullOrWhiteSpace(meta.PosterPath) && !assets.Any(x => x.Kind == "poster")) ||
            (!string.IsNullOrWhiteSpace(meta.BackdropPath) && !assets.Any(x => x.Kind == "backdrop")))
            trackedOp.Error = "image_preserved_or_unavailable";
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return trackedOp;
    }

    private async Task ApplyRelatedFieldsAsync(MediaItem item, MediaMetadata meta, string source, bool overwrite, CancellationToken ct)
    {
        var owners=new Dictionary<string,string>(item.FieldOwners,StringComparer.Ordinal);
        if (MediaFieldOwners.CanWrite(owners,"studio",source) && (overwrite || item.StudioId==null) && !string.IsNullOrWhiteSpace(meta.Studio))
        { item.StudioId=await MediaTaxonomySync.ResolveStudioAsync(db,clock.GetUtcNow(),meta.Studio,ct); owners["studio"]=source; }
        if (MediaFieldOwners.CanWrite(owners,"series",source) && (overwrite || item.SeriesId==null) && !string.IsNullOrWhiteSpace(meta.Series))
        { item.SeriesId=await MediaTaxonomySync.ResolveSeriesAsync(db,clock.GetUtcNow(),meta.Series,ct); owners["series"]=source; }
        if (MediaFieldOwners.CanWrite(owners,"persons",source) && meta.Persons.Count>0 &&
            (overwrite || !await db.MediaItemPersons.AnyAsync(x=>x.ItemId==item.Id,ct)))
        {
            // The canonical person model uses TMDB IDs; other provider identities must not collide.
            // Do not persist provider-controlled artwork paths as public person images.
            await MediaPersonSync.ReplaceAsync(db,clock,item.Id,meta.Persons.Select(p=>new MediaPersonSync.Entry(
                p.Name,source=="tmdb"?p.ProviderId:null,p.Role,p.Character,null,p.Order)),ct);
            owners["persons"]=source;
        }
        item.FieldOwnersJson=MediaFieldOwners.Serialize(owners);
    }

    private static string Fingerprint(MediaItem item) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        item.Title, item.Year, item.OriginalTitle, item.Overview, item.FieldOwnersJson, item.Rating, item.PosterPath,
        item.BackdropPath, item.GenresJson, item.Code, item.TmdbId, item.StudioId, item.SeriesId, item.UpdatedAt, item.Type, item.Status
    })));
    private static string? TypeOf(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 8 || bytes.Length > 16 * 1024 * 1024) return null;
        if (bytes.AsSpan(0, 3).SequenceEqual(new byte[] {255,216,255})) return "image/jpeg";
        if (bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})) return "image/png";
        return null;
    }

    private static void ApplyFields(MediaItem item, MediaMetadata meta, string source, bool overwrite)
    {
        var owners = new Dictionary<string,string>(item.FieldOwners, StringComparer.Ordinal);
        void Write<T>(string field, T value, bool present, Action<T> setter)
        {
            if (value == null || (!overwrite && present) || !MediaFieldOwners.CanWrite(owners, field, source)) return;
            if (value is string text && string.IsNullOrWhiteSpace(text)) return;
            setter(value); owners[field] = source;
        }
        Write("title", meta.Title, !string.IsNullOrWhiteSpace(item.Title), v => item.Title = v);
        Write("original_title", meta.OriginalTitle, item.OriginalTitle != null, v => item.OriginalTitle = v);
        Write("overview", meta.Overview, item.Overview != null, v => item.Overview = v);
        Write("year", meta.Year, item.Year != null, v => item.Year = v);
        Write("rating", meta.Rating is double r && double.IsFinite(r) && r >= 0 && r <= 10 ? meta.Rating : null, item.Rating != null, v => item.Rating = v);
        if (meta.Genres.Count > 0) Write("genres", meta.Genres, item.Genres.Count > 0, v => item.SetGenres(v));
        if (source == "tmdb") Write("tmdb_id", meta.Id, item.TmdbId != null, v => item.TmdbId = v);
        if (source == "code") Write("code", meta.Id, item.Code != null, v => item.Code = v);
        item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
        if (overwrite || string.IsNullOrEmpty(item.MetadataProvider)) item.MetadataProvider = source;
        item.Status = MediaItemStatus.Matched;
    }
}
