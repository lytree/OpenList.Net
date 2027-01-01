using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;

namespace OpenList.Media.Endpoints;

internal static class PrimaryMetadataEndpoints
{
    internal static void MapPrimaryMetadata(this RouteGroupBuilder manage)
    {
        var group = manage.MapGroup("").WithMetadata(new DisableCorsAttribute());
        group.MapGet("/library/{library:long}/primary-metadata-policy", PolicyAsync);
        group.MapPut("/library/{library:long}/primary-metadata-policy", SavePolicyAsync);
        group.MapPost("/works/{id:long}/scrape/preview", PreviewAsync);
        group.MapPost("/works/{id:long}/scrape/apply", ApplyAsync);
        group.MapPost("/works/{id:long}/scrape/refresh", RefreshAsync);
        group.MapGet("/works/{id:long}/metadata-history", HistoryAsync);
        group.MapGet("/works/{id:long}/metadata-asset/{kind}", AssetAsync);
        group.MapGet("/works/{id:long}/sync", SyncStatusAsync);
        group.MapGet("/sync/tasks", PrimarySyncTasksEndpoint.ListAsync);
        group.MapPost("/works/{id:long}/sync/target", SyncTargetAsync);
        group.MapPost("/sync/{id:guid}/resolve", SyncResolveAsync);
    }

    private static Resp<object> PluginFailure(PluginException e) => e.Kind switch
    {
        PluginErrorKind.Conflict or PluginErrorKind.InvalidRequest => Resp<object>.Fail("primary_provider_context_changed",409),
        PluginErrorKind.NotConfigured or PluginErrorKind.AuthExpired or PluginErrorKind.NotSupported =>
            Resp<object>.Fail("primary_source_unavailable",409),
        PluginErrorKind.RateLimited => Resp<object>.Fail("primary_provider_rate_limited",429),
        _ => Resp<object>.Fail("primary_provider_unavailable",502)
    };

    private static Resp<object> Denied() => Resp<object>.Fail("primary_metadata_closed",403);
    internal static bool Enabled(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return http.RequestServices.GetRequiredService<PrimaryMetadataRuntime>().IsolatedEnabled &&
            ContentPlaybackGrantEndpoints.Local(http);
    }

