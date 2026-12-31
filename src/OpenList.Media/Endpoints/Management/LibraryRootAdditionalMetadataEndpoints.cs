using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// This experiment grants one explicit database-only operation, not general
// ownership of a reserved root or permission to write any source bytes.
internal sealed record AdditionalRootMetadataRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private const int AdditionalMetadataMaxFiles=64;
    private static readonly MemoryCache AdditionalMetadataPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private const string AdditionalMetadataMarker="additional-metadata-v1:";
    internal sealed record AdditionalMetadataCommand(string Generation,long ExpectedRevision,string? Title,string? Overview);
    private sealed record AdditionalMetadataFileProof(long FileId,long Revision,string Path,long Size,long Stamp,NativeSourceVersion Version);
    private sealed record AdditionalMetadataSnapshot(MediaItem Item,string RootFingerprint,string SourceFingerprint,string PublicationFingerprint,
        string MetaFingerprint,string ItemFingerprint);
    private sealed record AdditionalMetadataPlan(long LibraryId,long DraftId,long ItemId,AdditionalMetadataCommand Command,
        string RootFingerprint,string SourceFingerprint,string PublicationFingerprint,string MetaFingerprint,string ItemFingerprint,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record AdditionalMetadataReceipt(long LibraryId,long DraftId,long ItemId,long Revision,string Generation,bool MetadataOnly);

    private static void MapAdditionalRootMetadata(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/metadata")
            .WithMetadata(new DisableCorsAttribute());
        group.MapGet("",(long id,long draftId,long itemId,HttpContext http)=>AdditionalMetadataStatusAsync(id,draftId,itemId,http));
        group.MapPost("/preview",(long id,long draftId,long itemId,HttpContext http)=>AdditionalMetadataPreviewAsync(id,draftId,itemId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,HttpContext http)=>AdditionalMetadataConfirmAsync(id,draftId,itemId,http));
    }

    private static bool AdditionalMetadataEnabled(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootMetadataRuntime>().IsolatedEnabled&&ContentPlaybackGrantEndpoints.Local(http);
    }

    internal static AdditionalMetadataCommand? NormalizeAdditionalMetadata(AdditionalMetadataCommand? command)
    {
        if(command==null||!Guid.TryParseExact(command.Generation,"N",out _)||command.ExpectedRevision<0||
            command.ExpectedRevision==long.MaxValue||command.Title==null&&command.Overview==null)return null;
        var title=command.Title?.Trim();var overview=command.Overview?.Trim();
        if(title!=null&&(title.Length is <1 or >256||title.Any(char.IsControl))||
            overview!=null&&(overview.Length>2000||overview.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t'))))
            return null;
        return command with{Title=title,Overview=overview};
    }

    // Stored protection markers cannot be silently bypassed even with the
    // separate publication runtime disabled. Only a genuinely revoked
    // publication can permit new deliberate metadata work.
    private static async Task<string?> AdditionalMetadataPublicationAsync(OpenListDbContext db,long id,long owner,CancellationToken ct)
    {
        var protectedLibrary=await db.MediaContentPublications.AsNoTracking().AnyAsync(p=>p.LibraryId==id,ct)||
            await db.MediaContentPublicationStates.AsNoTracking().AnyAsync(p=>p.LibraryId==id,ct)||
            await db.MediaContentPublicationHistories.AsNoTracking().AnyAsync(p=>p.LibraryId==id,ct);
        if(!protectedLibrary)return "unpublished";
        var snapshot=await LoadLifecycleAsync(db,id,owner,ct);
        return snapshot!=null&&snapshot.State.Revoked&&!snapshot.State.Active&&
            await VerifyArchivedPublicationAsync(db,snapshot.Header,snapshot.State,ct)?
            Digest(JsonSerializer.Serialize(new{snapshot.Expectation,snapshot.HeaderFingerprint})):null;
    }

    private static NativeSourceVersion? AdditionalMetadataNativeProof(string path,long size,long stamp,MountService mount)
    {
        if(!PilotLocal(mount,path)||!MediaCleanupService.NoLocalLink(mount,path,false)||
            mount.FindDriverForPath(path) is not IFileSystemLocalPath driver||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(path),out var physical))return null;
        try
        {
            var info=new FileInfo(physical);
            if(!info.Exists||info.Length!=size||info.LastWriteTimeUtc.Ticks!=stamp)return null;
            using var handle=File.OpenHandle(physical,FileMode.Open,FileAccess.Read,FileShare.Read);
            var native=NativeSourceVersionReader.Capture(handle);
            info.Refresh();
            return native!=null&&native.Size==size&&info.Exists&&info.Length==size&&info.LastWriteTimeUtc.Ticks==stamp&&
                BoundedNativeSourceHash.CurrentMatches(physical,native)&&MediaCleanupService.NoLocalLink(mount,path,false)?native:null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException){return null;}
    }

    private static async Task<AdditionalMetadataSnapshot?> CaptureAdditionalMetadataAsync(long id,long draftId,long itemId,
        long owner,string generation,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(id<=0||draftId<=0||itemId<=0)return null;
        var valid=await ResolvePilot(id,draftId,generation,owner,db,mount,ct);
        if(valid==null||valid.Value.Grant.CanonicalGeneration!=generation)return null;
        var (grant,context)=valid.Value;var root=context.Draft.Path;
        var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i=>i.Id==itemId&&i.LibraryId==id,ct);
        if(item==null||item.Folded||item.Revision<0||item.SourceRootDraftId!=draftId||item.SourceRootGeneration!=generation||
            item.SourceRootIdentity!=grant.ReservationIdentity||item.SourceRootVersion!=grant.ReservationVersion||
            !MediaScanRootPlan.IsCanonicalPath(item.DirectoryPath)||!MediaScanRootPlan.Contains(root,item.DirectoryPath))return null;
        var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>f.ItemId==itemId).OrderBy(f=>f.Id)
            .Take(AdditionalMetadataMaxFiles+1).ToArrayAsync(ct);
        if(files.Length is <1 or >AdditionalMetadataMaxFiles||
            files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Length||
            files.Any(f=>f.SourceRootDraftId!=draftId||f.SourceRootIdentity!=grant.ReservationIdentity||
                f.SourceRootVersion!=grant.ReservationVersion||f.SourceRootGeneration!=generation||f.Revision<0||
                f.Availability!=MediaAvailability.Available||f.Size<=0||!MediaScanRootPlan.IsCanonicalPath(f.Path)||
                !MediaScanRootPlan.Contains(root,f.Path)||!MediaScanRootPlan.Contains(item.DirectoryPath,f.Path)||
                f.Path.Length<=root.Length+1||!MediaNaming.IsVideoFile(Path.GetFileName(f.Path))))return null;
        var fileIds=files.Select(f=>f.Id).ToArray();
        if(await db.MediaSuppressions.AsNoTracking().AnyAsync(s=>fileIds.Contains(s.FileId),ct))return null;
        var relatives=files.Select(f=>f.Path[(root.Length+1)..]).ToArray();
        var entries=await db.MediaRootPilotFiles.AsNoTracking().Where(f=>f.DraftId==draftId&&relatives.Contains(f.RelativePath))
            .Take(AdditionalMetadataMaxFiles+1).ToArrayAsync(ct);
        if(entries.Length!=files.Length||entries.Any(e=>e.Ordinal<=0||e.Ordinal>grant.FileCount||!ValidPilotRelativePath(e.RelativePath))||
            entries.Select(e=>e.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Length)return null;
        var byPath=entries.ToDictionary(e=>e.RelativePath,StringComparer.Ordinal);
        var proof=new List<AdditionalMetadataFileProof>(files.Length);
        foreach(var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if(!byPath.TryGetValue(f.Path[(root.Length+1)..],out var entry)||entry.Size!=f.Size||
                entry.ModifiedUtcTicks<DateTime.MinValue.Ticks||entry.ModifiedUtcTicks>DateTime.MaxValue.Ticks)return null;
            var native=AdditionalMetadataNativeProof(f.Path,entry.Size,entry.ModifiedUtcTicks,mount);
            if(native==null)return null;
            proof.Add(new(f.Id,f.Revision,f.Path,entry.Size,entry.ModifiedUtcTicks,native));
        }
        if(proof.Select(f=>(f.Version.Platform,f.Version.Volume,f.Version.FileId)).Distinct().Count()!=proof.Count)return null;
        var publication=await AdditionalMetadataPublicationAsync(db,id,owner,ct);
        var metas=await PublicationMetaFingerprintAsync(db,ct);
        var current=await ResolvePilot(id,draftId,generation,owner,db,mount,ct);
        if(publication==null||metas==null||current==null||current.Value.Grant.CanonicalGeneration!=generation||
            PilotContract(current.Value.Context)!=PilotContract(context)||current.Value.Context.Scope!=context.Scope||
            Digest(JsonSerializer.Serialize(current.Value.Grant))!=Digest(JsonSerializer.Serialize(grant))||
            Digest(JsonSerializer.Serialize(current.Value.Context.State))!=Digest(JsonSerializer.Serialize(context.State)))return null;
        var rootFingerprint=Digest(JsonSerializer.Serialize(new{context.State,context.Scope,contract=PilotContract(context),
            grant.LibraryId,grant.DraftId,grant.OwnerId,grant.Generation,grant.CanonicalGeneration,grant.ReservationIdentity,
            grant.ReservationVersion,grant.ConfigurationDigest,grant.RuntimeDigest,grant.FileCount,grant.Bytes}));
        var itemFingerprint=Digest(JsonSerializer.Serialize(new{item.Id,item.LibraryId,item.Revision,item.DirectoryPath,item.Title,item.Overview,
            item.FieldOwnersJson,item.Provenance,item.UpdatedAt,item.Folded,item.SourceRootDraftId,item.SourceRootIdentity,
            item.SourceRootVersion,item.SourceRootGeneration}));
        return new(item,rootFingerprint,Digest(JsonSerializer.Serialize(proof)),publication,metas,itemFingerprint);
    }

    private static bool AdditionalMetadataSame(AdditionalMetadataSnapshot snapshot,AdditionalMetadataPlan plan,bool before)=>
        snapshot.RootFingerprint==plan.RootFingerprint&&snapshot.SourceFingerprint==plan.SourceFingerprint&&
        snapshot.PublicationFingerprint==plan.PublicationFingerprint&&snapshot.MetaFingerprint==plan.MetaFingerprint&&
        (!before||snapshot.ItemFingerprint==plan.ItemFingerprint&&snapshot.Item.Revision==plan.Command.ExpectedRevision);

    private static async Task<IResult> AdditionalMetadataStatusAsync(long id,long draftId,long itemId,HttpContext http)
    {
        if(!AdditionalMetadataEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0)return LifecycleFailure("invalid metadata request",400);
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
            var generation=await db.MediaRootPilots.AsNoTracking().Where(p=>p.LibraryId==id&&p.DraftId==draftId&&
                p.OwnerId==auth.Value.Actor.Id&&p.Enabled).Select(p=>p.Generation).SingleOrDefaultAsync(ct);
            if(generation==null)return LifecycleFailure("current canonical source unavailable",409);
            var snapshot=await CaptureAdditionalMetadataAsync(id,draftId,itemId,auth.Value.Actor.Id,generation,
                db,services.GetRequiredService<MountService>(),ct);
            if(snapshot==null)return LifecycleFailure("current canonical source unavailable or changed",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return LifecycleSuccess(new{itemId,generation,revision=snapshot.Item.Revision,snapshot.Item.Title,snapshot.Item.Overview,
                metadataOnly=true,requiresRepublish=snapshot.PublicationFingerprint!="unpublished",isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("canonical source unavailable",409);}
        catch(IOException){return LifecycleFailure("canonical source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("canonical source unavailable",409);}
        catch(DbException){return LifecycleFailure("canonical source unavailable",409);}
        catch(InvalidOperationException){return LifecycleFailure("canonical source unavailable",409);}
    }


    private static async Task<IResult> AdditionalMetadataPreviewAsync(long id,long draftId,long itemId,HttpContext http)
    {
        if(!AdditionalMetadataEnabled(http))return Results.NotFound();
        var command=NormalizeAdditionalMetadata(await LifecycleInputAsync<AdditionalMetadataCommand>(http,
            ["generation","expectedRevision","title","overview"]));
        if(command==null)return LifecycleFailure("invalid metadata command",400);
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
            var snapshot=await CaptureAdditionalMetadataAsync(id,draftId,itemId,auth.Value.Actor.Id,command.Generation,
                db,services.GetRequiredService<MountService>(),ct);
            if(snapshot==null||snapshot.Item.Revision!=command.ExpectedRevision)return LifecycleFailure("current canonical source unavailable or changed",409);
            var item=snapshot.Item;
            if((command.Title==null||command.Title==item.Title)&&(command.Overview==null||command.Overview==item.Overview))
                return LifecycleFailure("no metadata change",400);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");
            var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new AdditionalMetadataPlan(id,draftId,itemId,command,snapshot.RootFingerprint,snapshot.SourceFingerprint,
                snapshot.PublicationFingerprint,snapshot.MetaFingerprint,snapshot.ItemFingerprint,auth.Value.Proof,clock.GetTimestamp(),expires);
            AdditionalMetadataPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expires,itemId,revision=item.Revision,nextRevision=item.Revision+1,
                before=new{item.Title,item.Overview},after=new{Title=command.Title??item.Title,Overview=command.Overview??item.Overview},
                metadataOnly=true,requiresRepublish=snapshot.PublicationFingerprint!="unpublished",isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("canonical source unavailable",409);}
        catch(IOException){return LifecycleFailure("canonical source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("canonical source unavailable",409);}
        catch(DbException){return LifecycleFailure("canonical source unavailable",409);}
        catch(InvalidOperationException){return LifecycleFailure("canonical source unavailable",409);}
    }

    private static async Task<IResult> AdditionalMetadataConfirmAsync(long id,long draftId,long itemId,HttpContext http)
    {
        if(!AdditionalMetadataEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParse(input.RequestId,out var request))
            return LifecycleFailure("invalid metadata confirmation",400);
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
            var key=$"additional-metadata:{id}:{draftId}:{itemId}:{request:N}";
            var marker=AdditionalMetadataMarker+Digest(JsonSerializer.Serialize(new{id,draftId,itemId,input.PreviewId}));
            var existing=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key,ct);
            if(existing!=null)
            {
                var prior=existing.Input==marker?JsonSerializer.Deserialize<AdditionalMetadataReceipt>(existing.Result):null;
                return prior!=null&&prior.LibraryId==id&&prior.DraftId==draftId&&prior.ItemId==itemId?
                    LifecycleSuccess(new{receipt=prior,replayed=true,isExperimental=true}):LifecycleFailure("request conflict",409);
            }
            if(!AdditionalMetadataPlans.TryGetValue<AdditionalMetadataPlan>(input.PreviewId,out var plan)||plan==null||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.Auth!=auth.Value.Proof||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("metadata preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var mount=services.GetRequiredService<MountService>();
            var snapshot=await CaptureAdditionalMetadataAsync(id,draftId,itemId,actor,plan.Command.Generation,db,mount,ct);
            if(snapshot==null||!AdditionalMetadataSame(snapshot,plan,true))return LifecycleFailure("source changed; preview again",409);
            var item=await db.MediaItems.IgnoreQueryFilters().SingleOrDefaultAsync(i=>i.Id==itemId&&i.LibraryId==id,ct);
            if(item==null||item.Revision!=plan.Command.ExpectedRevision)return LifecycleFailure("item changed; preview again",409);
            var owners=new Dictionary<string,string>(MediaFieldOwners.Parse(item.FieldOwnersJson),StringComparer.Ordinal);
            var now=clock.GetUtcNow();
            if(plan.Command.Title!=null)
            {
                item.Title=plan.Command.Title;owners["title"]=MediaFieldOwners.Manual;
                db.Add(new MediaMaintenanceEvidence{ItemId=item.Id,Kind="manual_review",FieldKey="title",RecordedAt=now});
            }
            if(plan.Command.Overview!=null)
            {
                item.Overview=plan.Command.Overview;owners["overview"]=MediaFieldOwners.Manual;
                db.Add(new MediaMaintenanceEvidence{ItemId=item.Id,Kind=item.Overview.Length==0?"manual_clear":"manual_review",
                    FieldKey="overview",RecordedAt=now});
            }
            item.FieldOwnersJson=MediaFieldOwners.Serialize(owners);item.Provenance=MediaProvenance.Manual;
            item.Revision++;item.UpdatedAt=now;
            var result=new AdditionalMetadataReceipt(id,draftId,itemId,item.Revision,plan.Command.Generation,true);
            db.Add(new MediaDecision{UserId=actor,RequestId=key,Input=marker,Result=JsonSerializer.Serialize(result)});
            await db.SaveChangesAsync(ct);
            var verified=await CaptureAdditionalMetadataAsync(id,draftId,itemId,actor,plan.Command.Generation,db,mount,ct);
            if(verified==null||!AdditionalMetadataSame(verified,plan,false)||verified.Item.Revision!=result.Revision||
                verified.Item.Title!=item.Title||verified.Item.Overview!=item.Overview||
                verified.Item.FieldOwnersJson!=item.FieldOwnersJson||verified.Item.Provenance!=MediaProvenance.Manual)
                return LifecycleFailure("source or metadata changed; preview again",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);
            AdditionalMetadataPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt=result,replayed=false,isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("canonical source unavailable",409);}
        catch(IOException){return LifecycleFailure("canonical source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("canonical source unavailable",409);}
        catch(DbUpdateException){return LifecycleFailure("metadata changed; preview again",409);}
        catch(DbException){return LifecycleFailure("metadata changed; preview again",409);}
        catch(InvalidOperationException){return LifecycleFailure("metadata changed; preview again",409);}
    }
}
