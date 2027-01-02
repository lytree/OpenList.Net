using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// No configuration switch or general user entitlement. A dedicated isolated
// acceptance host must explicitly designate its own current administrator.
internal sealed record StandaloneWorkRuntime(bool IsolatedEnabled,long AdminUserId=0);
internal sealed record StandaloneWorkInput(string? Title,MediaLibraryType Type,string? OriginalTitle=null,int? Year=null,string? Overview=null);
internal sealed record StandaloneWorkConfirm(Guid PreviewId,Guid RequestId);
internal sealed record StandaloneWorkResult(long ItemId,long LibraryId,long Revision,string Title,MediaLibraryType Type,string? OriginalTitle,int? Year,string? Overview,DateTimeOffset CreatedAt);
internal sealed record StandaloneLibrarySnapshot(long Id,string Name,MediaLibraryType Type,long CreatedBy,string RootIdentity,long RootVersion,DateTimeOffset UpdatedAt,int? ProfileRevision);
internal sealed record StandaloneWorkPlan(StandaloneLibrarySnapshot Library,StandaloneWorkInput Metadata,long Actor,ContentPlaybackAuthProof Auth,DateTimeOffset ExpiresAt,long StartStamp);
internal sealed class StandaloneWorkPlanStore : IDisposable
{
    private readonly MemoryCache plans=new(new MemoryCacheOptions{SizeLimit=64});
    internal void Set(Guid id,StandaloneWorkPlan plan,TimeSpan lifetime)=>plans.Set(id,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(lifetime));
    internal StandaloneWorkPlan? Get(Guid id)=>plans.Get<StandaloneWorkPlan>(id);
    internal void Remove(Guid id)=>plans.Remove(id);
    public void Dispose()=>plans.Dispose();
}

internal static partial class StandaloneWorkEndpoints
{
    private const string Operation="standalone_metadata_create";
    private static readonly TimeSpan Lifetime=TimeSpan.FromMinutes(5);
    internal static void MapStandaloneWorks(this RouteGroupBuilder manage)
    {
        var group=manage.MapGroup("/standalone-works").WithMetadata(new DisableCorsAttribute());
        group.MapGet("/capability",CapabilityAsync);
        group.MapGet("/libraries",LibrariesAsync);
        group.MapGet("/libraries/{libraryId:long}",ListAsync);
        group.MapPost("/libraries/{libraryId:long}/preview",PreviewAsync);
        group.MapPost("/libraries/{libraryId:long}/confirm",ConfirmAsync);
        MapStandaloneManualMetadata(group);
        MapStandalonePosterRead(group);
    }

