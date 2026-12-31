using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;

namespace OpenList.Infrastructure.Backup;

// A full restore replaces serving evidence, but it cannot erase the durable
// experimental publication boundary or roll a known publication backwards.
// No source file is consulted or changed here; every restored pointer is
// inactive and requires the independent activation proof.
internal sealed class PublicationRestoreGuard
{
    private const int MaxLibraries=64;
    private const int MaxRevisions=64;
    private const int MaxArchiveBytes=32*1024*1024;
    private sealed record Header(long LibraryId,string PublicationId,long Revision,long OwnerId,string EvidenceDigest);
    private sealed record State(long LibraryId,string PublicationId,long Revision,long Epoch,bool Revoked,string ArchiveDigest,long UpdatedBy);
    private sealed record History(long LibraryId,long Revision,string PublicationId,long OwnerId,string PublicationDigest,string ArchiveDigest);
    private readonly Dictionary<long,Header> _beforeHeaders;
    private readonly Dictionary<long,State> _beforeStates;
    private readonly Dictionary<(long LibraryId,long Revision),History> _beforeHistories;
    private readonly Dictionary<long,Header> _headers=[];
    private readonly Dictionary<long,State> _states=[];
    private readonly Dictionary<(long LibraryId,long Revision),History> _histories=[];
    private readonly HashSet<string> _publicationIds=new(StringComparer.Ordinal);
    private readonly HashSet<long> _protected=[];
    private readonly HashSet<long> _beforeProtected;

    private PublicationRestoreGuard(Header[] headers,State[] states,History[] histories)
    {
        _beforeHeaders=headers.ToDictionary(h=>h.LibraryId);
        _beforeStates=states.ToDictionary(s=>s.LibraryId);
        _beforeHistories=histories.ToDictionary(h=>(h.LibraryId,h.Revision));
        _beforeProtected=headers.Select(h=>h.LibraryId).Concat(states.Select(s=>s.LibraryId))
            .Concat(histories.Select(h=>h.LibraryId)).ToHashSet();
        if(_beforeProtected.Count>MaxLibraries||histories.GroupBy(h=>h.LibraryId).Any(h=>h.Count()>MaxRevisions))
            throw Rejected("Current publication history exceeds recovery limits.");
    }

    internal static async Task<PublicationRestoreGuard> CaptureAsync(OpenListDbContext db,CancellationToken ct)
    {
        var headers=await db.MediaContentPublications.AsNoTracking().Select(h=>new Header(h.LibraryId,h.PublicationId,
            h.Revision,h.OwnerId,h.EvidenceDigest)).Take(MaxLibraries+1).ToArrayAsync(ct);
        var states=await db.MediaContentPublicationStates.AsNoTracking().Select(s=>new State(s.LibraryId,s.PublicationId,
            s.Revision,s.Epoch,s.Revoked,s.ArchiveDigest,s.UpdatedBy)).Take(MaxLibraries+1).ToArrayAsync(ct);
        var histories=await db.MediaContentPublicationHistories.AsNoTracking().Select(h=>new History(h.LibraryId,h.Revision,
            h.PublicationId,h.OwnerId,h.PublicationDigest,h.ArchiveDigest)).Take(MaxLibraries*MaxRevisions+1).ToArrayAsync(ct);
        if(headers.Length>MaxLibraries||states.Length>MaxLibraries||histories.Length>MaxLibraries*MaxRevisions)
            throw Rejected("Current publication history exceeds recovery limits.");
        return new(headers,states,histories);
    }

    private static BackupException Rejected(string detail)=>new("Publication restore refused: "+detail,409);
    private static bool DigestValid(string value)=>value.Length==64&&value.All(Uri.IsHexDigit);
    private static bool IdentityValid(string value)=>Guid.TryParseExact(value,"N",out _);
    private static T Required<T>(Dictionary<string,object?> row,string key)=>
        row.GetValueOrDefault(key) is T value?value:throw Rejected("Invalid "+key+" in publication evidence.");

    private void Protect(long library)
    {
        if(library<=0||(_protected.Add(library)&&_protected.Count>MaxLibraries))
            throw Rejected("Publication library limit exceeded.");
    }

