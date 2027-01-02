using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.3c2: independently confirmed, once-only, isolated poster read. No production route/DI.
internal sealed record StandalonePosterReadConfirmRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);

internal static partial class StandaloneWorkEndpoints
{
    internal static async Task ConfirmIsolatedStandalonePosterReadAsync(StandalonePosterReadConfirmRuntime read, StandalonePosterReadApprovalRuntime approval,
        StandalonePosterRuntime poster, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterReadApprovalStore store, Guid nonce, bool approved, long libraryId, long itemId, long textRevision, long assetRevision, string kind)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        // No production CORS endpoint is registered in this candidate.
        // A test-only handler must not emit cross-origin permission headers.
        if (!read.IsolatedEnabled || read.AdminUserId <= 0 || read.AdminUserId != approval.AdminUserId ||
            !ReadApprovalRequestAllowed(approval, poster, http) || nonce == Guid.Empty) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cancellation.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cancellation.Token;
        try
        {
            var auth = await ManualAdminAsync(http, db);
            if (auth == null || auth.Value.Actor.Id != read.AdminUserId) return;
            var consumed = store.Consume(nonce, auth.Value.Actor.Id, auth.Value.Proof);
            if (consumed == null) return;
            var saved = consumed.Value.Binding;
            if (!consumed.Value.StillLive() || !approved || libraryId <= 0 || itemId <= 0 || textRevision is < 2 or > 130 ||
                assetRevision != 1 || kind != "poster" || saved.Object.LibraryId != libraryId || saved.Object.ItemId != itemId ||
                saved.Object.TextRevision != textRevision || saved.Object.AssetRevision != assetRevision || saved.Object.Kind != kind) return;
            using var permit = gate.TryEnterBackgroundOperation();
            using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
            using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
            if (lib == null || await LibraryAsync(db, auth.Value.Actor.Id, libraryId, ct) == null ||
                !await VisibleAdminWorks(db, libraryId).AnyAsync(i => i.Id == itemId && i.Revision == textRevision, ct)) return;

            var query = db.Set<StandalonePosterEvent>().AsNoTracking();
            var pair = await query.Where(e => e.ItemId == itemId).OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
            if (pair.Count != 2 || !StandalonePosterEvidenceRules.MatchingTerminal(pair[0], pair[1]) ||
                pair[1].Status != "applied" || pair[1].AssetRevision != assetRevision ||
                pair[0].ActorId != auth.Value.Actor.Id || pair[0].LibraryId != libraryId ||
                pair[0].TextRevision != textRevision || pair[0].Kind != kind || pair[0].OperationId == pair[0].RequestId) return;
            var intent = pair[0]; var terminal = pair[1];
            var request = new StandalonePosterRequest(libraryId, itemId, textRevision, intent.PolicyRevision, intent.SourceAlias, kind);
            var authority = await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct);
            if (authority == null || authority.Auth != auth.Value.Proof || authority != saved.Authority || !HistoricalPosterReadBinding(intent, authority) ||
                ManualDigest(pair) != saved.HistoricalPairDigest || StandalonePosterReadObjectStamp.Expected(terminal) != saved.Object ||
                !await ExactPairAsync() || !await StandalonePosterBudgetAsync(db, libraryId, 0, ct)) return;

            // Count and real SQL bytes before loading exactly one bounded row.
            var objects = db.Set<StandalonePosterObject>().AsNoTracking().Where(o =>
                o.ItemId == itemId || o.OperationId == intent.OperationId || o.OperationId == intent.RequestId ||
                o.RequestId == intent.OperationId || o.RequestId == intent.RequestId);
            var meta = objects.Select(o => new StandalonePosterReadObjectStamp(o.OperationId, o.RequestId, o.Version,
                o.ActorId, o.LibraryId, o.ItemId, o.TextRevision, o.TextHistoryRevision, o.OwnershipRevision, o.MembershipRevision,
                o.PolicyRevision, o.Kind, o.SourceAlias, o.ExternalId, o.TextOperationId, o.TextRequestId, o.ChainDigest, o.SnapshotDigest,
                o.ScopeDigest, o.HostDigest, o.DescriptorDigest, o.ApprovalDigest, o.Phase, o.AssetRevision, o.SourceSha256,
                o.CanonicalSha256, o.ByteLength, o.Width, o.Height, o.Channels, o.ContentType, o.RecordedAt, o.Bytes.Length));
            if (!await ExactObjectMetadataAsync() || !consumed.Value.StillLive()) return;
            var value = await objects.SingleAsync(ct);
            if (!StandalonePosterEvidenceRules.MatchingObject(terminal, value)) return;
            var clean = StandalonePosterPngValidation.Verify(value.Bytes, "image/png", TimeProvider.System, ct);
            if (clean == null || clean.Width != value.Width || clean.Height != value.Height || clean.Channels != value.Channels ||
                clean.SourceSha256 != value.CanonicalSha256 || clean.CanonicalSha256 != value.CanonicalSha256 ||
                !clean.CanonicalBytes.AsSpan().SequenceEqual(value.Bytes)) return;

            // Re-read independently while the exact same maintenance/root/lib
            // leases remain held. No body is exposed on a stale proof.
            if (!await ExactPairAsync() || !await StandalonePosterBudgetAsync(db, libraryId, 0, ct) ||
                !await ExactObjectMetadataAsync() || !consumed.Value.StillLive()) return;
            var again = await objects.SingleAsync(ct);
            if (!StandalonePosterEvidenceRules.MatchingObject(terminal, again) ||
                !again.Bytes.AsSpan().SequenceEqual(value.Bytes) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != authority ||
                (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof || !consumed.Value.StillLive()) return;
            ct.ThrowIfCancellationRequested();

            // Write while all three leases are still held; do not return a
            // result whose actual body send could occur after restore starts.
            // Once bytes have been sent, an interrupted client cannot undo
            // them; cancellation aborts rather than retries or redirects.
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = "image/png";
            http.Response.ContentLength = value.Bytes.Length;
            await http.Response.Body.WriteAsync(value.Bytes.AsMemory(), ct);
            await http.Response.Body.FlushAsync(ct);

            async Task<bool> ExactObjectMetadataAsync()
            {
                var rows = await meta.Take(2).ToListAsync(ct);
                return rows.Count == 1 && rows[0] == saved.Object && rows[0].RecordedAt.EqualsExact(saved.Object.RecordedAt);
            }

            async Task<bool> ExactPairAsync()
            {
                if (await PosterCrossActionCollisionCoreAsync(db, intent.OperationId, intent.RequestId, ct)) return false;
                var all = await query.Where(e => e.ItemId == itemId || e.OperationId == intent.OperationId ||
                    e.OperationId == intent.RequestId || e.RequestId == intent.OperationId || e.RequestId == intent.RequestId)
                    .OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
                return all.Count == 2 && StandalonePosterEvidenceRules.MatchingTerminal(all[0], all[1]) &&
                    ManualDigest(all[0]) == ManualDigest(intent) && ManualDigest(all[1]) == ManualDigest(terminal);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Data.Common.DbException or DbUpdateException or
            IOException or InvalidOperationException or JsonException)
        {
            if (http.Response.HasStarted) http.Abort();
            else
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                http.Response.ContentType = null;
                http.Response.ContentLength = null;
            }
        }
    }

}
