using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class ClientMediaEndpoints
{
    // Small independent slot budget: raster <=8MiB / track <=2MiB, never
    // consume the video source slots just for reading a preview image.
    private static readonly SemaphoreSlim ProtectedAttachmentSlots=new(2,2);
    private sealed record ProtectedAttachmentContext(User Actor,ProtectedJellyfinApprovalSnapshot Approval,
        ContentReadScope Scope,string[] AdditionalGenerations);

    private static async Task<ProtectedAttachmentContext?> PrepareAttachmentAsync(HttpContext http,OpenListDbContext db,
        MountService mount,User actor,ProtectedJellyfinDeviceProof device,long item,long? file)
    {
        var store=http.RequestServices.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
        var approval=store.CaptureApproval(device);
        if(approval==null)return null;
        var current=await CaptureProtectedClientAsync(db,mount,actor,approval.Library.LibraryId,http.RequestAborted);
        if(current==null){store.RevokeApproval(approval);return null;}
        if(!store.VerifyApproval(approval,current.Value.Proof)||!current.Value.Scope.Items.Contains(item))return null;
        var scope=current.Value.Scope;await ApplyProtectedClientDisplayAsync(scope,actor,db,mount,http.RequestAborted);
        if(!await db.MediaItems.AsNoTracking().AnyAsync(i=>i.Id==item&&i.LibraryId==approval.Library.LibraryId,http.RequestAborted))
            return null;
        if(file.HasValue&&(!scope.Files.Contains(file.Value)||!scope.Transport.Any(t=>t.FileId==file.Value)||
            !await db.MediaFiles.AsNoTracking().AnyAsync(f=>f.Id==file.Value&&f.ItemId==item,http.RequestAborted)))return null;
        return new(actor,approval,scope,db.ReadableAdditionalGenerations.ToArray());
    }
    private static async Task<bool> VerifyAttachmentAsync(HttpContext http,ProtectedAttachmentContext access,
        string? directToken=null,ProtectedJellyfinDirectGrant? directGrant=null)
    {
        var services=http.RequestServices;var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
        var approval=access.Approval;
        if(!store.IsApprovalCurrent(approval))return false;
        await using var verification=services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var db=verification.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var actor=await VerifyProtectedDeviceAsync(http,db,approval.Device);
        if(actor==null){store.RevokeApproval(approval);return false;}
        var current=await CaptureProtectedClientAsync(db,verification.ServiceProvider.GetRequiredService<MountService>(),
            actor,approval.Library.LibraryId,http.RequestAborted);
        if(current==null){store.RevokeApproval(approval);return false;}
        var generations=await LibraryRootDraftEndpoints.ReadableCanonicalGenerationsAsync(actor.Id,db,
            verification.ServiceProvider.GetRequiredService<MountService>(),http.RequestAborted);
        if(!access.AdditionalGenerations.SequenceEqual(generations)){store.RevokeApproval(approval);return false;}
        return store.VerifyApproval(approval,current.Value.Proof)&&
            (directGrant==null||directGrant.Approval==approval&&store.IsDirectCurrent(directToken,directGrant));
    }

    private static async Task<IResult> ProtectedArtwork(HttpContext http,string itemId,string kind)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||kind is not ("poster" or "backdrop")||
            http.Request.Query.Count!=0||http.Request.Headers.ContainsKey("Range"))return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        var ct=http.RequestAborted;
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var access=await PrepareAttachmentAsync(http,db,mount,identity.Value.Actor,identity.Value.Proof,item,null);
            if(access==null||!access.Scope.Artwork.Any(a=>a.ItemId==item&&a.Kind==kind))return Results.NotFound();
            if(!await ProtectedAttachmentSlots.WaitAsync(0,ct))return Results.StatusCode(429);
            try
            {
                var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
                async Task<bool> Verify()=>await VerifyAttachmentAsync(http,access);
                if(!await Verify())return Results.NotFound();
                var result=await LibraryRootDraftEndpoints.ServePublishedArtworkWithProofAsync(item,kind,access.Actor,
                    db,mount,http,Verify);
                // A known hinted, approved item failed its exact raster/source
                // proof. Revoke this approval generation, not any replacement.
                if(result is not FileContentHttpResult){store.RevokeApproval(access.Approval);return Results.NotFound();}
                if(!await Verify())return Results.NotFound();
                await result.ExecuteAsync(http);
                return Results.Empty;
            }
            finally{ProtectedAttachmentSlots.Release();}
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }
    private static async Task<IResult> ProtectedSubtitleList(HttpContext http,string itemId,string fileId)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||!CanonicalClientId(fileId,'d',out var file)||
            http.Request.Query.Count!=0)return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var access=await PrepareAttachmentAsync(http,db,mount,identity.Value.Actor,identity.Value.Proof,item,file);
            if(access==null)return Results.NotFound();
            var tracks=await LibraryRootDraftEndpoints.ListProtectedClientSubtitlesAsync(item,file,db,http.RequestAborted);
            if(!await VerifyAttachmentAsync(http,access))return Results.NotFound();
            var rows=tracks.Select((t,index)=>new{Id=t.Id,FileId=Id('d',t.FileId),t.Format,Name=$"Subtitle {index+1}"}).ToArray();
            await Json(new{Items=rows,TotalRecordCount=rows.Length}).ExecuteAsync(http);
            return Results.Empty;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }
    private static async Task<IResult> ProtectedSubtitleBytes(HttpContext http,string itemId,string fileId,string trackId)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||!CanonicalClientId(fileId,'d',out var file)||
            !Guid.TryParseExact(trackId,"N",out var guid)||guid.ToString("N")!=trackId||
            http.Request.Query.Count!=0||http.Request.Headers.ContainsKey("Range")||
            DirectToken(http.Request) is not { } token)return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        var ct=http.RequestAborted;
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
            var grant=store.FindDirect(token,identity.Value.Proof,item,file);
            if(grant==null)return Results.NotFound();
            var access=await PrepareAttachmentAsync(http,db,mount,identity.Value.Actor,identity.Value.Proof,item,file);
            if(access==null||access.Approval!=grant.Approval)return Results.NotFound();
            var tracks=await LibraryRootDraftEndpoints.ListProtectedClientSubtitlesAsync(item,file,db,ct);
            if(!tracks.Any(t=>t.Id==trackId&&t.FileId==file))return Results.NotFound();
            if(!await ProtectedAttachmentSlots.WaitAsync(0,ct))return Results.StatusCode(429);
            try
            {
                async Task<bool> Verify()=>await VerifyAttachmentAsync(http,access,token,grant);
                if(!await Verify())return Results.NotFound();
                var result=await LibraryRootDraftEndpoints.ServePublishedSidecarWithProofAsync(item,"subtitle",
                    "published:"+trackId,file,db,mount,http,Verify);
                if(result is not FileContentHttpResult){store.RevokeDirect(token,identity.Value.Proof);return Results.NotFound();}
                if(!await Verify()){store.RevokeDirect(token,identity.Value.Proof);return Results.NotFound();}
                await result.ExecuteAsync(http);
                return Results.Empty;
            }
            finally{ProtectedAttachmentSlots.Release();}
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }
}