    private static Resp<object> Fail(string reason,int code=409)=>Resp<object>.Fail(reason,code);
    private static Resp<object> Ok(object value)=>Resp<object>.Ok(value);
    private static void NoCache(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
    }
    private static async Task<(User Actor,ContentPlaybackAuthProof Proof)?> AdminAsync(HttpContext http,OpenListDbContext db)
    {
        var runtime=http.RequestServices.GetRequiredService<StandaloneWorkRuntime>();
        if(!runtime.IsolatedEnabled||runtime.AdminUserId<=0||!ContentPlaybackGrantEndpoints.Local(http))return null;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        return auth is {} current&&current.Actor.Id==runtime.AdminUserId&&current.Actor.IsAdmin()?current:null;
    }
    private static IQueryable<MediaLibrary> OwnedLibraries(OpenListDbContext db,long actor)=>
        db.MediaLibraries.AsNoTracking().Where(l=>l.CreatedBy==actor&&l.Private&&
            !db.Set<LibraryProfile>().Any(p=>p.LibraryId==l.Id&&p.Offline)&&
            !db.MediaContentPublications.Any(x=>x.LibraryId==l.Id)&&!db.MediaContentPublicationStates.Any(x=>x.LibraryId==l.Id)&&
            !db.MediaContentPublicationHistories.Any(x=>x.LibraryId==l.Id)&&!db.MediaContentDrafts.Any(x=>x.LibraryId==l.Id));
    private static Task<StandaloneLibrarySnapshot?> LibraryAsync(OpenListDbContext db,long actor,long library,CancellationToken ct)=>
        OwnedLibraries(db,actor).Where(l=>l.Id==library).Select(l=>new StandaloneLibrarySnapshot(l.Id,l.Name,l.Type,l.CreatedBy,l.RootIdentity,l.RootVersion,l.UpdatedAt,db.Set<LibraryProfile>().Where(p=>p.LibraryId==l.Id).Select(p=>(int?)p.Revision).SingleOrDefault())).SingleOrDefaultAsync(ct);
    private static bool Compatible(MediaLibraryType library,MediaLibraryType work)=>
        work is MediaLibraryType.Movie or MediaLibraryType.TvShow or MediaLibraryType.Code && (library==MediaLibraryType.Mixed||library==work);
    private static StandaloneWorkInput? Normalize(StandaloneWorkInput i)
    {
        var title=i.Title?.Trim();var original=i.OriginalTitle?.Trim();var overview=i.Overview?.Trim();
        if(string.IsNullOrWhiteSpace(title)||title.Length>200||original?.Length>200||overview?.Length>4000||
           title.Any(char.IsControl)||original?.Any(char.IsControl)==true||overview?.Any(c=>char.IsControl(c)&&c is not '\r' and not '\n' and not '\t')==true||
           i.Year is <1800 or >2100||i.Type is not (MediaLibraryType.Movie or MediaLibraryType.TvShow or MediaLibraryType.Code))return null;
        var normalized=i with {Title=title,OriginalTitle=string.IsNullOrEmpty(original)?null:original,Overview=string.IsNullOrEmpty(overview)?null:overview};
        return JsonSerializer.Serialize(normalized).Length<=6500?normalized:null;
    }
    private static StandaloneWorkResult Result(MediaItem i)=>new(i.Id,i.LibraryId,i.Revision,i.Title,i.Type,i.OriginalTitle,i.Year,i.Overview,i.CreatedAt);
    internal static IQueryable<MediaItem> VisibleAdminWorks(OpenListDbContext db,long library)=>db.MediaItems.IgnoreQueryFilters().AsNoTracking()
        .Where(i=>i.LibraryId==library&&i.WorkOrigin==MediaWorkOrigin.Standalone&&i.DirectoryPath==null&&i.SourceRootDraftId==null&&i.SourceRootIdentity==null&&i.SourceRootVersion==null&&i.SourceRootGeneration==null&&
            db.Set<MediaWorkOwnership>().Any(o=>o.ItemId==i.Id&&o.PrimaryLibraryId==library&&!o.Archived)&&
            db.Set<MediaLibraryItemLink>().Any(m=>m.ItemId==i.Id&&m.LibraryId==library&&m.Status=="included")&&
            !db.Set<MediaLibraryItemLink>().Any(m=>m.ItemId==i.Id&&m.LibraryId!=library)&&
            !db.MediaFiles.IgnoreQueryFilters().Any(f=>f.ItemId==i.Id)&&!db.Set<MediaPlaybackUnit>().Any(u=>u.ItemId==i.Id)&&
            !db.Set<MediaFileResourceLink>().Any(f=>f.ItemId==i.Id)&&!db.Set<MediaLibrarySourceLink>().Any(f=>f.ItemId==i.Id));
    private static async Task<Resp<object>> CapabilityAsync(HttpContext http,OpenListDbContext db)
    {NoCache(http);var enabled=await AdminAsync(http,db)!=null;return Ok(new {enabled,isolatedOnly=true,manualMetadataEnabled=enabled&&http.RequestServices.GetRequiredService<PrimaryMetadataRuntime>().IsolatedEnabled});}
    private static async Task<Resp<object>> LibrariesAsync(HttpContext http,OpenListDbContext db,long? afterId=null)
    {
        NoCache(http);var auth=await AdminAsync(http,db);if(auth==null)return Fail("standalone_work_closed",403);
        if(afterId is <0)return Fail("invalid cursor",400);
        var items=await OwnedLibraries(db,auth.Value.Actor.Id).Where(l=>l.Id>(afterId??0)).OrderBy(l=>l.Id)
            .Select(l=>new {l.Id,l.Name,l.Type}).Take(101).ToListAsync(http.RequestAborted);
        return Ok(new {libraries=items.Take(100),nextAfterId=items.Count>100?(long?)items[99].Id:null});
    }
    private static async Task<Resp<object>> ListAsync(long libraryId,HttpContext http,OpenListDbContext db,long? afterId=null)
    {
        NoCache(http);var auth=await AdminAsync(http,db);if(auth==null)return Fail("standalone_work_closed",403);
        var ct=http.RequestAborted;if(afterId is <0)return Fail("invalid cursor",400);
        var library=await LibraryAsync(db,auth.Value.Actor.Id,libraryId,ct);if(library==null)return Fail("standalone_library_unavailable",404);
        var rows=await VisibleAdminWorks(db,libraryId).Where(i=>i.Id>(afterId??0)).OrderBy(i=>i.Id).Take(101).ToListAsync(ct);
        if(await LibraryAsync(db,auth.Value.Actor.Id,libraryId,ct)!=library||(await AdminAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("standalone_scope_changed");
        return Ok(new {works=rows.Take(100).Select(Result),nextAfterId=rows.Count>100?(long?)rows[99].Id:null});
    }
    private static async Task<Resp<object>> PreviewAsync(long libraryId,StandaloneWorkInput input,HttpContext http,OpenListDbContext db,StandaloneWorkPlanStore plans,TimeProvider clock)
    {
        NoCache(http);var auth=await AdminAsync(http,db);if(auth==null)return Fail("standalone_work_closed",403);
        var metadata=Normalize(input);if(metadata==null||libraryId<=0)return Fail("standalone_metadata_invalid",400);
        var ct=http.RequestAborted;var library=await LibraryAsync(db,auth.Value.Actor.Id,libraryId,ct);
        if(library==null||!Compatible(library.Type,metadata.Type))return Fail("standalone_library_unavailable",404);
        if((await AdminAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("standalone_scope_changed");
        var id=Guid.NewGuid();var expires=clock.GetUtcNow().Add(Lifetime);
        plans.Set(id,new(library,metadata,auth.Value.Actor.Id,auth.Value.Proof,expires,clock.GetTimestamp()),Lifetime);
        return Ok(new {previewId=id,expiresAt=expires,libraryId,libraryName=library.Name,metadata,origin="standalone",directoryPath=(string?)null,fileCount=0,playbackGrant=false});
    }
    private static async Task<Resp<object>> ConfirmAsync(long libraryId,StandaloneWorkConfirm input,HttpContext http,OpenListDbContext db,StandaloneWorkPlanStore plans,TimeProvider clock,IOperationMaintenanceGate gate)
    {
        NoCache(http);var auth=await AdminAsync(http,db);if(auth==null)return Fail("standalone_work_closed",403);
        if(libraryId<=0||input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty)return Fail("standalone_metadata_invalid",400);
        var ct=http.RequestAborted;var actor=auth.Value.Actor.Id;
        var binding=new GraphReceiptBinding(input.PreviewId,auth.Value.Proof.TokenDigest,auth.Value.Proof.ActorDigest,Operation,libraryId);
        try
        {
            var replay=await new ResourceGraphFoundation(db).ReplayApiReceiptAsync<StandaloneWorkResult>(input.RequestId,actor,binding,ct);
            if(replay!=null)
            {
                var library=await LibraryAsync(db,actor,libraryId,ct);
                var item=await VisibleAdminWorks(db,libraryId).SingleOrDefaultAsync(i=>i.Id==replay.ItemId,ct);
                return library!=null&&replay.LibraryId==libraryId&&item!=null&&Result(item)==replay&&(await AdminAsync(http,db))?.Proof==auth.Value.Proof
                    ?Ok(new {result=replay,origin="standalone",directoryPath=(string?)null,fileCount=0,playbackGrant=false}):Fail("standalone_receipt_review_required");
            }
        }
        catch(Exception ex) when(ex is InvalidOperationException or JsonException){return Fail("standalone_request_conflict");}
        var plan=plans.Get(input.PreviewId);
        if(plan==null||plan.Library.Id!=libraryId||plan.Actor!=actor||plan.Auth!=auth.Value.Proof||clock.GetUtcNow()>=plan.ExpiresAt||
            clock.GetTimestamp()<plan.StartStamp||clock.GetElapsedTime(plan.StartStamp)>=Lifetime)return Fail("standalone_preview_changed");
        using var permit=gate.TryEnterBackgroundOperation();using var rootLease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var libraryLease=rootLease==null?null:MediaLibraryLease.TryAcquire(db,libraryId);
        if(libraryLease==null)return Fail("standalone_busy",503);
        try
        {
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            // Serialize competing confirmations under current library lease. Recheck
            // receipt inside the transaction before a second insert is possible.
            var existing=await new ResourceGraphFoundation(db).ReplayApiReceiptAsync<StandaloneWorkResult>(input.RequestId,actor,binding,ct);
            if(existing!=null)return Fail("standalone_retry_same_request",503);
            if(await LibraryAsync(db,actor,libraryId,ct)!=plan.Library||(await AdminAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("standalone_scope_changed");
            // A different RequestId must not re-consume an already committed preview,
            // including the small interval between commit and in-memory cache removal.
            var previewMarker=input.PreviewId.ToString();
            if(await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.ResultJson.Contains(previewMarker),ct))return Fail("standalone_preview_changed");
            var i=plan.Metadata;var item=MediaItem.NewStandaloneMetadata(libraryId,i.Type,i.Title!,i.OriginalTitle,i.Year,i.Overview,clock.GetUtcNow());
            db.Add(item);await db.SaveChangesAsync(ct);
            if(item.Id<=0||await HasPriorItemHistoryAsync(db,item.Id,ct))return Fail("standalone_identity_history_conflict");
            db.Add(new MediaWorkOwnership{ItemId=item.Id,PrimaryLibraryId=libraryId});
            db.Add(new MediaLibraryItemLink{ItemId=item.Id,LibraryId=libraryId,Status="included"});
            // Record the exact persisted result, not an in-memory timestamp
            // with precision the relational provider may not preserve.
            // Keep the current-work replay comparison strict and fail closed
            // if the just-inserted standalone identity cannot be read back.
            var persisted=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x=>
                x.Id==item.Id&&x.LibraryId==libraryId&&x.WorkOrigin==MediaWorkOrigin.Standalone&&
                x.DirectoryPath==null&&x.Revision==1,ct);
            var result=Result(persisted);
            db.Add(new ResourceGraphReceipt{RequestId=input.RequestId,ActorId=actor,
                Fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {binding,plan.Metadata,plan.Library}))),
                ResultJson=JsonSerializer.Serialize(new GraphReceiptEnvelope<StandaloneWorkResult>(binding,result)),RecordedAt=clock.GetUtcNow()});
            if((await AdminAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("standalone_scope_changed");
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);plans.Remove(input.PreviewId);
            return Ok(new {result,origin="standalone",directoryPath=(string?)null,fileCount=0,playbackGrant=false});
        }
        catch(Exception ex) when(ex is DbException or DbUpdateException or InvalidOperationException or JsonException)
        {return Fail("standalone_outcome_unknown_retry_same_request",503);}
    }
    private static async Task<bool> HasPriorItemHistoryAsync(OpenListDbContext db,long id,CancellationToken ct)
    {
        // Query every mapped historical ItemId column, including orphan rows and
        // inactive data hidden by ordinary EF filters. The model supplies table and
        // column identifiers; the generated id is a bound parameter, never SQL.
        var conn=db.Database.GetDbConnection();var tx=db.Database.CurrentTransaction!.GetDbTransaction();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        static string Quote(string x)=>"\""+x.Replace("\"","\"\"")+"\"";
        foreach(var entity in db.Model.GetEntityTypes())
        {
            var table=entity.GetTableName();var schema=entity.GetSchema();var property=entity.FindProperty("ItemId");
            if(table==null||property==null||(Nullable.GetUnderlyingType(property.ClrType)??property.ClrType)!=typeof(long))continue;
            var column=property.GetColumnName(StoreObjectIdentifier.Table(table,schema));if(column==null)continue;
            var qualified=schema==null?Quote(table):Quote(schema)+"."+Quote(table);
            if(!seen.Add(qualified+"."+column))continue;
            await using var command=conn.CreateCommand();command.Transaction=tx;
            command.CommandText=$"SELECT 1 FROM {qualified} WHERE {Quote(column)}=@item LIMIT 1;";
            var parameter=command.CreateParameter();parameter.ParameterName="@item";parameter.Value=id;command.Parameters.Add(parameter);
            if(await command.ExecuteScalarAsync(ct)!=null)return true;
        }
        // Legacy receipts may outlive their rows. Search the compact historical
        // JSON only for the generated id, then inspect exact Result.ItemId values.
        var n=id.ToString(CultureInfo.InvariantCulture);var marker="\"ItemId\":"+n;
        var receipts=await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r=>r.ResultJson.Contains(marker+",")||r.ResultJson.Contains(marker+"}"))
            .Select(r=>r.ResultJson).ToListAsync(ct);
        foreach(var json in receipts)
        {
            using var doc=JsonDocument.Parse(json);var node=doc.RootElement.TryGetProperty("Result",out var result)?result:doc.RootElement;
            if(ContainsItem(node,id))return true;
        }
        return false;
    }
    private static bool ContainsItem(JsonElement node,long id)=>node.ValueKind switch
    {
        JsonValueKind.Object=>node.EnumerateObject().Any(p=>(p.NameEquals("ItemId")&&p.Value.ValueKind==JsonValueKind.Number&&p.Value.TryGetInt64(out var n)&&n==id)||ContainsItem(p.Value,id)),
        JsonValueKind.Array=>node.EnumerateArray().Any(x=>ContainsItem(x,id)),_=>false
    };
}
