using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Media.Domain.Abstractions;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Preparation only. Neither a preview nor a durable receipt authorizes a
// filesystem change. The ordinary operation-recovery worker never sees these.
internal sealed record AdditionalRootRenameRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private const string AdditionalRenameMarker="additional-rename-intent-v1";
    private const int AdditionalRenameMaxSiblings=4096;
    private static readonly MemoryCache AdditionalRenamePlans=new(new MemoryCacheOptions{SizeLimit=32});
    internal sealed record AdditionalRenameCommand(string Generation,long ExpectedRevision,long ExpectedFileRevision,string NewName);
    private sealed record AdditionalRenameProof(string Root,string Source,string Publication,string Meta,string Item,
        string OldPath,string NewPath,long Size,long Stamp,NativeSourceVersion Native);
    private sealed record AdditionalRenamePlan(long LibraryId,long DraftId,long ItemId,long FileId,AdditionalRenameCommand Command,
        AdditionalRenameProof Proof,ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    // The persisted intent is private audit evidence, not a token or permission.
    private sealed record AdditionalRenameIntent(string Marker,string PreviewFingerprint,long LibraryId,long DraftId,long ItemId,
        long FileId,long OwnerId,AdditionalRenameCommand Command,AdditionalRenameProof Proof,DateTimeOffset PreparedAt);
    private sealed record AdditionalRenameReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string RequestId,
        DateTimeOffset PreparedAt,string State="prepared",bool SourceFilesUnchanged=true,bool WriteGrant=false);

    private static void MapAdditionalRootRename(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename")
            .WithMetadata(new DisableCorsAttribute());
        group.MapGet("",(long id,long draftId,long itemId,long fileId,HttpContext http)=>AdditionalRenameStatusAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>AdditionalRenamePreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>AdditionalRenameConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/intents",(long id,long draftId,long itemId,long fileId,HttpContext http)=>AdditionalRenameHistoryListAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/intents/{requestId:guid}",(long id,long draftId,long itemId,long fileId,Guid requestId,HttpContext http)=>
            AdditionalRenameHistoryAsync(id,draftId,itemId,fileId,requestId,http));
    }

    private static bool AdditionalRenameEnabled(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled&&ContentPlaybackGrantEndpoints.Local(http);
    }

    internal static bool AdditionalRenameNameValid(string? name)
    {
        if(name==null||name.Length is <1 or >240||name!=name.Trim()||name.EndsWith('.')||
            name.Any(c=>char.IsControl(c)||c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')||
            name is "." or ".."||!MediaNaming.IsVideoFile(name))return false;
        var stem=name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")&&
            !(stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))&&
                "123456789¹²³".Contains(stem[3]));
    }

    private static AdditionalRenameCommand? NormalizeAdditionalRename(AdditionalRenameCommand? cmd)=>
        cmd!=null&&Guid.TryParseExact(cmd.Generation,"N",out _)&&cmd.ExpectedRevision is >=0 and <long.MaxValue&&
        cmd.ExpectedFileRevision is >=0 and <long.MaxValue&&AdditionalRenameNameValid(cmd.NewName)?cmd:null;

    private static bool AdditionalRenameTargetAbsent(string source,string destination,MountService mount,CancellationToken ct)
    {
        // Only an existing, trusted local parent is enumerated. This is a
        // point-in-time observation, not an atomic no-overwrite guarantee.
        var slash=source.LastIndexOf('/');
        if(slash<=0||destination.LastIndexOf('/')!=slash||source[..slash]!=destination[..slash])return false;
        var parent=source[..slash];
        if(!PilotLocal(mount,source)||!PilotLocal(mount,destination)||!MediaCleanupService.NoLocalLink(mount,parent,true)||
            mount.FindDriverForPath(source) is not IFileSystemLocalPath driver||
            !ReferenceEquals(driver,mount.FindDriverForPath(destination))||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(source),out var from)||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(destination),out var to)||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(parent),out var directory))return false;
        try
        {
            var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
            directory=Path.GetFullPath(directory);from=Path.GetFullPath(from);to=Path.GetFullPath(to);
            if(!string.Equals(Path.GetDirectoryName(from),directory,comparison)||
                !string.Equals(Path.GetDirectoryName(to),directory,comparison)||
                !string.Equals(Path.GetFileName(to),destination[(slash+1)..],StringComparison.Ordinal)||
                File.Exists(to)||Directory.Exists(to))return false;
            var count=0;var foundSource=false;
            foreach(var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if(++count>AdditionalRenameMaxSiblings)return false;
                var name=Path.GetFileName(entry);
                if(string.Equals(name,Path.GetFileName(to),StringComparison.OrdinalIgnoreCase))return false;
                if(string.Equals(name,Path.GetFileName(from),StringComparison.OrdinalIgnoreCase))
                {
                    if(foundSource||!string.Equals(name,Path.GetFileName(from),StringComparison.Ordinal))return false;
                    foundSource=true;
                }
            }
            return foundSource&&!File.Exists(to)&&!Directory.Exists(to)&&MediaCleanupService.NoLocalLink(mount,parent,true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException){return false;}
    }

    private static async Task<AdditionalRenameProof?> CaptureAdditionalRenameAsync(long id,long draftId,long itemId,long fileId,
        long owner,AdditionalRenameCommand command,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var snapshot=await CaptureAdditionalMetadataAsync(id,draftId,itemId,owner,command.Generation,db,mount,ct);
        if(snapshot==null||snapshot.Item.Revision!=command.ExpectedRevision||fileId<=0)return null;
        var file=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(f=>f.Id==fileId&&f.ItemId==itemId,ct);
        var valid=await ResolvePilot(id,draftId,command.Generation,owner,db,mount,ct);
        if(file==null||file.Revision!=command.ExpectedFileRevision||valid==null||
            valid.Value.Grant.CanonicalGeneration!=command.Generation||file.SourceRootDraftId!=draftId||
            file.SourceRootGeneration!=command.Generation||!MediaScanRootPlan.IsCanonicalPath(file.Path))return null;
        var old=file.Path;var slash=old.LastIndexOf('/');
        if(slash<=0||string.Equals(old[(slash+1)..],command.NewName,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(Path.GetExtension(old),Path.GetExtension(command.NewName),StringComparison.OrdinalIgnoreCase))return null;
        var target=old[..(slash+1)]+command.NewName;var root=valid.Value.Context.Draft.Path;
        if(!MediaScanRootPlan.IsCanonicalPath(target)||!MediaScanRootPlan.Contains(root,target)||
            old.Length<=root.Length+1||target.Length<=root.Length+1)return null;
        if(snapshot.Item.DirectoryPath==old)
        {
            if(await db.MediaFiles.IgnoreQueryFilters().CountAsync(f=>f.ItemId==itemId,ct)!=1)return null;
        }
        else if(!MediaScanRootPlan.Contains(snapshot.Item.DirectoryPath,target))return null;
        var oldRelative=old[(root.Length+1)..];var relative=target[(root.Length+1)..];
        if(!ValidPilotRelativePath(relative))return null;
        var entry=await db.MediaRootPilotFiles.AsNoTracking().SingleOrDefaultAsync(f=>f.DraftId==draftId&&f.RelativePath==oldRelative,ct);
        if(entry==null||entry.Size!=file.Size)return null;
        // Case-folded conflicts across canonical paths (including historical
        // rows) and this reserved root's private index supplement the physical scan.
        var pathKey=target.ToUpperInvariant();var relativeKey=relative.ToUpperInvariant();
        if(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Path.ToUpper()==pathKey,ct)||
            await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.DirectoryPath.ToUpper()==pathKey,ct)||
            await db.MediaRootPilotFiles.AsNoTracking().AnyAsync(f=>f.DraftId==draftId&&f.RelativePath.ToUpper()==relativeKey,ct)||
            !AdditionalRenameTargetAbsent(old,target,mount,ct))return null;
        var native=AdditionalMetadataNativeProof(old,entry.Size,entry.ModifiedUtcTicks,mount);
        if(native==null)return null;
        return new(snapshot.RootFingerprint,snapshot.SourceFingerprint,snapshot.PublicationFingerprint,snapshot.MetaFingerprint,
            snapshot.ItemFingerprint,old,target,entry.Size,entry.ModifiedUtcTicks,native);
    }

    private static async Task<IResult> AdditionalRenameStatusAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!AdditionalRenameEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0)return LifecycleFailure("invalid rename status",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var gen=await db.MediaRootPilots.AsNoTracking().Where(p=>p.LibraryId==id&&p.DraftId==draftId&&
                p.OwnerId==auth.Value.Actor.Id&&p.Enabled).Select(p=>p.Generation).SingleOrDefaultAsync(ct);
            if(gen==null)return LifecycleFailure("current source unavailable",409);
            var snapshot=await CaptureAdditionalMetadataAsync(id,draftId,itemId,auth.Value.Actor.Id,gen,db,services.GetRequiredService<MountService>(),ct);
            var file=snapshot==null?null:await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(f=>f.Id==fileId&&f.ItemId==itemId,ct);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return snapshot==null||file==null?LifecycleFailure("current source unavailable",409):
                LifecycleSuccess(new{itemId,fileId,generation=gen,revision=snapshot.Item.Revision,fileRevision=file.Revision,name=Path.GetFileName(file.Path),
                    preparedOnly=true,writeGrant=false,isExperimental=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("current source unavailable",409);}
    }

    private static async Task<IResult> AdditionalRenamePreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!AdditionalRenameEnabled(http))return Results.NotFound();
        var command=NormalizeAdditionalRename(await LifecycleInputAsync<AdditionalRenameCommand>(http,
            ["generation","expectedRevision","expectedFileRevision","newName"]));
        if(command==null)return LifecycleFailure("invalid rename command",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var proof=await CaptureAdditionalRenameAsync(id,draftId,itemId,fileId,auth.Value.Actor.Id,command,db,services.GetRequiredService<MountService>(),ct);
            if(proof==null)return LifecycleFailure("source or destination unavailable; preview again",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");
            var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new AdditionalRenamePlan(id,draftId,itemId,fileId,command,proof,auth.Value.Proof,clock.GetTimestamp(),expiry);
            AdditionalRenamePlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,itemId,fileId,before=proof.OldPath,after=proof.NewPath,
                preparedOnly=true,sourceFilesUnchanged=true,writeGrant=false,requiresFreshExecutionReview=true,isExperimental=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("current source unavailable",409);}
    }

    private static string RenameRequestKey(long id,long draftId,long itemId,long fileId,Guid request)=>
        $"additional-rename:{id}:{draftId}:{itemId}:{fileId}:{request:N}";
    private static AdditionalRenameIntent? ReadRenameIntent(MediaDecision row,long id,long draftId,long itemId,long fileId,long actor)
    {
        try
        {
            var intent=JsonSerializer.Deserialize<AdditionalRenameIntent>(row.Input);
            return intent!=null&&intent.Marker==AdditionalRenameMarker&&intent.OwnerId==actor&&intent.LibraryId==id&&
                intent.DraftId==draftId&&intent.ItemId==itemId&&intent.FileId==fileId?intent:null;
        }
        catch(JsonException){return null;}
    }

    private static AdditionalRenameReceipt? ReadRenameReceipt(MediaDecision row,AdditionalRenameIntent intent,Guid request)
    {
        try
        {
            var receipt=JsonSerializer.Deserialize<AdditionalRenameReceipt>(row.Result);
            return receipt!=null&&receipt.LibraryId==intent.LibraryId&&receipt.DraftId==intent.DraftId&&receipt.ItemId==intent.ItemId&&
                receipt.FileId==intent.FileId&&receipt.RequestId==request.ToString("N")&&receipt.State=="prepared"&&
                receipt.SourceFilesUnchanged&&!receipt.WriteGrant&&receipt.PreparedAt==intent.PreparedAt?receipt:null;
        }
        catch(JsonException){return null;}
    }

    private static async Task<IResult> AdditionalRenameHistoryListAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!AdditionalRenameEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0||id<=0||draftId<=0||itemId<=0||fileId<=0)return LifecycleFailure("invalid history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var prefix=$"additional-rename:{id}:{draftId}:{itemId}:{fileId}:";
        try
        {
            var entries=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.UserId==actor&&r.RequestId.StartsWith(prefix))
                .OrderByDescending(r=>r.Id).Take(51).ToArrayAsync(ct);
            var receipts=new List<AdditionalRenameReceipt>();
            foreach(var row in entries.Take(50))
            {
                if(!Guid.TryParseExact(row.RequestId[prefix.Length..],"N",out var request))continue;
                var intent=ReadRenameIntent(row,id,draftId,itemId,fileId,actor);
                var receipt=intent==null?null:ReadRenameReceipt(row,intent,request);
                if(receipt!=null)receipts.Add(receipt);
            }
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return LifecycleSuccess(new{receipts,truncated=entries.Length>50,historicalOnly=true,requiresFreshExecutionReview=true});
        }
        catch(Exception ex) when(ex is DbException or InvalidOperationException)
        {return LifecycleFailure("history unavailable",409);}
    }

    private static async Task<IResult> AdditionalRenameHistoryAsync(long id,long draftId,long itemId,long fileId,Guid request,HttpContext http)
    {
        if(!AdditionalRenameEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0||request==Guid.Empty)return LifecycleFailure("invalid history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var key=RenameRequestKey(id,draftId,itemId,fileId,request);
        var row=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key,ct);
        var intent=row==null?null:ReadRenameIntent(row,id,draftId,itemId,fileId,actor);
        var receipt=intent==null?null:ReadRenameReceipt(row!,intent,request);
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        // Historical, minimized receipt only, even after a root refresh or
        // restored backup. It exposes no source/destination or live access.
        return receipt==null?Results.NotFound():LifecycleSuccess(new{receipt,historicalOnly=true,requiresFreshExecutionReview=true});
    }

    private static async Task<IResult> AdditionalRenameConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!AdditionalRenameEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParse(input.RequestId,out var request)||request==Guid.Empty)
            return LifecycleFailure("invalid rename confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryWrite(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var key=RenameRequestKey(id,draftId,itemId,fileId,request);var previewFingerprint=Digest(input.PreviewId);
            var existing=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key,ct);
            if(existing!=null)
            {
                var prior=ReadRenameIntent(existing,id,draftId,itemId,fileId,actor);
                var receipt=prior==null||prior.PreviewFingerprint!=previewFingerprint?null:ReadRenameReceipt(existing,prior,request);
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return receipt==null?LifecycleFailure("request conflict",409):
                    LifecycleSuccess(new{receipt,replayed=true,historicalOnly=true,requiresFreshExecutionReview=true});
            }
            if(!AdditionalRenamePlans.TryGetValue<AdditionalRenamePlan>(input.PreviewId,out var plan)||plan==null||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.Auth!=auth.Value.Proof||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("rename preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var mount=services.GetRequiredService<MountService>();
            var proof=await CaptureAdditionalRenameAsync(id,draftId,itemId,fileId,actor,plan.Command,db,mount,ct);
            // Serialization compares the native value fields, including the
            // volume/file identity, without depending on array equality.
            if(proof==null||Digest(JsonSerializer.Serialize(proof))!=Digest(JsonSerializer.Serialize(plan.Proof)))
                return LifecycleFailure("source or destination changed; preview again",409);
            var prepared=clock.GetUtcNow();var result=new AdditionalRenameReceipt(id,draftId,itemId,fileId,request.ToString("N"),prepared);
            var intent=new AdditionalRenameIntent(AdditionalRenameMarker,previewFingerprint,id,draftId,itemId,fileId,actor,plan.Command,proof,prepared);
            db.Add(new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(intent),Result=JsonSerializer.Serialize(result),CreatedAt=prepared});
            await db.SaveChangesAsync(ct);
            var verified=await CaptureAdditionalRenameAsync(id,draftId,itemId,fileId,actor,plan.Command,db,mount,ct);
            if(verified==null||Digest(JsonSerializer.Serialize(verified))!=Digest(JsonSerializer.Serialize(proof)))
                return LifecycleFailure("source or destination changed; preview again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);
            AdditionalRenamePlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt=result,replayed=false,preparedOnly=true,requiresFreshExecutionReview=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("source or destination changed; preview again",409);}
    }
}