    internal void NormalizeRow(string shortName,Dictionary<string,object?> row,DateTimeOffset now)
    {
        switch(shortName.ToLowerInvariant())
        {
            case "media_content_publications":
            {
                var h=new Header(Required<long>(row,"LibraryId"),Required<string>(row,"PublicationId"),
                    Required<long>(row,"Revision"),Required<long>(row,"OwnerId"),Required<string>(row,"EvidenceDigest"));
                Protect(h.LibraryId);
                if(!_headers.TryAdd(h.LibraryId,h))throw Rejected("Duplicate publication header.");
                break;
            }
            case "media_content_publication_states":
            {
                var incoming=new State(Required<long>(row,"LibraryId"),Required<string>(row,"PublicationId"),
                    Required<long>(row,"Revision"),Required<long>(row,"Epoch"),Required<bool>(row,"Revoked"),
                    Required<string>(row,"ArchiveDigest"),Required<long>(row,"UpdatedBy"));
                Protect(incoming.LibraryId);
                if(incoming.Revision<=0||incoming.Revision>MaxRevisions||incoming.UpdatedBy<=0||incoming.Epoch<=0||
                    !IdentityValid(incoming.PublicationId)||!DigestValid(incoming.ArchiveDigest))
                    throw Rejected("Invalid restored publication pointer.");
                var old=_beforeStates.GetValueOrDefault(incoming.LibraryId);
                if(old!=null&&(old.Epoch<=0||incoming.Revision<old.Revision||
                    incoming.Revision==old.Revision&&(incoming.PublicationId!=old.PublicationId||incoming.ArchiveDigest!=old.ArchiveDigest)||
                    incoming.Revision>old.Revision&&incoming.PublicationId==old.PublicationId))
                    throw Rejected("Backup would roll back the current publication pointer.");
                var epoch=Math.Max(incoming.Epoch,old?.Epoch??0);
                if(epoch==long.MaxValue)throw Rejected("Publication epoch exhausted.");
                var revoked=incoming.Revoked||old!=null&&old.PublicationId==incoming.PublicationId&&old.Revoked||
                    old==null&&_beforeProtected.Contains(incoming.LibraryId);
                var normalized=incoming with{Epoch=epoch+1,Revoked=revoked};
                if(!_states.TryAdd(normalized.LibraryId,normalized))throw Rejected("Duplicate publication pointer.");
                row["Active"]=false;row["Revoked"]=revoked;row["Epoch"]=normalized.Epoch;row["UpdatedAt"]=now;
                break;
            }
            case "media_content_publication_histories":
            {
                var h=new History(Required<long>(row,"LibraryId"),Required<long>(row,"Revision"),
                    Required<string>(row,"PublicationId"),Required<long>(row,"OwnerId"),
                    Required<string>(row,"PublicationDigest"),Required<string>(row,"ArchiveDigest"));
                Protect(h.LibraryId);
                if(h.Revision<=0||h.Revision>MaxRevisions||h.OwnerId<=0||!IdentityValid(h.PublicationId)||
                    !DigestValid(h.PublicationDigest)||!DigestValid(h.ArchiveDigest)||!_publicationIds.Add(h.PublicationId))
                    throw Rejected("Invalid or duplicate immutable publication evidence.");
                var json=Required<string>(row,"ArchiveJson");
                if(Encoding.UTF8.GetByteCount(json)>MaxArchiveBytes||
                    !Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).Equals(h.ArchiveDigest,StringComparison.OrdinalIgnoreCase))
                    throw Rejected("Immutable publication archive hash mismatch.");
                try
                {
                    using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=32});
                    if(parsed.RootElement.ValueKind!=JsonValueKind.Object)throw Rejected("Invalid publication archive.");
                }
                catch(JsonException){throw Rejected("Invalid publication archive.");}
                var key=(h.LibraryId,h.Revision);
                if(_beforeHistories.TryGetValue(key,out var old)&&old!=h)
                    throw Rejected("Backup would replace immutable publication history.");
                if(!_histories.TryAdd(key,h)||_histories.Count>MaxLibraries*MaxRevisions)
                    throw Rejected("Publication history exceeds recovery limits.");
                break;
            }
        }
    }

    // Perform before commit, while deletes/inserts are still reversible.
    internal bool VerifyCompleted()
    {
        if(!_beforeProtected.IsSubsetOf(_protected)||
            _beforeStates.Keys.Any(id=>!_states.ContainsKey(id))||
            _beforeHistories.Any(h=>!_histories.TryGetValue(h.Key,out var current)||current!=h.Value))
            throw Rejected("Backup would remove publication protection or immutable history.");

        var latest=new Dictionary<long,History>();
        foreach(var group in _histories.Values.GroupBy(h=>h.LibraryId))
        {
            var revisions=group.OrderBy(h=>h.Revision).ToArray();
            if(revisions.Length>MaxRevisions||revisions.Where((h,i)=>h.Revision!=i+1||h.OwnerId!=revisions[0].OwnerId).Any())
                throw Rejected("Publication history is incomplete.");
            latest.Add(group.Key,revisions[^1]);
        }
        foreach(var old in _beforeHeaders.Values)
        {
            // An existing legacy header without a pointer or history is still
            // a protection marker. Never infer authorization for it on restore.
            if(_beforeStates.ContainsKey(old.LibraryId)||_beforeHistories.Keys.Any(k=>k.LibraryId==old.LibraryId))continue;
            if(!_headers.TryGetValue(old.LibraryId,out var restored)||restored!=old)
                throw Rejected("Backup would remove or replace a legacy publication marker.");
        }
        foreach(var s in _states.Values)
        {
            if(!latest.TryGetValue(s.LibraryId,out var h)||h.Revision!=s.Revision||
                h.PublicationId!=s.PublicationId||h.ArchiveDigest!=s.ArchiveDigest)
                throw Rejected("Restored pointer has no exact current archive.");
        }
        foreach(var h in _headers.Values)
        {
            if(latest.TryGetValue(h.LibraryId,out var history)&&(h.Revision!=history.Revision||
                h.PublicationId!=history.PublicationId||h.OwnerId!=history.OwnerId||h.EvidenceDigest!=history.PublicationDigest))
                throw Rejected("Restored header does not match current immutable history.");
            if(_states.TryGetValue(h.LibraryId,out var state)&&(h.PublicationId!=state.PublicationId||h.Revision!=state.Revision))
                throw Rejected("Restored header and pointer disagree.");
        }
        return _protected.Count>0;
    }
}
