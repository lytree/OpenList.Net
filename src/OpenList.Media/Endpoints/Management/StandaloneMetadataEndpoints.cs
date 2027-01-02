using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Dedicated metadata-only isolation gate; never configuration-driven.
internal sealed record StandaloneMetadataRuntime(bool IsolatedEnabled);

internal static class StandaloneMetadataEndpoints
{
    private const string Operation = "standalone_metadata_grant_v1";
    private const int Limit = 100;
    private const int GrantLimit = 1000;

    internal sealed record GrantCommand(Guid RequestId, long UserId, bool Allowed, long LibraryRevision, long? ExpectedRevision, string ScopeDigest);
    private sealed record WorkScope(long UserId, string UserDigest, long LibraryId, string RootIdentity, long RootVersion, string RootPathDigest,
        DateTimeOffset LibraryCreatedAt, DateTimeOffset LibraryUpdatedAt, int? ProfileRevision, long ItemId, DateTimeOffset CreatedAt, long ItemRevision,
        long OwnershipRevision, long MembershipRevision, long LibraryGrantRevision, long LibraryGrantActor, DateTimeOffset LibraryGrantChangedAt);
    private sealed record GrantEvidence(string Operation, GrantCommand Command, long LibraryId, long ItemId, string AdminTokenDigest,
        string AdminActorDigest, long Revision, long ChangedBy, DateTimeOffset ChangedAt, string ScopeDigest);
    private sealed record MetadataWork(long ItemId, long LibraryId, long Revision, string Title, MediaLibraryType Type, string? OriginalTitle,
        int? Year, string? Overview, int FileCount = 0, bool HasSource = false);

    internal static void MapStandaloneMetadataGrants(this RouteGroupBuilder manage)
    {
        var group = manage.MapGroup("/standalone-metadata").WithMetadata(new DisableCorsAttribute());
        group.MapGet("/capability", ManageCapabilityAsync);
        group.MapGet("/libraries/{libraryId:long}/works/{itemId:long}/readers", ReadersAsync);
        group.MapPost("/libraries/{libraryId:long}/works/{itemId:long}/grant", GrantAsync);
    }

    internal static void MapStandaloneMetadataReaders(this RouteGroupBuilder media)
    {
        var group = media.MapGroup("/standalone-metadata").WithMetadata(new DisableCorsAttribute());
        group.MapGet("/libraries/{libraryId:long}/works", ListAsync);
        group.MapGet("/libraries/{libraryId:long}/works/{itemId:long}", DetailAsync);
    }

    private static void PrivateResponse(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    }

    private static bool Enabled(HttpContext http) =>
        http.RequestServices.GetRequiredService<StandaloneMetadataRuntime>().IsolatedEnabled &&
        http.RequestServices.GetRequiredService<StandaloneWorkRuntime>().IsolatedEnabled &&
        http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().IsolatedEnabled &&
        http.RequestServices.GetRequiredService<ResourceGraphRuntime>().IsolatedEnabled &&
        ContentPlaybackGrantEndpoints.Local(http);

    private static long AdminId(HttpContext http)
    {
        var standalone = http.RequestServices.GetRequiredService<StandaloneWorkRuntime>().AdminUserId;
        return standalone > 0 && standalone == http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().GrantAdminUserId
            ? standalone : 0;
    }

    private static async Task<(User Actor, ContentPlaybackAuthProof Proof)?> AuthAsync(HttpContext http, OpenListDbContext db, bool manage)
    {
        if (!Enabled(http) || AdminId(http) <= 0) return null;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        return auth is { } a && a.Actor.Id > 0 && (!manage || a.Actor.Id == AdminId(http)) ? a : null;
    }

