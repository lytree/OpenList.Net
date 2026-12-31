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

internal sealed record PersonArtworkHint(long PersonId,long LibraryId,long ItemId,long CreditId,string Digest);

internal static partial class LibraryRootDraftEndpoints
{
    private const int PersonArtworkMaxCredits=4096,PersonArtworkMaxPointers=8192;
    private sealed record PersonArtworkEvidence(long PersonId,long CreditId,string Name,string? TmdbId,
        DateTimeOffset PersonUpdatedAt,string Role,string? Character,int Order,ArtworkEvidence Art);
    private sealed class PersonArtworkCredit
    {
        public long PersonId {get;init;}
        public long CreditId {get;init;}
        public long ItemId {get;init;}
        public string Name {get;init;}="";
        public string? TmdbId {get;init;}
        public DateTimeOffset PersonUpdatedAt {get;init;}
        public string? Path {get;init;}
        public long? MergedIntoId {get;init;}
        public string Role {get;init;}="";
        public string? Character {get;init;}
        public int Order {get;init;}
    }

    private static string PersonArtworkDigest(MediaContentPublication pub,string json)
        => Digest(JsonSerializer.Serialize(new {pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,version=1,json}));

    private static IQueryable<PersonArtworkCredit> PersonArtworkCredits(OpenListDbContext db)
        => from r in db.MediaItemPersons.AsNoTracking()
           join p in db.MediaPersons.AsNoTracking() on r.PersonId equals p.Id
           where p.ProfilePath!=null && p.MergedIntoId==null
           select new PersonArtworkCredit{PersonId=p.Id,CreditId=r.Id,ItemId=r.ItemId,Name=p.Name,TmdbId=p.TmdbId,
               PersonUpdatedAt=p.UpdatedAt,Path=p.ProfilePath,MergedIntoId=p.MergedIntoId,Role=r.Role,Character=r.Character,Order=r.Order};

    private static bool PersonArtworkPathAllowed(PersonArtworkCredit credit,MediaContentPublishedRow item,GradeRoot source,
        IReadOnlyDictionary<string,int> directoryCounts,MountService mount,MediaRootReadScope readable,GradeContext context)
    {
        var path=credit.Path;
        var root=source.Path;
        var ownKey=source.DraftId==0?$"primary:{item.LibraryId}":$"reservation:{source.DraftId}";
        var otherRoots=context.Ownership.Snapshot().Where(r=>r.LibraryId!=item.LibraryId||r.Key!=ownKey).Select(r=>r.Path).ToArray();
        if(credit.MergedIntoId!=null||credit.ItemId!=item.ItemId||credit.PersonId<=0||item.Path==null||path==null||path.Length>8192||
            !MediaScanRootPlan.IsCanonicalPath(path)||path.Contains(':')||path.Contains('\\')||
            !MediaScanRootPlan.Contains(root,path)||source.DraftId==0&&!readable.AllowsOwnedFile(item.LibraryId,path)||
            otherRoots.Any(r=>!MediaScanRootPlan.IsCanonicalPath(r)||MediaActiveRootResolver.ContainsIgnoringCase(r,path)))return false;
        var dir=MediaNaming.SidecarDirectory(item.Path,root);
        if(ParentOfArtwork(path)!=dir)return false;
        var stem=Path.GetFileNameWithoutExtension(path);
        var itemName=ArtworkItemName(item.Path);
        var personId=credit.PersonId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Numeric identity is strongest. Exact name is useful for imported NFO
        // portraits, but only within an unambiguous item directory or with the
        // item stem; never reinterpret generic cover/backdrop filenames.
        var name=credit.Name;
        bool namedPerson=name.Length is >0 and <=128 && name==name.Trim() &&
            !name.Any(c=>c is '/' or '\\' or ':' or '\0' || char.IsControl(c)) &&
            name is not "." and not ".." &&
            !new[]{"poster","cover","folder","backdrop","fanart","thumb","thumbnail","banner","logo","clearart"}.Contains(name,StringComparer.OrdinalIgnoreCase);
        bool itemNamed=directoryCounts.GetValueOrDefault(ArtworkBindingKey(dir,item.Path))==1&&
            (stem.Equals(itemName+"-person-"+personId,StringComparison.OrdinalIgnoreCase)||
             namedPerson&&stem.Equals(itemName+"-person-"+name,StringComparison.OrdinalIgnoreCase));
        bool dedicated=dir==item.Path&&dir!=root&&directoryCounts.GetValueOrDefault(dir)==1&&
            (stem.Equals("person-"+personId,StringComparison.OrdinalIgnoreCase)||
             namedPerson&&(stem.Equals("person-"+name,StringComparison.OrdinalIgnoreCase)||stem.Equals(name,StringComparison.OrdinalIgnoreCase)));
        var driver=mount.FindDriverForPath(path);
        return (itemNamed||dedicated)&&driver?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver"&&
            ReferenceEquals(driver,mount.FindDriverForPath(root))&&MediaCleanupService.NoLocalLink(mount,path,true)&&
            !MediaRootReservations.LocalOverlap(mount,path,otherRoots);
    }

