using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

// No production config setting, constructor is internal, and the default
// registration is disabled. Only isolated integration tests replace it.
// Initial freeze remains internal; lifecycle routes are experimental and loopback-only.
internal sealed record ContentPublicationRuntime(bool IsolatedEnabled);

internal sealed record ArtworkHint(long ItemId,string Kind,string Digest);

internal sealed record ContentReadScope(long[] ProtectedLibraries,long[] VisibleLibraries,long[] Items,long[] Files,string Digest)
{
    internal ArtworkHint[] Artwork {get;init;}=[];
    internal SidecarHint[] Sidecars {get;init;}=[];
    internal PersonArtworkHint[] PersonArtwork {get;init;}=[];
    internal SpriteHint[] Sprites {get;init;}=[];
    internal TransportHint[] Transport {get;init;}=[];
    internal LargePlaybackHint[] LargePlayback {get;init;}=[];
    internal void Apply(OpenListDbContext db)
    {
        db.FilterContentDisplay=ProtectedLibraries.Length>0;
        db.ContentProtectedLibraries=ProtectedLibraries;
        db.ContentReadableItems=Items;
        db.ContentReadableLibraries=VisibleLibraries;
        db.ContentReadableFiles=Files;
        db.ContentPosterEvidence=Artwork.Where(a=>a.Kind=="poster").ToDictionary(a=>a.ItemId,a=>a.Digest);
        db.ContentBackdropEvidence=Artwork.Where(a=>a.Kind=="backdrop").ToDictionary(a=>a.ItemId,a=>a.Digest);
        db.ContentSidecarEvidence=Sidecars.ToDictionary(a=>a.Id,a=>a.Digest);
        db.ContentSubtitleItems=Sidecars.Where(a=>a.Kind=="subtitle").Select(a=>a.ItemId).ToHashSet();
        db.ContentDanmakuItems=Sidecars.Where(a=>a.Kind=="danmaku").Select(a=>a.ItemId).ToHashSet();
        db.ContentPersonArtworkEvidence=PersonArtwork.ToDictionary(a=>a.PersonId,a=>a.Digest);
        db.ContentPersonArtworkLibraries=PersonArtwork.ToDictionary(a=>a.PersonId,a=>a.LibraryId);
        db.ContentSpriteEvidence=Sprites.ToDictionary(a=>a.FileId,a=>a.Digest);
        db.ContentTransportEvidence=Transport.ToDictionary(a=>a.FileId,a=>a.Digest);
        db.ContentTranscodeFiles=Transport.Where(a=>a.TranscodeEligible).Select(a=>a.FileId).ToHashSet();
        db.ContentHlsFiles=Transport.Where(a=>a.HlsEligible).Select(a=>a.FileId).Concat(LargePlayback.Select(a=>a.FileId)).ToHashSet();
    }
}

internal static partial class LibraryRootDraftEndpoints
{
    private const int RuntimeMaxLibraries=64;
    private const int RuntimeMaxFiles=1000; // actual file-stat proof budget in isolated rollout
    private const int RuntimeMaxRows=20000;
    private const int RuntimeMaxMetas=4096;

    private static string PublicationDigest(MediaContentPublication header,MediaContentPublishedRow[] rows)
        => Digest(JsonSerializer.Serialize(new {header.LibraryId,header.PublicationId,header.Revision,header.DraftRevision,
            header.OwnerId,header.PrimaryIdentity,header.PrimaryVersion,header.SourceProof,header.ItemCount,header.FileCount,rows}));

    private static long? SourceWriteTicks(MountService mount,string? path,long? size)
    {
        if(path==null||size==null||!MediaScanRootPlan.IsCanonicalPath(path)||
            mount.FindDriverForPath(path)?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
            !MediaCleanupService.NoLocalLink(mount,path,true))return null;
        try
        {
            var upath=new UPath(path);
            if(!mount.Root.FileExists(upath))return null;
            var entry=mount.Root.GetFileEntry(upath);
            return entry.Length==size?entry.LastWriteTime.ToUniversalTime().Ticks:null;
        }
        catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(NotSupportedException){return null;}
    }

