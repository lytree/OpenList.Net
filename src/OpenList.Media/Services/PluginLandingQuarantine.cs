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
}