using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class StandaloneWorkEndpoints
{
    // Deliberately NOT called by MapStandaloneWorks or MediaModule. The only
    // caller is an independently mapped isolated acceptance host. No confirm,
    // readback, provider resolver, real configured source, or DB writes.
    internal static void MapStandaloneProviderAdminInteractionIsolated(RouteGroupBuilder standaloneGroup)
    {
        var g = standaloneGroup.MapGroup("/libraries/{libraryId:long}/works/{itemId:long}/metadata/provider")
            .WithMetadata(new DisableCorsAttribute());
        g.MapGet("/capability", ProviderAdminCapabilityRouteAsync);
        g.MapPost("/search", ProviderAdminSearchRouteAsync);
        g.MapPost("/preview", ProviderAdminPreviewRouteAsync);
        g.MapGet("/history", ProviderAdminHistoryRouteAsync);
    }

    private static bool ProviderAdminLocal(HttpContext http, bool post)
    {
        NoCache(http);
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        var site = http.Request.Headers["Sec-Fetch-Site"];
        return (post ? HttpMethods.IsPost(http.Request.Method) : HttpMethods.IsGet(http.Request.Method)) &&
            !http.Request.Headers.ContainsKey("Range") && !http.Request.Headers.ContainsKey("If-Range") &&
            (site.Count == 0 || site.Count == 1 && site[0] is ("same-origin" or "none")) &&
            ContentPlaybackGrantEndpoints.Local(http);
    }
    private static async Task ProviderAdminReply(HttpContext http, int status, object? data = null)
    {
        http.Response.StatusCode = status;
        var message = status switch { 200 => "success", 400 => "standalone_provider_invalid", 403 => "standalone_provider_closed",
            404 => "standalone_provider_unavailable", 409 => "standalone_provider_context_changed", 429 => "standalone_provider_busy",
            _ => "standalone_provider_failed" };
        await http.Response.WriteAsJsonAsync(new { code = status, message, data }, http.RequestAborted);
    }
    private static string ProviderAdminUtc(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    private static bool ProviderAdminCaught(Exception ex) => ex is not OutOfMemoryException;
    private sealed record ProviderAdminRequestContext(OpenListDbContext Db, MountService Mount,
        IOperationMaintenanceGate Gate, StandaloneProviderAdminInteractionRuntime Runtime,
        IStandaloneProviderAdminSyntheticSource Source, StandaloneProviderAdminInteractionStore Store, TimeProvider Clock);
    private static ProviderAdminRequestContext? ProviderAdminContext(HttpContext http)
    {
        var services = http.RequestServices;
        if (services.GetService<StandaloneProviderAdminInteractionRuntime>() is not { IsolatedEnabled: true, AdminUserId: > 0 } runtime ||
            services.GetService<StandaloneProviderAdminSyntheticSupplier>()?.Source is not {} source ||
            services.GetService<StandaloneProviderAdminInteractionStore>() is not {} store ||
            services.GetService<OpenListDbContext>() is not {} db || services.GetService<MountService>() is not {} mount ||
            services.GetService<IOperationMaintenanceGate>() is not {} gate || services.GetService<TimeProvider>() is not {} clock)
            return null;
        return new(db, mount, gate, runtime, source, store, clock);
    }
    private static async Task<bool> ProviderAdminNoProviderHistoryAsync(OpenListDbContext db, long item, CancellationToken ct) =>
        !await db.Set<StandaloneProviderTextEvent>().AsNoTracking().AnyAsync(e => e.ItemId == item, ct);
    private static async Task<StandaloneProviderAuthorityStamp?> ProviderAdminCaptureAsync(HttpContext http,
        ProviderAdminRequestContext c, StandaloneProviderTextRequest request)
    {
        var ct = http.RequestAborted;
        if (!await ProviderAdminNoProviderHistoryAsync(c.Db, request.ItemId, ct)) return null;
        var runtime = new StandaloneProviderTextRuntime(c.Runtime.IsolatedEnabled, c.Runtime.AdminUserId);
        var stamp = await CaptureStandaloneProviderAuthorityAsync(runtime, http, c.Db, c.Mount, c.Gate,
            () => c.Source.Current(request.Source), request, ct);
        return stamp != null && stamp.Current.Library.ProfileRevision is > 0 &&
            StandaloneOfficialTextSdkBoundary.ValidCurrentAuthority(runtime, request, stamp, c.Clock) &&
            await ProviderAdminNoProviderHistoryAsync(c.Db, request.ItemId, ct) ? stamp : null;
    }
    private static MetadataSearchResult ProviderAdminSearchRow(StandaloneProviderTextRow row) =>
        new() { Id = row.Id, Title = row.Title, OriginalTitle = row.OriginalTitle, Year = row.Year, Overview = row.Overview };
    private static MediaMetadata ProviderAdminDetailRow(StandaloneProviderTextRow row) =>
        new() { Id = row.Id, Title = row.Title, OriginalTitle = row.OriginalTitle, Year = row.Year, Overview = row.Overview };
    private static bool ProviderAdminSafeRow(string source, StandaloneProviderTextRow? row) =>
        row != null && StandaloneOfficialTextSdkBoundary.AllowedId(source, row.Id) &&
        StandaloneProviderAdminInteractionContracts.Safe(new(row.Title, row.OriginalTitle, row.Year, row.Overview));

    private static async Task ProviderAdminCapabilityRouteAsync(long libraryId, long itemId, HttpContext http)
    {
        if (!ProviderAdminLocal(http, false)) { await ProviderAdminReply(http, 404); return; }
        var scope = StandaloneProviderAdminInteractionContracts.Query(http, libraryId, itemId, false, out _);
        if (scope == null) { await ProviderAdminReply(http, 400); return; }
        try
        {
            var db = http.RequestServices.GetService<OpenListDbContext>();
            var actor = db == null ? null : await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
            if (actor == null || !actor.Value.Actor.IsAdmin()) { await ProviderAdminReply(http, 404); return; }
            var c = ProviderAdminContext(http);
            if (c == null)
            {
                await ProviderAdminReply(http, 200, new { scope, enabled = false, mode = "isolatedSynthetic" }); return;
            }
            if (actor.Value.Actor.Id != c.Runtime.AdminUserId) { await ProviderAdminReply(http, 404); return; }
            var sources = new List<object>();
            foreach (var source in new[] { "tmdb", "code" })
            {
                var request = scope.Request(source);
                var stamp = await ProviderAdminCaptureAsync(http, c, request);
                if (stamp == null) continue;
                var configured = c.Source.Configured(request);
                if (await ProviderAdminCaptureAsync(http, c, request) != stamp || c.Source.Configured(request) != configured)
                { await ProviderAdminReply(http, 409); return; }
                sources.Add(new { source, state = configured ? "configured" : "notConfigured" });
            }
            if (sources.Count == 0) { await ProviderAdminReply(http, 404); return; }
            await ProviderAdminReply(http, 200, new { scope, mode = "isolatedSynthetic", enabled = true, sources });
        }
        catch (Exception ex) when (ProviderAdminCaught(ex) && !http.Response.HasStarted) { await ProviderAdminReply(http, 503); }
    }

    private static async Task ProviderAdminSearchRouteAsync(long libraryId, long itemId, HttpContext http)
    {
        if (!ProviderAdminLocal(http, true)) { await ProviderAdminReply(http, 404); return; }
        try
        {
            var c = ProviderAdminContext(http);
            if (c == null || await ManualAdminAsync(http, c.Db) is not {} auth || auth.Actor.Id != c.Runtime.AdminUserId)
            { await ProviderAdminReply(http, 403); return; }
            var input = await StandaloneProviderAdminInteractionContracts.BodyAsync(http, libraryId, itemId, false);
            if (input == null) { await ProviderAdminReply(http, 400); return; }
            var request = input.Scope.Request(input.Source);
            var stamp = await ProviderAdminCaptureAsync(http, c, request);
            if (stamp == null) { await ProviderAdminReply(http, 404); return; }
            if (!c.Source.Configured(request)) { await ProviderAdminReply(http, 403); return; }
            var started = c.Clock.GetTimestamp();
            var expires = c.Clock.GetUtcNow().AddMinutes(5);
            var work = stamp.Current.Work;
            // Only the explicit acceptance fixture receives the derived textual
            // query. All real maintenance/root/library leases have been released.
            var rows = await c.Source.SearchAsync(request, new(input.Source, work.Title, work.Year, work.Type, stamp.Policy.Language), http.RequestAborted);
            if (await ProviderAdminCaptureAsync(http, c, request) != stamp || !c.Source.Configured(request))
            { await ProviderAdminReply(http, 409); return; }
            if (rows == null || rows.Count > 50 || rows.Any(row => !ProviderAdminSafeRow(input.Source, row)))
            { await ProviderAdminReply(http, 503); return; }
            var projected = ProjectStandaloneProviderSearch(stamp.Current, stamp.Policy.ToPolicy(), input.Source, rows.Select(ProviderAdminSearchRow).ToArray());
            if (projected == null || projected.Candidates.Any(x => !StandaloneProviderAdminInteractionContracts.Safe(StandaloneProviderAdminValues.From(x.Fields))))
            { await ProviderAdminReply(http, 503); return; }
            var planRows = projected.Candidates.Select(x => new StandaloneProviderAdminSearchRow(Guid.NewGuid(), x.Id,
                new(x.Id, x.Fields.Title!, x.Fields.OriginalTitle, x.Fields.Year, x.Fields.Overview))).ToArray();
            var id = Guid.NewGuid();
            var plan = new StandaloneProviderAdminSearchPlan(input.Scope, input.Source, stamp.ActorId, stamp.Auth.TokenDigest,
                stamp.Auth.ActorDigest, ManualDigest(stamp), expires, started, Array.AsReadOnly(planRows));
            if (!c.Store.Alive(plan) || !c.Store.Add(id, plan)) { await ProviderAdminReply(http, 429); return; }
            var candidates = plan.Rows.Select(x => new StandaloneProviderAdminCandidate(x.Handle, x.Row.Title, x.Row.OriginalTitle, x.Row.Year, x.Row.Overview));
            await ProviderAdminReply(http, 200, new { scope = input.Scope, source = input.Source, searchId = id,
                expiresAt = ProviderAdminUtc(expires), candidates });
        }
        catch (Exception ex) when (ProviderAdminCaught(ex) && !http.Response.HasStarted) { await ProviderAdminReply(http, 503); }
    }

    private static async Task ProviderAdminPreviewRouteAsync(long libraryId, long itemId, HttpContext http)
    {
        if (!ProviderAdminLocal(http, true)) { await ProviderAdminReply(http, 404); return; }
        try
        {
            var c = ProviderAdminContext(http);
            if (c == null || await ManualAdminAsync(http, c.Db) is not {} auth || auth.Actor.Id != c.Runtime.AdminUserId)
            { await ProviderAdminReply(http, 403); return; }
            var input = await StandaloneProviderAdminInteractionContracts.BodyAsync(http, libraryId, itemId, true);
            if (input == null) { await ProviderAdminReply(http, 400); return; }
            // Consumed once by its exact authenticated owner; foreign sessions
            // cannot consume it. Bad or stale owner choices cannot be revived.
            var plan = c.Store.Take(input.SearchId, auth.Actor.Id, auth.Proof);
            if (plan == null || plan.Scope != input.Scope || plan.Source != input.Source)
            { await ProviderAdminReply(http, 409); return; }
            var selected = plan.Rows.SingleOrDefault(x => x.Handle == input.CandidateId);
            if (selected == null) { await ProviderAdminReply(http, 409); return; }
            var request = input.Scope.Request(input.Source);
            var stamp = await ProviderAdminCaptureAsync(http, c, request);
            if (stamp == null || ManualDigest(stamp) != plan.ScopeDigest || !c.Source.Configured(request) || !c.Store.Alive(plan))
            { await ProviderAdminReply(http, 409); return; }
            var projected = ProjectStandaloneProviderSearch(stamp.Current, stamp.Policy.ToPolicy(), input.Source,
                plan.Rows.Select(x => ProviderAdminSearchRow(x.Row)).ToArray());
            if (projected == null) { await ProviderAdminReply(http, 409); return; }
            var detail = await c.Source.DetailAsync(request, selected.SyntheticId, stamp.Current.Work.Type, stamp.Policy.Language, http.RequestAborted);
            if (!c.Store.Alive(plan) || await ProviderAdminCaptureAsync(http, c, request) != stamp || !c.Source.Configured(request))
            { await ProviderAdminReply(http, 409); return; }
            if (!ProviderAdminSafeRow(input.Source, detail) || detail!.Id != selected.SyntheticId)
            { await ProviderAdminReply(http, 503); return; }
            var comparison = CompareStandaloneProviderCandidate(projected, stamp.Current, stamp.Policy.ToPolicy(), selected.SyntheticId, ProviderAdminDetailRow(detail));
            if (comparison == null || comparison.AvailableFields.Count == 0) { await ProviderAdminReply(http, 409); return; }
            var current = StandaloneProviderAdminValues.From(stamp.Current.Work);
            var candidate = comparison.Candidate.Fields;
            var proposed = current with
            {
                OriginalTitle = comparison.AvailableFields.Contains("original_title") ? candidate.OriginalTitle : current.OriginalTitle,
                Year = comparison.AvailableFields.Contains("year") ? candidate.Year : current.Year,
                Overview = comparison.AvailableFields.Contains("overview") ? candidate.Overview : current.Overview
            };
            if (!StandaloneProviderAdminInteractionContracts.Safe(current) || !StandaloneProviderAdminInteractionContracts.Safe(proposed) ||
                !c.Store.Alive(plan)) { await ProviderAdminReply(http, 409); return; }
            // Display-only operation handle. There is no approval/writer map.
            await ProviderAdminReply(http, 200, new { scope = input.Scope, source = input.Source, searchId = input.SearchId,
                candidateId = input.CandidateId, operationId = Guid.NewGuid(), expiresAt = ProviderAdminUtc(plan.ExpiresAt),
                current, proposed, availableFields = comparison.AvailableFields, protectedFields = comparison.ProtectedFields });
        }
        catch (Exception ex) when (ProviderAdminCaught(ex) && !http.Response.HasStarted) { await ProviderAdminReply(http, 503); }
    }

    private static async Task ProviderAdminHistoryRouteAsync(long libraryId, long itemId, HttpContext http)
    {
        if (!ProviderAdminLocal(http, false)) { await ProviderAdminReply(http, 404); return; }
        try
        {
            var c = ProviderAdminContext(http);
            if (c == null || await ManualAdminAsync(http, c.Db) is not {} auth || auth.Actor.Id != c.Runtime.AdminUserId)
            { await ProviderAdminReply(http, 403); return; }
            var scope = StandaloneProviderAdminInteractionContracts.Query(http, libraryId, itemId, true, out var after);
            if (scope == null) { await ProviderAdminReply(http, 400); return; }
            var result = await ProviderAdminReadHistoryAsync(http, c, scope, after, auth.Proof);
            await ProviderAdminReply(http, result.Status, result.Data);
        }
        catch (Exception ex) when (ProviderAdminCaught(ex) && !http.Response.HasStarted) { await ProviderAdminReply(http, 503); }
    }

    // Capture and materialize the bounded projection under short leases. The response
    // is written only after all leases are disposed.
    private static async Task<(int Status, object? Data)> ProviderAdminReadHistoryAsync(HttpContext http,
        ProviderAdminRequestContext c, StandaloneProviderAdminScope scope, long after, ContentPlaybackAuthProof authProof)
    {
        var libraryId = scope.LibraryId; var itemId = scope.ItemId;
        var ct = http.RequestAborted;
        var runtime = new StandaloneProviderTextRuntime(c.Runtime.IsolatedEnabled, c.Runtime.AdminUserId);
        using var permit = c.Gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(c.Db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(c.Db, libraryId);
        if (library == null) { return (503, null); }
        if (!await ProviderAdminNoProviderHistoryAsync(c.Db, itemId, ct))
            return await ProviderAdminVerifiedHistoryHeldAsync(http, c, scope, after, authProof);
        StandaloneProviderAuthorityStamp? stamp = null;
        StandaloneProviderTextRequest? request = null;
        foreach (var source in new[] { "tmdb", "code" })
        {
            var attempt = scope.Request(source);
            stamp = await CaptureStandaloneProviderAuthorityHeldAsync(runtime, http, c.Db, c.Mount, c.Gate, () => c.Source.Current(source), attempt, ct);
            if (stamp != null) { request = attempt; break; }
        }
        if (stamp == null || request == null || stamp.Current.Library.ProfileRevision is not > 0 ||
            !StandaloneOfficialTextSdkBoundary.ValidCurrentAuthority(runtime, request, stamp, c.Clock) ||
            stamp.Auth != authProof || after > stamp.Current.HistoryRevision)
        { return (404, null); }
        var item = await VisibleAdminWorks(c.Db, libraryId).SingleOrDefaultAsync(i => i.Id == itemId, ct);
        var prior = item == null ? null : await StandaloneMetadataEndpoints.ReadCreationEvidenceAsync(c.Db, item, stamp.ActorId, ct);
        var rows = await c.Db.Set<WorkMetadataRevision>().AsNoTracking().Where(x => x.ItemId == itemId)
            .OrderBy(x => x.Revision).Take(ProviderHistoryLimit + 1).ToArrayAsync(ct);
        if (prior == null || rows.Length != stamp.Current.HistoryRevision || rows.Length > ProviderHistoryLimit)
        { return (409, null); }
        // The current A1 held capture has already verified the full strict
        // manual receipt chain. Compute only the visible changed fields.
        var history = new List<StandaloneProviderAdminHistoryRow>();
        foreach (var row in rows)
        {
            var previous = StandaloneProviderAdminValues.From(prior);
            var snapshot = JsonSerializer.Deserialize<ManualSnapshot>(row.MetadataJson);
            if (snapshot is not { Work: not null } || snapshot.PriorItemRevision != prior.Revision ||
                row.Revision != prior.Revision || snapshot.Work.Revision != prior.Revision + 1)
            { return (409, null); }
            var next = StandaloneProviderAdminValues.From(snapshot.Work);
            var changed = ManualFields.Where(f => f switch
            {
                "title" => previous.Title != next.Title, "original_title" => previous.OriginalTitle != next.OriginalTitle,
                "year" => previous.Year != next.Year, "overview" => previous.Overview != next.Overview, _ => false
            }).ToArray();
            if (changed.Length == 0) { return (409, null); }
            if (row.Revision > after) history.Add(new(row.Revision, snapshot.Work.Revision, "manual", null, changed, row.CreatedAt));
            prior = snapshot.Work;
        }
        if (await CaptureStandaloneProviderAuthorityHeldAsync(runtime, http, c.Db, c.Mount, c.Gate,
                () => c.Source.Current(request.Source), request, ct) != stamp ||
            !await ProviderAdminNoProviderHistoryAsync(c.Db, itemId, ct))
        { return (409, null); }
        var page = history.Take(50).Select(r => new { r.HistoryRevision, r.ItemRevision, r.Kind, r.Source,
            r.ChangedFields, recordedAt = ProviderAdminUtc(r.RecordedAt) });
        return (200, new { scope, rows = page.ToArray(),
            nextAfterRevision = history.Count > 50 ? (long?)history[49].HistoryRevision : null, fileCount = 0, sourceGrant = false });
    }
}
