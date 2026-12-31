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

// An already-staged synthetic artifact, registered by an isolated test host.
// No downloader, URL, client-supplied physical path or executable grant.
internal sealed record AdditionalRootIntakeFixture(string ConfigurationRevision,string CandidateId,
    string StagingDirectory,string FileName,string Sha256);
internal sealed record AdditionalRootIntakeRuntime(bool IsolatedEnabled,AdditionalRootIntakeFixture? Fixture);

internal static partial class LibraryRootDraftEndpoints
{
    private const string IntakePrefix="openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:";
    private const string IntakeMarker="additional-root-synthetic-intake-review-v1";
    private const long IntakeMaxSize=16*1024*1024;
    private const int IntakeMaxIndexed=64;
    private static readonly MemoryCache IntakePlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record IntakeCommand(string Generation,string CandidateId,string TargetName);
    private sealed record IntakeProof(string Root,string Index,string Directory,string Publication,string Meta,
        string Configuration,string SourceIdentity,string SourceSha256,long Size,string TargetPath,
        string StableRoot,string Inventory,int ExistingCount,NativeSourceSeal? TargetSeal,long? TargetFileId,long? TargetItemId);
    private enum IntakeTargetState { Absent,Observed,Indexed }
    private sealed record IntakePlan(long Owner,long LibraryId,long DraftId,IntakeCommand Command,IntakeProof Proof,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record IntakeAudit(string Marker,long Owner,long LibraryId,long DraftId,string RequestId,string Generation,
        string TicketDigest,string CandidateDigest,string TargetName,string TargetDigest,string ConfigurationDigest,
        string SourceIdentity,string SourceSha256,long Size,string RootDigest,string IndexDigest,string DirectoryDigest,
        string PublicationDigest,string MetaDigest,DateTimeOffset RecordedAt);
    private sealed record IntakeReceipt(long LibraryId,long DraftId,string RequestId,string Generation,string TargetName,long Size,
        string ContentSha256,string State,bool HistoricalOnly,bool AdmissionOnly,bool StagedFileUnchanged,
        bool WriteGrant,bool TransferQueued,bool CatalogCreated,bool PlaybackGrant,DateTimeOffset RecordedAt);

    private static void MapAdditionalRootIntake(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/intake").WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,HttpContext http)=>IntakePreviewAsync(id,draftId,http));
        group.MapPost("/confirm",(long id,long draftId,HttpContext http)=>IntakeConfirmAsync(id,draftId,http));
    }
    private static bool IntakeEnabled(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootIntakeRuntime>() is {IsolatedEnabled:true,Fixture:not null}
            &&ContentPlaybackGrantEndpoints.Local(http);
    }
    internal static bool IntakeNameValid(string? name)=>
        name is {Length:>0 and <=120}&&AdditionalRenameNameValid(name)&&char.IsAsciiLetterOrDigit(name[0])&&
        name.All(c=>char.IsAsciiLetterOrDigit(c)||c is ' ' or '-' or '_' or '.')&&
        Path.GetExtension(name).ToLowerInvariant() is ".mp4" or ".mkv" or ".webm";
    private static bool IntakeCommandValid(IntakeCommand? c)=>c!=null&&AdditionalScrapeGuid(c.Generation)&&
        AdditionalScrapeGuid(c.CandidateId)&&IntakeNameValid(c.TargetName);

    private static bool IntakeOverlapPhysical(string a,string b)
    {
        a=Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));b=Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return string.Equals(a,b,StringComparison.OrdinalIgnoreCase)||
            b.StartsWith(Path.EndsInDirectorySeparator(a)?a:a+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||
            a.StartsWith(Path.EndsInDirectorySeparator(b)?b:b+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    }
    private static string? IntakeLocalPath(MountService mount,string path)
    {
        if(!PilotLocal(mount,path)||mount.FindDriverForPath(path) is not IFileSystemLocalPath driver||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(path),out var physical)||!Path.IsPathFullyQualified(physical))return null;
        return Path.GetFullPath(physical);
    }
    private static string? IntakeDirectoryProof(string physical,string name,CancellationToken ct,bool present=false)
    {
        if(!Directory.Exists(physical))return null;
        var entries=new List<string>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var found=false;
        foreach(var entry in Directory.EnumerateFileSystemEntries(physical))
        {
            ct.ThrowIfCancellationRequested();
            if(names.Count>=4096)return null;
            var leaf=Path.GetFileName(entry);
            if(!names.Add(leaf))return null;
            var attrs=File.GetAttributes(entry);
            if(leaf.Equals(name,StringComparison.OrdinalIgnoreCase))
            {
                if(!present||found||leaf!=name||(attrs&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)return null;
                found=true;continue;
            }
            // Reject any immediately visible alias instead of following it.
            if((attrs&FileAttributes.ReparsePoint)!=0)return null;
            entries.Add(leaf+":"+((int)attrs).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return found==present&&entries.Distinct(StringComparer.OrdinalIgnoreCase).Count()==entries.Count?
            Digest(JsonSerializer.Serialize(entries.OrderBy(e=>e,StringComparer.Ordinal))):null;
    }
    // A protected or ambiguous Meta anywhere on the intended root is not
    // intake permission. This conservative first review refuses such roots,
    // even when an administrator might otherwise browse them interactively.
    private static async Task<string?> IntakeMetaAsync(OpenListDbContext db,string root,CancellationToken ct)
    {
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(metas.Length>RuntimeMaxMetas||metas.Any(m=>!MediaScanRootPlan.IsCanonicalPath(m.Path)||
            (MediaRootReservations.Overlaps(root,m.Path)&&(!string.IsNullOrEmpty(m.Password)||!string.IsNullOrEmpty(m.Hide)||
                m.WebdavPolicy!=0||m.WebdavRead!=0||m.WebdavWrite!=0||m.WebdavManagement!=0))))return null;
        return Digest(JsonSerializer.Serialize(metas.Select(m=>new{m.Id,m.Path,m.Password,m.PSub,m.Hide,m.HideSub,m.Readme,m.RSub,
            m.Header,m.HeaderSub,m.WebdavPolicy,m.WebdavRead,m.WebdavWrite,m.WebdavManagement})));
    }
    // Landing accepts only the exact indexed files plus the single admitted
    // leaf in an otherwise plain, bounded tree. No new unindexed subtree,
    // sidecar, symlink, or excluded sibling is silently treated as received.
    private static bool IntakeTreeMatches(string physical,string target,IEnumerable<string> indexed,CancellationToken ct)
    {
        var expected=indexed.Append(target).ToHashSet(StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
        var dirs=new Stack<(string Path,int Depth)>();dirs.Push((physical,0));var count=0;
        while(dirs.TryPop(out var parent))
        {
            foreach(var path in Directory.EnumerateFileSystemEntries(parent.Path))
            {
                ct.ThrowIfCancellationRequested();
                if(++count>4096)return false;
                var relative=Path.GetRelativePath(physical,path).Replace(Path.DirectorySeparatorChar,'/');
                var attrs=File.GetAttributes(path);
                if((attrs&FileAttributes.ReparsePoint)!=0||!ValidPilotRelativePath(relative))return false;
                if((attrs&FileAttributes.Directory)!=0)
                {
                    if(parent.Depth>=64||!expected.Any(e=>e.StartsWith(relative+"/",StringComparison.Ordinal)))return false;
                    dirs.Push((path,parent.Depth+1));
                }
                else if(!expected.Contains(relative)||!seen.Add(relative))return false;
            }
        }
        return seen.SetEquals(expected);
    }

    private static async Task<(MediaRootPilot Grant,PilotContext Context)?> ResolveIntakeContextAsync(long id,long draftId,
        string generation,long owner,OpenListDbContext db,MountService mount,CancellationToken ct,string? retiredGeneration)
    {
        if(retiredGeneration==null)return await ResolvePilot(id,draftId,generation,owner,db,mount,ct);
        var row=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&
            p.OwnerId==owner&&!p.Enabled&&p.Generation==retiredGeneration&&p.CanonicalGeneration==generation,ct);
        var context=await CurrentPilotContext(id,draftId,db,mount,ct);
        if(row==null||context==null)return null;
        // Normalize a detached copy solely to verify the exact previously
        // active generation in the transaction after its durable retirement.
        row.Generation=generation;row.Enabled=true;
        return PilotMatches(row,context)?(row,context):null;
    }

    private static async Task<IntakeProof?> CaptureIntakeAsync(long id,long draftId,long owner,IntakeCommand command,
        AdditionalRootIntakeFixture fixture,OpenListDbContext db,MountService mount,CancellationToken ct,
        IntakeTargetState targetState=IntakeTargetState.Absent,string? retiredGeneration=null)
    {
        if(id<=0||draftId<=0||!IntakeCommandValid(command)||fixture.CandidateId!=command.CandidateId||
            !AdditionalScrapeGuid(fixture.ConfigurationRevision)||!IntakeNameValid(fixture.FileName)||
            !AdditionalScrapeDigest(fixture.Sha256)||!Path.IsPathFullyQualified(fixture.StagingDirectory)||
            !string.Equals(Path.GetExtension(fixture.FileName),Path.GetExtension(command.TargetName),StringComparison.OrdinalIgnoreCase))return null;
        var valid=await ResolveIntakeContextAsync(id,draftId,command.Generation,owner,db,mount,ct,retiredGeneration);
        var present=targetState!=IntakeTargetState.Absent;var indexed=targetState==IntakeTargetState.Indexed;
        var max=IntakeMaxIndexed+(indexed?1:0);
        if(valid==null||valid.Value.Grant.CanonicalGeneration!=command.Generation||valid.Value.Grant.FileCount>max)return null;
        var (grant,context)=valid.Value;var root=context.Draft.Path;
        var target=root+"/"+command.TargetName;
        if(!MediaScanRootPlan.IsCanonicalPath(target)||!MediaScanRootPlan.Contains(root,target)||
            !ValidPilotRelativePath(command.TargetName)||!MediaCleanupService.NoLocalLink(mount,root,true)||
            !MediaLibraryFilter.TryCreate(context.Library.IncludeRegexes,context.Library.ExcludeRegexes,root,out var filter,out _)||
            !filter.IsIncluded(target))return null;
        var catalog=await MediaRootMountCatalog.LoadAsync(db,ct);
        if(catalog.DisabledBoundary(root)!=null||catalog.HasConfiguredChild(root)||!catalog.HasEnabledAncestor(root)||
            !mount.CanUpload(root)||!ReferenceEquals(mount.FindDriverForPath(root),mount.FindDriverForPath(target)))return null;
        var physical=IntakeLocalPath(mount,root);var targetPhysical=IntakeLocalPath(mount,target);
        var staged=Path.GetFullPath(Path.Combine(fixture.StagingDirectory,fixture.FileName));
        if(physical==null||targetPhysical==null||
            !string.Equals(Path.GetDirectoryName(targetPhysical),Path.TrimEndingDirectorySeparator(physical),
                OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||
            !string.Equals(Path.GetFileName(targetPhysical),command.TargetName,StringComparison.Ordinal)||
            IntakeOverlapPhysical(fixture.StagingDirectory,physical)||Directory.Exists(targetPhysical)||File.Exists(targetPhysical)!=present||
            present&&(!MediaCleanupService.NoLocalLink(mount,target,false)||new SeriesFolders(root,context.Library.SeriesFoldersJson).Resolve(target)!=target))return null;
        // Fixture staging must be disjoint from all mounted Local storage, not merely this library.
        foreach(var configured in catalog.Enabled)
        {
            if(mount.FindDriverForPath(configured.MountPath) is not IFileSystemLocalPath)continue;
            var mounted=IntakeLocalPath(mount,configured.MountPath);
            if(mounted==null||IntakeOverlapPhysical(fixture.StagingDirectory,mounted))return null;
        }
        var directory=IntakeDirectoryProof(physical,command.TargetName,ct,present);
        if(directory==null)return null;
        var upper=target.ToUpperInvariant();
        if(!indexed&&(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Path.ToUpper()==upper,ct)||
            await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.DirectoryPath.ToUpper()==upper,ct))||
            (await MediaDownloadTargetGuard.PendingTargetsAsync(db,ct)).Any(x=>
                MediaActiveRootResolver.ContainsIgnoringCase(x.TargetPath,target)||
                MediaActiveRootResolver.ContainsIgnoringCase(target,x.TargetPath)))return null;
        var entries=await db.MediaRootPilotFiles.AsNoTracking().Where(f=>f.DraftId==draftId).OrderBy(f=>f.Ordinal)
            .Take(max+1).ToArrayAsync(ct);
        if(entries.Length!=grant.FileCount||entries.Length>max||
            entries.Select(e=>e.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Length||
            entries.Select(e=>e.Ordinal).Distinct().Count()!=entries.Length||entries.Any(e=>e.Ordinal<=0||e.Ordinal>grant.FileCount||
                !ValidPilotRelativePath(e.RelativePath)||e.RelativePath.Equals(command.TargetName,StringComparison.OrdinalIgnoreCase)&&(!indexed||e.RelativePath!=command.TargetName)||
                e.Size<=0||e.ModifiedUtcTicks<DateTime.MinValue.Ticks||e.ModifiedUtcTicks>DateTime.MaxValue.Ticks)||
            indexed!=entries.Any(e=>e.RelativePath==command.TargetName)||present&&!IntakeTreeMatches(physical,command.TargetName,entries.Select(e=>e.RelativePath),ct))return null;
        // This bounded experiment only admits a clean, current canonical
        // catalog. It never adopts suppressed, missing, or old generation rows.
        var mediaFiles=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>f.SourceRootDraftId==draftId)
            .OrderBy(f=>f.Id).Take(max+1).ToArrayAsync(ct);
        var mediaItems=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.SourceRootDraftId==draftId)
            .OrderBy(i=>i.Id).Take(max+1).ToArrayAsync(ct);
        if(mediaFiles.Length!=entries.Length||mediaItems.Length>max||
            mediaFiles.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=mediaFiles.Length||
            mediaItems.Any(i=>i.LibraryId!=id||i.Folded||i.Revision<0||i.SourceRootGeneration!=command.Generation||
                i.SourceRootIdentity!=grant.ReservationIdentity||i.SourceRootVersion!=grant.ReservationVersion||
                !MediaScanRootPlan.IsCanonicalPath(i.DirectoryPath)||!MediaScanRootPlan.Contains(root,i.DirectoryPath)||
                !mediaFiles.Any(f=>f.ItemId==i.Id))||
            mediaFiles.Any(f=>f.Revision<0||f.Availability!=MediaAvailability.Available||f.SourceRootGeneration!=command.Generation||
                f.SourceRootIdentity!=grant.ReservationIdentity||f.SourceRootVersion!=grant.ReservationVersion||
                !mediaItems.Any(i=>i.Id==f.ItemId&&MediaScanRootPlan.Contains(i.DirectoryPath,f.Path))||
                !entries.Any(e=>root+"/"+e.RelativePath==f.Path&&e.Size==f.Size)))return null;
        MediaFile? targetFile=null;MediaItem? targetItem=null;
        if(indexed)
        {
            targetFile=mediaFiles.SingleOrDefault(f=>f.Path==target);
            targetItem=mediaItems.SingleOrDefault(i=>i.DirectoryPath==target);
            if(targetFile==null||targetItem==null||targetFile.ItemId!=targetItem.Id||targetFile.ScrapeEnabled||
                mediaFiles.Count(f=>f.ItemId==targetItem.Id)!=1||
                await db.MediaFiles.IgnoreQueryFilters().CountAsync(f=>f.Path.ToUpper()==upper,ct)!=1||
                await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.DirectoryPath.ToUpper()==upper,ct)!=1)return null;
        }
        var ids=mediaFiles.Select(f=>f.Id).ToArray();
        if(await db.MediaSuppressions.AsNoTracking().AnyAsync(s=>ids.Contains(s.FileId),ct))return null;
        var index=new List<object>(entries.Length);
        var identities=new HashSet<(string,string,string)>();var nativeByPath=new Dictionary<string,NativeSourceVersion>(StringComparer.Ordinal);
        long total=0;
        foreach(var entry in entries)
        {
            var path=root+"/"+entry.RelativePath;
            if(!MediaScanRootPlan.IsCanonicalPath(path)||entry.Size>long.MaxValue-total)return null;
            var native=AdditionalMetadataNativeProof(path,entry.Size,entry.ModifiedUtcTicks,mount);
            if(native==null||!identities.Add((native.Platform,native.Volume,native.FileId)))return null;
            total+=entry.Size;nativeByPath.Add(path,native);index.Add(new{entry.Ordinal,entry.RelativePath,entry.Size,entry.ModifiedUtcTicks,native});
        }
        if(total!=grant.Bytes)return null;
        var seal=await BoundedNativeSourceHash.CaptureAsync(staged,IntakeMaxSize,ct);
        if(seal==null||seal.Sha256!=fixture.Sha256||identities.Contains((seal.Version.Platform,seal.Version.Volume,seal.Version.FileId)))return null;
        NativeSourceSeal? targetSeal=null;
        if(present)
        {
            targetSeal=await BoundedNativeSourceHash.CaptureAsync(targetPhysical,IntakeMaxSize,ct);
            if(targetSeal==null||targetSeal.Sha256!=seal.Sha256||targetSeal.Version.Size!=seal.Version.Size||
                (targetSeal.Version.Platform,targetSeal.Version.Volume,targetSeal.Version.FileId)==(seal.Version.Platform,seal.Version.Volume,seal.Version.FileId)||
                (indexed?nativeByPath.GetValueOrDefault(target)!=targetSeal.Version:identities.Contains((targetSeal.Version.Platform,targetSeal.Version.Volume,targetSeal.Version.FileId))))return null;
        }
        var publication=await AdditionalMetadataPublicationAsync(db,id,owner,ct);
        var meta=await IntakeMetaAsync(db,root,ct);
        var current=await ResolveIntakeContextAsync(id,draftId,command.Generation,owner,db,mount,ct,retiredGeneration);
        if(publication==null||meta==null||current==null||current.Value.Grant.CanonicalGeneration!=command.Generation||
            current.Value.Context.Scope!=context.Scope||PilotContract(current.Value.Context)!=PilotContract(context)||
            Digest(JsonSerializer.Serialize(current.Value.Grant))!=Digest(JsonSerializer.Serialize(grant))||
            Digest(JsonSerializer.Serialize(current.Value.Context.State))!=Digest(JsonSerializer.Serialize(context.State))||
            IntakeDirectoryProof(physical,command.TargetName,ct,present)!=directory||!MediaCleanupService.NoLocalLink(mount,root,true)||
            present&&(!IntakeTreeMatches(physical,command.TargetName,entries.Select(e=>e.RelativePath),ct)||targetSeal==null||
                !BoundedNativeSourceHash.CurrentMatches(targetPhysical,targetSeal.Version))||
            !BoundedNativeSourceHash.CurrentMatches(staged,seal.Version))return null;
        return new(Digest(JsonSerializer.Serialize(new{context.State,context.Scope,contract=PilotContract(context),grant})),
            Digest(JsonSerializer.Serialize(new{index,mediaItems=mediaItems.Select(i=>new{i.Id,i.Revision,i.DirectoryPath,i.Status,i.UpdatedAt}),
                mediaFiles=mediaFiles.Select(f=>new{f.Id,f.ItemId,f.Revision,f.Path,f.Size,f.Availability})})),
            directory,publication,meta,Digest(JsonSerializer.Serialize(new{
                fixture.ConfigurationRevision,fixture.CandidateId,fixture.FileName,staging=Digest(fixture.StagingDirectory),fixture.Sha256})),
            Digest(JsonSerializer.Serialize(seal.Version)),seal.Sha256,seal.Version.Size,target,
            Digest(JsonSerializer.Serialize(new{context.State,context.Scope,contract=PilotContract(context),
                grant.LibraryId,grant.DraftId,grant.OwnerId,grant.ReservationIdentity,grant.ReservationVersion,
                grant.PrimaryIdentity,grant.PrimaryVersion,grant.ConfigurationDigest,grant.RuntimeDigest,grant.ContractDigest})),
            Digest(JsonSerializer.Serialize(new{
                items=mediaItems.Where(i=>i.Id!=targetItem?.Id).Select(i=>new{i.Id,i.Revision,i.DirectoryPath,i.Status,i.UpdatedAt,
                    i.Title,i.Overview,i.FieldOwnersJson,i.Provenance}),
                files=mediaFiles.Where(f=>f.Id!=targetFile?.Id).Select(f=>new{f.Id,f.ItemId,f.Revision,f.Path,f.Size,f.Availability,native=nativeByPath[f.Path]})})),
            mediaFiles.Length-(indexed?1:0),targetSeal,targetFile?.Id,targetItem?.Id);
    }
    private static string IntakeRootKey(long id,long draft)=>FormattableString.Invariant($"{IntakePrefix}{id}:{draft}:");
    private static string IntakeKey(long id,long draft,string req)=>IntakeRootKey(id,draft)+req;
    private static IntakeReceipt MakeIntakeReceipt(IntakeAudit h)=>new(h.LibraryId,h.DraftId,h.RequestId,h.Generation,h.TargetName,
        h.Size,h.SourceSha256,"reviewed_not_imported",true,true,true,false,false,false,false,h.RecordedAt);
    private static (IntakeAudit Header,IntakeReceipt Receipt)? ReadIntakeReceipt(MediaDecision row)
    {
        if(row.Id<=0||row.RequestId.Length<=100||row.Input is not {Length:>0 and <=8192}||row.Result is not {Length:>0 and <=8192})return null;
        try
        {
            var h=JsonSerializer.Deserialize<IntakeAudit>(row.Input);
            if(h==null||h.Marker!=IntakeMarker||h.Owner<=0||h.Owner!=row.UserId||h.LibraryId<=0||h.DraftId<=0||
                !AdditionalScrapeGuid(h.RequestId)||!AdditionalScrapeGuid(h.Generation)||!IntakeNameValid(h.TargetName)||
                h.Size is <=0 or >IntakeMaxSize||!AdditionalScrapeDigest(h.TicketDigest)||!AdditionalScrapeDigest(h.CandidateDigest)||
                !AdditionalScrapeDigest(h.TargetDigest)||!AdditionalScrapeDigest(h.ConfigurationDigest)||!AdditionalScrapeDigest(h.SourceIdentity)||
                !AdditionalScrapeDigest(h.SourceSha256)||!AdditionalScrapeDigest(h.RootDigest)||!AdditionalScrapeDigest(h.IndexDigest)||
                !AdditionalScrapeDigest(h.DirectoryDigest)||!AdditionalScrapeDigest(h.MetaDigest)||
                !(h.PublicationDigest=="unpublished"||AdditionalScrapeDigest(h.PublicationDigest))||
                h.RecordedAt<=DateTimeOffset.UnixEpoch||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=IntakeKey(h.LibraryId,h.DraftId,h.RequestId)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=MakeIntakeReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(JsonException){return null;}
    }

    private static async Task<IResult> IntakePreviewAsync(long id,long draftId,HttpContext http)
    {
        if(!IntakeEnabled(http))return Results.NotFound();
        var command=await LifecycleInputAsync<IntakeCommand>(http,["generation","candidateId","targetName"]);
        if(!IntakeCommandValid(command))return LifecycleFailure("invalid intake candidate",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var fixture=services.GetRequiredService<AdditionalRootIntakeRuntime>().Fixture!;
            var mount=services.GetRequiredService<MountService>();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var proof=await CaptureIntakeAsync(id,draftId,auth.Value.Actor.Id,command!,fixture,db,mount,timeout.Token);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(proof==null||fresh==null||fresh.Value.Proof!=auth.Value.Proof)return LifecycleFailure("intake source or target unavailable",409);
            var clock=services.GetRequiredService<TimeProvider>();var preview=Guid.NewGuid().ToString("N");var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            IntakePlans.Set(preview,new IntakePlan(auth.Value.Actor.Id,id,draftId,command!,proof,auth.Value.Proof,clock.GetTimestamp(),expires),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=preview,expiresAt=expires,candidateId=command!.CandidateId,targetName=command.TargetName,
                size=proof.Size,contentSha256=proof.SourceSha256,syntheticFixtureOnly=true,admissionOnly=true,writeGrant=false,
                transferQueued=false,catalogCreated=false,playbackGrant=false});
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
        {return LifecycleFailure("intake review unavailable",409);}
    }

    private static async Task<IResult> IntakeConfirmAsync(long id,long draftId,HttpContext http)
    {
        if(!IntakeEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!AdditionalScrapeGuid(input.PreviewId)||!AdditionalScrapeGuid(input.RequestId))
            return LifecycleFailure("invalid intake confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(maintenance==null)return LifecycleFailure("maintenance",409);
        await Gate.WaitAsync(ct);
        try
        {
            using var roots=MediaRootOwnershipLease.TryWrite(db);if(roots==null)return LifecycleFailure("library roots busy",409);
            using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return LifecycleFailure("library busy",409);
            var key=IntakeKey(id,draftId,input.RequestId);var ticket=Digest(input.PreviewId);
            var old=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId==key).Take(2).ToArrayAsync(ct);
            if(old.Length!=0)
            {
                var historic=old.Length==1?ReadIntakeReceipt(old[0]):null;
                var historicalAuth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(historicalAuth==null||historicalAuth.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return historic!=null&&historic.Value.Header.Owner==actor&&historic.Value.Header.TicketDigest==ticket?
                    LifecycleSuccess(new{receipt=historic.Value.Receipt,replayed=true,historicalOnly=true}):LifecycleFailure("intake history conflict",409);
            }
            if(!IntakePlans.TryGetValue<IntakePlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("intake preview expired or changed",409);
            var fixture=services.GetRequiredService<AdditionalRootIntakeRuntime>().Fixture!;var mount=services.GetRequiredService<MountService>();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(25));var token=timeout.Token;
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,token);
            if(await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.Length>100&&r.RequestId.StartsWith(IntakePrefix),token)>=4096)
                return LifecycleFailure("intake review audit limit",409);
            var proof=await CaptureIntakeAsync(id,draftId,actor,plan.Command,fixture,db,mount,token);
            if(proof==null||proof!=plan.Proof)return LifecycleFailure("intake source or target changed; preview again",409);
            var candidate=Digest(plan.Command.CandidateId);var target=Digest(proof.TargetPath.ToUpperInvariant());
            var rootKey=IntakeRootKey(id,draftId);
            var history=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId.Length>100&&r.RequestId.StartsWith(rootKey)).Take(4097).ToArrayAsync(token);
            if(history.Length>4096)return LifecycleFailure("intake history limit",409);
            foreach(var row in history)
            {
                var historic=ReadIntakeReceipt(row);
                if(historic==null||historic.Value.Header.Generation==plan.Command.Generation&&
                    (historic.Value.Header.CandidateDigest==candidate||historic.Value.Header.TargetDigest==target))
                    return LifecycleFailure("intake candidate or target already reviewed",409);
            }
            var now=clock.GetUtcNow();
            var audit=new IntakeAudit(IntakeMarker,actor,id,draftId,input.RequestId,plan.Command.Generation,ticket,candidate,
                plan.Command.TargetName,target,proof.Configuration,proof.SourceIdentity,proof.SourceSha256,proof.Size,proof.Root,
                proof.Index,proof.Directory,proof.Publication,proof.Meta,now);
            var receipt=MakeIntakeReceipt(audit);
            var decision=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(audit),Result=JsonSerializer.Serialize(receipt),CreatedAt=now};
            db.Add(decision);await db.SaveChangesAsync(token);
            var saved=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.Id==decision.Id,token);
            var verified=await CaptureIntakeAsync(id,draftId,actor,plan.Command,fixture,db,mount,token);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(saved==null||ReadIntakeReceipt(saved)?.Header!=audit||verified!=proof||fresh==null||fresh.Value.Proof!=plan.Auth||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))return LifecycleFailure("intake evidence changed",409);
            await tx.CommitAsync(token);IntakePlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException or OperationCanceledException)
        {return LifecycleFailure("intake review unavailable",409);}
        finally{Gate.Release();}
    }
}
