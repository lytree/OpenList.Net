using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class ClientMediaEndpoints
{
    internal const string ProtectedDirectHeader="X-OpenList-Protected-Playback";
    private static string? DirectToken(HttpRequest request)
    {
        var header=request.Headers[ProtectedDirectHeader];
        var token=header.Count==1?header[0]:null;
        return token is {Length:64}&&token.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')?token:null;
    }
    private static bool CanonicalClientId(string? value,char kind,out long id)
    {
        id=Parse(value,kind);
        return id>0&&value==Id(kind,id);
    }

    // Full source hash verification uses the existing narrow 32MiB
    // self-contained MP4 publication manifest, never a legacy path or probe.
    // Both issue and every Range/HEAD read recheck all proofs. A mismatch
    // invalidates the old capability rather than retrying another source.
    private static async Task<(ContentPlaybackBinding Binding,LibraryRootDraftEndpoints.TransportEvidence Evidence,byte[] Bytes)?> ReadProtectedDirectAsync(
        HttpContext http,OpenListDbContext db,MountService mount,User actor,
        ProtectedJellyfinApprovalSnapshot approval,long item,long file,ContentPlaybackBinding? required=null)
    {
        var services=http.RequestServices;var ct=http.RequestAborted;
        var store=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();var device=approval.Device;
        if(!store.IsApprovalCurrent(approval))return null;
        var current=await CaptureProtectedClientAsync(db,mount,actor,approval.Library.LibraryId,ct);
        if(current==null){store.RevokeApproval(approval);return null;}
        if(!store.VerifyApproval(approval,current.Value.Proof))return null;
        var transport=await LibraryRootDraftEndpoints.ResolveTransportAsync(actor,item,file,db,mount,ct);
        if(transport==null)return null;
        var b=transport.Value.Binding;
        if(b.ActorId!=actor.Id||b.LibraryId!=approval.Library.LibraryId||b.ItemId!=item||b.FileId!=file||b.LargeSource||
            b.PublicationId!=approval.Library.PublicationId||b.PublicationEvidenceDigest!=approval.Library.EvidenceDigest||
            b.ScopeDigest!=approval.Library.ScopeDigest||required!=null&&b!=required)return null;
        var bytes=await LibraryRootDraftEndpoints.ReadTransportSourceAsync(transport.Value.Evidence,mount,ct);
        if(bytes==null)return null;

        await using var verify=services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var freshDb=verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var freshMount=verify.ServiceProvider.GetRequiredService<MountService>();
        var freshActor=await VerifyProtectedDeviceAsync(http,freshDb,device);
        if(freshActor==null){store.Revoke(device);return null;}
        var fresh=await CaptureProtectedClientAsync(freshDb,freshMount,freshActor,approval.Library.LibraryId,ct);
        if(fresh==null){store.RevokeApproval(approval);return null;}
        if(!store.VerifyApproval(approval,fresh.Value.Proof))return null;
        var after=await LibraryRootDraftEndpoints.ResolveTransportAsync(freshActor,item,file,freshDb,freshMount,ct);
        if(after==null||after.Value.Binding!=b||after.Value.Evidence!=transport.Value.Evidence||
            !store.IsApprovalCurrent(approval)||await VerifyProtectedDeviceAsync(http,freshDb,device)==null)return null;
        return (b,transport.Value.Evidence,bytes);
    }

    private static async Task<IResult> IssueProtectedDirect(HttpContext http,string itemId)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||http.Request.Query.Count!=0||
            (http.Request.Headers.ContainsKey(ProtectedDirectHeader)||http.Request.Headers.ContainsKey(ProtectedHlsHeader)))return Results.BadRequest();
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
            var approval=store.CaptureApproval(identity.Value.Proof);
            if(approval==null)return Results.NotFound();
            if(!store.CanIssueDirect(approval))return Results.Conflict();
            using var body=await ReadProtectedPairBody(http);
            if(body==null||!ExactFields(body.RootElement,"mediaSourceId")||
                !body.RootElement.TryGetProperty("mediaSourceId",out var field)||field.ValueKind!=System.Text.Json.JsonValueKind.String||
                !CanonicalClientId(field.GetString(),'d',out var file))return Results.BadRequest();
            if(!await ContentPlaybackGrantEndpoints.SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
            try
            {
                var snapshot=await ReadProtectedDirectAsync(http,db,mount,identity.Value.Actor,approval,item,file);
                if(snapshot==null)return Results.NotFound();
                var grant=store.IssueDirect(approval,snapshot.Value.Binding);
                if(grant==null)return Results.Conflict();
                var url=$"/jellyfin/Protected/Items/{Id('c',item)}/Files/{Id('d',file)}/Stream";
                await Json(new {MediaSourceId=Id('d',file),StreamUrl=url,PlaybackGrant=grant.Value.Token,
                    ExpiresAt=grant.Value.ExpiresAt,SupportsDirectPlay=true,SupportsTranscoding=false}).ExecuteAsync(http);
                return Results.Empty;
            }
            finally{ContentPlaybackGrantEndpoints.SourceBudget.Release();}
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }

    private static async Task<IResult> StreamProtectedDirect(HttpContext http,string itemId,string fileId)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||!CanonicalClientId(fileId,'d',out var file)||
            http.Request.Query.Count!=0||http.Request.Headers.ContainsKey(ProtectedHlsHeader)||DirectToken(http.Request) is not { } token)return Results.NotFound();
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
            if(http.Request.Headers.ContainsKey("If-Range"))return Results.StatusCode(416);
            if(http.Request.Headers.ContainsKey("Range"))
            {
                var ranges=http.Request.Headers.Range;
                if(ranges.Count!=1||!Microsoft.Net.Http.Headers.RangeHeaderValue.TryParse(ranges[0],out var range)||
                    range==null||range.Ranges.Count!=1||
                    !string.Equals(range.Unit.ToString(),"bytes",StringComparison.OrdinalIgnoreCase))return Results.StatusCode(416);
            }
            if(!await ContentPlaybackGrantEndpoints.SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
            try
            {
                var snapshot=await ReadProtectedDirectAsync(http,db,mount,identity.Value.Actor,grant.Approval,item,file,grant.Binding);
                if(snapshot==null){store.RevokeDirect(token,identity.Value.Proof);return Results.NotFound();}
                if(!store.IsDirectCurrent(token,grant))return Results.NotFound();
                // The exact copied bytes are the sole response source. Hold
                // both the ownership read lease and the shared slot until sent.
                await Results.File(snapshot.Value.Bytes,"video/mp4",enableRangeProcessing:true).ExecuteAsync(http);
                return Results.Empty;
            }
            finally{ContentPlaybackGrantEndpoints.SourceBudget.Release();}
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }

    private static async Task<IResult> RevokeProtectedDirect(HttpContext http)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0||http.Request.Headers.ContainsKey(ProtectedHlsHeader)||DirectToken(http.Request) is not { } token)return Results.NotFound();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return Results.StatusCode(503);
        var identity=await ProtectedDeviceAsync(http,services.GetRequiredService<OpenListDbContext>());
        if(identity==null)return Results.Unauthorized();
        return services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().RevokeDirect(token,identity.Value.Proof)?
            Results.NoContent():Results.NotFound();
    }
}