    private static async Task<Resp<object>> PolicyAsync(long library, HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null) return Denied();
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.LibraryId == library, http.RequestAborted);
        return Resp<object>.Ok(new { libraryId = library, revision = policy?.Revision ?? 0, mode = policy?.Mode ?? "manual",
            sources = policy == null ? [] : PrimaryMetadataService.Sources(policy), language = policy?.Language ?? "zh-CN",
            sourceCatalog = await service.SourceCatalogAsync(library, http.RequestAborted) });
    }

    private static async Task<Resp<object>> SavePolicyAsync(long library, PrimaryPolicyInput input,
        HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null) return Denied();
        try { return Resp<object>.Ok(await service.SavePolicyAsync(library, input, http.RequestAborted)); }
        catch (PluginException e) { return PluginFailure(e); }
        catch (InvalidOperationException e) { return Resp<object>.Fail(e.Message, 409); }
        catch (DbUpdateException) { return Resp<object>.Fail("primary_policy_changed", 409); }
    }

    private static async Task<Resp<object>> PreviewAsync(long id, PrimaryScrapeInput input,
        HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if (!Enabled(http)) return Denied();
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Denied();
        try { return Resp<object>.Ok(await service.PreviewAsync(id, auth.Value.Actor.Id, auth.Value.Proof.TokenDigest, input, http.RequestAborted)); }
        catch (PluginException e) { return PluginFailure(e); }
        catch (InvalidOperationException e) { return Resp<object>.Fail(e.Message,409); }
        catch (HttpRequestException) { return Resp<object>.Fail("primary_provider_unavailable", 502); }
        catch (DbUpdateException) { return Resp<object>.Fail("primary_context_changed", 409); }
    }

    private static async Task<Resp<object>> RefreshAsync(long id, HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if(!Enabled(http)) return Denied();
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null || auth.Value.Actor.Id<=0) return Denied();
        try { return Resp<object>.Ok(await service.RefreshAsync(id,auth.Value.Actor.Id,auth.Value.Proof.TokenDigest,http.RequestAborted));}
        catch(PluginException e) {return PluginFailure(e);}
        catch(InvalidOperationException e) {return Resp<object>.Fail(e.Message,409);}
        catch(DbUpdateException) {return Resp<object>.Fail("primary_context_changed",409);}
        catch(HttpRequestException) {return Resp<object>.Fail("primary_provider_unavailable",502);}
    }
    private static async Task<Resp<object>> ApplyAsync(long id, PrimaryApplyInput input,
        HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if (!Enabled(http)) return Denied();
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Denied();
        try
        {
            var op = await service.ApplyAsync(id, input.OperationId, auth.Value.Actor.Id, auth.Value.Proof.TokenDigest, http.RequestAborted);
            return Resp<object>.Ok(new { operationId = op.Id, op.ItemId, op.State, op.AppliedRevision, op.Error });
        }
        catch (PluginException e) { return PluginFailure(e); }
        catch (InvalidOperationException e) { return Resp<object>.Fail(e.Message,409); }
        catch (HttpRequestException) { return Resp<object>.Fail("primary_provider_unavailable", 502); }
        catch (DbUpdateException) { return Resp<object>.Fail("primary_context_changed", 409); }
    }

    private static async Task<Resp<object>> SyncStatusAsync(long id, HttpContext http, OpenListDbContext db, PrimaryMetadataService primary)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is null) return Denied();
        if(await primary.CaptureAsync(id,http.RequestAborted)==null) return Resp<object>.Fail("primary_unavailable",409);
        var targets=await db.Set<WorkMetadataSyncTarget>().AsNoTracking().Where(x=>x.ItemId==id).Take(100).ToArrayAsync(http.RequestAborted);
        var receipts=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().Where(x=>x.ItemId==id).OrderByDescending(x=>x.MetadataRevision).Take(300).ToArrayAsync(http.RequestAborted);
        return Resp<object>.Ok(new {targets,receipts});
    }

    private static async Task<Resp<object>> SyncTargetAsync(long id, PrimaryTargetInput input, HttpContext http, OpenListDbContext db, PrimaryMetadataSyncService service)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is null) return Denied();
        try { return Resp<object>.Ok(await service.CreateTargetAsync(id,input,http.RequestAborted)); }
        catch(PluginException e) {return PluginFailure(e);}
        catch(InvalidOperationException e) {return Resp<object>.Fail(e.Message,409);}
        catch(DbUpdateException) {return Resp<object>.Fail("sync_target_changed",409);}
    }

    private static async Task<Resp<object>> SyncResolveAsync(Guid id, PrimarySyncResolveInput input, HttpContext http, OpenListDbContext db, PrimaryMetadataSyncService service)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is null) return Denied();
        try {return Resp<object>.Ok(await service.ResolveAsync(id,input,http.RequestAborted));}
        catch(PluginException e) {return PluginFailure(e);}
        catch(InvalidOperationException e) {return Resp<object>.Fail(e.Message,409);}
        catch(DbUpdateException) {return Resp<object>.Fail("sync_receipt_changed",409);}
        catch(HttpRequestException) {return Resp<object>.Fail("sync_attempt_unconfirmed",503);}
    }
    private static async Task<IResult> AssetAsync(long id, string kind, HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if(!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null) return Results.StatusCode(403);
        if(kind is not ("poster" or "backdrop") || await service.CaptureAsync(id,http.RequestAborted)==null) return Results.NotFound();
        var asset=await db.Set<WorkMetadataAsset>().AsNoTracking().Where(x=>x.ItemId==id&&x.Kind==kind).OrderByDescending(x=>x.Revision).FirstOrDefaultAsync(http.RequestAborted);
        if(asset==null || asset.ContentType is not ("image/jpeg" or "image/png") || asset.Digest!=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(asset.Bytes)))
            return Results.NotFound();
        return Results.File(asset.Bytes,asset.ContentType,enableRangeProcessing:false);
    }
    private static async Task<Resp<object>> HistoryAsync(long id, HttpContext http, OpenListDbContext db, PrimaryMetadataService service)
    {
        if (!Enabled(http) || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is null) return Denied();
        if (await service.CaptureAsync(id, http.RequestAborted) == null) return Resp<object>.Fail("primary_unavailable",409);
        var revisions = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(x => x.ItemId == id)
            .OrderByDescending(x => x.Revision).Take(100).ToArrayAsync(http.RequestAborted);
        var images = await db.Set<WorkMetadataAsset>().AsNoTracking().Where(x => x.ItemId == id)
            .OrderByDescending(x => x.Revision).Take(200).Select(x => new { x.Revision, x.Kind, x.ContentType, x.Digest, x.Source }).ToArrayAsync(http.RequestAborted);
        var operations = await db.Set<WorkMetadataOperation>().AsNoTracking().Where(x=>x.ItemId==id).OrderByDescending(x=>x.Id).Take(100).Select(x=>new{x.Id,x.State,x.Source,x.ExternalId,x.AppliedRevision,x.Error,x.CreatedAt}).ToArrayAsync(http.RequestAborted);
        return Resp<object>.Ok(new { revisions, images, operations });
    }
}