    // Internal, initial-only freeze; explicit experiment lifecycle is separate and
    // no mutable pointer to a replaceable draft/candidate.
    internal static async Task<string?> FreezeContentPublicationAsync(long owner,long id,string projectionId,
        OpenListDbContext db,MountService mount,CancellationToken ct,bool includeTransport=false,bool includeLargePlayback=false)
    {
        if(owner<=0||!Guid.TryParseExact(projectionId,"N",out _))return null;
        using var roots=MediaRootOwnershipLease.TryWrite(db);
        if(roots==null)return null;
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return null;
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try
        {
            if(await db.MediaContentPublications.AnyAsync(p=>p.LibraryId==id,ct)||
                await db.MediaContentPublicationStates.AnyAsync(p=>p.LibraryId==id,ct)||
                await db.MediaContentPublicationHistories.AnyAsync(p=>p.LibraryId==id,ct))return null;
            var pack=await BuildPublicationPackAsync(owner,id,projectionId,null,Guid.NewGuid().ToString("N"),1,
                DateTimeOffset.UtcNow,db,mount,ct,includeTransport,includeLargePlayback);
            if(pack==null)return null;
            db.MediaContentPublications.Add(pack.Header);
            AddPublicationEvidence(db,pack);
            db.MediaContentPublicationStates.Add(new MediaContentPublicationState
            {
                LibraryId=id,Revision=1,PublicationId=pack.Header.PublicationId,Epoch=1,Active=true,
                ArchiveDigest=pack.History.ArchiveDigest,UpdatedBy=owner,UpdatedAt=pack.Header.CreatedAt
            });
            await db.SaveChangesAsync(ct);
            if(!await VerifyPublicationPackAsync(pack,db,mount,ct))return null;
            await tx.CommitAsync(ct);
            return pack.Header.PublicationId;
        }
        catch(GradeFault){return null;}
        catch(DbUpdateException){return null;}
    }

    private sealed record PublicationPack(MediaContentPublication Header,MediaContentPublishedRow[] Rows,
        MediaContentArtworkManifest? Artwork,MediaContentSidecarManifest? Sidecars,MediaContentPersonArtworkManifest? Persons,
        MediaContentSpriteManifest? Sprites,MediaContentTransportManifest? Transport,MediaContentLargePlaybackManifest? Large,
        MediaContentPublicationHistory History,MediaContentProjection Prior,ProjectionBuild Build,string MetaFingerprint);

    private static async Task<string?> PublicationMetaFingerprintAsync(OpenListDbContext db,CancellationToken ct)
    {
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        return metas.Length>RuntimeMaxMetas?null:Digest(JsonSerializer.Serialize(metas));
    }

