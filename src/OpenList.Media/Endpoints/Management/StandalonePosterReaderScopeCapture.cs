using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Independent B2 metadata-only review. Not a ticket, grant, writer, or route.
internal sealed record StandalonePosterReaderRuntime(bool IsolatedEnabled=false,long AdminId=0);
internal sealed record StandalonePosterReaderTarget(long ReaderId,long LibraryId,long ItemId,long AssetRevision,string Kind);
internal sealed record StandalonePosterReaderChainStamp(Guid? Epoch,long EpochRevision,DateTimeOffset? EpochUpdatedAt,
    long LastSequence,string? LastDigest,string? LastAction,string EvidenceDigest,StandalonePosterReaderScope? LastScope);
internal sealed record StandalonePosterReaderScopeReview(StandalonePosterReaderScope Scope,
    StandalonePosterReaderChainStamp Chain,StandaloneProviderTextReaderAdminTargetReview TextReview);

internal static partial class StandaloneWorkEndpoints
{
internal sealed class StandalonePosterReaderScopeCapture(StandalonePosterReaderRuntime runtime,
    StandaloneProviderTextReaderRuntime textRuntime,HttpContext http,OpenListDbContext db,MountService mount,
    IOperationMaintenanceGate gate)
{
    internal async Task<StandalonePosterReaderScopeReview?> CaptureAsync(StandalonePosterReaderTarget target,
        CancellationToken ct=default)
    {
        if(!runtime.IsolatedEnabled||runtime.AdminId<=0||!textRuntime.IsolatedEnabled||
            textRuntime.HistoricalAdminId!=runtime.AdminId||target==null||target.ReaderId<=0||
            target.LibraryId<=0||target.ItemId<=0||target.AssetRevision!=1||target.Kind!="poster")return null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct,http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var cancellation=timeout.Token;
        try
        {
            var text=new StandaloneProviderTextReaderCapture(textRuntime,http,db,mount,gate);
            StandalonePosterReaderScopeReview? result=null;
            var accepted=await text.WithAdminTargetGrantReviewHeldAsync(new(target.ReaderId,target.LibraryId,target.ItemId),
                async (held,token)=>{
                    var first=await held.RecheckAsync(token);
                    if(first==null||first.Binding.HistoricalActorId!=runtime.AdminId)return false;
                    var a=await CaptureStandalonePosterReaderMetadataHeldAsync(db,target,first,token);
                    if(a==null||await held.RecheckAsync(token)!=first)return false;
                    var b=await CaptureStandalonePosterReaderMetadataHeldAsync(db,target,first,token);
                    if(b!=a||await held.RecheckAsync(token)!=first)return false;
                    result=a;return true;
                },cancellation);
            cancellation.ThrowIfCancellationRequested();
            return accepted?result:null;
        }
        catch(Exception e) when(e is OperationCanceledException or System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {return null;}
    }
}

    // SQL predicates enforce actual bytes lengths without materializing the
    // payload. SHA values here are immutable provenance attestations, not
    // evidence that the current bytes have been independently rehashed.
    // Actual read must subsequently revalidate the bytes.
    private static async Task<StandalonePosterReaderObjectBinding?> PosterReaderObjectHeldAsync(OpenListDbContext db,
        StandalonePosterReaderTarget target,StandaloneProviderTextReaderTargetGrantBinding text,CancellationToken ct)
    {
        var s=text.CurrentScope;var h=text.History;var a=h.FirstPosterAnchor;
        if(a==null||h.Shape!="first"||s.ReaderId!=target.ReaderId||s.LibraryId!=target.LibraryId||
            s.ItemId!=target.ItemId||a.ItemRevision!=s.ItemRevision||a.HistoryRevision!=h.HistoryRevision||
            a.ChainDigest==h.TextHistoryDigest||a.OperationId!=h.LastProviderOperationId||a.RequestId!=h.LastProviderRequestId||
            a.SourceAlias!=h.LastProviderSourceAlias||a.SnapshotDigest!=h.LastProviderSnapshotDigest||
            a.OwnerRevision!=s.OwnershipRevision||a.MembershipRevision!=s.MembershipRevision||a.PolicyRevision!=s.PolicyRevision)
            return null;
        var q=db.Set<StandalonePosterEvent>().AsNoTracking();
        var pair=await q.Where(e=>e.ItemId==target.ItemId).OrderBy(e=>e.Phase).Take(3).ToListAsync(ct);
        if(pair.Count!=2||!StandalonePosterEvidenceRules.MatchingTerminal(pair[0],pair[1])||pair[1].Status!="applied")return null;
        var e=pair[0];var t=pair[1];var expected=StandalonePosterReadObjectStamp.Expected(t);
        if(expected==null||e.ActorId!=text.HistoricalActorId||e.LibraryId!=target.LibraryId||e.ItemId!=target.ItemId||
            e.TextRevision!=a.ItemRevision||e.TextHistoryRevision!=a.HistoryRevision||e.OwnershipRevision!=a.OwnerRevision||
            e.MembershipRevision!=a.MembershipRevision||e.PolicyRevision!=a.PolicyRevision||e.Kind!=target.Kind||
            t.AssetRevision!=target.AssetRevision||e.SourceAlias!=a.SourceAlias||e.ExternalId!=a.ExternalId||
            e.TextOperationId!=a.OperationId||e.TextRequestId!=a.RequestId||e.ChainDigest!=a.ChainDigest||
            e.SnapshotDigest!=a.SnapshotDigest||e.OperationId==e.RequestId||
            await PosterCrossActionCollisionCoreAsync(db,e.OperationId,e.RequestId,ct)||
            await db.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(x=>x.RequestId==e.OperationId||x.RequestId==e.RequestId||
                x.Epoch==e.OperationId||x.Epoch==e.RequestId,ct)||
            await db.Set<StandaloneProviderTextReaderEpoch>().AnyAsync(x=>x.Epoch==e.OperationId||x.Epoch==e.RequestId,ct)||
            !await StandalonePosterBudgetAsync(db,target.LibraryId,0,ct))return null;
        var all=await q.Where(x=>x.ItemId==target.ItemId||x.OperationId==e.OperationId||x.OperationId==e.RequestId||
            x.RequestId==e.OperationId||x.RequestId==e.RequestId).OrderBy(x=>x.Phase).Take(3).ToListAsync(ct);
        var digest=ManualDigest(pair);
        if(all.Count!=2||ManualDigest(all)!=digest)return null;
        var rows=await db.Set<StandalonePosterObject>().AsNoTracking().Where(o=>o.ItemId==target.ItemId||
            o.OperationId==e.OperationId||o.OperationId==e.RequestId||o.RequestId==e.OperationId||o.RequestId==e.RequestId)
            .Select(o=>new StandalonePosterReadObjectStamp(o.OperationId,o.RequestId,o.Version,o.ActorId,o.LibraryId,o.ItemId,
                o.TextRevision,o.TextHistoryRevision,o.OwnershipRevision,o.MembershipRevision,o.PolicyRevision,o.Kind,
                o.SourceAlias,o.ExternalId,o.TextOperationId,o.TextRequestId,o.ChainDigest,o.SnapshotDigest,o.ScopeDigest,
                o.HostDigest,o.DescriptorDigest,o.ApprovalDigest,o.Phase,o.AssetRevision,o.SourceSha256,o.CanonicalSha256,
                o.ByteLength,o.Width,o.Height,o.Channels,o.ContentType,o.RecordedAt,o.Bytes.Length)).Take(2).ToListAsync(ct);
        if(rows.Count!=1||rows[0]!=expected||!rows[0].RecordedAt.EqualsExact(expected.RecordedAt))return null;
        var o=rows[0];
        return new(o.OperationId,o.RequestId,o.ActorId,o.LibraryId,o.ItemId,o.TextRevision,o.TextHistoryRevision,
            o.OwnershipRevision,o.MembershipRevision,o.PolicyRevision,o.SourceAlias,o.ExternalId,o.TextOperationId,o.TextRequestId,
            o.ChainDigest,o.SnapshotDigest,o.AssetRevision,o.Kind,o.SourceSha256,o.CanonicalSha256,o.ByteLength,
            o.Width,o.Height,o.Channels,o.ContentType,digest,ManualDigest(o));
    }

    // Compare exact foreign GUID ownership; references inside the B2 scope
    // are intentionally not treated as independently allocated IDs.
    private static bool PosterReaderReceiptPreviewCollides(string json,HashSet<Guid> keys)
    {
        try
        {
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return false;
            if(root.EnumerateObject().GroupBy(p=>p.Name,StringComparer.Ordinal).Any(g=>g.Count()!=1))return true;
            if(!root.TryGetProperty("Binding",out var binding))return false;
            if(binding.ValueKind!=JsonValueKind.Object||
                binding.EnumerateObject().GroupBy(p=>p.Name,StringComparer.Ordinal).Any(g=>g.Count()!=1))return true;
            if(!binding.TryGetProperty("PreviewId",out var value))return false;
            return value.ValueKind!=JsonValueKind.String||!value.TryGetGuid(out var id)||keys.Contains(id);
        }
        catch(JsonException){return true;}
    }
    private static async Task<bool> PosterReaderForeignIdsHeldAsync(OpenListDbContext db,Guid[] ids,CancellationToken ct)
    {
        if(ids.Any(x=>x==Guid.Empty))return true;
        if(ids.Length==0)return false;
        if(await db.Set<ResourceGraphReceipt>().AnyAsync(r=>ids.Contains(r.RequestId),ct)||
            await db.Set<StandaloneProviderTextEvent>().AnyAsync(r=>ids.Contains(r.OperationId)||ids.Contains(r.RequestId),ct)||
            await db.Set<StandalonePosterEvent>().AnyAsync(r=>ids.Contains(r.OperationId)||ids.Contains(r.RequestId),ct)||
            await db.Set<StandalonePosterObject>().AnyAsync(r=>ids.Contains(r.OperationId)||ids.Contains(r.RequestId),ct)||
            await db.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(r=>ids.Contains(r.RequestId)||ids.Contains(r.Epoch),ct)||
            await db.Set<StandaloneProviderTextReaderEpoch>().AnyAsync(r=>ids.Contains(r.Epoch),ct))return true;
        var receipts=db.Set<ResourceGraphReceipt>().AsNoTracking();
        var keys=ids.ToHashSet();
        var escaped=receipts.Where(r=>r.ResultJson.Contains("\\u"));
        if(await escaped.AnyAsync(r=>r.ResultJson.Length>8192,ct))return true;
        var hint=await escaped.Select(r=>r.ResultJson).Take(10001).ToListAsync(ct);
        if(hint.Count>10000||hint.Any(x=>PosterReaderReceiptPreviewCollides(x,keys)))return true;
        foreach(var key in keys)
        {
            var d=key.ToString("D").ToLowerInvariant();
            var query=receipts.Where(r=>r.ResultJson.ToLower().Contains(d));
            if(await query.AnyAsync(r=>r.ResultJson.Length>8192,ct))return true;
            hint=await query.Select(r=>r.ResultJson).Take(10001).ToListAsync(ct);
            if(hint.Count>10000||hint.Any(x=>PosterReaderReceiptPreviewCollides(x,keys)))return true;
        }
        return false;
    }
    private static async Task<StandalonePosterReaderChainStamp?> PosterReaderChainHeldAsync(OpenListDbContext db,
        StandalonePosterReaderTarget target,CancellationToken ct)
    {
        var epochs=await db.Set<StandalonePosterReaderEpoch>().AsNoTracking().Take(2).ToListAsync(ct);
        var q=db.Set<StandalonePosterReaderGrantEvent>().AsNoTracking();
        if(epochs.Count>1||epochs.Count==1&&!StandalonePosterReaderEvidenceRules.ValidEpoch(epochs[0]))return null;
        var epoch=epochs.SingleOrDefault();
        if(epoch==null)
        {
            if(await q.AnyAsync(ct))return null;
            return new(null,0,null,0,null,null,ManualDigest(Array.Empty<string>()),null);
        }
        var scope=q.Where(r=>r.ReaderId==target.ReaderId&&r.LibraryId==target.LibraryId&&r.ItemId==target.ItemId);
        if(await scope.AnyAsync(r=>r.ScopeJson.Length>StandalonePosterReaderEvidenceRules.MaximumScopeJson,ct))return null;
        var rows=await scope.OrderBy(r=>r.Sequence).Take(StandalonePosterReaderEvidenceRules.MaximumChain+1).ToListAsync(ct);
        if(rows.Count!=0&&(!StandalonePosterReaderEvidenceRules.ValidChain(rows)||rows.Any(r=>r.EpochRevision>epoch.Revision||
            r.EpochRevision==epoch.Revision&&r.Epoch!=epoch.Epoch)||
            rows[^1].Action=="allow"&&(rows[^1].Epoch!=epoch.Epoch||rows[^1].EpochRevision!=epoch.Revision||rows[^1].RecordedAt<epoch.UpdatedAt)))return null;
        var req=rows.Select(r=>r.RequestId).ToArray();
        var ownEpochs=rows.Select(r=>r.Epoch).Append(epoch.Epoch).Distinct().ToArray();
        if(req.Intersect(ownEpochs).Any()||await q.AnyAsync(x=>req.Contains(x.Epoch)||ownEpochs.Contains(x.RequestId),ct)||
            await PosterReaderForeignIdsHeldAsync(db,req.Concat(ownEpochs).Distinct().ToArray(),ct))return null;
        var last=rows.LastOrDefault();
        return new(epoch.Epoch,epoch.Revision,epoch.UpdatedAt,last?.Sequence??0,last?.EventDigest,last?.Action,ManualDigest(rows),StandalonePosterReaderEvidenceRules.ReadScope(last));
    }

    private static async Task<StandalonePosterReaderScopeReview?> CaptureStandalonePosterReaderMetadataHeldAsync(
        OpenListDbContext db,StandalonePosterReaderTarget target,StandaloneProviderTextReaderAdminTargetReview review,CancellationToken ct)
    {
        var t=review.Binding;var s=t.CurrentScope;var h=t.History;var a=h.FirstPosterAnchor;
        if(a==null)return null;
        var poster=await PosterReaderObjectHeldAsync(db,target,t,ct);
        var chain=await PosterReaderChainHeldAsync(db,target,ct);
        if(poster==null||chain==null)return null;
        var scope=new StandalonePosterReaderScope(s.ReaderId,s.ReaderAccountDigest,t.HistoricalActorId,s.LibraryId,s.LibraryCreatedAt,
            s.LibraryUpdatedAt,s.ItemId,s.ItemCreatedAt,s.ItemRevision,s.OwnershipRevision,s.MembershipRevision,s.PolicyRevision,s.PolicyDigest,
            s.ProfileRevision,s.ProfileDigest,s.RootIdentityDigest,s.RootVersion,s.RootConfigurationDigest,s.RootRuntimeDigest,
            s.LibraryGrantRevision,s.LibraryGrantActorId,s.LibraryGrantChangedAt,
            new(t.GrantSequence,t.GrantRequestId,t.GrantEventDigest,t.RecordedScopeDigest,
                StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(s),t.DurableEpoch,t.DurableEpochRevision,h.Shape,h.HistoryRevision,
                h.TextHistoryDigest,h.LastProviderOperationId,h.LastProviderRequestId,h.LastProviderResultItemRevision,
                h.LastProviderResultHistoryRevision,h.LastProviderSnapshotDigest,h.LastProviderSourceAlias),
            new(a.SourceAlias,a.ExternalId,a.OperationId,a.RequestId,a.ItemRevision,a.HistoryRevision,a.OwnerRevision,a.MembershipRevision,
                a.PolicyRevision,a.SnapshotDigest,a.ChainDigest),poster);
        var previous=chain.LastScope;
        if(previous!=null&&(!previous.LibraryCreatedAt.EqualsExact(scope.LibraryCreatedAt)||
            !previous.ItemCreatedAt.EqualsExact(scope.ItemCreatedAt)||previous.FirstPosterAnchor!=scope.FirstPosterAnchor||
            previous.Poster!=scope.Poster))return null;
        return StandalonePosterReaderEvidenceRules.ValidScope(scope)?new(scope,chain,review):null;
    }
}

