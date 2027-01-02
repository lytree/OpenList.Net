using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Routing;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// No environment switch, provider resolution, or historical evidence fallback.
// Only a separately configured trusted host can replace this empty supplier.
internal sealed record StandalonePosterReadHost(Func<StandaloneProviderHostStamp?>? Capture = null)
{
    internal StandaloneProviderHostStamp? Current() => Capture?.Invoke();
}

internal static partial class StandaloneWorkEndpoints
{
    private const int PosterReadJsonLimit = 1024;
    private sealed record PosterReadBody(long TextRevision, long AssetRevision, string Kind, Guid Nonce, bool Approved);

    private static void MapStandalonePosterRead(RouteGroupBuilder group)
    {
        group.MapGet("/poster-read/capability", PosterReadCapabilityAsync).WithMetadata(new DisableCorsAttribute());
        var read = group.MapGroup("/libraries/{libraryId:long}/works/{itemId:long}/metadata/poster-read")
            .WithMetadata(new DisableCorsAttribute());
        read.MapPost("/prepare", PosterReadPrepareRouteAsync);
        read.MapPost("/confirm", PosterReadConfirmRouteAsync);
    }

    private static void PosterRouteHeaders(HttpContext http)
    {
        NoCache(http);
        http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        http.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private static bool PosterRouteLocal(HttpContext http, bool post)
    {
        var site = http.Request.Headers["Sec-Fetch-Site"];
        return (post ? HttpMethods.IsPost(http.Request.Method) : HttpMethods.IsGet(http.Request.Method)) &&
            http.Request.Query.Count == 0 && !http.Request.Headers.ContainsKey("Range") && !http.Request.Headers.ContainsKey("If-Range") &&
            (site.Count == 0 || site.Count == 1 && site[0] is ("same-origin" or "none")) && ContentPlaybackGrantEndpoints.Local(http);
    }

    private static async Task<bool> PosterRouteEnabledAsync(HttpContext http, OpenListDbContext db,
        StandalonePosterRuntime poster, StandalonePosterReadApprovalRuntime prepare, StandalonePosterReadConfirmRuntime confirm,
        StandalonePosterReadHost host)
    {
        if (!poster.IsolatedEnabled || !prepare.IsolatedEnabled || !confirm.IsolatedEnabled || poster.AdminUserId <= 0 ||
            poster.AdminUserId != prepare.AdminUserId || poster.AdminUserId != confirm.AdminUserId) return false;
        try
        {
            var admin = await ManualAdminAsync(http, db);
            if (admin == null || admin.Value.Actor.Id != poster.AdminUserId) return false;
            var current = host.Current();
            return current != null && (StandaloneProviderTextPipeline.HostMatches(current.Source, MediaLibraryType.Movie, current) ||
                StandaloneProviderTextPipeline.HostMatches(current.Source, MediaLibraryType.Code, current));
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Data.Common.DbException or InvalidOperationException or JsonException)
        { return false; }
    }

    private static async Task PosterReadCapabilityAsync(HttpContext http, OpenListDbContext db,
        StandalonePosterRuntime poster, StandalonePosterReadApprovalRuntime prepare, StandalonePosterReadConfirmRuntime confirm,
        StandalonePosterReadHost host)
    {
        PosterRouteHeaders(http);
        if (!PosterRouteLocal(http, false)) return;
        // The existing inherited admin policy is retained. Independently
        // validate the actual token here; report disabled to valid admins.
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || !auth.Value.Actor.IsAdmin()) return;
        var enabled = await PosterRouteEnabledAsync(http, db, poster, prepare, confirm, host);
        http.Response.StatusCode = StatusCodes.Status200OK;
        await http.Response.WriteAsJsonAsync(new { enabled }, http.RequestAborted);
    }

    private static async Task<PosterReadBody?> PosterReadBodyAsync(HttpContext http, bool confirm)
    {
        // Fixed bounded buffer, even if Content-Length is absent or lies.
        // Authentication, gate and same-origin checks happen before this read.
        if (http.Request.ContentLength is <= 0 or > PosterReadJsonLimit ||
            !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var media) ||
            !string.Equals(media.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase) ||
            http.Request.Headers.ContainsKey("Content-Encoding")) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[PosterReadJsonLimit + 1];
        int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                int n = await http.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (n == 0) break;
                length += n;
            }
            if (length == 0 || length > PosterReadJsonLimit || http.Request.ContentLength is long declared && declared != length) return null;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            long text = 0, asset = 0; string? kind = null; Guid nonce = Guid.Empty; bool approved = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!keys.Add(property.Name)) return null;
                var v = property.Value;
                switch (property.Name)
                {
                    case "textRevision" when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out text): break;
                    case "assetRevision" when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out asset): break;
                    case "kind" when v.ValueKind == JsonValueKind.String: kind = v.GetString(); break;
                    case "nonce" when confirm && v.ValueKind == JsonValueKind.String && v.TryGetGuid(out nonce) && nonce != Guid.Empty: break;
                    case "approved" when confirm && v.ValueKind is JsonValueKind.True or JsonValueKind.False: approved = v.GetBoolean(); break;
                    default: return null;
                }
            }
            // For a same-session explicit confirm, a wrong object/kind or
            // false approval is passed to the once-only consumer to burn it.
            return keys.Count == (confirm ? 5 : 3) && kind != null && keys.Contains("textRevision") && keys.Contains("assetRevision") &&
                keys.Contains("kind") && (!confirm || keys.Contains("nonce") && keys.Contains("approved"))
                ? new(text, asset, kind, nonce, approved) : null;
        }
        catch (Exception ex) when (ex is JsonException or OperationCanceledException or IOException or InvalidOperationException)
        { return null; }
    }

    private static async Task PosterReadPrepareRouteAsync(long libraryId, long itemId, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandalonePosterRuntime poster,
        StandalonePosterReadApprovalRuntime prepare, StandalonePosterReadConfirmRuntime confirm, StandalonePosterReadHost host,
        StandalonePosterReadApprovalStore store)
    {
        PosterRouteHeaders(http);
        if (!PosterRouteLocal(http, true) || !await PosterRouteEnabledAsync(http, db, poster, prepare, confirm, host)) return;
        var input = await PosterReadBodyAsync(http, false);
        if (input == null) return;
        var result = await PrepareStandalonePosterReadApprovalAsync(prepare, poster, http, db, mount, gate, host.Current,
            store, libraryId, itemId, input.TextRevision, input.AssetRevision, input.Kind);
        if (result == null) return;
        http.Response.StatusCode = StatusCodes.Status200OK;
        await http.Response.WriteAsJsonAsync(result, http.RequestAborted);
    }

    private static async Task PosterReadConfirmRouteAsync(long libraryId, long itemId, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandalonePosterRuntime poster,
        StandalonePosterReadApprovalRuntime prepare, StandalonePosterReadConfirmRuntime confirm, StandalonePosterReadHost host,
        StandalonePosterReadApprovalStore store)
    {
        PosterRouteHeaders(http);
        if (!PosterRouteLocal(http, true) || !await PosterRouteEnabledAsync(http, db, poster, prepare, confirm, host)) return;
        var input = await PosterReadBodyAsync(http, true);
        if (input == null) return;
        await ConfirmIsolatedStandalonePosterReadAsync(confirm, prepare, poster, http, db, mount, gate, host.Current, store,
            input.Nonce, input.Approved, libraryId, itemId, input.TextRevision, input.AssetRevision, input.Kind);
    }
}