    // Build without modifying any serving table. The caller owns the required
    // root/library lease; the final candidate and all byte proofs are rechecked
    // before committing either an initial freeze or a new immutable revision.
    private static async Task<PublicationPack?> BuildPublicationPackAsync(long owner,long id,string projectionId,long? expectedDraft,
        string publicationId,long revision,DateTimeOffset createdAt,OpenListDbContext db,MountService mount,CancellationToken ct,
        bool includeTransport,bool includeLargePlayback)
    {
        if(owner<=0||id<=0||revision<=0||!Guid.TryParseExact(projectionId,"N",out _)||
            !Guid.TryParseExact(publicationId,"N",out _))return null;
        var prior=await db.MediaContentProjections.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
        if(prior==null||prior.OwnerId!=owner||prior.ProjectionId!=projectionId||prior.FileCount>RuntimeMaxFiles||expectedDraft.HasValue&&prior.DraftRevision!=expectedDraft.Value)return null;
        var build=await BuildProjectionAsync(owner,id,prior.DraftRevision,db,mount,ct);
        if(build.Files>RuntimeMaxFiles||!await SnapshotMatchesAsync(prior,build,db,ct))return null;
        var context=await GradeContextAsync(id,owner,db,mount,ct);
        if(context==null||context.Incomplete||context.Draft?.Revision!=prior.DraftRevision)return null;
        var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==id)
            .OrderBy(i=>i.Id).Select(i=>new ProjectionItem(i.Id,i.Revision,i.Folded,i.DirectoryPath,i.SourceRootDraftId,
                i.SourceRootIdentity,i.SourceRootVersion,i.SourceRootGeneration)).Take(ProjectionMaxItems+1).ToDictionaryAsync(i=>i.Id,ct);
        var header=new MediaContentPublication{LibraryId=id,PublicationId=publicationId,Revision=revision,
            DraftRevision=prior.DraftRevision,OwnerId=owner,PrimaryIdentity=context.Library.RootIdentity,
            PrimaryVersion=context.Library.RootVersion,SourceProof=GradeProofDigest(context),CreatedAt=createdAt,
            ItemCount=build.Items,FileCount=build.Files};
        var rows=new List<MediaContentPublishedRow>(build.Rows.Length);
        foreach(var r in build.Rows)
        {
            if(!items.TryGetValue(r.ItemId,out var item)||item.Revision!=r.ItemRevision)return null;
            var row=new MediaContentPublishedRow{LibraryId=id,ItemId=r.ItemId,FileId=r.FileId,ItemRevision=r.ItemRevision,
                FileRevision=r.FileRevision,Size=r.Size,RootDraftId=r.RootDraftId,RootIdentity=r.RootIdentity,
                RootVersion=r.RootVersion,Generation=r.Generation,Path=r.Path,Audience=r.Candidate};
            if(r.FileId==0)
            {
                row.Path=item.DirectoryPath;row.RootDraftId=item.RootDraftId;row.RootIdentity=item.RootIdentity;
                row.RootVersion=item.RootVersion;row.Generation=item.Generation;
            }
            else if(row.Audience!="blocked")
            {
                row.SourceWriteTicksUtc=SourceWriteTicks(mount,row.Path,row.Size);
                if(row.SourceWriteTicksUtc==null)return null;
            }
            rows.Add(row);
        }
        var evidence=rows.ToArray();
        header.EvidenceDigest=PublicationDigest(header,evidence);
        var art=await FreezeArtworkAsync(header,evidence,context,db,mount,ct);
        var sidecars=await FreezeSidecarsAsync(header,evidence,context,db,mount,ct);
        var persons=await FreezePersonArtworkAsync(header,evidence,context,db,mount,ct);
        var sprites=await FreezeSpritesAsync(header,evidence,context,db,mount,ct);
        // Transport authority is opt-in for this exact publication,
        // independent of thumbnail settings. No old publication is amended.
        var transport=includeTransport?await FreezeTransportAsync(header,evidence,context,db,mount,ct):null;
        // The large-source evidence is separate and independently opt-in.
        var large=includeLargePlayback?await FreezeLargePlaybackAsync(header,evidence,context,db,mount,ct):null;
        var archive=JsonSerializer.Serialize(new {header,rows=evidence,artwork=art,sidecars,persons,sprites,transport,large});
        if(System.Text.Encoding.UTF8.GetByteCount(archive)>32*1024*1024)return null;
        var archiveDigest=Digest(archive);
        var history=new MediaContentPublicationHistory
        {
            LibraryId=id,Revision=header.Revision,PublicationId=header.PublicationId,OwnerId=owner,
            PublicationDigest=header.EvidenceDigest,ArchiveDigest=archiveDigest,ArchiveJson=archive,CreatedAt=header.CreatedAt
        };
        var meta=await PublicationMetaFingerprintAsync(db,ct);
        if(meta==null)return null;
        return new(header,evidence,art,sidecars,persons,sprites,transport,large,history,prior,build,meta);
    }

    private static void AddPublicationEvidence(OpenListDbContext db,PublicationPack pack)
    {
        db.MediaContentPublishedRows.AddRange(pack.Rows);
        if(pack.Artwork!=null)db.MediaContentArtworkManifests.Add(pack.Artwork);
        if(pack.Sidecars!=null)db.MediaContentSidecarManifests.Add(pack.Sidecars);
        if(pack.Persons!=null)db.MediaContentPersonArtworkManifests.Add(pack.Persons);
        if(pack.Sprites!=null)db.MediaContentSpriteManifests.Add(pack.Sprites);
        if(pack.Transport!=null)db.MediaContentTransportManifests.Add(pack.Transport);
        if(pack.Large!=null)db.MediaContentLargePlaybackManifests.Add(pack.Large);
        db.MediaContentPublicationHistories.Add(pack.History);
    }

    private static async Task<bool> VerifyPublicationPackAsync(PublicationPack pack,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var header=pack.Header;var owner=header.OwnerId;var id=header.LibraryId;var prior=pack.Prior;var build=pack.Build;
        var evidence=pack.Rows;var art=pack.Artwork;var sidecars=pack.Sidecars;var persons=pack.Persons;
        var sprites=pack.Sprites;var transport=pack.Transport;var large=pack.Large;
        var candidate=await db.MediaContentProjections.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id,ct);
        if(candidate==null||candidate.ProjectionId!=prior.ProjectionId||candidate.OwnerId!=owner||
            candidate.DraftRevision!=prior.DraftRevision)return false;
        var final=await BuildProjectionAsync(owner,id,prior.DraftRevision,db,mount,ct);
        var verified=await GradeContextAsync(id,owner,db,mount,ct);
        if(final.Fingerprint!=build.Fingerprint||verified==null||GradeProofDigest(verified)!=header.SourceProof||
            evidence.Any(r=>r.FileId!=0&&r.Audience!="blocked"&&SourceWriteTicks(mount,r.Path,r.Size)!=r.SourceWriteTicksUtc)||
            art!=null&&!await VerifyArtworkManifestSourcesAsync(art,header,mount,ct)||
            sidecars!=null&&!await VerifySidecarManifestSourcesAsync(sidecars,header,mount,ct)||
            persons!=null&&!await VerifyPersonArtworkManifestSourcesAsync(persons,header,db,mount,ct)||
            sprites!=null&&!await VerifySpriteManifestSourcesAsync(sprites,header,mount,ct)||
            transport!=null&&!await VerifyTransportManifestSourcesAsync(transport,header,mount,ct)||
            large!=null&&!await VerifyLargePlaybackManifestSourcesAsync(large,header,mount,ct))
            return false;
        return await SnapshotMatchesAsync(candidate,final,db,ct)&&await PublicationMetaFingerprintAsync(db,ct)==pack.MetaFingerprint;
    }

    private static bool AudienceAllows(string audience,User user)=>audience=="public"||
        audience=="authenticated"&&user.Id>0;

    private static bool ItemMatches(MediaContentPublishedRow row,ProjectionItem item)=>
        row.FileId==0&&row.ItemRevision==item.Revision&&row.Path==item.DirectoryPath&&
        row.RootDraftId==item.RootDraftId&&row.RootIdentity==item.RootIdentity&&row.RootVersion==item.RootVersion&&
        row.Generation==item.Generation&&!item.Folded;

    private static bool FileMatches(MediaContentPublishedRow row,GradeFile file,GradeRoot root,ProjectionItem item)=>
        row.FileId==file.Id&&row.ItemId==file.ItemId&&row.ItemRevision==item.Revision&&row.FileRevision==file.Revision&&
        row.Path==file.Path&&row.Size==file.Size&&file.Availability==MediaAvailability.Available&&
        row.RootDraftId==root.DraftId&&row.RootIdentity==root.Identity&&row.RootVersion==root.Version&&row.Generation==root.Generation&&
        (root.DraftId==0?file.RootDraftId==null&&file.RootIdentity==null&&file.RootVersion==null&&file.Generation==null:
            file.RootDraftId==root.DraftId&&file.RootIdentity==root.Identity&&file.RootVersion==root.Version&&file.Generation==root.Generation);

    // Union of durable protection markers and serving evidence: an absent
    // pointer, missing header, or inactive publication is not ordinary content.
    internal static Task<long[]> ProtectedPublicationLibraryIdsAsync(OpenListDbContext db,CancellationToken ct)
        => db.MediaContentPublications.AsNoTracking().Select(p=>p.LibraryId)
            .Union(db.MediaContentPublicationStates.AsNoTracking().Select(p=>p.LibraryId))
            .Union(db.MediaContentPublicationHistories.AsNoTracking().Select(p=>p.LibraryId))
            .OrderBy(id=>id).Take(RuntimeMaxLibraries+1).ToArrayAsync(ct);

    // Reassess the publication against the current source, indexed membership,
    // exact file stamp, library ceiling, and live resource meta ACL.
    internal static async Task<ContentReadScope> CaptureContentReadScopeAsync(User user,OpenListDbContext db,
        MountService mount,CancellationToken ct)
    {
        var pubs=await db.MediaContentPublications.AsNoTracking().OrderBy(p=>p.LibraryId).Take(RuntimeMaxLibraries+1).ToArrayAsync(ct);
        if(pubs.Length>RuntimeMaxLibraries||pubs.Sum(p=>(long)Math.Max(0,p.FileCount))>RuntimeMaxFiles||pubs.Sum(p=>(long)Math.Max(0,p.ItemCount)+Math.Max(0,p.FileCount))>RuntimeMaxRows)
            throw new InvalidOperationException("content publication scope exceeds rollout limits");
        var libs=await ProtectedPublicationLibraryIdsAsync(db,ct);
        if(libs.Length>RuntimeMaxLibraries)throw new InvalidOperationException("content protection scope exceeds rollout limits");
        if(libs.Length==0)return new(libs,[],[],[],"none");
        var states=await db.MediaContentPublicationStates.AsNoTracking().Where(s=>libs.Contains(s.LibraryId))
            .OrderBy(s=>s.LibraryId).ToArrayAsync(ct);
        var histories=await (from s in db.MediaContentPublicationStates.AsNoTracking()
                             join h in db.MediaContentPublicationHistories.AsNoTracking()
                                 on new{s.LibraryId,s.Revision} equals new{h.LibraryId,h.Revision}
                             where libs.Contains(s.LibraryId)
                             select new{h.LibraryId,h.Revision,h.PublicationId,h.OwnerId,h.PublicationDigest,h.ArchiveDigest})
            .ToDictionaryAsync(h=>h.LibraryId,ct);
        var pointers=states.ToDictionary(s=>s.LibraryId);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(metas.Length>RuntimeMaxMetas)throw new InvalidOperationException("resource ACL scope exceeds rollout limits");
        // Do not infer access from a failed meta read. This direct DB query
        // deliberately avoids FileAccessService's empty-list fault fallback.
        bool ResourceAllows(string path)=>MediaScanRootPlan.IsCanonicalPath(path)&&
            MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,path),path,null);
        if(user.Disabled||user.Id<0||(user.Id>0&&!await db.Users.AsNoTracking().AnyAsync(u=>u.Id==user.Id&&!u.Disabled,ct)))
            return new(libs,[],[],[],"denied");
        var visibleLibraries=new HashSet<long>();
        var readableItems=new HashSet<long>();
        var readableFiles=new HashSet<long>();
        var artwork=new List<ArtworkHint>();
        var sidecars=new List<SidecarHint>();
        var persons=new List<PersonArtworkHint>();
        var sprites=new List<SpriteHint>();
        var transport=new List<TransportHint>();
        var largePlayback=new List<LargePlaybackHint>();
        var personPointers=await db.MediaContentPersonArtworkManifests.AsNoTracking().AnyAsync(m=>libs.Contains(m.LibraryId),ct)
            ?await PersonArtworkPathIndexAsync(db,ct):new Dictionary<string,PersonArtworkPointer>(StringComparer.OrdinalIgnoreCase);
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        foreach(var pub in pubs)
        {
            if(!pointers.TryGetValue(pub.LibraryId,out var state)||!state.Active||state.Revoked||state.Epoch<=0||
                state.PublicationId!=pub.PublicationId||state.Revision!=pub.Revision||state.UpdatedBy<=0||
                !histories.TryGetValue(pub.LibraryId,out var history)||history.PublicationId!=pub.PublicationId||
                history.OwnerId!=pub.OwnerId||history.PublicationDigest!=pub.EvidenceDigest||
                history.ArchiveDigest.Length!=64||history.ArchiveDigest!=state.ArchiveDigest)continue;
            if(pub.OwnerId<=0||pub.PrimaryVersion<=0||pub.Revision<=0||pub.ItemCount<0||pub.FileCount<0||
                pub.ItemCount>ProjectionMaxItems||pub.FileCount>RuntimeMaxFiles)continue;
            GradeContext? context;
            try{context=await GradeContextAsync(pub.LibraryId,pub.OwnerId,db,mount,ct);}
            catch(GradeFault){continue;}
            if(context==null||context.Incomplete||context.Library.RootIdentity!=pub.PrimaryIdentity||
                context.Library.RootVersion!=pub.PrimaryVersion||GradeProofDigest(context)!=pub.SourceProof||
                (context.Library.Private&&user.Id==0)||!ResourceAllows(context.Library.Path))continue;
            var snapshot=await db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==pub.LibraryId)
                .OrderBy(r=>r.ItemId).ThenBy(r=>r.FileId).Take(pub.ItemCount+pub.FileCount+1).ToArrayAsync(ct);
            if(snapshot.Length!=pub.ItemCount+pub.FileCount||snapshot.Count(r=>r.FileId==0)!=pub.ItemCount||
                PublicationDigest(pub,snapshot)!=pub.EvidenceDigest)continue;
            var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==pub.LibraryId)
                .OrderBy(i=>i.Id).Select(i=>new ProjectionItem(i.Id,i.Revision,i.Folded,i.DirectoryPath,i.SourceRootDraftId,
                    i.SourceRootIdentity,i.SourceRootVersion,i.SourceRootGeneration)).Take(ProjectionMaxItems+1).ToArrayAsync(ct);
            if(items.Length>ProjectionMaxItems)continue;
            var files=await (from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                             join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                             where i.LibraryId==pub.LibraryId orderby f.Id
                             select new GradeFile(f.Id,f.ItemId,f.Path,f.Revision,f.Size,f.Availability,f.SourceRootDraftId,
                                 f.SourceRootIdentity,f.SourceRootVersion,f.SourceRootGeneration))
                .Take(RuntimeMaxFiles+1).ToArrayAsync(ct);
            if(files.Length>RuntimeMaxFiles)continue;
            var suppressions=await (from h in db.MediaSuppressions.AsNoTracking()
                                    join f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking() on h.FileId equals f.Id
                                    join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                                    where i.LibraryId==pub.LibraryId&&h.ItemId==i.Id
                                    select h.FileId).Take(RuntimeMaxFiles+1).ToArrayAsync(ct);
            if(suppressions.Length>RuntimeMaxFiles)continue;
            var hidden=suppressions.ToHashSet();
            var currentByItem=files.ToLookup(f=>f.ItemId);
            var frozenByItem=snapshot.ToLookup(r=>r.ItemId);
            foreach(var item in items)
            {
                var frozen=frozenByItem[item.Id].ToArray();
                var itemRow=frozen.SingleOrDefault(r=>r.FileId==0);
                if(itemRow==null||!ItemMatches(itemRow,item)||!AudienceAllows(itemRow.Audience,user)||
                    !ResourceAllows(item.DirectoryPath))continue;
                var draftId=item.RootDraftId.GetValueOrDefault();
                var source=context.Roots.SingleOrDefault(r=>r.DraftId==draftId);
                if(source==null||(draftId==0?
                    item.RootIdentity!=null||item.RootVersion!=null||item.Generation!=null||
                        !readable.AllowsOwnedMetadata(pub.LibraryId,item.DirectoryPath):
                    user.Id!=pub.OwnerId||item.RootIdentity!=source.Identity||item.RootVersion!=source.Version||
                        item.Generation!=source.Generation||!MediaScanRootPlan.Contains(source.Path,item.DirectoryPath)))continue;
                var current=currentByItem[item.Id].ToArray();
                var frozenFiles=frozen.Where(r=>r.FileId!=0).ToDictionary(r=>r.FileId);
                if(current.Length==0||current.Length!=frozenFiles.Count)continue;
                bool allowed=true;
                foreach(var file in current)
                {
                    if(!frozenFiles.TryGetValue(file.Id,out var row)||!FileMatches(row,file,source,item)||
                        !AudienceAllows(row.Audience,user)||hidden.Contains(file.Id)||!ResourceAllows(file.Path)||
                        !MediaScanRootPlan.Contains(source.Path,file.Path)||
                        (draftId==0&&!readable.AllowsOwnedFile(pub.LibraryId,file.Path))||
                        row.SourceWriteTicksUtc==null||SourceWriteTicks(mount,file.Path,file.Size)!=row.SourceWriteTicksUtc)
                    {allowed=false;break;}
                }
                if(!allowed)continue;
                visibleLibraries.Add(pub.LibraryId);
                readableItems.Add(item.Id);
                foreach(var file in current)readableFiles.Add(file.Id);
            }
            artwork.AddRange(await CaptureArtworkHintsAsync(pub,snapshot,context,user,readableItems,metas,readable,db,mount,ct));
            sidecars.AddRange(await CaptureSidecarHintsAsync(pub,snapshot,context,user,readableItems,readableFiles,metas,readable,db,mount,ct));
            persons.AddRange(await CapturePersonArtworkHintsAsync(pub,snapshot,items,context,user,readableItems,metas,readable,personPointers,db,mount,ct));
            sprites.AddRange(await CaptureSpriteHintsAsync(pub,snapshot,context,user,readableItems,readableFiles,metas,readable,db,mount,ct));
            transport.AddRange(await CaptureTransportHintsAsync(pub,snapshot,context,user,readableItems,readableFiles,metas,readable,db,mount,ct));
            largePlayback.AddRange(await CaptureLargePlaybackHintsAsync(pub,snapshot,context,user,readableItems,readableFiles,metas,readable,db,mount,ct));
        }
        var ids=readableItems.Order().ToArray();var fs=readableFiles.Order().ToArray();
        var visible=visibleLibraries.Order().ToArray();
        var art=artwork.OrderBy(a=>a.ItemId).ThenBy(a=>a.Kind,StringComparer.Ordinal).ToArray();
        var tracks=sidecars.OrderBy(a=>a.ItemId).ThenBy(a=>a.Id,StringComparer.Ordinal).ToArray();
        var personArt=persons.GroupBy(a=>a.PersonId).Where(g=>g.Count()==1).Select(g=>g.Single()).OrderBy(a=>a.PersonId).ToArray();
        var spriteHints=sprites.GroupBy(a=>a.FileId).Where(g=>g.Count()==1).Select(g=>g.Single()).OrderBy(a=>a.FileId).ToArray();
        var transportHints=transport.GroupBy(a=>a.FileId).Where(g=>g.Count()==1).Select(g=>g.Single()).OrderBy(a=>a.FileId).ToArray();
        var largeHints=largePlayback.GroupBy(a=>a.FileId).Where(g=>g.Count()==1).Select(g=>g.Single()).OrderBy(a=>a.FileId).ToArray();
        return new(libs,visible,ids,fs,Digest(JsonSerializer.Serialize(new {libs,pubs=pubs.Select(p=>new {p.LibraryId,p.PublicationId,p.EvidenceDigest}),states=states.Select(s=>new {s.LibraryId,s.PublicationId,s.Revision,s.Epoch,s.Active,s.Revoked,s.ArchiveDigest}),visible,ids,fs,art,tracks,personArt,spriteHints,transportHints,largeHints}))) {Artwork=art,Sidecars=tracks,PersonArtwork=personArt,Sprites=spriteHints,Transport=transportHints,LargePlayback=largeHints};
    }
}