    private sealed record PersonArtworkPointer(long Id,string Path);
    // SQLite lower() and PostgreSQL collations differ for Unicode. Do not
    // mistake SQL case-folding for path equality. Load one bounded set of
    // active global pointers and reject shared names with OrdinalIgnoreCase.
    // When we cannot prove uniqueness within the budget, grant no avatars.
    private static async Task<Dictionary<string,PersonArtworkPointer>> PersonArtworkPathIndexAsync(OpenListDbContext db,CancellationToken ct)
    {
        var owners=await db.MediaPersons.AsNoTracking().Where(p=>p.MergedIntoId==null&&p.ProfilePath!=null&&p.ProfilePath.StartsWith("/")&&p.ProfilePath.Length<=8192)
            .OrderBy(p=>p.Id).Select(p=>new {p.Id,p.ProfilePath}).Take(PersonArtworkMaxPointers+1).ToArrayAsync(ct);
        if(owners.Length>PersonArtworkMaxPointers)return new(StringComparer.OrdinalIgnoreCase);
        return owners.GroupBy(p=>p.ProfilePath!,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()==1)
            .Select(g=>g.Single()).ToDictionary(o=>o.ProfilePath!,o=>new PersonArtworkPointer(o.Id,o.ProfilePath!),StringComparer.OrdinalIgnoreCase);
    }

    private static bool UniquePersonArtworkPath(IReadOnlyDictionary<string,PersonArtworkPointer> pointers,PersonArtworkCredit credit)
        =>credit.Path!=null&&pointers.TryGetValue(credit.Path,out var pointer)&&pointer.Id==credit.PersonId&&pointer.Path==credit.Path;

    private static PersonArtworkEvidence[]? ParsePersonArtworkManifest(MediaContentPersonArtworkManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson.Length>ArtworkMaxJson||manifest.EvidenceDigest!=PersonArtworkDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<PersonArtworkEvidence[]>(manifest.EvidenceJson);
            if(rows==null||rows.Length>ArtworkMaxCount||rows.Any(r=>r==null||r.PersonId<=0||r.CreditId<=0||r.Name==null||
                r.Role==null||r.Art==null||r.Art.ItemId<=0||r.Art.Kind!="person"||r.Art.Path==null||r.Art.Size<=0||
                r.Art.Size>MediaImages.MaxBytes||r.Art.Hash==null||r.Art.Hash.Length!=64||
                r.Art.ContentType is not ("image/png" or "image/jpeg"))||
                rows.Sum(r=>r.Art.Size)>ArtworkMaxTotal||rows.Select(r=>r.PersonId).Distinct().Count()!=rows.Length||
                rows.Select(r=>r.Art.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=rows.Length)return null;
            return rows;
        }
        catch(JsonException){return null;}
    }

