using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

// Durable path quarantine precedes any future native transfer attempt. No route creates
// these claims yet. Never release them merely because the source task or target disappeared.
internal static class PluginLandingQuarantine
{
    private const string Marker="PLUGLANDPATH1:";
    internal sealed record Claim(long ActorId,long LibraryId,Guid AuthorizationId,Guid AttemptId,string TargetPath,string Sha256);
    private static string PathDigest(string path)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("plugin-landing-path-v1|"+path.ToUpperInvariant())));
    internal static Guid Key(string path)=>new(Convert.FromHexString(PathDigest(path))[..16]);
    private static bool Valid(Claim c)=>c.ActorId>0&&c.LibraryId>0&&c.AuthorizationId!=Guid.Empty&&c.AttemptId!=Guid.Empty&&
        c.TargetPath.Length is >1 and <=4096&&MediaScanRootPlan.IsCanonicalPath(c.TargetPath)&&c.Sha256.Length==64&&c.Sha256.All(Uri.IsHexDigit);
    internal static ResourceGraphReceipt Seal(Claim c,DateTimeOffset now)
    {
        if(!Valid(c))throw new ArgumentException("invalid landing path quarantine");
        return new ResourceGraphReceipt{RequestId=Key(c.TargetPath),ActorId=c.ActorId,Fingerprint=Marker+PathDigest(c.TargetPath)[..50],
            ResultJson=JsonSerializer.Serialize(c),RecordedAt=now};
    }
    private static async Task<string[]?> ClaimsAsync(OpenListDbContext db,CancellationToken ct)
    {
        var rows=await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r=>r.Fingerprint.StartsWith(Marker)).Take(10001).ToArrayAsync(ct);
        if(rows.Length>10000)return null;
        var paths=new List<string>(rows.Length);
        try
        {
            foreach(var row in rows)
            {
                var c=JsonSerializer.Deserialize<Claim>(row.ResultJson);if(c==null||!Valid(c)||row.RequestId!=Key(c.TargetPath)||row.ActorId!=c.ActorId||
                    row.Fingerprint!=Marker+PathDigest(c.TargetPath)[..50])return null;
                paths.Add(c.TargetPath);
            }
        }
        catch(Exception ex)when(ex is JsonException or ArgumentException or NullReferenceException){return null;}
        return paths.ToArray();
    }
    // Reads do not depend on an experimental consumer flag. Keep the durable claim,
    // isolated resource row and immutable admission history as independent fences.
    // A malformed/over-limit snapshot, or missing local mapping, cannot authorize bytes.
    internal static async Task<string[]?> CaptureReadPathsAsync(OpenListDbContext db,CancellationToken ct)
    {
        var claims=await ClaimsAsync(db,ct);
        if(claims==null)return null;
        var isolated=await db.Set<ResourceCatalogEntry>().AsNoTracking().Where(r=>r.Availability=="isolated_candidate" ||
            db.Set<ResourceDiscoveryCandidate>().Any(c=>c.ResourceId==r.Id&&c.Status=="isolated_pending") ||
            db.Set<ResourceLocationHistory>().Any(h=>h.ResourceId==r.Id&&h.Result=="plugin-candidate-admitted"))
            .Select(r=>r.CurrentPath).Take(10001).ToArrayAsync(ct);
        var admitted=await db.Set<ResourceLocationHistory>().AsNoTracking().Where(h=>h.Result=="plugin-candidate-admitted")
            .Select(h=>h.CurrentPath).Take(10001).ToArrayAsync(ct);
        if(isolated.Length>10000||admitted.Length>10000)return null;
        var paths=claims.Concat(isolated).Concat(admitted).Distinct(StringComparer.OrdinalIgnoreCase).Take(10001).ToArray();
        return paths.Length>10000||paths.Any(p=>string.IsNullOrWhiteSpace(p)||!MediaScanRootPlan.IsCanonicalPath(p))?null:paths;
    }

    internal static bool AllowsReadPath(string[]? paths,MountService? mount,string path)
    {
        if(paths==null||!MediaScanRootPlan.IsCanonicalPath(path))return false;
        if(paths.Length==0)return true;
        // A non-present mount cannot prove aliases are disjoint. Exact virtual overlap
        // is independent of provider, casing and currently active mount configuration.
        return mount!=null&&!paths.Any(p=>MediaRootReservations.Overlaps(p,path))&&
            !MediaRootReservations.LocalOverlap(mount,path,paths);
    }
    // Verify the exact durable keyed receipt independent of its marker or JSON. A
    // corrupt marker cannot make the corresponding ordinary read path available.
    // The caller supplies only the bounded paths about to be returned, not every
    // unrelated ledger entry. Also recapture ResourceID/history and virtual/Local paths.
    internal static async Task<HashSet<string>?> AllowedReadPathsAsync(OpenListDbContext db,MountService? mount,IEnumerable<string> input,CancellationToken ct)
    {
        var paths=input.Distinct(StringComparer.Ordinal).Take(20001).ToArray();
        if(paths.Length>20000)return null;
        var fence=await CaptureReadPathsAsync(db,ct);if(fence==null)return null;
        var candidates=paths.Where(p=>!string.IsNullOrWhiteSpace(p)&&AllowsReadPath(fence,mount,p)).ToArray();
        var sealedKeys=new HashSet<Guid>();
        foreach(var batch in candidates.Select(Key).Distinct().Chunk(256))
            sealedKeys.UnionWith(await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r=>batch.Contains(r.RequestId)).Select(r=>r.RequestId).ToArrayAsync(ct));
        return candidates.Where(p=>!sealedKeys.Contains(Key(p))).ToHashSet(StringComparer.Ordinal);
    }

    // A stale path cannot disconnect a linked MediaFile from its permanent
    // isolated ResourceID. Missing linked resource evidence also fails closed.
    internal static async Task<HashSet<long>> FilterMediaFileIdsAsync(OpenListDbContext db,IEnumerable<long> fileIds,CancellationToken ct)
    {
        var ids=fileIds.Distinct().Take(20001).ToArray();if(ids.Length>20000)return [];
        var blocked=new HashSet<long>();
        foreach(var batch in ids.Chunk(256))
        {
            var denied=await db.Set<MediaFileResourceLink>().AsNoTracking().Where(l=>batch.Contains(l.FileId)&&(
                !db.Set<ResourceCatalogEntry>().Any(r=>r.Id==l.ResourceId && db.MediaFiles.Any(f=>f.Id==l.FileId&&f.ItemId==l.ItemId&&f.Path==r.CurrentPath&&f.Size==r.Size)) ||
                db.Set<ResourceCatalogEntry>().Any(r=>r.Id==l.ResourceId&&r.Availability=="isolated_candidate") ||
                db.Set<ResourceDiscoveryCandidate>().Any(c=>c.ResourceId==l.ResourceId&&c.Status=="isolated_pending") ||
                db.Set<ResourceLocationHistory>().Any(h=>h.ResourceId==l.ResourceId&&h.Result=="plugin-candidate-admitted")))
                .Select(l=>l.FileId).ToArrayAsync(ct);
            blocked.UnionWith(denied);
        }
        return ids.Where(x=>!blocked.Contains(x)).ToHashSet();
    }

    internal static async Task<bool> AllowsReadPathAsync(OpenListDbContext db,MountService? mount,string path,CancellationToken ct)
        => (await AllowedReadPathsAsync(db,mount,[path],ct))?.Contains(path)==true;
    internal static async Task<bool> BlocksPathAsync(OpenListDbContext db,MountService mount,string path,CancellationToken ct)
    {
        if(!MediaScanRootPlan.IsCanonicalPath(path))return true;
        // Exact virtual path independent of library, mount and casing. A colliding
        // unexpected ledger entry also denies; never infer availability from corrupt data.
        if(await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(r=>r.RequestId==Key(path),ct))return true;
        var paths=await ClaimsAsync(db,ct);return paths==null||MediaRootReservations.LocalOverlap(mount,path,paths);
    }
    internal static async Task<bool> BlocksRootAsync(OpenListDbContext db,MountService? mount,string root,CancellationToken ct)
    {
        if(!MediaScanRootPlan.IsCanonicalPath(root))return true;
        var paths=await ClaimsAsync(db,ct);return paths==null||paths.Any(p=>MediaActiveRootResolver.ContainsIgnoringCase(root,p)||MediaActiveRootResolver.ContainsIgnoringCase(p,root))||
            mount!=null&&MediaRootReservations.LocalOverlap(mount,root,paths);
    }
    internal static async Task<bool> MatchesAsync(OpenListDbContext db,Claim expected,CancellationToken ct)
    {
        var seal=Seal(expected,DateTimeOffset.UnixEpoch);
        var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==seal.RequestId,ct);
        return row!=null&&row.ActorId==seal.ActorId&&row.Fingerprint==seal.Fingerprint&&row.ResultJson==seal.ResultJson;
    }
    // An isolated admission may prove its own exact claim, never an overlapping alias or corrupt ledger.
    internal static async Task<bool> MatchesExclusiveAsync(OpenListDbContext db,MountService mount,Claim expected,CancellationToken ct)
    {
        if(!await MatchesAsync(db,expected,ct))return false;
        var paths=await ClaimsAsync(db,ct);
        return paths!=null&&paths.Count(p=>p==expected.TargetPath)==1&&
            !MediaRootReservations.LocalOverlap(mount,expected.TargetPath,paths.Where(p=>p!=expected.TargetPath));
    }
    internal static async Task<bool> BlocksExactPathAsync(OpenListDbContext db,string path,CancellationToken ct)=>
        string.IsNullOrWhiteSpace(path)||!MediaScanRootPlan.IsCanonicalPath(path)||
        await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(r=>r.RequestId==Key(path),ct)||await ClaimsAsync(db,ct)==null;

    // For direct selection/links, take one bounded current claim snapshot and batched exact-key
    // lookup rather than querying once per discovered file. Mutations repeat under their leases
    // and serializable transaction; a preview's snapshot never authorizes a later write.
    internal static async Task<HashSet<string>?> AllowedPathsAsync(OpenListDbContext db,MountService mount,IEnumerable<string> input,CancellationToken ct)
    {
        var paths=input.Distinct(StringComparer.Ordinal).Take(20001).ToArray();if(paths.Length>20000)return null;
        var canonical=paths.Where(p=>!string.IsNullOrWhiteSpace(p)&&MediaScanRootPlan.IsCanonicalPath(p)).ToArray();
        var claims=await ClaimsAsync(db,ct);if(claims==null)return null;
        var sealedKeys=new HashSet<Guid>();
        foreach(var batch in canonical.Select(Key).Distinct().Chunk(256))
            sealedKeys.UnionWith(await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r=>batch.Contains(r.RequestId)).Select(r=>r.RequestId).ToArrayAsync(ct));
        return canonical.Where(p=>!sealedKeys.Contains(Key(p))&&!MediaRootReservations.LocalOverlap(mount,p,claims)).ToHashSet(StringComparer.Ordinal);
    }
}