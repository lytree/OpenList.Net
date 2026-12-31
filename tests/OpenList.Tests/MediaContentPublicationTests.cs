using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaContentPublicationTests
{
    private static async Task<JsonElement> Api(HttpClient client,string path,object? body=null,int code=200)
    {
        using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
        response.EnsureSuccessStatusCode();
        var json=await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
        return json.TryGetProperty("data",out var data)?data:default;
    }
    private static async Task Login(HttpClient client,string name,string password)
    {
        var login=await Api(client,"auth/login",new{username=name,password});
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
    }
    private static async Task<long> CreateAndScan(HttpClient client,string path,bool priv=false)
    {
        const string libs="media/manage/library/libraries";
        var lib=await Api(client,libs,new{name=path,path,type=2,auto_scan=false,@private=priv});
        var id=lib.GetProperty("id").GetInt64();var scan=libs+"/"+id+"/scan";
        await Api(client,scan,new{});
        for(var n=0;n<200;n++)
        {
            var state=(await Api(client,scan)).GetProperty("state").GetString();
            if(state=="completed")return id;
            if(state=="failed"||n==199)throw new Exception("scan failed");
            await Task.Delay(100);
        }
        throw new Exception("scan timeout");
    }
    private static async Task Save(HttpClient owner,string grade,object command)
    {
        var p=await Api(owner,grade+"/preview",command);
        await Api(owner,grade+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
    }
    private static async Task<string> Freeze(TestWebAppFactory factory,HttpClient owner,long id,long revision,long actor,bool transport=false,bool large=false)
    {
        var projection="media/manage/content-grade/libraries/"+id+"/projection";
        var p=await Api(owner,projection+"/preview",new{expectedRevision=revision});
        var result=await Api(owner,projection+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var candidate=result.GetProperty("projectionId").GetString()!;
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var mount=scope.ServiceProvider.GetRequiredService<MountService>();
        var published=await LibraryRootDraftEndpoints.FreezeContentPublicationAsync(actor,id,candidate,db,mount,default,transport,large);
        await Assert.That(published).IsNotNull();
        await Assert.That(await LibraryRootDraftEndpoints.FreezeContentPublicationAsync(actor,id,candidate,db,mount,default,transport,large)).IsNull();
        var header=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
        var state=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
        await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,header,state,default)).IsTrue();
        return published!;
    }

    private static async Task ActivateRestored(HttpClient owner,long library)
    {
        var lifecycle="media/manage/content-grade/libraries/"+library+"/publication";
        var state=(await Api(owner,lifecycle)).GetProperty("state");
        await Assert.That(state.GetProperty("active").GetBoolean()).IsFalse();
        await Assert.That(state.GetProperty("revoked").GetBoolean()).IsFalse();
        var preview=await Api(owner,lifecycle+"/preview",new{publicationId=state.GetProperty("publicationId").GetString(),
            expectedRevision=state.GetProperty("revision").GetInt64(),expectedEpoch=state.GetProperty("epoch").GetInt64(),action="activate"});
        await Api(owner,lifecycle+"/confirm",new{previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
    }

    // Optional real-player fixture; ordinary CI uses the original synthetic byte arrays.
    private static byte[] TrackVideo(byte[] fallback)
    {
        var path=Environment.GetEnvironmentVariable("OPENLIST_TRACK_EDGE_VIDEO");
        return string.IsNullOrEmpty(path)?fallback:File.ReadAllBytes(path);
    }
    private static async Task RunTrackEdgeAsync(HttpClient client,long item,string mode,long neighbor=0,long playlist=0)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_TRACK_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),item.ToString(),mode,neighbor.ToString(),playlist.ToString()})psi.ArgumentList.Add(arg);
        // Synthetic login only; never print or save the token.
        psi.Environment["OPENLIST_TRACK_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        var output=await stdout;var error=await stderr;
        Console.WriteLine(output);if(process.ExitCode!=0)throw new InvalidOperationException("Edge track fixture failed: "+error);
    }

    private static async Task RunSpriteEdgeAsync(HttpClient client,long item,long file,string mode,long playlist=0)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_SPRITE_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),item.ToString(),file.ToString(),mode,playlist.ToString()})psi.ArgumentList.Add(arg);
        psi.Environment["OPENLIST_SPRITE_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        Console.WriteLine(await stdout);var error=await stderr;
        if(process.ExitCode!=0)throw new InvalidOperationException("Edge sprite fixture failed: "+error);
    }

    private static async Task RunTransportEdgeAsync(HttpClient client,long item,long file,string mode,long playlist=0)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_TRANSPORT_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),item.ToString(),file.ToString(),mode,playlist.ToString()})psi.ArgumentList.Add(arg);
        psi.Environment["OPENLIST_TRANSPORT_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        Console.WriteLine(await stdout);var error=await stderr;
        if(process.ExitCode!=0)throw new InvalidOperationException("Edge transport fixture failed: "+error);
    }

    private static async Task RunTranscodeEdgeAsync(HttpClient client,long item,long file,string mode,long playlist=0)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_TRANSCODE_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),item.ToString(),file.ToString(),mode,playlist.ToString()})psi.ArgumentList.Add(arg);
        psi.Environment["OPENLIST_TRANSCODE_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        Console.WriteLine(await stdout);var error=await stderr;
        if(process.ExitCode!=0)throw new InvalidOperationException("Edge transcode fixture failed: "+error);
    }

    private static async Task RunHlsEdgeAsync(HttpClient client,long item,long file,string mode,long playlist=0)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_HLS_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),item.ToString(),file.ToString(),mode,playlist.ToString()})psi.ArgumentList.Add(arg);
        psi.Environment["OPENLIST_HLS_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(6));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        Console.WriteLine(await stdout);var error=await stderr;
        if(process.ExitCode!=0)throw new InvalidOperationException("Edge HLS fixture failed: "+error);
    }

    private static byte[] SpriteFixture()
    {
        using var resource=typeof(MediaContentPublicationTests).Assembly.GetManifestResourceStream("OpenList.Tests.Fixtures.SpriteSynthetic.mp4")!;
        using var ms=new MemoryStream();resource.CopyTo(ms);return ms.ToArray();
    }

    private static string? FindSpriteFfmpeg()
    {
        var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_FFMPEG");
        if(string.IsNullOrEmpty(ffmpeg))ffmpeg=(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)
            .Select(dir=>Path.Combine(dir,OperatingSystem.IsWindows()?"ffmpeg.exe":"ffmpeg")).FirstOrDefault(File.Exists);
        return ffmpeg!=null&&File.Exists(ffmpeg)?ffmpeg:null;
    }

    [Test]
    public async Task Experimental_Protected_Transport_Grant_Exact_Bytes_And_Revocable_Auth()
    {
        // Isolated epoch, never persist a test epoch to an existing admin database.
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new GlobalTokenEpoch(null)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var desktop=factory.CreateClient();
        using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        var video=SpriteFixture();
        await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(video)).IsTrue();
        var external=video.ToArray();var url=external.AsSpan().IndexOf("url "u8);
        await Assert.That(url>0).IsTrue();external[url+7]=0;
        await Assert.That(LibraryRootDraftEndpoints.IsFaststartSpriteMp4(external)).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(external)).IsFalse();
        var badReference=video.ToArray();var stsd=badReference.AsSpan().IndexOf("stsd"u8);
        var avc=stsd+badReference.AsSpan(stsd).IndexOf("avc1"u8);badReference[avc+11]=2;
        await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(badReference)).IsFalse();
        await factory.WriteFileAsync("primary/Good/movie.mp4",video);
        await factory.WriteFileAsync("primary/Neighbor/neighbor.mp4",video);
        await factory.WriteFileAsync("primary/Bad/external.mp4",external);
        await factory.WriteFileAsync("primary/BadRef/ref.mp4",badReference);
        await factory.WriteFileAsync("primary/Pending/pending.mp4",video);
        await factory.WriteFileAsync("legacy/legacy.mp4",video);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("transportOwner",pass);await factory.SeedUserAsync("transportOther",pass);
        await Login(owner,"transportOwner",pass);await Login(desktop,"transportOwner",pass);await Login(other,"transportOther",pass);
        var lib=await CreateAndScan(owner,"/test/primary");var legacy=await CreateAndScan(owner,"/test/legacy");
        long actor;Dictionary<string,(long Item,long File)> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="transportOwner").Select(u=>u.Id).SingleAsync();
            ids=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.ItemId,f.Id));
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=ids["pending"].File,review="pending"});
        await Freeze(factory,owner,lib,2,actor,transport:true);
        await Save(owner,"media/manage/content-grade/libraries/"+legacy,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Freeze(factory,owner,legacy,1,actor);
        var good=ids["movie"];var prefix="/api/media/playback/protected";
        object Target(string movie)=>new{itemId=ids[movie].Item,fileId=ids[movie].File};
        async Task<JsonElement> Post(HttpClient client,string suffix,object body)
        {
            using var r=await client.PostAsJsonAsync(prefix+suffix,body);
            await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var json=await r.Content.ReadFromJsonAsync<JsonElement>();await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();return json.TryGetProperty("data",out var data)?data:default;
        }
        async Task Deny(HttpClient client,string suffix,object body,HttpStatusCode code=HttpStatusCode.NotFound)
        {
            using var r=await client.PostAsJsonAsync(prefix+suffix,body);
            await Assert.That(r.StatusCode).IsEqualTo(code);
        }
        async Task Read(string url,HttpStatusCode code, string? key=null,string? range=null,bool head=false,string? origin=null,byte[]? expected=null)
        {
            using var req=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,url);
            if(key!=null)req.Headers.Add("X-OpenList-Playback-Grant",key);
            if(range!=null)req.Headers.TryAddWithoutValidation("Range",range);
            if(origin!=null)req.Headers.TryAddWithoutValidation("Origin",origin);
            using var r=await guest.SendAsync(req);
            await Assert.That(r.StatusCode).IsEqualTo(code);
            if(code is HttpStatusCode.OK or HttpStatusCode.PartialContent)
            {
                await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(r.Content.Headers.ContentType!.MediaType).IsEqualTo("video/mp4");
                await Assert.That(r.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                if(head)await Assert.That(r.Content.Headers.ContentLength).IsEqualTo(video.Length);
                else if(expected!=null)await Assert.That((await r.Content.ReadAsByteArrayAsync()).SequenceEqual(expected)).IsTrue();
            }
        }
        var dto=(await Api(owner,"media/items/"+good.Item+"/files"))[0];
        await Assert.That(dto.GetProperty("published_transport_available").GetBoolean()).IsTrue();
        var publicDto=(await Api(guest,"media/items/"+good.Item+"/files"))[0];
        await Assert.That(publicDto.GetProperty("published_transport_available").GetBoolean()).IsFalse();
        await Deny(guest,"/direct",Target("movie"),HttpStatusCode.Unauthorized);
        foreach(var movie in new[]{"external","ref","pending","legacy"})await Deny(owner,"/direct",Target(movie));
        await Deny(owner,"/direct",new{itemId=good.Item,fileId=ids["neighbor"].File});
        using(var cross=new HttpRequestMessage(HttpMethod.Post,prefix+"/direct"){Content=JsonContent.Create(Target("movie"))})
        {
            cross.Headers.TryAddWithoutValidation("Origin","https://invalid.example");
            using var r=await owner.SendAsync(cross);await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(r.Headers.Contains("Access-Control-Allow-Origin")).IsFalse();
        }
        await RunTransportEdgeAsync(owner,good.Item,good.File,"owner");
        await RunTransportEdgeAsync(guest,good.Item,good.File,"guest");
        var direct=(await Post(owner,"/direct",Target("movie"))).GetProperty("url").GetString()!;
        var directKey=direct.Split('=')[1];
        await Assert.That(direct.StartsWith(prefix+"/direct-stream?grant=")&&directKey.Length==64).IsTrue();
        await Assert.That(!direct.Contains("access_token")&&!direct.Contains(".mp4")).IsTrue();
        await Read(direct,HttpStatusCode.OK,expected:video);
        await Read(direct,HttpStatusCode.PartialContent,range:"bytes=0-31",expected:video[..32]);
        await Read(direct,HttpStatusCode.OK,head:true);
        await Read(direct,HttpStatusCode.RequestedRangeNotSatisfiable,range:"bytes=999999999-");
        await Read(direct,HttpStatusCode.RequestedRangeNotSatisfiable,range:"bytes=0-1,3-4");
        await Read(direct,HttpStatusCode.NotFound,origin:"https://invalid.example");
        await Read(direct+"&file_id="+good.File,HttpStatusCode.NotFound);
        await Read(prefix+"/mpv-stream",HttpStatusCode.NotFound,key:directKey);
        await Deny(other,"/revoke",new{token=directKey});
        var code=(await Post(owner,"/mpv/request",Target("movie"))).GetString()!;
        await Deny(other,"/mpv/consume",new{code});
        var managed=await Post(desktop,"/mpv/consume",new{code});
        await Deny(desktop,"/mpv/consume",new{code});
        var route=managed.GetProperty("url").GetString()!;var key=managed.GetProperty("token").GetString()!;
        await Assert.That(route).IsEqualTo(prefix+"/mpv-stream");
        await Assert.That(managed.GetProperty("itemId").GetInt64()).IsEqualTo(good.Item);
        await Assert.That(managed.GetProperty("fileId").GetInt64()).IsEqualTo(good.File);
        await Read(route,HttpStatusCode.NotFound);
        await Read(route+"?grant="+key,HttpStatusCode.NotFound);
        await Read(prefix+"/direct-stream?grant="+key,HttpStatusCode.NotFound);
        await Read(route,HttpStatusCode.PartialContent,key:key,range:"bytes=-16",expected:video[^16..]);
        var mpv=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_MPV_TEST");
        if(!string.IsNullOrEmpty(mpv))
        {
            // Optional real decoder check, with this temporary synthetic capability only.
            // The Windows app passes the capability via IPC; the headless QA process
            // runs in an isolated environment and never receives the login JWT.
            if(!File.Exists(mpv)||!guest.BaseAddress!.IsLoopback||guest.BaseAddress.Port==5244)
                throw new InvalidOperationException("invalid isolated mpv fixture");
            var psi=new System.Diagnostics.ProcessStartInfo(mpv){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{"--no-config","--load-scripts=no","--ytdl=no","--autoload-files=no",
                "--load-unsafe-playlists=no","--sub-auto=no","--audio-file-auto=no","--demuxer=lavf",
                "--demuxer-lavf-format=mov","--demuxer-lavf-o=enable_drefs=0,use_absolute_path=0",
                "--vo=null","--ao=null","--frames=10","--untimed","--term-playing-msg=OPENLIST_QA_STARTED:${width}x${height}",
                "--http-header-fields=X-OpenList-Playback-Grant: "+key,new Uri(guest.BaseAddress,route).AbsoluteUri})
                psi.ArgumentList.Add(arg);
            using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("mpv unavailable");
            var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try{await process.WaitForExitAsync(timeout.Token);}
            catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
            var output=await stdout;var error=await stderr;
            if(process.ExitCode!=0||!output.Contains("OPENLIST_QA_STARTED:",StringComparison.Ordinal))
                throw new InvalidOperationException("synthetic mpv decode failed: "+error.Replace(key,"<redacted>",StringComparison.Ordinal));
            Console.WriteLine("Protected mpv actual decode succeeded (10 frames, headless).");
        }
        // Exact immutable published content, even for same-length/same-mtime replacement.
        var path=factory.ResolvePath("primary/Good/movie.mp4");var stamp=File.GetLastWriteTimeUtc(path);
        var changed=video.ToArray();changed[^1]^=1;File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
        await Read(direct,HttpStatusCode.NotFound);await Read(route,HttpStatusCode.NotFound,key:key);
        await Deny(owner,"/direct",Target("movie"));
        File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,stamp);
        await Read(route,HttpStatusCode.OK,key:key,expected:video);
        // Server logout revokes capabilities without a copy of the originating JWT.
        await Api(owner,"auth/logout");
        await Read(direct,HttpStatusCode.NotFound);await Read(route,HttpStatusCode.NotFound,key:key);
        owner.DefaultRequestHeaders.Remove("Authorization");await Login(owner,"transportOwner",pass);
        var direct2=(await Post(owner,"/direct",Target("movie"))).GetProperty("url").GetString()!;
        await Read(direct2,HttpStatusCode.OK,expected:video);
        await Post(owner,"/revoke",new{token=direct2.Split('=')[1]});await Read(direct2,HttpStatusCode.NotFound);
        var code2=(await Post(owner,"/mpv/request",Target("movie"))).GetString()!;
        var managed2=await Post(desktop,"/mpv/consume",new{code=code2});
        var key2=managed2.GetProperty("token").GetString()!;
        await Read(route,HttpStatusCode.OK,key:key2,expected:video);
        await Api(desktop,"auth/logout");
        await Read(route,HttpStatusCode.NotFound,key:key2);
        var direct3=(await Post(owner,"/direct",Target("movie"))).GetProperty("url").GetString()!;
        // Another actor's valid old token and even an admin cannot take this capability.
        await Deny(other,"/revoke",new{token=direct3.Split('=')[1]});
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentTransportManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(JsonDocument.Parse(manifest.EvidenceJson).RootElement.GetArrayLength()).IsEqualTo(2);
            await Assert.That(await db.MediaContentTransportManifests.AnyAsync(m=>m.LibraryId==legacy)).IsFalse();
            var previous=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationSprites",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(previous);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content transport")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
            await db.MediaContentTransportManifests.ExecuteDeleteAsync();
        }
        await Read(direct3,HttpStatusCode.NotFound);
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentTransportManifests.CountAsync()).IsEqualTo(1);
        }
        // Actual restore orchestration advances GlobalTokenEpoch, tested here
        // with a memory-only epoch for the isolated factory.
        factory.Services.GetRequiredService<GlobalTokenEpoch>().InvalidateAll(DateTimeOffset.UtcNow);
        await Read(direct3,HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Experimental_Protected_Transcode_Exact_Fragment_And_Revocation()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new GlobalTokenEpoch(null)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG")??FindSpriteFfmpeg();
        if(!string.IsNullOrEmpty(ffmpeg))
        {
            await factory.SetSettingAsync("transcode_ffmpeg_path",ffmpeg);
            await factory.Services.GetRequiredService<OpenList.Infrastructure.Transcode.TranscodeOptionsProvider>().RefreshAsync();
        }
        var source=SpriteFixture();
        var interlaced=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_INTERLACED");
        if(!string.IsNullOrWhiteSpace(interlaced))source=File.ReadAllBytes(interlaced); // opt-in synthetic test fixture only
        var profile=LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(source);
        await Assert.That(profile).IsNotNull();
        var longSource=source.ToArray();int mvhd=longSource.AsSpan().IndexOf("mvhd"u8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(longSource.AsSpan(mvhd+20),uint.MaxValue);
        await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(longSource)).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(longSource)).IsNull();
        await factory.WriteFileAsync("primary/Allowed/allowed.mp4",source);
        await factory.WriteFileAsync("primary/Long/long.mp4",longSource);
        await factory.WriteFileAsync("primary/Pending/pending.mp4",source);
        await factory.WriteFileAsync("legacy/old.mp4",source);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("transcodeOwner",pass);await factory.SeedUserAsync("transcodeOther",pass);
        await Login(owner,"transcodeOwner",pass);await Login(other,"transcodeOther",pass);
        var lib=await CreateAndScan(owner,"/test/primary");var legacy=await CreateAndScan(owner,"/test/legacy");
        long actor;Dictionary<string,(long Item,long File)> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="transcodeOwner").Select(u=>u.Id).SingleAsync();
            ids=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.ItemId,f.Id));
            await Assert.That(scope.ServiceProvider.GetRequiredService<MountService>().FindDriverForPath("/test/primary/Allowed/allowed.mp4")
                is OpenList.Core.Drivers.IVideoTranscodeSwitch {VideoTranscodeEnabled:true}).IsTrue();
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=ids["pending"].File,review="pending"});
        await Freeze(factory,owner,lib,2,actor,transport:true);
        await Save(owner,"media/manage/content-grade/libraries/"+legacy,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Freeze(factory,owner,legacy,1,actor);
        const string prefix="/api/media/playback/protected";
        var id=ids["allowed"];object Target(string name)=>new{itemId=ids[name].Item,fileId=ids[name].File};
        var allowed=(await Api(owner,"media/items/"+id.Item+"/files"))[0];
        await Assert.That(allowed.GetProperty("published_transcode_available").GetBoolean()).IsTrue();
        await Assert.That((await Api(guest,"media/items/"+id.Item+"/files"))[0].GetProperty("published_transcode_available").GetBoolean()).IsFalse();
        var longer=(await Api(owner,"media/items/"+ids["long"].Item+"/files"))[0];
        await Assert.That(longer.GetProperty("published_transport_available").GetBoolean()).IsTrue();
        await Assert.That(longer.GetProperty("published_transcode_available").GetBoolean()).IsFalse();
        async Task Deny(HttpClient client,object target,HttpStatusCode expected=HttpStatusCode.NotFound)
        {
            using var r=await client.PostAsJsonAsync(prefix+"/transcode",target);
            await Assert.That(r.StatusCode).IsEqualTo(expected);
        }
        await Deny(guest,Target("allowed"),HttpStatusCode.Unauthorized);
        foreach(var name in new[]{"long","old","pending"})await Deny(owner,Target(name));
        await Deny(owner,new{itemId=id.Item,fileId=ids["long"].File});
        using(var cross=new HttpRequestMessage(HttpMethod.Post,prefix+"/transcode"){Content=JsonContent.Create(Target("allowed"))})
        {
            cross.Headers.TryAddWithoutValidation("Origin","https://invalid.example");
            using var r=await owner.SendAsync(cross);await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(r.Headers.Contains("Access-Control-Allow-Origin")).IsFalse();
        }
        if(string.IsNullOrEmpty(ffmpeg)||!File.Exists(ffmpeg))return; // ordinary CI can still verify the closed cases above
        await RunTranscodeEdgeAsync(owner,id.Item,id.File,"owner");
        await RunTranscodeEdgeAsync(guest,id.Item,id.File,"guest");
        await RunTranscodeEdgeAsync(owner,ids["long"].Item,ids["long"].File,"unsupported");
        async Task<string> Issue(HttpClient client)
        {
            using var r=await client.PostAsJsonAsync(prefix+"/transcode",Target("allowed"));
            await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
            var json=await r.Content.ReadFromJsonAsync<JsonElement>();var url=json.GetProperty("data").GetProperty("url").GetString()!;
            await Assert.That(url.StartsWith(prefix+"/transcode-stream?grant=")&&url.Split('=')[1].Length==64).IsTrue();
            await Assert.That(!url.Contains(".mp4")&&!url.Contains("access_token")).IsTrue();return url;
        }
        async Task<byte[]> Read(string url,HttpStatusCode expected=HttpStatusCode.OK,string? range=null,bool head=false)
        {
            using var req=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,url);
            if(range!=null)req.Headers.TryAddWithoutValidation("Range",range);
            using var r=await guest.SendAsync(req);await Assert.That(r.StatusCode).IsEqualTo(expected);
            if(expected is HttpStatusCode.OK or HttpStatusCode.PartialContent)
            {
                await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(r.Content.Headers.ContentType!.MediaType).IsEqualTo("video/mp4");
            }
            return await r.Content.ReadAsByteArrayAsync();
        }
        var url=await Issue(owner);
        await Deny(owner,Target("allowed"),HttpStatusCode.TooManyRequests);
        var fragment=await Read(url);var output=LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(fragment);
        await Assert.That(output).IsNotNull();await Assert.That(Math.Abs(output!.Seconds-profile!.Seconds)<=0.5).IsTrue();
        await Assert.That(output.HasAudio).IsEqualTo(profile.HasAudio);
        await Assert.That((await Read(url,HttpStatusCode.PartialContent,"bytes=0-31")).SequenceEqual(fragment.Take(32))).IsTrue();
        await Read(url,head:true);await Read(url,HttpStatusCode.RequestedRangeNotSatisfiable,"bytes=0-1,3-4");
        await Read(url.Replace("transcode-stream","direct-stream"),HttpStatusCode.NotFound);
        await Read(url+"&file_id="+id.File,HttpStatusCode.NotFound);
        using(var denied=await other.PostAsJsonAsync(prefix+"/revoke",new{token=url.Split('=')[1]}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var probe=Path.Combine(Path.GetDirectoryName(ffmpeg)!,OperatingSystem.IsWindows()?"ffprobe.exe":"ffprobe");
        if(!File.Exists(probe)&&!OperatingSystem.IsWindows())probe="/usr/bin/ffprobe";
        if(!string.IsNullOrEmpty(interlaced)&&File.Exists(probe))
        {
            string outputPath=Path.Combine(Path.GetTempPath(),"OpenListSyntheticProbe_"+Guid.NewGuid().ToString("N")+".mp4");
            try
            {
                await File.WriteAllBytesAsync(outputPath,fragment);
                var psi=new System.Diagnostics.ProcessStartInfo(probe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
                foreach(var arg in new[]{"-v","error","-select_streams","v:0","-show_frames","-show_entries","frame=interlaced_frame","-of","json",outputPath})
                    psi.ArgumentList.Add(arg);
                using var process=System.Diagnostics.Process.Start(psi)!;
                var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try{await process.WaitForExitAsync(timeout.Token);}
                catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
                await Assert.That(process.ExitCode).IsEqualTo(0);
                using var json=JsonDocument.Parse(await stdout);
                var frames=json.RootElement.GetProperty("frames").EnumerateArray().ToArray();
                await Assert.That(frames.Length).IsEqualTo(output.VideoSamples);
                await Assert.That(frames.Length>=170&&frames.All(f=>f.GetProperty("interlaced_frame").GetInt32()==0)).IsTrue();
                Console.WriteLine($"Verified protected progressive output {frames.Length} decoded frames.");await stderr;
            }
            finally{File.Delete(outputPath);}
        }
        var path=factory.ResolvePath("primary/Allowed/allowed.mp4");var stamp=File.GetLastWriteTimeUtc(path);
        var changed=source.ToArray();changed[^1]^=1;File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
        await Read(url,HttpStatusCode.NotFound);File.WriteAllBytes(path,source);File.SetLastWriteTimeUtc(path,stamp);
        await Read(url,HttpStatusCode.NotFound); // observed tamper permanently revokes the generated session
        var second=await Issue(owner);
        using(var revoked=await owner.PostAsJsonAsync(prefix+"/revoke",new{token=second.Split('=')[1]}))
            await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Read(second,HttpStatusCode.NotFound);
        var third=await Issue(owner);
        await Api(owner,"auth/logout");await Read(third,HttpStatusCode.NotFound);
        owner.DefaultRequestHeaders.Remove("Authorization");await Login(owner,"transcodeOwner",pass);
        var fourth=await Issue(owner);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var storage=await db.Storages.SingleAsync(s=>s.MountPath=="/test");
            var addition=System.Text.Json.Nodes.JsonNode.Parse(storage.Addition)!.AsObject();
            addition["transcode"]=false;storage.Addition=addition.ToJsonString();storage.UpdatedAt=DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();await scope.ServiceProvider.GetRequiredService<MountService>().LoadAsync(storage);
        }
        await Read(fourth,HttpStatusCode.NotFound);await Deny(owner,Target("allowed"));
    }

    [Test]
    public async Task Experimental_Protected_Hls_Manifest_Segments_And_Exact_Revocation()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new GlobalTokenEpoch(null)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG")??FindSpriteFfmpeg();
        if(!string.IsNullOrEmpty(ffmpeg))
        {
            await factory.SetSettingAsync("transcode_ffmpeg_path",ffmpeg);
            await factory.Services.GetRequiredService<OpenList.Infrastructure.Transcode.TranscodeOptionsProvider>().RefreshAsync();
        }
        var fixture=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_HLS_SOURCE");
        var source=string.IsNullOrWhiteSpace(fixture)?SpriteFixture():File.ReadAllBytes(fixture);
        var profile=LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(source,hls:true);
        await Assert.That(profile).IsNotNull();
        await factory.WriteFileAsync("primary/allowed.mp4",source);
        var password=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("hlsOwner",password);await factory.SeedUserAsync("hlsOther",password);
        await Login(owner,"hlsOwner",password);await Login(other,"hlsOther",password);
        var lib=await CreateAndScan(owner,"/test/primary");long actor,item,file;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="hlsOwner").Select(u=>u.Id).SingleAsync();
            var row=await db.MediaFiles.IgnoreQueryFilters().SingleAsync();item=row.ItemId;file=row.Id;
        }
        await Save(owner,"media/manage/content-grade/libraries/"+lib,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Freeze(factory,owner,lib,1,actor,transport:true);
        var dto=(await Api(owner,"media/items/"+item+"/files"))[0];
        await Assert.That(dto.GetProperty("published_hls_available").GetBoolean()).IsTrue();
        await Assert.That((await Api(guest,"media/items/"+item+"/files"))[0].GetProperty("published_hls_available").GetBoolean()).IsFalse();
        if(profile!.Seconds>60)await Assert.That(dto.GetProperty("published_transcode_available").GetBoolean()).IsFalse();
        const string prefix="/api/media/playback/protected";
        var target=new{itemId=item,fileId=file};
        using(var r=await guest.PostAsJsonAsync(prefix+"/hls",target))await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        // Public items are visible to guests, but issuing generated playback
        // always requires a login. Additional-root owner restrictions are tested separately.
        if(string.IsNullOrEmpty(ffmpeg)||!File.Exists(ffmpeg))return;
        if(profile.Seconds>60)
        {
            await RunHlsEdgeAsync(owner,item,file,"owner");
            await RunHlsEdgeAsync(guest,item,file,"guest");
        }
        using var issue=await owner.PostAsJsonAsync(prefix+"/hls",target);
        await Assert.That(issue.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var playlist=(await issue.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("url").GetString()!;
        await Assert.That(playlist.StartsWith(prefix+"/hls/index.m3u8?grant=")).IsTrue();
        var token=playlist.Split('=')[1];
        using(var denied=await other.PostAsJsonAsync(prefix+"/revoke",new{token}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var busy=await owner.PostAsJsonAsync(prefix+"/hls",target))
            await Assert.That(busy.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        using var playlistResponse=await guest.GetAsync(playlist);
        await Assert.That(playlistResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(playlistResponse.Headers.CacheControl!.NoStore).IsTrue();
        await Assert.That(playlistResponse.Content.Headers.ContentType!.MediaType).IsEqualTo("application/vnd.apple.mpegurl");
        var m3u8=await playlistResponse.Content.ReadAsStringAsync();
        using(var cross=new HttpRequestMessage(HttpMethod.Get,playlist))
        {
            cross.Headers.TryAddWithoutValidation("Origin","https://invalid.example");
            using var denied=await guest.SendAsync(cross);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(denied.Headers.Contains("Access-Control-Allow-Origin")).IsFalse();
        }
        using(var withJwt=await owner.GetAsync(playlist))await Assert.That(withJwt.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var rangePlaylist=new HttpRequestMessage(HttpMethod.Get,playlist))
        {
            rangePlaylist.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
            using var denied=await guest.SendAsync(rangePlaylist);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.RequestedRangeNotSatisfiable);
        }
        await Assert.That(m3u8.Contains("#EXT-X-INDEPENDENT-SEGMENTS")).IsTrue();
        await Assert.That(m3u8.Contains("#EXT-X-MAP:URI=\"init.mp4?grant="+token+"\"")).IsTrue();
        var parts=m3u8.Split('\n').Where(l=>l.StartsWith("s",StringComparison.Ordinal)&&l.Contains(".m4s?grant=")).ToArray();
        await Assert.That(parts.Length>1&&parts.Length<=46).IsTrue();
        var duration=m3u8.Split('\n').Where(l=>l.StartsWith("#EXTINF:",StringComparison.Ordinal))
            .Sum(l=>double.Parse(l[8..].TrimEnd(','),System.Globalization.CultureInfo.InvariantCulture));
        await Assert.That(Math.Abs(duration-profile.Seconds)<=0.5).IsTrue();
        string init=prefix+"/hls/init.mp4?grant="+token;
        using var initial=await guest.GetAsync(init);await Assert.That(initial.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var initBytes=await initial.Content.ReadAsByteArrayAsync();
        await Assert.That(initBytes.AsSpan(4,4).SequenceEqual("ftyp"u8)).IsTrue();
        using(var req=new HttpRequestMessage(HttpMethod.Head,init))
        {
            using var head=await guest.SendAsync(req);await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(head.Content.Headers.ContentLength).IsEqualTo((long)initBytes.Length);
            await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
            await Assert.That(head.Headers.CacheControl!.NoStore).IsTrue();
        }
        // Real players fetch the initialization and the first segment
        // simultaneously. Both exact read snapshots must succeed on Windows.
        using(var initParallel=new HttpRequestMessage(HttpMethod.Get,init))
        using(var firstParallel=new HttpRequestMessage(HttpMethod.Get,prefix+"/hls/"+parts[0]))
        {
            var parallel=await Task.WhenAll(guest.SendAsync(initParallel),guest.SendAsync(firstParallel));
            foreach(var response in parallel)
                using(response)await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        foreach(var part in parts)
        {
            using var segment=await guest.GetAsync(prefix+"/hls/"+part);
            await Assert.That(segment.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(segment.Headers.CacheControl!.NoStore).IsTrue();
            var data=await segment.Content.ReadAsByteArrayAsync();
            await Assert.That(data.AsSpan(4,4).SequenceEqual("moof"u8)).IsTrue();
        }
        foreach(var invalid in new[]{prefix+"/transcode-stream?grant="+token,prefix+"/direct-stream?grant="+token,
            prefix+"/hls/s000.m4s?grant="+token,prefix+"/hls/s999.m4s?grant="+token,playlist+"&file_id="+file,playlist+"&_r=1"})
        {
            using var denied=await guest.GetAsync(invalid);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        using(var request=new HttpRequestMessage(HttpMethod.Get,prefix+"/hls/"+parts[0]))
        {
            request.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,15);
            using var range=await guest.SendAsync(request);await Assert.That(range.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await range.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(16);
        }
        // Decode the complete real Kestrel HLS VOD using only its isolated
        // synthetic session capability. The test decoder receives no login JWT.
        if(!string.IsNullOrWhiteSpace(fixture))
        {
            var psi=new System.Diagnostics.ProcessStartInfo(ffmpeg){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true};
            // FFmpeg must not route the isolated localhost test via a proxy;
            // manifests are not byte-range resources, unlike media fragments.
            foreach(var key in new[]{"http_proxy","HTTP_PROXY","https_proxy","HTTPS_PROXY","all_proxy","ALL_PROXY"})
                psi.Environment.Remove(key);
            psi.Environment["NO_PROXY"]="127.0.0.1,localhost";
            foreach(var arg in new[]{"-hide_banner","-v","error","-nostdin","-protocol_whitelist","http,tcp,pipe",
                "-seekable","0","-allowed_extensions","mp4,m4s,m3u8","-i",new Uri(guest.BaseAddress!,playlist).AbsoluteUri,
                "-map","0:v:0","-progress","pipe:1","-f","null","-"})psi.ArgumentList.Add(arg);
            using var decoder=System.Diagnostics.Process.Start(psi)!;
            var stdout=decoder.StandardOutput.ReadToEndAsync();var stderr=decoder.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try{await decoder.WaitForExitAsync(timeout.Token);}
            catch(OperationCanceledException){if(!decoder.HasExited)decoder.Kill(entireProcessTree:true);throw;}
            var decoded=await stdout;var error=await stderr;
            if(decoder.ExitCode!=0)throw new InvalidOperationException("isolated HLS decoder: "+error.Replace(token,"<redacted>",StringComparison.Ordinal));
            var frameLines=decoded.Split('\n').Where(l=>l.StartsWith("frame=",StringComparison.Ordinal)).ToArray();
            await Assert.That(frameLines.Length>0&&decoded.Contains("progress=end",StringComparison.Ordinal)).IsTrue();
            int frameCount=int.Parse(frameLines[^1][6..].Trim(),System.Globalization.CultureInfo.InvariantCulture);
            await Assert.That(frameCount>=1700).IsTrue();
            if(Math.Abs(profile.Seconds-70)<=0.1)await Assert.That(frameCount).IsEqualTo(1750);
            var report=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_HLS_FFMPEG_REPORT");
            if(!string.IsNullOrWhiteSpace(report))
                await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{source_seconds=profile.Seconds,segments=parts.Length,decoded_frames=frameCount}));
            Console.WriteLine($"Actual protected HLS VOD decoded {frameCount} frames.");
        }
        var path=factory.ResolvePath("primary/allowed.mp4");var stamp=File.GetLastWriteTimeUtc(path);
        var changed=source.ToArray();changed[^1]^=1;File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
        using(var denied=await guest.GetAsync(prefix+"/hls/"+parts[0]))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        File.WriteAllBytes(path,source);File.SetLastWriteTimeUtc(path,stamp);
        using(var denied=await guest.GetAsync(playlist))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Experimental_Large_Local_Hls_Independent_Manifest_And_Native_Revocation()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new GlobalTokenEpoch(null)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG")??FindSpriteFfmpeg();
        if(!string.IsNullOrEmpty(ffmpeg))
        {
            await factory.SetSettingAsync("transcode_ffmpeg_path",ffmpeg);
            await factory.Services.GetRequiredService<OpenList.Infrastructure.Transcode.TranscodeOptionsProvider>().RefreshAsync();
        }
        var fixture=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_LARGE_SOURCE");
        var path=factory.ResolvePath("primary/allowed.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if(!string.IsNullOrWhiteSpace(fixture))
            File.Copy(fixture,path);
        else
        {
            // Small self-contained synthetic clip padded beyond the small
            // consumer's budget. Actual decoding uses a separate real fixture.
            var bytes=SpriteFixture();const int length=40*1024*1024;
            using var stream=File.Create(path);
            stream.Write(bytes);
            var header=new byte[8];System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header,(uint)(length-bytes.Length));
            "free"u8.CopyTo(header.AsSpan(4));stream.Write(header);stream.SetLength(length);
        }
        long sourceBytes=new FileInfo(path).Length;
        LibraryRootDraftEndpoints.LargeMp4Profile? profile;
        NativeSourceVersion? version;
        using(var source=File.OpenRead(path))
        {
            profile=LibraryRootDraftEndpoints.DescribeLargeMp4(source,default);
            version=NativeSourceVersionReader.Capture(source.SafeFileHandle);
        }
        await Assert.That(profile).IsNotNull();
        await Assert.That(sourceBytes>LibraryRootDraftEndpoints.TransportMaxBytes).IsTrue();
        var password=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("largeOwner",password);await factory.SeedUserAsync("largeOther",password);
        await Login(owner,"largeOwner",password);await Login(other,"largeOther",password);
        var lib=await CreateAndScan(owner,"/test/primary");long actor,item,file;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="largeOwner").Select(u=>u.Id).SingleAsync();
            var row=await db.MediaFiles.IgnoreQueryFilters().SingleAsync();item=row.ItemId;file=row.Id;
        }
        await Save(owner,"media/manage/content-grade/libraries/"+lib,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Freeze(factory,owner,lib,1,actor,transport:true,large:true);
        var dto=(await Api(owner,"media/items/"+item+"/files"))[0];
        await Assert.That(dto.GetProperty("published_transport_available").GetBoolean()).IsFalse();
        await Assert.That(dto.GetProperty("published_transcode_available").GetBoolean()).IsFalse();
        await Assert.That((await Api(guest,"media/items/"+item+"/files"))[0].GetProperty("published_hls_available").GetBoolean()).IsFalse();
        const string prefix="/api/media/playback/protected";
        var target=new{itemId=item,fileId=file};
        foreach(var route in new[]{"/direct","/transcode","/mpv/request"})
            using(var r=await owner.PostAsJsonAsync(prefix+route,target))await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var r=await guest.PostAsJsonAsync(prefix+"/hls",target))await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        if(version==null)
        {
            await Assert.That(Environment.GetEnvironmentVariable("OPENLIST_NATIVE_VERSION_STRICT")=="1").IsFalse();
            await Assert.That(dto.GetProperty("published_hls_available").GetBoolean()).IsFalse();
            using var denied=await owner.PostAsJsonAsync(prefix+"/hls",target);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            return;
        }
        await Assert.That(dto.GetProperty("published_hls_available").GetBoolean()).IsTrue();
        string digest;
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentLargePlaybackManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            digest=manifest.EvidenceDigest;
            var rows=JsonSerializer.Deserialize<LibraryRootDraftEndpoints.LargePlaybackEvidence[]>(manifest.EvidenceJson)!;
            await Assert.That(rows.Length).IsEqualTo(1);
            await Assert.That(rows[0].Seal.Version).IsEqualTo(version);
            await Assert.That(rows[0].Profile).IsEqualTo(profile);
            await Assert.That(rows[0].Size).IsEqualTo(sourceBytes);
            await Assert.That(manifest.EvidenceJson.Contains(path,StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(await db.MediaContentTransportManifests.CountAsync()).IsEqualTo(0);
            var previous=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationTransport",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(previous);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content large playback")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
            await db.MediaContentLargePlaybackManifests.ExecuteDeleteAsync();
        }
        await Assert.That((await Api(owner,"media/items/"+item+"/files"))[0].GetProperty("published_hls_available").GetBoolean()).IsFalse();
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentLargePlaybackManifests.Select(m=>m.EvidenceDigest).SingleAsync()).IsEqualTo(digest);
        }
        await Api(guest,"media/items?library_id="+lib,code:404);
        await ActivateRestored(owner,lib);
        // Actual decoder/browser is opt-in with a synthetic, genuinely large
        // fast-start source, not the padded shape-only ordinary CI fixture.
        if(!string.IsNullOrWhiteSpace(fixture)&&!string.IsNullOrEmpty(ffmpeg)&&File.Exists(ffmpeg))
        {
            await RunHlsEdgeAsync(owner,item,file,"large-owner");
            // A real browser may still be reading the original large file
            // while requesting compatibility. The read-only stream must not
            // lock the native verifier out as if the source were tampered.
            using var original=await guest.GetAsync("/api/media/items/"+item+"/stream?file="+Uri.EscapeDataString("/test/primary/allowed.mp4"),
                HttpCompletionOption.ResponseHeadersRead);
            await Assert.That(original.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(original.Content.Headers.ContentLength).IsEqualTo(sourceBytes);
            using var issue=await owner.PostAsJsonAsync(prefix+"/hls",target);
            await Assert.That(issue.StatusCode).IsEqualTo(HttpStatusCode.OK);
            original.Dispose();
            var url=(await issue.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("url").GetString()!;
            var token=url.Split('=')[1];
            using(var response=await guest.GetAsync(url))
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                var text=await response.Content.ReadAsStringAsync();
                var segments=text.Split('\n').Where(l=>l.StartsWith("s",StringComparison.Ordinal)&&l.Contains(".m4s?grant=")).ToArray();
                await Assert.That(segments.Length>1).IsTrue();
                var duration=text.Split('\n').Where(l=>l.StartsWith("#EXTINF:",StringComparison.Ordinal))
                    .Sum(l=>double.Parse(l[8..].TrimEnd(','),System.Globalization.CultureInfo.InvariantCulture));
                await Assert.That(Math.Abs(duration-profile!.Input.Seconds)<=0.5).IsTrue();
                var init=prefix+"/hls/init.mp4?grant="+token;
                var reads=await Task.WhenAll(guest.GetAsync(init),guest.GetAsync(prefix+"/hls/"+segments[0]));
                foreach(var r in reads)using(r)await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.OK);
                foreach(var segment in segments)
                {
                    using var r=await guest.GetAsync(prefix+"/hls/"+segment);
                    await Assert.That(r.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That((await r.Content.ReadAsByteArrayAsync()).AsSpan(4,4).SequenceEqual("moof"u8)).IsTrue();
                }
                using(var cross=await guest.GetAsync(prefix+"/direct-stream?grant="+token))
                    await Assert.That(cross.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using(var cross=await other.PostAsJsonAsync(prefix+"/revoke",new{token}))
                    await Assert.That(cross.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using(var head=await guest.SendAsync(new HttpRequestMessage(HttpMethod.Head,init)))
                    await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
            }
            // Actual FFmpeg decodes the whole HTTP HLS VOD from the isolated
            // capability, without a user JWT or shared resource path.
            var psi=new System.Diagnostics.ProcessStartInfo(ffmpeg){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var key in new[]{"http_proxy","HTTP_PROXY","https_proxy","HTTPS_PROXY","all_proxy","ALL_PROXY"})psi.Environment.Remove(key);
            psi.Environment["NO_PROXY"]="127.0.0.1,localhost";
            foreach(var arg in new[]{"-hide_banner","-v","error","-nostdin","-protocol_whitelist","http,tcp,pipe",
                "-seekable","0","-allowed_extensions","mp4,m4s,m3u8","-i",new Uri(guest.BaseAddress!,url).AbsoluteUri,
                "-map","0:v:0","-progress","pipe:1","-f","null","-"})psi.ArgumentList.Add(arg);
            using(var decoder=System.Diagnostics.Process.Start(psi)!)
            {
                var stdout=decoder.StandardOutput.ReadToEndAsync();var stderr=decoder.StandardError.ReadToEndAsync();
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try{await decoder.WaitForExitAsync(timeout.Token);}
                catch(OperationCanceledException){if(!decoder.HasExited)decoder.Kill(entireProcessTree:true);throw;}
                var decoded=await stdout;var error=await stderr;
                if(decoder.ExitCode!=0)throw new InvalidOperationException("isolated large HLS decoder: "+error.Replace(token,"<redacted>",StringComparison.Ordinal));
                var frames=decoded.Split('\n').Where(l=>l.StartsWith("frame=",StringComparison.Ordinal)).ToArray();
                await Assert.That(frames.Length>0&&decoded.Contains("progress=end",StringComparison.Ordinal)).IsTrue();
                int count=int.Parse(frames[^1][6..].Trim(),System.Globalization.CultureInfo.InvariantCulture);
                await Assert.That(count>=100).IsTrue();
                if(Math.Abs(profile!.Input.Seconds-12)<.1)await Assert.That(count).IsEqualTo(300);
                var report=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_LARGE_FFMPEG_REPORT");
                if(!string.IsNullOrWhiteSpace(report))
                    await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new{source_bytes=sourceBytes,seconds=profile.Input.Seconds,decoded_frames=count}));
                Console.WriteLine($"Actual large protected HLS decoded {count} frames.");
            }
            // Resource hide/password rules constrain guests, not signed-in
            // administrators, in this single-administrator product.
            await factory.SeedMetaAsync(new Meta{Path="/test/primary",Hide="^allowed[.]mp4$",HideSub=true});
            using(var denied=await guest.GetAsync("/api/media/items/"+item+"/stream?file="+Uri.EscapeDataString("/test/primary/allowed.mp4")))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var permitted=await guest.GetAsync(url))await Assert.That(permitted.StatusCode).IsEqualTo(HttpStatusCode.OK);
            // A current media suppression, however, removes the file from
            // the exact publication intersection for every actor.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                db.MediaSuppressions.Add(new(){FileId=file,ItemId=item,LibraryId=lib});
                await db.SaveChangesAsync();
            }
            using(var denied=await guest.GetAsync(url))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var denied=await owner.PostAsJsonAsync(prefix+"/hls",target))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.Metas.Where(m=>m.Path=="/test/primary").ExecuteDeleteAsync();
                await db.MediaSuppressions.Where(m=>m.FileId==file&&m.ItemId==item&&m.LibraryId==lib).ExecuteDeleteAsync();
            }
            using(var old=await guest.GetAsync(url))await Assert.That(old.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var next=await owner.PostAsJsonAsync(prefix+"/hls",target))
            {
                await Assert.That(next.StatusCode).IsEqualTo(HttpStatusCode.OK);
                url=(await next.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("url").GetString()!;
            }
            // Keep exact length and mtime, mutate a single byte. Native change
            // stamp revokes the already-produced immutable output; restoration
            // of that byte/mtime cannot resurrect the old grant.
            var stamp=File.GetLastWriteTimeUtc(path);int lastByte;
            using(var source=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                source.Position=source.Length-1;lastByte=source.ReadByte();source.Position=source.Length-1;source.WriteByte((byte)(lastByte^1));
            }
            File.SetLastWriteTimeUtc(path,stamp);
            using(var denied=await guest.GetAsync(url))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var denied=await owner.PostAsJsonAsync(prefix+"/hls",target))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var source=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
            {source.Position=source.Length-1;source.WriteByte((byte)lastByte);}
            File.SetLastWriteTimeUtc(path,stamp);
            using(var denied=await guest.GetAsync(url))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That((await Api(owner,"media/items/"+item+"/files"))[0].GetProperty("published_hls_available").GetBoolean()).IsFalse();
        }
    }

    [Test]
    public async Task Experimental_Published_Sprite_Exact_Source_No_Legacy_Decoder()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        await factory.SetSettingAsync("thumb_enable","true");
        await factory.SetSettingAsync("thumb_video_enable","true");
        // Reproducible silent 32x32 testsrc2, 10 fps/10 seconds, libx264,
        // CRF34, yuv420p, movflags +faststart. No actual user media.
        var video=SpriteFixture();
        await Assert.That(LibraryRootDraftEndpoints.IsFaststartSpriteMp4(video)).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.IsFaststartSpriteMp4("not a movie"u8)).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.IsFaststartSpriteMp4(video.AsSpan(0,video.Length-1))).IsFalse();
        var ffmpeg=FindSpriteFfmpeg();
        bool decode=ffmpeg!=null;
        if(decode)await factory.SetSettingAsync("thumb_ffmpeg_path",ffmpeg!);
        foreach(var name in new[]{"Good/movie","Neighbor/neighbor","Pending/pending"})
            await factory.WriteFileAsync("primary/"+name+".mp4",video);
        await factory.WriteFileAsync("primary/Bad/bad.mp4",[1,2,3,4]);
        await factory.WriteFileAsync("legacy/legacy.mp4",video);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("spriteOwner",pass);await Login(owner,"spriteOwner",pass);
        long lib=await CreateAndScan(owner,"/test/primary"),legacy=await CreateAndScan(owner,"/test/legacy"),actor;
        Dictionary<string,(long Item,long File)> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="spriteOwner").Select(u=>u.Id).SingleAsync();
            var files=await db.MediaFiles.IgnoreQueryFilters().ToListAsync();
            foreach(var f in files)f.DurationSeconds=10;
            await db.SaveChangesAsync();
            ids=files.ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.ItemId,f.Id));
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=ids["pending"].File,review="pending"});
        await Freeze(factory,owner,lib,2,actor);
        string Route(string movie)=>$"/api/media/items/{ids[movie].Item}/sprite?file_id={ids[movie].File}";
        async Task Hint(HttpClient client,string movie,bool available)
        {
            var files=(await Api(client,"media/items/"+ids[movie].Item+"/files")).EnumerateArray().ToArray();
            await Assert.That(files.Single().GetProperty("published_sprite_available").GetBoolean()).IsEqualTo(available);
        }
        async Task Check(HttpClient client,string url,HttpStatusCode code)
        {
            using var r=await client.GetAsync(url);
            await Assert.That(r.StatusCode).IsEqualTo(code);
            if(code!=HttpStatusCode.OK)return;
            await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
            await Assert.That(r.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
            if(url.Contains("meta=1",StringComparison.Ordinal))
            {
                var data=(await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
                await Assert.That(data.GetProperty("columns").GetInt32()).IsEqualTo(10);
                await Assert.That(data.GetProperty("rows").GetInt32()).IsEqualTo(10);
                await Assert.That(data.GetProperty("url").GetString()).IsEqualTo(Route("movie"));
            }
            else
            {
                await Assert.That(r.Content.Headers.ContentType!.MediaType).IsEqualTo("image/jpeg");
                await Assert.That(r.Headers.GetValues("X-Sprite-Columns").Single()).IsEqualTo("10");
                await Assert.That(r.Headers.GetValues("X-Sprite-Rows").Single()).IsEqualTo("10");
                using var bitmap=SkiaSharp.SKBitmap.Decode(await r.Content.ReadAsByteArrayAsync());
                await Assert.That(bitmap.Width).IsEqualTo(1600);await Assert.That(bitmap.Height).IsEqualTo(900);
                await Assert.That(bitmap.GetPixel(10,10)).IsNotEqualTo(bitmap.GetPixel(65,30));
            }
        }
        await Hint(guest,"movie",true);await Hint(guest,"bad",false);
        if(decode)
        {
            await Check(guest,Route("movie")+"&meta=1",HttpStatusCode.OK);
            await Check(guest,Route("movie"),HttpStatusCode.OK);
            await Check(owner,Route("movie"),HttpStatusCode.OK);
            await RunSpriteEdgeAsync(guest,ids["movie"].Item,ids["movie"].File,"primary");
            await RunSpriteEdgeAsync(owner,ids["movie"].Item,ids["movie"].File,"owner");
        }
        await Check(guest,$"/api/media/items/{ids["movie"].Item}/sprite",HttpStatusCode.NotFound);
        await Check(guest,$"/api/media/items/{ids["movie"].Item}/sprite?file_id={ids["neighbor"].File}",HttpStatusCode.NotFound);
        foreach(var movie in new[]{"bad","pending","legacy"})await Check(guest,Route(movie),HttpStatusCode.NotFound);
        var path=factory.ResolvePath("primary/Good/movie.mp4");var stamp=File.GetLastWriteTimeUtc(path);
        var changed=video.ToArray();changed[^1]^=1;
        File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
        await Hint(guest,"movie",true);
        await Check(guest,Route("movie"),HttpStatusCode.NotFound);
        await Check(guest,Route("movie")+"&meta=1",HttpStatusCode.NotFound);
        if(decode)await RunSpriteEdgeAsync(guest,ids["movie"].Item,ids["movie"].File,"tampered");
        File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,stamp);
        if(decode)await Check(guest,Route("movie"),HttpStatusCode.OK);
        await factory.SetSettingAsync("thumb_enable","false");
        await Hint(guest,"movie",false);await Check(guest,Route("movie"),HttpStatusCode.NotFound);
        await factory.SetSettingAsync("thumb_enable","true");
        await factory.SeedMetaAsync(new Meta{Path="/test/primary/Good",Hide="^movie[.]mp4$",HideSub=true});
        await Check(guest,Route("movie"),HttpStatusCode.NotFound);
        if(decode)await RunSpriteEdgeAsync(guest,ids["movie"].Item,ids["movie"].File,"hidden");
        if(decode)await Check(owner,Route("movie"),HttpStatusCode.OK);
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentSpriteManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(JsonDocument.Parse(manifest.EvidenceJson).RootElement.GetArrayLength()).IsEqualTo(2);
            var previous=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationPersonArtwork",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(previous);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content sprite")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
            await db.MediaContentSpriteManifests.ExecuteDeleteAsync();
        }
        await Check(owner,Route("movie"),HttpStatusCode.NotFound);
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentSpriteManifests.CountAsync()).IsEqualTo(1);
        }
        await Check(guest,Route("movie"),HttpStatusCode.NotFound);
        await Check(owner,Route("movie"),HttpStatusCode.NotFound);
        await ActivateRestored(owner,lib);
        if(decode)await Check(owner,Route("movie"),HttpStatusCode.OK);
        Console.WriteLine("Actual FFmpeg decoding exercised: "+decode);
    }

    [Test]
    public async Task Experimental_Published_Sidecars_Real_Kestrel_Use_Opaque_Immutable_Evidence()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();
        byte[] Bytes(string s)=>System.Text.Encoding.UTF8.GetBytes(s);
        byte[] srt=Bytes("1\n00:00:01,000 --> 00:00:02,000\nFirst\n");
        byte[] vtt=Bytes("WEBVTT\n\n00:01.000 --> 00:02.000\nSecond\n");
        byte[] xml=Bytes("<i><d p='1,1,25,16777215'>Synthetic</d></i>");
        byte[] json=Bytes("""[{"c":"1,1,25,16777215","m":"Synthetic"}]""");
        foreach(var name in new[]{"Good/movie","Neighbor/neighbor","Pending/pending","Bad/bad","Ambiguous/clip","Ambiguous/clip.en"})
            await factory.WriteFileAsync("primary/"+name+".mp4",TrackVideo([1,2,3]));
        await factory.WriteFileAsync("primary/Good/movie.srt",srt);
        await factory.WriteFileAsync("primary/Good/movie.en.vtt",vtt);
        await factory.WriteFileAsync("primary/Good/movie.danmaku.xml",xml);
        await factory.WriteFileAsync("primary/Good/movie.danmaku.json",json);
        await factory.WriteFileAsync("primary/Good/unrelated.srt",srt);
        await factory.WriteFileAsync("primary/Neighbor/neighbor.srt",srt);
        await factory.WriteFileAsync("primary/Pending/pending.srt",srt);
        await factory.WriteFileAsync("primary/Bad/bad.srt",Bytes("not a subtitle"));
        await factory.WriteFileAsync("primary/Bad/bad.danmaku.xml",Bytes("<!DOCTYPE i [<!ENTITY x SYSTEM 'file:///invalid'>]><i><d p='1,1,25,16777215'>&x;</d></i>"));
        await factory.WriteFileAsync("primary/Bad/bad.danmaku.json",Bytes("""{"secret":"not a danmaku"}"""));
        await factory.WriteFileAsync("primary/Ambiguous/clip.en.srt",srt);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("sidecarOwner",pass);
        await Login(owner,"sidecarOwner",pass);
        long lib=await CreateAndScan(owner,"/test/primary"),actor;
        Dictionary<string,(long Item,long File)> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="sidecarOwner").Select(u=>u.Id).SingleAsync();
            var files=await (from f in db.MediaFiles.IgnoreQueryFilters() join i in db.MediaItems.IgnoreQueryFilters() on f.ItemId equals i.Id
                where i.LibraryId==lib select f).ToListAsync();
            ids=files.ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.ItemId,f.Id));
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=ids["pending"].File,review="pending"});
        await Freeze(factory,owner,lib,2,actor);
        async Task<JsonElement[]> List(HttpClient client,string movie,string kind)
            =>(await Api(client,$"media/items/{ids[movie].Item}/{kind}")).EnumerateArray().ToArray();
        async Task Check(HttpClient client,string movie,string kind,string key,HttpStatusCode status,byte[]? data=null)
        {
            using var response=await client.GetAsync($"/api/media/items/{ids[movie].Item}/{kind}/raw?file={Uri.EscapeDataString(key)}");
            await Assert.That(response.StatusCode).IsEqualTo(status);
            if(data!=null)
            {
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(data)).IsTrue();
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("text/plain");
            }
        }
        var dto=await Api(guest,"media/items/"+ids["movie"].Item);
        await Assert.That(dto.GetProperty("content_protected").GetBoolean()).IsTrue();
        await Assert.That(dto.GetProperty("published_subtitles_available").GetBoolean()).IsTrue();
        await Assert.That(dto.GetProperty("published_danmaku_available").GetBoolean()).IsTrue();
        var badDto=await Api(guest,"media/items/"+ids["bad"].Item);
        await Assert.That(badDto.GetProperty("published_subtitles_available").GetBoolean()).IsFalse();
        await Assert.That(badDto.GetProperty("published_danmaku_available").GetBoolean()).IsFalse();
        await RunTrackEdgeAsync(guest,ids["movie"].Item,"primary",ids["neighbor"].Item);
        await RunTrackEdgeAsync(owner,ids["movie"].Item,"primary-owner",ids["neighbor"].Item);
        var subs=await List(guest,"movie","subtitles");
        var dan=await List(guest,"movie","danmaku");
        await Assert.That(subs.Length).IsEqualTo(2);await Assert.That(dan.Length).IsEqualTo(2);
        string Key(JsonElement[] rows,string format)=>rows.Single(r=>r.GetProperty("format").GetString()==format).GetProperty("path").GetString()!;
        var srtKey=Key(subs,"srt");
        await Assert.That(subs.Concat(dan).All(r=>r.GetProperty("path").GetString()!.StartsWith("published:")&&
            r.GetProperty("video_path").GetString()=="/test/primary/Good/movie.mp4")).IsTrue();
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.OK,srt);
        await Check(guest,"movie","subtitles",Key(subs,"vtt"),HttpStatusCode.OK,vtt);
        await Check(guest,"movie","danmaku",Key(dan,"xml"),HttpStatusCode.OK,xml);
        await Check(guest,"movie","danmaku",Key(dan,"json"),HttpStatusCode.OK,json);
        await Check(guest,"neighbor","subtitles",srtKey,HttpStatusCode.NotFound);
        await Check(guest,"movie","danmaku",srtKey,HttpStatusCode.NotFound);
        await Check(guest,"movie","subtitles","/test/primary/Good/movie.srt",HttpStatusCode.NotFound);
        await Check(guest,"movie","subtitles","https://invalid.example/movie.srt",HttpStatusCode.NotFound);
        foreach(var title in new[]{"pending","bad","clip","clip.en"})
            await Assert.That((await List(guest,title,"subtitles")).Length).IsEqualTo(0);
        await Assert.That((await List(guest,"bad","danmaku")).Length).IsEqualTo(0);
        await factory.WriteFileAsync("primary/Good/movie.zh.srt",srt);
        await Assert.That((await List(guest,"movie","subtitles")).Length).IsEqualTo(2);
        var path=factory.ResolvePath("primary/Good/movie.srt");
        var stamp=File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path,Bytes("1\n00:00:01,000 --> 00:00:02,000\nOther\n"));File.SetLastWriteTimeUtc(path,stamp);
        await Assert.That((await List(guest,"movie","subtitles")).Length).IsEqualTo(2);
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        await RunTrackEdgeAsync(guest,ids["movie"].Item,"tampered");
        File.WriteAllBytes(path,srt);File.SetLastWriteTimeUtc(path,stamp);
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.OK,srt);
        File.Delete(path);
        await Assert.That((await List(guest,"movie","subtitles")).Length).IsEqualTo(1);
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        File.WriteAllBytes(path,srt);File.SetLastWriteTimeUtc(path,stamp);
        await factory.SeedMetaAsync(new Meta{Path="/test/primary/Good",Hide="^movie[.]srt$",HideSub=true});
        await Assert.That((await List(guest,"movie","subtitles")).Length).IsEqualTo(1);
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        await Check(owner,"movie","subtitles",srtKey,HttpStatusCode.OK,srt);
        await RunTrackEdgeAsync(guest,ids["movie"].Item,"hidden");
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentSidecarManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(JsonDocument.Parse(manifest.EvidenceJson).RootElement.GetArrayLength()).IsEqualTo(5);
            var previous=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationArtwork",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(previous);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content sidecar")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();
            await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
            await db.MediaContentSidecarManifests.ExecuteDeleteAsync();
        }
        await Assert.That((await List(owner,"movie","subtitles")).Length).IsEqualTo(0);
        await Check(owner,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentSidecarManifests.CountAsync()).IsEqualTo(1);
        }
        await Check(guest,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        await Check(owner,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
        await ActivateRestored(owner,lib);
        await Check(owner,"movie","subtitles",srtKey,HttpStatusCode.OK,srt);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Storages.Where(s=>s.MountPath=="/test").ExecuteUpdateAsync(s=>s.SetProperty(m=>m.Disabled,true));
        }
        await Check(owner,"movie","subtitles",srtKey,HttpStatusCode.NotFound);
    }


    [Test]
    public async Task Experimental_Frozen_Publication_Real_Kestrel_Intersects_Source_ACL_And_Fails_Closed()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true);
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
            var address=guest.BaseAddress!;
            await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port>0).IsTrue();
            await factory.SeedStorageAsync();
            var fixtureNames=new[]{"Public/pub","Restricted/restricted","Pending/pending","Meta/privateclip","Hidden/hiddenclip",
                "Changed/changed","Revision/revision","Mixed/mixfirst","Mixed2/mixsecond"};
            foreach(var path in fixtureNames)await factory.WriteFileAsync("primary/"+path+".mp4",[1,2,3,4]);
            await factory.WriteFileAsync("legacy/legacy.mp4",[5,6,7]);
            await factory.WriteFileAsync("priv/private.mp4",[8,9,10]);
            var pass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("policyOwner",pass);await factory.SeedUserAsync("policyOther",pass);
            await Login(owner,"policyOwner",pass);await Login(other,"policyOther",pass);
            var id=await CreateAndScan(owner,"/test/primary");
            var legacy=await CreateAndScan(owner,"/test/legacy");
            var priv=await CreateAndScan(owner,"/test/priv",true);
            long actor;
            Dictionary<string,(long File,long Item,string Path)> entries;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="policyOwner").Select(u=>u.Id).SingleAsync();
                var files=await (from f in db.MediaFiles.IgnoreQueryFilters() join i in db.MediaItems.IgnoreQueryFilters()
                                 on f.ItemId equals i.Id where i.LibraryId==id select f).AsNoTracking().ToListAsync();
                entries=files.ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.Id,f.ItemId,f.Path));
                // A real mixed item, one constituent will be pending and therefore
                // must block the entire item and even the public constituent's bytes.
                var first=entries["mixfirst"];var second=entries["mixsecond"];
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==entries["pub"].Item)
                    .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,entries["pending"].Path));
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==second.File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,first.Item));
                entries["mixsecond"]=(second.File,first.Item,second.Path);
            }
            var grade="media/manage/content-grade/libraries/"+id;
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=entries["restricted"].File,grade="restricted",review="approved"});
            await Save(owner,grade,new{expectedRevision=2,scope="file",fileId=entries["pending"].File,review="pending"});
            await Save(owner,grade,new{expectedRevision=3,scope="file",fileId=entries["mixsecond"].File,review="pending"});
            string list="media/items?library_id="+id;
            var old=(await Api(guest,list)).GetProperty("content").EnumerateArray().Select(i=>i.GetProperty("id").GetInt64()).ToHashSet();
            await Assert.That(old.Contains(entries["pending"].Item)).IsTrue();
            var frozen=await Freeze(factory,owner,id,4,actor);
            Console.WriteLine("REAL KESTREL loopback port="+address.Port+" publication="+frozen);
            async Task<HashSet<long>> ReadIds(HttpClient client,string path)
                => (await Api(client,path)).GetProperty("content").EnumerateArray().Select(i=>i.GetProperty("id").GetInt64()).ToHashSet();
            async Task CheckStream(HttpClient client,string key,HttpStatusCode status,bool head=false)
            {
                var entry=entries[key];
                using var req=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,
                    "/api/media/items/"+entry.Item+"/stream?file="+Uri.EscapeDataString(entry.Path));
                if(!head)req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
                using var response=await client.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(status);
                if(status==HttpStatusCode.PartialContent)
                    await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2})).IsTrue();
            }
            var anon=await ReadIds(guest,list);
            await Assert.That(anon.Contains(entries["pub"].Item)).IsTrue();
            await Assert.That(anon.Contains(entries["restricted"].Item)).IsFalse();
            await Assert.That(anon.Contains(entries["pending"].Item)).IsFalse();
            await Assert.That(anon.Contains(entries["mixfirst"].Item)).IsFalse();
            var authenticated=await ReadIds(owner,list);
            await Assert.That(authenticated.Contains(entries["restricted"].Item)).IsTrue();
            await Assert.That(authenticated.Contains(entries["pending"].Item)).IsFalse();
            await Assert.That((await ReadIds(other,list)).Contains(entries["restricted"].Item)).IsTrue();
            var detail=await Api(guest,"media/items/"+entries["pub"].Item);
            await Assert.That(!detail.TryGetProperty("poster_path",out var poster)||poster.ValueKind==JsonValueKind.Null).IsTrue();
            await CheckStream(guest,"pub",HttpStatusCode.PartialContent);
            await CheckStream(guest,"pub",HttpStatusCode.OK,head:true);
            await CheckStream(guest,"restricted",HttpStatusCode.NotFound);
            await CheckStream(owner,"restricted",HttpStatusCode.PartialContent);
            await CheckStream(owner,"pending",HttpStatusCode.NotFound);
            await CheckStream(guest,"mixfirst",HttpStatusCode.NotFound);
            await Api(guest,"media/items/"+entries["restricted"].Item,code:404);
            await Api(owner,"media/items/"+entries["pending"].Item+"/files",code:404);
            var q=await Api(guest,"media/items/query",new{library_id=id,page=1,per_page=200});
            await Assert.That(q.GetProperty("total").GetInt32()).IsEqualTo(anon.Count);
            var stats=await Api(guest,"media/stats?library_id="+id);
            await Assert.That(stats.GetProperty("item_count").GetInt32()).IsEqualTo(anon.Count);
            var home=await Api(guest,"media/home?limit=60");
            await Assert.That(home.GetProperty("recently_added").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==entries["pending"].Item)).IsFalse();
            await Api(guest,"media/facets?library_id="+id);
            await Assert.That((await Api(guest,"media/search?q=pending")).GetProperty("items").GetArrayLength()).IsEqualTo(0);
            await Assert.That((await ReadIds(guest,"media/items?library_id="+legacy)).Count).IsEqualTo(1);
            await Api(guest,"media/items?library_id="+priv,code:404);
            using(var blocked=await guest.GetAsync("/jellyfin/System/Info/Public"))
                await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.OK);
            // Incomplete consumers cannot accidentally run in experimental mode.
            using(var noArt=await guest.GetAsync("/api/media/items/"+entries["pub"].Item+"/image"))await Assert.That(noArt.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

            // Resource ACL is evaluated live, not copied from a stale snapshot.
            await factory.SeedMetaAsync(new Meta{Path="/test/primary/Meta",Password="qa-secret",PSub=true});
            await factory.SeedMetaAsync(new Meta{Path="/test/primary/Hidden",Hide="^hiddenclip[.]mp4$",HideSub=true});
            var afterAcl=await ReadIds(guest,list);
            await Assert.That(afterAcl.Contains(entries["privateclip"].Item)).IsFalse();
            await Assert.That(afterAcl.Contains(entries["hiddenclip"].Item)).IsFalse();
            await CheckStream(guest,"privateclip",HttpStatusCode.NotFound);
            await CheckStream(guest,"hiddenclip",HttpStatusCode.NotFound);
            await CheckStream(owner,"privateclip",HttpStatusCode.PartialContent);
            await CheckStream(owner,"hiddenclip",HttpStatusCode.PartialContent);
            // A draft edit does not change the independently frozen publication.
            await Save(owner,grade,new{expectedRevision=4,scope="library",grade="restricted",visibility="private",review="rejected"});
            var candidatePath=grade+"/projection";
            var oldCandidate=(await Api(owner,candidatePath)).GetProperty("projectionId").GetString();
            var renewedPreview=await Api(owner,candidatePath+"/preview",new{expectedRevision=5,expectedProjectionId=oldCandidate});
            var renewed=await Api(owner,candidatePath+"/confirm",new{previewId=renewedPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Assert.That(renewed.GetProperty("projectionId").GetString()!=oldCandidate).IsTrue();
            detail=await Api(guest,"media/items/"+entries["pub"].Item);
            await Assert.That(!detail.TryGetProperty("poster_path",out poster)||poster.ValueKind==JsonValueKind.Null).IsTrue();
            await CheckStream(guest,"pub",HttpStatusCode.PartialContent);
            // Same-size changes with a changed physical file stamp, and index
            // revision changes, fail closed even if the ID remains stable.
            var changed=factory.ResolvePath("primary/Changed/changed.mp4");
            File.WriteAllBytes(changed,[9,9,9,9]);File.SetLastWriteTimeUtc(changed,DateTime.UtcNow.AddMinutes(-5));
            await CheckStream(guest,"changed",HttpStatusCode.NotFound);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==entries["revision"].File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Revision,f=>f.Revision+1));
                await factory.WriteFileAsync("primary/Public/new.mp4",[7,7,7]);
                db.MediaFiles.Add(new MediaFile{ItemId=entries["pub"].Item,Path="/test/primary/Public/new.mp4",Size=3,Availability=MediaAvailability.Available});
                await factory.WriteFileAsync("primary/New/new-item.mp4",[9,8,7]);
                var newItem=new MediaItem{LibraryId=id,Type=MediaLibraryType.Movie,Title="New Unreviewed Item",DirectoryPath="/test/primary/New"};
                db.MediaItems.Add(newItem);await db.SaveChangesAsync();
                db.MediaFiles.Add(new MediaFile{ItemId=newItem.Id,Path="/test/primary/New/new-item.mp4",Size=3,Availability=MediaAvailability.Available});
                await db.SaveChangesAsync();
                entries["new-item"]=(await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==newItem.Id).Select(f=>f.Id).SingleAsync(),newItem.Id,"/test/primary/New/new-item.mp4");
            }
            await CheckStream(guest,"new-item",HttpStatusCode.NotFound);
            await Api(owner,"media/items/"+entries["new-item"].Item,code:404);
            await CheckStream(guest,"revision",HttpStatusCode.NotFound);
            await CheckStream(guest,"pub",HttpStatusCode.NotFound);
            await Api(owner,"media/items/"+entries["pub"].Item+"/files",code:404);
            await Assert.That((await ReadIds(guest,"media/items?library_id="+legacy)).Count).IsEqualTo(1);
            // Publication corruption excludes the entire protected library, not
            // an inferred open fallback; legacy remains unaffected.
            using var archive=new MemoryStream();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(1);
                var header=await db.MediaContentPublications.SingleAsync();
                await Assert.That(header.PublicationId).IsEqualTo(frozen);
                var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyProjection",StringComparison.Ordinal));
                bool refused=false;
                try{await db.GetService<IMigrator>().MigrateAsync(prior);}
                catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&pg.MessageText.Contains("Clear content publication")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
                await Assert.That(refused).IsTrue();
                await db.Database.MigrateAsync();
                var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
                await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
                await db.MediaContentPublishedRows.Where(r=>r.LibraryId==id&&r.FileId==entries["restricted"].File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Audience,"public"));
            }
            await Api(guest,list,code:404);
            await CheckStream(owner,"restricted",HttpStatusCode.NotFound);
            archive.Position=0;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
                await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
                await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(1);
                await Assert.That(await db.MediaContentPublishedRows.CountAsync()).IsEqualTo((await db.MediaContentPublications.SingleAsync()).ItemCount+(await db.MediaContentPublications.SingleAsync()).FileCount);
            }
            await CheckStream(guest,"pending",HttpStatusCode.NotFound);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Experimental_Person_Artwork_Binds_Exact_Credit_And_Current_Visible_Source()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
        await factory.SeedStorageAsync();
        byte[] Image()
        {
            using var bitmap=new SkiaSharp.SKBitmap(8,8);
            bitmap.Erase(SkiaSharp.SKColors.CadetBlue);
            using var image=SkiaSharp.SKImage.FromBitmap(bitmap);
            using var data=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,90);
            return data.ToArray();
        }
        byte[] PngComment(byte[] png,byte x)
        {
            var chunk=new byte[15];System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0,4),3);
            "tEXt"u8.CopyTo(chunk.AsSpan(4,4));chunk[8]=(byte)'k';chunk[9]=0;chunk[10]=x;
            uint crc=0xffffffff;
            for(var i=4;i<11;i++){crc^=chunk[i];for(var bit=0;bit<8;bit++)crc=(crc&1)!=0?(crc>>1)^0xedb88320U:crc>>1;}
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(11,4),~crc);
            return png[..^12].Concat(chunk).Concat(png[^12..]).ToArray();
        }
        var raw=Image();var png=PngComment(raw,(byte)'a');var changed=PngComment(raw,(byte)'b');
        foreach(var name in new[]{"Good/movie","Pending/pending","Auth/auth","Bad/bad"})
            await factory.WriteFileAsync("primary/"+name+".mp4",[1,2,3,4]);
        await factory.WriteFileAsync("primary/root-a.mp4",[1,2,3,4]);
        await factory.WriteFileAsync("primary/root-b.mp4",[1,2,3,4]);
        await factory.WriteFileAsync("legacy/legacy.mp4",[5,6,7]);
        await factory.WriteFileAsync("primary/Good/Proof Person.png",png);
        await factory.WriteFileAsync("primary/Pending/Pending Person.png",png);
        await factory.WriteFileAsync("primary/Auth/Auth Person.png",png);
        await factory.WriteFileAsync("primary/Good/Duplicate.png",png);
        await factory.WriteFileAsync("primary/Good/Misnamed.png",png);
        await factory.WriteFileAsync("primary/Bad/Invalid Person.png",[1,2,3]);
        await factory.WriteFileAsync("primary/Ambiguous Person.png",png);
        await factory.WriteFileAsync("legacy/Foreign Person.png",png);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("personOwner",pass);await factory.SeedUserAsync("personOther",pass);
        await Login(owner,"personOwner",pass);await Login(other,"personOther",pass);
        long lib=await CreateAndScan(owner,"/test/primary");await CreateAndScan(owner,"/test/legacy");
        long actor,proof,alias,auth,hidden,foreign,remote,duplicate,duplicate2,wrongName,invalid,ambiguous,proofCredit;
        Dictionary<string,(long Item,long File)> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="personOwner").Select(u=>u.Id).SingleAsync();
            ids=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.ItemId,f.Id));
            var now=DateTimeOffset.UtcNow;
            MediaPerson Person(string name,string path)=>new(){Name=name,ProfilePath=path,CreatedAt=now,UpdatedAt=now};
            var good=Person("Proof Person","/test/primary/Good/Proof Person.png");
            var old=Person("Old alias","/test/primary/Good/Proof Person.png");
            var authP=Person("Auth Person","/test/primary/Auth/Auth Person.png");
            var hiddenP=Person("Pending Person","/test/primary/Pending/Pending Person.png");
            var foreignP=Person("Foreign Person","/test/legacy/Foreign Person.png");
            var remoteP=Person("Remote Person","https://invalid.example/remote.png");
            var dup=Person("Duplicate","/test/primary/Good/Duplicate.png");
            var dup2=Person("Duplicate other","/test/primary/Good/Duplicate.png");
            var wrong=Person("Wrong Person","/test/primary/Good/Misnamed.png");
            var bad=Person("Invalid Person","/test/primary/Bad/Invalid Person.png");
            var amb=Person("Ambiguous Person","/test/primary/Ambiguous Person.png");
            db.MediaPersons.AddRange(good,old,authP,hiddenP,foreignP,remoteP,dup,dup2,wrong,bad,amb);
            await db.SaveChangesAsync();
            old.MergedIntoId=good.Id;
            (proof,alias,auth,hidden,foreign,remote,duplicate,duplicate2,wrongName,invalid,ambiguous)=(good.Id,old.Id,authP.Id,hiddenP.Id,foreignP.Id,remoteP.Id,dup.Id,dup2.Id,wrong.Id,bad.Id,amb.Id);
            MediaItemPerson Credit(string item,long person,string role)
            {var c=new MediaItemPerson{ItemId=ids[item].Item,PersonId=person,Role=role};db.MediaItemPersons.Add(c);return c;}
            var exact=Credit("movie",proof,"actor");
            Credit("pending",proof,"director");Credit("legacy",proof,"writer");
            Credit("auth",auth,"actor");Credit("movie",auth,"writer");
            Credit("pending",hidden,"actor");Credit("movie",hidden,"writer");
            Credit("movie",foreign,"actor");Credit("legacy",foreign,"actor");
            foreach(var id in new[]{remote,duplicate,duplicate2,wrongName})Credit("movie",id,"actor");
            Credit("bad",invalid,"actor");Credit("root-a",ambiguous,"actor");
            await db.SaveChangesAsync();proofCredit=exact.Id;
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=ids["pending"].File,review="pending"});
        await Save(owner,grade,new{expectedRevision=2,scope="file",fileId=ids["auth"].File,grade="restricted",review="approved"});
        await Freeze(factory,owner,lib,3,actor);
        async Task Check(HttpClient client,long id,HttpStatusCode expected,byte[]? bytes=null)
        {
            using var response=await client.GetAsync("/api/media/persons/"+id+"/image");
            await Assert.That(response.StatusCode).IsEqualTo(expected);
            if(bytes!=null)
            {
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("image/png");
            }
        }
        async Task Hint(HttpClient client,long id,bool available)
        {
            var detail=(await Api(client,"media/persons/"+id)).GetProperty("person");
            await Assert.That(detail.GetProperty("profile_available").GetBoolean()).IsEqualTo(available);
            await Assert.That(!detail.TryGetProperty("profile_path",out var p)||p.ValueKind==JsonValueKind.Null).IsTrue();
        }
        await Hint(guest,proof,true);await Hint(owner,auth,true);await Hint(guest,auth,false);
        await Check(guest,proof,HttpStatusCode.OK,png);await Check(owner,auth,HttpStatusCode.OK,png);
        await Check(other,auth,HttpStatusCode.OK,png);await Check(guest,auth,HttpStatusCode.NotFound);
        await Check(guest,alias,HttpStatusCode.NotFound);
        foreach(var id in new[]{hidden,foreign,remote,duplicate,duplicate2,wrongName,invalid,ambiguous})
        {await Hint(guest,id,false);await Check(guest,id,HttpStatusCode.NotFound);}
        var list=(await Api(guest,"media/persons?keyword=Proof")).GetProperty("content")[0];
        await Assert.That(list.GetProperty("profile_available").GetBoolean()).IsTrue();
        var search=(await Api(guest,"media/search?q=Proof")).GetProperty("persons")[0];
        await Assert.That(search.GetProperty("profile_available").GetBoolean()).IsTrue();
        var credits=(await Api(guest,"media/items/"+ids["movie"].Item+"/credits")).EnumerateArray().ToArray();
        await Assert.That(credits.Single(r=>r.GetProperty("personId").GetInt64()==proof).GetProperty("profileAvailable").GetBoolean()).IsTrue();
        await RunPersonArtworkEdgeAsync(guest,proof,wrongName,"visible");
        var path=factory.ResolvePath("primary/Good/Proof Person.png");var stamp=File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
        await Hint(guest,proof,true);await Check(guest,proof,HttpStatusCode.NotFound);
        await RunPersonArtworkEdgeAsync(guest,proof,wrongName,"tampered");
        File.WriteAllBytes(path,png);File.SetLastWriteTimeUtc(path,stamp);
        await Check(guest,proof,HttpStatusCode.OK,png);
        await factory.SeedMetaAsync(new Meta{Path="/test/primary/Good",Hide="^Proof Person[.]png$",HideSub=true});
        await Hint(guest,proof,false);await Check(guest,proof,HttpStatusCode.NotFound);await Check(owner,proof,HttpStatusCode.OK,png);
        await RunPersonArtworkEdgeAsync(guest,proof,wrongName,"hidden");
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(JsonDocument.Parse(manifest.EvidenceJson).RootElement.GetArrayLength()).IsEqualTo(2);
            var previous=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationSidecars",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(previous);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content person artwork")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();
            await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
            await db.MediaItemPersons.Where(c=>c.Id==proofCredit).ExecuteDeleteAsync();
        }
        // The person remains visible through the ordinary legacy entry, but
        // removal of the precise approved source credit revokes the image.
        await Hint(owner,proof,false);await Check(owner,proof,HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentPersonArtworkManifests.ExecuteDeleteAsync();
        }
        await Hint(owner,auth,false);await Check(owner,auth,HttpStatusCode.NotFound);
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentPersonArtworkManifests.CountAsync()).IsEqualTo(1);
        }
        await Check(guest,proof,HttpStatusCode.NotFound);await Check(owner,proof,HttpStatusCode.NotFound);
        await ActivateRestored(owner,lib);
        await Check(owner,proof,HttpStatusCode.OK,png);
        await Check(owner,auth,HttpStatusCode.OK,png);
        long newDuplicate;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var now=DateTimeOffset.UtcNow;
            var duplicatePointer=new MediaPerson{Name="Later duplicate pointer",ProfilePath="/test/primary/Good/Proof Person.png",CreatedAt=now,UpdatedAt=now};
            db.MediaPersons.Add(duplicatePointer);await db.SaveChangesAsync();newDuplicate=duplicatePointer.Id;
        }
        await Hint(owner,proof,false);await Check(owner,proof,HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaPersons.Where(p=>p.Id==newDuplicate).ExecuteDeleteAsync();
            await db.MediaPersons.Where(p=>p.Id==proof).ExecuteUpdateAsync(s=>s.SetProperty(p=>p.MergedIntoId,(long?)wrongName));
        }
        await Check(owner,proof,HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaPersons.Where(p=>p.Id==proof).ExecuteUpdateAsync(s=>s.SetProperty(p=>p.MergedIntoId,(long?)null));
        }
        await Check(owner,proof,HttpStatusCode.OK,png);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaPersons.Where(p=>p.Id==proof).ExecuteUpdateAsync(s=>s.SetProperty(p=>p.ProfilePath,"/test/legacy/Foreign Person.png"));
        }
        await Hint(owner,proof,false);await Check(owner,proof,HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Storages.Where(s=>s.MountPath=="/test").ExecuteUpdateAsync(s=>s.SetProperty(m=>m.Disabled,true));
        }
        await Check(owner,auth,HttpStatusCode.NotFound);
    }

    private static async Task RunPersonArtworkEdgeAsync(HttpClient client,long person,long noArt,string mode)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_PERSON_ARTWORK_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var address=client.BaseAddress!;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),person.ToString(),noArt.ToString(),mode})psi.ArgumentList.Add(arg);
        psi.Environment["OPENLIST_PERSON_ARTWORK_EDGE_TOKEN"]=client.DefaultRequestHeaders.TryGetValues("Authorization",out var tokens)?tokens.Single():"";
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        var output=await stdout;var error=await stderr;
        Console.WriteLine(output);if(process.ExitCode!=0)throw new InvalidOperationException("Edge person artwork fixture failed: "+error);
    }


    [Test]
    public async Task Experimental_Association_Metadata_List_Detail_Credits_And_Tags_Share_Visibility()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        foreach(var name in new[]{"Public/pub","Pending/pending","Restricted/restricted","Meta/meta"})
            await factory.WriteFileAsync("primary/"+name+".mp4",[1,2,3,4]);
        await factory.WriteFileAsync("legacy/legacy.mp4",[5,6,7]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("assocOwner",pass);await factory.SeedUserAsync("assocOther",pass);
        await Login(owner,"assocOwner",pass);await Login(other,"assocOther",pass);
        var lib=await CreateAndScan(owner,"/test/primary");
        var legacyLib=await CreateAndScan(owner,"/test/legacy");
        long actor,sharedPerson,hiddenPerson,restrictedPerson,metaPerson,oldVisible,oldHidden;
        long sharedStudio,hiddenStudio,metaStudio,sharedSeries,hiddenSeries,metaSeries;
        long sharedTag,hiddenTag,metaTag,emptyTag;
        Dictionary<string,(long File,long Item,string Path)> entries;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="assocOwner").Select(u=>u.Id).SingleAsync();
            var rows=await (from f in db.MediaFiles.IgnoreQueryFilters() join i in db.MediaItems.IgnoreQueryFilters()
                            on f.ItemId equals i.Id where i.LibraryId==lib||i.LibraryId==legacyLib select f).AsNoTracking().ToListAsync();
            entries=rows.ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.Id,f.ItemId,f.Path));
            var now=DateTimeOffset.UtcNow;
            MediaPerson Person(string name)=>new(){Name=name,ProfilePath="/test/primary/Pending/pending.mp4",
                AliasesJson="[\"unverified alias\"]",CreatedAt=now,UpdatedAt=now};
            var p1=Person("Shared person");var p2=Person("Hidden only person");
            var p3=Person("Restricted only person");var p4=Person("Meta only person");
            var old1=Person("Old visible alias");var old2=Person("Old hidden alias");
            db.MediaPersons.AddRange(p1,p2,p3,p4,old1,old2);
            var s1=new MediaStudio{Name="Shared studio",CreatedAt=now};var s2=new MediaStudio{Name="Hidden only studio",CreatedAt=now};
            var s3=new MediaStudio{Name="Meta only studio",CreatedAt=now};
            db.MediaStudios.AddRange(s1,s2,s3);
            var se1=new MediaSeries{Name="Shared series",CreatedAt=now};var se2=new MediaSeries{Name="Hidden only series",CreatedAt=now};
            var se3=new MediaSeries{Name="Meta only series",CreatedAt=now};
            db.MediaSeries.AddRange(se1,se2,se3);
            MediaTag Tag(string name)=>new(){Name=name,CreatedAt=now,UpdatedAt=now};
            var t1=Tag("Shared tag");var t2=Tag("Hidden only tag");var t3=Tag("Meta only tag");var t4=Tag("Empty tag");
            db.MediaTags.AddRange(t1,t2,t3,t4);
            await db.SaveChangesAsync();
            old1.MergedIntoId=p1.Id;old2.MergedIntoId=p2.Id;
            (sharedPerson,hiddenPerson,restrictedPerson,metaPerson,oldVisible,oldHidden)=(p1.Id,p2.Id,p3.Id,p4.Id,old1.Id,old2.Id);
            (sharedStudio,hiddenStudio,metaStudio)=(s1.Id,s2.Id,s3.Id);
            (sharedSeries,hiddenSeries,metaSeries)=(se1.Id,se2.Id,se3.Id);
            (sharedTag,hiddenTag,metaTag,emptyTag)=(t1.Id,t2.Id,t3.Id,t4.Id);
            void Credit(string item,long person,string role)=>db.MediaItemPersons.Add(new(){ItemId=entries[item].Item,PersonId=person,Role=role});
            void AttachTag(string item,long tag)=>db.MediaItemTags.Add(new(){ItemId=entries[item].Item,TagId=tag});
            Credit("pub",p1.Id,"actor");Credit("pending",p1.Id,"director");
            Credit("restricted",p1.Id,"creator");Credit("legacy",p1.Id,"writer");
            Credit("pending",p2.Id,"actor");Credit("restricted",p3.Id,"actor");Credit("meta",p4.Id,"actor");
            foreach(var key in new[]{"pub","pending","restricted","legacy"})AttachTag(key,t1.Id);
            AttachTag("pending",t2.Id);AttachTag("meta",t3.Id);
            foreach(var key in entries.Keys)
            {
                var item=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.Id==entries[key].Item);
                item.StudioId=key=="pending"?s2.Id:key=="meta"?s3.Id:s1.Id;
                item.SeriesId=key=="pending"?se2.Id:key=="meta"?se3.Id:se1.Id;
                if(key=="pub"){item.PosterPath=entries["pending"].Path;item.BackdropPath=entries["pending"].Path;}
            }
            await db.SaveChangesAsync();
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=entries["restricted"].File,grade="restricted",review="approved"});
        await Save(owner,grade,new{expectedRevision=2,scope="file",fileId=entries["pending"].File,review="pending"});
        await Freeze(factory,owner,lib,3,actor);
        static bool Null(JsonElement node,string key)=>!node.TryGetProperty(key,out var value)||value.ValueKind==JsonValueKind.Null;
        static Dictionary<long,JsonElement> ById(JsonElement value)=>value.EnumerateArray().ToDictionary(i=>i.GetProperty("id").GetInt64());
        async Task<Dictionary<long,JsonElement>> Rows(HttpClient client,string kind)=>
            ById((await Api(client,"media/"+kind+"?per_page=200")).GetProperty("content"));
        async Task CheckItemPage(HttpClient client,string route,long[] ids)
        {
            var page=await Api(client,route);
            await Assert.That(page.GetProperty("total").GetInt32()).IsEqualTo(ids.Length);
            var items=ById(page.GetProperty("content"));
            await Assert.That(items.Keys.ToHashSet().SetEquals(ids)).IsTrue();
            if(items.TryGetValue(entries["pub"].Item,out var item))
                await Assert.That(Null(item,"poster_path")&&Null(item,"backdrop_path")).IsTrue();
        }
        var visibleGuest=new[]{entries["pub"].Item,entries["legacy"].Item};
        var visibleOwner=visibleGuest.Append(entries["restricted"].Item).ToArray();
        var persons=await Rows(guest,"persons");
        await Assert.That(persons.Keys.ToHashSet().SetEquals(new[]{sharedPerson,metaPerson})).IsTrue();
        await Assert.That(persons[sharedPerson].GetProperty("item_count").GetInt32()).IsEqualTo(2);
        await Assert.That(persons[sharedPerson].GetProperty("roles").EnumerateArray().Select(r=>r.GetString()).ToHashSet()
            .SetEquals(new[]{"actor","writer"})).IsTrue();
        await Assert.That(Null(persons[sharedPerson],"profile_path")).IsTrue();
        var detail=await Api(guest,"media/persons/"+oldVisible);
        await Assert.That(detail.GetProperty("person").GetProperty("id").GetInt64()).IsEqualTo(sharedPerson);
        await Assert.That(Null(detail.GetProperty("person"),"profile_path")&&Null(detail.GetProperty("person"),"aliases")).IsTrue();
        var works=detail.GetProperty("items").EnumerateArray().Select(i=>i.GetProperty("item")).ToArray();
        await Assert.That(works.Select(i=>i.GetProperty("id").GetInt64()).ToHashSet().SetEquals(visibleGuest)).IsTrue();
        var publicWork=works.Single(i=>i.GetProperty("id").GetInt64()==entries["pub"].Item);
        await Assert.That(Null(publicWork,"poster_path")&&Null(publicWork,"backdrop_path")).IsTrue();
        await CheckItemPage(guest,"media/persons/"+sharedPerson+"/items",visibleGuest);
        await Api(guest,"media/persons/"+hiddenPerson,code:404);await Api(guest,"media/persons/"+oldHidden,code:404);
        await Api(guest,"media/persons/"+oldHidden+"/items",code:404);await Api(guest,"media/persons/"+restrictedPerson,code:404);
        await Api(owner,"media/persons/"+hiddenPerson+"/items",code:404);
        await CheckItemPage(owner,"media/persons/"+sharedPerson+"/items",visibleOwner);
        var otherPersons=await Rows(other,"persons");
        await Assert.That(otherPersons[sharedPerson].GetProperty("item_count").GetInt32()).IsEqualTo(3);
        await Assert.That(otherPersons.ContainsKey(restrictedPerson)).IsTrue();
        var credits=await Api(guest,"media/items/"+entries["pub"].Item+"/credits");
        await Assert.That(credits.GetArrayLength()).IsEqualTo(1);
        await Assert.That(Null(credits[0],"profilePath")&&Null(credits[0],"profile_path")).IsTrue();
        await Api(owner,"media/items/"+entries["pending"].Item+"/credits",code:404);
        foreach(var (kind,shared,hidden,meta) in new[]{("studios",sharedStudio,hiddenStudio,metaStudio),("series",sharedSeries,hiddenSeries,metaSeries)})
        {
            var list=await Rows(guest,kind);
            await Assert.That(list.Keys.ToHashSet().SetEquals(new[]{shared,meta})).IsTrue();
            await Assert.That(list[shared].GetProperty("item_count").GetInt32()).IsEqualTo(2);
            await Assert.That((await Api(guest,"media/"+kind+"/"+shared)).GetProperty("item_count").GetInt32()).IsEqualTo(2);
            await CheckItemPage(guest,"media/"+kind+"/"+shared+"/items",visibleGuest);
            await CheckItemPage(owner,"media/"+kind+"/"+shared+"/items",visibleOwner);
            await Api(owner,"media/"+kind+"/"+hidden,code:404);await Api(owner,"media/"+kind+"/"+hidden+"/items",code:404);
        }
        var tags=ById(await Api(guest,"media/tags"));
        await Assert.That(tags.Keys.ToHashSet().SetEquals(new[]{sharedTag,metaTag,emptyTag})).IsTrue();
        await Assert.That(tags[sharedTag].GetProperty("item_count").GetInt32()).IsEqualTo(2);
        await Assert.That(tags[emptyTag].GetProperty("item_count").GetInt32()).IsEqualTo(0);
        await CheckItemPage(guest,"media/tags/"+sharedTag+"/items",visibleGuest);
        await CheckItemPage(owner,"media/tags/"+sharedTag+"/items",visibleOwner);
        await CheckItemPage(guest,"media/tags/"+emptyTag+"/items",[]);
        await Api(owner,"media/tags/"+hiddenTag+"/items",code:404);
        await Assert.That(ById(await Api(guest,"media/items/"+entries["pub"].Item+"/tags")).ContainsKey(sharedTag)).IsTrue();
        await Api(owner,"media/items/"+entries["pending"].Item+"/tags",code:404);
        using(var deniedImage=await guest.GetAsync("/api/media/persons/"+sharedPerson+"/image")) await Assert.That(deniedImage.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var noArt=await guest.GetAsync("/api/media/items/"+entries["pub"].Item+"/image"))await Assert.That(noArt.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await factory.SeedMetaAsync(new Meta{Path="/test/primary/Meta",Password="qa-test-secret",PSub=true});
        await Assert.That((await Rows(guest,"persons")).ContainsKey(metaPerson)).IsFalse();
        await Api(guest,"media/persons/"+metaPerson,code:404);
        await Api(guest,"media/studios/"+metaStudio,code:404);await Api(guest,"media/series/"+metaSeries,code:404);
        await Assert.That(ById(await Api(guest,"media/tags")).ContainsKey(metaTag)).IsFalse();
        await Api(guest,"media/tags/"+metaTag+"/items",code:404);
        await Assert.That((await Rows(owner,"persons")).ContainsKey(metaPerson)).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItemTags.CountAsync(r=>r.TagId==hiddenTag)).IsEqualTo(1);
            await Assert.That(await db.MediaItemPersons.CountAsync(r=>r.PersonId==hiddenPerson)).IsEqualTo(1);
            await Assert.That(await db.MediaPersons.Where(p=>p.Id==sharedPerson).Select(p=>p.ProfilePath).SingleAsync()).IsEqualTo(entries["pending"].Path);
        }
    }
    [Test]
    public async Task Private_Additional_Root_Publication_Does_Not_Expand_Owner_Authority()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/main.mp4",[1,2,3]);
        bool spriteFixture=string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENLIST_TRACK_EDGE_VIDEO"));
        var spriteFfmpeg=FindSpriteFfmpeg();
        if(spriteFixture)
        {
            await factory.SetSettingAsync("thumb_enable","true");
            await factory.SetSettingAsync("thumb_video_enable","true");
            if(spriteFfmpeg!=null)await factory.SetSettingAsync("thumb_ffmpeg_path",spriteFfmpeg);
        }
        var hlsPrivateSource=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_HLS_PRIVATE_SOURCE");
        bool hlsLongFixture=spriteFixture&&!string.IsNullOrWhiteSpace(hlsPrivateSource);
        var extraVideo=hlsLongFixture?File.ReadAllBytes(hlsPrivateSource!):TrackVideo(SpriteFixture());
        if(hlsLongFixture)await Assert.That(LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(extraVideo,hls:true)!.Seconds>60).IsTrue();
        await factory.WriteFileAsync("extra/additional.mp4",extraVideo);
        var track=System.Text.Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nPrivate\n");
        await factory.WriteFileAsync("extra/additional.srt",track);
        await factory.WriteFileAsync("extra/additional.danmaku.xml",System.Text.Encoding.UTF8.GetBytes("<i><d p='1,1,25,16777215'>Synthetic private</d></i>"));
        byte[] art;
        using(var bitmap=new SkiaSharp.SKBitmap(8,8))
        {
            bitmap.Erase(SkiaSharp.SKColors.SlateBlue);
            using var image=SkiaSharp.SKImage.FromBitmap(bitmap);
            using var png=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,90);
            art=png.ToArray();
        }
        await factory.WriteFileAsync("extra/additional-poster.png",art);
        await factory.WriteFileAsync("extra/additional-person-Extra Portrait.png",art);
        await factory.WriteFileAsync("primary/main-fanart.png",art);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("additionalOwner",pass);await factory.SeedUserAsync("additionalOther",pass);
        await Login(owner,"additionalOwner",pass);await Login(other,"additionalOther",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);
        var roots="media/manage/library/libraries/"+id+"/roots";
        var p=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
        var root=(await Api(owner,roots+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
            .GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var res=roots+"/"+root+"/reservation";var preview=await Api(owner,res+"/preview",new{action="reserve"});
        await Api(owner,res+"/confirm",new{previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=roots+"/"+root+"/pilot";var pp=await Api(owner,pilot+"/preview",new{});
        var grant=await Api(owner,pilot+"/confirm",new{previewId=pp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Api(owner,pilot+"/canonical",new{generation=grant.GetProperty("generation").GetString()});
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        long actor,extraPerson,mainPerson;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="additionalOwner").Select(u=>u.Id).SingleAsync();
            var source=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==root);
            if(spriteFixture)
            {
                var sourceFile=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==source.Id);
                sourceFile.DurationSeconds=hlsLongFixture?70:10;
            }
            source.PosterPath="/test/extra/additional-poster.png";
            source.BackdropPath="/test/primary/main-fanart.png"; // cross-root pointer must never authorize
            var main=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==null);
            main.PosterPath="/test/extra/additional-poster.png"; // reverse direction also denied
            var now=DateTimeOffset.UtcNow;
            var portrait=new MediaPerson{Name="Extra Portrait",ProfilePath="/test/extra/additional-person-Extra Portrait.png",CreatedAt=now,UpdatedAt=now};
            var noPortrait=new MediaPerson{Name="Main no portrait",CreatedAt=now,UpdatedAt=now};
            db.MediaPersons.AddRange(portrait,noPortrait);
            await db.SaveChangesAsync();
            extraPerson=portrait.Id;mainPerson=noPortrait.Id;
            db.MediaItemPersons.AddRange(new MediaItemPerson{ItemId=source.Id,PersonId=extraPerson,Role="actor"},
                new MediaItemPerson{ItemId=main.Id,PersonId=mainPerson,Role="actor"});
            await db.SaveChangesAsync();
        }
        await Freeze(factory,owner,id,1,actor,transport:spriteFixture);
        string list="media/items?library_id="+id;
        var items=(await Api(owner,list)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(items.Length).IsEqualTo(2);
        var extraDto=items.Single(i=>i.GetProperty("directory_path").GetString()=="/test/extra/additional.mp4");
        var extra=extraDto.GetProperty("id").GetInt64();
        await Assert.That(extraDto.GetProperty("content_protected").GetBoolean()).IsTrue();
        await Assert.That(extraDto.GetProperty("published_subtitles_available").GetBoolean()).IsTrue();
        await Assert.That(extraDto.GetProperty("published_danmaku_available").GetBoolean()).IsTrue();
        await RunTrackEdgeAsync(owner,extra,"extra");
        await RunTrackEdgeAsync(other,extra,"denied");
        await RunTrackEdgeAsync(guest,extra,"denied");
        var mainId=items.Single(i=>i.GetProperty("id").GetInt64()!=extra).GetProperty("id").GetInt64();
        var tracks=(await Api(owner,"media/items/"+extra+"/subtitles")).EnumerateArray().ToArray();
        await Assert.That(tracks.Length).IsEqualTo(1);
        var key=tracks[0].GetProperty("path").GetString()!;
        await Assert.That(key.StartsWith("published:")).IsTrue();
        await Assert.That((await Api(other,"media/items/"+extra+"/subtitles")).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(guest,"media/items/"+extra+"/subtitles")).GetArrayLength()).IsEqualTo(0);
        async Task CheckExtraTrack(HttpClient client,HttpStatusCode expected,long? item=null)
        {
            using var response=await client.GetAsync("/api/media/items/"+(item??extra)+"/subtitles/raw?file="+Uri.EscapeDataString(key));
            await Assert.That(response.StatusCode).IsEqualTo(expected);
            if(expected==HttpStatusCode.OK)await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(track)).IsTrue();
        }
        await CheckExtraTrack(owner,HttpStatusCode.OK);
        await CheckExtraTrack(other,HttpStatusCode.NotFound);
        await CheckExtraTrack(guest,HttpStatusCode.NotFound);
        await CheckExtraTrack(owner,HttpStatusCode.NotFound,mainId);
        async Task CheckExtraImage(HttpClient client,HttpStatusCode expected,string kind="poster")
        {
            using var response=await client.GetAsync("/api/media/items/"+extra+"/image?kind="+kind);
            await Assert.That(response.StatusCode).IsEqualTo(expected);
            if(expected==HttpStatusCode.OK)
            {
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(art)).IsTrue();
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
            }
        }
        await Assert.That(extraDto.GetProperty("poster_available").GetBoolean()).IsTrue();
        await Assert.That(extraDto.GetProperty("backdrop_available").GetBoolean()).IsFalse();
        await Assert.That(!extraDto.TryGetProperty("poster_path",out var storedArt)||storedArt.ValueKind==JsonValueKind.Null).IsTrue();
        await CheckExtraImage(owner,HttpStatusCode.OK);
        async Task CheckPerson(HttpClient client,HttpStatusCode status)
        {
            using var response=await client.GetAsync("/api/media/persons/"+extraPerson+"/image");
            await Assert.That(response.StatusCode).IsEqualTo(status);
            if(status==HttpStatusCode.OK)
            {
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(art)).IsTrue();
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
            }
        }
        var portraitDto=(await Api(owner,"media/persons/"+extraPerson)).GetProperty("person");
        await Assert.That(portraitDto.GetProperty("profile_available").GetBoolean()).IsTrue();
        await CheckPerson(owner,HttpStatusCode.OK);await CheckPerson(other,HttpStatusCode.NotFound);await CheckPerson(guest,HttpStatusCode.NotFound);
        await RunPersonArtworkEdgeAsync(owner,extraPerson,mainPerson,"extra");
        await CheckExtraImage(owner,HttpStatusCode.NotFound,"backdrop");
        await CheckExtraImage(other,HttpStatusCode.NotFound);
        await CheckExtraImage(guest,HttpStatusCode.NotFound);
        var path=factory.ResolvePath("extra/additional-poster.png");var stamp=File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path,[1,2,3]);await CheckExtraImage(owner,HttpStatusCode.NotFound);
        var unavailable=await Api(owner,"media/items/"+extra);
        await Assert.That(unavailable.GetProperty("poster_available").GetBoolean()).IsFalse();
        File.WriteAllBytes(path,art);File.SetLastWriteTimeUtc(path,stamp);
        await CheckExtraImage(owner,HttpStatusCode.OK);
        var otherList=await Api(other,list);
        await Assert.That(otherList.GetProperty("total").GetInt32()).IsEqualTo(1);
        var otherMain=otherList.GetProperty("content")[0];
        await Assert.That(otherMain.GetProperty("poster_available").GetBoolean()).IsFalse();
        using(var response=await other.GetAsync("/api/media/items/"+otherMain.GetProperty("id").GetInt64()+"/image"))
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(guest,list,code:404);
        var stream="/api/media/items/"+extra+"/stream?file="+Uri.EscapeDataString("/test/extra/additional.mp4");
        using(var req=new HttpRequestMessage(HttpMethod.Get,stream))
        {
            req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
            using var response=await owner.SendAsync(req);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(extraVideo.Take(2))).IsTrue();
        }
        using(var response=await other.GetAsync(stream))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        long extraFile;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            extraFile=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==extra).Select(f=>f.Id).SingleAsync();
        }
        async Task CheckExtraSprite(HttpClient client,HttpStatusCode status)
        {
            using var r=await client.GetAsync($"/api/media/items/{extra}/sprite?file_id={extraFile}");
            await Assert.That(r.StatusCode).IsEqualTo(status);
            if(status==HttpStatusCode.OK)
            {
                await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
                using var bitmap=SkiaSharp.SKBitmap.Decode(await r.Content.ReadAsByteArrayAsync());
                await Assert.That(bitmap.Width).IsEqualTo(1600);await Assert.That(bitmap.Height).IsEqualTo(900);
            }
        }
        string? extraGrant=null,extraTranscodeGrant=null,extraHlsGrant=null;
        if(spriteFixture)
        {
            var dto=(await Api(owner,"media/items/"+extra+"/files"))[0];
            await Assert.That(dto.GetProperty("published_transport_available").GetBoolean()).IsTrue();
            await Assert.That(dto.GetProperty("published_transcode_available").GetBoolean()).IsEqualTo(!hlsLongFixture);
            await Assert.That(dto.GetProperty("published_hls_available").GetBoolean()).IsTrue();
            var target=new{itemId=extra,fileId=extraFile};
            const string grantPrefix="/api/media/playback/protected";
            using(var issue=await owner.PostAsJsonAsync(grantPrefix+"/direct",target))
            {
                await Assert.That(issue.StatusCode).IsEqualTo(HttpStatusCode.OK);
                extraGrant=(await issue.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("url").GetString()!;
            }
            using(var link=await guest.GetAsync(extraGrant))
            {
                await Assert.That(link.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(link.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That((await link.Content.ReadAsByteArrayAsync()).SequenceEqual(extraVideo)).IsTrue();
            }
            using(var denied=await other.PostAsJsonAsync(grantPrefix+"/direct",target))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var denied=await guest.PostAsJsonAsync(grantPrefix+"/direct",target))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            if(spriteFfmpeg!=null)
            {
                if(hlsLongFixture)
                {
                    await RunHlsEdgeAsync(owner,extra,extraFile,"owner");
                    await RunHlsEdgeAsync(other,extra,extraFile,"denied");
                    await RunHlsEdgeAsync(guest,extra,extraFile,"denied");
                }
                else
                {
                    await RunTranscodeEdgeAsync(owner,extra,extraFile,"owner");
                    await RunTranscodeEdgeAsync(other,extra,extraFile,"denied");
                    await RunTranscodeEdgeAsync(guest,extra,extraFile,"denied");
                }
            }
            await RunTransportEdgeAsync(owner,extra,extraFile,"owner");
            await RunTransportEdgeAsync(other,extra,extraFile,"denied");
            await RunTransportEdgeAsync(guest,extra,extraFile,"denied");
            await Assert.That(dto.GetProperty("published_sprite_available").GetBoolean()).IsTrue();
            if(spriteFfmpeg!=null)
            {
                await CheckExtraSprite(owner,HttpStatusCode.OK);
                await RunSpriteEdgeAsync(owner,extra,extraFile,"extra");
                await RunSpriteEdgeAsync(other,extra,extraFile,"denied");
                await RunSpriteEdgeAsync(guest,extra,extraFile,"denied");
            }
        }
        await CheckExtraSprite(other,HttpStatusCode.NotFound);
        await CheckExtraSprite(guest,HttpStatusCode.NotFound);
        await Api(owner,"media/items/"+extra+"/state",new{favorite=true,progress_seconds=10});
        await Api(owner,"media/files/"+extraFile+"/state",new{position_seconds=10,duration_seconds=120});
        await Api(owner,"media/watch/report",new{item_id=extra,file_id=extraFile,token="root-owner-watch",position_seconds=10,duration_seconds=120});
        await Api(owner,"media/files/"+extraFile+"/bookmarks",new{marks=new[]{5.0},intro=1.0,outro=2.0,version=0});
        var playlist=(await Api(owner,"media/playlists",new{name="Private additional root"})).GetProperty("id").GetInt64();
        await Api(owner,"media/playlists/"+playlist+"/items",new{item_id=extra});
        await Assert.That((await Api(owner,"media/items/"+extra+"/state")).GetProperty("favorite").GetBoolean()).IsTrue();
        var detailPlaylist=(await Api(owner,"media/playlists/"+playlist)).GetProperty("items");
        await Assert.That(detailPlaylist.GetArrayLength()).IsEqualTo(1);
        await Assert.That(detailPlaylist[0].GetProperty("poster_available").GetBoolean()).IsTrue();
        await Assert.That(detailPlaylist[0].GetProperty("content_protected").GetBoolean()).IsTrue();
        await Assert.That(detailPlaylist[0].GetProperty("published_subtitles_available").GetBoolean()).IsTrue();
        await RunTrackEdgeAsync(owner,extra,"playlist",playlist:playlist);
        if(spriteFixture&&spriteFfmpeg!=null)await RunSpriteEdgeAsync(owner,extra,extraFile,"playlist",playlist);
        if(spriteFixture)await RunTransportEdgeAsync(owner,extra,extraFile,"playlist",playlist);
        if(spriteFixture&&spriteFfmpeg!=null)
        {
            if(hlsLongFixture)await RunHlsEdgeAsync(owner,extra,extraFile,"playlist",playlist);
            else await RunTranscodeEdgeAsync(owner,extra,extraFile,"playlist",playlist);
            const string playbackPrefix="/api/media/playback/protected";
            var transcodePrefix=playbackPrefix+(hlsLongFixture?"/hls":"/transcode");
            var target=new{itemId=extra,fileId=extraFile};
            using(var response=await other.PostAsJsonAsync(transcodePrefix,target))
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var response=await guest.PostAsJsonAsync(transcodePrefix,target))
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            using(var issue=await owner.PostAsJsonAsync(transcodePrefix,target))
            {
                await Assert.That(issue.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var generatedUrl=(await issue.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("url").GetString()!;
                if(hlsLongFixture)extraHlsGrant=generatedUrl;else extraTranscodeGrant=generatedUrl;
            }
            if(hlsLongFixture)
            {
                using var listResponse=await guest.GetAsync(extraHlsGrant);
                await Assert.That(listResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(listResponse.Headers.CacheControl!.NoStore).IsTrue();
                var first=(await listResponse.Content.ReadAsStringAsync()).Split('\n').Single(l=>l.StartsWith("s0.m4s?grant="));
                using var segment=await guest.GetAsync(playbackPrefix+"/hls/"+first);
                await Assert.That(segment.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await segment.Content.ReadAsByteArrayAsync()).AsSpan(4,4).SequenceEqual("moof"u8)).IsTrue();
            }
            else
            {
                using var link=await guest.GetAsync(extraTranscodeGrant);
                await Assert.That(link.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(link.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(LibraryRootDraftEndpoints.IsProtectedTranscodeFragment(await link.Content.ReadAsByteArrayAsync())).IsTrue();
            }
        }
        var summary=(await Api(owner,"media/playlists")).EnumerateArray().Single(p=>p.GetProperty("id").GetInt64()==playlist);
        await Assert.That(summary.GetProperty("preview_items")[0].GetProperty("poster_available").GetBoolean()).IsTrue();
        var favorite=(await Api(owner,"media/favorites")).GetProperty("content").EnumerateArray().Single(p=>p.GetProperty("id").GetInt64()==extra);
        await Assert.That(favorite.GetProperty("poster_available").GetBoolean()).IsTrue();
        var history=(await Api(owner,"media/watch/history?days=30&limit=200")).EnumerateArray().Single(h=>h.GetProperty("item_id").GetInt64()==extra);
        await Assert.That(history.GetProperty("poster_available").GetBoolean()).IsTrue();
        await Api(other,"media/items/"+extra+"/state",code:404);
        await Api(other,"media/items/"+extra+"/state",new{favorite=true},404);
        await Api(other,"media/files/"+extraFile+"/bookmarks",code:404);
        await Api(other,"media/watch/report",new{item_id=extra,file_id=extraFile,token="denied-other-root",position_seconds=10},404);
        await Api(other,"media/playlists/"+playlist,code:404);
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
        }
        await Api(owner,pilot+"/disable",new{});
        if(extraGrant!=null)
        {
            using var denied=await guest.GetAsync(extraGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        if(extraTranscodeGrant!=null)
        {
            using var denied=await guest.GetAsync(extraTranscodeGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        if(extraHlsGrant!=null)
        {
            using var denied=await guest.GetAsync(extraHlsGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await CheckExtraSprite(owner,HttpStatusCode.NotFound);
        await CheckPerson(owner,HttpStatusCode.NotFound);
        await CheckExtraTrack(owner,HttpStatusCode.NotFound);
        await CheckExtraImage(owner,HttpStatusCode.NotFound);
        using(var response=await owner.GetAsync(stream))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(owner,list,code:404);
        await Api(owner,"media/items/"+extra+"/state",code:404);
        await Api(owner,"media/files/"+extraFile+"/bookmarks",code:404);
        await Assert.That((await Api(owner,"media/playlists/"+playlist)).GetProperty("items").GetArrayLength()).IsEqualTo(0);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.UserId==actor&&s.ItemId==extra&&s.Favorite)).IsTrue();
            await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.UserId==actor&&s.FileId==extraFile)).IsTrue();
            await Assert.That(await db.MediaWatchSessions.AnyAsync(s=>s.UserId==actor&&s.FileId==extraFile&&s.Token=="root-owner-watch")).IsTrue();
            await Assert.That(await db.MediaWatchSessions.AnyAsync(s=>s.Token=="denied-other-root")).IsFalse();
            await Assert.That(await db.Set<PlaybackMarks>().AnyAsync(s=>s.UserId==actor&&s.FileId==extraFile)).IsTrue();
            await Assert.That(await db.MediaPlaylistItems.AnyAsync(s=>s.PlaylistId==playlist&&s.ItemId==extra)).IsTrue();
        }
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentArtworkManifests.AnyAsync(m=>m.LibraryId==id)).IsTrue();
            await Assert.That(await db.MediaContentSidecarManifests.AnyAsync(m=>m.LibraryId==id)).IsTrue();
            await Assert.That(await db.MediaContentPersonArtworkManifests.AnyAsync(m=>m.LibraryId==id)).IsTrue();
            if(spriteFixture)
            {
                await Assert.That(await db.MediaContentSpriteManifests.AnyAsync(m=>m.LibraryId==id)).IsTrue();
                await Assert.That(await db.MediaContentTransportManifests.AnyAsync(m=>m.LibraryId==id)).IsTrue();
            }
            await Assert.That(await db.MediaRootPilots.Where(p=>p.DraftId==root).Select(p=>p.Enabled).SingleAsync()).IsFalse();
        }
        if(extraGrant!=null)
        {
            using var denied=await guest.GetAsync(extraGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        if(extraTranscodeGrant!=null)
        {
            using var denied=await guest.GetAsync(extraTranscodeGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        if(extraHlsGrant!=null)
        {
            using var denied=await guest.GetAsync(extraHlsGrant);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await CheckExtraImage(owner,HttpStatusCode.NotFound);
        await CheckExtraSprite(owner,HttpStatusCode.NotFound);
        await CheckPerson(owner,HttpStatusCode.NotFound);
        await CheckExtraTrack(owner,HttpStatusCode.NotFound);
        await Api(owner,list,code:404);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("extra/additional.mp4")).SequenceEqual(extraVideo)).IsTrue();
    }

    // Optional, owner-authorized software QA against the actual built SPA on the
    // isolated Kestrel host; ordinary CI remains independent of Edge installation.
    private static async Task RunArtworkEdgeAsync(Uri address,long lib,long good,long noart,string mode)
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_ARTWORK_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        if(!address.IsLoopback||address.Port==5244||!File.Exists(script))throw new InvalidOperationException("invalid isolated browser fixture");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(script)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),lib.ToString(),good.ToString(),noart.ToString(),mode})psi.ArgumentList.Add(arg);
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
        var output=await stdout;var error=await stderr;
        Console.WriteLine(output);if(process.ExitCode!=0)throw new InvalidOperationException("Edge fixture failed: "+error);
    }

    [Test]
    public async Task Experimental_Published_Artwork_Exact_Raster_Proof_And_Current_ACL()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        byte[] Image(SkiaSharp.SKEncodedImageFormat format,SkiaSharp.SKColor? color=null)
        {
            using var bitmap=new SkiaSharp.SKBitmap(8,8);
            bitmap.Erase(color??SkiaSharp.SKColors.CornflowerBlue);
            using var image=SkiaSharp.SKImage.FromBitmap(bitmap);
            using var data=image.Encode(format,90);
            return data.ToArray();
        }
        // A valid ancillary PNG text chunk, two same-size and decodable variants.
        byte[] PngComment(byte[] original,byte value)
        {
            var chunk=new byte[]{0,0,0,3,116,69,88,116,120,0,value,0,0,0,0};
            uint crc=0xffffffff;
            foreach(byte b in chunk.AsSpan(4,7))
            {
                crc^=b;
                for(var n=0;n<8;n++)crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0);
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(11),~crc);
            return original[..^12].Concat(chunk).Concat(original[^12..]).ToArray();
        }
        var rawPng=Image(SkiaSharp.SKEncodedImageFormat.Png);
        var png=PngComment(rawPng,65);
        var jpeg=Image(SkiaSharp.SKEncodedImageFormat.Jpeg);
        foreach(var name in new[]{"Good","Bad","External","Foreign","Pending","NoArt","Svg","Shared"})
            await factory.WriteFileAsync("primary/"+name+"/movie.mp4",[1,2,3,4]);
        await factory.WriteFileAsync("primary/Good/poster.png",png);
        await factory.WriteFileAsync("primary/Good/fanart.jpg",jpeg);
        await factory.WriteFileAsync("primary/Bad/poster.png",[1,2,3,4,5]);
        await factory.WriteFileAsync("primary/Pending/poster.png",png);
        await factory.WriteFileAsync("primary/Svg/poster.svg",System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>"));
        await factory.WriteFileAsync("primary/Shared/another.png",png);
        await factory.WriteFileAsync("other/foreign.mp4",[1,2,3]);
        await factory.WriteFileAsync("other/poster.png",png);
        await factory.WriteFileAsync("primary/root-a.mp4",[1,2,3]);
        await factory.WriteFileAsync("primary/root-b.mp4",[1,2,3]);
        await factory.WriteFileAsync("primary/root-a-poster.png",png);
        await factory.WriteFileAsync("primary/poster.png",png);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("artOwner",pass);
        await Login(owner,"artOwner",pass);
        var lib=await CreateAndScan(owner,"/test/primary");
        await CreateAndScan(owner,"/test/other");
        long actor;
        Dictionary<string,long> ids;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="artOwner").Select(u=>u.Id).SingleAsync();
            var items=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==lib).ToListAsync();
            ids=items.ToDictionary(i=>Path.GetFileName(i.DirectoryPath),i=>i.Id);
            var paths=new Dictionary<string,string>
            {
                ["Good"]="/test/primary/Good/poster.png",["Bad"]="/test/primary/Bad/poster.png",
                ["External"]="https://invalid.example/poster.png",["Foreign"]="/test/other/poster.png",
                ["Pending"]="/test/primary/Pending/poster.png",["Svg"]="/test/primary/Svg/poster.svg",
                ["Shared"]="/test/primary/Shared/another.png",["root-a.mp4"]="/test/primary/root-a-poster.png",
                ["root-b.mp4"]="/test/primary/poster.png"
            };
            foreach(var item in items)
            {
                item.PosterPath=paths.GetValueOrDefault(Path.GetFileName(item.DirectoryPath));
                item.BackdropPath=item.Id==ids["Good"]?"/test/primary/Good/fanart.jpg":null;
            }
            await db.SaveChangesAsync();
        }
        var grade="media/manage/content-grade/libraries/"+lib;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        long pending;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            pending=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==ids["Pending"]).Select(f=>f.Id).SingleAsync();
        }
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=pending,review="pending"});
        await Freeze(factory,owner,lib,2,actor);
        async Task Check(HttpClient client,string key,HttpStatusCode expected,string kind="poster",byte[]? data=null)
        {
            using var response=await client.GetAsync("/api/media/items/"+ids[key]+"/image?kind="+kind);
            await Assert.That(response.StatusCode).IsEqualTo(expected);
            if(data!=null)
            {
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(data)).IsTrue();
                await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo(kind=="backdrop"?"image/jpeg":"image/png");
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
            }
        }
        async Task CheckHint(HttpClient client,string key,bool poster,bool backdrop=false)
        {
            var dto=await Api(client,"media/items/"+ids[key]);
            await Assert.That(dto.GetProperty("poster_available").GetBoolean()).IsEqualTo(poster);
            await Assert.That(dto.GetProperty("backdrop_available").GetBoolean()).IsEqualTo(backdrop);
            await Assert.That(!dto.TryGetProperty("poster_path",out var p)||p.ValueKind==JsonValueKind.Null).IsTrue();
            await Assert.That(!dto.TryGetProperty("backdrop_path",out var b)||b.ValueKind==JsonValueKind.Null).IsTrue();
        }
        await CheckHint(guest,"Good",true,true);
        await CheckHint(guest,"root-a.mp4",true);
        foreach(var name in new[]{"Bad","External","Foreign","NoArt","Svg","Shared","root-b.mp4"})
            await CheckHint(guest,name,false);
        var page=(await Api(guest,"media/items?library_id="+lib+"&page=1&per_page=100")).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(page.Single(i=>i.GetProperty("id").GetInt64()==ids["Good"]).GetProperty("poster_available").GetBoolean()).IsTrue();
        await Assert.That(page.All(i=>!i.TryGetProperty("poster_path",out var p)||p.ValueKind==JsonValueKind.Null)).IsTrue();
        var home=(await Api(guest,"media/home")).GetProperty("recently_added");
        await Assert.That(home.EnumerateArray().Single(i=>i.GetProperty("id").GetInt64()==ids["Good"]).GetProperty("poster_available").GetBoolean()).IsTrue();
        var search=(await Api(guest,"media/search?q=Good")).GetProperty("items");
        await Assert.That(search.EnumerateArray().Single(i=>i.GetProperty("id").GetInt64()==ids["Good"]).GetProperty("poster_available").GetBoolean()).IsTrue();
        await RunArtworkEdgeAsync(guest.BaseAddress!,lib,ids["Good"],ids["NoArt"],"visible");
        await Check(guest,"Good",HttpStatusCode.OK,data:png);
        await Check(guest,"Good",HttpStatusCode.OK,"backdrop",jpeg);
        await Check(guest,"root-a.mp4",HttpStatusCode.OK,data:png);
        foreach(var key in new[]{"Bad","External","Foreign","Pending","NoArt","Svg","Shared","root-b.mp4"})
            await Check(guest,key,HttpStatusCode.NotFound);
        await Check(owner,"Pending",HttpStatusCode.NotFound);
        await Check(guest,"Good",HttpStatusCode.NotFound,"arbitrary");
        var poster=factory.ResolvePath("primary/Good/poster.png");
        var originalStamp=File.GetLastWriteTimeUtc(poster);
        var corrupt=PngComment(rawPng,66);
        File.WriteAllBytes(poster,corrupt);File.SetLastWriteTimeUtc(poster,originalStamp);
        await Assert.That(File.GetLastWriteTimeUtc(poster)).IsEqualTo(originalStamp);
        // This deliberately demonstrates the distinction between a cheap stat
        // hint and actual SHA-authorized bytes; the browser must fall back.
        await CheckHint(guest,"Good",true,true);
        await RunArtworkEdgeAsync(guest.BaseAddress!,lib,ids["Good"],ids["NoArt"],"tampered");
        await Check(guest,"Good",HttpStatusCode.NotFound);
        File.WriteAllBytes(poster,png);File.SetLastWriteTimeUtc(poster,originalStamp);
        await Check(guest,"Good",HttpStatusCode.OK,data:png);
        File.Delete(poster);
        await CheckHint(guest,"Good",false,true);
        await Check(guest,"Good",HttpStatusCode.NotFound);
        File.WriteAllBytes(poster,png);File.SetLastWriteTimeUtc(poster,originalStamp);
        await factory.SeedMetaAsync(new Meta{Path="/test/primary/Good",Hide="^poster[.]png$",HideSub=true});
        await CheckHint(guest,"Good",false,true);
        await CheckHint(owner,"Good",true,true);
        await RunArtworkEdgeAsync(guest.BaseAddress!,lib,ids["Good"],ids["NoArt"],"hidden");
        await Check(guest,"Good",HttpStatusCode.NotFound);
        await Check(guest,"Good",HttpStatusCode.OK,"backdrop",jpeg);
        await Check(owner,"Good",HttpStatusCode.OK,data:png);
        string digest;
        using var artworkArchive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            digest=await db.MediaContentArtworkManifests.Where(m=>m.LibraryId==lib).Select(m=>m.EvidenceDigest).SingleAsync();
            await db.MediaContentArtworkManifests.Where(m=>m.LibraryId==lib).ExecuteUpdateAsync(s=>s.SetProperty(m=>m.EvidenceDigest,"corrupt"));
        }
        await Check(owner,"Good",HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentArtworkManifests.Where(m=>m.LibraryId==lib).ExecuteUpdateAsync(s=>s.SetProperty(m=>m.EvidenceDigest,digest));
            await db.Storages.Where(s=>s.MountPath=="/test").ExecuteUpdateAsync(s=>s.SetProperty(m=>m.Disabled,true));
        }
        await Check(owner,"Good",HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Storages.Where(s=>s.MountPath=="/test").ExecuteUpdateAsync(s=>s.SetProperty(m=>m.Disabled,false));
        }
        await Check(owner,"Good",HttpStatusCode.OK,data:png);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var manifest=await db.MediaContentArtworkManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(JsonDocument.Parse(manifest.EvidenceJson).RootElement.GetArrayLength()).IsEqualTo(3);
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyPublication",StringComparison.Ordinal));
            bool rejected=false;
            try{await db.GetService<IMigrator>().MigrateAsync(prior);}
            catch(System.Data.Common.DbException ex){rejected=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&(pg.MessageText.Contains("Clear content artwork")||pg.MessageText.Contains("Clear content publication lifecycle"))||
                ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(rejected).IsTrue();
            await db.Database.MigrateAsync();
            await Assert.That(await db.MediaContentArtworkManifests.CountAsync()).IsEqualTo(1);
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(artworkArchive,null);
            await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==ids["Good"])
                .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.BackdropPath,"/test/other/poster.png"));
        }
        await Check(owner,"Good",HttpStatusCode.NotFound,"backdrop");
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            // No evidence (as on an earlier publication) must never authorize an image.
            await db.MediaContentArtworkManifests.Where(m=>m.LibraryId==lib).ExecuteDeleteAsync();
        }
        await Check(owner,"Good",HttpStatusCode.NotFound);
        await CheckHint(owner,"Good",false,false);
        var list=await Api(guest,"media/items?library_id="+lib);
        await Assert.That(list.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==ids["Good"])).IsTrue();
        artworkArchive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(artworkArchive,null,null);
            var restored=await db.MediaContentArtworkManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==lib);
            await Assert.That(restored.EvidenceDigest).IsEqualTo(digest);
            using var restoredRows=JsonDocument.Parse(restored.EvidenceJson);
            await Assert.That(restoredRows.RootElement.GetArrayLength()).IsEqualTo(3);
        }
        // Restore preserves evidence and disables access until explicit proof.
        await Check(owner,"Good",HttpStatusCode.NotFound);
        await ActivateRestored(owner,lib);
        await Check(guest,"Good",HttpStatusCode.NotFound);
        await Check(owner,"Good",HttpStatusCode.OK,data:png);
        await Check(owner,"Good",HttpStatusCode.OK,"backdrop",jpeg);
    }


    [Test]
    public async Task Experimental_Publication_State_History_And_Missing_Header_Fail_Closed()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/Published/published.mp4",[1,2,3]);
        await factory.WriteFileAsync("ordinary/Ordinary/ordinary.mp4",[4,5,6]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("lifecycleOwner",pass);await Login(owner,"lifecycleOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary");
        var ordinary=await CreateAndScan(owner,"/test/ordinary");
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        long actor,item;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="lifecycleOwner").Select(u=>u.Id).SingleAsync();
            item=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id).Select(i=>i.Id).SingleAsync();
        }
        var publication=await Freeze(factory,owner,id,1,actor);
        string List(long lib)=>"media/items?library_id="+lib;
        await Assert.That((await Api(guest,List(id))).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Assert.That((await Api(guest,List(ordinary))).GetProperty("total").GetInt32()).IsEqualTo(1);
        string initialDigest,archiveDigest;
        async Task<ContentReadScope> Current()
        {
            await using var scope=factory.Services.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==actor);
            return await LibraryRootDraftEndpoints.CaptureContentReadScopeAsync(user,db,
                scope.ServiceProvider.GetRequiredService<MountService>(),default);
        }
        async Task Denied()
        {
            var current=await Current();
            await Assert.That(current.ProtectedLibraries.Contains(id)).IsTrue();
            await Assert.That(current.VisibleLibraries.Contains(id)).IsFalse();
            await Assert.That(current.Items.Contains(item)).IsFalse();
            await Api(guest,List(id),code:404);
            await Api(owner,"media/items/"+item,code:404);
            await Assert.That((await Api(guest,List(ordinary))).GetProperty("total").GetInt32()).IsEqualTo(1);
        }
        var first=await Current();initialDigest=first.Digest;
        await Assert.That(first.Items.Contains(item)).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var state=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
            var history=await db.MediaContentPublicationHistories.SingleAsync(h=>h.LibraryId==id);
            var header=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
            archiveDigest=history.ArchiveDigest;
            await Assert.That(state.Active&&state.Epoch==1&&state.PublicationId==publication&&state.ArchiveDigest==archiveDigest).IsTrue();
            await Assert.That(history.PublicationDigest).IsEqualTo(header.EvidenceDigest);
            await Assert.That(archiveDigest).IsEqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(history.ArchiveJson))));
            using var archive=JsonDocument.Parse(history.ArchiveJson);
            await Assert.That(archive.RootElement.GetProperty("header").GetProperty("PublicationId").GetString()).IsEqualTo(publication);
            await Assert.That(archive.RootElement.GetProperty("rows").GetArrayLength()).IsEqualTo(header.ItemCount+header.FileCount);
            var originalArchive=history.ArchiveJson;
            history.ArchiveJson="{}";
            await Assert.ThrowsAsync<InvalidOperationException>(async ()=>await db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            // Direct SQL fault injection is not a production API. Activation
            // must reject even if the current serving rows are still intact.
            await db.MediaContentPublicationHistories.Where(h=>h.LibraryId==id)
                .ExecuteUpdateAsync(h=>h.SetProperty(p=>p.ArchiveJson,"{}"));
            await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,header,state,default)).IsFalse();
            await db.MediaContentPublicationHistories.Where(h=>h.LibraryId==id)
                .ExecuteUpdateAsync(h=>h.SetProperty(p=>p.ArchiveJson,originalArchive));
            await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,header,state,default)).IsTrue();
            var oldest=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentLargePlaybackManifest",StringComparison.Ordinal));
            bool refused=false;
            try{await db.GetService<IMigrator>().MigrateAsync(oldest);}
            catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&
                    pg.MessageText.Contains("Clear content publication")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(refused).IsTrue();
            await db.Database.MigrateAsync();
            await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id)
                .ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Active,false).SetProperty(p=>p.Epoch,2));
        }
        await Denied();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            // Test-only corruption/transition: same header with new epoch must
            // invalidate previously captured authorization even if visible again.
            await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id)
                .ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Active,true).SetProperty(p=>p.Epoch,3));
        }
        var again=await Current();
        await Assert.That(again.Items.Contains(item)).IsTrue();
        await Assert.That(again.Digest!=initialDigest).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id)
                .ExecuteUpdateAsync(s=>s.SetProperty(p=>p.ArchiveDigest,new string('0',64)));
        }
        await Denied();

        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id)
                .ExecuteUpdateAsync(s=>s.SetProperty(p=>p.ArchiveDigest,archiveDigest));
            var state=await db.MediaContentPublicationStates.SingleAsync(s=>s.LibraryId==id);
            var expectation=new PublicationLifecycleExpectation(id,state.PublicationId,state.Revision,state.Epoch,state.Active,
                state.Revoked,state.ArchiveDigest,actor);
            await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,expectation,actor,"revoke",false,DateTimeOffset.UtcNow)).IsTrue();
            await db.SaveChangesAsync();
            await Assert.That(state.Revoked&&!state.Active&&state.Epoch==4).IsTrue();
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPublicationLifecycle",StringComparison.Ordinal));
            bool refused=false;
            try{await db.GetService<IMigrator>().MigrateAsync(prior);}
            catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&
                pg.MessageText.Contains("Clear content publication revocation")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(refused).IsTrue();
            await db.Database.MigrateAsync();
            await Assert.That((await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id)).Revoked).IsTrue();
        }
        await Denied();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id).ExecuteDeleteAsync();
        }
        await Denied();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            // A historical marker survives loss of current header/rows, and
            // the old compatibility path cannot prove the physical boundary.
            await db.MediaContentPublications.Where(p=>p.LibraryId==id).ExecuteDeleteAsync();
            await Assert.That(await db.MediaContentPublicationHistories.CountAsync(h=>h.LibraryId==id)).IsEqualTo(1);
            await Assert.That(await LibraryRootDraftEndpoints.CaptureJellyfinLegacyScopeAsync(db,
                scope.ServiceProvider.GetRequiredService<MountService>(),default)).IsNull();
        }
        await Denied();
    }


    [Test]
    public async Task Experimental_Legacy_Publication_Migration_Does_Not_Infer_Activation()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();await factory.WriteFileAsync("legacy/One/one.mp4",[1,2,3]);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("oldPublicationOwner",pass);
        await Login(owner,"oldPublicationOwner",pass);
        var id=await CreateAndScan(owner,"/test/legacy");
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var library=await db.MediaLibraries.AsNoTracking().SingleAsync(l=>l.Id==id);
            var actor=await db.Users.AsNoTracking().SingleAsync(u=>u.Username=="oldPublicationOwner");
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentLargePlaybackManifest",StringComparison.Ordinal));
            // Empty lifecycle migration may be downgraded. A pre-existing
            // immutable publication is then stored in the legacy schema.
            await db.GetService<IMigrator>().MigrateAsync(prior);
            await Assert.That(await DbInitializer.TableExistsAsync(db,"x_media_content_publication_states",db.Database.IsNpgsql(),default)).IsFalse();
            db.MediaContentPublications.Add(new MediaContentPublication{LibraryId=id,PublicationId=Guid.NewGuid().ToString("N"),
                Revision=1,OwnerId=actor.Id,PrimaryIdentity=library.RootIdentity,PrimaryVersion=library.RootVersion,
                SourceProof=new string('1',64),EvidenceDigest=new string('2',64),CreatedAt=DateTimeOffset.UtcNow});
            await db.SaveChangesAsync();
            await db.Database.MigrateAsync();
            await Assert.That(await db.MediaContentPublications.CountAsync(p=>p.LibraryId==id)).IsEqualTo(1);
            await Assert.That(await db.MediaContentPublicationStates.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaContentPublicationHistories.CountAsync()).IsEqualTo(0);
            var protectedIds=await LibraryRootDraftEndpoints.ProtectedPublicationLibraryIdsAsync(db,default);
            await Assert.That(protectedIds.Contains(id)).IsTrue();
        }
        await Api(guest,"media/items?library_id="+id,code:404);
    }


    [Test]
    public async Task Experimental_Publication_Lifecycle_Admin_Preview_Confirm_And_Revocation_Real_Kestrel()
    {
        var priorJellyfin=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new ProtectedJellyfinClientRuntime(true));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var anotherOwnerSession=factory.CreateClient();
            using var other=factory.CreateClient();using var guest=factory.CreateClient();using var device=factory.CreateClient();
            await factory.SeedStorageAsync();
            var video=SpriteFixture();
            await factory.WriteFileAsync("primary/Good/movie.mp4",video);
            await factory.WriteFileAsync("ordinary/One/other.mp4",video);
            var pass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("lifecycleAdmin",pass);await factory.SeedUserAsync("lifecycleOther",pass);
            await Login(owner,"lifecycleAdmin",pass);await Login(other,"lifecycleOther",pass);
            await Task.Delay(1100);
            await Login(anotherOwnerSession,"lifecycleAdmin",pass);
            await Assert.That(owner.DefaultRequestHeaders.GetValues("Authorization").Single()!=
                anotherOwnerSession.DefaultRequestHeaders.GetValues("Authorization").Single()).IsTrue();
            var id=await CreateAndScan(owner,"/test/primary");
            var ordinary=await CreateAndScan(owner,"/test/ordinary");
            long actor,item,file;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="lifecycleAdmin").Select(u=>u.Id).SingleAsync();
                item=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id).Select(i=>i.Id).SingleAsync();
                file=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==item).Select(f=>f.Id).SingleAsync();
            }
            var grade="media/manage/content-grade/libraries/"+id;
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            var pub=await Freeze(factory,owner,id,1,actor,transport:true);
            var lifecycle=grade+"/publication";
            var list="media/items?library_id="+id;
            string Id(char k,long n)=>k+n.ToString("x31");
            var clientItem="/jellyfin/Protected/Items/"+Id('c',item);
            async Task<string> IssueWeb()
                =>(await Api(owner,"media/playback/protected/direct",new{itemId=item,fileId=file})).GetProperty("url").GetString()!;
            async Task Status(HttpClient client,string url,HttpStatusCode expected,string? token=null)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,url);
                if(token!=null)req.Headers.Add("X-OpenList-Protected-Playback",token);
                using var resp=await client.SendAsync(req);
                await Assert.That(resp.StatusCode).IsEqualTo(expected);
            }
            async Task<(string Url,string Token)> PairAndIssue()
            {
                using var p=await device.PostAsync("/jellyfin/Protected/Pair",null);
                await Assert.That(p.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var code=(await p.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString()!;
                await Api(owner,"media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=code,libraryId=id});
                using var resp=await device.PostAsJsonAsync(clientItem+"/Playback",new{mediaSourceId=Id('d',file)});
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var j=await resp.Content.ReadFromJsonAsync<JsonElement>();
                return (j.GetProperty("StreamUrl").GetString()!,j.GetProperty("PlaybackGrant").GetString()!);
            }
            using(var login=await guest.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="lifecycleAdmin",Pw=pass}))
            {
                await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
                device.DefaultRequestHeaders.Add("X-Emby-Token",(await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString()!);
            }
            var originalWeb=await IssueWeb();var originalDevice=await PairAndIssue();
            await Status(guest,originalWeb,HttpStatusCode.OK);
            await Status(device,originalDevice.Url,HttpStatusCode.OK,originalDevice.Token);
            await Api(other,lifecycle,code:404);
            var initial=(await Api(owner,lifecycle)).GetProperty("state");
            await Assert.That(initial.GetProperty("epoch").GetInt64()).IsEqualTo(1);
            await Assert.That(initial.GetProperty("active").GetBoolean()).IsTrue();
            object Command(string action,long epoch)=>new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action};
            async Task<string> Preview(string action,long epoch)
                =>(await Api(owner,lifecycle+"/preview",Command(action,epoch))).GetProperty("previewId").GetString()!;
            async Task<JsonElement> Confirm(string token,string requestId,int code=200,HttpClient? client=null)
                =>await Api(client??owner,lifecycle+"/confirm",new{previewId=token,requestId},code);
            await Api(other,lifecycle+"/preview",Command("disable",1),code:404);
            await Api(owner,lifecycle+"/preview",Command("disable",2),code:409);
            await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=1,action="disable",unexpected=true},code:400);
            using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+lifecycle+"/preview"))
            {
                cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(Command("disable",1));
                using var denied=await owner.SendAsync(cross);
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
            var disable=await Preview("disable",1);var disableRequest=Guid.NewGuid().ToString("N");
            await Confirm(disable,disableRequest,409,anotherOwnerSession);
            var disabled=await Confirm(disable,disableRequest);
            await Assert.That(disabled.GetProperty("receipt").GetProperty("epoch").GetInt64()).IsEqualTo(2);
            await Assert.That(disabled.GetProperty("receipt").GetProperty("active").GetBoolean()).IsFalse();
            await Assert.That((await Confirm(disable,disableRequest)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Api(guest,list,code:404);
            await Assert.That((await Api(guest,"media/items?library_id="+ordinary)).GetProperty("total").GetInt32()).IsEqualTo(1);
            // Do not probe either old grant until after reactivation: otherwise
            // observing the inactive state could itself remove the grant.
            // Prove the capability was actually removed immediately, not just
            // left in memory to disappear when the disabled source is observed.
            var oldToken=originalWeb.Split("grant=",StringSplitOptions.None).Last();
            await Assert.That(factory.Services.GetRequiredService<ContentPlaybackGrantStore>()
                .FindStream(oldToken,ContentPlaybackGrantKind.DirectStream)).IsNull();

            // Editable draft and frozen publication remain independent.
            await Save(owner,grade,new{expectedRevision=1,scope="library",grade="restricted",visibility="private",review="rejected"});
            var activate=await Preview("activate",2);
            var path=factory.ResolvePath("primary/Good/movie.mp4");
            var stamp=File.GetLastWriteTimeUtc(path);var changed=video.ToArray();changed[^1]^=1;
            File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
            await Confirm(activate,Guid.NewGuid().ToString("N"),409);
            await Api(guest,list,code:404);
            File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,stamp);
            var active=await Confirm(await Preview("activate",2),Guid.NewGuid().ToString("N"));
            await Assert.That(active.GetProperty("receipt").GetProperty("epoch").GetInt64()).IsEqualTo(3);
            // No old Web or device grant revives even though the source and
            // publication identity are exactly the same as before disabling.
            await Status(guest,originalWeb,HttpStatusCode.NotFound);
            await Status(device,originalDevice.Url,HttpStatusCode.NotFound,originalDevice.Token);
            var freshWeb=await IssueWeb();var freshDevice=await PairAndIssue();
            await Status(guest,freshWeb,HttpStatusCode.OK);
            await Status(device,freshDevice.Url,HttpStatusCode.OK,freshDevice.Token);

            // Lowering authority is possible even with a changed source.
            File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
            var revoked=await Confirm(await Preview("revoke",3),Guid.NewGuid().ToString("N"));
            await Assert.That(revoked.GetProperty("receipt").GetProperty("revoked").GetBoolean()).IsTrue();
            await Assert.That(revoked.GetProperty("receipt").GetProperty("epoch").GetInt64()).IsEqualTo(4);
            File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,stamp);
            await Api(owner,lifecycle+"/preview",Command("activate",4),code:409);
            await Api(guest,list,code:404);
            await Status(guest,freshWeb,HttpStatusCode.NotFound);
            await Status(device,freshDevice.Url,HttpStatusCode.NotFound,freshDevice.Token);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var state=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
                await Assert.That(state.Revoked&&!state.Active&&state.Epoch==4).IsTrue();
                await Assert.That(await db.MediaContentPublicationHistories.CountAsync(h=>h.LibraryId==id)).IsEqualTo(1);
                await Assert.That(await db.Set<MediaDecision>().CountAsync(r=>r.UserId==actor&&r.RequestId.StartsWith("publication-lifecycle:"+id+":"))).IsEqualTo(3);
            }
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",priorJellyfin);}
    }


    [Test]
    public async Task Experimental_Publication_Republish_Atomic_New_Revision_And_Old_Grants_Real_Kestrel()
    {
        var priorJellyfin=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new ProtectedJellyfinClientRuntime(true));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var anotherOwnerSession=factory.CreateClient();
            using var other=factory.CreateClient();using var guest=factory.CreateClient();using var device=factory.CreateClient();
            await factory.SeedStorageAsync();
            var video=SpriteFixture();
            await factory.WriteFileAsync("primary/Good/movie.mp4",video);
            await factory.WriteFileAsync("primary/Pending/movie.mp4",video);
            await factory.WriteFileAsync("ordinary/One/other.mp4",video);
            var pass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("republishAdmin",pass);await factory.SeedUserAsync("republishOther",pass);
            await Login(owner,"republishAdmin",pass);await Login(other,"republishOther",pass);
            await Task.Delay(1100);await Login(anotherOwnerSession,"republishAdmin",pass);
            var id=await CreateAndScan(owner,"/test/primary");
            var otherId=await CreateAndScan(owner,"/test/ordinary");
            long actor,item,file,pending;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="republishAdmin").Select(u=>u.Id).SingleAsync();
                var items=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id).ToArrayAsync();
                item=items.Single(i=>i.DirectoryPath.EndsWith("/Good")).Id;
                var pendingItem=items.Single(i=>i.DirectoryPath.EndsWith("/Pending")).Id;
                file=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==item).Select(f=>f.Id).SingleAsync();
                pending=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==pendingItem).Select(f=>f.Id).SingleAsync();
            }
            var grade="media/manage/content-grade/libraries/"+id;
            var lifecycle=grade+"/publication";var republish=lifecycle+"/republish";var projection=grade+"/projection";
            var list="media/items?library_id="+id;
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            var pub=await Freeze(factory,owner,id,1,actor,transport:true);
            string archive1,candidate1;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                archive1=(await db.MediaContentPublicationHistories.AsNoTracking().SingleAsync(h=>h.LibraryId==id)).ArchiveJson;
                candidate1=(await db.MediaContentProjections.AsNoTracking().SingleAsync(h=>h.LibraryId==id)).ProjectionId;
            }
            async Task<string> IssueWeb()
                =>(await Api(owner,"media/playback/protected/direct",new{itemId=item,fileId=file})).GetProperty("url").GetString()!;
            async Task Status(HttpClient client,string url,HttpStatusCode expected,string? token=null)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,url);
                if(token!=null)req.Headers.Add("X-OpenList-Protected-Playback",token);
                using var resp=await client.SendAsync(req);await Assert.That(resp.StatusCode).IsEqualTo(expected);
            }
            string Id(char k,long n)=>k+n.ToString("x31");
            var clientItem="/jellyfin/Protected/Items/"+Id('c',item);
            async Task<(string Url,string Token)> PairAndIssue()
            {
                using var p=await device.PostAsync("/jellyfin/Protected/Pair",null);
                await Assert.That(p.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var c=(await p.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString()!;
                await Api(owner,"media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=c,libraryId=id});
                using var resp=await device.PostAsJsonAsync(clientItem+"/Playback",new{mediaSourceId=Id('d',file)});
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var j=await resp.Content.ReadFromJsonAsync<JsonElement>();
                return (j.GetProperty("StreamUrl").GetString()!,j.GetProperty("PlaybackGrant").GetString()!);
            }
            using(var login=await guest.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="republishAdmin",Pw=pass}))
            {
                await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
                device.DefaultRequestHeaders.Add("X-Emby-Token",(await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString()!);
            }
            var oldWeb=await IssueWeb();var oldDevice=await PairAndIssue();
            await Status(guest,oldWeb,HttpStatusCode.OK);await Status(device,oldDevice.Url,HttpStatusCode.OK,oldDevice.Token);
            await Assert.That((await Api(guest,list)).GetProperty("total").GetInt32()).IsEqualTo(2);
            object Command(string old,long revision,long epoch,string candidate,long draft,bool transport=true)=>
                new{publicationId=old,expectedRevision=revision,expectedEpoch=epoch,projectionId=candidate,
                    expectedDraftRevision=draft,includeTransport=transport,includeLargePlayback=false};
            async Task<JsonElement> Confirm(string token,string requestId,int code=200,HttpClient? client=null)
                =>await Api(client??owner,republish+"/confirm",new{previewId=token,requestId},code);
            async Task<string> Preview(object command)
                =>(await Api(owner,republish+"/preview",command)).GetProperty("previewId").GetString()!;
            async Task<string> Candidate(long draft,string expected)
            {
                var p=await Api(owner,projection+"/preview",new{expectedRevision=draft,expectedProjectionId=expected});
                return (await Api(owner,projection+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
                    .GetProperty("projectionId").GetString()!;
            }
            var firstCommand=Command(pub,1,1,candidate1,1);
            await Api(other,republish+"/preview",firstCommand,404);
            using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+republish+"/preview"))
            {
                cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(firstCommand);
                using var denied=await owner.SendAsync(cross);
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
            await Api(owner,republish+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=1,
                projectionId=candidate1,expectedDraftRevision=1,includeTransport=true,includeLargePlayback=false,extra=true},400);
            await Api(owner,republish+"/preview",Command(pub,2,1,candidate1,1),409);
            var stale=await Preview(firstCommand);
            var staleRequest=Guid.NewGuid().ToString("N");
            await Confirm(stale,staleRequest,409,anotherOwnerSession);
            await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=pending,review="pending"});
            await Confirm(stale,staleRequest,409);
            var candidate2=await Candidate(2,candidate1);
            var command=Command(pub,1,1,candidate2,2);
            var tamper=await Preview(command);
            var path=factory.ResolvePath("primary/Good/movie.mp4");var stamp=File.GetLastWriteTimeUtc(path);
            var changed=video.ToArray();changed[^1]^=1;
            File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,stamp);
            await Confirm(tamper,Guid.NewGuid().ToString("N"),409);
            File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,stamp);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.MediaContentPublicationHistories.CountAsync(h=>h.LibraryId==id)).IsEqualTo(1);
                await Assert.That((await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id)).Epoch).IsEqualTo(1);
            }
            var preview=await Api(owner,republish+"/preview",command);
            await Assert.That(preview.GetProperty("activeAfter").GetBoolean()).IsFalse();
            await Assert.That(preview.GetProperty("oldAccessEnds").GetBoolean()).IsTrue();
            var token=preview.GetProperty("previewId").GetString()!;
            var pub2=preview.GetProperty("nextPublicationId").GetString()!;
            var request=Guid.NewGuid().ToString("N");
            var receipt=(await Confirm(token,request)).GetProperty("receipt");
            await Assert.That(receipt.GetProperty("publicationId").GetString()).IsEqualTo(pub2);
            await Assert.That(receipt.GetProperty("revision").GetInt64()).IsEqualTo(2);
            await Assert.That(receipt.GetProperty("epoch").GetInt64()).IsEqualTo(2);
            await Assert.That(receipt.GetProperty("active").GetBoolean()).IsFalse();
            await Assert.That((await Confirm(token,request)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Confirm(stale,request,409);
            await Api(guest,list,code:404);
            await Assert.That((await Api(guest,"media/items?library_id="+otherId)).GetProperty("total").GetInt32()).IsEqualTo(1);
            string archive2;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var histories=await db.MediaContentPublicationHistories.AsNoTracking().Where(h=>h.LibraryId==id).OrderBy(h=>h.Revision).ToArrayAsync();
                await Assert.That(histories.Length).IsEqualTo(2);
                await Assert.That(histories[0].ArchiveJson).IsEqualTo(archive1);
                archive2=histories[1].ArchiveJson;
                var h=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
                var s=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
                await Assert.That(h.DraftRevision==2&&s.Epoch==2&&!s.Active&&!s.Revoked).IsTrue();
                await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,h,s,default)).IsTrue();
                await Assert.That((await db.MediaContentTransportManifests.AsNoTracking().SingleAsync(m=>m.LibraryId==id)).PublicationId).IsEqualTo(pub2);
            }
            var activate=await Api(owner,lifecycle+"/preview",new{publicationId=pub2,expectedRevision=2,expectedEpoch=2,action="activate"});
            await Api(owner,lifecycle+"/confirm",new{previewId=activate.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Assert.That((await Api(guest,list)).GetProperty("total").GetInt32()).IsEqualTo(1);
            await Status(guest,oldWeb,HttpStatusCode.NotFound);
            await Status(device,oldDevice.Url,HttpStatusCode.NotFound,oldDevice.Token);
            var freshWeb=await IssueWeb();var freshDevice=await PairAndIssue();
            await Status(guest,freshWeb,HttpStatusCode.OK);await Status(device,freshDevice.Url,HttpStatusCode.OK,freshDevice.Token);
            var revoked=await Api(owner,lifecycle+"/preview",new{publicationId=pub2,expectedRevision=2,expectedEpoch=3,action="revoke"});
            await Api(owner,lifecycle+"/confirm",new{previewId=revoked.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Api(owner,lifecycle+"/preview",new{publicationId=pub2,expectedRevision=2,expectedEpoch=4,action="activate"},409);
            var third=await Preview(Command(pub2,2,4,candidate2,2,false));
            var thirdReceipt=(await Confirm(third,Guid.NewGuid().ToString("N"))).GetProperty("receipt");
            await Assert.That(thirdReceipt.GetProperty("revision").GetInt64()).IsEqualTo(3);
            await Assert.That(thirdReceipt.GetProperty("epoch").GetInt64()).IsEqualTo(5);
            await Assert.That(thirdReceipt.GetProperty("active").GetBoolean()).IsFalse();
            await Assert.That(thirdReceipt.GetProperty("revoked").GetBoolean()).IsFalse();
            await Api(guest,list,code:404);
            await Status(guest,freshWeb,HttpStatusCode.NotFound);await Status(device,freshDevice.Url,HttpStatusCode.NotFound,freshDevice.Token);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var histories=await db.MediaContentPublicationHistories.AsNoTracking().Where(h=>h.LibraryId==id).OrderBy(h=>h.Revision).ToArrayAsync();
                await Assert.That(histories.Length).IsEqualTo(3);
                await Assert.That(histories[0].ArchiveJson).IsEqualTo(archive1);
                await Assert.That(histories[1].ArchiveJson).IsEqualTo(archive2);
                await Assert.That(await db.MediaContentTransportManifests.AnyAsync(m=>m.LibraryId==id)).IsFalse();
                var h=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
                var s=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
                await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,h,s,default)).IsTrue();
                await Assert.That(await db.Set<MediaDecision>().CountAsync(r=>r.UserId==actor&&r.RequestId.StartsWith("publication-republish:"+id+":"))).IsEqualTo(2);
            }
            await Assert.That(File.ReadAllBytes(path).SequenceEqual(video)).IsTrue();
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",priorJellyfin);}
    }


    [Test]
    public async Task Experimental_Publication_Full_Restore_Preserves_Revocation_History_And_Advances_Epoch()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new ProtectedJellyfinClientRuntime(true));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var device=factory.CreateClient();
            await factory.SeedStorageAsync();
            var video=SpriteFixture();
            await factory.WriteFileAsync("root/Good/movie.mp4",video);
            await factory.WriteFileAsync("ordinary/One/other.mp4",video);
            var pass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("restoreOwner",pass);await Login(owner,"restoreOwner",pass);
            var id=await CreateAndScan(owner,"/test/root");var ordinary=await CreateAndScan(owner,"/test/ordinary");
            long actor,item,file;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="restoreOwner").Select(u=>u.Id).SingleAsync();
                item=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id).Select(i=>i.Id).SingleAsync();
                file=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==item).Select(f=>f.Id).SingleAsync();
            }
            async Task<MemoryStream> Backup()
            {
                var result=new MemoryStream();await using var scope=factory.Services.CreateAsyncScope();
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},
                    new BackupMaintenanceGate()).ExportAsync(result,null);result.Position=0;return result;
            }
            async Task Restore(MemoryStream archive,bool refused=false)
            {
                archive.Position=0;await using var scope=factory.Services.CreateAsyncScope();
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                try
                {
                    var result=await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},
                        new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
                    await Assert.That(refused).IsFalse();
                    await Assert.That(result.Warnings.Any(w=>w.Contains("Restored publication evidence is inactive",StringComparison.Ordinal))).IsTrue();
                }
                catch(BackupException ex)
                {
                    await Assert.That(refused).IsTrue();
                    await Assert.That(ex.Message.StartsWith("Publication restore refused:",StringComparison.Ordinal)).IsTrue();
                }
            }
            async Task<MediaContentPublicationState> State()
            {
                await using var scope=factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().MediaContentPublicationStates.AsNoTracking()
                    .SingleAsync(s=>s.LibraryId==id);
            }
            async Task<string[]> Archives()
            {
                await using var scope=factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().MediaContentPublicationHistories.AsNoTracking()
                    .Where(h=>h.LibraryId==id).OrderBy(h=>h.Revision).Select(h=>h.ArchiveJson).ToArrayAsync();
            }
            var grade="media/manage/content-grade/libraries/"+id;var lifecycle=grade+"/publication";
            var list="media/items?library_id="+id;
            using var prePublication=await Backup();
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            var pub=await Freeze(factory,owner,id,1,actor,transport:true);
            var originalArchives=await Archives();
            using var activeV1=await Backup();
            async Task<string> IssueWeb()
                =>(await Api(owner,"media/playback/protected/direct",new{itemId=item,fileId=file})).GetProperty("url").GetString()!;
            string Opaque(char k,long n)=>k+n.ToString("x31");
            async Task<(string Url,string Token)> IssueDevice()
            {
                using var p=await device.PostAsync("/jellyfin/Protected/Pair",null);
                await Assert.That(p.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var code=(await p.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString()!;
                await Api(owner,"media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=code,libraryId=id});
                using var response=await device.PostAsJsonAsync("/jellyfin/Protected/Items/"+Opaque('c',item)+"/Playback",new{mediaSourceId=Opaque('d',file)});
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var j=await response.Content.ReadFromJsonAsync<JsonElement>();
                return (j.GetProperty("StreamUrl").GetString()!,j.GetProperty("PlaybackGrant").GetString()!);
            }
            async Task Check(HttpClient client,string url,HttpStatusCode expected,string? token=null)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,url);
                if(token!=null)req.Headers.Add("X-OpenList-Protected-Playback",token);
                using var response=await client.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(expected);
            }
            using(var login=await guest.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="restoreOwner",Pw=pass}))
            {
                await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
                device.DefaultRequestHeaders.Add("X-Emby-Token",(await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString()!);
            }
            var oldWeb=await IssueWeb();var oldDevice=await IssueDevice();
            await Check(guest,oldWeb,HttpStatusCode.OK);await Check(device,oldDevice.Url,HttpStatusCode.OK,oldDevice.Token);
            // The actual restore service (not HTTP token invalidation) changes
            // the persistent publication epoch and invalidates previous grants.
            await Restore(activeV1);
            var inactive=await State();
            await Assert.That(inactive.PublicationId==pub&&!inactive.Active&&!inactive.Revoked&&inactive.Epoch==2).IsTrue();
            await Api(guest,list,code:404);
            await ActivateRestored(owner,id);
            await Assert.That((await State()).Epoch).IsEqualTo(3);
            await Check(guest,oldWeb,HttpStatusCode.NotFound);await Check(device,oldDevice.Url,HttpStatusCode.NotFound,oldDevice.Token);
            await Assert.That(factory.Services.GetRequiredService<GlobalTokenEpoch>().Utc).IsEqualTo(default(DateTime));
            await Check(guest,await IssueWeb(),HttpStatusCode.OK);
            var revoked=await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=3,action="revoke"});
            await Api(owner,lifecycle+"/confirm",new{previewId=revoked.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Restore(activeV1);
            var restoredRevoked=await State();
            await Assert.That(restoredRevoked.PublicationId==pub&&!restoredRevoked.Active&&restoredRevoked.Revoked&&restoredRevoked.Epoch==5).IsTrue();
            await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=5,action="activate"},409);
            await Restore(prePublication,true);
            await Assert.That((await State()).Epoch).IsEqualTo(5);
            await Assert.That((await Archives()).SequenceEqual(originalArchives)).IsTrue();
            await Api(guest,list,code:404);
            await Assert.That((await Api(guest,"media/items?library_id="+ordinary)).GetProperty("total").GetInt32()).IsEqualTo(1);
            var projection=await Api(owner,grade+"/projection");var candidate=projection.GetProperty("projectionId").GetString()!;
            var newPreview=await Api(owner,lifecycle+"/republish/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=5,
                projectionId=candidate,expectedDraftRevision=1,includeTransport=true,includeLargePlayback=false});
            var receipt=(await Api(owner,lifecycle+"/republish/confirm",new{previewId=newPreview.GetProperty("previewId").GetString(),
                requestId=Guid.NewGuid().ToString("N")})).GetProperty("receipt");
            var pub2=receipt.GetProperty("publicationId").GetString()!;
            await ActivateRestored(owner,id);
            var v2=await State();
            await Assert.That(v2.PublicationId==pub2&&v2.Revision==2&&v2.Active&&v2.Epoch==7).IsTrue();
            var archives2=await Archives();
            await Assert.That(archives2.Length).IsEqualTo(2);
            using var activeV2=await Backup();
            await Restore(activeV1,true);
            await Assert.That((await State()).PublicationId).IsEqualTo(pub2);
            await Assert.That((await State()).Active).IsTrue();
            await Assert.That((await Archives()).SequenceEqual(archives2)).IsTrue();
            await Restore(activeV2);
            await Assert.That((await State()).Epoch).IsEqualTo(8);
            await Assert.That((await State()).Active).IsFalse();
            // A backup can pass its outer table checksum while containing a
            // corrupt protected archive. The original good backup repairs the
            // currently corrupted JSON; the malformed archive cannot roll it back.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaContentPublicationHistories.Where(h=>h.LibraryId==id&&h.Revision==2)
                    .ExecuteUpdateAsync(h=>h.SetProperty(x=>x.ArchiveJson,"{}"));
            }
            using var corrupt=await Backup();
            await Restore(activeV2);
            var repaired=await State();await Assert.That(repaired.Epoch).IsEqualTo(9);
            await Restore(corrupt,true);
            await Assert.That((await State()).Epoch).IsEqualTo(9);
            await Assert.That((await Archives()).SequenceEqual(archives2)).IsTrue();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Epoch,long.MaxValue));
            }
            await Restore(activeV2,true);
            await Assert.That((await State()).Epoch).IsEqualTo(long.MaxValue);
            // Missing prior pointer makes old epochs unknowable. Preserve the
            // archive but conservatively revoke the recovered ID.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaContentPublicationStates.Where(s=>s.LibraryId==id).ExecuteDeleteAsync();
            }
            await Restore(activeV2);
            var recovered=await State();
            await Assert.That(recovered.PublicationId==pub2&&recovered.Revoked&&!recovered.Active).IsTrue();
            await Api(owner,lifecycle+"/preview",new{publicationId=pub2,expectedRevision=2,expectedEpoch=recovered.Epoch,action="activate"},409);
            await Assert.That((await Archives()).SequenceEqual(archives2)).IsTrue();
            await Assert.That(File.ReadAllBytes(factory.ResolvePath("root/Good/movie.mp4")).SequenceEqual(video)).IsTrue();
            await using var restarted=await factory.RestartFixtureAsync();
            restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var restartedOwner=restarted.CreateClient();using var restartedGuest=restarted.CreateClient();
            await Login(restartedOwner,"restoreOwner",pass);
            var afterRestart=(await Api(restartedOwner,lifecycle)).GetProperty("state");
            await Assert.That(afterRestart.GetProperty("publicationId").GetString()).IsEqualTo(pub2);
            await Assert.That(afterRestart.GetProperty("epoch").GetInt64()).IsEqualTo(recovered.Epoch);
            await Assert.That(afterRestart.GetProperty("active").GetBoolean()).IsFalse();
            await Assert.That(afterRestart.GetProperty("revoked").GetBoolean()).IsTrue();
            await Api(restartedGuest,list,code:404);
            await Assert.That((await Api(restartedGuest,"media/items?library_id="+ordinary)).GetProperty("total").GetInt32()).IsEqualTo(1);
            await Api(restartedOwner,lifecycle+"/preview",new{publicationId=pub2,expectedRevision=2,expectedEpoch=recovered.Epoch,action="activate"},409);
            // The new host has fresh playback/approval stores; source bytes and
            // immutable database archives survive the previous host shutdown.
            await using(var scope=restarted.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var rows=await db.MediaContentPublicationHistories.AsNoTracking().Where(h=>h.LibraryId==id)
                    .OrderBy(h=>h.Revision).Select(h=>h.ArchiveJson).ToArrayAsync();
                await Assert.That(rows.SequenceEqual(archives2)).IsTrue();
            }
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }


    private sealed class AdditionalScrapeTestFixture : IAdditionalRootScrapeFixture
    {
        public string Name=>"synthetic";
        public string? ConfigurationRevision { get; set; }=Guid.NewGuid().ToString("N");
        public int Searches;
        public int DetailCalls;
        public int ImageCalls;
        public string Mode="ordinary";
        public string? LastQuery;
        public Task<bool> IsConfiguredAsync(CancellationToken ct=default)=>Task.FromResult(ConfigurationRevision!=null);
        public Task<List<MetadataSearchResult>> SearchAsync(string title,int? year,MediaLibraryType type,string language,CancellationToken ct=default)
        {
            Interlocked.Increment(ref Searches);LastQuery=title;
            if(title!="Synthetic Query"||year!=2020||type!=MediaLibraryType.Movie||language!="zh-CN")
                throw new InvalidOperationException("unexpected provider input");
            if(Mode=="exception")throw new IOException("synthetic provider failed");
            if(Mode=="timeout")return Slow(ct);
            if(Mode=="change")ConfigurationRevision=Guid.NewGuid().ToString("N");
            var result=new List<MetadataSearchResult>{new(){Id="fixture-1",Title="Synthetic reviewed title",Overview="Synthetic reviewed overview",
                PosterPath="https://never-consumed.invalid/poster.png",Rating=9}};
            if(Mode=="markup")result[0].Title="<script>bad</script>";
            if(Mode=="tooLong")result[0].Overview=new string('x',2001);
            if(Mode=="duplicate")result.Add(new(){Id="FIXTURE-1",Title="Another result"});
            if(Mode=="overLimit")for(var n=0;n<8;n++)result.Add(new(){Id="extra-"+n,Title="Extra result"});
            if(Mode=="second")result[0]=new(){Id="fixture-2",Title="Second provider title",Overview="Second provider overview"};
            if(Mode=="third")result[0]=new(){Id="fixture-3",Title="Third provider title",Overview="Third provider overview"};
            return Task.FromResult(result);
        }
        static async Task<List<MetadataSearchResult>> Slow(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(30),ct);
            return [];
        }
        public Task<MediaMetadata?> GetAsync(string providerId,MediaLibraryType type,string language,CancellationToken ct=default)
        {Interlocked.Increment(ref DetailCalls);throw new InvalidOperationException("details not allowed");}
        public Task<byte[]?> GetImageAsync(string imagePath,CancellationToken ct=default)
        {Interlocked.Increment(ref ImageCalls);throw new InvalidOperationException("artwork not allowed");}
    }

    [Test]
    public async Task Root_Operations_Default_Closed_Owner_Only_And_Malformed_History()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:false);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();await factory.WriteFileAsync("primary/Primary/movie.mp4",SpriteFixture());
        await factory.WriteFileAsync("extra/Additional/movie.mp4",SpriteFixture());
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("opsOwner",pass);await factory.SeedUserAsync("opsOther",pass);
        await Login(owner,"opsOwner",pass);await Login(other,"opsOther",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);var roots="media/manage/library/libraries/"+id+"/roots";
        string Request()=>Guid.NewGuid().ToString("N");
        var stage=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,roots+"/confirm",new{previewId=stage.GetProperty("previewId").GetString(),requestId=Request()});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,roots+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,roots+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Request()});
        var endpoint=roots+"/"+draft+"/operations";
        var report=await Api(owner,endpoint);
        await Assert.That(report.GetProperty("access").GetString()).IsEqualTo("owner");
        await Assert.That(report.GetProperty("readOnly").GetBoolean()&&!report.GetProperty("formalWriteGrant").GetBoolean()).IsTrue();
        await Assert.That(report.GetProperty("gates").EnumerateObject().Count()).IsEqualTo(8);
        await Assert.That(report.GetProperty("gates").EnumerateObject().All(p=>p.Value.GetString()=="closed")).IsTrue();
        await Assert.That(report.GetProperty("history").GetArrayLength()).IsEqualTo(0);
        await Assert.That(report.GetProperty("invalidHistory").GetBoolean()).IsFalse();
        var denied=await Api(other,endpoint);
        await Assert.That(denied.GetProperty("access").GetString()).IsEqualTo("restricted");
        await Assert.That(denied.GetProperty("history").GetArrayLength()).IsEqualTo(0);
        using(var response=await guest.GetAsync("/api/"+endpoint))
            await Assert.That(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var actor=await db.Users.Where(u=>u.Username=="opsOwner").Select(u=>u.Id).SingleAsync();
            db.Add(new MediaDecision {UserId=actor,RequestId=$"openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:{id}:{draft}:{Request()}",
                Input="sensitive-test-marker"+new string('X',9000),Result="{}"});
            await db.SaveChangesAsync();
        }
        report=await Api(owner,endpoint);
        await Assert.That(report.GetProperty("invalidHistory").GetBoolean()).IsTrue();
        await Assert.That(report.GetProperty("history").GetArrayLength()).IsEqualTo(0);
        await Assert.That(report.GetRawText().Contains("sensitive-test-marker")).IsFalse();
        denied=await Api(other,endpoint);
        await Assert.That(denied.GetProperty("invalidHistory").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Experimental_Additional_Root_Landing_Observed_File_Independent_Index_And_Stable_Ids()
    {
        var staging=Directory.CreateTempSubdirectory("ol-landing-fixture-");var stagePath=Path.Combine(staging.FullName,"staged.mp4");
        var bytes=SpriteFixture();var bad=bytes.ToArray();bad[0]^=1;
        await File.WriteAllBytesAsync(stagePath,bytes);
        var fixture=new AdditionalRootIntakeFixture(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),staging.FullName,
            "staged.mp4",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        var probe=new NativeBoundaryRollbackProbe();
        const string prefix="openlist.media.internal.additional-root.synthetic-intake.observed-landing-reconciliation.v1:";
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootIntakeRuntime(true,fixture));
                s.AddSingleton(new AdditionalRootLandingRuntime(true));s.AddDbContext<OpenListDbContext>(o=>o.AddInterceptors(probe));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var other=factory.CreateClient();using var second=factory.CreateClient();using var guest=factory.CreateClient();
            await factory.SeedStorageAsync();await factory.WriteFileAsync("primary/Primary/movie.mp4",bytes);
            await factory.WriteFileAsync("extra/Original/movie.mp4",bytes);
            var target=factory.ResolvePath("extra/Imported.mp4");var oldPath=factory.ResolvePath("extra/Original/movie.mp4");
            var password=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("landingOwner",password);await factory.SeedUserAsync("landingOther",password);
            await Login(owner,"landingOwner",password);await Login(other,"landingOther",password);await Task.Delay(1100);await Login(second,"landingOwner",password);
            var id=await CreateAndScan(owner,"/test/primary",true);var roots="media/manage/library/libraries/"+id+"/roots";
            string Request()=>Guid.NewGuid().ToString("N");
            var start=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
            var drafts=await Api(owner,roots+"/confirm",new{previewId=start.GetProperty("previewId").GetString(),requestId=Request()});
            var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
            var reserve=await Api(owner,roots+"/"+draft+"/reservation/preview",new{action="reserve"});
            await Api(owner,roots+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Request()});
            var pilot=roots+"/"+draft+"/pilot";var intake=roots+"/"+draft+"/intake";var landing=intake+"/landing";
            async Task<string> Index(HttpClient? client=null)
            {
                var c=client??owner;var p=await Api(c,pilot+"/preview",new{syncCanonical=false});
                return (await Api(c,pilot+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Request()})).GetProperty("generation").GetString()!;
            }
            var generation=await Index();await Api(owner,pilot+"/canonical",new{generation});
            long actor,oldFile,oldItem;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();actor=await db.Users.Where(u=>u.Username=="landingOwner").Select(u=>u.Id).SingleAsync();
                var file=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.SourceRootDraftId==draft);oldFile=file.Id;oldItem=file.ItemId;
                db.UserMediaStates.Add(new UserMediaState{UserId=actor,ItemId=oldItem,Favorite=true,ProgressSeconds=7,UpdatedAt=DateTimeOffset.UtcNow});
                db.UserMediaFileStates.Add(new UserMediaFileState{UserId=actor,ItemId=oldItem,FileId=oldFile,PositionSeconds=7,UpdatedAt=DateTimeOffset.UtcNow});
                await db.SaveChangesAsync();
            }
            var originalReview=await Api(owner,intake+"/preview",new{generation,candidateId=fixture.CandidateId,targetName="Imported.mp4"});
            var reviewRequest=Request();
            await Api(owner,intake+"/confirm",new{previewId=originalReview.GetProperty("previewId").GetString(),requestId=reviewRequest});
            async Task<JsonElement> Preview(int code=200,HttpClient? client=null)=>
                await Api(client??owner,landing+"/preview",new{reviewRequestId=reviewRequest},code);
            async Task<JsonElement> Confirm(JsonElement plan,string request,int code=200,HttpClient? client=null)=>
                await Api(client??owner,landing+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=request},code);
            async Task<JsonElement> Status(string request,int code=200,HttpClient? client=null)=>await Api(client??owner,landing+"/"+request,null,code);
            async Task Stream(HttpClient who,string gen,int ordinal,HttpStatusCode code)
            {
                using var response=await who.GetAsync("/api/"+pilot+"/"+gen+"/files/"+ordinal+"/stream");
                await Assert.That(response.StatusCode).IsEqualTo(code);
                if(code==HttpStatusCode.OK)await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
            }
            async Task<MemoryStream> Backup()
            {
                var ms=new MemoryStream();await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate()).ExportAsync(ms,null);
                ms.Position=0;return ms;
            }
            async Task Restore(MemoryStream backup)
            {
                backup.Position=0;await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var result=await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate()).RestoreAsync(backup,null,null);
                await Assert.That(result.Warnings.Any(w=>w.Contains("Additional-root read-only indexes require a new explicit reindex",StringComparison.Ordinal))).IsTrue();
            }
            async Task<(string Grant,int Files,int Items,int Landing,int Downloads,int Episodes,int Rss,int Tasks)> State()
            {
                await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var grant=await db.MediaRootPilots.AsNoTracking().SingleAsync(p=>p.DraftId==draft);
                return (JsonSerializer.Serialize(grant),await db.MediaFiles.IgnoreQueryFilters().CountAsync(f=>f.SourceRootDraftId==draft),
                    await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.SourceRootDraftId==draft),await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.StartsWith(prefix)),
                    await db.MediaDownloads.CountAsync(),await db.Set<EpisodeDownload>().CountAsync(),await db.MediaRssCandidates.CountAsync(),await db.BackgroundTasks.CountAsync());
            }
            async Task CheckPersonalAndCatalog(long newFile,long newItem,string current)
            {
                await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var old=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==oldFile);
                var added=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==newFile);
                await Assert.That(old.ItemId==oldItem&&old.SourceRootGeneration==current&&old.Path=="/test/extra/Original/movie.mp4").IsTrue();
                await Assert.That(added.ItemId==newItem&&added.SourceRootGeneration==current&&added.Path=="/test/extra/Imported.mp4"&&!added.ScrapeEnabled).IsTrue();
                await Assert.That((await db.UserMediaStates.SingleAsync(s=>s.UserId==actor&&s.ItemId==oldItem)).Favorite).IsTrue();
                await Assert.That((await db.UserMediaFileStates.SingleAsync(s=>s.UserId==actor&&s.FileId==oldFile)).PositionSeconds).IsEqualTo(7L);
                await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.FileId==newFile)).IsFalse();
            }
            using var oldBackup=await Backup();
            await Stream(owner,generation,1,HttpStatusCode.OK);
            await Preview(409);await Preview(409,other);
            await Api(owner,landing+"/preview",new{reviewRequestId=Request()},409);
            await factory.WriteFileAsync("extra/Imported.mp4",bad);var stamp=File.GetLastWriteTimeUtc(target);
            await Preview(409);
            // Only the fixture simulates external placement. The service does not write files.
            await File.WriteAllBytesAsync(target,bytes);File.SetLastWriteTimeUtc(target,stamp);
            await factory.WriteFileAsync("extra/Original/unreviewed.srt",[1,2,3]);
            await Preview(409);File.Delete(factory.ResolvePath("extra/Original/unreviewed.srt"));
            using(var denied=await guest.PostAsJsonAsync("/api/"+landing+"/preview",new{reviewRequestId=reviewRequest}))
                await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
            using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+landing+"/preview"))
            {
                cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(new{reviewRequestId=reviewRequest});
                using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
            await factory.SeedMetaAsync(new Meta{Path="/test/extra",Password="synthetic-only",PSub=true});
            await Preview(409);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.Metas.Where(m=>m.Path=="/test/extra").ExecuteDeleteAsync();
            }
            factory.InvalidateSignCache();
            await Api(owner,landing+"/preview",new{reviewRequestId=reviewRequest,path="/test/extra/Imported.mp4"},400);
            var p=await Preview();await Assert.That(p.GetProperty("targetObserved").GetBoolean()).IsTrue();
            await Confirm(p,Request(),409,other);await Confirm(p,Request(),409,second);
            await File.WriteAllBytesAsync(target,bad);File.SetLastWriteTimeUtc(target,stamp);
            await Confirm(p,Request(),409);await Preview(409);
            await File.WriteAllBytesAsync(target,bytes);File.SetLastWriteTimeUtc(target,stamp);p=await Preview();

            // Corrupting the exact original reviewed receipt never allows a
            // confirmation even for an otherwise matching observed file.
            string raw;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var row=await db.Set<MediaDecision>().SingleAsync(r=>r.RequestId.StartsWith("openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:"));
                raw=row.Result;row.Result="{}";await db.SaveChangesAsync();
            }
            await Confirm(p,Request(),409);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.Set<MediaDecision>().Where(r=>r.RequestId.StartsWith("openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:"))
                    .ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,raw));
            }
            var baseline=await State();var request=Request();
            probe.Arm(prefix);await Confirm(p,request,409);await Assert.That(probe.Faults).IsEqualTo(1);
            await Assert.That(await State()).IsEqualTo(baseline);
            await Stream(owner,generation,1,HttpStatusCode.OK);
            var result=await Confirm(p,request);var receipt=result.GetProperty("receipt");var retired=receipt.GetProperty("retiredGeneration").GetString()!;
            var ops=await Api(owner,roots+"/"+draft+"/operations");
            await Assert.That(ops.GetProperty("gates").GetProperty("landing").GetString()).IsEqualTo("test_only");
            await Assert.That(ops.GetProperty("gates").GetProperty("download").GetString()).IsEqualTo("closed");
            await Assert.That(ops.GetProperty("history").GetArrayLength()).IsEqualTo(2);
            await Assert.That(ops.GetProperty("history").EnumerateArray().All(r=>r.GetProperty("historicalOnly").GetBoolean())).IsTrue();
            await Assert.That(ops.GetRawText().Contains("Imported.mp4")||ops.GetRawText().Contains(request)).IsFalse();
            var hiddenOps=await Api(other,roots+"/"+draft+"/operations");
            await Assert.That(hiddenOps.GetProperty("access").GetString()).IsEqualTo("restricted");
            await Assert.That(hiddenOps.GetProperty("history").GetArrayLength()).IsEqualTo(0);
            await Assert.That(retired!=generation&&receipt.GetProperty("state").GetString()=="observed_requires_reindex").IsTrue();
            foreach(var field in new[]{"writeGrant","transferQueued","catalogCreated","playbackGrant"})await Assert.That(receipt.GetProperty(field).GetBoolean()).IsFalse();
            await Assert.That(receipt.GetProperty("targetObserved").GetBoolean()&&receipt.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            var after=await State();await Assert.That((after.Files,after.Items,after.Landing,after.Downloads,after.Episodes,after.Rss,after.Tasks))
                .IsEqualTo((baseline.Files,baseline.Items,baseline.Landing+1,baseline.Downloads,baseline.Episodes,baseline.Rss,baseline.Tasks));
            await Assert.That(File.ReadAllBytes(target).SequenceEqual(bytes)&&File.ReadAllBytes(stagePath).SequenceEqual(bytes)&&File.ReadAllBytes(oldPath).SequenceEqual(bytes)).IsTrue();
            await Stream(owner,generation,1,HttpStatusCode.NotFound);
            await Stream(owner,retired,1,HttpStatusCode.NotFound);
            await Assert.That((await Status(request)).GetProperty("state").GetString()).IsEqualTo("requires_fresh_index");
            await Status(request,409,other);
            await Assert.That((await Confirm(p,request,client:second)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Confirm(p,Request(),409);await Preview(409);
            var next=await Index();await Assert.That(next!=generation&&next!=retired).IsTrue();
            await Assert.That((await Status(request)).GetProperty("state").GetString()).IsEqualTo("requires_canonical");
            await Api(owner,pilot+"/canonical",new{generation=next});
            var checkedStatus=await Status(request);
            await Assert.That(checkedStatus.GetProperty("state").GetString()).IsEqualTo("verified_indexed");
            await Assert.That(checkedStatus.GetProperty("verifiedIndexed").GetBoolean()).IsTrue();
            var newFile=checkedStatus.GetProperty("fileId").GetInt64();var newItem=checkedStatus.GetProperty("itemId").GetInt64();
            await Assert.That(newFile!=oldFile&&newItem!=oldItem).IsTrue();
            await CheckPersonalAndCatalog(newFile,newItem,next);
            var final=await State();await Assert.That((final.Files,final.Items,final.Downloads,final.Episodes,final.Rss,final.Tasks))
                .IsEqualTo((baseline.Files+1,baseline.Items+1,baseline.Downloads,baseline.Episodes,baseline.Rss,baseline.Tasks));
            int ordinal;await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                ordinal=await db.MediaRootPilotFiles.Where(f=>f.DraftId==draft&&f.RelativePath=="Imported.mp4").Select(f=>f.Ordinal).SingleAsync();
                var guard=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.TaskRecovery.IOfflineMediaTargetGuard>();
                await Assert.ThrowsAsync<OpenList.Infrastructure.TaskRecovery.OfflineMediaTargetConflictException>(async()=>
                {using var denied=await guard.CaptureAsync(id,"/test/extra",default);});
            }
            await Stream(owner,next,ordinal,HttpStatusCode.OK);await Stream(other,next,ordinal,HttpStatusCode.NotFound);
            await Stream(owner,generation,1,HttpStatusCode.NotFound);
            using var newBackup=await Backup();await Restore(newBackup);
            await Stream(owner,next,ordinal,HttpStatusCode.NotFound);
            await Assert.That((await Status(request)).GetProperty("state").GetString()).IsEqualTo("requires_fresh_index");
            var afterRestore=await Index();await Api(owner,pilot+"/canonical",new{generation=afterRestore});
            var restored=await Status(request);await Assert.That(restored.GetProperty("verifiedIndexed").GetBoolean()).IsTrue();
            await Assert.That(restored.GetProperty("fileId").GetInt64()).IsEqualTo(newFile);
            await CheckPersonalAndCatalog(newFile,newItem,afterRestore);

            // Current visibility is not proof of the historic received bytes.
            // A later byte change with the same length/mtime invalidates the verification.
            await File.WriteAllBytesAsync(target,bad);File.SetLastWriteTimeUtc(target,stamp);
            await Assert.That((await Status(request)).GetProperty("verifiedIndexed").GetBoolean()).IsFalse();
            await File.WriteAllBytesAsync(target,bytes);File.SetLastWriteTimeUtc(target,stamp);
            await Restore(oldBackup);
            await Stream(owner,generation,1,HttpStatusCode.NotFound);
            await Stream(owner,next,ordinal,HttpStatusCode.NotFound);
            await Status(request,409);
            await Preview(409); // old backup cannot reissue the old generation or confirm the observed target
            await Assert.That(File.ReadAllBytes(target).SequenceEqual(bytes)&&File.ReadAllBytes(stagePath).SequenceEqual(bytes)).IsTrue();
            // A later backup may retain the review evidence, but restoring it
            // after a real host restart never revives either historic grant.
            await using var restarted=await factory.RestartFixtureAsync();restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var reopened=restarted.CreateClient();await Login(reopened,"landingOwner",password);
            newBackup.Position=0;
            await using(var scope=restarted.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                    .RestoreAsync(newBackup,null,null);
            }
            await Assert.That((await Confirm(p,request,client:reopened)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Assert.That((await Status(request,client:reopened)).GetProperty("state").GetString()).IsEqualTo("requires_fresh_index");
            await Stream(reopened,generation,1,HttpStatusCode.NotFound);await Stream(reopened,next,ordinal,HttpStatusCode.NotFound);
        }
        finally{File.Delete(stagePath);staging.Delete();}
    }

    [Test]
    public async Task Additional_Root_Landing_Default_And_Missing_Intake_Fixture_Deny()
    {
        const string endpoint="/api/media/manage/library/libraries/1/roots/1/intake/landing";
        var fixture=new AdditionalRootIntakeFixture(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),"never-resolved","fixture.mp4",new string('A',64));
        async Task Check(string name,bool landing)
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new AdditionalRootIntakeRuntime(true,landing?null:fixture));
                s.AddSingleton(new AdditionalRootLandingRuntime(landing));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync(name,pass);await Login(owner,name,pass);
            using(var preview=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(preview.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var confirm=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var history=await owner.GetAsync(endpoint+"/"+Guid.NewGuid().ToString("N")))await Assert.That(history.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Check("landingDefaultGate",false);await Check("landingMissingFixture",true);
    }

    [Test]
    public async Task Experimental_Additional_Root_Intake_Staged_File_Review_Only()
    {
        var stagedDirectory=Directory.CreateTempSubdirectory("ol-intake-fixture-");
        var stagePath=Path.Combine(stagedDirectory.FullName,"staged.mp4");
        var bytes=SpriteFixture();
        await File.WriteAllBytesAsync(stagePath,bytes);
        var sha=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var fixture=new AdditionalRootIntakeFixture(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),
            stagedDirectory.FullName,"staged.mp4",sha);
        var probe=new NativeBoundaryRollbackProbe();
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootIntakeRuntime(true,fixture));
                s.AddDbContext<OpenListDbContext>(o=>o.AddInterceptors(probe));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var other=factory.CreateClient();using var second=factory.CreateClient();using var guest=factory.CreateClient();
            await factory.SeedStorageAsync();
            await factory.WriteFileAsync("primary/Primary/movie.mp4",bytes);
            await factory.WriteFileAsync("extra/Additional/movie.mp4",bytes);
            var existingPath=factory.ResolvePath("extra/Additional/movie.mp4");
            var target=factory.ResolvePath("extra/Import.mp4");
            var password=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("intakeOwner",password);await factory.SeedUserAsync("intakeOther",password);
            await Login(owner,"intakeOwner",password);await Login(other,"intakeOther",password);await Task.Delay(1100);await Login(second,"intakeOwner",password);
            var id=await CreateAndScan(owner,"/test/primary",true);var roots="media/manage/library/libraries/"+id+"/roots";
            var start=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
            var drafts=await Api(owner,roots+"/confirm",new{previewId=start.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
            var reserve=await Api(owner,roots+"/"+draft+"/reservation/preview",new{action="reserve"});
            await Api(owner,roots+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var pilot=roots+"/"+draft+"/pilot";
            async Task<string> Index(bool canonical)
            {
                var p=await Api(owner,pilot+"/preview",new{syncCanonical=canonical});
                return (await Api(owner,pilot+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")})).GetProperty("generation").GetString()!;
            }
            var generation=await Index(false);await Api(owner,pilot+"/canonical",new{generation});
            var endpoint=roots+"/"+draft+"/intake";
            string Request()=>Guid.NewGuid().ToString("N");
            object Command(string? gen=null,string? candidate=null,string name="Import.mp4")=>new{
                generation=gen??generation,candidateId=candidate??fixture.CandidateId,targetName=name};
            async Task<JsonElement> Preview(int code=200,HttpClient? client=null,string name="Import.mp4")=>
                await Api(client??owner,endpoint+"/preview",Command(name:name),code);
            async Task<JsonElement> Confirm(JsonElement plan,string request,int code=200,HttpClient? client=null)=>
                await Api(client??owner,endpoint+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=request},code);

            async Task<(string Catalog,int Downloads,int Episodes,int Rss,int Tasks,int Receipts)> State()
            {
                await using var scope=factory.Services.CreateAsyncScope();
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i=>i.Id).Select(i=>new{i.Id,i.Revision,i.DirectoryPath,i.Status,i.Title}).ToArrayAsync();
                var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().OrderBy(f=>f.Id).Select(f=>new{f.Id,f.ItemId,f.Revision,f.Path,f.Size,f.Availability}).ToArrayAsync();
                var grant=await db.MediaRootPilots.AsNoTracking().SingleAsync(g=>g.DraftId==draft);
                var rows=await db.MediaRootPilotFiles.AsNoTracking().OrderBy(f=>f.Ordinal).Where(f=>f.DraftId==draft).ToArrayAsync();
                return (JsonSerializer.Serialize(new{items,files,grant,rows}),await db.MediaDownloads.CountAsync(),await db.Set<EpisodeDownload>().CountAsync(),
                    await db.MediaRssCandidates.CountAsync(),await db.BackgroundTasks.CountAsync(),await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.StartsWith("openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:")));
            }
            var baseline=await State();
            await Preview(409,other);
            await Api(owner,endpoint+"/preview",Command(candidate:Request()),409);
            foreach(var name in new[]{"../Import.mp4","folder/Import.mp4","CON.mp4","file.mp4:stream","file.mp4.","file.exe",".hidden.mp4"})
                await Api(owner,endpoint+"/preview",Command(name:name),400);
            await Api(owner,endpoint+"/preview",Command(name:"Import.mkv"),409);
            await Api(owner,endpoint+"/preview",new{generation,candidateId=fixture.CandidateId,targetName="Import.mp4",url="https://invalid.example"},400);
            using(var denied=await guest.PostAsJsonAsync("/api/"+endpoint+"/preview",Command()))
                await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
            using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+endpoint+"/preview"))
            {
                cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(Command());
                using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
            var plan=await Preview();
            await Assert.That(plan.GetProperty("contentSha256").GetString()).IsEqualTo(sha);
            await Assert.That(plan.GetProperty("size").GetInt64()).IsEqualTo((long)bytes.Length);
            await Assert.That(plan.GetRawText().Contains(stagedDirectory.FullName.Replace("\\","\\\\"),StringComparison.Ordinal)).IsFalse();
            await Confirm(plan,Request(),409,second);await Confirm(plan,Request(),409,other);

            // Same size and mtime are not sufficient to reopen a changed staged artifact.
            var stamp=File.GetLastWriteTimeUtc(stagePath);var modified=bytes.ToArray();modified[0]^=1;
            await File.WriteAllBytesAsync(stagePath,modified);File.SetLastWriteTimeUtc(stagePath,stamp);
            await Confirm(plan,Request(),409);await Preview(409);
            await File.WriteAllBytesAsync(stagePath,bytes);File.SetLastWriteTimeUtc(stagePath,stamp);
            using(var large=File.Open(stagePath,FileMode.Open,FileAccess.Write,FileShare.None))large.SetLength(16L*1024*1024+1);
            await Preview(409);
            await File.WriteAllBytesAsync(stagePath,bytes);File.SetLastWriteTimeUtc(stagePath,stamp);
            var existingStamp=File.GetLastWriteTimeUtc(existingPath);
            plan=await Preview();
            await File.WriteAllBytesAsync(existingPath,modified);File.SetLastWriteTimeUtc(existingPath,existingStamp);
            await Confirm(plan,Request(),409);
            await File.WriteAllBytesAsync(existingPath,bytes);File.SetLastWriteTimeUtc(existingPath,existingStamp);

            plan=await Preview();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.SourceRootDraftId==draft)
                    .ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Revision,f=>f.Revision+1));
            }
            await Confirm(plan,Request(),409);
            plan=await Preview();await factory.WriteFileAsync("extra/import.MP4",bytes);
            await Confirm(plan,Request(),409);await Preview(409);
            File.Delete(factory.ResolvePath("extra/import.MP4"));
            plan=await Preview();var oldGeneration=generation;generation=await Index(true);
            await Confirm(plan,Request(),409);await Api(owner,endpoint+"/preview",Command(gen:oldGeneration),409);
            plan=await Preview();
            await factory.SeedMetaAsync(new Meta{Path="/test/extra",Hide=".*",HideSub=true});
            await Confirm(plan,Request(),409);await Preview(409);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.Metas.Where(m=>m.Path=="/test/extra").ExecuteDeleteAsync();
            }
            factory.InvalidateSignCache();
            plan=await Preview();
            long actor;await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="intakeOwner").Select(u=>u.Id).SingleAsync();
            }
            var grade="media/manage/content-grade/libraries/"+id;
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="private",review="approved"});
            var pub=await Freeze(factory,owner,id,1,actor);
            await Confirm(plan,Request(),409);await Preview(409);
            async Task Transition(string action,long epoch)
            {
                var p=await Api(owner,grade+"/publication/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action});
                await Api(owner,grade+"/publication/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Request()});
            }
            await Transition("disable",1);await Preview(409);
            await Transition("revoke",2);
            baseline=await State();
            plan=await Preview();var request=Request();
            probe.Arm("openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:");
            await Confirm(plan,request,409);await Assert.That(probe.Faults).IsEqualTo(1);
            await Assert.That(await State()).IsEqualTo(baseline);
            var result=await Confirm(plan,request);
            var receipt=result.GetProperty("receipt");
            await Assert.That(receipt.GetProperty("state").GetString()).IsEqualTo("reviewed_not_imported");
            foreach(var field in new[]{"writeGrant","transferQueued","catalogCreated","playbackGrant"})
                await Assert.That(receipt.GetProperty(field).GetBoolean()).IsFalse();
            foreach(var field in new[]{"historicalOnly","admissionOnly","stagedFileUnchanged"})
                await Assert.That(receipt.GetProperty(field).GetBoolean()).IsTrue();
            await Assert.That(result.GetProperty("replayed").GetBoolean()).IsFalse();
            var after=await State();
            await Assert.That(after).IsEqualTo((baseline.Catalog,baseline.Downloads,baseline.Episodes,baseline.Rss,baseline.Tasks,baseline.Receipts+1));
            await Assert.That(File.Exists(target)).IsFalse();
            await Assert.That(File.ReadAllBytes(stagePath).SequenceEqual(bytes)).IsTrue();
            await Assert.That(File.ReadAllBytes(existingPath).SequenceEqual(bytes)).IsTrue();
            await Assert.That((await Confirm(plan,request)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Confirm(plan,request,409,other);
            var duplicate=await Preview(name:"Another.mp4");await Confirm(duplicate,Request(),409);
            await Confirm(plan,Request(),409);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var guard=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.TaskRecovery.IOfflineMediaTargetGuard>();
                await Assert.ThrowsAsync<OpenList.Infrastructure.TaskRecovery.OfflineMediaTargetConflictException>(async()=>
                {using var denied=await guard.CaptureAsync(id,"/test/extra",default);});
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var row=await db.Set<MediaDecision>().AsNoTracking().SingleAsync(r=>r.RequestId.StartsWith("openlist.media.internal.additional-root.synthetic-intake.admission-review.audit.v1:"));
                await Assert.That(row.Input.Contains(stagedDirectory.FullName.Replace("\\","\\\\"),StringComparison.Ordinal)).IsFalse();
                await Assert.That(row.Result.Contains(stagedDirectory.FullName.Replace("\\","\\\\"),StringComparison.Ordinal)).IsFalse();
            }
            await using var restarted=await factory.RestartFixtureAsync();restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var reopened=restarted.CreateClient();await Login(reopened,"intakeOwner",password);
            await Assert.That((await Confirm(plan,request,client:reopened)).GetProperty("replayed").GetBoolean()).IsTrue();
            await Assert.That(File.Exists(target)).IsFalse();
        }
        finally
        {
            File.Delete(stagePath);stagedDirectory.Delete();
        }
    }

    [Test]
    public async Task Additional_Root_Intake_Default_And_Missing_Fixture_Deny()
    {
        const string endpoint="/api/media/manage/library/libraries/1/roots/1/intake";
        var fixture=new AdditionalRootIntakeFixture(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),"never-resolved","fixture.mp4",new string('A',64));
        async Task Check(string name,bool force)
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new AdditionalRootIntakeRuntime(force,force?null:fixture)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync(name,pass);await Login(owner,name,pass);
            using(var preview=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(preview.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var confirm=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Check("intakeDefaultGate",false);await Check("intakeMissingFixture",true);
    }

    [Test]
    public async Task Experimental_Additional_Root_Scrape_Explicit_Candidate_Review_Only()
    {
        var fixture=new AdditionalScrapeTestFixture();var probe=new NativeBoundaryRollbackProbe();
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootMetadataRuntime(true));
            s.AddSingleton(new AdditionalRootScrapeRuntime(true,fixture));s.AddDbContext<OpenListDbContext>(o=>o.AddInterceptors(probe));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var second=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();var source=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",source);await factory.WriteFileAsync("extra/Additional/movie.mp4",source);
        var path=factory.ResolvePath("extra/Additional/movie.mp4");var stamp=File.GetLastWriteTimeUtc(path);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("scrapeOwner",pass);await factory.SeedUserAsync("scrapeOther",pass);
        await Login(owner,"scrapeOwner",pass);await Login(other,"scrapeOther",pass);await Task.Delay(1100);await Login(second,"scrapeOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);var roots="media/manage/library/libraries/"+id+"/roots";
        var stage=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,roots+"/confirm",new{previewId=stage.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,roots+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,roots+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=roots+"/"+draft+"/pilot";
        async Task<string> Index(bool canonical)
        {
            var p=await Api(owner,pilot+"/preview",new{syncCanonical=canonical});
            return (await Api(owner,pilot+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")})).GetProperty("generation").GetString()!;
        }
        var generation=await Index(false);await Api(owner,pilot+"/canonical",new{generation});
        long actor,item,file,primary,rev;string originalTitle;string? originalOverview;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="scrapeOwner").Select(u=>u.Id).SingleAsync();
            var extra=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==draft);
            item=extra.Id;rev=extra.Revision;originalTitle=extra.Title;originalOverview=extra.Overview;
            file=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==item).Select(f=>f.Id).SingleAsync();
            primary=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==null).Select(i=>i.Id).SingleAsync();
        }
        var endpoint=roots+"/"+draft+"/canonical/items/"+item+"/scrape";
        object Query(string gen,long expected,string query="Synthetic Query",string provider="synthetic")=>
            new{generation=gen,expectedRevision=expected,provider,query,year=2020,language="zh-CN"};
        async Task<JsonElement> Preview(int code=200,HttpClient? client=null)=>await Api(client??owner,endpoint+"/preview",Query(generation,rev),code);
        async Task<JsonElement> Confirm(JsonElement plan,string request,bool title=true,bool overview=true,int code=200,HttpClient? client=null,string? token=null)=>
            await Api(client??owner,endpoint+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=request,
                candidateToken=token??plan.GetProperty("candidates")[0].GetProperty("candidateToken").GetString(),applyTitle=title,applyOverview=overview},code);
        string Request()=>Guid.NewGuid().ToString("N");
        await Preview(409,other);await Api(owner,endpoint+"/preview",Query(generation,rev+1),409);
        await Api(owner,endpoint+"/preview",Query(generation,rev,"/test/extra/movie.mp4"),400);
        await Api(owner,endpoint+"/preview",Query(generation,rev,provider:"tmdb"),400);
        await Api(owner,endpoint+"/preview",new{generation,expectedRevision=rev,provider="synthetic",query="Synthetic Query",year=2020,language="zh-CN",path="/test/extra"},400);
        await Api(owner,roots+"/"+draft+"/canonical/items/"+primary+"/scrape/preview",Query(generation,rev),409);
        using(var denied=await guest.PostAsJsonAsync("/api/"+endpoint+"/preview",Query(generation,rev)))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+endpoint+"/preview"))
        {
            cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(Query(generation,rev));
            using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Assert.That(fixture.Searches).IsEqualTo(0);
        async Task Owners(string? json)
        {
            await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==item).ExecuteUpdateAsync(s=>s.SetProperty(i=>i.FieldOwnersJson,json));
        }
        await Owners("{\"title\":\"nfo\"}");
        var nfoPlan=await Preview();
        await Assert.That(!nfoPlan.GetProperty("candidates")[0].GetProperty("canApplyTitle").GetBoolean()).IsTrue();
        await Confirm(nfoPlan,Request(),code:409);
        await Owners("{\"title\":\"nfo\",\"Title\":\"manual\"}");
        var priorCalls=fixture.Searches;await Preview(409);await Assert.That(fixture.Searches).IsEqualTo(priorCalls);
        await Owners(null);
        foreach(var mode in new[]{"markup","tooLong","duplicate","overLimit","exception","timeout","change"})
        {
            fixture.Mode=mode;await Preview(409);
        }
        fixture.Mode="ordinary";
        var plan=await Preview();await Assert.That(plan.GetProperty("syntheticFixtureOnly").GetBoolean()&&
            !plan.GetProperty("writeGrant").GetBoolean()&&!plan.GetRawText().Contains("never-consumed")&&
            !plan.GetRawText().Contains("/test/")&&fixture.LastQuery=="Synthetic Query").IsTrue();
        var firstRequest=Request();var calls=fixture.Searches;
        await Confirm(plan,firstRequest,code:409,client:other);await Confirm(plan,firstRequest,code:409,client:second);
        await Confirm(plan,firstRequest,code:409,token:Request());await Confirm(plan,firstRequest,title:false,overview:false,code:400);
        await Confirm(plan,firstRequest,code:409,token:plan.GetProperty("previewId").GetString());
        await Assert.That(fixture.Searches).IsEqualTo(calls);
        fixture.ConfigurationRevision=Request();await Confirm(plan,firstRequest,code:409);
        plan=await Preview();var modified=source.ToArray();modified[^1]^=1;
        await Task.Delay(30);File.WriteAllBytes(path,modified);File.SetLastWriteTimeUtc(path,stamp);
        await Confirm(plan,firstRequest,code:409);File.WriteAllBytes(path,source);File.SetLastWriteTimeUtc(path,stamp);
        plan=await Preview();calls=fixture.Searches;
        const string prefix="openlist.media.internal.additional-root.scrape-reviewed-metadata.audit.v1:";
        probe.Arm(prefix);await Confirm(plan,firstRequest,code:409);
        await Assert.That(probe.Faults).IsEqualTo(1);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var old=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==item);
            await Assert.That(old.Title==originalTitle&&old.Overview==originalOverview&&old.Revision==rev).IsTrue();
            await Assert.That(await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.StartsWith(prefix))).IsEqualTo(0);
        }
        var receipt=(await Confirm(plan,firstRequest)).GetProperty("receipt");
        await Assert.That(receipt.GetProperty("revision").GetInt64()).IsEqualTo(rev+1);
        await Assert.That(receipt.GetProperty("metadataOnly").GetBoolean()&&receipt.GetProperty("historicalOnly").GetBoolean()&&
            !receipt.GetProperty("writeGrant").GetBoolean()&&receipt.GetProperty("sourceFilesUnchanged").GetBoolean()).IsTrue();
        await Assert.That((await Confirm(plan,firstRequest)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Confirm(plan,firstRequest,title:false,overview:true,code:409);await Confirm(plan,Request(),code:409);
        await Assert.That(fixture.Searches).IsEqualTo(calls);
        await Assert.That(fixture.DetailCalls+fixture.ImageCalls).IsEqualTo(0);
        rev++;
        var listed=await Api(owner,"media/items/query",new{library_id=id,keyword="Synthetic reviewed title"});
        await Assert.That(listed.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==item)).IsTrue();
        var hidden=await Api(other,"media/items/query",new{library_id=id,keyword="Synthetic reviewed title"});
        await Assert.That(hidden.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==item)).IsFalse();
        // Protect the confirmed manual value, leave only the provider-owned
        // overview eligible. A client cannot override the field policy.
        var manual=roots+"/"+draft+"/canonical/items/"+item+"/metadata";
        var m=await Api(owner,manual+"/preview",new{generation,expectedRevision=rev,title="Manual protected title",overview=(string?)null});
        await Api(owner,manual+"/confirm",new{previewId=m.GetProperty("previewId").GetString(),requestId=Request()});rev++;
        fixture.Mode="second";var selective=await Preview();var candidate=selective.GetProperty("candidates")[0];
        await Assert.That(!candidate.GetProperty("canApplyTitle").GetBoolean()&&candidate.GetProperty("canApplyOverview").GetBoolean()).IsTrue();
        await Confirm(selective,Request(),code:409);await Confirm(selective,Request(),title:false,overview:true);rev++;
        // A stale generation and active/disabled publication are not
        // edit authorization, even when the selected text is unchanged.
        fixture.Mode="third";var stale=await Preview();
        var gen2=await Index(true);await Assert.That(gen2!=generation).IsTrue();
        await Confirm(stale,Request(),title:false,overview:true,code:409);generation=gen2;
        var beforePublication=await Preview();var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="private",review="approved"});
        var pub=await Freeze(factory,owner,id,1,actor);
        await Confirm(beforePublication,Request(),title:false,overview:true,code:409);calls=fixture.Searches;await Preview(409);
        var lifecycle=grade+"/publication";
        async Task Transition(string action,long epoch)
        {
            var p=await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action});
            await Api(owner,lifecycle+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Request()});
        }
        await Transition("disable",1);await Preview(409);await Assert.That(fixture.Searches).IsEqualTo(calls);
        await Transition("revoke",2);var revoked=await Preview();
        await Assert.That(revoked.GetProperty("requiresRepublish").GetBoolean()).IsTrue();
        await Confirm(revoked,Request(),title:false,overview:true);rev++;
        await Assert.That((await Api(owner,grade+"/projection")).GetProperty("current").GetBoolean()).IsFalse();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var current=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==item);
            var row=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(f=>f.Id==file);
            var owners=MediaFieldOwners.Parse(current.FieldOwnersJson);
            await Assert.That(current.Title=="Manual protected title"&&current.Overview=="Third provider overview"&&current.Revision==rev&&
                current.SourceRootGeneration==generation&&current.MetadataProvider==null&&current.Status==MediaItemStatus.Ignored&&
                current.CandidateJson==null&&current.PosterPath==null&&current.Provenance==MediaProvenance.Manual&&
                owners["title"]==MediaFieldOwners.Manual&&owners["overview"]=="synthetic").IsTrue();
            await Assert.That(row.Path=="/test/extra/Additional/movie.mp4"&&!row.ScrapeEnabled&&row.SourceRootGeneration==generation).IsTrue();
            await Assert.That(await db.Set<MediaMaintenanceEvidence>().CountAsync(e=>e.ItemId==item&&e.Kind=="scrape_review")).IsEqualTo(4);
            await Assert.That(await db.Set<MediaDecision>().CountAsync(r=>r.UserId==actor&&r.RequestId.StartsWith(prefix))).IsEqualTo(3);
            var publication=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
            var pointer=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
            await Assert.That(pointer.Revoked&&!pointer.Active&&pointer.Epoch==3).IsTrue();
            await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,publication,pointer,default)).IsTrue();
        }
        await Assert.That(fixture.DetailCalls+fixture.ImageCalls).IsEqualTo(0);
        await Assert.That(File.ReadAllBytes(path).SequenceEqual(source)&&File.GetLastWriteTimeUtc(path)==stamp&&
            Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!).Count()==1).IsTrue();
        await using var restarted=await factory.RestartFixtureAsync();restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var reopened=restarted.CreateClient();await Login(reopened,"scrapeOwner",pass);
        await Assert.That((await Confirm(plan,firstRequest,client:reopened)).GetProperty("replayed").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Additional_Root_Scrape_Default_And_Missing_Provider_Deny()
    {
        const string endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/scrape";
        var fixture=new AdditionalScrapeTestFixture();
        async Task Check(string name,bool force)
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new AdditionalRootMetadataRuntime(true));
                s.AddSingleton(new AdditionalRootScrapeRuntime(force,force?null:fixture));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync(name,pass);await Login(owner,name,pass);
            using(var preview=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(preview.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var confirm=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Check("scrapeDefaultGate",false);await Check("scrapeMissingFixture",true);
        await Assert.That(fixture.Searches+fixture.DetailCalls+fixture.ImageCalls).IsEqualTo(0);
    }
    [Test]
    public async Task Experimental_Additional_Root_Manual_Metadata_Uses_Exact_Owner_And_Revoked_Publication()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootMetadataRuntime(true));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var secondSession=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();var source=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",source);
        await factory.WriteFileAsync("extra/Additional/movie.mp4",source);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("metadataOwner",pass);await factory.SeedUserAsync("metadataOther",pass);
        await Login(owner,"metadataOwner",pass);await Login(other,"metadataOther",pass);
        await Task.Delay(1100);await Login(secondSession,"metadataOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);
        var root="media/manage/library/libraries/"+id+"/roots";
        var staged=await Api(owner,root+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,root+"/confirm",new{previewId=staged.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,root+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,root+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draft+"/pilot";
        async Task<string> Index(bool refresh)
        {
            var p=await Api(owner,pilot+"/preview",new{syncCanonical=refresh});
            var result=await Api(owner,pilot+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            return result.GetProperty("generation").GetString()!;
        }
        var gen=await Index(false);await Api(owner,pilot+"/canonical",new{generation=gen});
        long actor,item,file,primary,rev;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="metadataOwner").Select(u=>u.Id).SingleAsync();
            var extra=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==draft).SingleAsync();
            item=extra.Id;rev=extra.Revision;
            file=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==item).Select(f=>f.Id).SingleAsync();
            primary=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==null).Select(i=>i.Id).SingleAsync();
        }
        var endpoint=root+"/"+draft+"/canonical/items/"+item+"/metadata";
        object Command(string generation,long revision,string? title,string? overview)=>new{generation,expectedRevision=revision,title,overview};
        async Task<string> Preview(object command)
            =>(await Api(owner,endpoint+"/preview",command)).GetProperty("previewId").GetString()!;
        async Task<JsonElement> Confirm(string token,string request,int code=200,HttpClient? client=null)
            =>await Api(client??owner,endpoint+"/confirm",new{previewId=token,requestId=request},code);
        var state=await Api(owner,endpoint);
        await Assert.That(state.GetProperty("generation").GetString()).IsEqualTo(gen);
        await Assert.That(state.GetProperty("revision").GetInt64()).IsEqualTo(rev);
        await Api(other,endpoint,code:409);
        await Api(other,endpoint+"/preview",Command(gen,rev,"Forbidden",null),409);
        await Api(owner,root+"/"+draft+"/canonical/items/"+primary+"/metadata",code:409);
        await Api(owner,"media/manage/review/items/"+item+"/correct",new{title="Old ungated mutation"},404);
        await Api(owner,endpoint+"/preview",Command(gen,rev+1,"Stale revision",null),409);
        await Api(owner,endpoint+"/preview",Command(gen,rev,"  ",null),400);
        await Api(owner,endpoint+"/preview",new{generation=gen,expectedRevision=rev,title="Forbidden path",overview=(string?)null,path="/test/primary/movie.mp4"},400);
        using(var denied=await guest.PostAsJsonAsync("/api/"+endpoint+"/preview",Command(gen,rev,"Guest",null)))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+endpoint+"/preview"))
        {
            cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(Command(gen,rev,"Cross origin",null));
            using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        var token=await Preview(Command(gen,rev,"Curated title","First overview"));
        var request=Guid.NewGuid().ToString("N");
        await Confirm(token,request,409,secondSession);await Confirm(token,request,409,other);
        var path=factory.ResolvePath("extra/Additional/movie.mp4");var mtime=File.GetLastWriteTimeUtc(path);
        var modified=source.ToArray();modified[^1]^=1;
        await Task.Delay(30);File.WriteAllBytes(path,modified);File.SetLastWriteTimeUtc(path,mtime);
        await Confirm(token,request,409);
        File.WriteAllBytes(path,source);File.SetLastWriteTimeUtc(path,mtime);
        token=await Preview(Command(gen,rev,"Curated title","First overview"));
        var result=(await Confirm(token,request)).GetProperty("receipt");
        await Assert.That(result.GetProperty("revision").GetInt64()).IsEqualTo(rev+1);
        await Assert.That(result.GetProperty("metadataOnly").GetBoolean()).IsTrue();
        await Assert.That((await Confirm(token,request)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Api(owner,endpoint+"/preview",Command(gen,rev,"Old rev",null),409);
        await Api(other,"media/items/"+item,code:404);await Api(guest,"media/items/"+item,code:404);
        var found=await Api(owner,"media/items/query",new{library_id=id,keyword="Curated title"});
        await Assert.That(found.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==item)).IsTrue();
        var notFound=await Api(other,"media/items/query",new{library_id=id,keyword="Curated title"});
        await Assert.That(notFound.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==item)).IsFalse();
        var staleGeneration=await Preview(Command(gen,rev+1,"Stale gen",null));
        var gen2=await Index(true);
        await Assert.That(gen2!=gen).IsTrue();
        await Confirm(staleGeneration,Guid.NewGuid().ToString("N"),409);
        var refreshed=await Api(owner,endpoint);
        await Assert.That(refreshed.GetProperty("title").GetString()).IsEqualTo("Curated title");
        await Assert.That(refreshed.GetProperty("revision").GetInt64()).IsEqualTo(rev+1);
        await Assert.That(refreshed.GetProperty("generation").GetString()).IsEqualTo(gen2);
        // A remount invalidates a previously issued plan even though the
        // storage path and files are textually unchanged.
        var staleMount=await Preview(Command(gen2,rev+1,"Old mount",null));
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var mount=scope.ServiceProvider.GetRequiredService<MountService>();
            var storage=await db.Storages.AsNoTracking().SingleAsync(s=>s.MountPath=="/test");
            await mount.UnloadAsync("/test");await mount.LoadAsync(storage);
        }
        await Confirm(staleMount,Guid.NewGuid().ToString("N"),409);
        await Api(owner,endpoint,code:409);
        var gen3=await Index(true);
        await Assert.That(gen3!=gen2).IsTrue();gen2=gen3;
        await Assert.That((await Api(owner,endpoint)).GetProperty("title").GetString()).IsEqualTo("Curated title");
        // A protected publication must be explicitly and irreversibly revoked
        // before any catalog edit to that root can participate in a new candidate.
        var beforePublication=await Preview(Command(gen2,rev+1,"Blocked pending edit",null));
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="private",review="approved"});
        var pub=await Freeze(factory,owner,id,1,actor);
        await Confirm(beforePublication,Guid.NewGuid().ToString("N"),409);
        await Confirm(beforePublication,request,409);
        await Api(owner,endpoint,code:409);
        var lifecycle=grade+"/publication";
        async Task Transition(string action,long epoch)
        {
            var p=await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action});
            await Api(owner,lifecycle+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        await Transition("disable",1);
        await Api(owner,endpoint+"/preview",Command(gen2,rev+1,"Still protected",null),409);
        await Transition("revoke",2);
        var editable=await Api(owner,endpoint);
        await Assert.That(editable.GetProperty("requiresRepublish").GetBoolean()).IsTrue();
        var second=await Preview(Command(gen2,rev+1,"Curated revised title",""));
        await Confirm(second,Guid.NewGuid().ToString("N"));
        var candidate=await Api(owner,grade+"/projection");
        await Assert.That(candidate.GetProperty("current").GetBoolean()).IsFalse();
        await Api(owner,"media/items?library_id="+id,code:404);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var current=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==item);
            var row=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(f=>f.Id==file);
            await Assert.That(current.Title=="Curated revised title"&&current.Overview==""&&current.Revision==rev+2&&
                current.SourceRootDraftId==draft&&current.SourceRootGeneration==gen2&&
                current.Provenance==OpenList.Media.Domain.Abstractions.MediaProvenance.Manual).IsTrue();
            var fields=MediaFieldOwners.Parse(current.FieldOwnersJson);
            await Assert.That(fields["title"]==MediaFieldOwners.Manual&&fields["overview"]==MediaFieldOwners.Manual).IsTrue();
            await Assert.That(row.Path=="/test/extra/Additional/movie.mp4"&&!row.ScrapeEnabled&&row.SourceRootGeneration==gen2).IsTrue();
            await Assert.That(await db.Set<MediaMaintenanceEvidence>().CountAsync(e=>e.ItemId==item&&
                (e.Kind=="manual_review"||e.Kind=="manual_clear"))).IsEqualTo(4);
            await Assert.That(await db.Set<MediaDecision>().CountAsync(r=>r.UserId==actor&&r.RequestId.StartsWith("additional-metadata:"+id+":"))).IsEqualTo(2);
            var publication=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
            var pointer=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
            await Assert.That(pointer.Revoked&&!pointer.Active&&pointer.Epoch==3).IsTrue();
            await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,publication,pointer,default)).IsTrue();
        }
        await Assert.That(File.ReadAllBytes(path).SequenceEqual(source)).IsTrue();
    }

    [Test]
    public async Task Experimental_Additional_Root_Rename_Prepares_Only_And_Requires_Exact_Owner()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootRenameRuntime(true));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var otherSession=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();var source=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",source);
        await factory.WriteFileAsync("extra/Additional/movie.mp4",source);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("renameOwner",pass);await factory.SeedUserAsync("renameOther",pass);
        await Login(owner,"renameOwner",pass);await Login(other,"renameOther",pass);
        await Task.Delay(1100);await Login(otherSession,"renameOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);
        var root="media/manage/library/libraries/"+id+"/roots";
        var staged=await Api(owner,root+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,root+"/confirm",new{previewId=staged.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,root+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,root+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draft+"/pilot";
        async Task<string> Index(bool refresh)
        {
            var p=await Api(owner,pilot+"/preview",new{syncCanonical=refresh});
            var result=await Api(owner,pilot+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            return result.GetProperty("generation").GetString()!;
        }
        var gen=await Index(false);await Api(owner,pilot+"/canonical",new{generation=gen});
        long actor,item,file,rev,fileRev,primaryFile,primaryItem;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="renameOwner").Select(u=>u.Id).SingleAsync();
            var extra=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==draft).SingleAsync();
            var extraFile=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==extra.Id).SingleAsync();
            var primary=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==null).SingleAsync();
            item=extra.Id;rev=extra.Revision;file=extraFile.Id;fileRev=extraFile.Revision;primaryItem=primary.Id;
            primaryFile=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==primary.Id).Select(f=>f.Id).SingleAsync();
        }
        var endpoint=root+"/"+draft+"/canonical/items/"+item+"/files/"+file+"/rename";
        object Command(string name,string? generation=null,long? itemRevision=null,long? sourceRevision=null)=>
            new{generation=generation??gen,expectedRevision=itemRevision??rev,expectedFileRevision=sourceRevision??fileRev,newName=name};
        async Task<string> Preview(string name)
        {
            var p=await Api(owner,endpoint+"/preview",Command(name));
            await Assert.That(p.GetProperty("preparedOnly").GetBoolean()&&!p.GetProperty("writeGrant").GetBoolean()).IsTrue();
            return p.GetProperty("previewId").GetString()!;
        }
        async Task<JsonElement> Confirm(string token,string request,int code=200,HttpClient? client=null)
            =>await Api(client??owner,endpoint+"/confirm",new{previewId=token,requestId=request},code);
        var state=await Api(owner,endpoint);
        await Assert.That(state.GetProperty("generation").GetString()).IsEqualTo(gen);
        await Assert.That(state.GetProperty("fileRevision").GetInt64()).IsEqualTo(fileRev);
        await Api(other,endpoint,code:409);await Api(other,endpoint+"/preview",Command("other.mp4"),409);
        await Api(owner,root+"/"+draft+"/canonical/items/"+primaryItem+"/files/"+primaryFile+"/rename",code:409);
        await Api(owner,endpoint+"/preview",Command("movie.MP4"),409);
        await Api(owner,endpoint+"/preview",Command("unacceptable.mkv"),409);
        foreach(var invalid in new[]{"../other.mp4","dir\\other.mp4","C:other.mp4","bad?.mp4","CON.mp4","LPT¹.mp4"," N.mp4","N.mp4 ","N.mp4.","bad.txt"})
            await Api(owner,endpoint+"/preview",Command(invalid),400);
        await Api(owner,endpoint+"/preview",Command("wrong-rev.mp4",itemRevision:rev+1),409);
        await Api(owner,endpoint+"/preview",Command("wrong-file-rev.mp4",sourceRevision:fileRev+1),409);
        await Api(owner,endpoint+"/preview",new{generation=gen,expectedRevision=rev,expectedFileRevision=fileRev,newName="extra.mp4",path="/test/primary/movie.mp4"},400);
        using(var denied=await guest.PostAsJsonAsync("/api/"+endpoint+"/preview",Command("guest.mp4")))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+endpoint+"/preview"))
        {
            cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(Command("cross.mp4"));
            using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        var path=factory.ResolvePath("extra/Additional/movie.mp4");var mtime=File.GetLastWriteTimeUtc(path);
        var target=factory.ResolvePath("extra/Additional/renamed.mp4");
        var token=await Preview("renamed.mp4");var request=Guid.NewGuid().ToString("N");
        await Confirm(token,request,409,otherSession);await Confirm(token,request,409,other);
        // An indexed destination is also a conflict when its physical file
        // is absent. Do not treat historical database rows as free targets.
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var conflict=new MediaFile{ItemId=primaryItem,Path="/test/extra/Additional/RENAMED.mp4",Size=1};
            db.MediaFiles.Add(conflict);await db.SaveChangesAsync();
            await Api(owner,endpoint+"/preview",Command("renamed.mp4"),409);
            await Confirm(token,request,409);
            db.MediaFiles.Remove(conflict);await db.SaveChangesAsync();
        }
        var collision=factory.ResolvePath("extra/Additional/RENAMED.mp4");
        await File.WriteAllBytesAsync(collision,[1]);
        await Api(owner,endpoint+"/preview",Command("renamed.mp4"),409);await Confirm(token,request,409);
        File.Delete(collision);Directory.CreateDirectory(collision);
        await Api(owner,endpoint+"/preview",Command("renamed.mp4"),409);Directory.Delete(collision);
        var changed=source.ToArray();changed[^1]^=1;
        await Task.Delay(30);File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,mtime);
        await Confirm(token,request,409);
        File.WriteAllBytes(path,source);File.SetLastWriteTimeUtc(path,mtime);
        token=await Preview("renamed.mp4");
        var result=(await Confirm(token,request)).GetProperty("receipt");
        await Assert.That(result.GetProperty("state").GetString()).IsEqualTo("prepared");
        await Assert.That(result.GetProperty("sourceFilesUnchanged").GetBoolean()&&!result.GetProperty("writeGrant").GetBoolean()).IsTrue();
        await Assert.That((await Confirm(token,request)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Confirm(token,Guid.NewGuid().ToString("N"),409);
        await Confirm(Guid.NewGuid().ToString("N"),request,409);
        var history=endpoint+"/intents/"+request;
        var receipt=await Api(owner,history);await Assert.That(receipt.GetProperty("historicalOnly").GetBoolean()).IsTrue();
        await Assert.That(!receipt.GetRawText().Contains("/test/",StringComparison.Ordinal)).IsTrue();
        using(var denied=await other.GetAsync("/api/"+history))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var histories=await Api(owner,endpoint+"/intents");await Assert.That(histories.GetProperty("receipts").GetArrayLength()).IsEqualTo(1);
        await Assert.That((await Api(other,endpoint+"/intents")).GetProperty("receipts").GetArrayLength()).IsEqualTo(0);
        await Assert.That(!histories.GetRawText().Contains("/test/",StringComparison.Ordinal)).IsTrue();
        var stale=await Preview("refresh.mp4");gen=await Index(true);
        await Confirm(stale,Guid.NewGuid().ToString("N"),409);
        await Api(owner,history); // immutable historical receipt, never an execution grant
        var refreshed=await Api(owner,endpoint);
        rev=refreshed.GetProperty("revision").GetInt64();fileRev=refreshed.GetProperty("fileRevision").GetInt64();
        var staleMount=await Preview("remount.mp4");
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var mount=scope.ServiceProvider.GetRequiredService<MountService>();
            var storage=await db.Storages.AsNoTracking().SingleAsync(s=>s.MountPath=="/test");
            await mount.UnloadAsync("/test");await mount.LoadAsync(storage);
        }
        await Confirm(staleMount,Guid.NewGuid().ToString("N"),409);await Api(owner,endpoint,code:409);
        gen=await Index(true);refreshed=await Api(owner,endpoint);
        rev=refreshed.GetProperty("revision").GetInt64();fileRev=refreshed.GetProperty("fileRevision").GetInt64();
        var beforePublication=await Preview("before-publication.mp4");
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="private",review="approved"});
        var pub=await Freeze(factory,owner,id,1,actor);
        await Confirm(beforePublication,Guid.NewGuid().ToString("N"),409);
        await Api(owner,endpoint+"/preview",Command("protected.mp4"),409);
        var lifecycle=grade+"/publication";
        async Task Transition(string action,long epoch)
        {
            var p=await Api(owner,lifecycle+"/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action});
            await Api(owner,lifecycle+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        await Transition("disable",1);await Api(owner,endpoint+"/preview",Command("disabled.mp4"),409);
        await Transition("revoke",2);
        var allowed=await Preview("revoked.mp4");await Confirm(allowed,Guid.NewGuid().ToString("N"));
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var row=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(f=>f.Id==file);
            var original=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==item);
            await Assert.That(row.Path=="/test/extra/Additional/movie.mp4"&&row.Revision==fileRev&&
                original.Revision==rev&&row.SourceRootGeneration==gen&&original.SourceRootGeneration==gen).IsTrue();
            var decisions=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.UserId==actor&&r.RequestId.StartsWith("additional-rename:"+id+":")).ToListAsync();
            await Assert.That(decisions.Count).IsEqualTo(2);
            await Assert.That(decisions.All(r=>r.Input.Contains("additional-rename-intent-v1",StringComparison.Ordinal)&&
                r.Input.Contains("OldPath",StringComparison.Ordinal)&&r.Input.Contains("NewPath",StringComparison.Ordinal)&&
                r.Result.Contains("\"WriteGrant\":false",StringComparison.Ordinal))).IsTrue();
            var publication=await db.MediaContentPublications.AsNoTracking().SingleAsync(h=>h.LibraryId==id);
            var pointer=await db.MediaContentPublicationStates.AsNoTracking().SingleAsync(s=>s.LibraryId==id);
            await Assert.That(pointer.Revoked&&!pointer.Active&&pointer.Epoch==3).IsTrue();
            await Assert.That(await LibraryRootDraftEndpoints.VerifyArchivedPublicationAsync(db,publication,pointer,default)).IsTrue();
        }
        await Assert.That(File.Exists(path)&&File.ReadAllBytes(path).SequenceEqual(source)&&!File.Exists(target)&&File.GetLastWriteTimeUtc(path)==mtime).IsTrue();
    }

    private sealed class QuarantineRollbackProbe : SaveChangesInterceptor
    {
        private int armed;
        public int Faults;
        public void Arm()=>Interlocked.Exchange(ref armed,1);
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data,int result,CancellationToken ct=default)
        {
            if(Volatile.Read(ref armed)!=0&&data.Context?.ChangeTracker.Entries<MediaDecision>()
                .Any(e=>e.Entity.RequestId.Length>=AdditionalRenameExecutionLedger.MinimumKeyChars&&e.Entity.RequestId.StartsWith(AdditionalRenameExecutionLedger.Prefix,StringComparison.Ordinal))==true&&
                Interlocked.Exchange(ref armed,0)==1)
            {
                Interlocked.Increment(ref Faults);
                throw new InvalidOperationException("synthetic interruption after database save and before quarantine commit");
            }
            return base.SavedChangesAsync(data,result,ct);
        }
    }

    [Test]
    public async Task Experimental_Rename_Execution_Quarantine_Is_Atomic_And_Never_Replayed_After_Restore()
    {
        var rollbackProbe=new QuarantineRollbackProbe();
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootRenameRuntime(true));
            s.AddSingleton(new AdditionalRootRenameExecutionRuntime(true));
            s.AddDbContext<OpenListDbContext>(options=>options.AddInterceptors(rollbackProbe));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var secondSession=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();var bytes=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",bytes);
        await factory.WriteFileAsync("extra/Additional/movie.mp4",bytes);
        await factory.WriteFileAsync("neighbor/Other/movie.mp4",bytes);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("executionOwner",pass);await factory.SeedUserAsync("executionOther",pass);
        await Login(owner,"executionOwner",pass);await Login(other,"executionOther",pass);await Task.Delay(1100);await Login(secondSession,"executionOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);var neighbor=await CreateAndScan(owner,"/test/neighbor");
        var root="media/manage/library/libraries/"+id+"/roots";
        var staged=await Api(owner,root+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,root+"/confirm",new{previewId=staged.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,root+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,root+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draft+"/pilot";var plan=await Api(owner,pilot+"/preview",new{syncCanonical=false});
        var activated=await Api(owner,pilot+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var gen=activated.GetProperty("generation").GetString()!;
        await Api(owner,pilot+"/canonical",new{generation=gen});
        long item,file,rev,fileRev,actor;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="executionOwner").Select(u=>u.Id).SingleAsync();
            var entry=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==draft).SingleAsync();
            var row=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==entry.Id).SingleAsync();
            item=entry.Id;rev=entry.Revision;file=row.Id;fileRev=row.Revision;
        }
        // Existing association and missing-review clients supply arbitrary
        // request IDs of up to 100 characters. A prefix-shaped legacy key
        // must not be a reserved audit or lock unrelated experimental roots.
        long primaryItem,primaryFile,primaryRevision;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            primaryItem=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.LibraryId==id&&i.SourceRootDraftId==null).Select(i=>i.Id).SingleAsync();
            var primary=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==primaryItem).SingleAsync();
            primaryFile=primary.Id;primaryRevision=primary.Revision;
        }
        var rawPrefix=AdditionalRenameExecutionLedger.RootPrefix(id,draft);
        var rawKey=rawPrefix+new string('x',100-rawPrefix.Length);
        await Assert.That(rawKey.Length<AdditionalRenameExecutionLedger.MinimumKeyChars&&
            AdditionalRenameExecutionLedger.Key(1,1,1,1,Guid.NewGuid()).Length==AdditionalRenameExecutionLedger.MinimumKeyChars).IsTrue();
        await Api(owner,"media/manage/association/files/"+primaryFile+"/display",new{libraryId=id,itemId=primaryItem,
            path="/test/primary/Primary/movie.mp4",revision=primaryRevision,hidden=false,requestId=rawKey});
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<MediaDecision>().AnyAsync(r=>r.UserId==actor&&r.RequestId==rawKey)).IsTrue();
            await Assert.That(await AdditionalRenameExecutionLedger.ReservedRows(db).CountAsync()).IsEqualTo(0);
        }
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("ready");
        var path=factory.ResolvePath("extra/Additional/movie.mp4");var mtime=File.GetLastWriteTimeUtc(path);
        var rename=root+"/"+draft+"/canonical/items/"+item+"/files/"+file+"/rename";var execution=rename+"/execution";
        async Task<string> Prepare(string name)
        {
            var p=await Api(owner,rename+"/preview",new{generation=gen,expectedRevision=rev,expectedFileRevision=fileRev,newName=name});
            var request=Guid.NewGuid().ToString("N");
            await Api(owner,rename+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=request});return request;
        }
        async Task<string> Preview(string intent)
        {
            var result=await Api(owner,execution+"/preview",new{intentRequestId=intent});
            await Assert.That(result.GetProperty("willQuarantine").GetBoolean()&&!result.GetProperty("nativeExecutionEnabled").GetBoolean()&&
                !result.GetProperty("writeGrant").GetBoolean()&&result.GetProperty("sourceFilesUnchanged").GetBoolean()).IsTrue();
            return result.GetProperty("previewId").GetString()!;
        }
        object Confirmation(string intent,string preview,string request)=>new{intentRequestId=intent,previewId=preview,requestId=request};
        async Task<JsonElement> Confirm(string intent,string preview,string request,int code=200,HttpClient? client=null)
            =>await Api(client??owner,execution+"/confirm",Confirmation(intent,preview,request),code);
        async Task<MemoryStream> Backup()
        {
            var result=new MemoryStream();await using var scope=factory.Services.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                .ExportAsync(result,null);result.Position=0;return result;
        }
        async Task Restore(MemoryStream archive,bool refuse)
        {
            archive.Position=0;await using var scope=factory.Services.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            try
            {
                var result=await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                    .RestoreAsync(archive,null,null);
                await Assert.That(refuse).IsFalse();
                await Assert.That(result.Warnings.Any(w=>w.Contains("Restored rename execution quarantine",StringComparison.Ordinal))).IsTrue();
            }
            catch(BackupException ex)
            {
                await Assert.That(refuse).IsTrue();
                await Assert.That(ex.Message.StartsWith("Rename execution restore refused:",StringComparison.Ordinal)).IsTrue();
            }
        }
        var staleIntent=await Prepare("stale.mp4");var stalePreview=await Preview(staleIntent);
        await Api(other,execution+"/preview",new{intentRequestId=staleIntent},409);
        await Api(owner,execution+"/preview",new{intentRequestId=Guid.NewGuid().ToString("N")},409);
        await Api(owner,execution+"/preview",new{intentRequestId=staleIntent,path="/test/primary/movie.mp4"},400);
        using(var denied=await guest.PostAsJsonAsync("/api/"+execution+"/preview",new{intentRequestId=staleIntent}))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+execution+"/preview"))
        {
            cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(new{intentRequestId=staleIntent});
            using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        var changed=bytes.ToArray();changed[^1]^=1;await Task.Delay(30);
        File.WriteAllBytes(path,changed);File.SetLastWriteTimeUtc(path,mtime);
        await Confirm(staleIntent,stalePreview,Guid.NewGuid().ToString("N"),409);
        File.WriteAllBytes(path,bytes);File.SetLastWriteTimeUtc(path,mtime);
        await Api(owner,execution+"/preview",new{intentRequestId=staleIntent},409);
        var beforePub=await Prepare("before-pub.mp4");var pubPreview=await Preview(beforePub);
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="private",review="approved"});
        var pub=await Freeze(factory,owner,id,1,actor);
        await Confirm(beforePub,pubPreview,Guid.NewGuid().ToString("N"),409);
        await Api(owner,execution+"/preview",new{intentRequestId=beforePub},409);
        async Task Transition(string action,long epoch)
        {
            var p=await Api(owner,grade+"/publication/preview",new{publicationId=pub,expectedRevision=1,expectedEpoch=epoch,action});
            await Api(owner,grade+"/publication/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        await Transition("disable",1);
        await Api(owner,execution+"/preview",new{intentRequestId=beforePub},409);
        await Transition("revoke",2);
        var intent=await Prepare("renamed.mp4");var another=await Prepare("another.mp4");
        var preview=await Preview(intent);var previewSecond=await Preview(another);
        var requestId=Guid.NewGuid().ToString("N");
        await Confirm(intent,preview,requestId,409,other);await Confirm(intent,preview,requestId,409,secondSession);
        await Confirm(another,preview,requestId,409);
        var oldReindex=await Api(owner,pilot+"/preview",new{syncCanonical=true});
        await Assert.That((await Api(owner,pilot+"/files?generation="+gen)).GetProperty("total").GetInt32()).IsEqualTo(1);
        var oldStream="/api/"+pilot+"/"+gen+"/files/1/stream";
        using(var stream=await owner.GetAsync(oldStream))await Assert.That(stream.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var older=await Backup();
        // Database transaction failure after SaveChanges but before commit:
        // both the ledger and pilot change must roll back, so no execution
        // boundary or generation change survives the interrupted request.
        rollbackProbe.Arm();
        await Confirm(intent,preview,requestId,409);
        await Assert.That(rollbackProbe.Faults).IsEqualTo(1);
        var uncommittedPilot=await Api(owner,pilot);
        await Assert.That(uncommittedPilot.GetProperty("enabled").GetBoolean()&&uncommittedPilot.GetProperty("generation").GetString()==gen).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await AdditionalRenameExecutionLedger.ReservedRows(db).CountAsync()).IsEqualTo(0);
        }
        // Fresh explicit review, not an automated retry.
        preview=await Preview(intent);requestId=Guid.NewGuid().ToString("N");
        var response=await Confirm(intent,preview,requestId);
        var receipt=response.GetProperty("receipt");
        await Assert.That(receipt.GetProperty("state").GetString()).IsEqualTo("review_required");
        await Assert.That(receipt.GetProperty("initialState").GetString()).IsEqualTo("attempting");
        await Assert.That(!receipt.GetProperty("nativeAttempted").GetBoolean()&&receipt.GetProperty("sourceFilesUnchanged").GetBoolean()&&
            !receipt.GetProperty("writeGrant").GetBoolean()&&receipt.GetProperty("requiresManualReview").GetBoolean()).IsTrue();
        await Assert.That((await Confirm(intent,preview,requestId)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Confirm(intent,preview,Guid.NewGuid().ToString("N"),409);await Confirm(another,previewSecond,Guid.NewGuid().ToString("N"),409);
        await Api(owner,execution+"/preview",new{intentRequestId=another},409);
        var history=execution+"/"+intent;
        var hist=await Api(owner,history);
        await Assert.That(hist.GetProperty("historicalOnly").GetBoolean()&&!hist.GetRawText().Contains("/test/",StringComparison.Ordinal)).IsTrue();
        using(var denied=await other.GetAsync("/api/"+history))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var pilotStatus=await Api(owner,pilot);
        await Assert.That(pilotStatus.GetProperty("status").GetString()).IsEqualTo("review_required");
        await Assert.That(pilotStatus.GetProperty("enabled").GetBoolean()).IsFalse();
        var blockedGen=pilotStatus.GetProperty("generation").GetString()!;
        await Assert.That(blockedGen!=gen).IsTrue();
        await Api(owner,pilot+"/preview",new{syncCanonical=true},409);
        await Api(owner,pilot+"/confirm",new{previewId=oldReindex.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        await Api(owner,pilot+"/canonical/clear",new{},409);
        await Api(owner,root+"/"+draft+"/reservation/preview",new{action="release"},409);
        await Api(owner,rename,code:409);
        await Api(owner,pilot+"/files?generation="+gen,code:409);
        using(var stream=await owner.GetAsync(oldStream))await Assert.That(stream.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(owner,"media/manage/library/libraries/"+id+"/update",new{@private=false},409);
        await Api(owner,"media/manage/library/libraries/"+id+"/delete",new{},409);
        await Assert.That((await Api(guest,"media/items?library_id="+neighbor)).GetProperty("total").GetInt32()).IsEqualTo(1);
        var auditKey=AdditionalRenameExecutionLedger.Key(id,draft,item,file,Guid.Parse(intent));
        string auditInput,auditOutput,prepOutput;var prepKey=AdditionalRenameExecutionLedger.PreparationKey(id,draft,item,file,Guid.Parse(intent));
        async Task VerifyDb(TestWebAppFactory host,bool exact)
        {
            await using var scope=host.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var audits=await AdditionalRenameExecutionLedger.ReservedRows(db).Where(d=>d.RequestId.StartsWith(AdditionalRenameExecutionLedger.RootPrefix(id,draft))).ToListAsync();
            await Assert.That(audits.Count).IsEqualTo(1);
            var parsed=AdditionalRenameExecutionLedger.Read(audits[0]);
            await Assert.That(parsed).IsNotNull();
            await Assert.That(await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,parsed!.Value.Header,exact,default)).IsTrue();
            var row=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(f=>f.Id==file);
            await Assert.That(row.Path=="/test/extra/Additional/movie.mp4"&&row.Revision==fileRev&&row.SourceRootGeneration==gen).IsTrue();
        }
        await VerifyDb(factory,true);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var audit=await db.Set<MediaDecision>().AsNoTracking().SingleAsync(d=>d.RequestId==auditKey&&d.UserId==actor);
            auditInput=audit.Input;auditOutput=audit.Result;
            prepOutput=await db.Set<MediaDecision>().Where(d=>d.RequestId==prepKey&&d.UserId==actor).Select(d=>d.Result).SingleAsync();
        }
        using var current=await Backup();
        await Restore(older,true);await VerifyDb(factory,true);
        await Assert.That((await Api(owner,pilot)).GetProperty("generation").GetString()).IsEqualTo(blockedGen);
        // Corrupt only the isolated archive's audit result, not its outer
        // checksum. Restoring must reject it after row insertion and roll back.
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<MediaDecision>().Where(d=>d.RequestId==auditKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
        }
        using var corrupt=await Backup();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<MediaDecision>().Where(d=>d.RequestId==auditKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,auditOutput));
            await db.Set<MediaDecision>().Where(d=>d.RequestId==prepKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
        }
        using var missingProof=await Backup();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<MediaDecision>().Where(d=>d.RequestId==prepKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,prepOutput));
        }
        await Restore(corrupt,true);await Restore(missingProof,true);await VerifyDb(factory,true);
        await Restore(current,false);await VerifyDb(factory,false);
        var restored=await Api(owner,pilot);
        await Assert.That(restored.GetProperty("status").GetString()).IsEqualTo("review_required");
        await Assert.That(restored.GetProperty("generation").GetString()!=blockedGen).IsTrue();
        await Confirm(another,previewSecond,Guid.NewGuid().ToString("N"),409);await Api(owner,pilot+"/preview",new{},409);
        await Assert.That(File.ReadAllBytes(path).SequenceEqual(bytes)&&File.GetLastWriteTimeUtc(path)==mtime&&
            !File.Exists(factory.ResolvePath("extra/Additional/renamed.mp4"))).IsTrue();
        await using var restarted=await factory.RestartFixtureAsync();
        restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var reopened=restarted.CreateClient();
        await Login(reopened,"executionOwner",pass);
        await Api(reopened,pilot+"/preview",new{},409);
        var afterRestart=await Api(reopened,history);
        await Assert.That(afterRestart.GetProperty("receipt").GetProperty("state").GetString()).IsEqualTo("review_required");
        await Api(reopened,execution+"/confirm",Confirmation(another,previewSecond,Guid.NewGuid().ToString("N")),409);
        await VerifyDb(restarted,false);
        await using(var scope=restarted.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var audit=await db.Set<MediaDecision>().AsNoTracking().SingleAsync(d=>d.RequestId==auditKey);
            await Assert.That(audit.Input==auditInput&&audit.Result==auditOutput).IsTrue();
        }
        await Assert.That(File.ReadAllBytes(restarted.ResolvePath("extra/Additional/movie.mp4")).SequenceEqual(bytes)).IsTrue();
    }

    private sealed class ResolutionRollbackProbe : SaveChangesInterceptor
    {
        private int armed;
        public int Faults;
        public void Arm()=>Interlocked.Exchange(ref armed,1);
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data,int result,CancellationToken ct=default)
        {
            if(Volatile.Read(ref armed)!=0&&data.Context?.ChangeTracker.Entries<MediaDecision>()
                .Any(e=>e.Entity.RequestId.Length>=AdditionalRenameExecutionLedger.ResolutionMinimumKeyChars&&
                    e.Entity.RequestId.StartsWith(AdditionalRenameExecutionLedger.ResolutionPrefix,StringComparison.Ordinal))==true&&
                Interlocked.Exchange(ref armed,0)==1)
            {
                Interlocked.Increment(ref Faults);
                throw new InvalidOperationException("synthetic interruption before resolution commit");
            }
            return base.SavedChangesAsync(data,result,ct);
        }
    }

    [Test]
    public async Task Experimental_Unexecuted_Rename_Resolution_Preserves_Audit_And_Requires_Fresh_Index()
    {
        var probe=new ResolutionRollbackProbe();
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootRenameRuntime(true));
            s.AddSingleton(new AdditionalRootRenameExecutionRuntime(true));s.AddSingleton(new AdditionalRootRenameResolutionRuntime(true));
            s.AddDbContext<OpenListDbContext>(o=>o.AddInterceptors(probe));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var second=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();var bytes=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",bytes);await factory.WriteFileAsync("extra/Additional/movie.mp4",bytes);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("resolveOwner",pass);await factory.SeedUserAsync("resolveOther",pass);
        await Login(owner,"resolveOwner",pass);await Login(other,"resolveOther",pass);await Task.Delay(1100);await Login(second,"resolveOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);
        var root="media/manage/library/libraries/"+id+"/roots";
        var staged=await Api(owner,root+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,root+"/confirm",new{previewId=staged.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,root+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,root+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draft+"/pilot";
        async Task<string> Index()
        {
            var plan=await Api(owner,pilot+"/preview",new{syncCanonical=false});
            var activated=await Api(owner,pilot+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var g=activated.GetProperty("generation").GetString()!;
            await Api(owner,pilot+"/canonical",new{generation=g});return g;
        }
        var gen=await Index();
        long item,file,rev,fileRev,actor;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="resolveOwner").Select(u=>u.Id).SingleAsync();
            var entry=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==draft);
            var selected=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==entry.Id);
            item=entry.Id;rev=entry.Revision;file=selected.Id;fileRev=selected.Revision;
            var primary=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==null);
            var primFile=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==primary.Id);
            var prefix=AdditionalRenameExecutionLedger.ResolutionRootPrefix(id,draft);
            var raw=prefix+new string('x',100-prefix.Length);
            await Assert.That(raw.Length<AdditionalRenameExecutionLedger.ResolutionMinimumKeyChars&&
                AdditionalRenameExecutionLedger.ResolutionKey(1,1,1,1,Guid.NewGuid()).Length==AdditionalRenameExecutionLedger.ResolutionMinimumKeyChars).IsTrue();
            await Api(owner,"media/manage/association/files/"+primFile.Id+"/display",new{libraryId=id,itemId=primary.Id,
                path="/test/primary/Primary/movie.mp4",revision=primFile.Revision,hidden=false,requestId=raw});
            await Assert.That(await AdditionalRenameExecutionLedger.ResolutionRows(db).CountAsync()).IsEqualTo(0);
        }
        var rename=root+"/"+draft+"/canonical/items/"+item+"/files/"+file+"/rename";
        var execution=rename+"/execution";var resolution=execution+"/resolution";
        async Task<string> Quarantine(string generation,long r,long fr,string name)
        {
            var p=await Api(owner,rename+"/preview",new{generation,expectedRevision=r,expectedFileRevision=fr,newName=name});
            var intent=Guid.NewGuid().ToString("N");
            await Api(owner,rename+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=intent});
            var e=await Api(owner,execution+"/preview",new{intentRequestId=intent});
            await Api(owner,execution+"/confirm",new{intentRequestId=intent,previewId=e.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            return intent;
        }
        var intent=await Quarantine(gen,rev,fileRev,"renamed.mp4");
        var auditKey=AdditionalRenameExecutionLedger.Key(id,draft,item,file,Guid.Parse(intent));
        var resolutionKey=AdditionalRenameExecutionLedger.ResolutionKey(id,draft,item,file,Guid.Parse(intent));
        var source=factory.ResolvePath("extra/Additional/movie.mp4");var modified=File.GetLastWriteTimeUtc(source);
        var target=factory.ResolvePath("extra/Additional/renamed.mp4");
        async Task<string> Preview()
        {
            var p=await Api(owner,resolution+"/preview",new{intentRequestId=intent});
            await Assert.That(p.GetProperty("willResolveUnexecuted").GetBoolean()&&!p.GetProperty("nativeAttempted").GetBoolean()&&
                !p.GetProperty("writeGrant").GetBoolean()&&!p.GetProperty("pilotEnabled").GetBoolean()&&p.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            return p.GetProperty("previewId").GetString()!;
        }
        object Confirmation(string preview,string request)=>new{intentRequestId=intent,previewId=preview,requestId=request};
        async Task<JsonElement> Confirm(string preview,string request,int code=200,HttpClient? client=null)=>
            await Api(client??owner,resolution+"/confirm",Confirmation(preview,request),code);
        async Task<MemoryStream> Backup()
        {
            var result=new MemoryStream();await using var scope=factory.Services.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                .ExportAsync(result,null);result.Position=0;return result;
        }
        async Task Restore(MemoryStream archive,bool refuse)
        {
            archive.Position=0;await using var scope=factory.Services.CreateAsyncScope();
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            try
            {
                await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                    .RestoreAsync(archive,null,null);
                await Assert.That(refuse).IsFalse();
            }
            catch(BackupException ex)
            {
                await Assert.That(refuse).IsTrue();
                await Assert.That(ex.Message.StartsWith("Rename execution restore refused:",StringComparison.Ordinal)).IsTrue();
            }
        }
        var blocked=(await Api(owner,pilot)).GetProperty("generation").GetString();
        var preview=await Preview();var request=Guid.NewGuid().ToString("N");
        await Api(other,resolution+"/preview",new{intentRequestId=intent},409);
        await Api(owner,resolution+"/preview",new{intentRequestId=intent,path="/test/extra"},400);
        using(var denied=await guest.PostAsJsonAsync("/api/"+resolution+"/preview",new{intentRequestId=intent}))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/"+resolution+"/preview"))
        {
            cross.Headers.Add("Origin","https://elsewhere.invalid");cross.Content=JsonContent.Create(new{intentRequestId=intent});
            using var denied=await owner.SendAsync(cross);await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Confirm(preview,request,409,other);await Confirm(preview,request,409,second);
        // A late target must never permit clearing review.
        File.WriteAllBytes(target,bytes);await Confirm(preview,request,409);await Api(owner,resolution+"/preview",new{intentRequestId=intent},409);
        File.Delete(target);
        using var pending=await Backup();await Restore(pending,false);
        await Confirm(preview,request,409);
        var restoredBlocked=(await Api(owner,pilot)).GetProperty("generation").GetString();
        await Assert.That(restoredBlocked!=blocked).IsTrue();
        // Verify durable DB rollback, rather than assuming a Save failure
        // cannot leave a resolution without its updated generation.
        preview=await Preview();request=Guid.NewGuid().ToString("N");probe.Arm();
        await Confirm(preview,request,409);await Assert.That(probe.Faults).IsEqualTo(1);
        await Assert.That((await Api(owner,pilot)).GetProperty("generation").GetString()).IsEqualTo(restoredBlocked);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await AdditionalRenameExecutionLedger.ResolutionRows(db).CountAsync()).IsEqualTo(0);
        }
        preview=await Preview();request=Guid.NewGuid().ToString("N");
        var response=await Confirm(preview,request);
        var r=response.GetProperty("receipt");
        await Assert.That(r.GetProperty("state").GetString()).IsEqualTo("resolved_unexecuted");
        await Assert.That(!r.GetProperty("nativeAttempted").GetBoolean()&&!r.GetProperty("pilotEnabled").GetBoolean()&&
            !r.GetProperty("writeGrant").GetBoolean()&&!r.GetProperty("requiresManualReview").GetBoolean()&&r.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
        await Assert.That((await Confirm(preview,request)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Confirm(preview,Guid.NewGuid().ToString("N"),409);await Api(owner,resolution+"/preview",new{intentRequestId=intent},409);
        var history=await Api(owner,resolution+"/"+intent);
        await Assert.That(history.GetProperty("historicalOnly").GetBoolean()&&!history.GetRawText().Contains("/test/",StringComparison.Ordinal)).IsTrue();
        using(var denied=await other.GetAsync("/api/"+resolution+"/"+intent))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var disabled=await Api(owner,pilot);await Assert.That(disabled.GetProperty("status").GetString()).IsEqualTo("disabled");
        await Assert.That(!disabled.GetProperty("enabled").GetBoolean()&&disabled.GetProperty("generation").GetString()!=restoredBlocked).IsTrue();
        await Api(owner,pilot+"/files?generation="+gen,code:409);
        using(var denied=await owner.GetAsync("/api/"+pilot+"/"+gen+"/files/1/stream"))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(owner,execution+"/preview",new{intentRequestId=intent},409);
        string auditInput,auditResult,resolveInput,resolveResult;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var a=await AdditionalRenameExecutionLedger.ReservedRows(db).SingleAsync(d=>d.RequestId==auditKey);
            var b=await AdditionalRenameExecutionLedger.ResolutionRows(db).SingleAsync(d=>d.RequestId==resolutionKey);
            auditInput=a.Input;auditResult=a.Result;resolveInput=b.Input;resolveResult=b.Result;
            await Assert.That(a.RequestId==auditKey&&b.RequestId==resolutionKey&&AdditionalRenameExecutionLedger.ReadResolution(b,a)!=null).IsTrue();
            var original=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
            await Assert.That(original.Path=="/test/extra/Additional/movie.mp4"&&original.Revision==fileRev&&original.SourceRootGeneration==gen).IsTrue();
        }
        // A pre-resolution backup cannot silently relock by erasing its receipt.
        await Restore(pending,true);
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
        var newGen=await Index();await Assert.That(newGen!=gen).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var i=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.Id==item);
            var f=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
            await Assert.That(i.SourceRootGeneration==newGen&&f.SourceRootGeneration==newGen&&f.ItemId==item&&f.Path=="/test/extra/Additional/movie.mp4").IsTrue();
            rev=i.Revision;fileRev=f.Revision;
        }
        using(var stream=await owner.GetAsync("/api/"+pilot+"/"+newGen+"/files/1/stream"))await Assert.That(stream.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // A completed history is not a permanent lock: a second independent
        // intent and resolution can coexist on the same root.
        var intent2=await Quarantine(newGen,rev,fileRev,"second.mp4");
        var p2=await Api(owner,resolution+"/preview",new{intentRequestId=intent2});
        await Api(owner,resolution+"/confirm",new{intentRequestId=intent2,previewId=p2.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
        newGen=await Index();
        using var current=await Backup();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<MediaDecision>().Where(d=>d.RequestId==resolutionKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
        }
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
        using var corrupt=await Backup();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<MediaDecision>().Where(d=>d.RequestId==resolutionKey).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,resolveResult));
        }
        await Restore(corrupt,true);await Restore(current,false);
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
        await using var restarted=await factory.RestartFixtureAsync();
        restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var reopened=restarted.CreateClient();await Login(reopened,"resolveOwner",pass);
        await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
        await Assert.That((await Api(reopened,resolution+"/"+intent)).GetProperty("receipt").GetProperty("state").GetString()).IsEqualTo("resolved_unexecuted");
        await Api(reopened,pilot+"/files?generation="+newGen,code:409);
        await using(var scope=restarted.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var a=await AdditionalRenameExecutionLedger.ReservedRows(db).SingleAsync(d=>d.RequestId==auditKey);
            var b=await AdditionalRenameExecutionLedger.ResolutionRows(db).SingleAsync(d=>d.RequestId==resolutionKey);
            await Assert.That(a.Input==auditInput&&a.Result==auditResult&&b.Input==resolveInput&&b.Result==resolveResult).IsTrue();
        }
        await Assert.That(File.ReadAllBytes(restarted.ResolvePath("extra/Additional/movie.mp4")).SequenceEqual(bytes)&&
            File.GetLastWriteTimeUtc(restarted.ResolvePath("extra/Additional/movie.mp4"))==modified&&!File.Exists(target)).IsTrue();

        // A later third unexecuted quarantine with changed source must stay
        // quarantined, despite two earlier valid resolutions for this root.
        var rp=await Api(reopened,pilot+"/preview",new{syncCanonical=false});
        var ra=await Api(reopened,pilot+"/confirm",new{previewId=rp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var g3=ra.GetProperty("generation").GetString()!;
        await Api(reopened,pilot+"/canonical",new{generation=g3});
        await using(var scope=restarted.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            rev=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==item).Select(i=>i.Revision).SingleAsync();
            fileRev=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==file).Select(f=>f.Revision).SingleAsync();
        }
        var p3=await Api(reopened,rename+"/preview",new{generation=g3,expectedRevision=rev,expectedFileRevision=fileRev,newName="third.mp4"});
        var intent3=Guid.NewGuid().ToString("N");
        await Api(reopened,rename+"/confirm",new{previewId=p3.GetProperty("previewId").GetString(),requestId=intent3});
        var q3=await Api(reopened,execution+"/preview",new{intentRequestId=intent3});
        await Api(reopened,execution+"/confirm",new{intentRequestId=intent3,previewId=q3.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var resolve3=await Api(reopened,resolution+"/preview",new{intentRequestId=intent3});
        var local=restarted.ResolvePath("extra/Additional/movie.mp4");var changed=bytes.ToArray();changed[^1]^=1;
        await Task.Delay(30);File.WriteAllBytes(local,changed);File.SetLastWriteTimeUtc(local,modified);
        await Api(reopened,resolution+"/confirm",new{intentRequestId=intent3,previewId=resolve3.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        await Api(reopened,resolution+"/preview",new{intentRequestId=intent3},409);
        await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
        await Api(reopened,pilot+"/preview",new{},409);
        await Assert.That((await Api(reopened,resolution+"/"+intent2)).GetProperty("receipt").GetProperty("state").GetString()).IsEqualTo("resolved_unexecuted");
        await using(var scope=restarted.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await AdditionalRenameExecutionLedger.ReservedRows(db).CountAsync()).IsEqualTo(3);
            await Assert.That(await AdditionalRenameExecutionLedger.ResolutionRows(db).CountAsync()).IsEqualTo(2);
            using var mixed=new MemoryStream();
            var backup=new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate());
            await backup.ExportAsync(mixed,null);mixed.Position=0;await backup.RestoreAsync(mixed,null,null);
        }
        await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
        await Assert.That(File.ReadAllBytes(local).SequenceEqual(changed)&&!File.Exists(restarted.ResolvePath("extra/Additional/third.mp4"))).IsTrue();
    }

    private sealed class NativeBoundaryRollbackProbe : SaveChangesInterceptor
    {
        private string? prefix;
        public int Faults;
        public void Arm(string p)=>Interlocked.Exchange(ref prefix,p);
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data,int result,CancellationToken ct=default)
        {
            var p=Volatile.Read(ref prefix);
            if(p!=null&&data.Context?.ChangeTracker.Entries<MediaDecision>()
                .Any(e=>e.Entity.RequestId.Length>100&&e.Entity.RequestId.StartsWith(p,StringComparison.Ordinal))==true&&
                Interlocked.CompareExchange(ref prefix,null,p)==p)
            {
                Interlocked.Increment(ref Faults);
                throw new InvalidOperationException("synthetic native boundary database interruption");
            }
            return base.SavedChangesAsync(data,result,ct);
        }
    }

    private sealed class NativeAttemptSyntheticFixture(bool real) : IAdditionalNativeAttemptFixture
    {
        public string Mode=>real?"synthetic_ntfs":"synthetic_mock";
        public string Source="";
        public string Target="";
        public int Calls;
        public bool DurableObserved;
        public Action? VerifyCommitted;
        public bool Allows(NativeAttemptFixtureInput input)=>Source.Length>0&&Target.Length>0&&
            input.SourcePath==Source&&input.TargetPath==Target&&Path.GetDirectoryName(Source)==Path.GetDirectoryName(Target);
        public NtfsRenameResult InvokeOnce(NativeAttemptFixtureInput input)
        {
            if(!Allows(input)||Interlocked.Increment(ref Calls)!=1)throw new InvalidOperationException("fixture invoked outside exact synthetic path or replayed");
            VerifyCommitted?.Invoke();DurableObserved=true;
            if(!real)return new(NtfsRenameOutcome.RejectedBeforeRename,false,null,null);
            using var lease=NtfsRenameLease.TryAcquire(input.SourcePath,Path.GetFileName(input.TargetPath),input.Version);
            return lease==null?new(NtfsRenameOutcome.RejectedBeforeRename,false,null,null):lease.Execute();
        }
    }

    [Test]
    public Task Experimental_Native_Attempt_Boundary_One_Shot_And_Restore_Protected()=>VerifyNativeAttemptBoundary(false,false);
    [Test]
    public Task Experimental_Native_Attempt_Outcome_Fault_Never_Replays()=>VerifyNativeAttemptBoundary(false,true);
    [Test]
    public Task Experimental_Native_Attempt_Synthetic_NTFS_Or_Platform_Refusal()=>VerifyNativeAttemptBoundary(true,false);
    [Test]
    public Task Experimental_Native_Attempt_Synthetic_NTFS_Outcome_Fault_Or_Platform_Refusal()=>VerifyNativeAttemptBoundary(true,true);

    [Test]
    public Task Experimental_Known_Native_Rejection_Reconciliation_And_Fresh_Index()=>VerifyNativeAttemptBoundary(false,false,true);

    [Test]
    public Task Experimental_Known_Native_Rejection_Changed_Source_Remains_Quarantined()=>VerifyNativeAttemptBoundary(false,false,true,true);

    [Test]
    public Task Experimental_Known_Native_Success_Rebinds_Same_Id_Or_Platform_Refusal()=>VerifyNativeAttemptBoundary(true,false,false,false,true);
    [Test]
    public Task Experimental_Known_Native_Success_Changed_Target_Stays_Quarantined_Or_Platform_Refusal()=>VerifyNativeAttemptBoundary(true,false,false,false,true,true);

    private async Task VerifyNativeAttemptBoundary(bool real,bool outcomeFault,bool reconcile=false,bool changedSource=false,bool successReconcile=false,bool changedTarget=false)
    {
        var probe=new NativeBoundaryRollbackProbe();var fixture=new NativeAttemptSyntheticFixture(real);
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new GlobalTokenEpoch(null));s.AddSingleton(new AdditionalRootRenameRuntime(true));
            s.AddSingleton(new AdditionalRootRenameExecutionRuntime(true));s.AddSingleton(new AdditionalRootRenameResolutionRuntime(true));
            s.AddSingleton(new AdditionalRootNativeAttemptRuntime(true,fixture));
            s.AddSingleton(new AdditionalRootRejectedReconciliationRuntime(true));
            s.AddSingleton(new AdditionalRootSuccessfulReconciliationRuntime(true));
            s.AddDbContext<OpenListDbContext>(o=>o.AddInterceptors(probe));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var second=factory.CreateClient();
        await factory.SeedStorageAsync();var bytes=SpriteFixture();
        await factory.WriteFileAsync("primary/Primary/movie.mp4",bytes);await factory.WriteFileAsync("extra/Additional/movie.mp4",bytes);
        fixture.Source=Path.GetFullPath(factory.ResolvePath("extra/Additional/movie.mp4"));fixture.Target=Path.GetFullPath(factory.ResolvePath("extra/Additional/renamed.mp4"));
        var stamp=File.GetLastWriteTimeUtc(fixture.Source);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("attemptOwner",pass);await factory.SeedUserAsync("attemptOther",pass);
        await Login(owner,"attemptOwner",pass);await Login(other,"attemptOther",pass);await Task.Delay(1100);await Login(second,"attemptOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);var root="media/manage/library/libraries/"+id+"/roots";
        var staged=await Api(owner,root+"/preview",new{paths=new[]{"/test/extra"}});
        var drafts=await Api(owner,root+"/confirm",new{previewId=staged.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draft=drafts.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=await Api(owner,root+"/"+draft+"/reservation/preview",new{action="reserve"});
        await Api(owner,root+"/"+draft+"/reservation/confirm",new{previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draft+"/pilot";var plan=await Api(owner,pilot+"/preview",new{syncCanonical=false});
        var activated=await Api(owner,pilot+"/confirm",new{previewId=plan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var gen=activated.GetProperty("generation").GetString()!;await Api(owner,pilot+"/canonical",new{generation=gen});
        long item,file,rev,fileRev;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var entry=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==draft);
            var selected=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==entry.Id);
            item=entry.Id;rev=entry.Revision;file=selected.Id;fileRev=selected.Revision;
            var primary=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==null);
            var pf=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==primary.Id);
            var prefix=AdditionalRenameExecutionLedger.NativeAttemptPrefix+id+":"+draft+":";
            var raw=prefix+new string('x',100-prefix.Length);
            await Assert.That(raw.Length<AdditionalRenameExecutionLedger.NativeAttemptMinimumKeyChars&&AdditionalRenameExecutionLedger.NativeOutcomeMinimumKeyChars>100).IsTrue();
            await Api(owner,"media/manage/association/files/"+pf.Id+"/display",new{libraryId=id,itemId=primary.Id,path="/test/primary/Primary/movie.mp4",
                revision=pf.Revision,hidden=false,requestId=raw});
            await Assert.That(await AdditionalRenameExecutionLedger.NativeAttemptRows(db).CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<MediaDecision>().AnyAsync(r=>r.RequestId==raw)).IsTrue();
            if(successReconcile)
            {
                var actor=await db.Users.Where(u=>u.Username=="attemptOwner").Select(u=>u.Id).SingleAsync();
                db.UserMediaStates.Add(new(){UserId=actor,ItemId=item,Favorite=true,ProgressSeconds=9,UpdatedAt=DateTimeOffset.UtcNow});
                db.UserMediaFileStates.Add(new(){UserId=actor,ItemId=item,FileId=file,PositionSeconds=9});
                await db.SaveChangesAsync();
            }
            var rejectionPrefix=AdditionalRenameExecutionLedger.RejectedReconciliationPrefix;
            var rejectionRaw=rejectionPrefix+new string('y',100-rejectionPrefix.Length);
            await Assert.That(rejectionRaw.Length<AdditionalRenameExecutionLedger.RejectedReconciliationMinimumKeyChars).IsTrue();
            await Api(owner,"media/manage/association/files/"+pf.Id+"/display",new{libraryId=id,itemId=primary.Id,path="/test/primary/Primary/movie.mp4",
                revision=pf.Revision,hidden=false,requestId=rejectionRaw});
            await Assert.That(await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<MediaDecision>().AnyAsync(r=>r.RequestId==rejectionRaw)).IsTrue();
            var successfulRaw=AdditionalRenameExecutionLedger.SuccessfulReconciliationPrefix+
                new string('z',100-AdditionalRenameExecutionLedger.SuccessfulReconciliationPrefix.Length);
            await Assert.That(successfulRaw.Length<AdditionalRenameExecutionLedger.SuccessfulReconciliationMinimumKeyChars).IsTrue();
            await Api(owner,"media/manage/association/files/"+pf.Id+"/display",new{libraryId=id,itemId=primary.Id,path="/test/primary/Primary/movie.mp4",
                revision=pf.Revision,hidden=false,requestId=successfulRaw});
            await Assert.That(await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<MediaDecision>().AnyAsync(r=>r.RequestId==successfulRaw)).IsTrue();
        }
        var rename=root+"/"+draft+"/canonical/items/"+item+"/files/"+file+"/rename";
        var execution=rename+"/execution";var native=execution+"/native-attempt";var resolution=execution+"/resolution";var reconciliation=execution+"/rejected-reconciliation";var successEndpoint=execution+"/successful-reconciliation";
        var p=await Api(owner,rename+"/preview",new{generation=gen,expectedRevision=rev,expectedFileRevision=fileRev,newName="renamed.mp4"});
        var intent=Guid.NewGuid().ToString("N");await Api(owner,rename+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=intent});
        var ep=await Api(owner,execution+"/preview",new{intentRequestId=intent});
        await Api(owner,execution+"/confirm",new{intentRequestId=intent,previewId=ep.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        if(real&&!OperatingSystem.IsWindows())
        {
            using var denied=await owner.PostAsJsonAsync("/api/"+native+"/preview",new{intentRequestId=intent});
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var deniedRebind=await owner.PostAsJsonAsync("/api/"+successEndpoint+"/preview",new{intentRequestId=intent}))
                await Assert.That(deniedRebind.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(fixture.Calls).IsEqualTo(0);
            await Assert.That(File.ReadAllBytes(fixture.Source).SequenceEqual(bytes)&&!File.Exists(fixture.Target)).IsTrue();
            return;
        }
        var priorResolution=await Api(owner,resolution+"/preview",new{intentRequestId=intent});
        async Task<string> Preview()
        {
            var result=await Api(owner,native+"/preview",new{intentRequestId=intent});
            await Assert.That(result.GetProperty("syntheticFixtureOnly").GetBoolean()&&result.GetProperty("willRecordIrreversibleAttempt").GetBoolean()&&
                !result.GetProperty("writeGrant").GetBoolean()&&!result.GetProperty("pilotEnabled").GetBoolean()).IsTrue();
            return result.GetProperty("previewId").GetString()!;
        }
        object Confirmation(string preview,string req)=>new{intentRequestId=intent,previewId=preview,requestId=req};
        async Task<JsonElement> Confirm(string preview,string req,int code=200,HttpClient? client=null)=>
            await Api(client??owner,native+"/confirm",Confirmation(preview,req),code);
        async Task<MemoryStream> Backup()
        {
            var result=new MemoryStream();await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                .ExportAsync(result,null);result.Position=0;return result;
        }
        async Task Restore(MemoryStream archive,bool refuse)
        {
            archive.Position=0;await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            try
            {
                await new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate())
                    .RestoreAsync(archive,null,null);
                await Assert.That(refuse).IsFalse();
            }
            catch(BackupException ex)
            {
                await Assert.That(refuse).IsTrue();
                await Assert.That(ex.Message.StartsWith("Rename execution restore refused:",StringComparison.Ordinal)).IsTrue();
            }
        }
        var preview=await Preview();var request=Guid.NewGuid().ToString("N");
        await Api(other,native+"/preview",new{intentRequestId=intent},409);
        await Api(owner,native+"/preview",new{intentRequestId=intent,path=fixture.Source},400);
        await Confirm(preview,request,409,other);await Confirm(preview,request,409,second);
        File.WriteAllBytes(fixture.Target,bytes);await Confirm(preview,request,409);File.Delete(fixture.Target);
        await Assert.That(fixture.Calls).IsEqualTo(0);
        using var pending=await Backup();
        probe.Arm(AdditionalRenameExecutionLedger.NativeAttemptPrefix);await Confirm(preview,request,409);
        await Assert.That(probe.Faults).IsEqualTo(1);await Assert.That(fixture.Calls).IsEqualTo(0);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await AdditionalRenameExecutionLedger.NativeAttemptRows(db).CountAsync()).IsEqualTo(0);
        }
        fixture.VerifyCommitted=()=>
        {
            using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var audit=AdditionalRenameExecutionLedger.ReservedRows(db).Single();var nativeRow=AdditionalRenameExecutionLedger.NativeAttemptRows(db).Single();
            var parsed=AdditionalRenameExecutionLedger.ReadNativeAttempt(nativeRow,audit);
            if(parsed==null||!parsed.Value.Receipt.MayHaveAttempted||db.MediaRootPilots.Single().Enabled||
                !AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default).GetAwaiter().GetResult())
                throw new InvalidOperationException("attempt not durable before dispatch");
        };
        preview=await Preview();request=Guid.NewGuid().ToString("N");
        if(outcomeFault)probe.Arm(AdditionalRenameExecutionLedger.NativeOutcomePrefix);
        var response=await Confirm(preview,request);var receipt=response.GetProperty("receipt");
        await Assert.That(receipt.GetProperty("mayHaveAttempted").GetBoolean()&&receipt.GetProperty("requiresManualReview").GetBoolean()&&
            !receipt.GetProperty("writeGrant").GetBoolean()&&!receipt.GetProperty("pilotEnabled").GetBoolean()).IsTrue();
        await Assert.That(fixture.Calls==1&&fixture.DurableObserved).IsTrue();
        if(outcomeFault)await Assert.That(probe.Faults).IsEqualTo(2);
        else
        {
            var outcome=response.GetProperty("outcome");
            await Assert.That(outcome.GetProperty("observation").GetString()).IsEqualTo(real?"fixture_renamed":"fixture_rejected");
            await Assert.That(outcome.GetProperty("nativeCalled").GetBoolean()).IsEqualTo(real);
        }
        await Assert.That((await Confirm(preview,request)).GetProperty("replayed").GetBoolean()).IsTrue();
        await Confirm(preview,Guid.NewGuid().ToString("N"),409);
        await Api(owner,native+"/preview",new{intentRequestId=intent},409);
        await Api(owner,resolution+"/confirm",new{intentRequestId=intent,previewId=priorResolution.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        await Api(owner,resolution+"/preview",new{intentRequestId=intent},409);
        await Api(owner,pilot+"/preview",new{},409);await Api(owner,root+"/"+draft+"/reservation/preview",new{action="release"},409);
        var hist=await Api(owner,native+"/"+intent);await Assert.That(hist.GetProperty("historicalOnly").GetBoolean()&&!hist.GetRawText().Contains("/test/")).IsTrue();
        var oldHistory=await Api(owner,execution+"/"+intent);await Assert.That(oldHistory.GetProperty("nativeBoundaryPresentForRoot").GetBoolean()&&oldHistory.GetProperty("historicalOnly").GetBoolean()).IsTrue();
        using(var denied=await other.GetAsync("/api/"+native+"/"+intent))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
        string attemptInput,attemptResult;string? outcomeInput=null,outcomeResult=null;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var a=await AdditionalRenameExecutionLedger.ReservedRows(db).SingleAsync();var n=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleAsync();
            attemptInput=n.Input;attemptResult=n.Result;
            var observed=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).SingleOrDefaultAsync();
            await Assert.That(AdditionalRenameExecutionLedger.ReadNativeAttempt(n,a)!=null).IsTrue();
            await Assert.That(observed!=null).IsEqualTo(!outcomeFault);
            if(observed!=null)
            {
                await Assert.That(AdditionalRenameExecutionLedger.ReadNativeOutcome(observed,n,a)!=null).IsTrue();
                outcomeInput=observed.Input;outcomeResult=observed.Result;
            }
            var old=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
            await Assert.That(old.Path=="/test/extra/Additional/movie.mp4"&&old.Revision==fileRev&&old.SourceRootGeneration==gen).IsTrue();
        }
        using var current=await Backup();await Restore(pending,true);
        // If a result exists, a damaged result in an archive cannot be treated
        // as a missing harmless observation; roll back the entire restore.
        if(outcomeResult!=null)
        {
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var resultId=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==resultId).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
            }
            using var corrupted=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var resultId=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==resultId).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,outcomeResult));
            }
            await Restore(corrupted,true);
        }
        await Restore(current,false);
        if(real||outcomeFault)await Api(owner,reconciliation+"/preview",new{intentRequestId=intent},409);
        if(OperatingSystem.IsWindows()&&(!real||outcomeFault))await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent},409);
        string? reconciliationPreview=null,reconciliationRequest=null,reconciliationInput=null,reconciliationResult=null;
        if(reconcile)
        {
            await Api(other,reconciliation+"/preview",new{intentRequestId=intent},409);
            await Api(owner,reconciliation+"/preview",new{intentRequestId=intent,extra=true},400);
            var rp=await Api(owner,reconciliation+"/preview",new{intentRequestId=intent});
            await Assert.That(rp.GetProperty("willReconcileRejected").GetBoolean()&&rp.GetProperty("historicalAttemptRecorded").GetBoolean()&&
                !rp.GetProperty("nativeCalled").GetBoolean()&&!rp.GetProperty("writeGrant").GetBoolean()&&
                !rp.GetProperty("pilotEnabled").GetBoolean()&&rp.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            reconciliationPreview=rp.GetProperty("previewId").GetString()!;reconciliationRequest=Guid.NewGuid().ToString("N");
            object ReconcileCommand()=>Confirmation(reconciliationPreview!,reconciliationRequest!);
            await Api(other,reconciliation+"/confirm",ReconcileCommand(),409);
            if(changedSource)
            {
                var changed=bytes.ToArray();changed[^1]^=1;
                await Task.Delay(30);File.WriteAllBytes(fixture.Source,changed);File.SetLastWriteTimeUtc(fixture.Source,stamp);
                await Api(owner,reconciliation+"/confirm",ReconcileCommand(),409);
                await Api(owner,reconciliation+"/preview",new{intentRequestId=intent},409);
                await Api(owner,pilot+"/preview",new{},409);
                await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
                await using var changedScope=factory.Services.CreateAsyncScope();var changedDb=changedScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await AdditionalRenameExecutionLedger.RejectedReconciliationRows(changedDb).CountAsync()).IsEqualTo(0);
                await Assert.That(fixture.Calls==1&&File.ReadAllBytes(fixture.Source).SequenceEqual(changed)&&!File.Exists(fixture.Target)).IsTrue();
                return;
            }
            await Api(second,reconciliation+"/confirm",ReconcileCommand(),409);
            File.WriteAllBytes(fixture.Target,bytes);await Api(owner,reconciliation+"/confirm",ReconcileCommand(),409);File.Delete(fixture.Target);
            probe.Arm(AdditionalRenameExecutionLedger.RejectedReconciliationPrefix);
            await Api(owner,reconciliation+"/confirm",ReconcileCommand(),409);
            await Assert.That(probe.Faults).IsEqualTo(2);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).CountAsync()).IsEqualTo(0);
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default)).IsTrue();
            }
            rp=await Api(owner,reconciliation+"/preview",new{intentRequestId=intent});
            reconciliationPreview=rp.GetProperty("previewId").GetString()!;reconciliationRequest=Guid.NewGuid().ToString("N");
            var rr=await Api(owner,reconciliation+"/confirm",ReconcileCommand());var receipt2=rr.GetProperty("receipt");
            await Assert.That(receipt2.GetProperty("state").GetString()).IsEqualTo("reconciled_rejected");
            await Assert.That(receipt2.GetProperty("historicalAttemptRecorded").GetBoolean()&&
                !receipt2.GetProperty("nativeCalled").GetBoolean()&&!receipt2.GetProperty("writeGrant").GetBoolean()&&
                !receipt2.GetProperty("requiresManualReview").GetBoolean()&&!receipt2.GetProperty("pilotEnabled").GetBoolean()&&
                receipt2.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            await Assert.That((await Api(owner,reconciliation+"/confirm",ReconcileCommand())).GetProperty("replayed").GetBoolean()).IsTrue();
            await Api(owner,reconciliation+"/confirm",Confirmation(reconciliationPreview,Guid.NewGuid().ToString("N")),409);
            await Api(owner,reconciliation+"/preview",new{intentRequestId=intent},409);
            await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
            await Api(owner,pilot+"/files?generation="+gen,code:409);
            using(var denied=await other.GetAsync("/api/"+reconciliation+"/"+intent))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var a=await AdditionalRenameExecutionLedger.ReservedRows(db).SingleAsync();
                var n=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleAsync();
                var o=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).SingleAsync();
                var c=await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).SingleAsync();
                reconciliationInput=c.Input;reconciliationResult=c.Result;
                await Assert.That(AdditionalRenameExecutionLedger.ReadRejectedReconciliation(c,o,n,a)!=null).IsTrue();
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksLibraryAsync(db,id,default)).IsFalse();
                var old=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
                await Assert.That(old.Path=="/test/extra/Additional/movie.mp4"&&old.Revision==fileRev&&old.SourceRootGeneration==gen).IsTrue();
            }
            await Restore(current,true);
            using var reconciledBackup=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var c=await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==c).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default)).IsTrue();
            }
            using var corruptedReconciliation=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var c=await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==c).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,reconciliationResult!));
            }
            await Restore(corruptedReconciliation,true);await Restore(reconciledBackup,false);
        }
        string? successPreview=null,successRequest=null,successInput=null,successResult=null;
        if(successReconcile)
        {
            await Api(other,successEndpoint+"/preview",new{intentRequestId=intent},409);
            await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent,extra=true},400);
            var sp=await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent});
            await Assert.That(sp.GetProperty("willReconcileRenamed").GetBoolean()&&sp.GetProperty("historicalAttemptRecorded").GetBoolean()&&
                sp.GetProperty("nativeCalled").GetBoolean()&&sp.GetProperty("catalogRebindOnly").GetBoolean()&&
                !sp.GetProperty("writeGrant").GetBoolean()&&!sp.GetProperty("pilotEnabled").GetBoolean()&&sp.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            successPreview=sp.GetProperty("previewId").GetString()!;successRequest=Guid.NewGuid().ToString("N");
            object SuccessCommand()=>Confirmation(successPreview!,successRequest!);
            await Api(other,successEndpoint+"/confirm",SuccessCommand(),409);
            await Api(second,successEndpoint+"/confirm",SuccessCommand(),409);
            if(changedTarget)
            {
                var changed=bytes.ToArray();changed[^1]^=1;await Task.Delay(30);File.WriteAllBytes(fixture.Target,changed);
                File.SetLastWriteTimeUtc(fixture.Target,stamp);
                await Api(owner,successEndpoint+"/confirm",SuccessCommand(),409);
                await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent},409);
                await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("review_required");
                await using var changedScope=factory.Services.CreateAsyncScope();var changedDb=changedScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(changedDb).CountAsync()).IsEqualTo(0);
                await Assert.That(fixture.Calls==1&&!File.Exists(fixture.Source)&&File.ReadAllBytes(fixture.Target).SequenceEqual(changed)).IsTrue();
                return;
            }
            var sidecar=Path.Combine(Path.GetDirectoryName(fixture.Target)!,"renamed.srt");
            File.WriteAllText(sidecar,"synthetic");await Api(owner,successEndpoint+"/confirm",SuccessCommand(),409);File.Delete(sidecar);
            File.WriteAllBytes(fixture.Source,bytes);await Api(owner,successEndpoint+"/confirm",SuccessCommand(),409);File.Delete(fixture.Source);
            // A conflicting stored reference may not be silently rewritten.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                db.Set<MediaOperation>().Add(new(){LibraryId=id,FileId=file,Kind="synthetic",Source="/test/extra/Additional/movie.mp4",State="completed"});
                await db.SaveChangesAsync();
            }
            await Api(owner,successEndpoint+"/confirm",SuccessCommand(),409);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.Set<MediaOperation>().Where(r=>r.LibraryId==id&&r.Kind=="synthetic").ExecuteDeleteAsync();
            }
            probe.Arm(AdditionalRenameExecutionLedger.SuccessfulReconciliationPrefix);
            await Api(owner,successEndpoint+"/confirm",SuccessCommand(),409);
            await Assert.That(probe.Faults).IsEqualTo(2);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).CountAsync()).IsEqualTo(0);
                var old=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
                var pilotFile=await db.MediaRootPilotFiles.SingleAsync(e=>e.DraftId==draft);
                await Assert.That(old.Path=="/test/extra/Additional/movie.mp4"&&old.Revision==fileRev&&pilotFile.RelativePath=="Additional/movie.mp4").IsTrue();
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default)).IsTrue();
            }
            sp=await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent});
            successPreview=sp.GetProperty("previewId").GetString()!;successRequest=Guid.NewGuid().ToString("N");
            var rr=await Api(owner,successEndpoint+"/confirm",SuccessCommand());var rs=rr.GetProperty("receipt");
            await Assert.That(rs.GetProperty("state").GetString()).IsEqualTo("reconciled_renamed");
            await Assert.That(rs.GetProperty("catalogRebound").GetBoolean()&&rs.GetProperty("nativeCalled").GetBoolean()&&
                !rs.GetProperty("writeGrant").GetBoolean()&&!rs.GetProperty("requiresManualReview").GetBoolean()&&
                !rs.GetProperty("pilotEnabled").GetBoolean()&&rs.GetProperty("requiresFreshIndex").GetBoolean()).IsTrue();
            await Assert.That((await Api(owner,successEndpoint+"/confirm",SuccessCommand())).GetProperty("replayed").GetBoolean()).IsTrue();
            await Api(owner,successEndpoint+"/confirm",Confirmation(successPreview,Guid.NewGuid().ToString("N")),409);
            await Api(owner,successEndpoint+"/preview",new{intentRequestId=intent},409);
            await Api(owner,resolution+"/preview",new{intentRequestId=intent},409);
            await Api(owner,reconciliation+"/preview",new{intentRequestId=intent},409);
            await Assert.That((await Api(owner,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
            await Api(owner,pilot+"/files?generation="+gen,code:409);
            using(var denied=await other.GetAsync("/api/"+successEndpoint+"/"+intent))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var a=await AdditionalRenameExecutionLedger.ReservedRows(db).SingleAsync();
                var n=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleAsync();
                var o=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).SingleAsync();
                var c=await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).SingleAsync();
                successInput=c.Input;successResult=c.Result;
                await Assert.That(AdditionalRenameExecutionLedger.ReadSuccessfulReconciliation(c,o,n,a)!=null).IsTrue();
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksLibraryAsync(db,id,default)).IsFalse();
                var bound=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
                var boundItem=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.Id==item);
                var pilotFile=await db.MediaRootPilotFiles.SingleAsync(e=>e.DraftId==draft);
                await Assert.That(bound.ItemId==item&&bound.Path=="/test/extra/Additional/renamed.mp4"&&bound.Revision==fileRev+1&&
                    bound.SourceRootGeneration==gen&&boundItem.DirectoryPath=="/test/extra/Additional"&&boundItem.Revision==rev&&
                    pilotFile.RelativePath=="Additional/renamed.mp4"&&pilotFile.Ordinal==1).IsTrue();
                await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.ItemId==item&&s.Favorite&&s.ProgressSeconds==9)).IsTrue();
                await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.FileId==file&&s.ItemId==item&&s.PositionSeconds==9)).IsTrue();
            }
            await Restore(current,true);
            using var successfulBackup=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==file).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Path,"/test/extra/Additional/movie.mp4"));
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default)).IsTrue();
            }
            using var corruptedCatalog=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==file).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Path,"/test/extra/Additional/renamed.mp4"));
            }
            await Restore(corruptedCatalog,true);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var c=await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==c).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,"{}"));
                await Assert.That(await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draft,default)).IsTrue();
            }
            using var corruptedSuccess=await Backup();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var c=await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).Select(r=>r.Id).SingleAsync();
                await db.Set<MediaDecision>().Where(r=>r.Id==c).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Result,successResult!));
            }
            await Restore(corruptedSuccess,true);await Restore(successfulBackup,false);
        }
        await using var restarted=await factory.RestartFixtureAsync();
        restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var reopened=restarted.CreateClient();await Login(reopened,"attemptOwner",pass);
        await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo(reconcile||successReconcile?"disabled":"review_required");
        await Assert.That((await Api(reopened,native+"/confirm",Confirmation(preview,request))).GetProperty("replayed").GetBoolean()).IsTrue();
        if(reconcile)
        {
            var rr=await Api(reopened,reconciliation+"/"+intent);
            await Assert.That(rr.GetProperty("historicalOnly").GetBoolean()&&!rr.GetRawText().Contains("/test/")).IsTrue();
            await Assert.That((await Api(reopened,reconciliation+"/confirm",Confirmation(reconciliationPreview!,reconciliationRequest!))).GetProperty("replayed").GetBoolean()).IsTrue();
            var p2=await Api(reopened,pilot+"/preview",new{syncCanonical=false});
            var activation=await Api(reopened,pilot+"/confirm",new{previewId=p2.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var gen2=activation.GetProperty("generation").GetString()!;
            await Assert.That(gen2!=gen).IsTrue();await Api(reopened,pilot+"/canonical",new{generation=gen2});
            await using(var scope=restarted.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var old=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
                var oldItem=await db.MediaItems.IgnoreQueryFilters().SingleAsync(f=>f.Id==item);
                await Assert.That(old.ItemId==item&&old.Path=="/test/extra/Additional/movie.mp4"&&old.SourceRootGeneration==gen2).IsTrue();
                rev=oldItem.Revision;fileRev=old.Revision;
                var c=await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).SingleAsync();
                await Assert.That(c.Input==reconciliationInput&&c.Result==reconciliationResult).IsTrue();
            }
            // Historical native evidence must not lock a later independent
            // unattempted intent, but the original attempted intent cannot use C3A.
            var p3=await Api(reopened,rename+"/preview",new{generation=gen2,expectedRevision=rev,expectedFileRevision=fileRev,newName="later.mp4"});
            var intent3=Guid.NewGuid().ToString("N");
            await Api(reopened,rename+"/confirm",new{previewId=p3.GetProperty("previewId").GetString(),requestId=intent3});
            var q3=await Api(reopened,execution+"/preview",new{intentRequestId=intent3});
            await Api(reopened,execution+"/confirm",new{intentRequestId=intent3,previewId=q3.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var r3=await Api(reopened,resolution+"/preview",new{intentRequestId=intent3});
            await Api(reopened,resolution+"/confirm",new{intentRequestId=intent3,previewId=r3.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
            await using var laterScope=restarted.Services.CreateAsyncScope();var laterDb=laterScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            using var mixed=new MemoryStream();var backup=new FullBackupService(laterDb,new DatabaseConfig{Type=laterDb.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate());
            await backup.ExportAsync(mixed,null);mixed.Position=0;await backup.RestoreAsync(mixed,null,null);
        }
        if(successReconcile)
        {
            var rr=await Api(reopened,successEndpoint+"/"+intent);
            await Assert.That(rr.GetProperty("historicalOnly").GetBoolean()&&!rr.GetRawText().Contains("/test/")).IsTrue();
            await Assert.That((await Api(reopened,successEndpoint+"/confirm",Confirmation(successPreview!,successRequest!))).GetProperty("replayed").GetBoolean()).IsTrue();
            var p2=await Api(reopened,pilot+"/preview",new{syncCanonical=false});
            var activation=await Api(reopened,pilot+"/confirm",new{previewId=p2.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var gen2=activation.GetProperty("generation").GetString()!;
            await Assert.That(gen2!=gen).IsTrue();await Api(reopened,pilot+"/canonical",new{generation=gen2});
            await using(var scope=restarted.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var bound=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==file);
                var boundItem=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.Id==item);
                await Assert.That(bound.ItemId==item&&bound.Path=="/test/extra/Additional/renamed.mp4"&&bound.SourceRootGeneration==gen2&&
                    boundItem.SourceRootGeneration==gen2&&bound.Revision==fileRev+1).IsTrue();
                var c=await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).SingleAsync();
                await Assert.That(c.Input==successInput&&c.Result==successResult).IsTrue();
                await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.ItemId==item&&s.Favorite&&s.ProgressSeconds==9)).IsTrue();
                await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.FileId==file&&s.PositionSeconds==9)).IsTrue();
                using var mixed=new MemoryStream();var backup=new FullBackupService(db,new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"},new BackupMaintenanceGate());
                await backup.ExportAsync(mixed,null);mixed.Position=0;await backup.RestoreAsync(mixed,null,null);
            }
            await Assert.That((await Api(reopened,pilot)).GetProperty("status").GetString()).IsEqualTo("disabled");
        }
        await Api(reopened,resolution+"/preview",new{intentRequestId=intent},409);
        await Assert.That(fixture.Calls).IsEqualTo(1);
        await using(var scope=restarted.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var n=await AdditionalRenameExecutionLedger.NativeAttemptRows(db).SingleAsync();
            var o=await AdditionalRenameExecutionLedger.NativeOutcomeRows(db).SingleOrDefaultAsync();
            await Assert.That(n.Input==attemptInput&&n.Result==attemptResult).IsTrue();
            await Assert.That(o?.Input==outcomeInput&&o?.Result==outcomeResult).IsTrue();
        }
        var physical=real?fixture.Target:fixture.Source;
        await Assert.That(File.Exists(physical)&&File.ReadAllBytes(physical).SequenceEqual(bytes)&&File.GetLastWriteTimeUtc(physical)==stamp&&
            !File.Exists(real?fixture.Source:fixture.Target)).IsTrue();
    }

    [Test]
    public async Task Native_Attempt_Default_Gate_And_Missing_Fixture_Deny_Execution()
    {
        const string endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/files/1/rename/execution/native-attempt";
        async Task Check(bool forceWithoutFixture)
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
            {
                s.AddSingleton(new AdditionalRootRenameRuntime(true));s.AddSingleton(new AdditionalRootRenameExecutionRuntime(true));
                if(forceWithoutFixture)s.AddSingleton(new AdditionalRootNativeAttemptRuntime(true,null));
            });
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
            var name=forceWithoutFixture?"noNativeFixtureForced":"noNativeFixtureDefault";var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync(name,pass);await Login(owner,name,pass);
            using(var denied=await owner.PostAsJsonAsync(endpoint+"/preview",new{intentRequestId=Guid.NewGuid().ToString("N")}))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var reconciliationEndpoint=endpoint.Replace("native-attempt","rejected-reconciliation",StringComparison.Ordinal);
            using(var denied=await owner.PostAsJsonAsync(reconciliationEndpoint+"/preview",new{intentRequestId=Guid.NewGuid().ToString("N")}))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var successEndpoint=endpoint.Replace("native-attempt","successful-reconciliation",StringComparison.Ordinal);
            using(var denied=await owner.PostAsJsonAsync(successEndpoint+"/preview",new{intentRequestId=Guid.NewGuid().ToString("N")}))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            if(!forceWithoutFixture)
            {
                using var denied=await owner.GetAsync(endpoint+"/"+Guid.NewGuid());await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
        }
        await Check(false);await Check(true);
    }
    [Test]
    public async Task Rename_Resolution_Default_Gate_Independent_Of_Execution()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
        {
            s.AddSingleton(new AdditionalRootRenameRuntime(true));s.AddSingleton(new AdditionalRootRenameExecutionRuntime(true));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("noResolutionGate",pass);await Login(owner,"noResolutionGate",pass);
        var endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/files/1/rename/execution/resolution";
        using(var preview=await owner.PostAsJsonAsync(endpoint+"/preview",new{intentRequestId=Guid.NewGuid().ToString("N")}))
            await Assert.That(preview.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var history=await owner.GetAsync(endpoint+"/"+Guid.NewGuid()))await Assert.That(history.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Rename_Execution_Default_Gate_Independent_From_Preparation_And_Publication()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new AdditionalRootRenameRuntime(true)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("noExecutionGate",pass);await Login(owner,"noExecutionGate",pass);
        var endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/files/1/rename/execution";
        using(var response=await owner.GetAsync(endpoint+"/"+Guid.NewGuid()))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Additional_Root_Rename_Default_Gate_Independent_From_Metadata_And_Publication()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new AdditionalRootMetadataRuntime(true)));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("noRenameGate",pass);await Login(owner,"noRenameGate",pass);
        var endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/files/1/rename";
        using(var response=await owner.GetAsync(endpoint))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.GetAsync(endpoint+"/intents/"+Guid.NewGuid()))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.GetAsync(endpoint+"/intents"))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Additional_Root_Metadata_Default_Gate_Independent_From_Publication()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var owner=factory.CreateClient();
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("noMetadataGate",pass);await Login(owner,"noMetadataGate",pass);
        var endpoint="/api/media/manage/library/libraries/1/roots/1/canonical/items/1/metadata";
        using(var response=await owner.GetAsync(endpoint))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/preview",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var response=await owner.PostAsJsonAsync(endpoint+"/confirm",new{}))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Production_Default_Does_Not_Activate_Stored_Publication()
    {
        await using var factory=new TestWebAppFactory();
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();await factory.WriteFileAsync("primary/one.mp4",[1,2,3]);
        await factory.WriteFileAsync("primary/one-poster.png",[137,80,78,71,13,10,26,10]);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("defaultOwner",pass);await Login(owner,"defaultOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary");
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="restricted",visibility="private",review="rejected"});
        long actor;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="defaultOwner").Select(u=>u.Id).SingleAsync();
            await Assert.That(scope.ServiceProvider.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled).IsFalse();
        }
        await Freeze(factory,owner,id,1,actor);
        using(var endpoint=await owner.GetAsync("/api/"+grade+"/publication"))
            await Assert.That(endpoint.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var endpoint=await owner.PostAsJsonAsync("/api/"+grade+"/publication/republish/preview",new{}))
            await Assert.That(endpoint.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var endpoint=await owner.PostAsJsonAsync("/api/"+grade+"/publication/republish/confirm",new{}))
            await Assert.That(endpoint.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var list=await Api(guest,"media/items?library_id="+id);
        await Assert.That(list.GetProperty("total").GetInt32()).IsEqualTo(1);
        var legacyItem=list.GetProperty("content")[0];
        await Assert.That(legacyItem.TryGetProperty("poster_available",out _)).IsFalse();
        await Assert.That(legacyItem.TryGetProperty("content_protected",out _)).IsFalse();
        await Assert.That(legacyItem.TryGetProperty("published_subtitles_available",out _)).IsFalse();
        await Assert.That(legacyItem.TryGetProperty("published_danmaku_available",out _)).IsFalse();
        var item=legacyItem.GetProperty("id").GetInt64();
        var file=(await Api(owner,"media/items/"+item+"/files"))[0].GetProperty("id").GetInt64();
        using(var denied=await owner.PostAsJsonAsync("/api/media/playback/protected/direct",new{itemId=item,fileId=file}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var denied=await owner.PostAsJsonAsync("/api/media/playback/protected/transcode",new{itemId=item,fileId=file}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var denied=await owner.PostAsJsonAsync("/api/media/playback/protected/hls",new{itemId=item,fileId=file}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var legacyFile=(await Api(owner,"media/items/"+item+"/files"))[0];
        await Assert.That(legacyFile.TryGetProperty("published_transcode_available",out _)).IsFalse();
        await Assert.That(legacyFile.TryGetProperty("published_hls_available",out _)).IsFalse();
        using(var image=await guest.GetAsync("/api/media/items/"+item+"/image"))
        {
            await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await image.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(8);
        }
        using var response=await guest.GetAsync("/api/media/items/"+item+"/stream?file="+Uri.EscapeDataString("/test/primary/one.mp4"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Empty_Publication_Migrates_And_Repairs_Missing_Tables()
    {
        await using var factory=new TestWebAppFactory();
        using var client=factory.CreateClient();await factory.SeedStorageAsync();
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyProjection",StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(prior);
        await Assert.That(await DbInitializer.TableExistsAsync(db,"x_media_content_publications",db.Database.IsNpgsql(),default)).IsFalse();
        await db.Database.MigrateAsync();
        await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(0);
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_publication_states";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_publication_histories";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_large_playback_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_transport_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_sprite_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_person_artwork_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_sidecar_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_artwork_manifests";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_published_rows";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_publications";""");
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await Assert.That(await db.MediaContentPublicationStates.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentPublicationHistories.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentPublishedRows.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentArtworkManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentSidecarManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentPersonArtworkManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentSpriteManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentTransportManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentLargePlaybackManifests.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Storages.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Experimental_Jellyfin_Mixed_Legacy_Only_Real_Kestrel_And_DeviceRevocation()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>s.AddSingleton(new GlobalTokenEpoch(null)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();using var anonymous=factory.CreateClient();
            await Assert.That(web.BaseAddress!.IsLoopback&&web.BaseAddress.Port!=5244).IsTrue();
            await factory.SeedStorageAsync();
            await factory.WriteFileAsync("primary/Protected/protected.mp4",[91,92,93,94]);
            await factory.WriteFileAsync("primary/Protected/secret.png",[91,92,93,94]);
            await factory.WriteFileAsync("legacy/One/first.mp4",[11,12,13,14]);
            await factory.WriteFileAsync("legacy/One/first.srt",System.Text.Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:01,000\nlegacy"));
            await factory.WriteFileAsync("legacy/Two/second.mp4",[21,22,23,24]);
            await factory.WriteFileAsync("legacy/Two/cover.png",[31,32,33,34]);
            // A real long HTTP response demonstrates the reader permit survives
            // endpoint filter return rather than releasing before IResult sends.
            var longBytes=new byte[16*1024*1024];longBytes[0]=41;
            await factory.WriteFileAsync("legacy/Long/long.mp4",longBytes);
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("jellyLegacy",pass);
            await Login(web,"jellyLegacy",pass);
            var protectedLib=await CreateAndScan(web,"/test/primary");
            var legacyLib=await CreateAndScan(web,"/test/legacy");
            long actor,aliasLib;
            Dictionary<string,(long Item,long File)> entries;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var mount=scope.ServiceProvider.GetRequiredService<MountService>();
                actor=await db.Users.Where(u=>u.Username=="jellyLegacy").Select(u=>u.Id).SingleAsync();
                var aliasStorage=new Storage{MountPath="/alias",Driver="Local",
                    Addition=JsonSerializer.Serialize(new{root_folder_path=factory.ResolvePath("primary")}),
                    CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow};
                db.Storages.Add(aliasStorage);await db.SaveChangesAsync();await mount.LoadAsync(aliasStorage);
                var aliasLibrary=new MediaLibrary{Name="AliasSentinel",Path="/alias",Type=MediaLibraryType.Movie,CreatedBy=actor};
                db.MediaLibraries.Add(aliasLibrary);await db.SaveChangesAsync();aliasLib=aliasLibrary.Id;
                var aliasItem=new MediaItem{LibraryId=aliasLib,Type=MediaLibraryType.Movie,Title="AliasSentinel",DirectoryPath="/alias/Protected"};
                db.MediaItems.Add(aliasItem);await db.SaveChangesAsync();
                db.MediaFiles.Add(new MediaFile{ItemId=aliasItem.Id,Path="/alias/Protected/protected.mp4",Size=4,Availability=MediaAvailability.Available});
                await db.SaveChangesAsync();
                var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync();
                entries=files.ToDictionary(f=>f.Path,f=>(f.ItemId,f.Id));
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==entries["/test/legacy/One/first.mp4"].Item)
                    .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,"/test/primary/Protected/secret.png"));
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==entries["/test/legacy/Two/second.mp4"].Item)
                    .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,"/test/legacy/Two/cover.png"));
            }
            string Id(char type,long value)=>type+value.ToString("x31");
            var protectedEntry=entries["/test/primary/Protected/protected.mp4"];
            var first=entries["/test/legacy/One/first.mp4"];
            var second=entries["/test/legacy/Two/second.mp4"];
            var longEntry=entries["/test/legacy/Long/long.mp4"];
            var alias=entries["/alias/Protected/protected.mp4"];
            string p=Id('c',protectedEntry.Item),pf=Id('d',protectedEntry.File),a=Id('c',alias.Item),af=Id('d',alias.File);
            string l=Id('c',first.Item),lf=Id('d',first.File),l2=Id('c',second.Item),lf2=Id('d',second.File);
            async Task DeviceLogin()
            {
                using var resp=await anonymous.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="jellyLegacy",Pw=pass});
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var login=await resp.Content.ReadFromJsonAsync<JsonElement>();
                device.DefaultRequestHeaders.Remove("X-Emby-Token");
                device.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",login.GetProperty("AccessToken").GetString());
            }
            async Task<JsonElement> Get(string path)
            {
                using var resp=await device.GetAsync("/jellyfin"+path);
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return await resp.Content.ReadFromJsonAsync<JsonElement>();
            }
            async Task Status(string path,HttpStatusCode code,HttpMethod? method=null,object? body=null)
            {
                using var req=new HttpRequestMessage(method??HttpMethod.Get,"/jellyfin"+path);
                if(body!=null)req.Content=JsonContent.Create(body);
                using var response=await device.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(code);
            }
            await DeviceLogin();
            var before=await Get("/UserViews");
            await Assert.That(before.GetProperty("Items").EnumerateArray().Any(i=>i.GetProperty("Id").GetString()==Id('b',protectedLib))).IsTrue();
            var grade="media/manage/content-grade/libraries/"+protectedLib;
            await Save(web,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Freeze(factory,web,protectedLib,1,actor);
            using(var publicPing=await anonymous.GetAsync("/jellyfin/System/Info/Public"))
                await Assert.That(publicPing.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using(var notLoggedIn=await anonymous.GetAsync("/jellyfin/UserViews"))
                await Assert.That(notLoggedIn.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            var views=await Get("/UserViews");
            var viewIds=views.GetProperty("Items").EnumerateArray().Select(i=>i.GetProperty("Id").GetString()).ToArray();
            await Assert.That(viewIds.SequenceEqual(new[]{Id('b',legacyLib)})).IsTrue();
            var list=await Get("/Items?Recursive=true&StartIndex=0&Limit=1");
            await Assert.That(list.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(3);
            await Assert.That(list.GetProperty("Items").GetArrayLength()).IsEqualTo(1);
            var all=await Get("/Items?Recursive=true&StartIndex=0&Limit=50");
            var ids=all.GetProperty("Items").EnumerateArray().Select(i=>i.GetProperty("Id").GetString()).ToArray();
            await Assert.That(ids.Contains(l)&&ids.Contains(l2)&&!ids.Contains(p)&&!ids.Contains(a)).IsTrue();
            await Status("/Items?ParentId="+Id('b',protectedLib),HttpStatusCode.NotFound);
            await Status("/Items?ParentId="+Id('b',aliasLib),HttpStatusCode.NotFound);
            foreach(var guess in new[]{p,pf,a,af})
            {
                await Status("/Items/"+guess,HttpStatusCode.NotFound);
                await Status("/Items/"+guess+"/PlaybackInfo",HttpStatusCode.NotFound);
                await Status("/Items/"+guess+"/Images/Primary",HttpStatusCode.NotFound);
                await Status("/Videos/"+guess+"/stream",HttpStatusCode.NotFound);
                await Status("/Videos/"+guess+"/main.m3u8",HttpStatusCode.NotFound);
                await Status("/Videos/"+guess+"/Subtitles/0/Stream.srt",HttpStatusCode.NotFound);
                await Status("/UserFavoriteItems/"+guess,HttpStatusCode.NotFound,HttpMethod.Post);
                await Status("/UserPlayedItems/"+guess,HttpStatusCode.NotFound,HttpMethod.Post);
            }
            // Neither a guessed protected/alias parent nor a different legacy file
            // can borrow an independently accessible MediaSourceId.
            foreach(var pair in new[]{(p,lf),(l,pf),(a,lf),(l,af),(l,lf2),(lf,lf2),("bad-id",lf)})
                await Status("/Videos/"+pair.Item1+"/stream?MediaSourceId="+pair.Item2,HttpStatusCode.NotFound);
            await Status("/Items/"+l+"/PlaybackInfo?MediaSourceId="+lf,HttpStatusCode.NotFound,HttpMethod.Post,new{MediaSourceId=pf});
            await Status("/Videos/"+l+"/"+lf+"/Subtitles/0/Stream.srt?MediaSourceId="+pf,HttpStatusCode.NotFound);
            await Status("/UserViews?api_key="+new string('a',64),HttpStatusCode.Unauthorized);
            await Status("/Items/"+l+"/Images/Primary",HttpStatusCode.NotFound);
            await Status("/Sessions/Playing/Progress",HttpStatusCode.NotFound,HttpMethod.Post,new{ItemId=p,MediaSourceId=pf,PositionTicks=100000000L});
            await Status("/Sessions/Playing/Progress",HttpStatusCode.NotFound,HttpMethod.Post,new{ItemId=l,MediaSourceId=pf,PositionTicks=100000000L});
            await Status("/Users/"+Id('a',actor+10000)+"/Items",HttpStatusCode.NotFound);

            NativeSourceVersion? native;
            using(var handle=File.OpenHandle(factory.ResolvePath("legacy/One/first.mp4"),FileMode.Open,FileAccess.Read,FileShare.Read))
                native=NativeSourceVersionReader.Capture(handle);
            if(native!=null)
            {
                var info=await Get("/Items/"+l+"/PlaybackInfo?MediaSourceId="+lf);
                var source=info.GetProperty("MediaSources")[0];
                await Assert.That(source.GetProperty("Id").GetString()).IsEqualTo(lf);
                await Assert.That(source.GetProperty("SupportsTranscoding").GetBoolean()).IsFalse();
                await Assert.That(source.GetProperty("TranscodingUrl").ValueKind==JsonValueKind.Null).IsTrue();
                using(var req=new HttpRequestMessage(HttpMethod.Get,"/jellyfin/Videos/"+l+"/stream?MediaSourceId="+lf))
                {
                    req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
                    using var range=await device.SendAsync(req);
                    await Assert.That(range.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                    await Assert.That((await range.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{11,12})).IsTrue();
                    await Assert.That(range.Headers.CacheControl!.NoStore).IsTrue();
                }
                using(var head=await device.SendAsync(new HttpRequestMessage(HttpMethod.Head,"/jellyfin/Videos/"+lf+"/stream")))
                {
                    await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That(head.Content.Headers.ContentLength).IsEqualTo(4L);
                }
                using(var image=await device.GetAsync("/jellyfin/Items/"+l2+"/Images/Primary"))
                {
                    await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That((await image.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{31,32,33,34})).IsTrue();
                }
                var subtitle=source.GetProperty("MediaStreams").EnumerateArray().Single(s=>s.GetProperty("Type").GetString()=="Subtitle");
                var index=subtitle.GetProperty("Index").GetInt32();
                using(var sub=await device.GetAsync("/jellyfin/Videos/"+l+"/"+lf+"/Subtitles/"+index+"/Stream.srt"))
                {
                    await Assert.That(sub.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That((await sub.Content.ReadAsStringAsync()).Contains("legacy")).IsTrue();
                }
                await Status("/Videos/"+l+"/main.m3u8",HttpStatusCode.UnsupportedMediaType);
                await Status("/UserFavoriteItems/"+l,HttpStatusCode.OK,HttpMethod.Post);
                await Status("/Sessions/Playing/Progress",HttpStatusCode.NoContent,HttpMethod.Post,new{ItemId=l,MediaSourceId=lf,PositionTicks=100000000L});
                using(var response=await device.GetAsync("/jellyfin/Videos/"+Id('d',longEntry.File)+"/stream",HttpCompletionOption.ResponseHeadersRead))
                {
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await using var scope=factory.Services.CreateAsyncScope();
                    var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                    using var writer=OpenList.Media.Services.MediaRootOwnershipLease.TryWrite(db);
                    await Assert.That(writer==null).IsTrue();
                }
            }
            else
            {
                await Assert.That(Environment.GetEnvironmentVariable("OPENLIST_NATIVE_VERSION_STRICT")!="1").IsTrue();
                await Status("/Videos/"+l+"/stream",HttpStatusCode.NotFound);
            }
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.ItemId==protectedEntry.Item||s.ItemId==alias.Item)).IsFalse();
                await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.FileId==protectedEntry.File||s.FileId==alias.File)).IsFalse();
            }
            factory.Services.GetRequiredService<UserTokenCutoffRegistry>().InvalidateUser(actor,DateTimeOffset.UtcNow);
            await Status("/UserViews",HttpStatusCode.Unauthorized);
            await Task.Delay(1100);
            await DeviceLogin();
            await Status("/UserViews",HttpStatusCode.OK);
            factory.Services.GetRequiredService<GlobalTokenEpoch>().InvalidateAll(DateTimeOffset.UtcNow);
            await Status("/UserViews",HttpStatusCode.Unauthorized);
            await Task.Delay(1100);
            await DeviceLogin();
            await Status("/UserViews",HttpStatusCode.OK);
            // A changed publication root cannot fall through to the ordinary client.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaLibraries.Where(b=>b.Id==protectedLib).ExecuteUpdateAsync(s=>s.SetProperty(b=>b.RootVersion,b=>b.RootVersion+1));
            }
            await Status("/UserViews",HttpStatusCode.ServiceUnavailable);
            using(var publicPing=await anonymous.GetAsync("/jellyfin/System/Ping"))
                await Assert.That(publicPing.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }


    [Test]
    public async Task Experimental_Protected_Jellyfin_Pair_Exact_Session_Catalog_And_Revocation_Real_Kestrel()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new GlobalTokenEpoch(null)).AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var outsider=factory.CreateClient();
            using var device=factory.CreateClient();using var secondDevice=factory.CreateClient();using var anon=factory.CreateClient();
            await Assert.That(web.BaseAddress!.Port!=5244&&web.BaseAddress.IsLoopback).IsTrue();
            await factory.SeedStorageAsync();
            await factory.WriteFileAsync("published/One/one.mp4",[11,12,13,14]);
            await factory.WriteFileAsync("published/Two/two.mp4",[21,22,23,24]);
            await factory.WriteFileAsync("published/Pending/hidden.mp4",[31,32,33,34]);
            await factory.WriteFileAsync("otherpub/Other/other.mp4",[41,42,43,44]);
            await factory.WriteFileAsync("legacy/Normal/normal.mp4",[51,52,53,54]);
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("paired",pass);
            var another=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("other",another);
            await Login(web,"paired",pass);await Login(outsider,"other",another);
            var lib=await CreateAndScan(web,"/test/published");
            var otherLib=await CreateAndScan(web,"/test/otherpub");
            var legacy=await CreateAndScan(web,"/test/legacy");
            long actor;Dictionary<string,(long Item,long File)> entries;
            await using(var service=factory.Services.CreateAsyncScope())
            {
                var db=service.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="paired").Select(u=>u.Id).SingleAsync();
                entries=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(f=>f.Path,f=>(f.ItemId,f.Id));
            }
            string Id(char kind,long id)=>kind+id.ToString("x31");
            var one=entries["/test/published/One/one.mp4"];
            var two=entries["/test/published/Two/two.mp4"];
            var hidden=entries["/test/published/Pending/hidden.mp4"];
            var other=entries["/test/otherpub/Other/other.mp4"];
            var normal=entries["/test/legacy/Normal/normal.mp4"];
            var grade="media/manage/content-grade/libraries/"+lib;
            await Save(web,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Save(web,grade,new{expectedRevision=1,scope="file",fileId=hidden.File,review="pending"});
            await Freeze(factory,web,lib,2,actor);
            await Save(web,"media/manage/content-grade/libraries/"+otherLib,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Freeze(factory,web,otherLib,1,actor);

            const string pairPath="/jellyfin/Protected/Pair",protectedPath="/jellyfin/Protected";
            const string confirm="/api/media/manage/client/jellyfin/protected/pair/confirm";
            const string receiptRevoke="/api/media/manage/client/jellyfin/protected/pair/revoke";
            async Task<string> DeviceLogin(HttpClient target)
            {
                using var response=await anon.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="paired",Pw=pass});
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var login=await response.Content.ReadFromJsonAsync<JsonElement>();
                var token=login.GetProperty("AccessToken").GetString()!;
                target.DefaultRequestHeaders.Remove("X-Emby-Token");
                target.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",token);
                return token;
            }
            async Task Status(HttpClient client,string path,HttpStatusCode status,HttpMethod? method=null,object? data=null)
            {
                using var request=new HttpRequestMessage(method??HttpMethod.Get,path);
                if(data!=null)request.Content=JsonContent.Create(data);
                using var response=await client.SendAsync(request);
                if(response.StatusCode!=status)
                    throw new Exception($"Unexpected status {response.StatusCode} expected {status} for {path.Split('?')[0]}");
            }
            async Task<string> Pair()
            {
                using var response=await device.PostAsync(pairPath,null);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                var json=await response.Content.ReadFromJsonAsync<JsonElement>();
                await Assert.That(json.EnumerateObject().Count()).IsEqualTo(2);
                await Assert.That(json.GetProperty("ExpiresInSeconds").GetInt32()).IsEqualTo(120);
                return json.GetProperty("PairCode").GetString()!;
            }
            async Task<string> Approve(string code)
            {
                using var response=await web.PostAsJsonAsync(confirm,new{pairCode=code,libraryId=lib});
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                var json=await response.Content.ReadFromJsonAsync<JsonElement>();
                await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(200);
                return json.GetProperty("data").GetProperty("receipt").GetString()!;
            }
            async Task<JsonElement> Get(string path)
            {
                using var response=await device.GetAsync(path);
                if(response.StatusCode!=HttpStatusCode.OK)
                    throw new Exception($"Unexpected status {response.StatusCode} for {path.Split('?')[0]}");
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                var raw=await response.Content.ReadAsStringAsync();
                if(path.StartsWith(protectedPath,StringComparison.Ordinal))await Assert.That(raw.Contains("/test/",StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(raw.Contains("MediaSource",StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(raw.Contains("AccessToken",StringComparison.OrdinalIgnoreCase)).IsFalse();
                return JsonSerializer.Deserialize<JsonElement>(raw);
            }
            var token=await DeviceLogin(device);await DeviceLogin(secondDevice);
            await Status(anon,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            await Status(web,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            await Status(device,pairPath+"?api_key="+token,HttpStatusCode.BadRequest,HttpMethod.Post);
            var code=await Pair();
            await Status(device,pairPath,HttpStatusCode.Conflict,HttpMethod.Post);
            await Status(outsider,confirm,HttpStatusCode.NotFound,HttpMethod.Post,new{pairCode=code,libraryId=lib});
            await Status(device,confirm,HttpStatusCode.Unauthorized,HttpMethod.Post,new{pairCode=code,libraryId=lib});
            await Status(web,confirm,HttpStatusCode.BadRequest,HttpMethod.Post,new{pairCode=code,libraryId=lib,deviceId="spoofed"});
            await Status(web,confirm,HttpStatusCode.NotFound,HttpMethod.Post,new{pairCode=code,libraryId=legacy});
            var receipt=await Approve(code);
            await Assert.That(receipt!=code&&receipt!=token&&receipt.Length==64).IsTrue();
            await Status(web,confirm,HttpStatusCode.NotFound,HttpMethod.Post,new{pairCode=code,libraryId=lib});
            var catalog=await Get(protectedPath+"/Libraries");
            await Assert.That(catalog.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);
            await Assert.That(catalog.GetProperty("Items")[0].GetProperty("Id").GetString()).IsEqualTo(Id('b',lib));
            var itemsPath=protectedPath+"/Libraries/"+Id('b',lib)+"/Items";
            var first=await Get(itemsPath+"?StartIndex=0&Limit=1");
            var next=await Get(itemsPath+"?StartIndex=1&Limit=1");
            await Assert.That(first.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(2);
            await Assert.That(next.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(2);
            var ids=new[]{first.GetProperty("Items")[0].GetProperty("Id").GetString(),next.GetProperty("Items")[0].GetProperty("Id").GetString()};
            await Assert.That(ids.Contains(Id('c',one.Item))&&ids.Contains(Id('c',two.Item))).IsTrue();
            var details=await Get(protectedPath+"/Items/"+Id('c',one.Item));
            await Assert.That(details.GetProperty("ParentId").GetString()).IsEqualTo(Id('b',lib));
            await Assert.That(details.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(
                new[]{"Id","IsFolder","Name","ParentId","ProductionYear","Type"}.Order())).IsTrue();
            await Status(device,itemsPath+"?Limit=101",HttpStatusCode.BadRequest);
            await Status(device,itemsPath+"?Limit=1&Limit=2",HttpStatusCode.BadRequest);
            await Status(device,itemsPath+"?api_key="+token,HttpStatusCode.BadRequest);
            await Status(device,protectedPath+"/Libraries/"+Id('b',otherLib)+"/Items",HttpStatusCode.NotFound);
            foreach(var guessed in new[]{Id('c',hidden.Item),Id('c',other.Item),Id('c',normal.Item),Id('d',one.File)})
                await Status(device,protectedPath+"/Items/"+guessed,HttpStatusCode.NotFound);
            await Status(secondDevice,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            using(var forged=factory.CreateClient())
            {
                forged.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",receipt);
                await Status(forged,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            }
            // Approval must NOT widen standard Jellyfin data or playback/state APIs.
            var standard=await Get("/jellyfin/UserViews");
            await Assert.That(standard.GetProperty("Items").EnumerateArray().Select(x=>x.GetProperty("Id").GetString())
                .SequenceEqual(new[]{Id('b',legacy)})).IsTrue();
            await Status(device,"/jellyfin/Items/"+Id('c',one.Item),HttpStatusCode.NotFound);
            await Status(device,"/jellyfin/Videos/"+Id('d',one.File)+"/stream",HttpStatusCode.NotFound);
            await Status(device,"/jellyfin/Videos/"+Id('d',one.File)+"/main.m3u8",HttpStatusCode.NotFound);
            await Status(device,"/jellyfin/UserFavoriteItems/"+Id('c',one.Item),HttpStatusCode.NotFound,HttpMethod.Post);
            await Status(device,protectedPath+"/Videos/"+Id('d',one.File)+"/stream",HttpStatusCode.NotFound);
            await Status(outsider,receiptRevoke,HttpStatusCode.NotFound,HttpMethod.Post,new{receipt});
            _=await Get(protectedPath+"/Libraries");
            await Status(web,receiptRevoke,HttpStatusCode.OK,HttpMethod.Post,new{receipt});
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            await Status(web,receiptRevoke,HttpStatusCode.NotFound,HttpMethod.Post,new{receipt});
            receipt=await Approve(await Pair());
            await Status(device,protectedPath+"/Revoke",HttpStatusCode.NoContent,HttpMethod.Post);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            await Status(web,receiptRevoke,HttpStatusCode.NotFound,HttpMethod.Post,new{receipt});
            receipt=await Approve(await Pair());
            await Status(device,"/jellyfin/Sessions/Logout",HttpStatusCode.NoContent,HttpMethod.Post);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            await Status(web,receiptRevoke,HttpStatusCode.NotFound,HttpMethod.Post,new{receipt});
            await DeviceLogin(device);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            receipt=await Approve(await Pair());
            // After observing a source visibility change the old grant is gone,
            // even if the exact original source/revision is restored.
            await using(var service=factory.Services.CreateAsyncScope())
            {
                var db=service.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==one.Item).ExecuteUpdateAsync(s=>s.SetProperty(i=>i.Revision,i=>i.Revision+1));
            }
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            await using(var service=factory.Services.CreateAsyncScope())
            {
                var db=service.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==one.Item).ExecuteUpdateAsync(s=>s.SetProperty(i=>i.Revision,i=>i.Revision-1));
                await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.ItemId==one.Item||s.ItemId==two.Item)).IsFalse();
                await Assert.That(await db.UserMediaFileStates.AnyAsync(s=>s.FileId==one.File||s.FileId==two.File)).IsFalse();
            }
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            receipt=await Approve(await Pair());_=await Get(protectedPath+"/Libraries");
            factory.Services.GetRequiredService<UserTokenCutoffRegistry>().InvalidateUser(actor,DateTimeOffset.UtcNow);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            await Task.Delay(1100);await DeviceLogin(device);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
            web.DefaultRequestHeaders.Remove("Authorization");await Login(web,"paired",pass);
            receipt=await Approve(await Pair());_=await Get(protectedPath+"/Libraries");
            factory.Services.GetRequiredService<GlobalTokenEpoch>().InvalidateAll(DateTimeOffset.UtcNow);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.Unauthorized);
            await Task.Delay(1100);await DeviceLogin(device);
            await Status(device,protectedPath+"/Libraries",HttpStatusCode.NotFound);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Protected_Jellyfin_Requires_Separate_Runtime_Gate_Real_Kestrel()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true);
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("defaultClient",pass);
            await Login(web,"defaultClient",pass);
            using var login=await device.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="defaultClient",Pw=pass});
            await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var json=await login.Content.ReadFromJsonAsync<JsonElement>();
            device.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",json.GetProperty("AccessToken").GetString());
            using var pair=await device.PostAsync("/jellyfin/Protected/Pair",null);
            await Assert.That(pair.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var list=await device.GetAsync("/jellyfin/Protected/Libraries");
            await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var confirm=await web.PostAsJsonAsync("/api/media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=new string('a',64),libraryId=1});
            await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var normal=await device.GetAsync("/jellyfin/UserViews");
            await Assert.That(normal.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }
    [Test]
    public async Task Protected_Jellyfin_Separate_Runtime_Alone_Cannot_Enable_Publication()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:false,
                testServices:s=>s.AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("isolatedGate",pass);
            await Login(web,"isolatedGate",pass);
            using var login=await device.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="isolatedGate",Pw=pass});
            await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var json=await login.Content.ReadFromJsonAsync<JsonElement>();
            device.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",json.GetProperty("AccessToken").GetString());
            using var pair=await device.PostAsync("/jellyfin/Protected/Pair",null);
            await Assert.That(pair.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var confirm=await web.PostAsJsonAsync("/api/media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=new string('a',64),libraryId=1});
            await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Experimental_Protected_Jellyfin_Direct_Exact_Bytes_Device_And_Pair_Generation()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new GlobalTokenEpoch(null)).AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();using var second=factory.CreateClient();
            using var anon=factory.CreateClient();
            await factory.SeedStorageAsync();
            var fixture=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_DEVICE_VIDEO");
            var video=string.IsNullOrEmpty(fixture)?SpriteFixture():File.ReadAllBytes(fixture);
            await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(video)).IsTrue();
            var small=SpriteFixture();var external=small.ToArray();var urlOffset=external.AsSpan().IndexOf("url "u8);external[urlOffset+7]=0;
            await Assert.That(LibraryRootDraftEndpoints.IsSelfContainedTransportMp4(external)).IsFalse();
            await factory.WriteFileAsync("primary/Good/movie.mp4",video);
            await factory.WriteFileAsync("primary/Neighbor/neighbor.mp4",small);
            await factory.WriteFileAsync("primary/External/external.mp4",external);
            await factory.WriteFileAsync("primary/Pending/pending.mp4",small);
            await factory.WriteFileAsync("legacy/Legacy/legacy.mp4",small);
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("directDevice",pass);
            await Login(web,"directDevice",pass);
            var lib=await CreateAndScan(web,"/test/primary");_=await CreateAndScan(web,"/test/legacy");
            long actor;Dictionary<string,(long Item,long File)> entries;
            await using(var service=factory.Services.CreateAsyncScope())
            {
                var db=service.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="directDevice").Select(u=>u.Id).SingleAsync();
                entries=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(x=>x.Path,x=>(x.ItemId,x.Id));
            }
            var good=entries["/test/primary/Good/movie.mp4"];
            var neighbor=entries["/test/primary/Neighbor/neighbor.mp4"];
            var bad=entries["/test/primary/External/external.mp4"];
            var pending=entries["/test/primary/Pending/pending.mp4"];
            var legacy=entries["/test/legacy/Legacy/legacy.mp4"];
            var grade="media/manage/content-grade/libraries/"+lib;
            await Save(web,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Save(web,grade,new{expectedRevision=1,scope="file",fileId=pending.File,review="pending"});
            await Freeze(factory,web,lib,2,actor,transport:true);
            string Id(char kind,long n)=>kind+n.ToString("x31");
            string Item(long i)=>"/jellyfin/Protected/Items/"+Id('c',i);
            string Stream((long Item,long File) p)=>Item(p.Item)+"/Files/"+Id('d',p.File)+"/Stream";
            const string pair="/jellyfin/Protected/Pair",confirm="/api/media/manage/client/jellyfin/protected/pair/confirm",
                revoke="/api/media/manage/client/jellyfin/protected/pair/revoke",header="X-OpenList-Protected-Playback";
            async Task DeviceLogin(HttpClient client)
            {
                using var response=await anon.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="directDevice",Pw=pass});
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var json=await response.Content.ReadFromJsonAsync<JsonElement>();
                client.DefaultRequestHeaders.Remove("X-Emby-Token");
                client.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",json.GetProperty("AccessToken").GetString());
            }
            async Task<string> Approve(HttpClient client)
            {
                using var p=await client.PostAsync(pair,null);
                await Assert.That(p.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var j=await p.Content.ReadFromJsonAsync<JsonElement>();var code=j.GetProperty("PairCode").GetString();
                using var a=await web.PostAsJsonAsync(confirm,new{pairCode=code,libraryId=lib});
                await Assert.That(a.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await a.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("receipt").GetString()!;
            }
            async Task Status(HttpClient client,string path,HttpStatusCode status,HttpMethod? method=null,object? data=null,string? token=null,string? range=null)
            {
                using var req=new HttpRequestMessage(method??HttpMethod.Get,path);
                if(data!=null)req.Content=JsonContent.Create(data);
                if(token!=null)req.Headers.TryAddWithoutValidation(header,token);
                if(range!=null)req.Headers.TryAddWithoutValidation("Range",range);
                using var response=await client.SendAsync(req);
                if(response.StatusCode!=status)throw new Exception($"Unexpected {response.StatusCode}, expected {status}, route {path.Split('?')[0]}");
            }
            async Task<string> Issue(HttpClient client,(long Item,long File) entry)
            {
                using var response=await client.PostAsJsonAsync(Item(entry.Item)+"/Playback",new{mediaSourceId=Id('d',entry.File)});
                if(response.StatusCode!=HttpStatusCode.OK)throw new Exception("Issue returned "+response.StatusCode);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                var j=await response.Content.ReadFromJsonAsync<JsonElement>();
                await Assert.That(j.GetProperty("StreamUrl").GetString()).IsEqualTo(Stream(entry));
                await Assert.That(j.GetProperty("SupportsDirectPlay").GetBoolean()).IsTrue();
                await Assert.That(j.GetProperty("SupportsTranscoding").GetBoolean()).IsFalse();
                return j.GetProperty("PlaybackGrant").GetString()!;
            }
            await DeviceLogin(device);await DeviceLogin(second);
            await Status(device,Item(good.Item)+"/Files",HttpStatusCode.NotFound);
            await Status(device,Item(good.Item)+"/Playback",HttpStatusCode.NotFound,HttpMethod.Post,new{mediaSourceId=Id('d',good.File)});
            var receipt=await Approve(device);
            using(var resp=await device.GetAsync(Item(good.Item)+"/Files"))
            {
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var list=await resp.Content.ReadFromJsonAsync<JsonElement>();
                await Assert.That(list.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);
                var row=list.GetProperty("Items")[0];
                await Assert.That(row.GetProperty("Id").GetString()).IsEqualTo(Id('d',good.File));
                await Assert.That(row.GetProperty("Size").GetInt64()).IsEqualTo(video.LongLength);
                await Assert.That(row.TryGetProperty("Path",out _)).IsFalse();
            }
            using(var resp=await device.GetAsync(Item(bad.Item)+"/Files"))
            {
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(0);
            }
            await Status(device,Item(pending.Item)+"/Files",HttpStatusCode.NotFound);
            await Status(device,Item(legacy.Item)+"/Files",HttpStatusCode.NotFound);
            foreach(var target in new[]{bad,pending,legacy})
                await Status(device,Item(target.Item)+"/Playback",HttpStatusCode.NotFound,HttpMethod.Post,new{mediaSourceId=Id('d',target.File)});
            await Status(device,Item(good.Item)+"/Playback",HttpStatusCode.NotFound,HttpMethod.Post,new{mediaSourceId=Id('d',neighbor.File)});
            var token=await Issue(device,good);
            var webGrant=(await Api(web,"media/playback/protected/direct",new{itemId=good.Item,fileId=good.File})).GetProperty("url").GetString()!;
            var oldWebToken=webGrant[(webGrant.IndexOf("grant=",StringComparison.Ordinal)+6)..];
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:oldWebToken);
            await Status(anon,"/api/media/playback/protected/direct-stream?grant="+token,HttpStatusCode.NotFound);
            using(var cross=new HttpRequestMessage(HttpMethod.Get,Stream(good)))
            {
                cross.Headers.Add(header,token);cross.Headers.TryAddWithoutValidation("Origin","https://invalid.example");
                using var response=await device.SendAsync(cross);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                await Assert.That(response.Headers.Contains("Access-Control-Allow-Origin")).IsFalse();
            }
            await Status(device,Stream(good),HttpStatusCode.NotFound);
            await Status(device,Stream(good)+"?grant="+token,HttpStatusCode.NotFound);
            await Status(device,Stream(neighbor),HttpStatusCode.NotFound,token:token);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:receipt);
            await Status(second,Stream(good),HttpStatusCode.NotFound,token:token);
            var secondReceipt=await Approve(second);
            await Status(second,Stream(good),HttpStatusCode.NotFound,token:token);
            await Status(web,revoke,HttpStatusCode.OK,HttpMethod.Post,new{receipt=secondReceipt});
            using(var req=new HttpRequestMessage(HttpMethod.Get,Stream(good)))
            {
                req.Headers.Add(header,token);req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,7);
                using var response=await device.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("video/mp4");
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(video[..8])).IsTrue();
            }
            using(var req=new HttpRequestMessage(HttpMethod.Head,Stream(good)))
            {
                req.Headers.Add(header,token);
                using var response=await device.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(video.LongLength);
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
            }
            using(var head=new HttpRequestMessage(HttpMethod.Head,Stream(good)))
            {
                head.Headers.Add(header,token);head.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,7);
                using var response=await device.SendAsync(head);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(8L);
                await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
            }
            await Status(device,Stream(good),HttpStatusCode.RequestedRangeNotSatisfiable,token:token,range:"not-a-range");
            await Status(device,Stream(good),HttpStatusCode.RequestedRangeNotSatisfiable,token:token,range:"bytes=0-1,4-5");
            await Status(device,Stream(good),HttpStatusCode.RequestedRangeNotSatisfiable,token:token,range:$"bytes={video.Length+1}-");
            await Status(device,"/jellyfin/Videos/"+Id('d',good.File)+"/stream",HttpStatusCode.NotFound);
            await Status(device,"/jellyfin/Videos/"+Id('d',good.File)+"/main.m3u8",HttpStatusCode.NotFound);
            // Optional real larger MP4 proves root read lease remains held while
            // the HTTP receiver is paused, not merely while constructing IResult.
            if(video.Length>=8*1024*1024)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,Stream(good));req.Headers.Add(header,token);
                using var held=await device.SendAsync(req,HttpCompletionOption.ResponseHeadersRead);
                await Assert.That(held.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await using var scope=factory.Services.CreateAsyncScope();
                using var writer=OpenList.Media.Services.MediaRootOwnershipLease.TryWrite(scope.ServiceProvider.GetRequiredService<OpenListDbContext>());
                await Assert.That(writer==null).IsTrue();
                // Full actual response bytes, not only a header/Range test.
                await Assert.That((await held.Content.ReadAsByteArrayAsync()).SequenceEqual(video)).IsTrue();
            }
            // Optional real FFmpeg client decodes the full HTTP stream using
            // both scoped headers (only synthetic device/account credentials).
            var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_DEVICE_FFMPEG");
            if(!string.IsNullOrEmpty(ffmpeg))
            {
                var startInfo=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
                var deviceToken=device.DefaultRequestHeaders.GetValues("X-Emby-Token").Single();
                foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-headers",
                    $"X-Emby-Token: {deviceToken}\r\n{header}: {token}\r\n",
                    "-i",new Uri(device.BaseAddress!,Stream(good)).ToString(),"-an","-progress","pipe:1","-nostats","-f","null","-"})
                    startInfo.ArgumentList.Add(arg);
                using var process=new System.Diagnostics.Process{StartInfo=startInfo};
                if(!process.Start())throw new Exception("Protected device FFmpeg did not start");
                var outputTask=process.StandardOutput.ReadToEndAsync();var errorTask=process.StandardError.ReadToEndAsync();
                try{await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));}
                catch(TimeoutException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
                var progress=await outputTask;_=await errorTask;
                await Assert.That(process.ExitCode).IsEqualTo(0);
                var frames=progress.Split('\n',StringSplitOptions.RemoveEmptyEntries).Where(l=>l.StartsWith("frame=",StringComparison.Ordinal))
                    .Select(l=>int.Parse(l[6..].Trim(),System.Globalization.CultureInfo.InvariantCulture)).LastOrDefault();
                var expected=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_DEVICE_EXPECT_FRAMES");
                if(!string.IsNullOrEmpty(expected))await Assert.That(frames).IsEqualTo(int.Parse(expected,System.Globalization.CultureInfo.InvariantCulture));
                else await Assert.That(frames>0).IsTrue();
                Console.WriteLine($"Protected device actual FFmpeg decoded {frames} frames");
            }
            var path=factory.ResolvePath("primary/Good/movie.mp4");
            var mtime=File.GetLastWriteTimeUtc(path);
            var altered=video.ToArray();altered[^1]^=1;
            File.WriteAllBytes(path,altered);File.SetLastWriteTimeUtc(path,mtime);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:token,range:"bytes=0-7");
            File.WriteAllBytes(path,video);File.SetLastWriteTimeUtc(path,mtime);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:token,range:"bytes=0-7");
            token=await Issue(device,good);
            await Status(device,"/jellyfin/Protected/Playback/Revoke",HttpStatusCode.NoContent,HttpMethod.Post,token:token);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:token);
            token=await Issue(device,good);
            await Status(web,revoke,HttpStatusCode.OK,HttpMethod.Post,new{receipt});
            receipt=await Approve(device);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:token);
            token=await Issue(device,good);
            await Status(device,"/jellyfin/Sessions/Logout",HttpStatusCode.NoContent,HttpMethod.Post);
            await Status(device,Stream(good),HttpStatusCode.Unauthorized,token:token);
            await DeviceLogin(device);_=await Approve(device);
            await Status(device,Stream(good),HttpStatusCode.NotFound,token:token);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Experimental_Protected_Jellyfin_Attachments_Exact_Raster_File_Track_And_Revocation()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new GlobalTokenEpoch(null)).AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();using var second=factory.CreateClient();using var anon=factory.CreateClient();
            await Assert.That(web.BaseAddress!.IsLoopback&&web.BaseAddress.Port!=5244).IsTrue();
            await factory.SeedStorageAsync();
            byte[] Image(SkiaSharp.SKEncodedImageFormat format)
            {
                using var bitmap=new SkiaSharp.SKBitmap(8,8);bitmap.Erase(SkiaSharp.SKColors.CornflowerBlue);
                using var image=SkiaSharp.SKImage.FromBitmap(bitmap);
                using var data=image.Encode(format,90);return data.ToArray();
            }
            byte[] PngComment(byte[] original,byte value)
            {
                var chunk=new byte[]{0,0,0,3,116,69,88,116,120,0,value,0,0,0,0};uint crc=0xffffffff;
                foreach(byte b in chunk.AsSpan(4,7))
                {crc^=b;for(var n=0;n<8;n++)crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0);}
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(11),~crc);
                return original[..^12].Concat(chunk).Concat(original[^12..]).ToArray();
            }
            byte[] Text(string s)=>System.Text.Encoding.UTF8.GetBytes(s);
            var raw=Image(SkiaSharp.SKEncodedImageFormat.Png);var png=PngComment(raw,65);var alteredPng=PngComment(raw,66);
            var jpeg=Image(SkiaSharp.SKEncodedImageFormat.Jpeg);
            var srt=Text("1\n00:00:01,000 --> 00:00:02,000\nFirst\n");
            var modifiedSrt=Text("1\n00:00:01,000 --> 00:00:02,000\nOther\n");
            var vtt=Text("WEBVTT\n\n00:01.000 --> 00:02.000\nSecond\n");
            var neighborSrt=Text("1\n00:00:01,000 --> 00:00:02,000\nNeighbor\n");
            var video=SpriteFixture();
            foreach(var path in new[]{"Good/movie","Neighbor/neighbor","Bad/bad","Foreign/foreign","Pending/pending"})
                await factory.WriteFileAsync("primary/"+path+".mp4",video);
            await factory.WriteFileAsync("primary/Good/poster.png",png);
            await factory.WriteFileAsync("primary/Good/fanart.jpg",jpeg);
            await factory.WriteFileAsync("primary/Good/movie.srt",srt);
            await factory.WriteFileAsync("primary/Good/movie.en.vtt",vtt);
            await factory.WriteFileAsync("primary/Good/unrelated.srt",srt);
            await factory.WriteFileAsync("primary/Good/movie.danmaku.xml",Text("<i><d p='1,1,25,16777215'>Synthetic</d></i>"));
            await factory.WriteFileAsync("primary/Neighbor/neighbor.srt",neighborSrt);
            await factory.WriteFileAsync("primary/Bad/bad.srt",Text("invalid subtitle"));
            await factory.WriteFileAsync("primary/Bad/poster.png",[2,3,4,5]);
            await factory.WriteFileAsync("primary/Pending/poster.png",png);
            await factory.WriteFileAsync("primary/Pending/pending.srt",srt);
            await factory.WriteFileAsync("legacy/legacy.mp4",video);
            await factory.WriteFileAsync("legacy/poster.png",png);
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("attachmentDevice",pass);await Login(web,"attachmentDevice",pass);
            var lib=await CreateAndScan(web,"/test/primary");_=await CreateAndScan(web,"/test/legacy");
            long actor;Dictionary<string,(long Item,long File)> entries;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="attachmentDevice").Select(u=>u.Id).SingleAsync();
                entries=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(x=>x.Path,x=>(x.ItemId,x.Id));
                var good=entries["/test/primary/Good/movie.mp4"];
                var n=entries["/test/primary/Neighbor/neighbor.mp4"];
                // Same logical item, different video and different exact track.
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==n.File).ExecuteUpdateAsync(x=>x.SetProperty(f=>f.ItemId,good.Item));
                entries["/test/primary/Neighbor/neighbor.mp4"]=(good.Item,n.File);
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==good.Item)
                    .ExecuteUpdateAsync(x=>x.SetProperty(i=>i.PosterPath,"/test/primary/Good/poster.png")
                        .SetProperty(i=>i.BackdropPath,"/test/primary/Good/fanart.jpg"));
                foreach(var pair in new[]{(Name:"Bad/bad",Poster:"/test/primary/Bad/poster.png"),(Name:"Foreign/foreign",Poster:"/test/legacy/poster.png"),(Name:"Pending/pending",Poster:"/test/primary/Pending/poster.png")})
                {
                    var id=entries["/test/primary/"+pair.Name+".mp4"].Item;
                    await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==id).ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,pair.Poster));
                }
            }
            var goodEntry=entries["/test/primary/Good/movie.mp4"];var neighbor=entries["/test/primary/Neighbor/neighbor.mp4"];
            var bad=entries["/test/primary/Bad/bad.mp4"];var foreign=entries["/test/primary/Foreign/foreign.mp4"];
            var pending=entries["/test/primary/Pending/pending.mp4"];var legacy=entries["/test/legacy/legacy.mp4"];
            var grade="media/manage/content-grade/libraries/"+lib;
            await Save(web,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Save(web,grade,new{expectedRevision=1,scope="file",fileId=pending.File,review="pending"});
            await Freeze(factory,web,lib,2,actor,transport:true);
            string Id(char kind,long id)=>kind+id.ToString("x31");
            string Item(long id)=>"/jellyfin/Protected/Items/"+Id('c',id);
            string TrackList((long Item,long File) e)=>Item(e.Item)+"/Files/"+Id('d',e.File)+"/Subtitles";
            string Track((long Item,long File) e,string t)=>TrackList(e)+"/"+t;
            string Poster(long id)=>Item(id)+"/Images/poster";
            string Stream((long Item,long File) e)=>Item(e.Item)+"/Files/"+Id('d',e.File)+"/Stream";
            const string pairPath="/jellyfin/Protected/Pair",confirm="/api/media/manage/client/jellyfin/protected/pair/confirm",
                revoke="/api/media/manage/client/jellyfin/protected/pair/revoke",header="X-OpenList-Protected-Playback";
            async Task LoginDevice(HttpClient client)
            {
                using var resp=await anon.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="attachmentDevice",Pw=pass});
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                client.DefaultRequestHeaders.Remove("X-Emby-Token");
                client.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",(await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString());
            }
            async Task<string> Approve(HttpClient client)
            {
                using var pair=await client.PostAsync(pairPath,null);
                await Assert.That(pair.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var code=(await pair.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString();
                using var approval=await web.PostAsJsonAsync(confirm,new{pairCode=code,libraryId=lib});
                await Assert.That(approval.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await approval.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("receipt").GetString()!;
            }
            async Task<string> Issue((long Item,long File) entry)
            {
                using var response=await device.PostAsJsonAsync(Item(entry.Item)+"/Playback",new{mediaSourceId=Id('d',entry.File)});
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PlaybackGrant").GetString()!;
            }
            async Task Check(HttpClient client,string path,HttpStatusCode status,string? token=null,byte[]? expected=null,string? mime=null,bool head=false)
            {
                using var request=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,path);
                if(token!=null)request.Headers.Add(header,token);
                using var response=await client.SendAsync(request);
                if(response.StatusCode!=status)throw new Exception($"Unexpected {response.StatusCode} expected {status} for {path.Split('?')[0]}");
                if(expected!=null)
                {
                    await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                    await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                    await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo(mime);
                    if(head)
                    {
                        await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(expected.LongLength);
                        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
                    }
                    else await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(expected)).IsTrue();
                }
            }
            async Task<JsonElement[]> Tracks((long Item,long File) entry)
            {
                using var response=await device.GetAsync(TrackList(entry));
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body=await response.Content.ReadAsStringAsync();
                await Assert.That(body.Contains("/test/")||body.Contains("VideoPath")||body.Contains("Path")||body.Contains("danmaku")).IsFalse();
                var list=JsonSerializer.Deserialize<JsonElement>(body);
                return list.GetProperty("Items").EnumerateArray().ToArray();
            }
            await LoginDevice(device);await LoginDevice(second);
            await Check(anon,Poster(goodEntry.Item),HttpStatusCode.Unauthorized);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.NotFound);
            await Check(device,TrackList(goodEntry),HttpStatusCode.NotFound);
            var receipt=await Approve(device);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.OK,expected:png,mime:"image/png");
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.OK,expected:png,mime:"image/png",head:true);
            await Check(device,Item(goodEntry.Item)+"/Images/backdrop",HttpStatusCode.OK,expected:jpeg,mime:"image/jpeg");
            foreach(var id in new[]{bad.Item,foreign.Item,pending.Item,legacy.Item})await Check(device,Poster(id),HttpStatusCode.NotFound);
            await Check(device,Item(goodEntry.Item)+"/Images/svg",HttpStatusCode.NotFound);
            await Check(device,"/jellyfin/Items/"+Id('c',goodEntry.Item)+"/Images/Primary",HttpStatusCode.NotFound);
            await Check(second,Poster(goodEntry.Item),HttpStatusCode.NotFound);
            var tracks=await Tracks(goodEntry);var neighborTracks=await Tracks(neighbor);
            await Assert.That(tracks.Length).IsEqualTo(2);
            await Assert.That(neighborTracks.Length).IsEqualTo(1);
            await Assert.That(tracks.All(t=>t.GetProperty("FileId").GetString()==Id('d',goodEntry.File))).IsTrue();
            var srtId=tracks.Single(t=>t.GetProperty("Format").GetString()=="srt").GetProperty("Id").GetString()!;
            var vttId=tracks.Single(t=>t.GetProperty("Format").GetString()=="vtt").GetProperty("Id").GetString()!;
            var neighborId=neighborTracks.Single().GetProperty("Id").GetString()!;
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound,receipt);
            var direct=await Issue(goodEntry);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.OK,direct,srt,"text/plain");
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.OK,direct,srt,"text/plain",true);
            await Check(device,Track(goodEntry,vttId),HttpStatusCode.OK,direct,vtt,"text/plain");
            await Check(device,Track(goodEntry,neighborId),HttpStatusCode.NotFound,direct);
            await Check(device,Track(neighbor,srtId),HttpStatusCode.NotFound,direct);
            await Check(device,Track(neighbor,neighborId),HttpStatusCode.NotFound,direct);
            await Check(second,Track(goodEntry,srtId),HttpStatusCode.NotFound,direct);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.OK,direct,srt,"text/plain");
            await Check(device,"/jellyfin/Videos/"+Id('c',goodEntry.Item)+"/Subtitles/0/Stream.srt",HttpStatusCode.NotFound);
            var srtPath=factory.ResolvePath("primary/Good/movie.srt");var stamp=File.GetLastWriteTimeUtc(srtPath);
            await Assert.That(srt.Length).IsEqualTo(modifiedSrt.Length);
            File.WriteAllBytes(srtPath,modifiedSrt);File.SetLastWriteTimeUtc(srtPath,stamp);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound,direct);
            File.WriteAllBytes(srtPath,srt);File.SetLastWriteTimeUtc(srtPath,stamp);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound,direct);
            await Check(device,Stream(goodEntry),HttpStatusCode.NotFound,direct);
            direct=await Issue(goodEntry);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.OK,direct,srt,"text/plain");
            var posterPath=factory.ResolvePath("primary/Good/poster.png");var posterStamp=File.GetLastWriteTimeUtc(posterPath);
            await Assert.That(png.Length).IsEqualTo(alteredPng.Length);
            File.WriteAllBytes(posterPath,alteredPng);File.SetLastWriteTimeUtc(posterPath,posterStamp);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.NotFound);
            File.WriteAllBytes(posterPath,png);File.SetLastWriteTimeUtc(posterPath,posterStamp);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.NotFound);
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound,direct);
            receipt=await Approve(device);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.OK,expected:png,mime:"image/png");
            await Check(device,Track(goodEntry,srtId),HttpStatusCode.NotFound,direct);
            var next=await Issue(neighbor);
            await Check(device,Track(neighbor,neighborId),HttpStatusCode.OK,next,neighborSrt,"text/plain");
            await Check(device,Track(neighbor,srtId),HttpStatusCode.NotFound,next);
            using(var response=await web.PostAsJsonAsync(revoke,new{receipt}))
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Check(device,Poster(goodEntry.Item),HttpStatusCode.NotFound);
            await Check(device,Track(neighbor,neighborId),HttpStatusCode.NotFound,next);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Experimental_Protected_Jellyfin_Private_Additional_Root_Attachments_Owner_Only()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new GlobalTokenEpoch(null)).AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var other=factory.CreateClient();
            using var device=factory.CreateClient();using var outsiderDevice=factory.CreateClient();using var anon=factory.CreateClient();
            await factory.SeedStorageAsync();
            var video=SpriteFixture();var track=System.Text.Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nPrivate synthetic\n");
            byte[] png;
            using(var bitmap=new SkiaSharp.SKBitmap(8,8))
            {
                bitmap.Erase(SkiaSharp.SKColors.SlateBlue);
                using var image=SkiaSharp.SKImage.FromBitmap(bitmap);using var data=image.Encode(SkiaSharp.SKEncodedImageFormat.Png,90);
                png=data.ToArray();
            }
            await factory.WriteFileAsync("primary/main.mp4",video);
            await factory.WriteFileAsync("extra/additional.mp4",video);
            await factory.WriteFileAsync("extra/additional.srt",track);
            await factory.WriteFileAsync("extra/additional-poster.png",png);
            await factory.WriteFileAsync("primary/main-fanart.png",png);
            var pass=Guid.NewGuid().ToString("N");var otherPass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("extraClientOwner",pass);await factory.SeedUserAsync("extraClientOther",otherPass);
            await Login(owner,"extraClientOwner",pass);await Login(other,"extraClientOther",otherPass);
            var id=await CreateAndScan(owner,"/test/primary",true);
            var roots="media/manage/library/libraries/"+id+"/roots";
            var p=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
            var root=(await Api(owner,roots+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
                .GetProperty("drafts")[0].GetProperty("id").GetInt64();
            var res=roots+"/"+root+"/reservation";var preview=await Api(owner,res+"/preview",new{action="reserve"});
            await Api(owner,res+"/confirm",new{previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var pilot=roots+"/"+root+"/pilot";var pp=await Api(owner,pilot+"/preview",new{});
            var generation=(await Api(owner,pilot+"/confirm",new{previewId=pp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")})).GetProperty("generation").GetString();
            await Api(owner,pilot+"/canonical",new{generation});
            long actor,extra,extraFile,main;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="extraClientOwner").Select(u=>u.Id).SingleAsync();
                var source=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==root);
                var file=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.ItemId==source.Id);
                extra=source.Id;extraFile=file.Id;
                source.PosterPath="/test/extra/additional-poster.png";source.BackdropPath="/test/primary/main-fanart.png";
                var primary=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.LibraryId==id&&i.SourceRootDraftId==null);
                main=primary.Id;primary.PosterPath="/test/extra/additional-poster.png";
                await db.SaveChangesAsync();
            }
            await Save(owner,"media/manage/content-grade/libraries/"+id,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Freeze(factory,owner,id,1,actor,transport:true);
            string Id(char kind,long n)=>kind+n.ToString("x31");
            string Item(long item)=>"/jellyfin/Protected/Items/"+Id('c',item);
            const string header="X-OpenList-Protected-Playback";
            async Task DeviceLogin(HttpClient client,string name,string password)
            {
                using var login=await anon.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username=name,Pw=password});
                await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
                client.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",(await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString());
            }
            async Task<HttpStatusCode> Approve(HttpClient client,HttpClient control)
            {
                using var pair=await client.PostAsync("/jellyfin/Protected/Pair",null);
                await Assert.That(pair.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var code=(await pair.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString();
                using var result=await control.PostAsJsonAsync("/api/media/manage/client/jellyfin/protected/pair/confirm",new{pairCode=code,libraryId=id});
                return result.StatusCode;
            }
            async Task Check(HttpClient client,string path,HttpStatusCode status,string? token=null,byte[]? bytes=null)
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,path);
                if(token!=null)request.Headers.Add(header,token);
                using var response=await client.SendAsync(request);
                await Assert.That(response.StatusCode).IsEqualTo(status);
                if(bytes!=null)await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
            }
            await DeviceLogin(device,"extraClientOwner",pass);await DeviceLogin(outsiderDevice,"extraClientOther",otherPass);
            await Assert.That(await Approve(device,owner)).IsEqualTo(HttpStatusCode.OK);
            var outsiderResult=await Approve(outsiderDevice,other);
            await Assert.That(outsiderResult is HttpStatusCode.OK or HttpStatusCode.NotFound).IsTrue();
            using(var catalog=await device.GetAsync("/jellyfin/Protected/Libraries/"+Id('b',id)+"/Items"))
            {
                await Assert.That(catalog.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var items=(await catalog.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("Items");
                await Assert.That(items.EnumerateArray().Any(i=>i.GetProperty("Id").GetString()==Id('c',extra))).IsTrue();
            }
            using(var files=await device.GetAsync(Item(extra)+"/Files"))
            {
                await Assert.That(files.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await files.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("Items")
                    .EnumerateArray().Any(i=>i.GetProperty("Id").GetString()==Id('d',extraFile))).IsTrue();
            }
            await Check(device,Item(extra)+"/Images/poster",HttpStatusCode.OK,bytes:png);
            await Check(device,Item(extra)+"/Images/backdrop",HttpStatusCode.NotFound);
            await Check(device,Item(main)+"/Images/poster",HttpStatusCode.NotFound);
            await Check(outsiderDevice,Item(extra)+"/Images/poster",HttpStatusCode.NotFound);
            await Check(outsiderDevice,Item(extra),HttpStatusCode.NotFound);
            var list=Item(extra)+"/Files/"+Id('d',extraFile)+"/Subtitles";
            await Check(outsiderDevice,list,HttpStatusCode.NotFound);
            using var tracks=await device.GetAsync(list);
            await Assert.That(tracks.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var rows=(await tracks.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("Items");
            await Assert.That(rows.GetArrayLength()).IsEqualTo(1);
            var trackId=rows[0].GetProperty("Id").GetString();
            using var grant=await device.PostAsJsonAsync(Item(extra)+"/Playback",new{mediaSourceId=Id('d',extraFile)});
            await Assert.That(grant.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var token=(await grant.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PlaybackGrant").GetString();
            await Check(device,list+"/"+trackId,HttpStatusCode.OK,token,track);
            await Check(outsiderDevice,list+"/"+trackId,HttpStatusCode.NotFound,token);
            await Check(device,Item(main)+"/Files/"+Id('d',extraFile)+"/Subtitles/"+trackId,HttpStatusCode.NotFound,token);
            // Current library root proof change denies even an owner-approved
            // private-root grant and the stable ID cannot revive it on restore.
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaLibraries.Where(l=>l.Id==id).ExecuteUpdateAsync(s=>s.SetProperty(l=>l.RootVersion,l=>l.RootVersion+1));
            }
            await Check(device,Item(extra)+"/Images/poster",HttpStatusCode.NotFound);
            await Check(device,list+"/"+trackId,HttpStatusCode.NotFound,token);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaLibraries.Where(l=>l.Id==id).ExecuteUpdateAsync(s=>s.SetProperty(l=>l.RootVersion,l=>l.RootVersion-1));
            }
            await Check(device,Item(extra)+"/Images/poster",HttpStatusCode.NotFound);
            await Check(device,list+"/"+trackId,HttpStatusCode.NotFound,token);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Experimental_Protected_Jellyfin_Device_Hls_Exact_Small_And_Large_Source()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true,testServices:s=>
                s.AddSingleton(new GlobalTokenEpoch(null)).AddSingleton(new ProtectedJellyfinClientRuntime(true)));
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var web=factory.CreateClient();using var device=factory.CreateClient();using var second=factory.CreateClient();using var anon=factory.CreateClient();
            await factory.SeedStorageAsync();
            var ffmpeg=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_TRANSCODE_FFMPEG")??FindSpriteFfmpeg();
            if(!string.IsNullOrEmpty(ffmpeg))
            {
                await factory.SetSettingAsync("transcode_ffmpeg_path",ffmpeg);
                await factory.Services.GetRequiredService<OpenList.Infrastructure.Transcode.TranscodeOptionsProvider>().RefreshAsync();
            }
            var smallPath=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_HLS_SOURCE");
            var small=string.IsNullOrWhiteSpace(smallPath)?SpriteFixture():File.ReadAllBytes(smallPath);
            var smallProfile=LibraryRootDraftEndpoints.DescribeProtectedTranscodeInput(small,hls:true);
            await Assert.That(smallProfile).IsNotNull();
            await factory.WriteFileAsync("primary/Small/small.mp4",small);
            var largePath=factory.ResolvePath("primary/Large/large.mp4");Directory.CreateDirectory(Path.GetDirectoryName(largePath)!);
            var fixture=Environment.GetEnvironmentVariable("OPENLIST_PROTECTED_LARGE_SOURCE");
            if(!string.IsNullOrWhiteSpace(fixture))File.Copy(fixture,largePath);
            else
            {
                var bytes=SpriteFixture();const int length=40*1024*1024;
                using var stream=File.Create(largePath);stream.Write(bytes);
                var box=new byte[8];System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box,(uint)(length-bytes.Length));
                "free"u8.CopyTo(box.AsSpan(4));stream.Write(box);stream.SetLength(length);
            }
            var sourceBytes=new FileInfo(largePath).Length;
            NativeSourceVersion? native;
            using(var input=File.OpenRead(largePath))
            {
                await Assert.That(LibraryRootDraftEndpoints.DescribeLargeMp4(input,default)).IsNotNull();
                native=NativeSourceVersionReader.Capture(input.SafeFileHandle);
            }
            await Assert.That(sourceBytes>LibraryRootDraftEndpoints.TransportMaxBytes).IsTrue();
            var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("hlsDevice",pass);await Login(web,"hlsDevice",pass);
            var lib=await CreateAndScan(web,"/test/primary");long actor;Dictionary<string,(long Item,long File)> entries;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="hlsDevice").Select(u=>u.Id).SingleAsync();
                entries=(await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync()).ToDictionary(f=>f.Path,f=>(f.ItemId,f.Id));
            }
            var s=entries["/test/primary/Small/small.mp4"];var l=entries["/test/primary/Large/large.mp4"];
            await Save(web,"media/manage/content-grade/libraries/"+lib,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Freeze(factory,web,lib,1,actor,transport:true,large:true);
            string Id(char kind,long n)=>kind+n.ToString("x31");
            string Item((long Item,long File) e)=>"/jellyfin/Protected/Items/"+Id('c',e.Item);
            string Root((long Item,long File) e)=>Item(e)+"/Files/"+Id('d',e.File)+"/Hls/";
            const string header="X-OpenList-Protected-Hls",pairPath="/jellyfin/Protected/Pair",
                confirm="/api/media/manage/client/jellyfin/protected/pair/confirm",revoke="/api/media/manage/client/jellyfin/protected/pair/revoke";
            async Task<string> LoginDevice(HttpClient client)
            {
                using var login=await anon.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName",new{Username="hlsDevice",Pw=pass});
                await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var token=(await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString()!;
                client.DefaultRequestHeaders.Remove("X-Emby-Token");client.DefaultRequestHeaders.Add("X-Emby-Token",token);
                return token;
            }
            async Task<string> Pair()
            {
                using var p=await device.PostAsync(pairPath,null);await Assert.That(p.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var code=(await p.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("PairCode").GetString();
                using var approval=await web.PostAsJsonAsync(confirm,new{pairCode=code,libraryId=lib});
                await Assert.That(approval.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await approval.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("receipt").GetString()!;
            }
            async Task Status(HttpClient client,string path,HttpStatusCode status,HttpMethod? method=null,object? data=null,string? token=null)
            {
                using var req=new HttpRequestMessage(method??HttpMethod.Get,path);
                if(data!=null)req.Content=JsonContent.Create(data);
                if(token!=null)req.Headers.Add(header,token);
                using var response=await client.SendAsync(req);
                if(response.StatusCode!=status)throw new Exception($"Unexpected {response.StatusCode} expected {status} for {path.Split('?')[0]}");
            }
            async Task<string> Issue((long Item,long File) entry)
            {
                using var r=await device.PostAsJsonAsync(Item(entry)+"/Hls",new{mediaSourceId=Id('d',entry.File)});
                if(r.StatusCode!=HttpStatusCode.OK)throw new Exception("HLS issue returned "+r.StatusCode);
                var body=await r.Content.ReadFromJsonAsync<JsonElement>();
                await Assert.That(body.GetProperty("ManifestUrl").GetString()).IsEqualTo(Root(entry)+"index.m3u8");
                await Assert.That(r.Headers.CacheControl!.NoStore).IsTrue();
                return body.GetProperty("HlsGrant").GetString()!;
            }
            async Task<byte[]> GetPart(string route,string token,string mime,string? range=null,bool head=false,long? length=null)
            {
                using var req=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,route);
                req.Headers.Add(header,token);if(range!=null)req.Headers.TryAddWithoutValidation("Range",range);
                using var response=await device.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(range==null?HttpStatusCode.OK:HttpStatusCode.PartialContent);
                await Assert.That(response.Headers.CacheControl!.NoStore).IsTrue();
                await Assert.That(response.Headers.GetValues("X-Content-Type-Options").Single()).IsEqualTo("nosniff");
                await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo(mime);
                if(length.HasValue)await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(length.Value);
                return await response.Content.ReadAsByteArrayAsync();
            }
            async Task<int> Play((long Item,long File) entry,string token,string deviceToken,bool longSmall)
            {
                var basePath=Root(entry);var manifest=System.Text.Encoding.UTF8.GetString(await GetPart(basePath+"index.m3u8",token,"application/vnd.apple.mpegurl"));
                await Assert.That(manifest.Contains("#EXT-X-MAP:URI=\"init.mp4\"")&&!manifest.Contains("?")&&!manifest.Contains("http")&&!manifest.Contains(token)).IsTrue();
                var segments=manifest.Split('\n',StringSplitOptions.RemoveEmptyEntries).Where(v=>v.StartsWith('s')&&v.EndsWith(".m4s",StringComparison.Ordinal)).ToArray();
                await Assert.That(segments.Length>0).IsTrue();
                if(longSmall)await Assert.That(segments.Length>=15).IsTrue();
                var init=await GetPart(basePath+"init.mp4",token,"video/mp4");
                var partial=await GetPart(basePath+"init.mp4",token,"video/mp4","bytes=0-7");
                await Assert.That(partial.SequenceEqual(init[..8])).IsTrue();
                await Assert.That((await GetPart(basePath+"init.mp4",token,"video/mp4",head:true,length:init.LongLength)).Length).IsEqualTo(0);
                using var fragments=new MemoryStream();fragments.Write(init);
                foreach(var part in segments)fragments.Write(await GetPart(basePath+part,token,"video/mp4"));
                var info=LibraryRootDraftEndpoints.InspectProtectedTranscodeFragment(fragments.ToArray(),hls:true);
                await Assert.That(info).IsNotNull();
                if(!string.IsNullOrWhiteSpace(ffmpeg)&&File.Exists(ffmpeg))
                {
                    var psi=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                    {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
                    foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-headers",
                        $"X-Emby-Token: {deviceToken}\r\n{header}: {token}\r\n","-seekable","0","-http_seekable","0","-allowed_extensions","mp4,m4s,m3u8",
                        "-i",new Uri(device.BaseAddress!,basePath+"index.m3u8").ToString(),"-an","-progress","pipe:1","-nostats","-f","null","-"})
                        psi.ArgumentList.Add(arg);
                    using var process=new System.Diagnostics.Process{StartInfo=psi};
                    if(!process.Start())throw new Exception("HLS decoder did not start");
                    var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
                    try{await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));}
                    catch(TimeoutException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
                    var progress=await output;var stderr=await errors;
                    if(process.ExitCode!=0){var safe=stderr.Replace(deviceToken,"[device]").Replace(token,"[grant]");throw new Exception("Synthetic device HLS decoder exit "+process.ExitCode+": "+safe[..Math.Min(800,safe.Length)]);}
                    await Assert.That(process.ExitCode).IsEqualTo(0);
                    var frames=progress.Split('\n',StringSplitOptions.RemoveEmptyEntries).Where(line=>line.StartsWith("frame=",StringComparison.Ordinal))
                        .Select(line=>int.Parse(line[6..].Trim(),System.Globalization.CultureInfo.InvariantCulture)).LastOrDefault();
                    await Assert.That(frames).IsEqualTo(info!.VideoSamples);
                    Console.WriteLine($"Protected device HLS actual decode: {frames} frames, {segments.Length} segments");
                }
                return info!.VideoSamples;
            }

            var deviceToken=await LoginDevice(device);await LoginDevice(second);
            await Status(device,Item(s)+"/Hls",HttpStatusCode.NotFound,HttpMethod.Post,new{mediaSourceId=Id('d',s.File)});
            var receipt=await Pair();
            async Task<JsonElement[]> Files((long Item,long File) entry)
            {
                using var response=await device.GetAsync(Item(entry)+"/Files");await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("Items").EnumerateArray().ToArray();
            }
            var smallDto=(await Files(s)).Single();
            await Assert.That(smallDto.GetProperty("SupportsDirectPlay").GetBoolean()).IsTrue();
            await Assert.That(smallDto.GetProperty("SupportsHlsCompatibility").GetBoolean()).IsTrue();
            if(native==null)
            {
                await Assert.That(Environment.GetEnvironmentVariable("OPENLIST_NATIVE_VERSION_STRICT")=="1").IsFalse();
                await Assert.That((await Files(l)).Length).IsEqualTo(0);
            }
            else
            {
                var largeDto=(await Files(l)).Single();
                await Assert.That(largeDto.GetProperty("SupportsDirectPlay").GetBoolean()).IsFalse();
                await Assert.That(largeDto.GetProperty("SupportsHlsCompatibility").GetBoolean()).IsTrue();
            }
            await Status(device,Item(l)+"/Playback",HttpStatusCode.NotFound,HttpMethod.Post,new{mediaSourceId=Id('d',l.File)});
            if(string.IsNullOrEmpty(ffmpeg)||!File.Exists(ffmpeg))return;
            var token=await Issue(s);
            await Status(device,Root(s)+"index.m3u8",HttpStatusCode.NotFound);
            await Status(device,Root(s)+"index.m3u8?grant="+token,HttpStatusCode.NotFound);
            await Status(second,Root(s)+"index.m3u8",HttpStatusCode.NotFound,token:token);
            await Status(device,Root(l)+"index.m3u8",HttpStatusCode.NotFound,token:token);
            await Status(device,Root(s)+"s999.m4s",HttpStatusCode.NotFound,token:token);
            await Status(anon,"/api/media/playback/protected/hls/index.m3u8?grant="+token,HttpStatusCode.NotFound);
            await Status(web,"/api/media/playback/protected/hls",HttpStatusCode.TooManyRequests,HttpMethod.Post,new{itemId=s.Item,fileId=s.File});
            var smallFrames=await Play(s,token,deviceToken,smallProfile!.Seconds>60);
            if(int.TryParse(Environment.GetEnvironmentVariable("OPENLIST_DEVICE_HLS_SMALL_EXPECT_FRAMES"),out var expectedSmall))
                await Assert.That(smallFrames).IsEqualTo(expectedSmall);
            using(var range=new HttpRequestMessage(HttpMethod.Get,Root(s)+"index.m3u8"))
            {
                range.Headers.Add(header,token);range.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,7);
                using var response=await device.SendAsync(range);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestedRangeNotSatisfiable);
            }
            var local=factory.ResolvePath("primary/Small/small.mp4");var stamp=File.GetLastWriteTimeUtc(local);
            var altered=small.ToArray();altered[^1]^=1;File.WriteAllBytes(local,altered);File.SetLastWriteTimeUtc(local,stamp);
            await Status(device,Root(s)+"index.m3u8",HttpStatusCode.NotFound,token:token);
            File.WriteAllBytes(local,small);File.SetLastWriteTimeUtc(local,stamp);
            await Status(device,Root(s)+"index.m3u8",HttpStatusCode.NotFound,token:token);
            // Re-pair to explicitly start a new approval generation.
            await Status(web,revoke,HttpStatusCode.OK,HttpMethod.Post,new{receipt});
            receipt=await Pair();
            await Status(device,Root(s)+"index.m3u8",HttpStatusCode.NotFound,token:token);
            var explicitlyRevoked=await Issue(s);
            await Status(device,"/jellyfin/Protected/Hls/Revoke",HttpStatusCode.NoContent,HttpMethod.Post,token:explicitlyRevoked);
            await Status(device,Root(s)+"index.m3u8",HttpStatusCode.NotFound,token:explicitlyRevoked);
            if(native==null)return;
            var largeToken=await Issue(l);
            var largeFrames=await Play(l,largeToken,deviceToken,false);
            if(int.TryParse(Environment.GetEnvironmentVariable("OPENLIST_DEVICE_HLS_LARGE_EXPECT_FRAMES"),out var expectedLarge))
                await Assert.That(largeFrames).IsEqualTo(expectedLarge);
            // Same length & restored mtime still cannot hide a native file
            // change. Generated bytes must be revoked, not served from cache.
            var largeStamp=File.GetLastWriteTimeUtc(largePath);
            int last;
            using(var source=File.Open(largePath,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                source.Seek(-1,SeekOrigin.End);last=source.ReadByte();source.Seek(-1,SeekOrigin.End);source.WriteByte((byte)(last^1));
            }
            File.SetLastWriteTimeUtc(largePath,largeStamp);
            await Status(device,Root(l)+"index.m3u8",HttpStatusCode.NotFound,token:largeToken);
            using(var source=File.Open(largePath,FileMode.Open,FileAccess.Write,FileShare.None))
            {source.Seek(-1,SeekOrigin.End);source.WriteByte((byte)last);}
            File.SetLastWriteTimeUtc(largePath,largeStamp);
            await Status(device,Root(l)+"index.m3u8",HttpStatusCode.NotFound,token:largeToken);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }
}
