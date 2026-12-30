using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private const int ProjectionMaxItems = 10000;
    private const int ProjectionMaxPaths = 4_000_000;
    private static readonly MemoryCache ProjectionPlans = new(new MemoryCacheOptions { SizeLimit = 32 });
    internal sealed record ProjectionCommand(long ExpectedRevision, string? ExpectedProjectionId = null);
    private sealed record ProjectionPlan(long Owner, long LibraryId, ProjectionCommand Command, string Fingerprint);
    private sealed record ProjectionItem(long Id, long Revision, bool Folded, string DirectoryPath, long? RootDraftId,
        string? RootIdentity, long? RootVersion, string? Generation);
    private sealed record ProjectionSummary(string ProjectionId, long DraftRevision, DateTimeOffset CreatedAt,
        int ItemCount, int FileCount, int PublicItems, int AuthenticatedItems, int BlockedItems,
        bool Current, bool Enforced = false, bool IsCandidate = true);
    private sealed record ProjectionBuild(string Fingerprint, long Revision, MediaContentProjectionRow[] Rows,
        int Items, int Files, int Public, int Authenticated, int Blocked);

    private static string Audience(MediaContentDraftPolicy.Values values)
        => values.NeedsReview || values.Review != "approved" || values.Grade is not ("ordinary" or "restricted")
            ? "blocked" : values.PublicCandidate ? "public" : "authenticated";

    // An audience is only a proposed ceiling, never a grant: the live resource ACL,
    // library ownership, device and transport-specific checks remain independent.
    // No consumer reads these rows for authorization in this stage.
    private static async Task<ProjectionBuild> BuildProjectionAsync(long owner, long id, long revision,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var context=await GradeContextAsync(id,owner,db,mount,ct)??throw new GradeFault("library unavailable");
        if(context.Draft==null||!DraftCurrent(context)||context.Draft.Revision!=revision||context.Incomplete)
            throw new GradeFault("draft revision or sources changed; review required");
        var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==id).OrderBy(i=>i.Id)
            .Select(i=>new ProjectionItem(i.Id,i.Revision,i.Folded,i.DirectoryPath,i.SourceRootDraftId,i.SourceRootIdentity,i.SourceRootVersion,i.SourceRootGeneration))
            .Take(ProjectionMaxItems+1).ToArrayAsync(ct);
        if(items.Length>ProjectionMaxItems)throw new GradeFault("candidate item limit exceeded");
        var files=await (from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                         join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                         where i.LibraryId==id orderby f.Id
                         select new GradeFile(f.Id,f.ItemId,f.Path,f.Revision,f.Size,f.Availability,f.SourceRootDraftId,
                             f.SourceRootIdentity,f.SourceRootVersion,f.SourceRootGeneration))
            .Take(GradeMaxFiles+1).ToArrayAsync(ct);
        if(files.Length>GradeMaxFiles||files.Sum(f=>(long)f.Path.Length)>ProjectionMaxPaths)
            throw new GradeFault("candidate file or path limit exceeded");
        var suppressed=await (from h in db.MediaSuppressions.AsNoTracking()
                              join f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking() on h.FileId equals f.Id
                              join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                              where i.LibraryId==id && h.ItemId==i.Id
                              orderby h.FileId select h.FileId).Take(GradeMaxFiles+1).ToArrayAsync(ct);
        if(suppressed.Length>GradeMaxFiles)throw new GradeFault("candidate suppression limit exceeded");
        var hidden=suppressed.ToHashSet();
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var verified=new Dictionary<long,GradeRoot>();
        foreach(var root in context.Roots)
        {
            var subset=await GradeFilesForRootAsync(context,root,db,null,null,null,ct);
            foreach(var file in subset)
                if(!verified.TryAdd(file.Id,root))throw new GradeFault("ambiguous source coverage");
        }
        // A folded, historical, unavailable, or mixed/unreviewed item cannot expose
        // the title/metadata of its other constituents via this conservative proposal.
        var byItem=files.ToLookup(f=>f.ItemId);
        var rows=new List<MediaContentProjectionRow>(items.Length+files.Length);
        int publicItems=0,authenticatedItems=0,blockedItems=0;
        foreach(var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var itemFiles=new List<MediaContentProjectionRow>();
            foreach(var file in byItem[item.Id])
            {
                var row=new MediaContentProjectionRow{LibraryId=id,ItemId=item.Id,FileId=file.Id,ItemRevision=item.Revision,
                    FileRevision=file.Revision,Size=file.Size,Reason="source_unverified"};
                if(verified.TryGetValue(file.Id,out var root) &&
                    (root.DraftId!=0 || item.RootDraftId==null&&item.RootIdentity==null&&item.RootVersion==null&&item.Generation==null&&
                        file.RootDraftId==null&&file.RootIdentity==null&&file.RootVersion==null&&file.Generation==null&&
                        readable.AllowsOwnedMetadata(id,item.DirectoryPath)&&readable.AllowsOwnedFile(id,file.Path)))
                {
                    row.RootDraftId=root.DraftId;row.RootIdentity=root.Identity;row.RootVersion=root.Version;
                    row.Generation=root.Generation;row.Path=file.Path;
                    var values=MediaContentDraftPolicy.Resolve(context.Rules,Target(root,file),context.Library.Private);
                    row.Category=values.Category;row.Grade=values.Grade;row.Visibility=values.Visibility;row.Review=values.Review;
                    if(item.Folded)row.Reason="folded";
                    else if(hidden.Contains(file.Id))row.Reason="suppressed";
                    else if(file.Availability!=MediaAvailability.Available)row.Reason="file_unavailable";
                    else
                    {
                        row.Candidate=Audience(values);
                        row.Reason=row.Candidate=="blocked"?"review_required":"acl_intersection_required";
                    }
                }
                itemFiles.Add(row);
            }
            var candidate=item.Folded||itemFiles.Count==0||itemFiles.Any(f=>f.Candidate=="blocked")?"blocked":
                itemFiles.All(f=>f.Candidate=="public")?"public":"authenticated";
            if(candidate=="public")publicItems++;else if(candidate=="authenticated")authenticatedItems++;else blockedItems++;
            rows.Add(new MediaContentProjectionRow{LibraryId=id,ItemId=item.Id,FileId=0,ItemRevision=item.Revision,
                Candidate=candidate,Reason=item.Folded?"folded":itemFiles.Count==0?"no_indexed_files":
                    candidate=="blocked"?"constituent_blocked":"acl_intersection_required"});
            rows.AddRange(itemFiles);
        }
        var recheck=await GradeContextAsync(id,owner,db,mount,ct);
        if(recheck==null||recheck.Draft?.Revision!=revision||!DraftCurrent(recheck)||
            GradeProofDigest(recheck)!=GradeProofDigest(context)||
            JsonSerializer.Serialize(recheck.Rules)!=JsonSerializer.Serialize(context.Rules))
            throw new GradeFault("candidate source changed; preview again");
        var fingerprint=Digest(JsonSerializer.Serialize(new {id,owner,revision,proof=GradeProofDigest(context),
            context.Rules,items,files,suppressed,rows}));
        return new(fingerprint,revision,rows.ToArray(),items.Length,files.Length,publicItems,authenticatedItems,blockedItems);
    }

    private static ProjectionSummary Summary(MediaContentProjection p,bool current)=>new(p.ProjectionId,p.DraftRevision,
        p.CreatedAt,p.ItemCount,p.FileCount,p.PublicItems,p.AuthenticatedItems,p.BlockedItems,current);

    // Header and every persisted row must agree with independently compiled evidence.
    // A partial/corrupt restore is historical, never a current candidate.
    private static async Task<bool> SnapshotMatchesAsync(MediaContentProjection prior,ProjectionBuild built,
        OpenListDbContext db,CancellationToken ct)
    {
        if(prior.Fingerprint!=built.Fingerprint||prior.ItemCount!=built.Items||prior.FileCount!=built.Files||
            prior.PublicItems!=built.Public||prior.AuthenticatedItems!=built.Authenticated||prior.BlockedItems!=built.Blocked)
            return false;
        var rows=await db.MediaContentProjectionRows.AsNoTracking().Where(r=>r.LibraryId==prior.LibraryId)
            .OrderBy(r=>r.ItemId).ThenBy(r=>r.FileId).Take(ProjectionMaxItems+GradeMaxFiles+1).ToArrayAsync(ct);
        return rows.Length==built.Rows.Length&&JsonSerializer.Serialize(rows)==JsonSerializer.Serialize(built.Rows);
    }

    private static bool ExpectedProjection(MediaContentProjection? existing,long owner,ProjectionCommand command)
        => existing==null?command.ExpectedProjectionId==null:
            existing.OwnerId==owner&&existing.ProjectionId==command.ExpectedProjectionId;

    private static async Task<Resp<object>> ProjectionPreviewAsync(long id,ProjectionCommand command,ClaimsPrincipal principal,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(command.ExpectedRevision<=0||command.ExpectedProjectionId!=null&&!Guid.TryParseExact(command.ExpectedProjectionId,"N",out _))
            return Resp<object>.Fail("invalid candidate revision",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var rootLease=MediaRootOwnershipLease.TryRead(db);
        if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Resp<object>.Fail("library busy",409);
        try
        {
            var prior=await db.MediaContentProjections.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            if(!ExpectedProjection(prior,owner,command))return Resp<object>.Fail("candidate changed or unavailable",409);
            var build=await BuildProjectionAsync(owner,id,command.ExpectedRevision,db,mount,ct);
            var token=Guid.NewGuid().ToString("N");
            ProjectionPlans.Set(token,new ProjectionPlan(owner,id,command,build.Fingerprint),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
            return Resp<object>.Ok(new {previewId=token,draftRevision=build.Revision,itemCount=build.Items,fileCount=build.Files,
                publicItems=build.Public,authenticatedItems=build.Authenticated,blockedItems=build.Blocked,
                samples=build.Rows.Where(r=>r.FileId==0).Take(20).ToArray(),isCandidate=true,enforced=false});
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
    }

    private static async Task<Resp<object>> ProjectionConfirmAsync(long id,Confirmation command,ClaimsPrincipal principal,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(!Guid.TryParseExact(command.PreviewId,"N",out _)||!Guid.TryParse(command.RequestId,out var request))
            return Resp<object>.Fail("invalid candidate request",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        await GradeGate.WaitAsync(ct);
        try
        {
            using var rootLease=MediaRootOwnershipLease.TryRead(db);
            if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
            using var lease=MediaLibraryLease.TryAcquire(db,id);
            if(lease==null)return Resp<object>.Fail("library busy",409);
            if(!await db.MediaLibraries.AsNoTracking().AnyAsync(l=>l.Id==id,ct))return Resp<object>.Fail("library unavailable",404);
            var key="content-projection:"+id+":"+request.ToString("N");
            var input="content-projection-v1:"+Digest(JsonSerializer.Serialize(new{id,command.PreviewId}));
            var receipt=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==owner&&r.RequestId==key,ct);
            if(receipt!=null)
            {
                var historic=receipt.Input==input?JsonSerializer.Deserialize<ProjectionSummary>(receipt.Result):null;
                return historic!=null?Resp<object>.Ok(historic with{Current=false}):Resp<object>.Fail("request conflict",409);
            }
            if(!ProjectionPlans.TryGetValue<ProjectionPlan>(command.PreviewId,out var plan)||plan==null||plan.Owner!=owner||plan.LibraryId!=id)
                return Resp<object>.Fail("candidate preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var prior=await db.MediaContentProjections.SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            if(!ExpectedProjection(prior,owner,plan.Command))return Resp<object>.Fail("candidate changed or unavailable",409);
            var build=await BuildProjectionAsync(owner,id,plan.Command.ExpectedRevision,db,mount,ct);
            if(build.Fingerprint!=plan.Fingerprint)return Resp<object>.Fail("candidate scope changed; preview again",409);
            if(prior==null)
            {
                prior=new MediaContentProjection{LibraryId=id};
                db.MediaContentProjections.Add(prior);
            }
            else await db.MediaContentProjectionRows.Where(r=>r.LibraryId==id).ExecuteDeleteAsync(ct);
            prior.ProjectionId=Guid.NewGuid().ToString("N");prior.OwnerId=owner;prior.DraftRevision=build.Revision;
            prior.Fingerprint=build.Fingerprint;prior.CreatedAt=DateTimeOffset.UtcNow;prior.ItemCount=build.Items;
            prior.FileCount=build.Files;prior.PublicItems=build.Public;prior.AuthenticatedItems=build.Authenticated;prior.BlockedItems=build.Blocked;
            db.MediaContentProjectionRows.AddRange(build.Rows);
            var result=Summary(prior,true);
            db.Add(new MediaDecision{UserId=owner,RequestId=key,Input=input,Result=JsonSerializer.Serialize(result)});
            await db.SaveChangesAsync(ct);
            var final=await BuildProjectionAsync(owner,id,plan.Command.ExpectedRevision,db,mount,ct);
            if(final.Fingerprint!=build.Fingerprint)return Resp<object>.Fail("candidate scope changed; preview again",409);
            await tx.CommitAsync(ct);
            ProjectionPlans.Remove(command.PreviewId);
            return Resp<object>.Ok(result);
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
        catch(DbUpdateException){return Resp<object>.Fail("candidate changed; preview again",409);}
        catch(DbException){return Resp<object>.Fail("candidate changed; preview again",409);}
        finally{GradeGate.Release();}
    }

    private static async Task<Resp<object>> ProjectionStatusAsync(long id,ClaimsPrincipal principal,OpenListDbContext db,
        MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var rootLease=MediaRootOwnershipLease.TryRead(db);
        if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Resp<object>.Fail("library busy",409);
        if(!await db.MediaLibraries.AsNoTracking().AnyAsync(l=>l.Id==id,ct))return Resp<object>.Fail("library unavailable",404);
        var prior=await db.MediaContentProjections.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
        if(prior==null)return Resp<object>.Ok(new {projectionId=(string?)null,enforced=false,isCandidate=true});
        if(prior.OwnerId!=owner)return Resp<object>.Fail("candidate unavailable",409);
        bool current=false;
        try
        {
            var built=await BuildProjectionAsync(owner,id,prior.DraftRevision,db,mount,ct);
            current=await SnapshotMatchesAsync(prior,built,db,ct);
        }
        catch(GradeFault) { /* Retain the historical summary, but no details. */ }
        return Resp<object>.Ok(Summary(prior,current));
    }

    private static async Task<Resp<object>> ProjectionRowsAsync(long id,string projectionId,int? page,ClaimsPrincipal principal,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(!Guid.TryParseExact(projectionId,"N",out _))return Resp<object>.Fail("invalid candidate",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var rootLease=MediaRootOwnershipLease.TryRead(db);
        if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Resp<object>.Fail("library busy",409);
        try
        {
            var prior=await db.MediaContentProjections.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
            if(prior==null||prior.OwnerId!=owner||prior.ProjectionId!=projectionId)return Resp<object>.Fail("candidate unavailable",409);
            var built=await BuildProjectionAsync(owner,id,prior.DraftRevision,db,mount,ct);
            if(!await SnapshotMatchesAsync(prior,built,db,ct))return Resp<object>.Fail("candidate stale; preview again",409);
            var selected=Math.Clamp(page??1,1,1000);
            var content=built.Rows.Skip((selected-1)*50).Take(50).ToArray();
            return Resp<object>.Ok(new {projectionId,page=selected,perPage=50,total=built.Rows.Length,content,isCandidate=true,enforced=false});
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
    }
}