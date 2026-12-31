using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private const int RepublishMaxHistory=64;
    private const string RepublishMarker="publication-republish-v1:";
    private static readonly MemoryCache RepublishPlans=new(new MemoryCacheOptions{SizeLimit=32});
    internal sealed record RepublishCommand(string PublicationId,long ExpectedRevision,long ExpectedEpoch,string ProjectionId,
        long ExpectedDraftRevision,bool IncludeTransport,bool IncludeLargePlayback);
    private sealed record RepublishPlan(PublicationLifecycleExpectation Expected,string HeaderFingerprint,RepublishCommand Command,
        string NewId,DateTimeOffset CreatedAt,string NewArchiveDigest,string CandidateFingerprint,string MetaFingerprint,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record RepublishReceipt(long LibraryId,string PreviousPublicationId,string PublicationId,long Revision,long Epoch,
        long DraftRevision,bool Active,bool Revoked);

    private static bool RepublishAllowed(LifecycleSnapshot snapshot,RepublishCommand command)=>
        snapshot.Expectation.PublicationId==command.PublicationId&&snapshot.Expectation.Revision==command.ExpectedRevision&&
        snapshot.Expectation.Epoch==command.ExpectedEpoch&&snapshot.Expectation.Revision<RepublishMaxHistory&&
        snapshot.Expectation.Epoch<long.MaxValue;

    // Historical versions are never overwritten, reused, or inferred after an
    // incomplete migration. The current archive must match every serving row.
    private static async Task<bool> RepublishHistoryCurrentAsync(OpenListDbContext db,LifecycleSnapshot snapshot,CancellationToken ct)
    {
        var id=snapshot.Header.LibraryId;var owner=snapshot.Header.OwnerId;
        var history=await db.MediaContentPublicationHistories.AsNoTracking().Where(h=>h.LibraryId==id)
            .OrderBy(h=>h.Revision).Take(RepublishMaxHistory+1).Select(h=>new{h.Revision,h.OwnerId,h.PublicationId,h.ArchiveDigest}).ToArrayAsync(ct);
        if(history.Length!=snapshot.Header.Revision||history.Length>=RepublishMaxHistory||
            history.Where((h,i)=>h.Revision!=i+1||h.OwnerId!=owner||!Guid.TryParseExact(h.PublicationId,"N",out _)||
                h.ArchiveDigest.Length!=64||!h.ArchiveDigest.All(Uri.IsHexDigit)).Any()||
            history[^1].PublicationId!=snapshot.Header.PublicationId)return false;
        return await VerifyArchivedPublicationAsync(db,snapshot.Header,snapshot.State,ct);
    }

    private static async Task<IResult> RepublishPreviewAsync(long id,HttpContext http)
    {
        if(!LifecycleEnabled(http))return Results.NotFound();
        var command=await LifecycleInputAsync<RepublishCommand>(http,
            ["publicationId","expectedRevision","expectedEpoch","projectionId","expectedDraftRevision","includeTransport","includeLargePlayback"]);
        if(command==null||!Guid.TryParseExact(command.PublicationId,"N",out _)||!Guid.TryParseExact(command.ProjectionId,"N",out _)||
            command.ExpectedRevision<=0||command.ExpectedEpoch<=0||command.ExpectedDraftRevision<=0)
            return LifecycleFailure("invalid republication command",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("publication unavailable",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var snapshot=await LoadLifecycleAsync(db,id,auth.Value.Actor.Id,ct);
            if(snapshot==null)return LifecycleFailure("publication unavailable",404);
            if(!RepublishAllowed(snapshot,command)||!await RepublishHistoryCurrentAsync(db,snapshot,ct))
                return LifecycleFailure("publication history changed or limit reached",409);
            var clock=services.GetRequiredService<TimeProvider>();var newId=Guid.NewGuid().ToString("N");var created=clock.GetUtcNow();
            var mount=services.GetRequiredService<MountService>();
            var pack=await BuildPublicationPackAsync(auth.Value.Actor.Id,id,command.ProjectionId,command.ExpectedDraftRevision,
                newId,snapshot.Header.Revision+1,created,db,mount,ct,command.IncludeTransport,command.IncludeLargePlayback);
            if(pack==null||!await VerifyPublicationPackAsync(pack,db,mount,ct))return LifecycleFailure("candidate changed; preview again",409);
            var current=await LoadLifecycleAsync(db,id,auth.Value.Actor.Id,ct);
            if(current==null||current.Expectation!=snapshot.Expectation||current.HeaderFingerprint!=snapshot.HeaderFingerprint||
                !await RepublishHistoryCurrentAsync(db,current,ct))return LifecycleFailure("publication changed; preview again",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var token=Guid.NewGuid().ToString("N");var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new RepublishPlan(snapshot.Expectation,snapshot.HeaderFingerprint,command,newId,created,pack.History.ArchiveDigest,
                pack.Build.Fingerprint,pack.MetaFingerprint,auth.Value.Proof,clock.GetTimestamp(),expires);
            RepublishPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expires,before=DescribeLifecycle(snapshot,"republish"),
                nextPublicationId=newId,nextRevision=pack.Header.Revision,nextEpoch=snapshot.State.Epoch+1,activeAfter=false,revokedAfter=false,
                draftRevision=pack.Header.DraftRevision,items=pack.Header.ItemCount,files=pack.Header.FileCount,
                transportEvidence=pack.Transport!=null,largePlaybackEvidence=pack.Large!=null,oldAccessEnds=true,isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("candidate unavailable",409);}
        catch(IOException){return LifecycleFailure("source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("source unavailable",409);}
        catch(DbException){return LifecycleFailure("publication unavailable",409);}
        catch(InvalidOperationException){return LifecycleFailure("publication unavailable",409);}
    }

    private static async Task<IResult> RepublishConfirmAsync(long id,HttpContext http)
    {
        if(!LifecycleEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParse(input.RequestId,out var request))
            return LifecycleFailure("invalid republication confirmation",400);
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
            var key="publication-republish:"+id+":"+request.ToString("N");
            var marker=RepublishMarker+Digest(JsonSerializer.Serialize(new{id,input.PreviewId}));
            var previous=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key,ct);
            if(previous!=null)
            {
                var historic=previous.Input==marker?JsonSerializer.Deserialize<RepublishReceipt>(previous.Result):null;
                return historic!=null&&historic.LibraryId==id?LifecycleSuccess(new{receipt=historic,replayed=true,isExperimental=true}):
                    LifecycleFailure("request conflict",409);
            }
            if(!RepublishPlans.TryGetValue<RepublishPlan>(input.PreviewId,out var plan)||plan==null||
                plan.Expected.LibraryId!=id||plan.Expected.OwnerId!=actor||plan.Auth!=auth.Value.Proof||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("republication preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var snapshot=await LoadLifecycleAsync(db,id,actor,ct);
            if(snapshot==null||snapshot.Expectation!=plan.Expected||snapshot.HeaderFingerprint!=plan.HeaderFingerprint||
                !RepublishAllowed(snapshot,plan.Command)||!await RepublishHistoryCurrentAsync(db,snapshot,ct))
                return LifecycleFailure("publication changed; preview again",409);
            var mount=services.GetRequiredService<MountService>();
            var pack=await BuildPublicationPackAsync(actor,id,plan.Command.ProjectionId,plan.Command.ExpectedDraftRevision,
                plan.NewId,snapshot.Header.Revision+1,plan.CreatedAt,db,mount,ct,plan.Command.IncludeTransport,plan.Command.IncludeLargePlayback);
            if(pack==null||pack.History.ArchiveDigest!=plan.NewArchiveDigest||pack.Build.Fingerprint!=plan.CandidateFingerprint||
                pack.MetaFingerprint!=plan.MetaFingerprint)
                return LifecycleFailure("candidate source changed; preview again",409);
            var header=await db.MediaContentPublications.SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            var state=await db.MediaContentPublicationStates.SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            if(header==null||header.PublicationId!=snapshot.Header.PublicationId||state==null||
                state.PublicationId!=snapshot.State.PublicationId||state.Epoch!=snapshot.State.Epoch)
                return LifecycleFailure("publication changed; preview again",409);
            // Only current serving evidence is replaceable. History never enters
            // these deletes, and source files are never touched. All writes and
            // the receipt belong to the same serializable transaction.
            if(await db.MediaContentPublishedRows.Where(r=>r.LibraryId==id).ExecuteDeleteAsync(ct)!=snapshot.Header.ItemCount+snapshot.Header.FileCount)
                return LifecycleFailure("publication rows changed",409);
            await db.MediaContentArtworkManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            await db.MediaContentSidecarManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            await db.MediaContentPersonArtworkManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            await db.MediaContentSpriteManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            await db.MediaContentTransportManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            await db.MediaContentLargePlaybackManifests.Where(m=>m.LibraryId==id).ExecuteDeleteAsync(ct);
            db.Entry(header).CurrentValues.SetValues(pack.Header);
            AddPublicationEvidence(db,pack);
            state.PublicationId=pack.Header.PublicationId;state.Revision=pack.Header.Revision;state.Epoch++;
            state.Active=false;state.Revoked=false;state.ArchiveDigest=pack.History.ArchiveDigest;
            state.UpdatedBy=actor;state.UpdatedAt=clock.GetUtcNow();
            var result=new RepublishReceipt(id,snapshot.Header.PublicationId,state.PublicationId,state.Revision,state.Epoch,
                pack.Header.DraftRevision,false,false);
            db.Add(new MediaDecision{UserId=actor,RequestId=key,Input=marker,Result=JsonSerializer.Serialize(result)});
            await db.SaveChangesAsync(ct);
            var verified=await LoadLifecycleAsync(db,id,actor,ct);
            if(verified==null||verified.State.PublicationId!=result.PublicationId||verified.State.Revision!=result.Revision||
                verified.State.Epoch!=result.Epoch||verified.State.Active||verified.State.Revoked||
                !await VerifyPublicationPackAsync(pack,db,mount,ct)||
                await CaptureLifecycleActivationSourceAsync(db,mount,verified.Header,verified.State,ct)==null||
                await PublicationMetaFingerprintAsync(db,ct)!=plan.MetaFingerprint||
                await db.MediaContentPublicationHistories.CountAsync(h=>h.LibraryId==id,ct)!=result.Revision)
                return LifecycleFailure("new publication changed; preview again",409);
            var old=await db.MediaContentPublicationHistories.AsNoTracking().SingleOrDefaultAsync(h=>h.LibraryId==id&&
                h.Revision==snapshot.Header.Revision,ct);
            if(old==null||old.PublicationId!=snapshot.Header.PublicationId||old.ArchiveDigest!=snapshot.State.ArchiveDigest||
                Digest(old.ArchiveJson)!=old.ArchiveDigest)return LifecycleFailure("old publication history changed",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);
            services.GetRequiredService<ContentPlaybackGrantStore>().RevokeLibrary(id);
            services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().RevokeLibrary(id);
            RepublishPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt=result,replayed=false,isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("candidate unavailable",409);}
        catch(IOException){return LifecycleFailure("source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("source unavailable",409);}
        catch(DbUpdateException){return LifecycleFailure("publication changed; preview again",409);}
        catch(DbException){return LifecycleFailure("publication changed; preview again",409);}
        catch(InvalidOperationException){return LifecycleFailure("publication changed; preview again",409);}
    }
}
