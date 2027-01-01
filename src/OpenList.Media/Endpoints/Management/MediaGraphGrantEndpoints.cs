using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static class MediaGraphGrantEndpoints
{
    internal sealed record GrantRequest(Guid RequestId,long UserId,long LibraryId,long ItemId,Guid UnitId,long FileId,
        bool Allowed,long? ExpectedRevision);
    internal static void MapMediaGraphReaderGrants(this RouteGroupBuilder group)
    {
        var grants=group.MapGroup("/manage/resource-graph/reader-grants").WithMetadata(new DisableCorsAttribute()).RequireAuthorization("admin");
        grants.MapPost("",WriteAsync);
        grants.MapGet("",ReadAsync);
        grants.MapGet("/works",ReadWorksAsync);
    }

    private static bool Enabled(HttpContext http)=>http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().IsolatedEnabled &&
        ContentPlaybackGrantEndpoints.Local(http);
    private static async Task<bool> IsGrantAdminAsync(HttpContext http,OpenListDbContext db)
        => (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Actor.Id==http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().GrantAdminUserId;
    internal static async Task<bool> CanManageAsync(HttpContext http,OpenListDbContext db)
        => Enabled(http) && await IsGrantAdminAsync(http,db);

    private static async Task<Resp<object>> ReadWorksAsync(HttpContext http,OpenListDbContext db,long? afterId=null)
    {
        http.Response.Headers.CacheControl="no-store";
        if(!await CanManageAsync(http,db)||!OperatingSystem.IsWindows()||
            !http.RequestServices.GetRequiredService<ResourceGraphRuntime>().IsolatedEnabled)
            return Resp<object>.Fail("not available",403);
        if(afterId is <0)return Resp<object>.Fail("invalid cursor",400);
        var ct=http.RequestAborted;
        // This is a management-only locator, never a consumer grant. No paths,
        // sources, accounts, protected works or unconfirmed items leave it.
        var rows=await (from work in db.Set<MediaWorkOwnership>().AsNoTracking()
            join item in db.MediaItems.AsNoTracking() on work.ItemId equals item.Id
            where !work.Archived && work.PrimaryLibraryId==item.LibraryId && item.Id>(afterId??0) &&
              item.SourceRootDraftId==null &&
              db.MediaLibraries.Any(l=>l.Id==item.LibraryId) &&
              !db.MediaContentPublications.Any(x=>x.LibraryId==item.LibraryId) &&
              !db.MediaContentPublicationStates.Any(x=>x.LibraryId==item.LibraryId) &&
              !db.MediaContentPublicationHistories.Any(x=>x.LibraryId==item.LibraryId) &&
              !db.MediaContentDrafts.Any(x=>x.LibraryId==item.LibraryId)
            orderby item.Id
            select new {itemId=item.Id,title=item.Title}).Take(101).ToListAsync(ct);
        return Resp<object>.Ok(new {works=rows.Take(100),nextAfterId=rows.Count>100?(long?)rows[99].itemId:null});
    }

    private static async Task<Resp<object>> ReadAsync(HttpContext http,OpenListDbContext db,long libraryId)
    {
        http.Response.Headers.CacheControl="no-store";
        if(!Enabled(http)||!await IsGrantAdminAsync(http,db))
            return Resp<object>.Fail("not available",403);
        var rows=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g=>g.LibraryId==libraryId)
            .OrderBy(g=>g.UserId).ThenBy(g=>g.ItemId).ThenBy(g=>g.UnitId).ThenBy(g=>g.FileId).Take(1001).ToListAsync(http.RequestAborted);
        if(rows.Count>1000)return Resp<object>.Fail("grant list exceeds review scope",409);
        return Resp<object>.Ok(rows);
    }

    private static async Task<Resp<object>> WriteAsync(GrantRequest request,HttpContext http,OpenListDbContext db)
    {
        http.Response.Headers.CacheControl="no-store";
        if(!Enabled(http))return Resp<object>.Fail("not available",403);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null||auth.Value.Actor.Id!=http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().GrantAdminUserId)return Resp<object>.Fail("not available",403);
        var ct=http.RequestAborted;
        if(request.RequestId==Guid.Empty||request.UserId<0||request.LibraryId<=0||request.ItemId<0||request.FileId<0||
            (request.ItemId==0&&(request.UnitId!=Guid.Empty||request.FileId!=0))||
            (request.FileId>0&&request.UnitId==Guid.Empty))
            return Resp<object>.Fail("invalid scope",400);
        var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{kind="reader_grant_v1",request})));
        // Match the observation/confirmation lease order before opening the SQL transaction.
        // An ACL writer cannot revoke a scope between a same-process resource event final check and its durable journal commit.
        using var permit=http.RequestServices.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var libraryLease=roots==null?null:MediaLibraryLease.TryAcquire(db,request.LibraryId);
        if(libraryLease==null)return Resp<object>.Fail("grant conflict",409);
        try
        {
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var receipt=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==request.RequestId,ct);
            if(receipt!=null)
            {
                if(receipt.ActorId!=auth.Value.Actor.Id||receipt.Fingerprint!=fingerprint)return Resp<object>.Fail("request conflict",409);
                return Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(receipt.ResultJson));
            }
            var library=await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l=>l.Id==request.LibraryId,ct);
            if(library==null||request.UserId==0&&library.Private||request.UserId>0&&
                !await db.Users.AsNoTracking().AnyAsync(u=>u.Id==request.UserId&&!u.Disabled,ct))
                return Resp<object>.Fail("invalid principal or library",404);
            if(request.ItemId>0&&request.Allowed)
            {
                var included=await db.Set<MediaLibraryItemLink>().AsNoTracking().AnyAsync(x=>x.LibraryId==request.LibraryId&&x.ItemId==request.ItemId&&x.Status=="included",ct);
                var work=await db.Set<MediaWorkOwnership>().AsNoTracking().AnyAsync(w=>w.ItemId==request.ItemId&&!w.Archived,ct);
                var owner=await (from i in db.MediaItems.AsNoTracking() join l in db.MediaLibraries.AsNoTracking() on i.LibraryId equals l.Id
                    where i.Id==request.ItemId select l).SingleOrDefaultAsync(ct);
                if(!included||!work||owner==null||owner.Private&&!library.Private)
                    return Resp<object>.Fail("invalid work scope",404);
                if(request.UnitId!=Guid.Empty&&!await db.Set<MediaPlaybackUnit>().AsNoTracking().AnyAsync(u=>u.Id==request.UnitId&&u.ItemId==request.ItemId,ct))
                    return Resp<object>.Fail("invalid unit scope",404);
                if(request.FileId>0&&!await (from source in db.Set<MediaLibrarySourceLink>().AsNoTracking()
                    join link in db.Set<MediaFileResourceLink>().AsNoTracking() on new{source.FileId,source.ItemId} equals new{link.FileId,link.ItemId}
                    where source.LibraryId==request.LibraryId&&source.ItemId==request.ItemId&&source.FileId==request.FileId&&
                    source.Status=="included"&&link.UnitId==request.UnitId select link).AnyAsync(ct))
                    return Resp<object>.Fail("invalid source scope",404);
            }
            var row=await db.Set<MediaGraphConsumerGrant>().FindAsync([request.UserId,request.LibraryId,request.ItemId,request.UnitId,request.FileId],ct);
            if(row?.Revision!=request.ExpectedRevision||row!=null&&row.Allowed==request.Allowed)
                return Resp<object>.Fail("stale or unchanged",409);
            if(row==null)
            {
                if(!request.Allowed)return Resp<object>.Fail("no existing grant",404);
                row=new(){UserId=request.UserId,LibraryId=request.LibraryId,ItemId=request.ItemId,UnitId=request.UnitId,FileId=request.FileId};
                db.Add(row);
            }
            else row.Revision++;
            row.Allowed=request.Allowed;row.ChangedBy=auth.Value.Actor.Id;row.ChangedAt=DateTimeOffset.UtcNow;
            var result=new{row.UserId,row.LibraryId,row.ItemId,row.UnitId,row.FileId,row.Allowed,row.Revision,row.ChangedBy,row.ChangedAt};
            db.Add(new ResourceGraphReceipt{RequestId=request.RequestId,ActorId=auth.Value.Actor.Id,Fingerprint=fingerprint,
                ResultJson=JsonSerializer.Serialize(result),RecordedAt=row.ChangedAt});
            if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db)==null)return Resp<object>.Fail("session changed",403);
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return Resp<object>.Ok(result);
        }
        catch(Exception e) when(e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException)
        {db.ChangeTracker.Clear();return Resp<object>.Fail("grant conflict",409);}
    }
}
