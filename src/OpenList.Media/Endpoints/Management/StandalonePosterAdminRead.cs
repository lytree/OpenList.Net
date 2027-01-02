using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.3a only: closed-by-default internal same-original-session read candidate.
// No shipping route/DI registration. It never turns a text grant or persisted
// history into current object permission. Separate fresh approval after
// re-login, restore, or process/host epoch change is not implemented here.
internal sealed record StandalonePosterAdminReadRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);

internal static partial class StandaloneWorkEndpoints
{
    internal static async Task ReadIsolatedStandalonePosterAdminAsync(StandalonePosterAdminReadRuntime read,
        StandalonePosterRuntime poster, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        long libraryId, long itemId, long assetRevision, string kind)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        // No production CORS endpoint is registered in this candidate.
        // A test-only handler must not emit cross-origin permission headers.
        var site = http.Request.Headers["Sec-Fetch-Site"];
        if (!read.IsolatedEnabled || !poster.IsolatedEnabled || read.AdminUserId <= 0 || read.AdminUserId != poster.AdminUserId ||
            !HttpMethods.IsGet(http.Request.Method) || http.Request.Headers.ContainsKey("Range") ||
            http.Request.Headers.ContainsKey("If-Range") || http.Request.Query.Count != 1 ||
            !http.Request.Query.TryGetValue("expectedTextRevision", out var revision) || revision.Count != 1 ||
            !long.TryParse(revision[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long textRevision) ||
            textRevision is < 2 or > 130 || libraryId <= 0 || itemId <= 0 || assetRevision != 1 || kind != "poster" ||
            site.Count > 1 || site.Count == 1 && site[0] is not ("same-origin" or "none") ||
            !ContentPlaybackGrantEndpoints.Local(http)) return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cancellation.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = cancellation.Token;
        try
        {
            var auth = await ManualAdminAsync(http, db);
            if (auth == null || auth.Value.Actor.Id != read.AdminUserId) return;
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
            if (authority == null || authority.Auth != auth.Value.Proof || !ExactPosterReadBinding(intent, authority) ||
                !await ExactPairAsync() || !await StandalonePosterBudgetAsync(db, libraryId, 0, ct)) return;

            // Count and real SQL bytes before loading exactly one bounded row.
            var objects = db.Set<StandalonePosterObject>().AsNoTracking().Where(o =>
                o.ItemId == itemId || o.OperationId == intent.OperationId || o.OperationId == intent.RequestId ||
                o.RequestId == intent.OperationId || o.RequestId == intent.RequestId);
            if (await objects.CountAsync(ct) != 1) return;
            var value = await objects.SingleAsync(ct);
            if (!StandalonePosterEvidenceRules.MatchingObject(terminal, value)) return;
            var clean = StandalonePosterPngValidation.Verify(value.Bytes, "image/png", TimeProvider.System, ct);
            if (clean == null || clean.Width != value.Width || clean.Height != value.Height || clean.Channels != value.Channels ||
                clean.SourceSha256 != value.CanonicalSha256 || clean.CanonicalSha256 != value.CanonicalSha256 ||
                !clean.CanonicalBytes.AsSpan().SequenceEqual(value.Bytes)) return;

            // Re-read independently while the exact same maintenance/root/lib
            // leases remain held. No body is exposed on a stale proof.
            if (!await ExactPairAsync() || !await StandalonePosterBudgetAsync(db, libraryId, 0, ct) ||
                await objects.CountAsync(ct) != 1) return;
            var again = await objects.SingleAsync(ct);
            if (!StandalonePosterEvidenceRules.MatchingObject(terminal, again) ||
                !again.Bytes.AsSpan().SequenceEqual(value.Bytes) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != authority ||
                (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof) return;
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

    private static bool ExactPosterReadBinding(StandalonePosterEvent intent, StandalonePosterAuthorityStamp authority) =>
        intent.ActorId == authority.ActorId && intent.LibraryId == authority.Request.LibraryId &&
        intent.ItemId == authority.Request.ItemId && intent.TextRevision == authority.Request.ItemRevision &&
        intent.TextHistoryRevision == authority.HistoryRevision && intent.OwnershipRevision == authority.OwnerRevision &&
        intent.MembershipRevision == authority.MembershipRevision && intent.PolicyRevision == authority.Request.PolicyRevision &&
        intent.Kind == authority.Request.Kind && intent.SourceAlias == authority.Request.Source && intent.ExternalId == authority.ExternalId &&
        intent.TextOperationId == authority.TextOperationId && intent.TextRequestId == authority.TextRequestId &&
        intent.ChainDigest == authority.ChainDigest && intent.SnapshotDigest == authority.SnapshotDigest &&
        intent.ScopeDigest == ManualDigest(authority) && intent.HostDigest == ManualDigest(authority.Host);
}