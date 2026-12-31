using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Infrastructure.Transcode;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class ClientMediaEndpoints
{
    internal const string ProtectedHlsHeader="X-OpenList-Protected-Hls";
    private static string? DeviceHlsToken(HttpRequest request)
    {
        var header=request.Headers[ProtectedHlsHeader];
        var token=header.Count==1?header[0]:null;
        return token is {Length:64}&&token.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')?token:null;
    }
    private static bool HlsBindingMatches(ProtectedJellyfinApprovalSnapshot approval,ContentPlaybackBinding binding,long item,long file)=>
        binding.ActorId==approval.Device.ActorId&&binding.LibraryId==approval.Library.LibraryId&&
        binding.PublicationId==approval.Library.PublicationId&&binding.PublicationEvidenceDigest==approval.Library.EvidenceDigest&&
        binding.ScopeDigest==approval.Library.ScopeDigest&&binding.ItemId==item&&binding.FileId==file;

    private static async Task<(ContentPlaybackBinding Binding,LibraryRootDraftEndpoints.LargePlaybackEvidence Evidence)?> ResolveProtectedDeviceLargeAsync(
        HttpContext http,OpenListDbContext db,MountService mount,User actor,ProtectedJellyfinApprovalSnapshot approval,long item,long file)
    {
        var store=http.RequestServices.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
        if(!store.IsApprovalCurrent(approval))return null;
        var current=await CaptureProtectedClientAsync(db,mount,actor,approval.Library.LibraryId,http.RequestAborted);
        if(current==null){store.RevokeApproval(approval);return null;}
        if(!store.VerifyApproval(approval,current.Value.Proof)||!current.Value.Scope.LargePlayback.Any(x=>x.FileId==file))return null;
        var source=await LibraryRootDraftEndpoints.ResolveLargePlaybackAsync(actor,item,file,db,mount,http.RequestAborted);
        return source!=null&&source.Value.Binding.LargeSource&&HlsBindingMatches(approval,source.Value.Binding,item,file)?source:null;
    }
    private static async Task<(ContentPlaybackBinding Binding,LibraryRootDraftEndpoints.LargePlaybackEvidence Evidence)?> FreshProtectedDeviceLargeAsync(
        HttpContext http,ProtectedJellyfinApprovalSnapshot approval,long item,long file)
    {
        var services=http.RequestServices;
        await using var verification=services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var db=verification.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var actor=await VerifyProtectedDeviceAsync(http,db,approval.Device);
        if(actor==null){services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().RevokeApproval(approval);return null;}
        return await ResolveProtectedDeviceLargeAsync(http,db,verification.ServiceProvider.GetRequiredService<MountService>(),actor,approval,item,file);
    }

    private static async Task<IResult> IssueProtectedDeviceHls(HttpContext http,string itemId)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||http.Request.Query.Count!=0||
            http.Request.Headers.ContainsKey(ProtectedHlsHeader)||http.Request.Headers.ContainsKey(ProtectedDirectHeader))return Results.BadRequest();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        var ct=http.RequestAborted;
        var devices=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var approval=devices.CaptureApproval(identity.Value.Proof);
            if(approval==null)return Results.NotFound();
            using var body=await ReadProtectedPairBody(http);
            if(body==null||!ExactFields(body.RootElement,"mediaSourceId")||
                !body.RootElement.TryGetProperty("mediaSourceId",out var field)||field.ValueKind!=System.Text.Json.JsonValueKind.String||
                !CanonicalClientId(field.GetString(),'d',out var file))return Results.BadRequest();
            var current=await CaptureProtectedClientAsync(db,mount,identity.Value.Actor,approval.Library.LibraryId,ct);
            if(current==null){devices.RevokeApproval(approval);return Results.NotFound();}
            if(!devices.VerifyApproval(approval,current.Value.Proof)||!current.Value.Scope.Items.Contains(item)||!current.Value.Scope.Files.Contains(file))
                return Results.NotFound();
            var small=current.Value.Scope.Transport.Any(x=>x.FileId==file&&x.HlsEligible);
            var large=current.Value.Scope.LargePlayback.Any(x=>x.FileId==file);
            if(!small&&!large)return Results.NotFound();
            if(!store.CanCreateTranscode(approval.Device.ActorId)||!await ContentPlaybackGrantEndpoints.TranscodeBudget.WaitAsync(0,ct))
                return Results.StatusCode(429);
            bool sourceSlot=false;
            try
            {
                if(!await ContentPlaybackGrantEndpoints.SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
                sourceSlot=true;
                if(!store.CanCreateTranscode(approval.Device.ActorId))return Results.StatusCode(429);
                var tool=await services.GetRequiredService<FfmpegTool>().ResolveAsync(
                    services.GetRequiredService<TranscodeOptionsProvider>().Current.FfmpegPath,ct);
                if(tool==null)return Results.StatusCode(503);
                var runner=services.GetRequiredService<FfmpegProcessRunner>();byte[]? generated;ContentPlaybackBinding binding;
                if(small)
                {
                    var initial=await ReadProtectedDirectAsync(http,db,mount,identity.Value.Actor,approval,item,file);
                    if(initial==null||!ContentPlaybackGrantEndpoints.TranscodeAllowed(initial.Value.Evidence,mount,true))return Results.NotFound();
                    generated=await LibraryRootDraftEndpoints.GenerateProtectedTranscodeAsync(initial.Value.Bytes,runner,tool.Executable,ct,hls:true);
                    if(generated==null)return Results.StatusCode(415);
                    var after=await ReadProtectedDirectAsync(http,db,mount,identity.Value.Actor,approval,item,file,initial.Value.Binding);
                    if(after==null||after.Value.Evidence!=initial.Value.Evidence||
                        !ContentPlaybackGrantEndpoints.TranscodeAllowed(after.Value.Evidence,mount,true))return Results.NotFound();
                    binding=after.Value.Binding;
                }
                else
                {
                    var initial=await ResolveProtectedDeviceLargeAsync(http,db,mount,identity.Value.Actor,approval,item,file);
                    if(initial==null)return Results.NotFound();
                    generated=await LibraryRootDraftEndpoints.GenerateLargePlaybackAsync(initial.Value.Evidence,mount,runner,tool.Executable,ct);
                    if(generated==null)return Results.StatusCode(415);
                    var after=await FreshProtectedDeviceLargeAsync(http,approval,item,file);
                    if(after==null||after.Value.Binding!=initial.Value.Binding||after.Value.Evidence!=initial.Value.Evidence)return Results.NotFound();
                    binding=after.Value.Binding;
                }
                if(!HlsBindingMatches(approval,binding,item,file)||!devices.IsApprovalCurrent(approval)||
                    await VerifyProtectedDeviceAsync(http,db,approval.Device)==null)return Results.NotFound();
                if(LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(generated,hls:true)==null)return Results.StatusCode(415);
                var token=store.CreateDeviceHls(binding,approval,generated);
                if(token==null)return Results.StatusCode(429);
                var grant=store.FindStream(token,ContentPlaybackGrantKind.DeviceHlsStream);
                if(grant==null)return Results.NotFound();
                var route=$"/jellyfin/Protected/Items/{Id('c',item)}/Files/{Id('d',file)}/Hls/index.m3u8";
                await Json(new{MediaSourceId=Id('d',file),ManifestUrl=route,HlsGrant=token,grant.ExpiresAt,SupportsHlsCompatibility=true}).ExecuteAsync(http);
                return Results.Empty;
            }
            finally
            {
                if(sourceSlot)ContentPlaybackGrantEndpoints.SourceBudget.Release();
                ContentPlaybackGrantEndpoints.TranscodeBudget.Release();
            }
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }

    private static async Task<IResult> StreamProtectedDeviceHls(HttpContext http,string itemId,string fileId,string part)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(!CanonicalClientId(itemId,'c',out var item)||!CanonicalClientId(fileId,'d',out var file)||
            http.Request.Query.Count!=0||http.Request.Headers.ContainsKey(ProtectedDirectHeader)||
            DeviceHlsToken(http.Request) is not { } token)return Results.NotFound();
        int segment=-1;
        if(part!="index.m3u8"&&part!="init.mp4"&&
            !(part is {Length:>=6 and <=9}&&part[0]=='s'&&part.EndsWith(".m4s",StringComparison.Ordinal)&&
              int.TryParse(part.AsSpan(1,part.Length-5),NumberStyles.None,CultureInfo.InvariantCulture,out segment)&&
              part=="s"+segment.ToString(CultureInfo.InvariantCulture)+".m4s"&&segment>=0&&segment<46))return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        var ct=http.RequestAborted;var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        var devices=services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
        try
        {
            var identity=await ProtectedDeviceAsync(http,db);
            if(identity==null)return Results.Unauthorized();
            var grant=store.FindStream(token,ContentPlaybackGrantKind.DeviceHlsStream);
            if(grant?.DeviceApproval is not { } approval||approval.Device!=identity.Value.Proof||
                !HlsBindingMatches(approval,grant.Binding,item,file)||!devices.IsApprovalCurrent(approval))return Results.NotFound();
            if(http.Request.Headers.ContainsKey("If-Range"))return Results.StatusCode(416);
            if(http.Request.Headers.ContainsKey("Range"))
            {
                var ranges=http.Request.Headers.Range;
                if(part=="index.m3u8"||ranges.Count!=1||
                    !Microsoft.Net.Http.Headers.RangeHeaderValue.TryParse(ranges[0],out var range)||
                    range==null||range.Ranges.Count!=1||!string.Equals(range.Unit.ToString(),"bytes",StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(416);
            }
            if(!await ContentPlaybackGrantEndpoints.SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
            try
            {
                bool current;
                if(grant.Binding.LargeSource)
                {
                    var initial=await ResolveProtectedDeviceLargeAsync(http,db,mount,identity.Value.Actor,approval,item,file);
                    var fresh=initial==null?null:await FreshProtectedDeviceLargeAsync(http,approval,item,file);
                    current=initial!=null&&fresh!=null&&initial.Value.Binding==grant.Binding&&fresh.Value.Binding==grant.Binding&&
                        initial.Value.Evidence==fresh.Value.Evidence;
                }
                else
                {
                    var source=await ReadProtectedDirectAsync(http,db,mount,identity.Value.Actor,approval,item,file,grant.Binding);
                    current=source!=null&&ContentPlaybackGrantEndpoints.TranscodeAllowed(source.Value.Evidence,mount,true);
                }
                if(!current){store.RevokeDeviceHls(token,identity.Value.Proof);return Results.NotFound();}
                var output=grant.Generated;
                if(output==null||Convert.ToHexString(SHA256.HashData(output.Bytes.Span))!=output.Digest||
                    LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(output.Bytes.Span,hls:true) is not { } info)
                {store.RevokeDeviceHls(token,identity.Value.Proof);return Results.NotFound();}
                byte[] payload;string mime="video/mp4";bool rangesAllowed=part!="index.m3u8";
                if(!rangesAllowed)
                {
                    var playlist=LibraryRootDraftEndpoints.BuildProtectedDeviceHlsPlaylist(info);
                    if(playlist==null){store.RevokeDeviceHls(token,identity.Value.Proof);return Results.NotFound();}
                    payload=Encoding.UTF8.GetBytes(playlist);mime="application/vnd.apple.mpegurl";
                }
                else if(part=="init.mp4")payload=output.Bytes[..info.InitLength].ToArray();
                else if(info.Segments is { } segments&&segment>=0&&segment<segments.Length)
                {
                    var p=segments[segment];payload=output.Bytes.Slice(p.Offset,p.Length).ToArray();
                }
                else return Results.NotFound();
                if(!store.IsCurrentStream(token,grant)||!devices.IsApprovalCurrent(approval)||
                    await VerifyProtectedDeviceAsync(http,db,approval.Device)==null)return Results.NotFound();
                await Results.File(payload,mime,enableRangeProcessing:rangesAllowed).ExecuteAsync(http);
                return Results.Empty;
            }
            finally{ContentPlaybackGrantEndpoints.SourceBudget.Release();}
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }
    private static async Task<IResult> RevokeProtectedDeviceHls(HttpContext http)
    {
        PrivateClientResponse(http);var services=http.RequestServices;
        if(!ProtectedClientEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0||DeviceHlsToken(http.Request) is not { } token)return Results.NotFound();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return Results.StatusCode(503);
        var identity=await ProtectedDeviceAsync(http,services.GetRequiredService<OpenListDbContext>());
        if(identity==null)return Results.Unauthorized();
        return services.GetRequiredService<ContentPlaybackGrantStore>().RevokeDeviceHls(token,identity.Value.Proof)?
            Results.NoContent():Results.NotFound();
    }
}
