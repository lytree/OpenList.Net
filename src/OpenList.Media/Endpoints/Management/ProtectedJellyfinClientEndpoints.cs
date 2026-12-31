using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class ClientMediaEndpoints
{
    // An opt-in extension, not a widening of ordinary Jellyfin paths.
    // The default registrations for BOTH runtime switches are false.
    private static bool ProtectedClientEnabled(HttpContext http)=>
        http.RequestServices.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled&&
        http.RequestServices.GetRequiredService<ProtectedJellyfinClientRuntime>().IsolatedEnabled&&
        ContentPlaybackGrantEndpoints.Local(http);

    private static void MapProtectedClient(IEndpointRouteBuilder app,IEndpointRouteBuilder jellyfin)
    {
        var group=jellyfin.MapGroup("/Protected").WithMetadata(new DisableCorsAttribute());
        group.MapPost("/Pair",(Delegate)((HttpContext http)=>BeginProtectedPair(http)));
        group.MapPost("/Revoke",(Delegate)((HttpContext http)=>RevokeProtectedDevice(http)));
        group.MapGet("/Libraries",(Delegate)((HttpContext http)=>ProtectedCatalog(http,null,null)));
        group.MapGet("/Libraries/{libraryId}/Items",(HttpContext http,string libraryId)=>ProtectedCatalog(http,libraryId,null));
        group.MapGet("/Items/{itemId}",(HttpContext http,string itemId)=>ProtectedCatalog(http,null,itemId));
        group.MapGet("/Items/{itemId}/Files",(HttpContext http,string itemId)=>ProtectedCatalog(http,null,itemId,files:true));
        group.MapPost("/Items/{itemId}/Playback",(HttpContext http,string itemId)=>IssueProtectedDirect(http,itemId));
        group.MapMethods("/Items/{itemId}/Files/{fileId}/Stream",["GET","HEAD"],
            (HttpContext http,string itemId,string fileId)=>StreamProtectedDirect(http,itemId,fileId));
        group.MapPost("/Playback/Revoke",(Delegate)((HttpContext http)=>RevokeProtectedDirect(http)));
        group.MapPost("/Items/{itemId}/Hls",(HttpContext http,string itemId)=>IssueProtectedDeviceHls(http,itemId));
        group.MapMethods("/Items/{itemId}/Files/{fileId}/Hls/{part}",["GET","HEAD"],
            (HttpContext http,string itemId,string fileId,string part)=>StreamProtectedDeviceHls(http,itemId,fileId,part));
        group.MapPost("/Hls/Revoke",(Delegate)((HttpContext http)=>RevokeProtectedDeviceHls(http)));
        group.MapMethods("/Items/{itemId}/Images/{kind}",["GET","HEAD"],(HttpContext http,string itemId,string kind)=>ProtectedArtwork(http,itemId,kind));
        group.MapGet("/Items/{itemId}/Files/{fileId}/Subtitles",(HttpContext http,string itemId,string fileId)=>ProtectedSubtitleList(http,itemId,fileId));
        group.MapMethods("/Items/{itemId}/Files/{fileId}/Subtitles/{trackId}",["GET","HEAD"],
            (HttpContext http,string itemId,string fileId,string trackId)=>ProtectedSubtitleBytes(http,itemId,fileId,trackId));

        var web=app.MapGroup("/api/media/manage/client/jellyfin/protected/pair")
            .RequireAuthorization().WithMetadata(new DisableCorsAttribute());
        web.MapPost("/confirm",(Delegate)((HttpContext http)=>ConfirmProtectedPair(http)));
        web.MapPost("/revoke",(Delegate)((HttpContext http)=>RevokeProtectedReceipt(http)));
    }
    private static void PrivateClientResponse(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Cross-Origin-Resource-Policy"]="same-origin";
    }

    // Protected extension requests are header-authenticated only; ordinary
    // Jellyfin URL credentials remain supported only for ordinary legacy routes.
    private static async Task<(User Actor,ProtectedJellyfinDeviceProof Proof)?> ProtectedDeviceAsync(HttpContext http,OpenListDbContext db)
    {
        if(http.Request.Query.ContainsKey("api_key")||http.Request.Query.ContainsKey("access_token"))return null;
        var token=Token(http.Request);
        var sessions=http.RequestServices.GetRequiredService<JellyfinSessionStore>();
        if(!sessions.TryGet(token,out var session))return null;
        var proof=ProtectedJellyfinDeviceGrantStore.Proof(token,session.UserId,session.Stamp,session.CreatedAt);
        if(proof==null)return null;
        var actor=await VerifyProtectedDeviceAsync(http,db,proof);
        if(actor==null)
        {
            http.RequestServices.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().Revoke(proof);
            if(sessions.TryGet(token,out var current)&&current==session)sessions.Remove(token);
            return null;
        }
        return (actor,proof);
    }
    private static async Task<User?> VerifyProtectedDeviceAsync(HttpContext http,OpenListDbContext db,ProtectedJellyfinDeviceProof proof)
    {
        var services=http.RequestServices;
        var sessions=services.GetRequiredService<JellyfinSessionStore>();
        if(!sessions.TryFindByDigest(proof.SessionDigest,out var device)||device.UserId!=proof.ActorId||
            device.Stamp!=proof.AccountStamp||device.CreatedAt!=proof.SignedInAt||
            IsStaleDeviceSession(http,device.UserId,device.CreatedAt))return null;
        var actor=await db.Users.AsNoTracking().SingleOrDefaultAsync(a=>a.Id==device.UserId&&!a.Disabled,http.RequestAborted);
        if(actor==null||actor.TwoFactorEnabled||Stamp(actor)!=device.Stamp||
            !sessions.TryFindByDigest(proof.SessionDigest,out var fresh)||fresh!=device||
            IsStaleDeviceSession(http,device.UserId,device.CreatedAt))return null;
        return actor;
    }
    private static async Task<(ProtectedJellyfinLibraryProof Proof,ContentReadScope Scope)?> CaptureProtectedClientAsync(
        OpenListDbContext db,MountService mount,User actor,long library,CancellationToken ct)
    {
        if(library<=0)return null;
        var scope=await LibraryRootDraftEndpoints.CaptureContentReadScopeAsync(actor,db,mount,ct);
        if(!scope.ProtectedLibraries.Contains(library)||!scope.VisibleLibraries.Contains(library)||
            scope.Digest.Length!=64||!scope.Digest.All(char.IsAsciiHexDigit))return null;
        var p=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==library,ct);
        if(p==null||!Guid.TryParseExact(p.PublicationId,"N",out _)||
            p.EvidenceDigest.Length!=64||!p.EvidenceDigest.All(char.IsAsciiHexDigit))return null;
        return (new(library,p.PublicationId,p.EvidenceDigest,scope.Digest),scope);
    }

    private static async Task ApplyProtectedClientDisplayAsync(ContentReadScope scope,User actor,OpenListDbContext db,
        MountService mount,CancellationToken ct)
    {
        scope.Apply(db);db.FilterMediaDisplay=true;
        db.ReadableAdditionalOwnerId=actor.Id;
        db.ReadableAdditionalGenerations=await LibraryRootDraftEndpoints.ReadableCanonicalGenerationsAsync(actor.Id,db,mount,ct);
    }

    private static async Task<IResult> BeginProtectedPair(HttpContext http)
    {
        PrivateClientResponse(http);
        var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0||http.Request.ContentLength is >0)return Results.BadRequest();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return Results.StatusCode(503);
        var db=services.GetRequiredService<OpenListDbContext>();
        var identity=await ProtectedDeviceAsync(http,db);
        if(identity==null)return Results.Unauthorized();
        var code=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().Begin(identity.Value.Proof);
        return code==null?Results.StatusCode(409):Json(new {PairCode=code,ExpiresInSeconds=120});
    }
    private static async Task<JsonDocument?> ReadProtectedPairBody(HttpContext http)
    {
        if(!http.Request.HasJsonContentType()||http.Request.ContentLength is >4096||http.Request.Query.Count!=0)return null;
        try
        {
            using var memory=new MemoryStream();
            var buffer=new byte[1024];int read;
            while((read=await http.Request.Body.ReadAsync(buffer,http.RequestAborted))!=0)
            {
                if(memory.Length+read>4096)return null;
                memory.Write(buffer,0,read);
            }
            return JsonDocument.Parse(memory.ToArray(),new JsonDocumentOptions{MaxDepth=8});
        }
        catch(Exception ex) when(ex is IOException or JsonException){return null;}
    }
    private static bool ExactFields(JsonElement element,params string[] names)=>
        element.ValueKind==JsonValueKind.Object&&element.EnumerateObject().Select(x=>x.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal),StringComparer.Ordinal);
    private static string? PairValue(JsonElement root,string name)
    {
        if(!root.TryGetProperty(name,out var value)||value.ValueKind!=JsonValueKind.String)return null;
        var token=value.GetString();
        return token is {Length:64}&&token.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9')?token:null;
    }

    private static async Task<IResult> ConfirmProtectedPair(HttpContext http)
    {
        PrivateClientResponse(http);
        var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        try
        {
            var web=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(web==null)return Results.Unauthorized();
            using var body=await ReadProtectedPairBody(http);
            if(body==null||!ExactFields(body.RootElement,"pairCode","libraryId")||
                PairValue(body.RootElement,"pairCode") is not { } code||
                !body.RootElement.TryGetProperty("libraryId",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetInt64(out var library)||library<=0)
                return Results.BadRequest();
            var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
            var device=store.InspectPending(code,web.Value.Actor.Id);
            if(device==null)return Results.NotFound();
            var actor=await VerifyProtectedDeviceAsync(http,db,device);
            if(actor==null||actor.Id!=web.Value.Actor.Id){store.Revoke(device);return Results.NotFound();}
            var binding=await CaptureProtectedClientAsync(db,mount,actor,library,http.RequestAborted);
            if(binding==null)return Results.NotFound();
            // Independently recheck both authenticated sessions after the content proof.
            await using var verify=services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var freshDb=verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var webAgain=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,freshDb);
            if(webAgain==null||webAgain.Value.Proof!=web.Value.Proof)return Results.NotFound();
            var deviceAgain=await VerifyProtectedDeviceAsync(http,freshDb,device);
            if(deviceAgain==null){store.Revoke(device);return Results.NotFound();}
            var final=await CaptureProtectedClientAsync(freshDb,verify.ServiceProvider.GetRequiredService<MountService>(),
                deviceAgain,library,http.RequestAborted);
            if(final==null||final.Value.Proof!=binding.Value.Proof)return Results.Conflict();
            if(await VerifyProtectedDeviceAsync(http,freshDb,device)==null){store.Revoke(device);return Results.NotFound();}
            var lastWeb=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,freshDb);
            if(lastWeb==null||lastWeb.Value.Proof!=web.Value.Proof)return Results.NotFound();
            var receipt=store.ApproveWithReceipt(code,actor.Id,device,final.Value.Proof);
            return receipt==null?Results.Conflict():Results.Ok(Resp<object>.Ok(new {receipt,expiresInSeconds=300}));
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException)
        {return Results.StatusCode(503);}
    }
    private static async Task<IResult> RevokeProtectedReceipt(HttpContext http)
    {
        PrivateClientResponse(http);
        var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return Results.StatusCode(503);
        var db=services.GetRequiredService<OpenListDbContext>();
        var web=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(web==null)return Results.Unauthorized();
        using var body=await ReadProtectedPairBody(http);
        if(body==null||!ExactFields(body.RootElement,"receipt")||PairValue(body.RootElement,"receipt") is not { } receipt)
            return Results.BadRequest();
        return services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().RevokeByReceipt(receipt,web.Value.Actor.Id)
            ?Results.Ok(Resp.Ok()):Results.NotFound();
    }
    private static async Task<IResult> RevokeProtectedDevice(HttpContext http)
    {
        PrivateClientResponse(http);
        var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0)return Results.BadRequest();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return Results.StatusCode(503);
        var db=services.GetRequiredService<OpenListDbContext>();
        var identity=await ProtectedDeviceAsync(http,db);
        if(identity==null)return Results.Unauthorized();
        services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().Revoke(identity.Value.Proof);
        return Results.NoContent();
    }
    private static void RevokeOnDeviceLogout(HttpContext http,string? token)
    {
        var services=http.RequestServices;
        var sessions=services.GetRequiredService<JellyfinSessionStore>();
        if(sessions.TryGet(token,out var current)&&ProtectedJellyfinDeviceGrantStore.Proof(token,current.UserId,current.Stamp,current.CreatedAt) is { } proof)
            services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().Revoke(proof);
    }

    private static bool ProtectedPaging(HttpRequest request,out int start,out int limit)
    {
        start=0;limit=50;
        foreach(var p in request.Query)
        {
            if(p.Value.Count!=1||!int.TryParse(p.Value[0],NumberStyles.None,CultureInfo.InvariantCulture,out var n))return false;
            if(p.Key=="StartIndex"&&n is >=0 and <=1000)start=n;
            else if(p.Key=="Limit"&&n is >=1 and <=100)limit=n;
            else return false;
        }
        return true;
    }
    private static string ClientLabel(string? value,string fallback)
    {
        if(string.IsNullOrWhiteSpace(value))return fallback;
        var text=value.Trim();
        if(text.Any(char.IsControl)||text.IndexOfAny(['/', '\\'])>=0||text.Contains("://",StringComparison.Ordinal))return fallback;
        return text.Length<=200?text:text[..200];
    }
    private static string ProtectedKind(MediaLibraryType t)=>t switch
    {
        MediaLibraryType.Movie=>"Movie",
        MediaLibraryType.TvShow=>"Series",
        _=>"Video"
    };

    // Capture and check exact permission twice, under the root/maintenance
    // lease. Never reuse the legacy list mapper (it may expose unreviewed
    // associations or source information). Send only this narrow DTO.
    private static async Task<IResult> ProtectedCatalog(HttpContext http,string? libraryId,string? itemId,bool files=false)
    {
        PrivateClientResponse(http);
        var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        int start=0,limit=50;
        if(libraryId!=null?!ProtectedPaging(http.Request,out start,out limit):http.Request.Query.Count!=0)
            return Results.BadRequest();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        var ct=http.RequestAborted;
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var device=identity.Value.Proof;var actor=identity.Value.Actor;
            var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
            var approved=store.CaptureApproval(device);
            if(approved==null)return Results.NotFound();
            long id=approved.Library.LibraryId;
            if(libraryId!=null&&libraryId!=Id('b',id))return Results.NotFound();
            var captured=await CaptureProtectedClientAsync(db,mount,actor,id,ct);
            if(captured==null){store.RevokeApproval(approved);return Results.NotFound();}
            if(!store.VerifyApproval(approved,captured.Value.Proof))return Results.NotFound();
            var scope=captured.Value.Scope;
            await ApplyProtectedClientDisplayAsync(scope,actor,db,mount,ct);
            var query=db.MediaItems.AsNoTracking().Where(i=>i.LibraryId==id&&scope.Items.Contains(i.Id));
            // Explicit version intersection on every query, before pagination.
            var rows=from i in query join r in db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==id&&r.FileId==0)
                on new {ItemId=i.Id,Revision=i.Revision} equals new {r.ItemId,Revision=r.ItemRevision}
                select new {i.Id,i.Title,i.Type,i.Year};
            object payload;
            if(itemId!=null)
            {
                long item=Parse(itemId,'c');
                if(item<=0||itemId!=Id('c',item))return Results.NotFound();
                var row=await rows.SingleOrDefaultAsync(i=>i.Id==item,ct);
                if(row==null)return Results.NotFound();
                if(files)
                {
                    var directIds=scope.Transport.Select(t=>t.FileId).ToArray();
                    var hlsIds=scope.Transport.Where(t=>t.HlsEligible).Select(t=>t.FileId).Concat(scope.LargePlayback.Select(t=>t.FileId)).Distinct().ToArray();
                    var eligible=directIds.Concat(hlsIds).Distinct().ToArray();
                    var matching=from f in db.MediaFiles.AsNoTracking().Where(f=>f.ItemId==item&&scope.Files.Contains(f.Id)&&eligible.Contains(f.Id))
                        join r in db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==id&&r.ItemId==item&&r.FileId>0)
                            on new {FileId=f.Id,FileRevision=(long?)f.Revision} equals new {r.FileId,r.FileRevision}
                        orderby f.Id
                        select new {f.Id,Size=r.Size};
                    var sources=await matching.Take(18).ToArrayAsync(ct);
                    payload=new {Items=sources.Select(f=>new{Id=Id('d',f.Id),ItemId=Id('c',item),f.Size,
                        Container="mp4",SupportsDirectPlay=directIds.Contains(f.Id),SupportsHlsCompatibility=hlsIds.Contains(f.Id),SupportsTranscoding=false}).ToArray(),TotalRecordCount=sources.Length};
                }
                else payload=new {Id=Id('c',row.Id),ParentId=Id('b',id),Name=ClientLabel(row.Title,"Protected item"),
                    Type=ProtectedKind(row.Type),ProductionYear=row.Year,IsFolder=false};
            }
            else if(libraryId!=null)
            {
                var count=await rows.CountAsync(ct);
                var page=await rows.OrderBy(i=>i.Id).Skip(start).Take(limit).ToArrayAsync(ct);
                payload=new {Items=page.Select(row=>new {Id=Id('c',row.Id),ParentId=Id('b',id),
                    Name=ClientLabel(row.Title,"Protected item"),Type=ProtectedKind(row.Type),ProductionYear=row.Year,IsFolder=false}).ToArray(),
                    TotalRecordCount=count,StartIndex=start};
            }
            else
            {
                var library=await db.MediaLibraries.AsNoTracking().Where(l=>l.Id==id).Select(l=>new{l.Id,l.Name}).SingleOrDefaultAsync(ct);
                if(library==null)return Results.NotFound();
                payload=new {Items=new[]{new{Id=Id('b',library.Id),Name=ClientLabel(library.Name,"Protected library"),
                    Type="CollectionFolder",IsFolder=true}},TotalRecordCount=1,StartIndex=0};
            }
            // Fresh scope / current session immediately before bytes, not cached auth.
            await using(var verify=services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            {
                var freshDb=verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var current=await VerifyProtectedDeviceAsync(http,freshDb,device);
                var fresh=current==null?null:await CaptureProtectedClientAsync(freshDb,
                    verify.ServiceProvider.GetRequiredService<MountService>(),current,id,ct);
                if(fresh==null){store.RevokeApproval(approved);return Results.NotFound();}
                var generations=await LibraryRootDraftEndpoints.ReadableCanonicalGenerationsAsync(current!.Id,freshDb,
                    verify.ServiceProvider.GetRequiredService<MountService>(),ct);
                if(!db.ReadableAdditionalGenerations.SequenceEqual(generations)){store.RevokeApproval(approved);return Results.NotFound();}
                if(!store.VerifyApproval(approved,fresh.Value.Proof)||fresh.Value.Proof!=captured.Value.Proof)
                    return Results.NotFound();
            }
            await Json(payload).ExecuteAsync(http);
            return Results.Empty;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }
}