    private static async Task<MediaContentPersonArtworkManifest?> FreezePersonArtworkAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] evidence,GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        if(owner==null)return null;
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(metas.Length>RuntimeMaxMetas)return null;
        var items=evidence.Where(r=>r.FileId==0&&r.Path!=null).ToDictionary(r=>r.ItemId);
        var files=evidence.Where(r=>r.FileId!=0).ToLookup(r=>r.ItemId);
        var eligible=items.Values.Where(i=>i.Audience!="blocked"&&files[i.ItemId].Any()&&!files[i.ItemId].Any(f=>f.Audience=="blocked")).Select(i=>i.ItemId).ToArray();
        if(eligible.Length==0)return null;
        var dirs=context.Roots.ToDictionary(r=>r.DraftId,r=>ArtworkBindingCounts(items.Values.Where(i=>i.RootDraftId.GetValueOrDefault()==r.DraftId),r.Path));
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var credits=await PersonArtworkCredits(db).Where(c=>eligible.Contains(c.ItemId)).OrderBy(c=>c.PersonId).ThenBy(c=>c.CreditId)
            .Take(PersonArtworkMaxCredits+1).ToArrayAsync(ct);
        if(credits.Length>PersonArtworkMaxCredits)return null;
        var pointers=await PersonArtworkPathIndexAsync(db,ct);
        if(pointers.Count==0)return null;
        var rows=new List<PersonArtworkEvidence>();
        long budget=ArtworkMaxTotal;
        int attempts=0;
        foreach(var group in credits.GroupBy(c=>c.PersonId))
        {
            if(rows.Count>=ArtworkMaxCount||budget<=0||attempts>=ArtworkMaxCount*2)break;
            var candidates=new List<(PersonArtworkCredit Credit,MediaContentPublishedRow Item)>();
            foreach(var c in group)
            {
                var item=items[c.ItemId];
                var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
                if(source==null||!PersonArtworkPathAllowed(c,item,source,dirs[source.DraftId],mount,readable,context)||
                    !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,c.Path!),c.Path!,null))continue;
                candidates.Add((c,item));
            }
            // Multiple roles on one item are allowed; multiple qualifying
            // item sources for a global pointer are ambiguous, so reject them.
            if(candidates.Count==0||candidates.Select(c=>c.Item.ItemId).Distinct().Count()!=1)continue;
            var (credit,row)=candidates[0];
            attempts++;
            if(!UniquePersonArtworkPath(pointers,credit))continue;
            long length;
            try{length=mount.Root.GetFileEntry(new UPath(credit.Path!)).Length;}
            catch(Exception ex) when(ex is not OperationCanceledException){continue;}
            if(length<=0||length>MediaImages.MaxBytes||length>budget)continue;
            budget-=length;
            var read=await ReadArtworkAsync(row.ItemId,row.ItemRevision,"person",credit.Path!,mount,ct,length);
            if(read==null)continue;
            rows.Add(new(credit.PersonId,credit.CreditId,credit.Name,credit.TmdbId,credit.PersonUpdatedAt,
                credit.Role,credit.Character,credit.Order,read.Value.Proof));
        }
        if(rows.Count==0)return null;
        // Directory names differing only by case are never independent evidence.
        var unique=rows.GroupBy(r=>r.Art.Path,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()==1).Select(g=>g.Single()).ToArray();
        if(unique.Length==0)return null;
        var json=JsonSerializer.Serialize(unique);
        return json.Length>ArtworkMaxJson?null:new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,
            EvidenceJson=json,EvidenceDigest=PersonArtworkDigest(pub,json)};
    }

    private static bool PersonArtworkCreditMatches(PersonArtworkEvidence row,PersonArtworkCredit c)
        =>row.PersonId==c.PersonId&&row.CreditId==c.CreditId&&row.Art.ItemId==c.ItemId&&row.Name==c.Name&&
          row.TmdbId==c.TmdbId&&row.PersonUpdatedAt==c.PersonUpdatedAt&&row.Role==c.Role&&row.Character==c.Character&&
          row.Order==c.Order&&row.Art.Path==c.Path&&c.MergedIntoId==null;

    private static async Task<bool> VerifyPersonArtworkManifestSourcesAsync(MediaContentPersonArtworkManifest manifest,
        MediaContentPublication pub,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var rows=ParsePersonArtworkManifest(manifest,pub);
        if(rows==null)return false;
        var pointers=await PersonArtworkPathIndexAsync(db,ct);
        foreach(var row in rows)
        {
            var credit=await PersonArtworkCredits(db).SingleOrDefaultAsync(c=>c.CreditId==row.CreditId,ct);
            if(credit==null||!PersonArtworkCreditMatches(row,credit)||!UniquePersonArtworkPath(pointers,credit))return false;
            var read=await ReadArtworkAsync(row.Art.ItemId,row.Art.ItemRevision,"person",row.Art.Path,mount,ct);
            if(read==null||read.Value.Proof!=row.Art)return false;
        }
        return true;
    }

    private static async Task<PersonArtworkHint[]> CapturePersonArtworkHintsAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] snapshot,ProjectionItem[] currentItems,GradeContext context,User user,HashSet<long> readableItems,
        Meta[] metas,MediaRootReadScope readable,IReadOnlyDictionary<string,PersonArtworkPointer> pointers,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(pointers.Count==0)return [];
        try
        {
            var manifest=await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParsePersonArtworkManifest(manifest,pub)?.Where(r=>readableItems.Contains(r.Art.ItemId)).ToArray();
            if(rows==null||rows.Length==0)return [];
            var ids=rows.Select(r=>r.CreditId).ToArray();
            var credits=await PersonArtworkCredits(db).Where(c=>ids.Contains(c.CreditId)).ToDictionaryAsync(c=>c.CreditId,ct);
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            // New/changed items can introduce directory ambiguity after publication.
            var dirs=context.Roots.ToDictionary(r=>r.DraftId,r=>ArtworkBindingCounts(currentItems.Where(i=>i.RootDraftId.GetValueOrDefault()==r.DraftId)
                .Select(i=>new MediaContentPublishedRow{Path=i.DirectoryPath}),r.Path));
            var hints=new List<PersonArtworkHint>();
            foreach(var row in rows)
            {
                if(!items.TryGetValue(row.Art.ItemId,out var item)||!credits.TryGetValue(row.CreditId,out var credit)||
                    !PersonArtworkCreditMatches(row,credit)||row.Art.ItemRevision!=item.ItemRevision)continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!PersonArtworkPathAllowed(credit,item,source,dirs[source.DraftId],mount,readable,context)||
                    !MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Art.Path),row.Art.Path,null)||
                    SourceWriteTicks(mount,row.Art.Path,row.Art.Size)!=row.Art.WriteTicksUtc||
                    !UniquePersonArtworkPath(pointers,credit))continue;
                hints.Add(new(row.PersonId,pub.LibraryId,row.Art.ItemId,row.CreditId,manifest.EvidenceDigest));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return [];}
    }

    internal static async Task<IResult> ServePublishedPersonArtworkAsync(long personId,OpenListDbContext db,MountService mount,HttpContext http)
    {
        var ct=http.RequestAborted;
        if(!db.ContentPersonArtworkEvidence.TryGetValue(personId,out var expectedManifest)||
            !db.ContentPersonArtworkLibraries.TryGetValue(personId,out var libraryId))return Results.NotFound();
        try
        {
            // No legacy image service/URL redirect and no caller-supplied path.
            if(!await MediaEndpoints.VerifyContentReadBeforeBytesAsync(http))return Results.NotFound();
            var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==libraryId,ct);
            var manifest=await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==libraryId,ct);
            if(pub==null||manifest==null||manifest.EvidenceDigest!=expectedManifest)return Results.NotFound();
            var record=ParsePersonArtworkManifest(manifest,pub)?.SingleOrDefault(r=>r.PersonId==personId);
            if(record==null||!db.ContentReadableItems.Contains(record.Art.ItemId))return Results.NotFound();
            var read=await ReadArtworkAsync(record.Art.ItemId,record.Art.ItemRevision,"person",record.Art.Path,mount,ct);
            if(read==null||read.Value.Proof!=record.Art||!await MediaEndpoints.VerifyContentReadBeforeBytesAsync(http))return Results.NotFound();
            var credit=await PersonArtworkCredits(db).SingleOrDefaultAsync(c=>c.CreditId==record.CreditId,ct);
            var current=await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==libraryId,ct);
            if(credit==null||!PersonArtworkCreditMatches(record,credit)||current==null||current.EvidenceJson!=manifest.EvidenceJson||
                current.EvidenceDigest!=manifest.EvidenceDigest||current.PublicationId!=manifest.PublicationId)return Results.NotFound();
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers.XContentTypeOptions="nosniff";
            return Results.File(read.Value.Bytes,record.Art.ContentType);
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return Results.NotFound();}
    }
}