    private static string Digest<T>(T data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    private static async Task<MediaLibrary?> LibraryAsync(HttpContext http, OpenListDbContext db, MountService mount, long libraryId, CancellationToken ct)
    {
        var owner = AdminId(http);
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == libraryId && l.CreatedBy == owner && l.Private &&
            !db.Set<LibraryProfile>().Any(p => p.LibraryId == l.Id && p.Offline) &&
            !db.MediaContentPublications.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentPublicationStates.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentPublicationHistories.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentDrafts.Any(x => x.LibraryId == l.Id), ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion) ||
            !MediaScanRootPlan.IsCanonicalPath(library.Path)) return null;
        // This verifies the current library configuration only. It neither
        // reads any resource nor treats the root as the standalone work's path.
        var roots = await MediaRootReadScope.CaptureAsync(db, mount, ct);
        return roots.AllowsOwnedMetadata(library.Id, library.Path) ? library : null;
    }

    internal static async Task<StandaloneWorkResult?> ReadCreationEvidenceAsync(OpenListDbContext db, MediaItem item, long admin, CancellationToken ct)
    {
        var marker = "\"Result\":{\"ItemId\":" + item.Id.ToString(CultureInfo.InvariantCulture) + ",";
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => r.ActorId == admin &&
            r.ResultJson.Contains("\"Action\":\"standalone_metadata_create\"") &&
            r.ResultJson.Contains(marker)).Take(2).ToListAsync(ct);
        if (receipts.Count != 1 || receipts[0].ResultJson.Length > 8192) return null;
        try
        {
            var receipt = JsonSerializer.Deserialize<GraphReceiptEnvelope<StandaloneWorkResult>>(receipts[0].ResultJson);
            return receipt is { Binding.Action: "standalone_metadata_create", Result: not null } &&
                receipt.Binding.ItemId == item.LibraryId && receipt.Binding.PreviewId != Guid.Empty &&
                receipt.Result.ItemId == item.Id && receipt.Result.LibraryId == item.LibraryId &&
                receipt.Result.CreatedAt.UtcTicks / 10 == item.CreatedAt.UtcTicks / 10 ? receipt.Result : null;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task<bool> HasCreationEvidenceAsync(OpenListDbContext db, MediaItem item, long admin, CancellationToken ct) =>
        await ReadCreationEvidenceAsync(db, item, admin, ct) != null;

    // A2.2c: the old metadata-only ACL cannot authorize a provider/mixed
    // revision. This is a denial boundary, not a mixed-history verifier or a
    // new grant. Pending/non-applied evidence alone is not provider metadata.
    private static bool SuspiciousOwners(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        if (json.Length > 1024 || json.Contains("standalone-provider", StringComparison.Ordinal)) return true;
        try
        {
            using var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) return true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return parsed.RootElement.EnumerateObject().Any(p => !seen.Add(p.Name) ||
                p.Name is not ("title" or "original_title" or "year" or "overview") ||
                p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != MediaFieldOwners.Manual);
        }
        catch (JsonException) { return true; }
    }

    private static async Task<bool> HasUnreviewedProviderHistoryAsync(OpenListDbContext db, MediaItem item, long admin, CancellationToken ct)
    {
        if (SuspiciousOwners(item.FieldOwnersJson) ||
            await db.Set<WorkMetadataRevision>().AnyAsync(r => r.ItemId == item.Id &&
                (r.Provider != MediaFieldOwners.Manual || !r.ExternalId.StartsWith("standalone_manual_metadata_v1:")), ct))
            return true;

        // Indexed work identity; malformed/nonmatching or applied events deny
        // even when the current owner label or other evidence is missing.
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == item.Id)
            .Take(GrantLimit + 1).ToListAsync(ct);
        if (events.Count > GrantLimit || events.Any(e => !StandaloneProviderTextEventRules.Valid(e) || e.Status == "applied" ||
            e.ActorId != admin || e.LibraryId != item.LibraryId || e.ExpectedItemRevision > item.Revision)) return true;
        var requestIds = new HashSet<Guid>();
        var pending = 0;
        foreach (var group in events.GroupBy(e => e.OperationId))
        {
            var pair = group.OrderBy(e => e.Phase).ToArray();
            if (pair.Length is < 1 or > 2 || pair[0].Phase != 1 || !requestIds.Add(pair[0].RequestId) ||
                pair.Length == 2 && !StandaloneProviderTextEventRules.MatchingTerminal(pair[0], pair[1])) return true;
            if (pair.Length == 1) pending++;
        }
        if (pending > 1 || requestIds.Count > 0 && await db.Set<ResourceGraphReceipt>().AnyAsync(r => requestIds.Contains(r.RequestId), ct))
            return true;

        // Canonical typed provider receipts are independently a denial marker,
        // even if an invalid archive/row lost the corresponding ledger/history.
        // Use only exact item identity delimiters (not a substring of another ID).
        var id = item.Id.ToString(CultureInfo.InvariantCulture);
        var resultMarker = "\"Result\":{\"ItemId\":" + id + ",";
        var resultOnlyMarker = "\"Result\":{\"ItemId\":" + id + "}";
        var bindingMarker = "\",\"ItemId\":" + id + "},\"Result\":";
        var possible = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r =>
            r.ResultJson.Contains(resultMarker) || r.ResultJson.Contains(resultOnlyMarker) || r.ResultJson.Contains(bindingMarker))
            .Select(r => r.ResultJson).Take(GrantLimit + 1).ToListAsync(ct);
        if (possible.Count > GrantLimit) return true;
        foreach (var json in possible)
        {
            if (json.Length > 8192) return true;
            try
            {
                using var parsed = JsonDocument.Parse(json);
                var root = parsed.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Binding", out var binding) &&
                    binding.ValueKind == JsonValueKind.Object && binding.TryGetProperty("Action", out var action) &&
                    action.ValueKind == JsonValueKind.String && action.GetString()?.StartsWith("standalone_provider", StringComparison.Ordinal) == true)
                    return true;
            }
            catch (JsonException)
            {
                if (json.Contains("standalone_provider", StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }
    private static async Task<(WorkScope Scope, MediaItem Item, MediaGraphConsumerGrant LibraryGrant)?> CaptureAsync(
        HttpContext http, OpenListDbContext db, MountService mount, long libraryId, long itemId, User reader, CancellationToken ct)
    {
        if (reader.Id <= 0 || reader.Disabled || libraryId <= 0 || itemId <= 0) return null;
        var library = await LibraryAsync(http, db, mount, libraryId, ct);
        if (library == null) return null;
        var item = await StandaloneWorkEndpoints.VisibleAdminWorks(db, libraryId)
            .SingleOrDefaultAsync(i => i.Id == itemId && i.Status == MediaItemStatus.Ignored && i.Revision > 0, ct);
        if (item == null || item.CreatedAt == default || !await HasCreationEvidenceAsync(db, item, AdminId(http), ct) ||
            await HasUnreviewedProviderHistoryAsync(db, item, AdminId(http), ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == itemId, ct);
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleOrDefaultAsync(m => m.ItemId == itemId && m.LibraryId == libraryId, ct);
        var grant = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleOrDefaultAsync(g => g.UserId == reader.Id &&
            g.LibraryId == libraryId && g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0, ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != libraryId || owner.Revision <= 0 ||
            member == null || member.Status != "included" || member.Revision <= 0 ||
            grant is not { Allowed: true, Revision: > 0, ChangedBy: > 0 }) return null;
        return (new(reader.Id, ContentPlaybackGrantEndpoints.ActorDigest(reader), library.Id, library.RootIdentity, library.RootVersion,
            Digest(library.Path), library.CreatedAt.ToUniversalTime(), library.UpdatedAt.ToUniversalTime(),
            await db.Set<LibraryProfile>().Where(p => p.LibraryId == library.Id).Select(p => (int?)p.Revision).SingleOrDefaultAsync(ct),
            item.Id, item.CreatedAt.ToUniversalTime(), item.Revision, owner.Revision, member.Revision, grant.Revision, grant.ChangedBy,
            grant.ChangedAt.ToUniversalTime()), item, grant);
    }

    private static Task<MediaGraphConsumerGrant?> WorkGrantAsync(OpenListDbContext db, long user, long library, long item, CancellationToken ct) =>
        db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleOrDefaultAsync(g => g.UserId == user && g.LibraryId == library &&
            g.ItemId == item && g.UnitId == Guid.Empty && g.FileId == 0, ct);

    private static string EvidenceKey(string scopeDigest, long revision, long actor, DateTimeOffset changedAt) =>
        Digest(new { operation = Operation, scopeDigest, revision, actor, changedAt = changedAt.ToUniversalTime() });

    private static async Task<bool> HasEvidenceAsync(OpenListDbContext db, WorkScope scope, MediaGraphConsumerGrant? row, long admin, CancellationToken ct)
    {
        if (row is not { Allowed: true, Revision: > 0 } || row.ChangedBy != admin) return false;
        var digest = Digest(scope);
        var key = EvidenceKey(digest, row.Revision, row.ChangedBy, row.ChangedAt);
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => r.Fingerprint == key && r.ActorId == admin).Take(2).ToListAsync(ct);
        if (receipts.Count != 1 || receipts[0].ResultJson.Length > 8192) return false;
        var receipt = receipts[0];
        try
        {
            var e = JsonSerializer.Deserialize<GrantEvidence>(receipt.ResultJson);
            return e is { Command: not null } && e.Operation == Operation && e.ScopeDigest == digest && e.Command.ScopeDigest == digest &&
                e.Command.RequestId == receipt.RequestId && e.Command.UserId == scope.UserId && e.Command.Allowed &&
                e.Command.LibraryRevision == scope.LibraryGrantRevision && e.LibraryId == scope.LibraryId && e.ItemId == scope.ItemId &&
                e.Revision == row.Revision && e.ChangedBy == row.ChangedBy && e.ChangedAt == row.ChangedAt &&
                (e.Command.ExpectedRevision == null ? e.Revision == 1 : e.Command.ExpectedRevision < long.MaxValue && e.Revision == e.Command.ExpectedRevision + 1) &&
                receipt.RecordedAt == row.ChangedAt;
        }
        catch (JsonException) { return false; }
    }

    private static MetadataWork Result(MediaItem item) =>
        new(item.Id, item.LibraryId, item.Revision, item.Title, item.Type, item.OriginalTitle, item.Year, item.Overview);

    private static Resp<object> Fail(string reason, int code = 404) => Resp<object>.Fail(reason, code);
    private static Resp<object> Ok(object data) => Resp<object>.Ok(data);

    private static async Task<Resp<object>> ManageCapabilityAsync(HttpContext http, OpenListDbContext db)
    {
        PrivateResponse(http);
        return Ok(new { enabled = await AuthAsync(http, db, true) != null, isolatedOnly = true });
    }

    private static async Task<Resp<object>> ReadersAsync(long libraryId, long itemId, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate)
    {
        PrivateResponse(http);
        var auth = await AuthAsync(http, db, true);
        if (auth == null) return Fail("standalone_metadata_closed", 403);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_metadata_busy", 503);
        var item = await StandaloneWorkEndpoints.VisibleAdminWorks(db, libraryId).SingleOrDefaultAsync(i => i.Id == itemId, ct);
        if (await LibraryAsync(http, db, mount, libraryId, ct) == null || item == null ||
            await HasUnreviewedProviderHistoryAsync(db, item, auth.Value.Actor.Id, ct))
            return Fail("standalone_metadata_unavailable");
        var principals = await (from grant in db.Set<MediaGraphConsumerGrant>().AsNoTracking()
            join user in db.Users.AsNoTracking() on grant.UserId equals user.Id
            where grant.LibraryId == libraryId && grant.ItemId == 0 && grant.UnitId == Guid.Empty && grant.FileId == 0 &&
                grant.Allowed && user.Id > 0 && !user.Disabled
            orderby user.Id
            select user).Take(Limit + 1).ToListAsync(ct);
        if (principals.Count > Limit) return Fail("standalone_metadata_review_scope_exceeded", 409);
        var rows = new List<object>();
        foreach (var reader in principals)
        {
            var captured = await CaptureAsync(http, db, mount, libraryId, itemId, reader, ct);
            if (captured == null) continue;
            var scope = captured.Value.Scope;
            var current = await WorkGrantAsync(db, reader.Id, libraryId, itemId, ct);
            var allowed = await HasEvidenceAsync(db, scope, current, auth.Value.Actor.Id, ct);
            rows.Add(new { userId = reader.Id, username = reader.Username, libraryRevision = scope.LibraryGrantRevision,
                revision = current?.Revision, recordedAllowed = current?.Allowed == true, allowed, scopeDigest = Digest(scope) });
        }
        if ((await AuthAsync(http, db, true))?.Proof != auth.Value.Proof) return Fail("standalone_metadata_scope_changed", 409);
        return Ok(new { readers = rows, fileCount = 0, sourceGrant = false });
    }

    private static async Task<Resp<object>> GrantAsync(long libraryId, long itemId, GrantCommand command,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        PrivateResponse(http);
        var auth = await AuthAsync(http, db, true);
        if (auth == null) return Fail("standalone_metadata_closed", 403);
        if (command.RequestId == Guid.Empty || command.UserId <= 0 || command.LibraryRevision <= 0 ||
            command.ExpectedRevision is <= 0 or long.MaxValue ||
            command.ScopeDigest is not { Length: 64 } || !command.ScopeDigest.All(Uri.IsHexDigit))
            return Fail("standalone_metadata_invalid", 400);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_metadata_busy", 503);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var actor = auth.Value.Actor.Id;
            var reader = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == command.UserId && !u.Disabled, ct);
            var captured = reader == null ? null : await CaptureAsync(http, db, mount, libraryId, itemId, reader, ct);
            if (captured == null) return Fail("standalone_metadata_unavailable");
            var scope = captured.Value.Scope;
            var digest = Digest(scope);
            if (digest != command.ScopeDigest || scope.LibraryGrantRevision != command.LibraryRevision)
                return Fail("standalone_metadata_scope_changed", 409);
            var prior = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == command.RequestId, ct);
            var row = await db.Set<MediaGraphConsumerGrant>().FindAsync([command.UserId, libraryId, itemId, Guid.Empty, 0L], ct);
            if (prior != null)
            {
                var evidence = JsonSerializer.Deserialize<GrantEvidence>(prior.ResultJson);
                if (evidence == null || evidence.Operation != Operation || evidence.Command != command ||
                    evidence.LibraryId != libraryId || evidence.ItemId != itemId || evidence.ScopeDigest != digest ||
                    evidence.AdminTokenDigest != auth.Value.Proof.TokenDigest || evidence.AdminActorDigest != auth.Value.Proof.ActorDigest ||
                    prior.ActorId != actor || row == null || row.Revision != evidence.Revision || row.Allowed != command.Allowed ||
                    row.ChangedBy != actor || row.ChangedAt != evidence.ChangedAt ||
                    prior.Fingerprint != EvidenceKey(digest, row.Revision, actor, row.ChangedAt) ||
                    (row.Allowed && !await HasEvidenceAsync(db, scope, row, actor, ct)) ||
                    (await AuthAsync(http, db, true))?.Proof != auth.Value.Proof)
                    return Fail("standalone_metadata_request_conflict", 409);
                return Ok(new { userId = row.UserId, libraryId, itemId, revision = row.Revision, row.Allowed, sourceGrant = false });
            }
            if (row?.Revision != command.ExpectedRevision || row == null && !command.Allowed ||
                row != null && row.Allowed == command.Allowed)
                return Fail("standalone_metadata_stale_or_unchanged", 409);
            if (row == null)
            {
                row = new MediaGraphConsumerGrant { UserId = command.UserId, LibraryId = libraryId, ItemId = itemId };
                db.Add(row);
            }
            else row.Revision++;
            var now = clock.GetUtcNow().ToUniversalTime();
            // PostgreSQL persists timestamps at microsecond resolution.
            now = now.AddTicks(-(now.Ticks % 10));
            row.Allowed = command.Allowed;
            row.ChangedBy = actor;
            row.ChangedAt = now;
            var receipt = new GrantEvidence(Operation, command, libraryId, itemId, auth.Value.Proof.TokenDigest,
                auth.Value.Proof.ActorDigest, row.Revision, actor, now, digest);
            db.Add(new ResourceGraphReceipt { RequestId = command.RequestId, ActorId = actor,
                Fingerprint = EvidenceKey(digest, row.Revision, actor, now),
                ResultJson = JsonSerializer.Serialize(receipt), RecordedAt = now });
            if ((await AuthAsync(http, db, true))?.Proof != auth.Value.Proof)
                return Fail("standalone_metadata_scope_changed", 409);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { userId = row.UserId, libraryId, itemId, revision = row.Revision, row.Allowed, sourceGrant = false });
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            db.ChangeTracker.Clear();
            return Fail("standalone_metadata_outcome_unknown_retry_same_request", 503);
        }
    }

    private static async Task<Resp<object>> ListAsync(long libraryId, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, long? afterId = null)
    {
        PrivateResponse(http);
        var auth = await AuthAsync(http, db, false);
        if (auth == null) return Fail("standalone_metadata_closed", 403);
        if (afterId is < 0) return Fail("standalone_metadata_invalid", 400);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_metadata_busy", 503);
        if (await LibraryAsync(http, db, mount, libraryId, ct) == null ||
            !await db.Set<MediaGraphConsumerGrant>().AsNoTracking().AnyAsync(g => g.UserId == auth.Value.Actor.Id &&
                g.LibraryId == libraryId && g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0 && g.Allowed, ct))
            return Fail("standalone_metadata_unavailable");
        // Never return a cursor derived from a hidden candidate. The bounded
        // scan is over exactly this principal's existing work grants.
        var grants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == auth.Value.Actor.Id &&
            g.LibraryId == libraryId && g.ItemId > (afterId ?? 0) && g.UnitId == Guid.Empty && g.FileId == 0 && g.Allowed)
            .OrderBy(g => g.ItemId).Take(GrantLimit + 1).ToListAsync(ct);
        if (grants.Count > GrantLimit) return Fail("standalone_metadata_review_scope_exceeded", 409);
        var rows = new List<(WorkScope Scope, MetadataWork Work)>();
        foreach (var row in grants)
        {
            var captured = await CaptureAsync(http, db, mount, libraryId, row.ItemId, auth.Value.Actor, ct);
            if (captured != null && await HasEvidenceAsync(db, captured.Value.Scope, row, AdminId(http), ct))
                rows.Add((captured.Value.Scope, Result(captured.Value.Item)));
            if (rows.Count > Limit) break;
        }
        // A second read of the returned metadata and exact scope fences stale
        // membership, root config and entitlement changes; no data on failure.
        var fresh = await AuthAsync(http, db, false);
        if (fresh?.Proof != auth.Value.Proof) return Fail("standalone_metadata_scope_changed", 409);
        foreach (var row in rows)
        {
            var captured = await CaptureAsync(http, db, mount, libraryId, row.Work.ItemId, fresh.Value.Actor, ct);
            if (captured == null || captured.Value.Scope != row.Scope || Result(captured.Value.Item) != row.Work ||
                !await HasEvidenceAsync(db, row.Scope, await WorkGrantAsync(db, fresh.Value.Actor.Id, libraryId, row.Work.ItemId, ct), AdminId(http), ct))
                return Fail("standalone_metadata_scope_changed", 409);
        }
        if ((await AuthAsync(http, db, false))?.Proof != auth.Value.Proof) return Fail("standalone_metadata_scope_changed", 409);
        return Ok(new { works = rows.Take(Limit).Select(x => x.Work), nextAfterId = rows.Count > Limit ? (long?)rows[Limit - 1].Work.ItemId : null });
    }

    private static async Task<Resp<object>> DetailAsync(long libraryId, long itemId, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate)
    {
        PrivateResponse(http);
        var auth = await AuthAsync(http, db, false);
        if (auth == null) return Fail("standalone_metadata_closed", 403);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_metadata_busy", 503);
        var initial = await CaptureAsync(http, db, mount, libraryId, itemId, auth.Value.Actor, ct);
        if (initial == null || !await HasEvidenceAsync(db, initial.Value.Scope,
            await WorkGrantAsync(db, auth.Value.Actor.Id, libraryId, itemId, ct), AdminId(http), ct))
            return Fail("standalone_metadata_unavailable");
        var fresh = await AuthAsync(http, db, false);
        if (fresh?.Proof != auth.Value.Proof) return Fail("standalone_metadata_scope_changed", 409);
        var final = await CaptureAsync(http, db, mount, libraryId, itemId, fresh.Value.Actor, ct);
        if (final == null || final.Value.Scope != initial.Value.Scope || Result(final.Value.Item) != Result(initial.Value.Item) ||
            !await HasEvidenceAsync(db, final.Value.Scope, await WorkGrantAsync(db, fresh.Value.Actor.Id, libraryId, itemId, ct), AdminId(http), ct) ||
            (await AuthAsync(http, db, false))?.Proof != auth.Value.Proof)
            return Fail("standalone_metadata_scope_changed", 409);
        return Ok(new { work = Result(final.Value.Item), files = Array.Empty<object>(), fileCount = 0, sourceGrant = false });
    }
}
