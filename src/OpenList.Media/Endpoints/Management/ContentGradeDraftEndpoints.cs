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
    private const int GradeMaxRules = 4096;
    private const int GradeMaxFiles = 10000;
    private const string GradeMarker = "content-draft-v1:";
    private static readonly SemaphoreSlim GradeGate = new(1);
    private static readonly MemoryCache GradePlans = new(new MemoryCacheOptions { SizeLimit = 64 });

    internal sealed record GradeCommand(long ExpectedRevision, string Scope, long RootDraftId = 0, string? RelativePath = null,
        long? FileId = null, string? Category = null, string? Grade = null, string? Visibility = null,
        string? Review = null, bool Remove = false);
    private sealed record GradeRoot(long DraftId, string Path, string Identity, long Version, string? Generation, ScopeProof Proof);
    private sealed record GradeContext(MediaLibrary Library, MediaContentDraft? Draft, MediaContentDraftRule[] Rules,
        GradeRoot[] Roots, bool Incomplete, MediaActiveRootResolver Ownership);
    private sealed record GradeFile(long Id, long ItemId, string Path, long Revision, long Size, MediaAvailability Availability,
        long? RootDraftId, string? RootIdentity, long? RootVersion, string? Generation);
    private sealed record GradeSample(long FileId, string Path, MediaContentDraftPolicy.Values Before, MediaContentDraftPolicy.Values After);
    private sealed record GradePreview(string PreviewId, long LibraryId, long Revision, int IndexedFiles, int ChangedFiles,
        int HistoricalFiles, int ProposedPublicCandidates, GradeSample[] Samples, bool IsDraft = true, bool Enforced = false);
    private sealed record GradePlan(long Owner, long LibraryId, GradeCommand Command, string Fingerprint);
    private sealed record GradeConfirmation(long LibraryId, long Revision, int ChangedFiles, bool IsDraft = true, bool Enforced = false);
    private sealed record GradeAudit(GradeConfirmation Result, JsonElement? BeforeRule, JsonElement? AfterRule);
    private sealed record GradeBuild(GradePreview Preview, MediaContentDraftRule Rule, string Fingerprint, string ProofDigest);
    private sealed class GradeFault(string message) : Exception(message);

    internal static void MapContentGradeDrafts(this RouteGroupBuilder g)
    {
        g.MapGet("/libraries/{id:long}", GradeStatusAsync);
        g.MapGet("/libraries/{id:long}/files", GradeFilesAsync);
        g.MapPost("/libraries/{id:long}/preview", GradePreviewAsync);
        g.MapPost("/libraries/{id:long}/confirm", GradeConfirmAsync);
        g.MapGet("/libraries/{id:long}/projection", ProjectionStatusAsync);
        g.MapGet("/libraries/{id:long}/projection/rows", ProjectionRowsAsync);
        g.MapPost("/libraries/{id:long}/projection/preview", ProjectionPreviewAsync);
        g.MapPost("/libraries/{id:long}/projection/confirm", ProjectionConfirmAsync);
        g.MapContentPublicationLifecycle();
    }

    private static string GradeProofDigest(GradeContext context) => Digest(JsonSerializer.Serialize(new
    {
        context.Library.Id, context.Library.RootIdentity, context.Library.RootVersion, context.Library.Private,
        context.Incomplete, context.Roots
    }));

    private static bool DraftCurrent(GradeContext context) => context.Draft == null ||
        context.Draft.PrimaryIdentity == context.Library.RootIdentity && context.Draft.PrimaryVersion == context.Library.RootVersion;

    private static async Task<GradeContext?> GradeContextAsync(long id, long owner, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
        if (library == null) return null;
        var draft = await db.MediaContentDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.LibraryId == id, ct);
        var rules = await db.MediaContentDraftRules.AsNoTracking().Where(r => r.LibraryId == id).OrderBy(r => r.RuleKey)
            .Take(GradeMaxRules + 1).ToArrayAsync(ct);
        if (rules.Length > GradeMaxRules) throw new GradeFault("too many content draft rules");
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        var roots = new List<GradeRoot>();
        bool incomplete = false;
        try
        {
            if (!MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion) ||
                !ownership.OwnsForMutation(id, library.Path)) throw new InspectionFault("root_conflict");
            var root = new MediaScanRoot($"primary:{id}", library.Path, library.RootIdentity, library.RootVersion);
            var proof = InspectionMount(root, catalog, mount);
            roots.Add(new(0, library.Path, library.RootIdentity, library.RootVersion, null,
                new ScopeProof(proof.ConfigurationDigest!, proof.RuntimeDigest!)));
        }
        catch (InspectionFault) { incomplete = true; }
        var grants = await db.MediaRootPilots.AsNoTracking().Where(g => g.LibraryId == id && g.CanonicalGeneration != null)
            .OrderBy(g => g.DraftId).Take(33).ToArrayAsync(ct);
        if (grants.Length > 32) throw new GradeFault("too many additional roots");
        foreach (var grant in grants)
        {
            if (grant.OwnerId != owner || !grant.Enabled || grant.CanonicalGeneration != grant.Generation)
            { incomplete = true; continue; }
            var valid = await ResolvePilot(id, grant.DraftId, grant.Generation, owner, db, mount, ct);
            if (valid == null) { incomplete = true; continue; }
            roots.Add(new(grant.DraftId, valid.Value.Context.Draft.Path, grant.ReservationIdentity, grant.ReservationVersion,
                grant.Generation, valid.Value.Context.Scope));
        }
        return new(library, draft, rules, roots.ToArray(), incomplete, ownership);
    }

    private static bool ValidChoice(string? value, params string[] allowed) => value == null || allowed.Contains(value, StringComparer.Ordinal);
    private static bool ValidCommand(GradeCommand input) =>
        input.ExpectedRevision >= 0 && input.RootDraftId >= 0 && input.Scope is "library" or "directory" or "file" &&
        (input.Scope != "library" || input.RootDraftId == 0 && input.FileId == null && string.IsNullOrEmpty(input.RelativePath)) &&
        (input.Scope != "directory" || input.FileId == null && MediaContentDraftPolicy.ValidRelative(input.RelativePath ?? "", allowEmpty: true)) &&
        (input.Scope != "file" || input.FileId is > 0 && string.IsNullOrEmpty(input.RelativePath)) &&
        (input.Category == null || input.Category.Length is > 0 and <= 64 && input.Category.Trim() == input.Category && !input.Category.Any(char.IsControl)) &&
        ValidChoice(input.Grade, "ungraded", "ordinary", "restricted") &&
        ValidChoice(input.Visibility, "private", "public") && ValidChoice(input.Review, "pending", "approved", "rejected") &&
        (input.Remove ? input.Category == null && input.Grade == null && input.Visibility == null && input.Review == null
            : input.Category != null || input.Grade != null || input.Visibility != null || input.Review != null);

    private static string GradeKey(GradeCommand input) => Digest(JsonSerializer.Serialize(new
    {
        input.Scope, input.RootDraftId, RelativePath = input.RelativePath ?? "", input.FileId
    }));

    private static string Relative(GradeRoot root, string path) =>
        root.Path == "/" ? path[1..] : path[(root.Path.Length + 1)..];
    private static string FullPath(GradeRoot root, string relative) =>
        relative.Length == 0 ? root.Path : root.Path == "/" ? "/" + relative : root.Path + "/" + relative;
    private static MediaContentDraftPolicy.Target Target(GradeRoot root, GradeFile file) =>
        new(root.DraftId, root.Identity, root.Version, Relative(root,file.Path), file.Id, file.Revision, file.Size, root.Generation);

    // Exact source identity, path segments and usable mounted scope. This reads only indexed
    // metadata; it cannot authorize bytes and it is not a full filesystem scan.
    private static async Task<GradeFile[]> GradeFilesForRootAsync(GradeContext context, GradeRoot root, OpenListDbContext db,
        string? directory, long? fileId, string? search, CancellationToken ct)
    {
        var query = from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                    join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                    where i.LibraryId == context.Library.Id
                    select new { f, i };
        if (root.DraftId == 0)
            query = query.Where(x => x.f.SourceRootDraftId == null && x.i.SourceRootDraftId == null);
        else
            query = query.Where(x => x.f.SourceRootDraftId == root.DraftId && x.i.SourceRootDraftId == root.DraftId &&
                x.f.SourceRootIdentity == root.Identity && x.i.SourceRootIdentity == root.Identity &&
                x.f.SourceRootVersion == root.Version && x.i.SourceRootVersion == root.Version &&
                x.f.SourceRootGeneration == root.Generation && x.i.SourceRootGeneration == root.Generation);
        var full = FullPath(root, directory ?? "");
        var exactPrefix = full == "/" ? "/" : full + "/";
        var prefix = exactPrefix.ToUpperInvariant();
        query = query.Where(x => x.f.Path.StartsWith(exactPrefix) || x.f.Path.ToUpper().StartsWith(prefix));
        if (fileId.HasValue) query = query.Where(x => x.f.Id == fileId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim().ToUpperInvariant();
            query = query.Where(x => x.f.Path.ToUpper().Contains(q));
        }
        var files = await query.OrderBy(x => x.f.Id).Select(x => new GradeFile(x.f.Id,x.f.ItemId,x.f.Path,x.f.Revision,x.f.Size,
            x.f.Availability,x.f.SourceRootDraftId,x.f.SourceRootIdentity,x.f.SourceRootVersion,x.f.SourceRootGeneration))
            .Take(GradeMaxFiles+1).ToArrayAsync(ct);
        if (files.Length > GradeMaxFiles) throw new GradeFault("indexed range too large; narrow the directory or search");
        if (files.Any(f => !MediaScanRootPlan.Contains(full,f.Path) || f.Path.Equals(full,StringComparison.Ordinal) ||
            !MediaContentDraftPolicy.ValidRelative(Relative(root,f.Path)) || f.Size < 0))
            throw new GradeFault("ambiguous indexed paths; review required");
        // Primary historical rows now owned by another root never become draft targets.
        return root.DraftId == 0 ? files.Where(f=>context.Ownership.OwnsForMutation(context.Library.Id,f.Path)).ToArray() : files;
    }

    private static async Task<object> GradeStatusViewAsync(GradeContext context, OpenListDbContext db, CancellationToken ct)
    {
        var visible = context.Rules.Where(r => r.Scope == "library" || context.Roots.Any(root=>root.DraftId==r.RootDraftId)).ToArray();
        var ids = visible.Where(r=>r.Scope=="file"&&r.FileId.HasValue).Select(r=>r.FileId!.Value).Distinct().ToArray();
        var files = await (from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                           join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                           where i.LibraryId==context.Library.Id && ids.Contains(f.Id)
                           select new GradeFile(f.Id,f.ItemId,f.Path,f.Revision,f.Size,f.Availability,f.SourceRootDraftId,
                               f.SourceRootIdentity,f.SourceRootVersion,f.SourceRootGeneration)).ToDictionaryAsync(f=>f.Id,ct);
        bool NeedsReview(MediaContentDraftRule r)
        {
            if(!DraftCurrent(context))return true;
            if(r.Scope=="library")return false;
            var root=context.Roots.SingleOrDefault(x=>x.DraftId==r.RootDraftId&&x.Identity==r.RootIdentity&&x.Version==r.RootVersion);
            if(root==null)return true;
            if(r.Scope!="file")return false;
            return r.FileId==null||!files.TryGetValue(r.FileId.Value,out var file)||file.Availability==MediaAvailability.Missing||
                file.RootDraftId.GetValueOrDefault()!=root.DraftId||file.Generation!=root.Generation||
                (root.DraftId==0?!context.Ownership.OwnsForMutation(context.Library.Id,file.Path)
                    :file.RootIdentity!=root.Identity||file.RootVersion!=root.Version)||
                !MediaScanRootPlan.Contains(root.Path,file.Path)||root.Path==file.Path||
                !MediaContentDraftPolicy.SameFile(r,Target(root,file));
        }
        return new
        {
            libraryId = context.Library.Id, revision = context.Draft?.Revision ?? 0, isDraft = true, enforced = false,
            stale = !DraftCurrent(context), incomplete = context.Incomplete, maxFiles = GradeMaxFiles,
            roots = context.Roots.Select(r=>new { draftId=r.DraftId, path=r.Path }).ToArray(),
            rules = visible.Select(r=>new { ruleKey=r.RuleKey, scope=r.Scope, rootDraftId=r.RootDraftId, relativePath=r.RelativePath,
                fileId=r.FileId, category=r.Category, grade=r.Grade, visibility=r.Visibility, review=r.Review,
                needsReview=NeedsReview(r) }).ToArray(),
            hasUnverifiedRules = context.Rules.Length != visible.Length
        };
    }

    private static async Task<Resp<object>> GradeStatusAsync(long id, ClaimsPrincipal principal, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var lease=MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Resp<object>.Fail("library roots busy",409);
        try
        {
            var current=await GradeContextAsync(id,owner,db,mount,ct);
            return current==null?Resp<object>.Fail("library not found",404):Resp<object>.Ok(await GradeStatusViewAsync(current,db,ct));
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
    }

    private static async Task<Resp<object>> GradeFilesAsync(long id, long rootDraftId, int? page, string? search, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(rootDraftId<0 || search?.Length>256)return Resp<object>.Fail("invalid search",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var lease=MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Resp<object>.Fail("library roots busy",409);
        try
        {
            var current=await GradeContextAsync(id,owner,db,mount,ct);
            if(current==null)return Resp<object>.Fail("library not found",404);
            if(!DraftCurrent(current))return Resp<object>.Fail("draft root changed; review required",409);
            var root=current.Roots.SingleOrDefault(r=>r.DraftId==rootDraftId);
            if(root==null)return Resp<object>.Fail("root unavailable; review required",409);
            var files=await GradeFilesForRootAsync(current,root,db,null,null,search,ct);
            var verified=await GradeContextAsync(id,owner,db,mount,ct);
            if(verified==null||!DraftCurrent(verified)||GradeProofDigest(verified)!=GradeProofDigest(current)||
                verified.Draft?.Revision!=current.Draft?.Revision)return Resp<object>.Fail("draft source changed; reload",409);
            var live=files.Where(f=>f.Availability!=MediaAvailability.Missing).ToArray();
            var selected=Math.Clamp(page??1,1,1000);
            return Resp<object>.Ok(new {page=selected,perPage=50,total=live.Length,content=live.Skip((selected-1)*50).Take(50)
                .Select(f=>new {fileId=f.Id,path=f.Path,relativePath=Relative(root,f.Path),size=f.Size,
                    effective=MediaContentDraftPolicy.Resolve(current.Rules,Target(root,f),current.Library.Private)}).ToArray(),isDraft=true,enforced=false});
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
    }

    private static async Task<GradeBuild> BuildGradeAsync(long owner,long id,GradeCommand command,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var context=await GradeContextAsync(id,owner,db,mount,ct)??throw new GradeFault("library unavailable");
        var revision=context.Draft?.Revision??0;
        if(!DraftCurrent(context)||revision!=command.ExpectedRevision)throw new GradeFault("draft revision or root changed; review required");
        if(command.Scope=="library"&&context.Incomplete)throw new GradeFault("not every source is currently verified; use an eligible root");
        var root=context.Roots.SingleOrDefault(r=>r.DraftId==command.RootDraftId)??throw new GradeFault("root unavailable; review required");
        var key=GradeKey(command);
        var existing=context.Rules.SingleOrDefault(r=>r.RuleKey==key);
        if(command.Remove&&existing==null)throw new GradeFault("draft rule not found");
        if(existing==null&&context.Rules.Length>=GradeMaxRules)throw new GradeFault("too many content draft rules");
        var candidates=new List<(GradeRoot Root,GradeFile File)>();
        var relative=command.RelativePath??"";
        if(command.Scope=="library")
        {
            foreach(var source in context.Roots)
            {
                var files=await GradeFilesForRootAsync(context,source,db,null,null,null,ct);
                if(candidates.Count+files.Length>GradeMaxFiles)throw new GradeFault("indexed range too large; narrow the directory");
                candidates.AddRange(files.Select(f=>(source,f)));
            }
        }
        else
        {
            if(command.Scope=="directory")
            {
                var full=FullPath(root,relative);
                var mounts=await MediaRootMountCatalog.LoadAsync(db,ct);
                if(root.DraftId==0&&!context.Ownership.OwnsSubtree(id,full) || mounts.DisabledBoundary(full)!=null ||
                    !MediaCleanupService.NoLocalLink(mount,full,true)||!mount.Root.DirectoryExists(new UPath(full)))
                    throw new GradeFault("directory is unavailable or crosses root boundaries");
                if(context.Rules.Any(r=>r.Scope=="directory"&&r.RootDraftId==root.DraftId&&r.RuleKey!=key&&
                    r.RelativePath.Equals(relative,StringComparison.OrdinalIgnoreCase)))throw new GradeFault("ambiguous directory alias");
            }
            var files=await GradeFilesForRootAsync(context,root,db,command.Scope=="directory"?relative:null,command.FileId,null,ct);
            if(command.Scope=="directory"&&relative.Length>0&&files.Length==0)
                throw new GradeFault("directory has no verified indexed descendants; review required");
            if(command.Scope=="file")
            {
                if(files.Length!=1||files[0].Availability==MediaAvailability.Missing||
                    !MediaCleanupService.NoLocalLink(mount,files[0].Path,true)||!mount.Root.FileExists(new UPath(files[0].Path)))
                    throw new GradeFault("indexed file unavailable; review required");
                relative=Relative(root,files[0].Path);
            }
            candidates.AddRange(files.Select(f=>(root,f)));
        }
        var exact=command.Scope=="file"?candidates.Single().File:null;
        var rule=new MediaContentDraftRule{LibraryId=id,RuleKey=key,Scope=command.Scope,RootDraftId=root.DraftId,
            RootIdentity=root.Identity,RootVersion=root.Version,RelativePath=relative,FileId=command.FileId,
            FileRevision=exact?.Revision,FileSize=exact?.Size,FileGeneration=exact?.Generation,Category=command.Category,
            Grade=command.Grade,Visibility=command.Visibility,Review=command.Review,UpdatedBy=owner};
        var after=context.Rules.Where(r=>r.RuleKey!=key).ToList();
        if(!command.Remove)after.Add(rule);
        var samples=new List<GradeSample>();int changed=0,historical=0,publicCandidates=0;
        foreach(var (source,file) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if(file.Availability==MediaAvailability.Missing){historical++;continue;}
            var target=Target(source,file);
            var before=MediaContentDraftPolicy.Resolve(context.Rules,target,context.Library.Private);
            var proposed=MediaContentDraftPolicy.Resolve(after,target,context.Library.Private);
            if(proposed.PublicCandidate)publicCandidates++;
            if(before!=proposed)changed++;
            if(samples.Count<20)samples.Add(new(file.Id,file.Path,before,proposed));
        }
        // All current scope, revision, rules and index inputs bind the exact preview.
        // Hashing these metadata rows is not a file-content fingerprint or permission grant.
        var fingerprint=Digest(JsonSerializer.Serialize(new {id,owner,command,library=context.Library.RootIdentity,
            version=context.Library.RootVersion,context.Library.Private,rootSnapshot=context.Roots,rule,candidates=candidates.Select(c=>c.File).ToArray(),
            rules=context.Rules,revision}));
        return new(new GradePreview("",id,revision,candidates.Count-historical,changed,historical,publicCandidates,samples.ToArray()),rule,fingerprint,GradeProofDigest(context));
    }

    private static async Task<Resp<object>> GradePreviewAsync(long id, GradeCommand command, ClaimsPrincipal principal,OpenListDbContext db,
        MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(!ValidCommand(command))return Resp<object>.Fail("invalid content draft command",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        using var rootLease=MediaRootOwnershipLease.TryRead(db);
        if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
        using var libLease=MediaLibraryLease.TryAcquire(db,id);
        if(libLease==null)return Resp<object>.Fail("library busy",409);
        try
        {
            var built=await BuildGradeAsync(owner,id,command,db,mount,ct);
            var previewId=Guid.NewGuid().ToString("N");
            GradePlans.Set(previewId,new GradePlan(owner,id,command,built.Fingerprint),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
            return Resp<object>.Ok(built.Preview with{PreviewId=previewId});
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
    }

    private static async Task<Resp<object>> GradeConfirmAsync(long id,Confirmation input,ClaimsPrincipal principal,OpenListDbContext db,
        MountService mount,IOperationMaintenanceGate maintenance,CancellationToken ct)
    {
        var owner=principal.ToUser().Id;
        if(owner<=0)return Resp<object>.Fail("permission denied",403);
        if(!Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParse(input.RequestId,out var request))
            return Resp<object>.Fail("invalid request",400);
        using var permit=maintenance.TryEnterBackgroundOperation();
        if(permit==null)return Resp<object>.Fail("maintenance",409);
        await GradeGate.WaitAsync(ct);
        try
        {
            using var rootLease=MediaRootOwnershipLease.TryRead(db);
            if(rootLease==null)return Resp<object>.Fail("library roots busy",409);
            using var libLease=MediaLibraryLease.TryAcquire(db,id);
            if(libLease==null)return Resp<object>.Fail("library busy",409);
            if(!await db.MediaLibraries.AsNoTracking().AnyAsync(l=>l.Id==id,ct))return Resp<object>.Fail("library not found",404);
            var key="content-draft:"+id+":"+request.ToString("N");
            var inputDigest=GradeMarker+Digest(JsonSerializer.Serialize(new{id,input.PreviewId}));
            var receipt=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==owner&&r.RequestId==key,ct);
            if(receipt!=null)
            {
                var result=receipt.Input==inputDigest?JsonSerializer.Deserialize<GradeAudit>(receipt.Result)?.Result:null;
                return result!=null&&result.LibraryId==id?Resp<object>.Ok(result):Resp<object>.Fail("request conflict",409);
            }
            if(!GradePlans.TryGetValue<GradePlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=owner||plan.LibraryId!=id)
                return Resp<object>.Fail("draft preview expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var built=await BuildGradeAsync(owner,id,plan.Command,db,mount,ct);
            if(built.Fingerprint!=plan.Fingerprint)return Resp<object>.Fail("draft scope changed; preview again",409);
            var library=await db.MediaLibraries.AsNoTracking().SingleAsync(l=>l.Id==id,ct);
            var draft=await db.MediaContentDrafts.SingleOrDefaultAsync(d=>d.LibraryId==id,ct);
            if(draft==null){draft=new MediaContentDraft{LibraryId=id,PrimaryIdentity=library.RootIdentity,PrimaryVersion=library.RootVersion};db.MediaContentDrafts.Add(draft);}
            if(draft.Revision!=plan.Command.ExpectedRevision)return Resp<object>.Fail("draft revision changed",409);
            var previous=await db.MediaContentDraftRules.SingleOrDefaultAsync(r=>r.LibraryId==id&&r.RuleKey==built.Rule.RuleKey,ct);
            JsonElement? beforeRule=previous==null?null:JsonSerializer.SerializeToElement(previous);
            if(plan.Command.Remove){if(previous==null)return Resp<object>.Fail("draft rule removed",409);db.MediaContentDraftRules.Remove(previous);}
            else if(previous==null)db.MediaContentDraftRules.Add(built.Rule);
            else db.Entry(previous).CurrentValues.SetValues(built.Rule);
            draft.Revision++;draft.UpdatedBy=owner;draft.UpdatedAt=DateTimeOffset.UtcNow;
            var confirmation=new GradeConfirmation(id,draft.Revision,built.Preview.ChangedFiles);
            db.Add(new MediaDecision{UserId=owner,RequestId=key,Input=inputDigest,Result=JsonSerializer.Serialize(new GradeAudit(confirmation,beforeRule,plan.Command.Remove?null:JsonSerializer.SerializeToElement(built.Rule)))});
            // Revalidate the unchanged source and draft snapshot before committing.
            // At this point EF changes are tracked but not yet written.
            var final=await BuildGradeAsync(owner,id,plan.Command,db,mount,ct);
            if(final.Fingerprint!=built.Fingerprint)return Resp<object>.Fail("draft scope changed; preview again",409);
            await db.SaveChangesAsync(ct);
            var verified=await GradeContextAsync(id,owner,db,mount,ct);
            if(verified==null||verified.Draft?.Revision!=draft.Revision||GradeProofDigest(verified)!=built.ProofDigest)
                return Resp<object>.Fail("draft source changed; preview again",409);
            await tx.CommitAsync(ct);GradePlans.Remove(input.PreviewId);
            return Resp<object>.Ok(confirmation);
        }
        catch(GradeFault ex){return Resp<object>.Fail(ex.Message,409);}
        catch(DbUpdateException){return Resp<object>.Fail("draft changed; preview again",409);}
        catch(DbException){return Resp<object>.Fail("draft changed; preview again",409);}
        finally{GradeGate.Release();}
    }
}
