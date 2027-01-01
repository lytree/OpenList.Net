using System.IdentityModel.Tokens.Jwt;
using System.Globalization;
using System.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Infrastructure.Transcode;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Narrow experimental consumer, intentionally separate from the ordinary media
// group (a capability isn't a logged-in JWT principal). Every action has its
// own gate, fresh actor, exact bounded publication evidence and root lease.
internal static class ContentPlaybackGrantEndpoints
{
    internal const string Prefix="/api/media/playback/protected";
    internal const string GrantHeader="X-OpenList-Playback-Grant";
    internal static readonly SemaphoreSlim SourceBudget=new(2);
    internal static readonly SemaphoreSlim TranscodeBudget=new(1);
    private sealed record CodeRequest(string Code);
    private sealed record RevokeRequest(string Token);
    private sealed record DirectGrant(string Url,DateTimeOffset ExpiresAt);
    private sealed record MpvGrant(long ItemId,long FileId,string Url,string Token,DateTimeOffset ExpiresAt);

    internal static void MapProtectedPlayback(this IEndpointRouteBuilder app)
    {
        var group=app.MapGroup(Prefix).WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute());
        group.MapPost("/direct",(PlaybackSelection request,HttpContext http)=>IssueAsync(http,request,ContentPlaybackGrantKind.DirectStream)).RequireAuthorization();
        group.MapPost("/transcode",(PlaybackSelection request,HttpContext http)=>IssueTranscodeAsync(http,request)).RequireAuthorization();
        group.MapPost("/hls",(PlaybackSelection request,HttpContext http)=>IssueTranscodeAsync(http,request,hls:true)).RequireAuthorization();
        group.MapPost("/mpv/request",(PlaybackSelection request,HttpContext http)=>IssueAsync(http,request,ContentPlaybackGrantKind.MpvHandoff)).RequireAuthorization();
        group.MapPost("/mpv/consume",(CodeRequest request,HttpContext http)=>ConsumeAsync(http,request.Code)).RequireAuthorization();
        group.MapPost("/revoke",(RevokeRequest request,HttpContext http)=>RevokeAsync(http,request.Token)).RequireAuthorization();
        group.MapMethods("/direct-stream",["GET","HEAD"],(Delegate)((HttpContext http)=>StreamAsync(http,ContentPlaybackGrantKind.DirectStream))).AllowAnonymous();
        group.MapMethods("/transcode-stream",["GET","HEAD"],(Delegate)((HttpContext http)=>StreamAsync(http,ContentPlaybackGrantKind.TranscodeStream))).AllowAnonymous();
        group.MapMethods("/hls/{part}",["GET","HEAD"],(Delegate)((string part,HttpContext http)=>StreamAsync(http,ContentPlaybackGrantKind.HlsStream,part))).AllowAnonymous();
        group.MapMethods("/mpv-stream",["GET","HEAD"],(Delegate)((HttpContext http)=>StreamAsync(http,ContentPlaybackGrantKind.ManagedStream))).AllowAnonymous();
    }

    internal static bool Local(HttpContext http)
    {
        // Do not accept external or browser cross-origin use even when a
        // capability is leaked. Explicit loopback Host + socket + same-origin.
        if(http.Connection.RemoteIpAddress is not { } address||!IPAddress.IsLoopback(address)||
            http.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]")||
            http.Request.Headers["Sec-Fetch-Site"].ToString()=="cross-site")return false;
        var origin=http.Request.Headers.Origin;
        if(origin.Count==0)return true;
        if(origin.Count!=1||!Uri.TryCreate(origin.ToString(),UriKind.Absolute,out var uri)||!uri.IsLoopback||
            !Uri.TryCreate($"{http.Request.Scheme}://{http.Request.Host}",UriKind.Absolute,out var own))return false;
        return uri.AbsolutePath=="/"&&uri.Query.Length==0&&uri.Fragment.Length==0&&uri.UserInfo.Length==0&&
            uri.GetLeftPart(UriPartial.Authority)==own.GetLeftPart(UriPartial.Authority);
    }

    private static bool Enabled(HttpContext http)=>
        http.RequestServices.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled&&Local(http);

    private static void PrivateResponse(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        http.Response.Headers["Cross-Origin-Resource-Policy"]="same-origin";
    }

    internal static string ActorDigest(User actor)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor.Id,actor.Username,actor.PasswordHash,actor.Disabled,actor.UpdatedAt,
            actor.TwoFactorEnabled,actor.AllowLdap,actor.SsoID
        })));

    private static bool SessionAlive(HttpContext http,User actor,ContentPlaybackAuthProof session)
    {
        var services=http.RequestServices;
        var now=services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return actor.Id>0&&!actor.Disabled&&actorDigestMatches()&&session.ValidFromUtc<=now&&session.ValidToUtc>now&&
            !services.GetRequiredService<RevokedTokenRegistry>().IsFingerprintRevoked(session.TokenDigest)&&
            !services.GetRequiredService<UserTokenCutoffRegistry>().IsStale(actor.Id,session.ValidFromUtc)&&
            !services.GetRequiredService<GlobalTokenEpoch>().IsStale(session.ValidFromUtc);
        bool actorDigestMatches()=>ActorDigest(actor)==session.ActorDigest;
    }

    private static async Task<User?> LoadActorAsync(OpenListDbContext db,long id,CancellationToken ct)=>
        id<=0?null:await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==id&&!u.Disabled,ct);

    internal static async Task<(User Actor,ContentPlaybackAuthProof Proof)?> AuthenticatedAsync(HttpContext http,OpenListDbContext db)
    {
        if(!http.User.IsAuthenticated()||http.User.UserId() is not { } id||
            http.Request.Headers.Authorization.Count!=1||http.Request.Query.ContainsKey("access_token"))return null;
        var header=http.Request.Headers.Authorization.ToString();
        var token=header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)?header[7..]:header;
        if(token.Length is <1 or >8192)return null;
        // Validate exactly the authenticated header again before reading any claims.
        var ct=http.RequestAborted;
        if(await http.RequestServices.GetRequiredService<IAuthService>().ValidateTokenAsync(token,ct)!=id)return null;
        var parsed=new JwtSecurityTokenHandler().ReadJwtToken(token);
        var actor=await LoadActorAsync(db,id,ct);
        if(actor==null)return null;
        var proof=new ContentPlaybackAuthProof(RevokedTokenRegistry.Fingerprint(token),ActorDigest(actor),parsed.ValidFrom,parsed.ValidTo);
        return SessionAlive(http,actor,proof)?(actor,proof):null;
    }

    private static async Task<(ContentPlaybackBinding Binding,LibraryRootDraftEndpoints.TransportEvidence Evidence,byte[] Bytes)?> ReadVerifiedAsync(
        HttpContext http,OpenListDbContext db,MountService mount,User actor,ContentPlaybackAuthProof session,
        ContentPlaybackAuthProof? origin,long item,long file,ContentPlaybackBinding? required=null)
    {
        if(!SessionAlive(http,actor,session)||origin!=null&&!SessionAlive(http,actor,origin))return null;
        var ct=http.RequestAborted;
        var proof=await LibraryRootDraftEndpoints.ResolveTransportAsync(actor,item,file,db,mount,ct);
        if(proof==null||required!=null&&proof.Value.Binding!=required)return null;
        var bytes=await LibraryRootDraftEndpoints.ReadTransportSourceAsync(proof.Value.Evidence,mount,ct);
        if(bytes==null)return null;
        // Re-load actor and scope independently after consuming bytes, then
        // serve only the authorized byte snapshot (not a newly opened VFS path).
        var fresh=await LoadActorAsync(db,actor.Id,ct);
        if(fresh==null||!SessionAlive(http,fresh,session)||origin!=null&&!SessionAlive(http,fresh,origin))return null;
        var after=await LibraryRootDraftEndpoints.ResolveTransportAsync(fresh,item,file,db,mount,ct);
        if(after==null||after.Value.Binding!=proof.Value.Binding||after.Value.Evidence!=proof.Value.Evidence)return null;
        return (proof.Value.Binding,proof.Value.Evidence,bytes);
    }

    private static async Task<IResult> IssueAsync(HttpContext http,PlaybackSelection request,ContentPlaybackGrantKind kind)
    {
        PrivateResponse(http);
        if(!Enabled(http)||request.ItemId<=0||request.FileId<=0)return Results.NotFound();
        var services=http.RequestServices;var ct=http.RequestAborted;
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null||!await SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
        try
        {
            var auth=await AuthenticatedAsync(http,db);
            if(auth==null)return Results.NotFound();
            var snapshot=await ReadVerifiedAsync(http,db,mount,auth.Value.Actor,auth.Value.Proof,null,request.ItemId,request.FileId);
            if(snapshot==null)return Results.NotFound();
            var ttl=kind==ContentPlaybackGrantKind.MpvHandoff?TimeSpan.FromSeconds(60):TimeSpan.FromMinutes(5);
            var token=store.Create(kind,snapshot.Value.Binding,ttl,auth.Value.Proof);
            if(token==null)return Results.StatusCode(429);
            if(kind==ContentPlaybackGrantKind.MpvHandoff)return Results.Ok(Resp<string>.Ok(token));
            var grant=store.FindStream(token,ContentPlaybackGrantKind.DirectStream);
            if(grant==null)return Results.NotFound();
            return Results.Ok(Resp<DirectGrant>.Ok(new(Prefix+"/direct-stream?grant="+token,grant.ExpiresAt)));
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return Results.NotFound();}
        finally{SourceBudget.Release();}
    }

    internal static bool TranscodeAllowed(LibraryRootDraftEndpoints.TransportEvidence evidence,MountService mount,bool hls=false)=>
        (hls?evidence.HlsEligible:evidence.TranscodeEligible)&&mount.FindDriverForPath(evidence.Path) is IVideoTranscodeSwitch{VideoTranscodeEnabled:true};

    // Explicit one short compatibility profile. Input and result never enter
    // the ordinary path-based or persistent/shared HLS/FFmpeg cache.
    private static async Task<IResult> IssueTranscodeAsync(HttpContext http,PlaybackSelection request,bool hls=false)
    {
        PrivateResponse(http);
        if(!Enabled(http)||request.ItemId<=0||request.FileId<=0||http.Request.Query.Count!=0)return Results.NotFound();
        var services=http.RequestServices;var ct=http.RequestAborted;
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null||!await TranscodeBudget.WaitAsync(0,ct))return Results.StatusCode(429);
        bool sourceSlot=false;
        try
        {
            if(!await SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);sourceSlot=true;
            var auth=await AuthenticatedAsync(http,db);
            if(auth==null)return Results.NotFound();
            var initial=await ReadVerifiedAsync(http,db,mount,auth.Value.Actor,auth.Value.Proof,null,request.ItemId,request.FileId);
            if(initial==null)
                return hls?await IssueLargeHlsAsync(http,db,mount,store,auth.Value.Actor,auth.Value.Proof,request):Results.NotFound();
            if(!TranscodeAllowed(initial.Value.Evidence,mount,hls))return Results.NotFound();
            if(!store.CanCreateTranscode(auth.Value.Actor.Id))return Results.StatusCode(429);
            var tool=await services.GetRequiredService<FfmpegTool>().ResolveAsync(
                services.GetRequiredService<TranscodeOptionsProvider>().Current.FfmpegPath,ct);
            if(tool==null)return Results.StatusCode(503);
            var generated=await LibraryRootDraftEndpoints.GenerateProtectedTranscodeAsync(initial.Value.Bytes,
                services.GetRequiredService<FfmpegProcessRunner>(),tool.Executable,ct,hls);
            if(generated==null)return Results.StatusCode(415);
            // Even a successful decoder invocation authorizes nothing if the
            // source, scope, mount policy or original user changed while running.
            var fresh=await ReadVerifiedAsync(http,db,mount,auth.Value.Actor,auth.Value.Proof,null,
                request.ItemId,request.FileId,initial.Value.Binding);
            if(fresh==null||fresh.Value.Evidence!=initial.Value.Evidence||!TranscodeAllowed(fresh.Value.Evidence,mount,hls))
                return Results.NotFound();
            var kind=hls?ContentPlaybackGrantKind.HlsStream:ContentPlaybackGrantKind.TranscodeStream;
            var token=store.Create(kind,fresh.Value.Binding,TimeSpan.FromMinutes(5),auth.Value.Proof,generated:generated);
            if(token==null)return Results.StatusCode(429);
            var grant=store.FindStream(token,kind);
            var route=hls?"/hls/index.m3u8?grant=":"/transcode-stream?grant=";
            return grant==null?Results.NotFound():Results.Ok(Resp<DirectGrant>.Ok(new(Prefix+route+token,grant.ExpiresAt)));
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return Results.NotFound();}
        finally{if(sourceSlot)SourceBudget.Release();TranscodeBudget.Release();}
    }

    // Runs under the existing root read lease and both concurrency budgets.
    // Large evidence has a distinct binding and never issues direct, mpv or
    // compatibility-stream grants. No fallback to path-based transcoding.
    private static async Task<IResult> IssueLargeHlsAsync(HttpContext http,OpenListDbContext db,MountService mount,
        ContentPlaybackGrantStore store,User actor,ContentPlaybackAuthProof session,PlaybackSelection request)
    {
        if(!SessionAlive(http,actor,session))return Results.NotFound();
        var ct=http.RequestAborted;var services=http.RequestServices;
        var initial=await LibraryRootDraftEndpoints.ResolveLargePlaybackAsync(actor,request.ItemId,request.FileId,db,mount,ct);
        if(initial==null)return Results.NotFound();
        if(!store.CanCreateTranscode(actor.Id))return Results.StatusCode(429);
        var tool=await services.GetRequiredService<FfmpegTool>().ResolveAsync(
            services.GetRequiredService<TranscodeOptionsProvider>().Current.FfmpegPath,ct);
        if(tool==null)return Results.StatusCode(503);
        var generated=await LibraryRootDraftEndpoints.GenerateLargePlaybackAsync(initial.Value.Evidence,mount,
            services.GetRequiredService<FfmpegProcessRunner>(),tool.Executable,ct);
        if(generated==null)return Results.StatusCode(415);
        var fresh=await LoadActorAsync(db,actor.Id,ct);
        if(fresh==null||!SessionAlive(http,fresh,session))return Results.NotFound();
        var after=await LibraryRootDraftEndpoints.ResolveLargePlaybackAsync(fresh,request.ItemId,request.FileId,db,mount,ct);
        if(after==null||after.Value.Binding!=initial.Value.Binding||after.Value.Evidence!=initial.Value.Evidence||
            !SessionAlive(http,fresh,session))return Results.NotFound();
        var token=store.Create(ContentPlaybackGrantKind.HlsStream,after.Value.Binding,TimeSpan.FromMinutes(5),session,generated:generated);
        if(token==null)return Results.StatusCode(429);
        var grant=store.FindStream(token,ContentPlaybackGrantKind.HlsStream);
        return grant==null?Results.NotFound():Results.Ok(Resp<DirectGrant>.Ok(new(Prefix+"/hls/index.m3u8?grant="+token,grant.ExpiresAt)));
    }

    private static async Task<bool> VerifyLargeGrantAsync(HttpContext http,OpenListDbContext db,MountService mount,
        User actor,ContentPlaybackGrant grant)
    {
        if(grant.Kind!=ContentPlaybackGrantKind.HlsStream||!grant.Binding.LargeSource||grant.Origin!=null||
            !SessionAlive(http,actor,grant.Session))return false;
        var ct=http.RequestAborted;var b=grant.Binding;
        var source=await LibraryRootDraftEndpoints.ResolveLargePlaybackAsync(actor,b.ItemId,b.FileId,db,mount,ct);
        if(source==null||source.Value.Binding!=b)return false;
        var fresh=await LoadActorAsync(db,actor.Id,ct);
        if(fresh==null||!SessionAlive(http,fresh,grant.Session))return false;
        var after=await LibraryRootDraftEndpoints.ResolveLargePlaybackAsync(fresh,b.ItemId,b.FileId,db,mount,ct);
        return after!=null&&after.Value.Binding==b&&after.Value.Evidence==source.Value.Evidence&&
            SessionAlive(http,fresh,grant.Session);
    }

    private static async Task<IResult> ConsumeAsync(HttpContext http,string? code)
    {
        PrivateResponse(http);
        if(!Enabled(http))return Results.NotFound();
        var services=http.RequestServices;var ct=http.RequestAborted;
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null||!await SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
        try
        {
            var auth=await AuthenticatedAsync(http,db);
            if(auth==null)return Results.NotFound();
            // Atomic actor-bound consumption invalidates the handoff even if the
            // source subsequently fails verification. Another actor cannot eat it.
            var handoff=store.ConsumeHandoff(code,auth.Value.Actor.Id);
            if(handoff==null)return Results.NotFound();
            var b=handoff.Binding;
            var snapshot=await ReadVerifiedAsync(http,db,mount,auth.Value.Actor,auth.Value.Proof,handoff.Session,b.ItemId,b.FileId,b);
            if(snapshot==null)return Results.NotFound();
            var token=store.Create(ContentPlaybackGrantKind.ManagedStream,b,TimeSpan.FromMinutes(15),auth.Value.Proof,handoff.Session);
            if(token==null)return Results.StatusCode(429);
            var grant=store.FindStream(token,ContentPlaybackGrantKind.ManagedStream);
            if(grant==null)return Results.NotFound();
            return Results.Ok(Resp<MpvGrant>.Ok(new(b.ItemId,b.FileId,Prefix+"/mpv-stream",token,grant.ExpiresAt)));
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return Results.NotFound();}
        finally{SourceBudget.Release();}
    }

    private static async Task<IResult> RevokeAsync(HttpContext http,string? token)
    {
        PrivateResponse(http);
        if(!Enabled(http))return Results.NotFound();
        var services=http.RequestServices;
        var auth=await AuthenticatedAsync(http,services.GetRequiredService<OpenListDbContext>());
        if(auth==null||!services.GetRequiredService<ContentPlaybackGrantStore>().Revoke(token,auth.Value.Actor.Id))
            return Results.NotFound();
        return Results.Ok(Resp.Ok());
    }

    private static async Task<IResult> StreamAsync(HttpContext http,ContentPlaybackGrantKind kind,string? part=null)
    {
        PrivateResponse(http);
        if(!Enabled(http)||http.Request.Headers.Authorization.Count!=0)return Results.NotFound();
        // No path or ID supplied by a caller. Managed MPV uses an independent
        // header only; direct loopback capability is the only allowed query.
        string? token;
        if(kind==ContentPlaybackGrantKind.ManagedStream)
        {
            var header=http.Request.Headers[GrantHeader];
            if(header.Count!=1||http.Request.Query.Count!=0)return Results.NotFound();
            token=header.ToString();
        }
        else
        {
            var query=http.Request.Query["grant"];
            if(query.Count!=1||http.Request.Query.Count!=1||http.Request.Headers.ContainsKey(GrantHeader))return Results.NotFound();
            token=query.ToString();
        }
        var services=http.RequestServices;var ct=http.RequestAborted;
        var store=services.GetRequiredService<ContentPlaybackGrantStore>();
        var grant=store.FindStream(token,kind);
        if(grant==null)return Results.NotFound();
        var db=services.GetRequiredService<OpenListDbContext>();var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null||!await SourceBudget.WaitAsync(0,ct))return Results.StatusCode(429);
        try
        {
            var b=grant.Binding;
            var actor=await LoadActorAsync(db,b.ActorId,ct);
            if(actor==null)
            {
                if(ContentPlaybackGrantStore.GeneratedKind(kind))store.Revoke(token,b.ActorId);
                return Results.NotFound();
            }
            byte[] payload;
            if(b.LargeSource)
            {
                // Current identity/ACL revalidation, not another large-source
                // read on each segment. Generated bytes are already sealed.
                if(!await VerifyLargeGrantAsync(http,db,mount,actor,grant)||!store.IsCurrentStream(token,grant))
                {store.Revoke(token,b.ActorId);return Results.NotFound();}
                payload=[];
            }
            else
            {
                var snapshot=await ReadVerifiedAsync(http,db,mount,actor,grant.Session,grant.Origin,b.ItemId,b.FileId,b);
                if(snapshot==null||!store.IsCurrentStream(token,grant)||
                    ContentPlaybackGrantStore.GeneratedKind(kind)&&!TranscodeAllowed(snapshot.Value.Evidence,mount,kind==ContentPlaybackGrantKind.HlsStream))
                {
                    if(ContentPlaybackGrantStore.GeneratedKind(kind))store.Revoke(token,b.ActorId);
                    return Results.NotFound();
                }
                payload=snapshot.Value.Bytes;
            }
            string mime="video/mp4";bool allowRange=true;
            if(ContentPlaybackGrantStore.GeneratedKind(kind))
            {
                var generated=grant.Generated;
                bool hls=kind==ContentPlaybackGrantKind.HlsStream;
                var info=generated==null?null:LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(generated.Bytes.Span,hls);
                if(generated==null||Convert.ToHexString(SHA256.HashData(generated.Bytes.Span))!=generated.Digest||info==null)
                {
                    store.Revoke(token,b.ActorId);return Results.NotFound();
                }
                if(hls)
                {
                    if(part=="index.m3u8")
                    {
                        var playlist=LibraryRootDraftEndpoints.BuildProtectedHlsPlaylist(info,token!);
                        if(playlist==null)return Results.NotFound();
                        payload=Encoding.UTF8.GetBytes(playlist);mime="application/vnd.apple.mpegurl";allowRange=false;
                    }
                    else if(part=="init.mp4")payload=generated.Bytes[..info.InitLength].ToArray();
                    else if(part is {Length:>=6 and <=9}&&part[0]=='s'&&part.EndsWith(".m4s",StringComparison.Ordinal)&&
                        int.TryParse(part.AsSpan(1,part.Length-5),NumberStyles.None,CultureInfo.InvariantCulture,out var segment)&&
                        part=="s"+segment.ToString(CultureInfo.InvariantCulture)+".m4s"&&info.Segments is {} segments&&segment>=0&&segment<segments.Length)
                    {
                        var p=segments[segment];payload=generated.Bytes.Slice(p.Offset,p.Length).ToArray();
                    }
                    else return Results.NotFound();
                }
                else payload=generated.Bytes.ToArray();
                if(!store.IsCurrentStream(token,grant))return Results.NotFound();
            }
            var range=http.Request.GetTypedHeaders().Range;
            if(http.Request.Headers.ContainsKey("Range")&&(!allowRange||range==null||range.Ranges.Count!=1||
                !string.Equals(range.Unit.ToString(),"bytes",StringComparison.OrdinalIgnoreCase)))
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            // Execute before releasing both root lease and memory slot. A
            // response already sent cannot be recalled, but every next Range
            // or HEAD must independently re-authorize and verify the snapshot.
            await Results.File(payload,mime,enableRangeProcessing:allowRange).ExecuteAsync(http);
            return Results.Empty;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted){return Results.NotFound();}
        finally{SourceBudget.Release();}
    }
}
