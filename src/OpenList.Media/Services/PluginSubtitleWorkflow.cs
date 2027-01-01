using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Subtitle;
using SdkCandidate = OpenList.Plugin.Subtitle.SubtitleCandidate;

namespace OpenList.Media.Services;

public sealed record PluginSubtitleOffer(string Ticket,string Language,string Format,string Version,int? Season,int? Episode,long? Size);
public sealed record PluginSubtitleVerification(string Format,string Language,string Sha256,string ContentBase64,string FileName);

/// <summary>Exact selected authorized media file -> plugin subtitle search -> one-use verified private candidate.
/// This path never writes the library, changes a graph, or revives legacy filename guessing.</summary>
public sealed class PluginSubtitleWorkflow(OpenListDbContext db,IMediaLibraryService libraries,MountService? mounts,PluginHost host,
    string providerId,string instanceId,string sessionId)
{
    private sealed record Selection(long ItemId,long FileId,long? LibraryScope,long ItemRevision,long FileRevision,Guid? UnitId,long UnitRevision,
        long LinkRevision,string PathDigest,SubtitleSearchRequest Request);
    private sealed record Lease(long Actor,string Session,Selection Selection,string PluginId,string Version,long SettingsRevision,
        string ProviderId,string InstanceId,SdkCandidate Candidate,DateTimeOffset Expires);
    private sealed class TicketStore
    {
        public readonly object Gate=new();
        public readonly Dictionary<string,Lease> Leases=new(StringComparer.Ordinal);
    }
    private static readonly ConditionalWeakTable<PluginHost,TicketStore> Stores=new();
    private static readonly TimeSpan Lifetime=TimeSpan.FromMinutes(5);

    private async Task<Selection?> ResolveAsync(long itemId,long fileId,string language,User user,CancellationToken ct)
    {
        if(user.Id<=0 || user.Disabled || !Guid.TryParseExact(sessionId,"N",out _) || itemId<=0 || fileId<=0 ||
           !await db.Users.AsNoTracking().AnyAsync(x=>x.Id==user.Id&&!x.Disabled,ct))return null;
        // Bind the exact library view as well as the file. A different library scope must not
        // redeem this ticket even if the same account separately has access in that library.
        var libraryScope=(libraries as MediaLibraryService)?.GraphLibraryId;
        if(libraryScope is <=0)return null;
        var item=await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==itemId,ct);
        if(item is null || await db.Set<MediaWorkOwnership>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId&&x.Archived,ct) || item.AdditionalReadOnly || db.FilterContentDisplay && db.ContentProtectedLibraries.Contains(item.LibraryId))return null;
        // Existing authorization is authoritative, including graph scope filtering when enabled.
        // Metadata visibility alone is insufficient for a selected actual file.
        var visible=await libraries.ListItemFilesAsync(itemId,user,ct);
        var permitted=visible.Code==200?visible.Data?.SingleOrDefault(x=>x.Id==fileId):null;
        if(permitted is null || permitted.Availability!=MediaAvailability.Available || string.IsNullOrWhiteSpace(permitted.Path))return null;
        var file=await db.MediaFiles.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==fileId && x.ItemId==itemId,ct);
        if(file is null || file.Availability!=MediaAvailability.Available || file.SourceRootDraftId.HasValue || file.Path!=permitted.Path)return null;
        var readable=await MediaRootReadScope.CaptureAsync(db,mounts,ct);
        if(!readable.AllowsOwnedFile(item.LibraryId,file.Path)||!await PluginLandingQuarantine.AllowsReadPathAsync(db,mounts,file.Path,ct))return null;
        var link=await db.Set<MediaFileResourceLink>().AsNoTracking().SingleOrDefaultAsync(x=>x.FileId==fileId,ct);
        MediaPlaybackUnit? unit=null;
        if(link is not null)
        {
            if(link.ItemId!=itemId)return null;
            unit=await db.Set<MediaPlaybackUnit>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==link.UnitId && x.ItemId==itemId,ct);
            var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==link.ResourceId,ct);
            if(unit is null || resource is null || resource.CurrentPath!=file.Path || resource.Availability=="missing")return null;
        }
        var season=unit?.Season??(link is null?permitted.Season:null);
        var episode=unit?.Episode??(link is null?permitted.Episode:null);
        if(season.HasValue!=episode.HasValue || item.Type==MediaLibraryType.TvShow && (!season.HasValue||!episode.HasValue))return null;
        var search=new SubtitleSearchRequest("work:"+itemId,(unit is null?"legacy-file:"+fileId:"unit:"+unit.Id.ToString("N")),
            item.Title,language,season,episode,file.DurationSeconds is >0?TimeSpan.FromSeconds(file.DurationSeconds.Value):null);
        var pathDigest=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.Path)));
        return new(itemId,fileId,libraryScope,item.Revision,file.Revision,unit?.Id,unit?.Revision??0,link?.Revision??0,pathDigest,search);
    }

    private (PluginSubtitleProvider Provider,long Revision)? CurrentProvider()
    {
        if(!host.TryGetSubtitleProvider(providerId,out var provider))return null;
        return (provider,host.SettingsStore.GetRevision(provider.PluginId,instanceId));
    }

    public bool IsConfigured() {try{return CurrentProvider() is not null;}catch(PluginHostException){return false;}}

    public async Task<bool> IsAvailableAsync(long itemId,long fileId,User user,CancellationToken ct=default)
    {
        try{return CurrentProvider() is not null && await ResolveAsync(itemId,fileId,"und",user,ct) is not null;}
        catch(PluginHostException){return false;}
    }

    public async Task<Resp<IReadOnlyList<PluginSubtitleOffer>>> SearchAsync(long itemId,long fileId,string language,User user,CancellationToken ct=default)
    {
        try
        {
            var selection=await ResolveAsync(itemId,fileId,language,user,ct);
            var current=CurrentProvider();
            if(selection is null||current is null)return Resp<IReadOnlyList<PluginSubtitleOffer>>.Fail("subtitle source unavailable",RespCodes.NotFound);
            var (provider,revision)=current.Value;
            var result=await provider.SearchAsync(instanceId,selection.Request,ct);
            if(selection!=await ResolveAsync(itemId,fileId,language,user,ct) || CurrentProvider() is not { } fresh ||
               fresh.Provider.PluginId!=provider.PluginId||fresh.Provider.PluginVersion!=provider.PluginVersion||fresh.Revision!=revision)
                return Resp<IReadOnlyList<PluginSubtitleOffer>>.Fail("subtitle source changed",RespCodes.Conflict);
            var store=Stores.GetValue(host,_=>new TicketStore());
            var offers=new List<PluginSubtitleOffer>();
            lock(store.Gate)
            {
                var now=DateTimeOffset.UtcNow;
                foreach(var key in store.Leases.Where(kv=>kv.Value.Expires<=now).Select(kv=>kv.Key).ToArray())store.Leases.Remove(key);
                foreach(var candidate in result.Candidates.Take(50))
                {
                    if(store.Leases.Count>=1000)break;
                    var ticket=Guid.NewGuid().ToString("N");
                    var lease=new Lease(user.Id,sessionId,selection,provider.PluginId,provider.PluginVersion,revision,
                        providerId,instanceId,candidate,now+Lifetime);
                    store.Leases.Add(ticket,lease);
                    offers.Add(new(ticket,candidate.Language,Format(candidate.Format),candidate.Version,candidate.Season,candidate.Episode,candidate.Size));
                }
            }
            return Resp<IReadOnlyList<PluginSubtitleOffer>>.Ok(offers);
        }
        catch(PluginException){return Resp<IReadOnlyList<PluginSubtitleOffer>>.Fail("subtitle provider unavailable",502);}
        catch(PluginHostException){return Resp<IReadOnlyList<PluginSubtitleOffer>>.Fail("subtitle provider unavailable",503);}
    }

    public async Task<Resp<PluginSubtitleVerification>> VerifyAsync(long itemId,long fileId,string ticket,User user,CancellationToken ct=default)
    {
        if(!Guid.TryParseExact(ticket,"N",out _))return Resp<PluginSubtitleVerification>.Fail("subtitle candidate unavailable",RespCodes.NotFound);
        var store=Stores.GetValue(host,_=>new TicketStore());
        Lease lease;
        lock(store.Gate)
        {
            if(!store.Leases.TryGetValue(ticket,out var found)||found.Actor!=user.Id||found.Session!=sessionId||found.Selection.ItemId!=itemId||
                found.Selection.FileId!=fileId||found.ProviderId!=providerId||found.InstanceId!=instanceId||found.Expires<=DateTimeOffset.UtcNow)
                return Resp<PluginSubtitleVerification>.Fail("subtitle candidate unavailable",RespCodes.NotFound);
            lease=found;
            store.Leases.Remove(ticket); // Never repeat an external provider fetch from this reviewed ticket.
        }
        try
        {
            var language=lease.Selection.Request.Language;
            var selection=await ResolveAsync(itemId,fileId,language,user,ct);
            var current=CurrentProvider();
            if(selection!=lease.Selection||current is null||!Matches(current.Value,lease))
                return Resp<PluginSubtitleVerification>.Fail("subtitle source changed",RespCodes.Conflict);
            var verified=await current.Value.Provider.DownloadAsync(instanceId,new(selection.Request,lease.Candidate,2*1024*1024),ct);
            if(selection!=await ResolveAsync(itemId,fileId,language,user,ct)||CurrentProvider() is not { } fresh||!Matches(fresh,lease))
                return Resp<PluginSubtitleVerification>.Fail("subtitle source changed",RespCodes.Conflict);
            var ext=Format(verified.Candidate.Format);
            // Return a verified user-owned candidate only. The existing sidecar file is never overwritten.
            return Resp<PluginSubtitleVerification>.Ok(new(ext,verified.Candidate.Language,
                Convert.ToHexString(SHA256.HashData(verified.Content.Span)),Convert.ToBase64String(verified.Content.Span),
                "subtitle."+verified.Candidate.Language+"."+ext));
        }
        catch(PluginException){return Resp<PluginSubtitleVerification>.Fail("subtitle provider unavailable",502);}
        catch(PluginHostException){return Resp<PluginSubtitleVerification>.Fail("subtitle provider unavailable",503);}
    }
    private static bool Matches((PluginSubtitleProvider Provider,long Revision) current,Lease lease)=>
        current.Provider.PluginId==lease.PluginId&&current.Provider.PluginVersion==lease.Version&&current.Revision==lease.SettingsRevision;
    private static string Format(SubtitleFormat format)=>format switch{SubtitleFormat.Srt=>"srt",SubtitleFormat.Ass=>"ass",SubtitleFormat.WebVtt=>"vtt",_=>throw PluginErrors.InvalidRequest("Subtitle format unavailable.")};
}