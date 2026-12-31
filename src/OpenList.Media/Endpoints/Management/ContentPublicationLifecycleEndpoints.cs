using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache PublicationLifecyclePlans=new(new MemoryCacheOptions{SizeLimit=64});
    private static readonly TimeSpan PublicationLifecycleLifetime=TimeSpan.FromMinutes(5);
    private const string PublicationLifecycleMarker="publication-lifecycle-v1:";
    internal sealed record PublicationLifecycleCommand(string PublicationId,long ExpectedRevision,long ExpectedEpoch,string Action);
    private sealed record LifecycleSnapshot(MediaContentPublication Header,MediaContentPublicationState State,
        PublicationLifecycleExpectation Expectation,string HeaderFingerprint);
    private sealed record LifecyclePlan(PublicationLifecycleExpectation Expected,string HeaderFingerprint,string Action,string? SourceFingerprint,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record LifecycleReceipt(long LibraryId,string PublicationId,long Revision,long Epoch,string Action,bool Active,bool Revoked);
    private static readonly JsonSerializerOptions LifecycleJson=new(JsonSerializerDefaults.Web);

    private static void MapContentPublicationLifecycle(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/publication").WithMetadata(new DisableCorsAttribute());
        group.MapGet("",(long id,HttpContext http)=>LifecycleStatusAsync(id,http));
        group.MapPost("/preview",(long id,HttpContext http)=>LifecyclePreviewAsync(id,http));
        group.MapPost("/confirm",(long id,HttpContext http)=>LifecycleConfirmAsync(id,http));
        group.MapPost("/republish/preview",(long id,HttpContext http)=>RepublishPreviewAsync(id,http));
        group.MapPost("/republish/confirm",(long id,HttpContext http)=>RepublishConfirmAsync(id,http));
    }

    private static bool LifecycleEnabled(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled&&
            ContentPlaybackGrantEndpoints.Local(http);
    }
    private static IResult LifecycleFailure(string message,int code)=>Results.Ok(Resp<object>.Fail(message,code));
    private static IResult LifecycleSuccess(object data)=>Results.Ok(Resp<object>.Ok(data));

    // Strict bounded JSON; duplicate/extra properties, query credentials, and
    // arbitrary body data cannot join a lifecycle authorization.
    private static async Task<T?> LifecycleInputAsync<T>(HttpContext http,string[] names) where T:class
    {
        if(http.Request.Query.Count!=0||http.Request.ContentLength is >4096||!http.Request.HasJsonContentType())return null;
        var buffer=new byte[4097];var offset=0;
        while(offset<buffer.Length)
        {
            var count=await http.Request.Body.ReadAsync(buffer.AsMemory(offset),http.RequestAborted);
            if(count==0)break;
            offset+=count;
        }
        if(offset==0||offset>4096)return null;
        try
        {
            using var document=JsonDocument.Parse(buffer.AsMemory(0,offset),new JsonDocumentOptions{MaxDepth=8});
            if(document.RootElement.ValueKind!=JsonValueKind.Object||
                !document.RootElement.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(names.Order(StringComparer.Ordinal)))return null;
            return document.RootElement.Deserialize<T>(LifecycleJson);
        }
        catch(JsonException){return null;}
    }
    private static async Task<LifecycleSnapshot?> LoadLifecycleAsync(OpenListDbContext db,long library,long owner,CancellationToken ct)
    {
        if(library<=0||owner<=0)return null;
        var h=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==library,ct);
        var s=await db.MediaContentPublicationStates.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==library,ct);
        if(h==null||s==null||h.OwnerId!=owner||s.PublicationId!=h.PublicationId||
            !Guid.TryParseExact(h.PublicationId,"N",out _)||s.Revision!=h.Revision||s.Revision<=0||s.Epoch<=0||
            s.ArchiveDigest.Length!=64||!s.ArchiveDigest.All(Uri.IsHexDigit)||s.Active&&s.Revoked)return null;
        var expected=new PublicationLifecycleExpectation(library,h.PublicationId,s.Revision,s.Epoch,s.Active,s.Revoked,s.ArchiveDigest,h.OwnerId);
        var fingerprint=Digest(JsonSerializer.Serialize(new{h.LibraryId,h.PublicationId,h.Revision,h.OwnerId,h.DraftRevision,
            h.PrimaryIdentity,h.PrimaryVersion,h.SourceProof,h.EvidenceDigest,h.ItemCount,h.FileCount}));
        return new(h,s,expected,fingerprint);
    }
    private static LifecycleReceipt DescribeLifecycle(LifecycleSnapshot snapshot,string action)=>new(snapshot.Header.LibraryId,
        snapshot.Header.PublicationId,snapshot.State.Revision,snapshot.State.Epoch,action,snapshot.State.Active,snapshot.State.Revoked);

    private static async Task<IResult> LifecycleStatusAsync(long id,HttpContext http)
    {
        if(!LifecycleEnabled(http))return Results.NotFound();
        if(http.Request.Query.Count!=0)return LifecycleFailure("invalid lifecycle request",400);
        var services=http.RequestServices;
        var db=services.GetRequiredService<OpenListDbContext>();
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("lifecycle unavailable",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var snapshot=await LoadLifecycleAsync(db,id,auth.Value.Actor.Id,http.RequestAborted);
            if(snapshot==null)return LifecycleFailure("publication unavailable",404);
            var history=await db.MediaContentPublicationHistories.AsNoTracking().Where(h=>h.LibraryId==id&&h.OwnerId==auth.Value.Actor.Id)
                .OrderByDescending(h=>h.Revision).Take(64).Select(h=>new{h.PublicationId,h.Revision,h.CreatedAt}).ToArrayAsync(http.RequestAborted);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return LifecycleSuccess(new{state=DescribeLifecycle(snapshot,"status"),history,isExperimental=true});
        }
        catch(DbException){return LifecycleFailure("publication state unavailable",409);}
        catch(InvalidOperationException){return LifecycleFailure("publication state unavailable",409);}
    }

    private static bool LifecyclePlanCurrent(LifecyclePlan plan,TimeProvider clock)
        =>LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock);

    internal static bool LifecycleTicketCurrent(long start,DateTimeOffset expiry,TimeProvider clock)
    {
        var stamp=clock.GetTimestamp();
        return stamp>=start&&clock.GetElapsedTime(start,stamp)<PublicationLifecycleLifetime&&clock.GetUtcNow()<expiry;
    }
    private static bool LifecycleActionAllowed(PublicationLifecycleExpectation state,string action)=>
        !state.Revoked&&state.Epoch<long.MaxValue&&(action switch
        {
            "activate"=>!state.Active,
            "disable"=>state.Active,
            "revoke"=>true,
            _=>false
        });

    private static async Task<IResult> LifecyclePreviewAsync(long id,HttpContext http)
    {
        if(!LifecycleEnabled(http))return Results.NotFound();
        var command=await LifecycleInputAsync<PublicationLifecycleCommand>(http,["publicationId","expectedRevision","expectedEpoch","action"]);
        if(command==null||!Guid.TryParseExact(command.PublicationId,"N",out _)||command.ExpectedRevision<=0||command.ExpectedEpoch<=0||
            command.Action is not ("activate" or "disable" or "revoke"))return LifecycleFailure("invalid lifecycle command",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("lifecycle unavailable",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var snapshot=await LoadLifecycleAsync(db,id,auth.Value.Actor.Id,ct);
            if(snapshot==null)return LifecycleFailure("publication unavailable",404);
            var state=snapshot.Expectation;
            if(state.PublicationId!=command.PublicationId||state.Revision!=command.ExpectedRevision||state.Epoch!=command.ExpectedEpoch||
                !LifecycleActionAllowed(state,command.Action))return LifecycleFailure("publication changed; preview again",409);
            string? source=null;
            if(command.Action=="activate")
            {
                source=await CaptureLifecycleActivationSourceAsync(db,services.GetRequiredService<MountService>(),snapshot.Header,snapshot.State,ct);
                if(source==null)return LifecycleFailure("publication source evidence changed; republish required",409);
            }
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");
            var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new LifecyclePlan(state,snapshot.HeaderFingerprint,command.Action,source,auth.Value.Proof,clock.GetTimestamp(),expires);
            PublicationLifecyclePlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expires,before=DescribeLifecycle(snapshot,command.Action),
                activeAfter=command.Action=="activate",revokedAfter=command.Action=="revoke",nextEpoch=state.Epoch+1,isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("publication source unavailable",409);}
        catch(IOException){return LifecycleFailure("publication source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("publication source unavailable",409);}
        catch(DbException){return LifecycleFailure("publication state unavailable",409);}
        catch(InvalidOperationException){return LifecycleFailure("publication state unavailable",409);}
    }

    private static async Task<IResult> LifecycleConfirmAsync(long id,HttpContext http)
    {
        if(!LifecycleEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParse(input.RequestId,out var request))
            return LifecycleFailure("invalid lifecycle confirmation",400);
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
            var key="publication-lifecycle:"+id+":"+request.ToString("N");
            var marker=PublicationLifecycleMarker+Digest(JsonSerializer.Serialize(new{id,input.PreviewId}));
            var previous=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key,ct);
            if(previous!=null)
            {
                var historic=previous.Input==marker?JsonSerializer.Deserialize<LifecycleReceipt>(previous.Result):null;
                return historic!=null&&historic.LibraryId==id?LifecycleSuccess(new{receipt=historic,replayed=true,isExperimental=true}):
                    LifecycleFailure("request conflict",409);
            }
            if(!PublicationLifecyclePlans.TryGetValue<LifecyclePlan>(input.PreviewId,out var plan)||plan==null||
                plan.Expected.LibraryId!=id||plan.Expected.OwnerId!=actor||plan.Auth!=auth.Value.Proof||!LifecyclePlanCurrent(plan,clock))
                return LifecycleFailure("lifecycle preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var snapshot=await LoadLifecycleAsync(db,id,actor,ct);
            if(snapshot==null||snapshot.Expectation!=plan.Expected||snapshot.HeaderFingerprint!=plan.HeaderFingerprint||
                !LifecycleActionAllowed(snapshot.Expectation,plan.Action))return LifecycleFailure("publication changed; preview again",409);
            var mount=services.GetRequiredService<MountService>();
            if(plan.Action=="activate")
            {
                var source=await CaptureLifecycleActivationSourceAsync(db,mount,snapshot.Header,snapshot.State,ct);
                if(source==null||source!=plan.SourceFingerprint)return LifecycleFailure("publication source changed; preview again",409);
            }
            var state=await db.MediaContentPublicationStates.SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            if(state==null||!ApplyPublicationTransition(state,plan.Expected,actor,plan.Action,plan.Action=="activate",clock.GetUtcNow()))
                return LifecycleFailure("publication changed; preview again",409);
            var result=new LifecycleReceipt(id,state.PublicationId,state.Revision,state.Epoch,plan.Action,state.Active,state.Revoked);
            db.Add(new MediaDecision{UserId=actor,RequestId=key,Input=marker,Result=JsonSerializer.Serialize(result)});
            await db.SaveChangesAsync(ct);
            var verified=await LoadLifecycleAsync(db,id,actor,ct);
            if(verified==null||verified.HeaderFingerprint!=plan.HeaderFingerprint||
                DescribeLifecycle(verified,plan.Action)!=result||
                plan.Action=="activate"&&await CaptureLifecycleActivationSourceAsync(db,mount,verified.Header,verified.State,ct)!=plan.SourceFingerprint)
                return LifecycleFailure("publication changed; preview again",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=plan.Auth||!LifecyclePlanCurrent(plan,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);
            // The persisted epoch is authoritative even if a cleanup is delayed.
            // No consumer can issue a new lease for this library until our root
            // write lease is released.
            services.GetRequiredService<ContentPlaybackGrantStore>().RevokeLibrary(id);
            services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>().RevokeLibrary(id);
            PublicationLifecyclePlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt=result,replayed=false,isExperimental=true});
        }
        catch(GradeFault){return LifecycleFailure("publication source unavailable",409);}
        catch(IOException){return LifecycleFailure("publication source unavailable",409);}
        catch(UnauthorizedAccessException){return LifecycleFailure("publication source unavailable",409);}
        catch(DbUpdateException){return LifecycleFailure("publication changed; preview again",409);}
        catch(DbException){return LifecycleFailure("publication changed; preview again",409);}
        catch(InvalidOperationException){return LifecycleFailure("publication changed; preview again",409);}
    }
}
