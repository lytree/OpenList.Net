using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// This adapter has no production implementation or config binding. Only
// synthetic integration fixtures may inject a mock or real NTFS primitive.
// The endpoint itself never opens the source for write nor calls File.Move.
internal sealed record NativeAttemptFixtureInput(string SourcePath,string TargetPath,NativeSourceVersion Version);
internal interface IAdditionalNativeAttemptFixture
{
    string Mode { get; }
    bool Allows(NativeAttemptFixtureInput input);
    NtfsRenameResult InvokeOnce(NativeAttemptFixtureInput input);
}
internal sealed record AdditionalRootNativeAttemptRuntime(bool IsolatedEnabled,IAdditionalNativeAttemptFixture? Fixture);

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache NativeAttemptPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record NativeAttemptInput(string IntentRequestId);
    private sealed record NativeAttemptConfirm(string IntentRequestId,string PreviewId,string RequestId);
    private sealed record NativeAttemptPlan(long Owner,long LibraryId,long DraftId,long ItemId,long FileId,Guid Intent,
        long AuditRowId,string AuditInput,string AuditResult,string Generation,string Review,string Mapping,string FixtureMode,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);

    private static void MapAdditionalRootNativeAttempt(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename/execution/native-attempt")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>NativeAttemptPreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>NativeAttemptConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/{intentRequestId:guid}",(long id,long draftId,long itemId,long fileId,Guid intentRequestId,HttpContext http)=>
            NativeAttemptHistoryAsync(id,draftId,itemId,fileId,intentRequestId,http));
    }
    private static bool NativeAttemptEnabled(HttpContext http,bool mutation)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        var runtime=http.RequestServices.GetRequiredService<AdditionalRootNativeAttemptRuntime>();
        return runtime.IsolatedEnabled&&ContentPlaybackGrantEndpoints.Local(http)&&(!mutation||
            runtime.Fixture is not null&&runtime.Fixture.Mode is "synthetic_mock" or "synthetic_ntfs"&&
            (runtime.Fixture.Mode!="synthetic_ntfs"||OperatingSystem.IsWindows())&&
            http.RequestServices.GetRequiredService<AdditionalRootRenameExecutionRuntime>().IsolatedEnabled&&
            http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled);
    }
    private static NativeAttemptFixtureInput? NativeAttemptMapping(RenameResolutionSnapshot snapshot,MountService mount,IAdditionalNativeAttemptFixture fixture)
    {
        var proof=snapshot.Source;
        if(!PilotLocal(mount,proof.OldPath)||!PilotLocal(mount,proof.NewPath)||
            mount.FindDriverForPath(proof.OldPath) is not IFileSystemLocalPath driver||
            !ReferenceEquals(driver,mount.FindDriverForPath(proof.NewPath))||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(proof.OldPath),out var from)||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(proof.NewPath),out var to))return null;
        try
        {
            from=Path.GetFullPath(from);to=Path.GetFullPath(to);
            if(Path.GetDirectoryName(from)!=Path.GetDirectoryName(to)||Path.GetFileName(to)!=proof.NewPath[(proof.NewPath.LastIndexOf('/')+1)..])
                return null;
            var input=new NativeAttemptFixtureInput(from,to,proof.Native);
            return fixture.Allows(input)?input:null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException){return null;}
    }
    private static string NativeAttemptMapDigest(NativeAttemptFixtureInput p)=>Digest(JsonSerializer.Serialize(p));
    private static bool NativeAttemptMatches(RenameResolutionSnapshot p,NativeAttemptFixtureInput mapping,NativeAttemptPlan plan)=>
        p.Audit.Id==plan.AuditRowId&&Digest(p.Audit.Input)==plan.AuditInput&&Digest(p.Audit.Result)==plan.AuditResult&&
        p.Generation==plan.Generation&&p.Fingerprint==plan.Review&&NativeAttemptMapDigest(mapping)==plan.Mapping;

    private static async Task<IResult> NativeAttemptPreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!NativeAttemptEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<NativeAttemptInput>(http,["intentRequestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty)return LifecycleFailure("invalid native fixture review",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var library=MediaLibraryLease.TryAcquire(db,id);
        if(library==null)return LifecycleFailure("library busy",409);
        try
        {
            var mount=services.GetRequiredService<MountService>();var fixture=services.GetRequiredService<AdditionalRootNativeAttemptRuntime>().Fixture!;
            var snapshot=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,db,mount,true,ct);
            var mapping=snapshot==null?null:NativeAttemptMapping(snapshot,mount,fixture);
            if(snapshot==null||mapping==null)return LifecycleFailure("synthetic native fixture unavailable or stale",409);
            var now=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(now==null||now.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new NativeAttemptPlan(auth.Value.Actor.Id,id,draftId,itemId,fileId,intent,snapshot.Audit.Id,Digest(snapshot.Audit.Input),
                Digest(snapshot.Audit.Result),snapshot.Generation,snapshot.Fingerprint,NativeAttemptMapDigest(mapping),fixture.Mode,auth.Value.Proof,clock.GetTimestamp(),expiry);
            NativeAttemptPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,intentRequestId=intent.ToString("N"),syntheticFixtureOnly=true,
                willRecordIrreversibleAttempt=true,mayAttemptNative=fixture.Mode=="synthetic_ntfs",writeGrant=false,pilotEnabled=false,requiresManualReview=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("native fixture review unavailable",409);}
    }

    private static async Task<(AdditionalRenameExecutionLedger.NativeAttemptHeader Header,AdditionalRenameExecutionLedger.NativeAttemptReceipt Receipt,
        AdditionalRenameExecutionLedger.NativeOutcomeReceipt? Outcome)?> NativeAttemptHistoryCore(OpenListDbContext db,MediaDecision audit,CancellationToken ct)
    {
        var a=AdditionalRenameExecutionLedger.Read(audit);
        if(a==null||await AdditionalRenameExecutionLedger.PreparationAsync(db,a.Value.Header,ct)==null)return null;
        var h=a.Value.Header;var key=AdditionalRenameExecutionLedger.NativeAttemptKey(h);
        var row=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleOrDefaultAsync(r=>r.UserId==h.OwnerId&&r.RequestId==key&&
            r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
        if(row==null)return null;
        var attempt=AdditionalRenameExecutionLedger.ReadNativeAttempt(row,audit);if(attempt==null)return null;
        var resultKey=AdditionalRenameExecutionLedger.NativeOutcomeKey(h);
        var query=AdditionalRenameExecutionLedger.NativeOutcomeRows(db).Where(r=>r.RequestId==resultKey);
        // An oversized/different-owner/damaged record is not silently omitted.
        if(await query.AnyAsync(r=>r.Input.Length>AdditionalRenameExecutionLedger.MaxRecordChars||r.Result.Length>AdditionalRenameExecutionLedger.MaxRecordChars,ct))return null;
        var results=await query.Take(2).ToArrayAsync(ct);
        if(results.Length>1)return null;
        var result=results.Length==0?null:AdditionalRenameExecutionLedger.ReadNativeOutcome(results[0],row,audit);
        if(results.Length!=0&&result==null)return null;
        return (attempt.Value.Header,attempt.Value.Receipt,result?.Receipt);
    }
    private static async Task<IResult> NativeAttemptHistoryAsync(long id,long draftId,long itemId,long fileId,Guid intent,HttpContext http)
    {
        if(!NativeAttemptEnabled(http,false))return Results.NotFound();
        if(http.Request.Query.Count!=0||intent==Guid.Empty)return LifecycleFailure("invalid history",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,ct);
        var history=audit==null?null:await NativeAttemptHistoryCore(db,audit,ct);
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        return history==null?Results.NotFound():LifecycleSuccess(new{receipt=history.Value.Receipt,outcome=history.Value.Outcome,historicalOnly=true,syntheticFixtureOnly=true});
    }

    private static async Task<IResult> NativeAttemptConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!NativeAttemptEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<NativeAttemptConfirm>(http,["intentRequestId","previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty||
            !Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParseExact(input.RequestId,"N",out var request)||request==Guid.Empty)
            return LifecycleFailure("invalid native fixture confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(maintenance==null)return LifecycleFailure("maintenance",409);
        await Gate.WaitAsync(ct);
        try
        {
            using var roots=MediaRootOwnershipLease.TryWrite(db);
            if(roots==null)return LifecycleFailure("library roots busy",409);
            using var library=MediaLibraryLease.TryAcquire(db,id);
            if(library==null)return LifecycleFailure("library busy",409);
            var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
            var a=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
            if(a==null)return LifecycleFailure("quarantine unavailable",409);
            var key=AdditionalRenameExecutionLedger.NativeAttemptKey(a.Value.Header);var ticket=Digest(input.PreviewId);
            if(await AdditionalRenameExecutionLedger.NativeAttemptRows(db).AnyAsync(r=>r.RequestId==key,ct))
            {
                var history=await NativeAttemptHistoryCore(db,audit!,ct);
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return history!=null&&history.Value.Header.TicketDigest==ticket&&history.Value.Header.RequestId==request.ToString("N")?
                    LifecycleSuccess(new{receipt=history.Value.Receipt,outcome=history.Value.Outcome,replayed=true,historicalOnly=true,syntheticFixtureOnly=true}):
                    LifecycleFailure("native attempt already recorded; manual review required",409);
            }
            if(!NativeAttemptPlans.TryGetValue<NativeAttemptPlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.Intent!=intent||
                plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("native fixture review expired or changed",409);
            var mount=services.GetRequiredService<MountService>();var fixture=services.GetRequiredService<AdditionalRootNativeAttemptRuntime>().Fixture!;
            if(fixture.Mode!=plan.FixtureMode)return LifecycleFailure("synthetic fixture changed",409);
            MediaDecision attempt;AdditionalRenameExecutionLedger.NativeAttemptHeader header;AdditionalRenameExecutionLedger.NativeAttemptReceipt receipt;
            // This durable commit is the irreversible boundary. There is
            // never a transaction spanning an uncertain native operation.
            await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct))
            {
                if(await AdditionalRenameExecutionLedger.NativeAttemptRows(db).CountAsync(ct)>=AdditionalRenameExecutionLedger.MaxRows)
                    return LifecycleFailure("native attempt audit limit",409);
                var snap=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,true,ct);
                var mapping=snap==null?null:NativeAttemptMapping(snap,mount,fixture);
                if(snap==null||mapping==null||!NativeAttemptMatches(snap,mapping,plan))return LifecycleFailure("native proof changed; preview again",409);
                var h=snap.Header;
                header=new AdditionalRenameExecutionLedger.NativeAttemptHeader(AdditionalRenameExecutionLedger.NativeAttemptMarker,actor,id,draftId,itemId,fileId,
                    intent.ToString("N"),request.ToString("N"),ticket,snap.Audit.Id,plan.AuditInput,plan.AuditResult,h.PreparedInputDigest,h.PreparedResultDigest,
                    h.ProofDigest,plan.Review,plan.Generation,fixture.Mode,clock.GetUtcNow());
                receipt=AdditionalRenameExecutionLedger.CreateNativeAttemptReceipt(header);
                attempt=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(header),Result=JsonSerializer.Serialize(receipt),CreatedAt=header.RecordedAt};
                db.Add(attempt);await db.SaveChangesAsync(ct);
                var saved=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleOrDefaultAsync(r=>r.Id==attempt.Id,ct);
                var valid=saved==null?null:AdditionalRenameExecutionLedger.ReadNativeAttempt(saved,snap.Audit);
                var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(valid==null||valid.Value.Header!=header||current==null||current.Value.Proof!=plan.Auth||
                    !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))return LifecycleFailure("native attempt evidence changed",409);
                await tx.CommitAsync(ct);
            }
            NativeAttemptPlans.Remove(input.PreviewId);
            // No future request, worker or restore may infer a retry from
            // this marker. Any loss of evidence after commit leaves it pending.
            try
            {
                var latest=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,false,ct);
                var mapping=latest==null?null:NativeAttemptMapping(latest,mount,fixture);
                var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                var durable=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleOrDefaultAsync(r=>r.Id==attempt.Id,ct);
                var attemptPrefix=FormattableString.Invariant($"{AdditionalRenameExecutionLedger.NativeAttemptPrefix}{id}:{draftId}:");
                var outcomePrefix=FormattableString.Invariant($"{AdditionalRenameExecutionLedger.NativeOutcomePrefix}{id}:{draftId}:");
                var resolutionKey=AdditionalRenameExecutionLedger.ResolutionKey(id,draftId,itemId,fileId,intent);
                if(latest==null||mapping==null||!NativeAttemptMatches(latest,mapping,plan)||durable==null||
                    AdditionalRenameExecutionLedger.ReadNativeAttempt(durable,latest.Audit)?.Header!=header||
                    current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock)||
                    await AdditionalRenameExecutionLedger.NativeAttemptRows(db).CountAsync(r=>r.RequestId.StartsWith(
                        attemptPrefix),ct)!=1||
                    await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).AnyAsync(r=>r.RequestId.StartsWith(
                        outcomePrefix),ct)||
                    await AdditionalRenameExecutionLedger.ResolutionRows(db).AnyAsync(r=>r.RequestId==
                        resolutionKey,ct))
                    return LifecycleSuccess(new{receipt,historicalOnly=true,syntheticFixtureOnly=true,outcome=(object?)null});
                ct.ThrowIfCancellationRequested();
                // The injected fixture must independently acquire a fresh
                // exact source lease and refuse non-fixture paths. Production
                // has no implementation. This one synchronous call is the
                // entire dispatch, with maintenance/root/library leases held.
                var result=fixture.InvokeOnce(mapping);
                var proved=result.Outcome==NtfsRenameOutcome.RenamedAndVerified&&fixture.Mode=="synthetic_ntfs"&&
                    result.NativeAttempted&&result.NativeError==0&&result.NativeStatus==0&&result.ResultVersion is { } v&&
                    v.FileId==mapping.Version.FileId&&v.Volume==mapping.Version.Volume&&v.Size==mapping.Version.Size&&
                    v.Write==mapping.Version.Write&&v.WriteFraction==mapping.Version.WriteFraction;
                var refused=result.Outcome==NtfsRenameOutcome.RejectedBeforeRename&&!result.NativeAttempted&&result.NativeError==null&&result.NativeStatus==null;
                var observed=new AdditionalRenameExecutionLedger.NativeOutcomeHeader(AdditionalRenameExecutionLedger.NativeOutcomeMarker,actor,attempt.Id,
                    Digest(attempt.Input),Digest(attempt.Result),proved?"fixture_renamed":refused?"fixture_rejected":"fixture_uncertain",
                    result.NativeAttempted,result.NativeError,result.NativeStatus,proved?Digest(JsonSerializer.Serialize(result.ResultVersion)):null,clock.GetUtcNow());
                var observedReceipt=AdditionalRenameExecutionLedger.CreateNativeOutcomeReceipt(observed,header);
                using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(30));var finishCt=finish.Token;
                await using var resultTx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,finishCt);
                var resultKey=AdditionalRenameExecutionLedger.NativeOutcomeKey(a.Value.Header);
                var recordedAudit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,finishCt);
                var recordedAttempt=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleOrDefaultAsync(r=>r.Id==attempt.Id,finishCt);
                if(recordedAudit==null||recordedAttempt==null||
                    AdditionalRenameExecutionLedger.ReadNativeAttempt(recordedAttempt,recordedAudit)?.Header!=header||
                    await AdditionalRenameExecutionLedger.ResolutionRows(db).AnyAsync(r=>r.RequestId==resolutionKey,finishCt))
                    return LifecycleSuccess(new{receipt,historicalOnly=true,syntheticFixtureOnly=true,outcome=(object?)null});
                if(await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).CountAsync(finishCt)>=AdditionalRenameExecutionLedger.MaxRows||
                    await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).AnyAsync(r=>r.RequestId==resultKey,finishCt))
                    return LifecycleSuccess(new{receipt,historicalOnly=true,syntheticFixtureOnly=true,outcome=(object?)null});
                var row=new MediaDecision{UserId=actor,RequestId=resultKey,Input=JsonSerializer.Serialize(observed),
                    Result=JsonSerializer.Serialize(observedReceipt),CreatedAt=observed.RecordedAt};
                db.Add(row);await db.SaveChangesAsync(finishCt);
                var persisted=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).SingleOrDefaultAsync(r=>r.Id==row.Id,finishCt);
                if(persisted==null||AdditionalRenameExecutionLedger.ReadNativeOutcome(persisted,recordedAttempt,recordedAudit)?.Header!=observed||
                    !await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,a.Value.Header,false,finishCt))
                    return LifecycleSuccess(new{receipt,historicalOnly=true,syntheticFixtureOnly=true,outcome=(object?)null});
                await resultTx.CommitAsync(finishCt);
                return LifecycleSuccess(new{receipt,outcome=observedReceipt,replayed=false,historicalOnly=true,syntheticFixtureOnly=true});
            }
            catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
            {
                // Even an unknown native result or result-write fault may
                // never release quarantine or rerun the callback.
                return LifecycleSuccess(new{receipt,historicalOnly=true,syntheticFixtureOnly=true,outcome=(object?)null});
            }
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("native fixture boundary unavailable",409);}
        finally{Gate.Release();}
    }
}
