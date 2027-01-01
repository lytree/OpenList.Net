using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Core.Models;
using OpenList.Core.Interfaces;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class ResourceGraphManagementApiTests
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateHardLinkW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newPath,string existingPath,IntPtr securityAttributes);
    private sealed record FixtureIds(long LibraryId, long ItemId, long One, long Two, long Hidden, long TargetA, long TargetB, long TargetC);

    private static async Task<FixtureIds> SeedAsync(TestWebAppFactory factory)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("qa/one.mp4", [1, 2, 3, 4]);
        await factory.WriteFileAsync("qa/two.mp4", [5, 6, 7, 8]);
        await factory.WriteFileAsync("qa/hidden.mp4", [9, 10, 11, 12]);
        foreach (var target in new[] { "target-a", "target-b", "target-c" }) await factory.WriteFileAsync(target + "/fixture.txt", [1]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var library = new MediaLibrary { Name = "Graph QA only", Path = "/test/qa", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetA = new MediaLibrary { Name = "QA target A", Path = "/test/target-a", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetB = new MediaLibrary { Name = "QA target B", Path = "/test/target-b", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetC = new MediaLibrary { Name = "QA public target", Path = "/test/target-c", AutoScan = false, Private = false, CreatedAt = now, UpdatedAt = now };
        db.AddRange(library, targetA, targetB, targetC);
        await db.SaveChangesAsync();
        var item = new MediaItem { LibraryId = library.Id, DirectoryPath = library.Path, Title = "Synthetic work",
            Revision = 2, CreatedAt = now, UpdatedAt = now };
        db.Add(item); await db.SaveChangesAsync();
        MediaFile File(string name) => new() { ItemId = item.Id, Path = "/test/qa/" + name, Size = 4,
            Availability = MediaAvailability.Available, Revision = 3, CreatedAt = now };
        var one = File("one.mp4"); var two = File("two.mp4"); var hidden = File("hidden.mp4");
        db.AddRange(one, two, hidden); await db.SaveChangesAsync();
        db.Add(new MediaDisplaySuppression { FileId = hidden.Id, ItemId = item.Id, LibraryId = library.Id });
        db.AddRange(
            new UserMediaFileState { UserId = 33, ItemId = item.Id, FileId = one.Id, PositionSeconds = 8, AudioTrack = "a0", SubtitleTrack = "s0", UpdatedAt = now },
            new UserMediaFileState { UserId = 34, ItemId = item.Id, FileId = one.Id, PositionSeconds = 3, Watched = false, UpdatedAt = now },
            new UserMediaState { UserId = 33, ItemId = item.Id, Favorite = true, UserRating = 8, ProgressSeconds = 8, UpdatedAt = now },
            new UserMediaState { UserId = 34, ItemId = item.Id, Favorite = false, ProgressSeconds = 3, UpdatedAt = now },
            new MediaWatchSession { UserId = 33, ItemId = item.Id, FileId = one.Id, Token = "synthetic-session-a",
                StartedAt = now.AddMinutes(-1), LastAt = now, LastPositionSeconds = 8, WatchedSeconds = 5 },
            new MediaWatchSession { UserId = 34, ItemId = item.Id, FileId = one.Id, Token = "synthetic-session-b",
                StartedAt = now.AddMinutes(-1), LastAt = now, LastPositionSeconds = 3, WatchedSeconds = 2 });
        await db.SaveChangesAsync();
        return new FixtureIds(library.Id, item.Id, one.Id, two.Id, hidden.Id, targetA.Id, targetB.Id, targetC.Id);
    }

    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path)
            : await client.PostAsJsonAsync("/api/" + path, body);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    private static async Task Login(HttpClient client)
    {
        var login = await Api(client, "auth/login", new { username = "admin", password = "admin" });
        await Assert.That(login.GetProperty("code").GetInt32()).IsEqualTo(200);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("data").GetProperty("token").GetString());
    }

    [Test]
    public async Task Reader_Grant_Admin_UI_Configures_All_Four_Explicit_Scopes_And_Revokes_Source()
    {
        if(!OperatingSystem.IsWindows())return;
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));
            s.AddSingleton(new GlobalTokenEpoch(null));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();using var reader=factory.CreateClient();
        var ids=await SeedAsync(factory);
        long readerId;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var person=new User{Username="grant-reader-qa",PasswordHash=UserService.HashPassword("grant-reader-qa"),CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow};
            db.Users.Add(person);await db.SaveChangesAsync();readerId=person.Id;
        }
        await Login(admin);
        var login=await Api(reader,"auth/login",new{username="grant-reader-qa",password="grant-reader-qa"});
        reader.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("data").GetProperty("token").GetString());
        var path=$"media/manage/works/{ids.ItemId}/resource-graph";
        var preview=await Api(admin,path+"/association/preview",new{fileId=ids.One});
        var association=await Api(admin,path+"/association/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
        await Assert.That(association.GetProperty("code").GetInt32()).IsEqualTo(200);
        var unit=association.GetProperty("data").GetProperty("unitId").GetGuid();
        var inclusion=await Api(admin,path+"/memberships/preview",new{libraryId=ids.TargetA,fileIds=new[]{ids.One}});
        await Assert.That((await Api(admin,path+"/memberships/confirm",new{previewId=inclusion.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()})).GetProperty("code").GetInt32()).IsEqualTo(200);
        var graph=await Api(admin,path);
        await Assert.That(graph.GetProperty("data").GetProperty("readerGrantsEnabled").GetBoolean()).IsTrue();
        var works=await Api(admin,"media/manage/resource-graph/reader-grants/works");
        await Assert.That(works.GetProperty("data").GetProperty("works").EnumerateArray().Single().GetProperty("itemId").GetInt64()).IsEqualTo(ids.ItemId);
        await Assert.That((await Api(admin,$"media/items/{ids.ItemId}?library_id={ids.TargetA}")).GetProperty("code").GetInt32()).IsEqualTo(404);
        using(var forbidden=await reader.GetAsync("/api/media/manage/resource-graph/reader-grants?libraryId="+ids.TargetA))
            await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await Api(reader,$"media/items/{ids.ItemId}?library_id={ids.TargetA}")).GetProperty("code").GetInt32()).IsEqualTo(404);
        var script=Environment.GetEnvironmentVariable("OPENLIST_GRAPH_GRANT_UI_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        var unitRow=graph.GetProperty("data").GetProperty("units").EnumerateArray().Single(x=>x.GetProperty("unitId").GetGuid()==unit);
        var label=unitRow.TryGetProperty("versionLabel",out var val)&&!string.IsNullOrWhiteSpace(val.GetString())?val.GetString()!:unit.ToString();
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        foreach(var arg in new[]{script,admin.BaseAddress!.GetLeftPart(UriPartial.Authority),ids.ItemId.ToString(),ids.TargetA.ToString(),readerId.ToString(),label,ids.One.ToString()})psi.ArgumentList.Add(arg);
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_GRAPH_GRANT_UI_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);
        if(process.ExitCode!=0)throw new InvalidOperationException((await stderr).Replace(token,"[synthetic token redacted]"));
        await Assert.That(output.Contains("PASS no runtime errors 390 dark")).IsTrue();
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var grants=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().ToListAsync();
            await Assert.That(grants.Count).IsEqualTo(4);
            await Assert.That(grants.All(x=>x.UserId==readerId&&x.LibraryId==ids.TargetA)).IsTrue();
            var source=grants.Single(x=>x.FileId==ids.One);
            await Assert.That(source.Allowed).IsFalse();
            await Assert.That(source.Revision).IsEqualTo(2L);
        }
        var visible=await Api(reader,$"media/items/{ids.ItemId}/files?library_id={ids.TargetA}");
        await Assert.That(visible.GetProperty("data").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task Explicit_Consumer_Grants_Scope_Real_Readers_And_Share_Only_Confirmed_Unit_Progress()
    {
        if(!OperatingSystem.IsWindows())return;
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));
            s.AddSingleton(new GlobalTokenEpoch(null));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();using var reader=factory.CreateClient();using var guest=factory.CreateClient();
        var ids=await SeedAsync(factory);
        long readerId;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var u=new OpenList.Core.Models.User{Username="reader-qa",PasswordHash=UserService.HashPassword("reader-qa"),CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow};
            db.Users.Add(u);await db.SaveChangesAsync();readerId=u.Id;
        }
        await factory.WriteFileAsync("qa/one.en.srt","1\n00:00:00,000 --> 00:00:01,000\nsynthetic"u8.ToArray());
        await factory.WriteFileAsync("qa/hidden.en.srt","hidden"u8.ToArray());
        await factory.WriteFileAsync("qa/unrelated.srt","unrelated"u8.ToArray());
        await factory.WriteFileAsync("qa/cover.png",Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aV1sAAAAASUVORK5CYII="));
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.ItemId);item.PosterPath="/test/qa/cover.png";await db.SaveChangesAsync();
        }
        await Login(admin);
        var login=await Api(reader,"auth/login",new{username="reader-qa",password="reader-qa"});
        await Assert.That(login.GetProperty("code").GetInt32()).IsEqualTo(200);
        reader.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("data").GetProperty("token").GetString());
        var path=$"media/manage/works/{ids.ItemId}/resource-graph";
        async Task<Guid> Associate(long fileId,Guid? existingUnitId)
        {
            var preview=await Api(admin,path+"/association/preview",new{fileId,existingUnitId});
            await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
            var confirm=await Api(admin,path+"/association/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
            await Assert.That(confirm.GetProperty("code").GetInt32()).IsEqualTo(200);
            return confirm.GetProperty("data").GetProperty("unitId").GetGuid();
        }
        var unit=await Associate(ids.One,null);
        await Assert.That(await Associate(ids.Two,unit)).IsEqualTo(unit);
        var target=await Api(admin,path+"/memberships/preview",new{libraryId=ids.TargetA,fileIds=new[]{ids.One,ids.Two}});
        await Assert.That(target.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin,path+"/memberships/confirm",new{previewId=target.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()})).GetProperty("code").GetInt32()).IsEqualTo(200);
        var direct=$"media/items/{ids.ItemId}";
        var targetScope=$"?library_id={ids.TargetA}";
        await Assert.That((await Api(reader,direct+targetScope)).GetProperty("code").GetInt32()).IsEqualTo(404);
        await Assert.That((await Api(guest,direct)).GetProperty("code").GetInt32()).IsEqualTo(404);
        var grantPath="media/manage/resource-graph/reader-grants";
        using(var forbidden=await reader.PostAsJsonAsync("/api/"+grantPath,new{requestId=Guid.NewGuid(),userId=readerId,libraryId=ids.TargetA,itemId=0,unitId=Guid.Empty,fileId=0,allowed=true}))
            await Assert.That((int)forbidden.StatusCode).IsEqualTo(403);
        async Task Grant(long uid,long library,long item,Guid unitId,long file,bool allowed=true,long? revision=null)
        {
            var result=await Api(admin,grantPath,new{requestId=Guid.NewGuid(),userId=uid,libraryId=library,itemId=item,unitId,fileId=file,allowed,expectedRevision=revision});
            await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        }
        await Grant(readerId,ids.TargetA,0,Guid.Empty,0);
        await Grant(readerId,ids.TargetA,ids.ItemId,Guid.Empty,0);
        await Grant(readerId,ids.TargetA,ids.ItemId,unit,0);
        await Grant(readerId,ids.TargetA,ids.ItemId,unit,ids.One);
        var metadata=await Api(reader,direct+targetScope);
        await Assert.That(metadata.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(metadata.ToString().Contains("/test/qa")).IsFalse();
        await Assert.That(metadata.GetProperty("data").GetProperty("library_id").GetInt64()).IsEqualTo(ids.TargetA);
        var subs=await Api(reader,direct+"/subtitles"+targetScope);
        await Assert.That(subs.GetProperty("data").GetArrayLength()).IsEqualTo(1);
        await Assert.That(subs.ToString().Contains("one.en.srt")).IsTrue();
        using(var hiddenSub=await reader.GetAsync("/api/"+direct+"/subtitles/raw"+targetScope+"&file=%2Ftest%2Fqa%2Fhidden.en.srt"))
            await Assert.That(hiddenSub.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var shownSub=await reader.GetAsync("/api/"+direct+"/subtitles/raw"+targetScope+"&file=%2Ftest%2Fqa%2Fone.en.srt"))
            await Assert.That(shownSub.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using(var image=await reader.GetAsync("/api/"+direct+"/image"+targetScope))
            await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await Api(reader,direct+$"?library_id={ids.LibraryId}")).GetProperty("code").GetInt32()).IsEqualTo(404);
        var listing=await Api(reader,"media/items"+targetScope);
        await Assert.That(listing.GetProperty("data").GetProperty("total").GetInt32()).IsEqualTo(1);
        var files=await Api(reader,direct+"/files"+targetScope);
        await Assert.That(files.GetProperty("data").GetArrayLength()).IsEqualTo(1);
        await Assert.That(files.ToString().Contains("two.mp4")).IsFalse();
        using(var stream=await reader.GetAsync("/api/"+direct+"/stream"+targetScope+"&file=%2Ftest%2Fqa%2Fone.mp4"))
            await Assert.That((int)stream.StatusCode).IsEqualTo(200);
        using(var stream=await reader.GetAsync("/api/"+direct+"/stream"+targetScope+"&file=%2Ftest%2Fqa%2Ftwo.mp4"))
            await Assert.That((int)stream.StatusCode).IsEqualTo(404);
        var state=await Api(reader,$"media/files/{ids.One}/state"+targetScope,new{position_seconds=20,expected_unit_revision=0,audio_track="original"});
        await Assert.That(state.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(reader,"media/in-progress"+targetScope)).GetProperty("data").GetProperty("total").GetInt32()).IsEqualTo(1);
        if(Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN")=="1")
        {
            using var jelly=factory.CreateClient();
            using var authReq=new HttpRequestMessage(HttpMethod.Post,"/jellyfin/Users/AuthenticateByName"){Content=JsonContent.Create(new{Username="reader-qa",Pw="reader-qa"})};
            authReq.Headers.TryAddWithoutValidation("Authorization","MediaBrowser Client=\"QA\", Device=\"Synthetic\", DeviceId=\"graph-test\", Version=\"1\"");
            using var auth=await jelly.SendAsync(authReq);
            await Assert.That(auth.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var authJson=JsonDocument.Parse(await auth.Content.ReadAsStringAsync()).RootElement;
            jelly.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",authJson.GetProperty("AccessToken").GetString());
            var itemCode="c"+ids.ItemId.ToString("x31");var fileCode="d"+ids.One.ToString("x31");var hiddenCode="d"+ids.Hidden.ToString("x31");
            var playback=$"/jellyfin/Items/{itemCode}/PlaybackInfo{targetScope}&MediaSourceId={fileCode}";
            using var first=await jelly.GetAsync(playback);
            await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var firstInfo=JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
            var session=firstInfo.GetProperty("PlaySessionId").GetString();
            using var second=await jelly.GetAsync(playback);
            var oldSession=JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement.GetProperty("PlaySessionId").GetString();
            var source=firstInfo.GetProperty("MediaSources")[0];
            var stream=source.GetProperty("DirectStreamUrl").GetString();
            using(var bytes=await jelly.GetAsync("/jellyfin"+stream))
            {
                await Assert.That(bytes.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await bytes.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2,3,4})).IsTrue();
            }
            using(var denied=await jelly.GetAsync($"/jellyfin/Videos/{itemCode}/stream{targetScope}&MediaSourceId={hiddenCode}"))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using(var image=await jelly.GetAsync($"/jellyfin/Items/{itemCode}/Images/Primary{targetScope}"))
                await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using var progress=await jelly.PostAsJsonAsync("/jellyfin/Sessions/Playing/Progress",new{ItemId=itemCode,MediaSourceId=fileCode,PlaySessionId=session,PositionTicks=20L*TimeSpan.TicksPerSecond});
            await Assert.That(progress.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            using var late=await jelly.PostAsJsonAsync("/jellyfin/Sessions/Playing/Progress",new{ItemId=itemCode,MediaSourceId=fileCode,PlaySessionId=oldSession,PositionTicks=3L*TimeSpan.TicksPerSecond});
            await Assert.That(late.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        }
        await Grant(readerId,ids.TargetA,ids.ItemId,unit,ids.Two);
        var targetB=await Api(admin,path+"/memberships/preview",new{libraryId=ids.TargetB,fileIds=new[]{ids.One}});
        await Assert.That(targetB.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin,path+"/memberships/confirm",new{previewId=targetB.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()})).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Grant(readerId,ids.TargetB,0,Guid.Empty,0);
        await Grant(readerId,ids.TargetB,ids.ItemId,Guid.Empty,0);
        await Grant(readerId,ids.TargetB,ids.ItemId,unit,0);
        await Grant(readerId,ids.TargetB,ids.ItemId,unit,ids.One);
        var script=Environment.GetEnvironmentVariable("OPENLIST_GRAPH_READER_EDGE_SCRIPT");
        if(!string.IsNullOrWhiteSpace(script))
        {
            var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
            psi.ArgumentList.Add(script);psi.ArgumentList.Add(reader.BaseAddress!.GetLeftPart(UriPartial.Authority));
            psi.ArgumentList.Add(ids.ItemId.ToString());psi.ArgumentList.Add(ids.TargetA.ToString());psi.ArgumentList.Add(ids.TargetB.ToString());
            var token=reader.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_GRAPH_READER_EDGE_TOKEN"]=token;
            using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
            var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
            var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);
            if(process.ExitCode!=0)throw new InvalidOperationException((await stderr).Replace(token,"[synthetic token redacted]"));
            await Assert.That(output.Contains("PASS no runtime error 390 dark")).IsTrue();
        }
        var states=(await Api(reader,direct+"/file-states"+targetScope)).GetProperty("data").EnumerateArray().ToArray();
        await Assert.That(states.Length).IsEqualTo(2);
        await Assert.That(states.All(x=>x.GetProperty("position_seconds").GetInt32()==20)).IsTrue();
        await Assert.That(states.Single(x=>x.GetProperty("file_id").GetInt64()==ids.Two).GetProperty("audio_track").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That((await Api(reader,$"media/files/{ids.Two}/state"+targetScope,new{position_seconds=3,expected_unit_revision=0})).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Grant(readerId,ids.TargetA,ids.ItemId,unit,ids.One,false,1);
        await Assert.That((await Api(reader,direct+"/files"+targetScope)).GetProperty("data").GetArrayLength()).IsEqualTo(1);
        await Assert.That((await Api(reader,$"media/files/{ids.One}/state"+targetScope,new{position_seconds=12,expected_unit_revision=1})).GetProperty("code").GetInt32()).IsEqualTo(404);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That(await db.UserMediaFileStates.AsNoTracking().SingleAsync(x=>x.UserId==33&&x.FileId==ids.One)).IsNotNull();
            await Assert.That((await db.UserMediaFileStates.AsNoTracking().SingleAsync(x=>x.UserId==33&&x.FileId==ids.One)).PositionSeconds).IsEqualTo(8);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x=>x.UserId==readerId&&x.UnitId==unit)).PositionSeconds).IsEqualTo(20);
        }
    }
    [Test]
    public async Task Default_Runtime_Closed_And_Anonymous_Management_Is_Denied()
    {
        await using var factory = new TestWebAppFactory(false);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var guest = factory.CreateClient();
        await Assert.That(admin.BaseAddress!.IsLoopback && admin.BaseAddress.Port != 5244).IsTrue();
        var ids = await SeedAsync(factory);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        using var anonymous = await guest.GetAsync("/api/" + path);
        await Assert.That((int)anonymous.StatusCode).IsEqualTo(401);
        await Login(admin);
        var status = (await Api(admin, path)).GetProperty("data");
        await Assert.That(status.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(status.GetProperty("readerGrantsEnabled").GetBoolean()).IsFalse();
        await Assert.That((await Api(admin,"media/manage/resource-graph/reader-grants/works")).GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That((await Api(admin, "media/manage/resource-intake/status")).GetProperty("data").GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That((await Api(admin, $"media/manage/resource-intake/libraries/{ids.LibraryId}/preview", new { origin="scan_preview" })).GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That(status.GetProperty("transferEnabled").GetBoolean()).IsFalse();
        await Assert.That((await Api(admin, path + "/ownership/transfer/preview", new { targetLibraryId = ids.TargetA, expectedOwnershipRevision = 1 })).GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That(status.GetProperty("visibility").GetString()).IsEqualTo("shadow_only");
        await Assert.That(status.GetProperty("files").GetArrayLength()).IsEqualTo(2);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = Guid.NewGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(403);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task Isolated_Ntfs_Manual_Preview_Confirm_Requires_Same_Session_Current_Native_Source_And_Exact_Receipt()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That((await Api(admin, path)).GetProperty("data").GetProperty("enabled").GetBoolean()).IsFalse();
            await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("code").GetInt32()).IsEqualTo(403);
            return;
        }
        var status = (await Api(admin, path)).GetProperty("data");
        await Assert.That(status.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(status.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Hidden })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/" + path + "/association/preview")
        { Content = JsonContent.Create(new { fileId = ids.One }) };
        crossOrigin.Headers.TryAddWithoutValidation("Origin", "https://outside.invalid");
        using (var rejected = await admin.SendAsync(crossOrigin))
            await Assert.That((await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetInt32()).IsEqualTo(403);
        var previewResponse = await Api(admin, path + "/association/preview", new { fileId = ids.One });
        await Assert.That(previewResponse.GetProperty("code").GetInt32()).IsEqualTo(200);
        var preview = previewResponse.GetProperty("data");
        await Assert.That(preview.GetProperty("visibility").GetString()).IsEqualTo("shadow_only");
        await Assert.That(preview.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        var previewId = preview.GetProperty("previewId").GetGuid();
        var requestId = Guid.NewGuid();
        var confirm = new { previewId, requestId };
        await Assert.That((await Api(other, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var before = factory.Services.CreateScope())
            await Assert.That(await before.ServiceProvider.GetRequiredService<OpenListDbContext>().Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(0);
        var result = await Api(admin, path + "/association/confirm", confirm);
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        var associated = result.GetProperty("data");
        var resource = associated.GetProperty("resourceId").GetGuid();
        var unit = associated.GetProperty("unitId").GetGuid();
        await Assert.That((await Api(admin, path + "/association/confirm", confirm)).GetProperty("data").GetProperty("resourceId").GetGuid()).IsEqualTo(resource);
        await Assert.That((await Api(other, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = Guid.NewGuid(), requestId })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);

        var second = await Api(admin, path + "/association/preview", new { fileId = ids.Two, existingUnitId = unit });
        await Assert.That(second.GetProperty("code").GetInt32()).IsEqualTo(200);
        var secondPreview = second.GetProperty("data").GetProperty("previewId").GetGuid();
        var physical = factory.ResolvePath("qa/two.mp4");
        var stamp = System.IO.File.GetLastWriteTimeUtc(physical);
        System.IO.File.Move(physical, factory.ResolvePath("qa/two-replaced-original.tmp"));
        await System.IO.File.WriteAllBytesAsync(physical, [21, 22, 23, 24]);
        System.IO.File.SetLastWriteTimeUtc(physical, stamp);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = secondPreview, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var targets = await Api(admin, path + "/membership-targets");
        await Assert.That(targets.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(targets.GetProperty("data").GetProperty("targets").GetArrayLength()).IsEqualTo(3);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.One, ids.One } })).GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.Two } })).GetProperty("code").GetInt32()).IsEqualTo(409);

        var membershipPreviewResponse = await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.One } });
        await Assert.That(membershipPreviewResponse.GetProperty("code").GetInt32()).IsEqualTo(200);
        var membershipPreview = membershipPreviewResponse.GetProperty("data");
        await Assert.That(membershipPreview.GetProperty("sources").GetArrayLength()).IsEqualTo(1);
        await Assert.That(membershipPreview.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        var membershipRequest = new { previewId = membershipPreview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        await Assert.That((await Api(other, path + "/memberships/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var membershipConfirmed = await Api(admin, path + "/memberships/confirm", membershipRequest);
        await Assert.That(membershipConfirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(membershipConfirmed.GetProperty("data").GetProperty("libraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That((await Api(admin, path + "/memberships/confirm", membershipRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(2L);
        await Assert.That((await Api(admin, path + "/association/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);

        // Scope changes only update this library's planned matrix. No legacy source,
        // resource identity, playback unit, or other membership is removed.
        var scopePreview = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "replace_sources" })).GetProperty("data");
        await Assert.That(scopePreview.GetProperty("operation").GetString()).IsEqualTo("replace_sources");
        var scopeRequest = new { previewId = scopePreview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "replace_sources" };
        await Assert.That((await Api(admin, path + "/memberships/confirm", scopeRequest)).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin, path + "/memberships/confirm", scopeRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(3L);
        await Assert.That((await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "replace_sources" })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var state = factory.Services.CreateScope())
        {
            var db = state.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.LibraryId)).Status).IsEqualTo("included");
        }
        var restoreScope = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = new[] { ids.One }, action = "replace_sources" })).GetProperty("data");
        await Assert.That((await Api(admin, path + "/memberships/confirm", new
            { previewId = restoreScope.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "replace_sources" })).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.LibraryId, fileIds = Array.Empty<long>(), action = "remove" })).GetProperty("code").GetInt32()).IsEqualTo(409);

        // An unavailable secondary root can be removed without any physical-path
        // operation by the application. We temporarily move only the test fixture.
        var targetPhysical = factory.ResolvePath("target-a");
        var unavailableTarget = factory.ResolvePath("target-a-unavailable");
        Directory.Move(targetPhysical, unavailableTarget);
        var removal = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "remove" })).GetProperty("data");
        await Assert.That(removal.GetProperty("plannedSourceCount").GetInt32()).IsEqualTo(1);
        var removalRequest = new { previewId = removal.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "remove" };
        await Assert.That((await Api(other, path + "/memberships/confirm", removalRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var removed = await Api(admin, path + "/memberships/confirm", removalRequest);
        await Assert.That(removed.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(removed.GetProperty("data").GetProperty("status").GetString()).IsEqualTo("excluded");
        await Assert.That((await Api(admin, path + "/memberships/confirm", removalRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(5L);
        using (var state = factory.Services.CreateScope())
        {
            var db = state.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.Set<MediaLibraryItemLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That(System.IO.File.Exists(factory.ResolvePath("qa/one.mp4"))).IsTrue();
        }
        Directory.Move(unavailableTarget, targetPhysical);
        var reincludeTargets = (await Api(admin, path + "/membership-targets")).GetProperty("data").GetProperty("targets").EnumerateArray();
        await Assert.That(reincludeTargets.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA).GetProperty("reinclude").GetBoolean()).IsTrue();
        var reinclude = (await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA,
            fileIds = new[] { ids.One } })).GetProperty("data");
        await Assert.That(reinclude.GetProperty("operation").GetString()).IsEqualTo("reinclude");
        await Assert.That((await Api(admin, path + "/memberships/confirm", new
            { previewId = reinclude.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(200);
        // Source changed outside the application after membership preview,
        // while logical file ID, path, byte count and last-write time remain the same.
        var staleMembership = await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = new[] { ids.One } });
        await Assert.That(staleMembership.GetProperty("code").GetInt32()).IsEqualTo(200);
        var onePhysical = factory.ResolvePath("qa/one.mp4");
        var oneStamp = System.IO.File.GetLastWriteTimeUtc(onePhysical);
        System.IO.File.Move(onePhysical, factory.ResolvePath("qa/one-replaced-original.tmp"));
        await System.IO.File.WriteAllBytesAsync(onePhysical, [31, 32, 33, 34]);
        System.IO.File.SetLastWriteTimeUtc(onePhysical, oneStamp);
        await Assert.That((await Api(admin, path + "/memberships/confirm", new { previewId = staleMembership.GetProperty("data").GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = new[] { ids.One } })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var metadata = (await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = Array.Empty<long>() })).GetProperty("data");
        await Assert.That(metadata.GetProperty("mode").GetString()).IsEqualTo("metadata_only");
        await Assert.That(metadata.GetProperty("sources").GetArrayLength()).IsEqualTo(0);
        var metadataConfirm = await Api(admin, path + "/memberships/confirm", new { previewId = metadata.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        await Assert.That(metadataConfirm.GetProperty("code").GetInt32()).IsEqualTo(200);
        var graphStatus = (await Api(admin, path)).GetProperty("data");
        var membershipRows = graphStatus.GetProperty("memberships").EnumerateArray().ToArray();
        await Assert.That(membershipRows.Length).IsEqualTo(3);
        await Assert.That(membershipRows.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA).GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(1);
        await Assert.That(membershipRows.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetB).GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(0);
        await Assert.That(graphStatus.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        using (var changeVisibility = factory.Services.CreateScope())
        {
            var db = changeVisibility.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var primary = await db.MediaLibraries.SingleAsync(x => x.Id == ids.LibraryId);
            primary.Private = true;
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetC, fileIds = Array.Empty<long>() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var visibilityStatus = (await Api(admin, path)).GetProperty("data").GetProperty("memberships").EnumerateArray()
            .Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA);
        await Assert.That(visibilityStatus.GetProperty("reason").GetString()).IsEqualTo("resource_graph_target_visibility_conflict");
        await Assert.That(visibilityStatus.GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(admin, path + "/memberships/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var verify = factory.Services.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(7);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync()).IsEqualTo(3);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == ids.TargetA)).IsEqualTo(1);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == ids.TargetB)).IsEqualTo(0);
            var proof = await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(ids.ItemId, ids.One, resource, default);
            await Assert.That(proof is { Length: 64 } && proof.All(Uri.IsHexDigit)).IsTrue();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That(await db.UserMediaFileStates.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 34)).PositionSeconds).IsEqualTo(3L);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).AudioTrack).IsEqualTo("a0");
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).SubtitleTrack).IsEqualTo("s0");
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 34)).PositionSeconds).IsEqualTo(3L);
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 33)).Favorite).IsTrue();
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 33)).UserRating).IsEqualTo(8);
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 34)).Favorite).IsFalse();
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.MediaWatchSessions.SingleAsync(x => x.UserId == 33)).WatchedSeconds).IsEqualTo(5L);
            await Assert.That((await db.MediaWatchSessions.SingleAsync(x => x.UserId == 34)).WatchedSeconds).IsEqualTo(2L);
            var lib = await db.MediaLibraries.SingleAsync(x => x.Id == ids.LibraryId);
            db.Add(new MediaContentDraft { LibraryId = lib.Id, PrimaryIdentity = lib.RootIdentity, PrimaryVersion = lib.RootVersion,
                Revision = 1, UpdatedBy = 1, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var blocked = (await Api(admin, path)).GetProperty("data");
        await Assert.That(blocked.GetProperty("reason").GetString()).IsEqualTo("resource_graph_protected");
        await Assert.That(blocked.TryGetProperty("files", out _)).IsFalse();
        await Assert.That((await Api(admin, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Two })).GetProperty("code").GetInt32()).IsEqualTo(409);
    }

    [Test]
    public async Task Isolated_Real_Edge_Management_When_Explicitly_Requested()
    {
        var script = Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_GRAPH_EDGE_SCRIPT");
        if (string.IsNullOrWhiteSpace(script)) return; // explicit opt-in browser fixture
        if (!OperatingSystem.IsWindows() || !System.IO.File.Exists(script)) throw new InvalidOperationException("invalid isolated Edge script");
        await using var factory = new TestWebAppFactory(false, s => s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin);
        var address = admin.BaseAddress!;
        await Assert.That(address.IsLoopback && address.Port != 5244 && address.Port != 8787).IsTrue();
        var psi = new System.Diagnostics.ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(script)!
        };
        foreach (var arg in new[] { script, address.GetLeftPart(UriPartial.Authority), ids.ItemId.ToString(), ids.One.ToString() })
            psi.ArgumentList.Add(arg);
        var browserToken = admin.DefaultRequestHeaders.GetValues("Authorization").Single();
        psi.Environment["OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN"] = browserToken;
        using var process = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Edge runner unavailable");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var output = (await stdout).Replace(browserToken, "[synthetic token redacted]");
        var error = (await stderr).Replace(browserToken, "[synthetic token redacted]");
        Console.WriteLine(output);
        if (process.ExitCode != 0) throw new InvalidOperationException("isolated Edge resource graph failed: " + error);
        await Assert.That(output.Contains("PASS real retry reuses exact ticket and request") && output.Contains("PASS actual inclusion exact receipt replay") && output.Contains("PASS actual removal exact action and request replay") && output.Contains("PASS actual explicit reinclusion keeps original resource identity")).IsTrue();
    }

    [Test]
    public async Task Shadow_Ownership_Transfer_Requires_Explicit_Confirmation_And_Leaves_Legacy_Consumers_Unchanged()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        var transfer = path + "/ownership/transfer";
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That((await Api(admin, transfer + "/preview", new { targetLibraryId = ids.TargetA, expectedOwnershipRevision = 1 })).GetProperty("code").GetInt32()).IsEqualTo(403);
            return;
        }
        var assoc = (await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("data");
        var resource = (await Api(admin, path + "/association/confirm", new { previewId = assoc.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("data").GetProperty("resourceId").GetGuid();
        async Task Include(long target)
        {
            var p = (await Api(admin, path + "/memberships/preview", new { libraryId = target, fileIds = Array.Empty<long>() })).GetProperty("data");
            await Assert.That((await Api(admin, path + "/memberships/confirm", new { previewId = p.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(200);
        }
        async Task<long> Revision() => (await Api(admin, path)).GetProperty("data").GetProperty("ownershipRevision").GetInt64();
        async Task<JsonElement> Preview(long target, long revision) => await Api(admin, transfer + "/preview", new { targetLibraryId = target, expectedOwnershipRevision = revision });
        await Include(ids.TargetA);
        var stale = (await Preview(ids.TargetA, await Revision())).GetProperty("data").GetProperty("previewId").GetGuid();
        await Include(ids.TargetB);
        await Assert.That((await Api(admin, transfer + "/confirm", new { previewId = stale, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Preview(ids.TargetC, await Revision())).GetProperty("code").GetInt32()).IsEqualTo(409);
        var preview = (await Preview(ids.TargetA, await Revision())).GetProperty("data");
        await Assert.That(preview.GetProperty("productionAuthorityUnchanged").GetBoolean()).IsTrue();
        var cmd = new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        await Assert.That((await Api(other, transfer + "/confirm", cmd)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var transferResponse = await Api(admin, transfer + "/confirm", cmd); if (transferResponse.GetProperty("code").GetInt32() != 200) throw new InvalidOperationException(transferResponse.GetRawText()); var result = transferResponse.GetProperty("data");
        await Assert.That(result.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That((await Api(admin, transfer + "/confirm", cmd)).GetProperty("data").GetProperty("consumerStatus").GetString()).IsEqualTo("shadow_only_not_migrated");
        var state = (await Api(admin, path)).GetProperty("data");
        await Assert.That(state.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(state.GetProperty("transferEnabled").GetBoolean()).IsTrue();
        await Assert.That(state.GetProperty("legacyLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That(state.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That(state.GetProperty("reason").GetString()).IsEqualTo("resource_graph_consumer_migration_pending");
        await Assert.That((await Preview(ids.TargetB, await Revision())).GetProperty("message").GetString()).IsEqualTo("resource_graph_transfer_frozen");
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Two })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync(x => x.Id == ids.ItemId)).LibraryId).IsEqualTo(ids.LibraryId);
            await Assert.That((await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==ids.One)).ResourceId).IsEqualTo(resource);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync(x=>x.ItemId==ids.ItemId && x.Status=="included")).IsEqualTo(3);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x=>x.ItemId==ids.ItemId)).IsEqualTo(1);
            await Assert.That((await db.Set<UserMediaState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==33)).Favorite).IsTrue();
            await Assert.That((await db.Set<UserMediaFileState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==33)).PositionSeconds).IsEqualTo(8);
            await Assert.That((await db.Set<UserMediaFileState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==34)).PositionSeconds).IsEqualTo(3);
            await Assert.That(await db.Set<MediaWatchSession>().CountAsync(x=>x.ItemId==ids.ItemId)).IsEqualTo(2);
        }
        var revert = (await Preview(ids.LibraryId, await Revision())).GetProperty("data");
        await Assert.That((await Api(admin, transfer + "/confirm", new { previewId = revert.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("data").GetProperty("consumerStatus").GetString()).IsEqualTo("legacy_authority");
        var restored = (await Api(admin, path)).GetProperty("data");
        await Assert.That(restored.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(restored.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That((await Api(admin, transfer + "/confirm", cmd)).GetProperty("code").GetInt32()).IsEqualTo(409);
    }

    [Test]
    public async Task Three_Intake_Origins_Only_Review_Real_Candidates_And_Never_Create_Resources_Or_Grants()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var root = $"media/manage/resource-intake/libraries/{ids.LibraryId}";
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That((await Api(admin, root + "/preview", new { origin = "scan_preview" })).GetProperty("code").GetInt32()).IsEqualTo(403);
            return;
        }
        await factory.WriteFileAsync("qa/new.mp4", [9, 8, 7, 6]);
        await factory.WriteFileAsync("qa/downloads/done.mp4", [7, 7, 7]);
        long completed, pending;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var now = DateTimeOffset.UtcNow;
            var done = new MediaDownload { LibraryId = ids.LibraryId, Status = MediaDownloadStatus.Completed,
                TargetDirectory = "/test/qa/downloads", CompletedAt = now, UpdatedAt = now, CreatedAt = now, IngestedAt = now,
                Tool = "synthetic", Url = "synthetic-private-value" };
            var queued = new MediaDownload { LibraryId = ids.LibraryId, Status = MediaDownloadStatus.Cancelled,
                TargetDirectory = "/test/qa/downloads", UpdatedAt = now, CreatedAt = now, Tool = "synthetic" };
            db.AddRange(done, queued); await db.SaveChangesAsync();
            completed = done.Id; pending = queued.Id;
        }
        var graph = $"media/manage/works/{ids.ItemId}/resource-graph";
        var assoc = (await Api(admin, graph + "/association/preview", new { fileId = ids.One })).GetProperty("data");
        var associated = (await Api(admin, graph + "/association/confirm", new { previewId = assoc.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("data");
        var resource = associated.GetProperty("resourceId").GetGuid();
        var scanResponse = await Api(admin, root + "/preview", new { origin = "scan_preview" });
        if (scanResponse.GetProperty("code").GetInt32() != 200) throw new InvalidOperationException(scanResponse.GetRawText());
        var scan = scanResponse.GetProperty("data");
        await Assert.That(scan.GetProperty("readOnly").GetBoolean()).IsTrue();
        await Assert.That(scan.GetProperty("schedulerHook").GetBoolean()).IsFalse();
        await Assert.That(scan.GetProperty("associationAllowed").GetBoolean()).IsFalse();
        var candidates = scan.GetProperty("candidates").EnumerateArray().ToArray();
        await Assert.That(candidates.Length).IsEqualTo(4);
        await Assert.That(candidates.Any(x => x.GetProperty("path").GetString()!.Contains("hidden.mp4"))).IsFalse();
        var known = candidates.Single(x=>x.GetProperty("path").GetString()=="/test/qa/one.mp4");
        await Assert.That(known.GetProperty("state").GetString()).IsEqualTo("catalog_path_review");
        await Assert.That(known.GetProperty("fileId").GetInt64()).IsEqualTo(ids.One);
        var found = candidates.Single(x=>x.GetProperty("path").GetString()=="/test/qa/new.mp4");
        await Assert.That(found.GetProperty("state").GetString()).IsEqualTo("unindexed_review");
        var selected = new { previewId = scan.GetProperty("previewId").GetGuid(), candidateIds = new[] { found.GetProperty("candidateId").GetGuid() } };
        await Assert.That((await Api(other, root + "/review", selected)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, root + "/review", new { selected.previewId, candidateIds = new[] { Guid.NewGuid() } })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var reviewed = (await Api(admin, root + "/review", selected)).GetProperty("data");
        await Assert.That(reviewed.GetProperty("reviewed").GetArrayLength()).IsEqualTo(1);
        await Assert.That(reviewed.GetProperty("persisted").GetBoolean()).IsFalse();
        await Assert.That(reviewed.GetProperty("playbackGrant").GetBoolean()).IsFalse();
        var manual = (await Api(admin, root + "/preview", new { origin = "manual_selection", paths = new[] { "/test/qa/new.mp4" } })).GetProperty("data");
        var manualRow = manual.GetProperty("candidates")[0];
        await Assert.That(manualRow.GetProperty("path").GetString()).IsEqualTo("/test/qa/new.mp4");
        var physical = factory.ResolvePath("qa/new.mp4");
        var stamp = File.GetLastWriteTimeUtc(physical);
        File.Move(physical, factory.ResolvePath("qa/original-unindexed.tmp"));
        await File.WriteAllBytesAsync(physical, [1, 1, 1, 1]);
        File.SetLastWriteTimeUtc(physical, stamp);
        await Assert.That((await Api(admin, root + "/review", new { previewId=manual.GetProperty("previewId").GetGuid(),
            candidateIds = new[] { manualRow.GetProperty("candidateId").GetGuid() } })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, root + "/preview", new { origin = "completed_download", downloadId = pending })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, root + "/preview", new { origin = "completed_download", downloadId = completed, paths = new[] { "/test/qa/new.mp4" } })).GetProperty("code").GetInt32()).IsEqualTo(400);
        var listDownloads = await Api(admin, root + "/completed-downloads");
        await Assert.That(listDownloads.GetProperty("data").GetProperty("downloads").GetArrayLength()).IsEqualTo(1);
        await Assert.That(listDownloads.GetRawText().Contains("synthetic-private-value",StringComparison.Ordinal)).IsFalse();
        var downloadResponse = await Api(admin, root + "/preview", new { origin = "completed_download", downloadId = completed });
        if (downloadResponse.GetProperty("code").GetInt32() != 200) throw new InvalidOperationException(downloadResponse.GetRawText());
        await Assert.That(downloadResponse.GetRawText().Contains("synthetic-private-value", StringComparison.Ordinal)).IsFalse();
        var download = downloadResponse.GetProperty("data");
        await Assert.That(download.GetProperty("candidates").GetArrayLength()).IsEqualTo(1);
        await Assert.That(download.GetProperty("candidates")[0].GetProperty("path").GetString()).IsEqualTo("/test/qa/downloads/done.mp4");
        var downloadReview = (await Api(admin, root + "/review", new { previewId=download.GetProperty("previewId").GetGuid(),
            candidateIds = new[] { download.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid() } })).GetProperty("data");
        await Assert.That(downloadReview.GetProperty("persisted").GetBoolean()).IsFalse();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceDiscoveryCandidate>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(3);
            await Assert.That((await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==ids.One)).ResourceId).IsEqualTo(resource);
            await Assert.That(await db.Set<UserMediaState>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<MediaWatchSession>().CountAsync()).IsEqualTo(2);
            var changed = await db.MediaDownloads.SingleAsync(x=>x.Id==completed);
            changed.Status = MediaDownloadStatus.Cancelled; await db.SaveChangesAsync();
        }
        await Assert.That((await Api(admin, root + "/review", new { previewId=download.GetProperty("previewId").GetGuid(),
            candidateIds = new[] { download.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid() } })).GetProperty("code").GetInt32()).IsEqualTo(409);

        await Assert.That((await Api(admin, root + "/preview", new { origin="manual_selection", paths=new[] { "/test/target-a/fixture.txt" } })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var cross = new HttpRequestMessage(HttpMethod.Post, "/api/" + root + "/preview")
        { Content = JsonContent.Create(new { origin = "scan_preview" }) })
        {
            cross.Headers.TryAddWithoutValidation("Origin","https://outside.invalid");
            using var rejected = await admin.SendAsync(cross);
            await Assert.That((await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetInt32()).IsEqualTo(403);
        }
        // A hard link is not a reparse point; the existing native reader
        // rejects NumberOfLinks != 1 before any identity can become a candidate.
        var alias = factory.ResolvePath("qa/new-hardlink.mp4");
        await Assert.That(CreateHardLink(alias,physical,IntPtr.Zero)).IsTrue();
        var aliasResponse = (await Api(admin,root + "/preview",new { origin="manual_selection",
            paths = new[] { "/test/qa/new.mp4","/test/qa/new-hardlink.mp4" } })).GetProperty("data");
        var aliasRows=aliasResponse.GetProperty("candidates").EnumerateArray().ToArray();
        await Assert.That(aliasRows.Length).IsEqualTo(0);
        await Assert.That(aliasResponse.GetProperty("unavailableCount").GetInt32()).IsEqualTo(2);
        await Assert.That((await Api(admin, root+"/review",new { previewId=aliasResponse.GetProperty("previewId").GetGuid(),
            candidateIds=new[]{Guid.NewGuid()} })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using(var protection=factory.Services.CreateScope())
        {
            var db=protection.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Metas.Add(new OpenList.Core.Models.Meta { Path="/test/qa/downloads", Password="synthetic-only" });
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(admin,root+"/preview",new { origin="scan_preview" })).GetProperty("code").GetInt32()).IsEqualTo(409);

    }

    [Test]
    public async Task Isolated_Real_Edge_Three_Origin_Intake_Workbench_When_Explicitly_Requested()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_INTAKE_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        if(!OperatingSystem.IsWindows()||!File.Exists(script))throw new InvalidOperationException("invalid isolated Edge script");
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();
        var ids=await SeedAsync(factory);
        await factory.WriteFileAsync("qa/new.mp4",[1,2,3,4]); await factory.WriteFileAsync("qa/downloads/done.mp4",[4,3,2,1]);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var now=DateTimeOffset.UtcNow;
            db.Add(new MediaDownload{LibraryId=ids.LibraryId,Status=MediaDownloadStatus.Completed,TargetDirectory="/test/qa/downloads",
                CompletedAt=now,CreatedAt=now,UpdatedAt=now,IngestedAt=now,Tool="synthetic",Url="synthetic-only"});
            await db.SaveChangesAsync();
        }
        await Login(admin);
        var address=admin.BaseAddress!;
        await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port!=8787).IsTrue();
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();
        psi.Environment["OPENLIST_RESOURCE_INTAKE_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");
        var error=(await stderr).Replace(token,"[synthetic token redacted]");
        Console.WriteLine(output);
        if(process.ExitCode!=0)throw new InvalidOperationException("isolated Edge intake failed: "+error);
        await Assert.That(output.Contains("PASS actual 3 source reviews never expose a write grant")).IsTrue();
        using var finalScope=factory.Services.CreateScope();
        var final=finalScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await final.Set<ResourceDiscoveryCandidate>().CountAsync()).IsEqualTo(0);
        await Assert.That(await final.MediaScanLogs.CountAsync()).IsEqualTo(0);
        await Assert.That(await final.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
        var queued=Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_INTAKE_EDGE_QUEUE")=="1";
        await Assert.That(await final.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(queued?1:0);
        await Assert.That(await final.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(queued?4:0);
        await Assert.That(await final.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
        await Assert.That(await final.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(3);
        await Assert.That(await final.Set<UserMediaState>().CountAsync()).IsEqualTo(2);
    }
    [Test]
    public async Task Background_Scan_And_Manual_Scan_Use_Same_Durable_Candidates_Not_Canonical_Ingestion()
    {
        await using var factory = new TestWebAppFactory(false, s => s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true,true))));
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback,0)); using var admin=factory.CreateClient(); var ids=await SeedAsync(factory); await Login(admin);
        var root=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
        var status=(await Api(admin,"media/manage/resource-intake/status")).GetProperty("data");
        await Assert.That(status.GetProperty("schedulerHook").GetBoolean()).IsEqualTo(OperatingSystem.IsWindows());
        if(!OperatingSystem.IsWindows())return;
        await factory.WriteFileAsync("qa/fresh.mp4",[2,4,6,8]);
        var scans=factory.Services.GetRequiredService<OpenList.Media.Domain.Abstractions.IMediaScanService>();
        async Task Done()
        {
            for(var i=0;i<150;i++) { var p=(await scans.GetProgressAsync(ids.LibraryId)).Data!; if(p.State!="running") {await Assert.That(p.State).IsEqualTo("completed");await Assert.That(p.Coverage).IsEqualTo("candidate_only");return;} await Task.Delay(100); }
            throw new TimeoutException("candidate scan did not complete");
        }
        await Assert.That((await Api(admin,$"media/manage/library/libraries/{ids.LibraryId}/scan",new{})).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Done();
        var entries=(await Api(admin,root+"/queue")).GetProperty("data").GetProperty("candidates");
        var fresh=entries.EnumerateArray().Single(r=>r.GetProperty("path").GetString()=="/test/qa/fresh.mp4");var qid=fresh.GetProperty("id").GetInt64();
        await Assert.That(fresh.GetProperty("verified").GetBoolean()).IsTrue();
        await Assert.That(entries.EnumerateArray().Any(r=>r.GetProperty("path").GetString()=="/test/qa/hidden.mp4")).IsFalse();
        await Assert.That((await scans.StartAsync(ids.LibraryId,OpenList.Core.Models.User.System("media-scheduler"))).Code).IsEqualTo(200); await Done();
        var again=(await Api(admin,root+"/queue")).GetProperty("data").GetProperty("candidates").EnumerateArray().Single(r=>r.GetProperty("id").GetInt64()==qid);
        await Assert.That(again.GetProperty("revision").GetInt64()).IsEqualTo(1L);
        await factory.WriteFileAsync("qa/fresh.mp4",[4,3,2,1]);
        await Assert.That((await scans.StartAsync(ids.LibraryId,OpenList.Core.Models.User.System("media-scheduler"))).Code).IsEqualTo(200); await Done();
        var changed=(await Api(admin,root+"/queue")).GetProperty("data").GetProperty("candidates").EnumerateArray().Single(r=>r.GetProperty("id").GetInt64()==qid);
        await Assert.That(changed.GetProperty("revision").GetInt64()).IsEqualTo(2L);
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(x=>x.ActorId==0)).IsEqualTo(2);
        await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
        await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.MediaScanLogs.CountAsync(x=>x.Scope=="intake_queue"&&x.Coverage=="candidate_only")).IsEqualTo(3);
        // A failed/forged download callback cannot enter candidate mode without a live target lease.
        var discovery=scope.ServiceProvider.GetRequiredService<ResourceIntakeBackgroundDiscovery>();
        await Assert.That((await discovery.DiscoverCompletedDownloadAsync(ids.LibraryId,999,null,CancellationToken.None)).Completed).IsFalse();
    }

    [Test]
    public async Task Automatic_Completed_Download_Requires_Exact_Transfer_Manifest_And_Actual_Current_Lease()
    {
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true,true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);if(!OperatingSystem.IsWindows())return;
        await factory.WriteFileAsync("qa/downloads/exact.mp4",[1,2,3,4]);await factory.WriteFileAsync("qa/downloads/unrelated.mp4",[5,6,7,8]);
        const string target="/test/qa/downloads";
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var guard=scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
            OfflineMediaTarget grant;using(var captured=await guard.CaptureAsync(ids.LibraryId,target,default))grant=captured.Authorization;
            var now=DateTimeOffset.UtcNow;var want=new MediaWant{ExternalId="synthetic",MediaType="movie",Title="QA only",CreatedAt=now};db.Add(want);await db.SaveChangesAsync();
            var row=new MediaDownload{WantId=want.Id,LibraryId=ids.LibraryId,TargetDirectory=target,TaskId="qa-transfer-parent",Status=MediaDownloadStatus.Completed,CompletedAt=now.AddMinutes(-5),CreatedAt=now.AddMinutes(-6),UpdatedAt=now.AddMinutes(-5)};
            db.Add(row);var transfer=new BackgroundTask{Id="qa-transfer-child",DedupeKey="transfer:qa-transfer-parent",Type=TaskType.Aria2Transfer,State=TaskState.Succeeded,EndTime=now.AddMinutes(-5),Payload=TaskRecoveryJson.Serialize(new OfflineTransferPayload{DestPath=target,MediaTarget=grant,Files=[new(){Relative="exact.mp4",Size=4}]})};db.Add(transfer);await db.SaveChangesAsync();
            var downloads=scope.ServiceProvider.GetRequiredService<OpenList.Media.Domain.Abstractions.IMediaDownloadService>();await downloads.RefreshAsync();
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(0); // success without completed checkpoint is not a callback
            db.TaskItems.Add(new(){TaskId=transfer.Id,RelativePath="exact.mp4",Stage="Completed",SourceSize=4,DestinationSize=4});await db.SaveChangesAsync();
            await downloads.RefreshAsync();
        }
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var candidates=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().ToArrayAsync();
            await Assert.That(candidates.Length).IsEqualTo(1);await Assert.That(candidates[0].Origin).IsEqualTo("completed_download");await Assert.That(candidates[0].VirtualPath).IsEqualTo(target+"/exact.mp4");
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(x=>x.ActorId==0)).IsEqualTo(1);await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);await Assert.That((await db.MediaDownloads.SingleAsync()).IngestedAt).IsNull();
        }
    }

    [Test]
    public async Task Legacy_Backfill_Page_Explicitly_Admits_Original_File_And_Preserves_User_State()
    {
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true,true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);if(!OperatingSystem.IsWindows())return;
        var root=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
        for(var i=0;i<17;i++)await factory.WriteFileAsync($"qa/legacy-{i:D2}.mp4",[1,2,3,4]);
        using(var scope=factory.Services.CreateScope()) { var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var now=DateTimeOffset.UtcNow;for(var i=0;i<17;i++)db.Add(new MediaFile{ItemId=ids.ItemId,Path=$"/test/qa/legacy-{i:D2}.mp4",Size=4,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now});await db.SaveChangesAsync(); }
        var p=(await Api(admin,root+"/preview",new {origin="legacy_backfill",afterFileId=0})).GetProperty("data");
        var candidates=p.GetProperty("candidates").EnumerateArray().ToArray();await Assert.That(candidates.Length).IsEqualTo(16);
        await Assert.That(candidates.Any(x=>x.GetProperty("fileId").GetInt64()==ids.Hidden)).IsFalse();
        var selected=candidates.Single(x=>x.GetProperty("fileId").GetInt64()==ids.One);
        await Assert.That(selected.GetProperty("state").GetString()).IsEqualTo("legacy_path_review");
        var page2=(await Api(admin,root+"/preview",new {origin="legacy_backfill",afterFileId=p.GetProperty("nextLegacyFileId").GetInt64()})).GetProperty("data");
        await Assert.That(page2.GetProperty("candidates").GetArrayLength()).IsEqualTo(3);
        await Assert.That(page2.GetProperty("nextLegacyFileId").ValueKind).IsEqualTo(JsonValueKind.Null);
        var enqueue=(await Api(admin,root+"/queue/enqueue",new{previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{selected.GetProperty("candidateId").GetGuid()}})).GetProperty("data").GetProperty("result").GetProperty("rows")[0];
        var decision=(await Api(admin,root+"/queue/decision/preview",new {queueId=enqueue.GetProperty("id").GetInt64(),expectedRevision=enqueue.GetProperty("revision").GetInt64(),action="attach",itemId=ids.ItemId,versionLabel="Original QA"}));
        await Assert.That(decision.GetProperty("code").GetInt32()).IsEqualTo(200);
        var result=(await Api(admin,root+"/queue/decision/confirm",new{previewId=decision.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()})).GetProperty("data").GetProperty("result");
        await Assert.That(result.GetProperty("fileId").GetInt64()).IsEqualTo(ids.One);await Assert.That(result.GetProperty("itemId").GetInt64()).IsEqualTo(ids.ItemId);
        using var finalScope=factory.Services.CreateScope();var final=finalScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await final.MediaFiles.CountAsync()).IsEqualTo(20);await Assert.That(await final.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);await Assert.That(await final.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
        await Assert.That(await final.Set<UserMediaFileState>().Where(x=>x.FileId==ids.One&&x.UserId==33).Select(x=>x.PositionSeconds).SingleAsync()).IsEqualTo(8L);
    }

    [Test]
    public async Task Explicit_Durable_Intake_Queue_Deduplicates_And_Does_Not_Associate()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var root = $"media/manage/resource-intake/libraries/{ids.LibraryId}";
        if (!OperatingSystem.IsWindows()) { await Assert.That((await Api(admin, root + "/queue")).GetProperty("code").GetInt32()).IsEqualTo(403); return; }
        await factory.WriteFileAsync("qa/fresh.mp4", [1,2,3,4]);
        var first = (await Api(admin, root + "/preview", new { origin="manual_selection", paths=new[]{"/test/qa/fresh.mp4"} })).GetProperty("data");
        var candidate=first.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid();
        var body=new {previewId=first.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{candidate}};
        await Assert.That((await Api(other,root+"/queue/enqueue",body)).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var stored=(await Api(admin,root+"/queue/enqueue",body));
        await Assert.That(stored.GetProperty("code").GetInt32()).IsEqualTo(200);
        var item=stored.GetProperty("data").GetProperty("result").GetProperty("rows")[0];
        await Assert.That(item.GetProperty("disposition").GetString()).IsEqualTo("added");
        var queueId=item.GetProperty("id").GetInt64();
        var replay=(await Api(admin,root+"/queue/enqueue",body)).GetProperty("data").GetProperty("result").GetProperty("rows")[0];
        await Assert.That(replay.GetProperty("id").GetInt64()).IsEqualTo(queueId);
        var next=(await Api(admin,root+"/preview",new {origin="manual_selection",paths=new[]{"/test/qa/fresh.mp4"}})).GetProperty("data");
        var repeat=(await Api(admin,root+"/queue/enqueue",new {previewId=next.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{next.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}})).GetProperty("data").GetProperty("result").GetProperty("rows")[0];
        await Assert.That(repeat.GetProperty("id").GetInt64()).IsEqualTo(queueId);
        await Assert.That(repeat.GetProperty("disposition").GetString()).IsEqualTo("existing");
        var listing=(await Api(admin,root+"/queue?limit=1")).GetProperty("data").GetProperty("candidates");
        await Assert.That(listing.GetArrayLength()).IsEqualTo(1);
        await Assert.That(listing[0].GetProperty("verified").GetBoolean()).IsTrue();
        await factory.WriteFileAsync("qa/fresh.mp4", [5,6,7,8]);
        listing=(await Api(admin,root+"/queue")).GetProperty("data").GetProperty("candidates");
        await Assert.That(listing[0].GetProperty("verified").GetBoolean()).IsFalse();
        await Assert.That(listing[0].GetProperty("path").ValueKind).IsEqualTo(JsonValueKind.Null);
        var revised=(await Api(admin,root+"/preview",new {origin="manual_selection",paths=new[]{"/test/qa/fresh.mp4"}})).GetProperty("data");
        var updated=(await Api(admin,root+"/queue/enqueue",new {previewId=revised.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{revised.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}})).GetProperty("data").GetProperty("result").GetProperty("rows")[0];
        await Assert.That(updated.GetProperty("revision").GetInt64()).IsEqualTo(2L);
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(1);
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(3);
        await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
        await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
    }
    [Test]
    public async Task Durable_Intake_Explicit_Create_Attach_Acknowledge_Reject_And_Exact_Receipts()
    {
        await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));s.AddSingleton(new GlobalTokenEpoch(null));});
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();using var other=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);await Login(other);
        var root=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
        if(!OperatingSystem.IsWindows()){await Assert.That((await Api(admin,root+"/queue/decision/preview",new {queueId=1,expectedRevision=1,action="reject",reason="manual"})).GetProperty("code").GetInt32()).IsEqualTo(403);return;}
        await factory.WriteFileAsync("qa/new-work/a.mp4",[1,3,5,7]);await factory.WriteFileAsync("qa/new-work/b.mp4",[2,4,6,8]);await factory.WriteFileAsync("qa/reject.mp4",[1,2,3]);
        async Task<long> Enqueue(string path)
        {
            var p=await Api(admin,root+"/preview",new {origin="manual_selection",paths=new[]{path}});
            await Assert.That(p.GetProperty("code").GetInt32()).IsEqualTo(200);var d=p.GetProperty("data");
            var r=await Api(admin,root+"/queue/enqueue",new {previewId=d.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{d.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}});
            await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);
            return r.GetProperty("data").GetProperty("result").GetProperty("rows")[0].GetProperty("id").GetInt64();
        }
        async Task<JsonElement> Preview(object x)
        {var r=await Api(admin,root+"/queue/decision/preview",x);await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);return r.GetProperty("data");}
        async Task<JsonElement> Confirm(JsonElement p)
        {var r=await Api(admin,root+"/queue/decision/confirm",new {previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);return r.GetProperty("data").GetProperty("result");}
        var a=await Enqueue("/test/qa/new-work/a.mp4");
        var targets=(await Api(admin,root+$"/queue/{a}/targets")).GetProperty("data");await Assert.That(targets.GetProperty("createAllowed").GetBoolean()).IsTrue();
        var planned=await Preview(new {queueId=a,expectedRevision=1,action="create",title="QA explicit movie",type=0,versionLabel="Director cut"});
        var command=new {previewId=planned.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()};
        await Assert.That((await Api(other,root+"/queue/decision/confirm",command)).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var confirmed=await Api(admin,root+"/queue/decision/confirm",command);await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var actual=confirmed.GetProperty("data").GetProperty("result");var item=actual.GetProperty("itemId").GetInt64();var unit=actual.GetProperty("unitId").GetGuid();
        await Assert.That(actual.GetProperty("status").GetString()).IsEqualTo("admitted");
        var replay=(await Api(admin,root+"/queue/decision/confirm",command)).GetProperty("data").GetProperty("result");await Assert.That(replay.GetProperty("itemId").GetInt64()).IsEqualTo(item);
        var b=await Enqueue("/test/qa/new-work/b.mp4");
        await Assert.That((await Api(admin,root+"/queue/decision/preview",new {queueId=b,expectedRevision=1,action="create",title="Duplicate",type=0})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var second=await Confirm(await Preview(new {queueId=b,expectedRevision=1,action="attach",itemId=item,unitId=unit}));
        await Assert.That(second.GetProperty("itemId").GetInt64()).IsEqualTo(item);await Assert.That(second.GetProperty("unitId").GetGuid()).IsEqualTo(unit);
        var old=await Enqueue("/test/qa/one.mp4");
        var legacy=await Confirm(await Preview(new {queueId=old,expectedRevision=1,action="attach",itemId=ids.ItemId,versionLabel="legacy explicit"}));
        await Assert.That(legacy.GetProperty("fileId").GetInt64()).IsEqualTo(ids.One);
                var oldGraph=$"media/manage/works/{ids.ItemId}/resource-graph";
        var oldPreview=(await Api(admin,oldGraph+"/association/preview",new {fileId=ids.Two})).GetProperty("data");
        var existingLink=await Api(admin,oldGraph+"/association/confirm",new {previewId=oldPreview.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
        await Assert.That(existingLink.GetProperty("code").GetInt32()).IsEqualTo(200);
        var existing=await Enqueue("/test/qa/two.mp4");
        var ack=await Confirm(await Preview(new {queueId=existing,expectedRevision=1,action="acknowledge",itemId=ids.ItemId}));
        await Assert.That(ack.GetProperty("status").GetString()).IsEqualTo("acknowledged");
        await Assert.That(ack.GetProperty("fileId").GetInt64()).IsEqualTo(ids.Two);
        var reject=await Enqueue("/test/qa/reject.mp4");var denied=await Confirm(await Preview(new {queueId=reject,expectedRevision=1,action="reject",reason="not_media"}));
        await Assert.That(denied.GetProperty("status").GetString()).IsEqualTo("rejected");
                await factory.WriteFileAsync("qa/tv/e1.mp4",[2,2,2]);await factory.WriteFileAsync("qa/tv/e2.mp4",[3,3,3]);
        var episode1=await Enqueue("/test/qa/tv/e1.mp4");
        await Assert.That((await Api(admin,root+"/queue/decision/preview",new {queueId=episode1,expectedRevision=1,action="create",title="QA TV",type=1})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var tv=await Confirm(await Preview(new {queueId=episode1,expectedRevision=1,action="create",title="QA TV",type=1,versionLabel="HD",season=1,episode=1}));
        var tvItem=tv.GetProperty("itemId").GetInt64();var tvUnit=tv.GetProperty("unitId").GetGuid();
        var episode2=await Enqueue("/test/qa/tv/e2.mp4");
        await Assert.That((await Api(admin,root+"/queue/decision/preview",new {queueId=episode2,expectedRevision=1,action="attach",itemId=tvItem,versionLabel="HD",season=1,episode=1})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var tvNext=await Confirm(await Preview(new {queueId=episode2,expectedRevision=1,action="attach",itemId=tvItem,versionLabel="HD",season=1,episode=2}));
        await Assert.That(tvNext.GetProperty("unitId").GetGuid()).IsNotEqualTo(tvUnit);
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<MediaPlaybackUnit>().CountAsync(x=>x.ItemId==tvItem&&x.Season==1&&(x.Episode==1||x.Episode==2))).IsEqualTo(2);
        await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(3);
        await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(7);
        await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(6);
        await Assert.That(await db.Set<MediaPlaybackUnit>().CountAsync()).IsEqualTo(5);
        await Assert.That(await db.Set<MediaPlaybackUnit>().Where(x=>x.Id==unit).Select(x=>x.VersionLabel).SingleAsync()).IsEqualTo("Director cut");
        await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Status=="admitted")).IsEqualTo(5);
        await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Status=="rejected")).IsEqualTo(1);
        await Assert.That(await db.Set<MediaUnitProgress>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<UserMediaState>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(20);
    }
    [Test]
    public async Task Isolated_Real_Edge_Durable_Intake_Decision_When_Explicitly_Requested()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_INTAKE_DECISION_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        if(!OperatingSystem.IsWindows()||!File.Exists(script))throw new InvalidOperationException("invalid Edge decision script");
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);
        foreach(var width in new[]{1440,390})foreach(var theme in new[]{"light","dark"})await factory.WriteFileAsync($"qa/decision-{width}-{theme}/a.mp4",[1,2,3,4]);
        await Login(admin);var address=admin.BaseAddress!;await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port!=8787).IsTrue();
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_RESOURCE_INTAKE_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);var error=(await stderr).Replace(token,"[synthetic token redacted]");if(process.ExitCode!=0)throw new InvalidOperationException("isolated Edge decision failed: "+error);
        await Assert.That(output.Contains("PASS explicit admission removed pending row 390 dark")).IsTrue();
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(5);await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(7);await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(4);
        await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Status=="admitted")).IsEqualTo(4);await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(12);
        await Assert.That(await db.Set<UserMediaState>().CountAsync()).IsEqualTo(2);await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
    }
    [Test]
    public async Task Ntfs_Identity_Rebind_Preserves_Resource_File_Unit_And_User_History_And_Rejects_Copies()
    {
        await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));s.AddSingleton(new GlobalTokenEpoch(null));});
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();using var other=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);await Login(other);
        var root=$"media/manage/works/{ids.ItemId}/resource-graph";
        if(!OperatingSystem.IsWindows()){await Assert.That((await Api(admin,root+"/identity/rebind/preview",new {fileId=ids.One,newPath="/test/qa/new.mp4"})).GetProperty("code").GetInt32()).IsEqualTo(403);return;}
        var initial=(await Api(admin,root+"/association/preview",new {fileId=ids.One})).GetProperty("data");
        var associated=await Api(admin,root+"/association/confirm",new {previewId=initial.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
        await Assert.That(associated.GetProperty("code").GetInt32()).IsEqualTo(200);var assoc=associated.GetProperty("data");var resource=assoc.GetProperty("resourceId").GetGuid();var unit=assoc.GetProperty("unitId").GetGuid();
        var old=factory.ResolvePath("qa/one.mp4");var copied=factory.ResolvePath("qa/copy.mp4");var renamed=factory.ResolvePath("qa/renamed.mp4");
        File.Copy(old,copied);File.Move(old,renamed);
        // Identical bytes under a different native object must not inherit the ResourceId.
        await Assert.That((await Api(admin,root+"/identity/rebind/preview",new {fileId=ids.One,newPath="/test/qa/copy.mp4"})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var preview=await Api(admin,root+"/identity/rebind/preview",new {fileId=ids.One,newPath="/test/qa/renamed.mp4"});
        await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
        var command=new {previewId=preview.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()};
        await Assert.That((await Api(other,root+"/identity/rebind/confirm",command)).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        var result=await Api(admin,root+"/identity/rebind/confirm",command);await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        var rebound=result.GetProperty("data").GetProperty("result");await Assert.That(rebound.GetProperty("resourceId").GetGuid()).IsEqualTo(resource);await Assert.That(rebound.GetProperty("fileId").GetInt64()).IsEqualTo(ids.One);await Assert.That(rebound.GetProperty("status").GetString()).IsEqualTo("rebound");
        var replay=(await Api(admin,root+"/identity/rebind/confirm",command)).GetProperty("data").GetProperty("result");await Assert.That(replay.GetProperty("resourceRevision").GetInt64()).IsEqualTo(2L);
        await Assert.That((await Api(admin,root+"/memberships/preview",new {libraryId=ids.TargetA,fileIds=new[]{ids.One}})).GetProperty("code").GetInt32()).IsEqualTo(200);
        var next=factory.ResolvePath("qa/second-rename.mp4");File.Move(renamed,next);
        var later=await Api(admin,root+"/identity/rebind/preview",new {fileId=ids.One,newPath="/test/qa/second-rename.mp4"});await Assert.That(later.GetProperty("code").GetInt32()).IsEqualTo(200);
        // Change same object's bytes after preview. The content seal and recent native version both reject confirmation.
        await File.WriteAllBytesAsync(next,[9,8,7,6]);
        await Assert.That((await Api(admin,root+"/identity/rebind/confirm",new {previewId=later.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync()).CurrentPath).IsEqualTo("/test/qa/renamed.mp4");
        await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync()).Revision).IsEqualTo(2L);
        await Assert.That((await db.MediaFiles.IgnoreQueryFilters().SingleAsync(x=>x.Id==ids.One)).Path).IsEqualTo("/test/qa/renamed.mp4");
        await Assert.That((await db.Set<ResourceNativeIdentity>().SingleAsync()).ResourceId).IsEqualTo(resource);
        await Assert.That((await db.Set<MediaFileResourceLink>().SingleAsync()).UnitId).IsEqualTo(unit);
        await Assert.That(await db.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
        await Assert.That(await db.Set<UserMediaState>().CountAsync()).IsEqualTo(2);
        await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x=>x.UserId==33)).PositionSeconds).IsEqualTo(8L);
        await Assert.That(File.Exists(copied)&&File.Exists(next)&&!File.Exists(old)).IsTrue();
    }
    [Test]
    public async Task Legacy_Graph_Requires_Explicit_Content_Seal_Before_Rebind()
    {
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);
        if(!OperatingSystem.IsWindows())return;
        var root=$"media/manage/works/{ids.ItemId}/resource-graph";var p=(await Api(admin,root+"/association/preview",new {fileId=ids.One})).GetProperty("data");var oldRequest=Guid.NewGuid();var result=await Api(admin,root+"/association/confirm",new {previewId=p.GetProperty("previewId").GetGuid(),requestId=oldRequest});await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);var resource=result.GetProperty("data").GetProperty("resourceId").GetGuid();
        // Isolated fixture only: simulate a previously persisted pre-native-seal graph
        // receipt while retaining its actual original native-version evidence.
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var raw=(await db.Set<ResourceGraphReceipt>().SingleAsync(x=>x.RequestId==oldRequest)).ResultJson;
            var document=System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();document.Remove("NativeContentDigest");var oldJson=document.ToJsonString();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM x_resource_native_identities WHERE \"ResourceId\" = {resource}");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE x_resource_graph_receipts SET \"ResultJson\" = {oldJson} WHERE \"RequestId\" = {oldRequest}");
        }
        var seal=await Api(admin,root+"/identity/seal/preview",new {fileId=ids.One});await Assert.That(seal.GetProperty("code").GetInt32()).IsEqualTo(200);
        var confirmed=await Api(admin,root+"/identity/seal/confirm",new {previewId=seal.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);await Assert.That(confirmed.GetProperty("data").GetProperty("result").GetProperty("status").GetString()).IsEqualTo("sealed");
        File.Move(factory.ResolvePath("qa/one.mp4"),factory.ResolvePath("qa/renamed-old.mp4"));
        var rebind=await Api(admin,root+"/identity/rebind/preview",new {fileId=ids.One,newPath="/test/qa/renamed-old.mp4"});await Assert.That(rebind.GetProperty("code").GetInt32()).IsEqualTo(200);
        var moved=await Api(admin,root+"/identity/rebind/confirm",new {previewId=rebind.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(moved.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(moved.GetProperty("data").GetProperty("result").GetProperty("resourceId").GetGuid()).IsEqualTo(resource);
    }
    [Test]
    public async Task Isolated_Real_Edge_Resource_Identity_Rebind_When_Explicitly_Requested()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_IDENTITY_EDGE_SCRIPT");if(string.IsNullOrWhiteSpace(script))return;if(!OperatingSystem.IsWindows()||!File.Exists(script))throw new InvalidOperationException("invalid identity Edge script");
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);
        var root=$"media/manage/works/{ids.ItemId}/resource-graph";var expected=new Dictionary<long,Guid>();
        foreach(var width in new[]{1440,390})foreach(var theme in new[]{"light","dark"})
        {
            var old=$"qa/identity-{width}-{theme}.mp4";var next=$"qa/rebound-{width}-{theme}.mp4";await factory.WriteFileAsync(old,[1,2,3,4]);long fileId;
            using(var scope=factory.Services.CreateScope()) {var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var file=new MediaFile{ItemId=ids.ItemId,Path="/test/"+old,Size=4,Availability=MediaAvailability.Available,Revision=1,CreatedAt=DateTimeOffset.UtcNow};db.Add(file);await db.SaveChangesAsync();fileId=file.Id;}
            var p=(await Api(admin,root+"/association/preview",new {fileId})).GetProperty("data");var r=await Api(admin,root+"/association/confirm",new {previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);expected[fileId]=r.GetProperty("data").GetProperty("resourceId").GetGuid();File.Move(factory.ResolvePath(old),factory.ResolvePath(next));
        }
        var address=admin.BaseAddress!;await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port!=8787).IsTrue();var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);var error=(await stderr).Replace(token,"[synthetic token redacted]");if(process.ExitCode!=0)throw new InvalidOperationException("identity Edge failed: "+error);
        await Assert.That(output.Contains("PASS real receipt lost then replayed exactly")&&output.Contains("PASS actual rebind updated path 390 dark")).IsTrue();
        using var finalScope=factory.Services.CreateScope();var final=finalScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        foreach(var kv in expected){await Assert.That((await final.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==kv.Key)).ResourceId).IsEqualTo(kv.Value);await Assert.That((await final.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==kv.Value)).Revision).IsEqualTo(2L);}
        await Assert.That(await final.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(8);await Assert.That(await final.Set<ResourceNativeIdentity>().CountAsync()).IsEqualTo(4);await Assert.That(await final.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
    }
    [Test]
    public async Task Complete_Directory_Rebind_Is_Atomic_And_Preserves_All_Stable_Ids()
    {
        await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));s.AddSingleton(new GlobalTokenEpoch(null));});factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);if(!OperatingSystem.IsWindows())return;
        await factory.WriteFileAsync("qa/dir-old/a.mp4",[1,2,3]);await factory.WriteFileAsync("qa/dir-old/sub/b.mp4",[4,5,6]);long itemId;long[] fileIds;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var now=DateTimeOffset.UtcNow;var item=new MediaItem{LibraryId=ids.LibraryId,DirectoryPath="/test/qa/dir-old",Type=MediaLibraryType.Movie,Title="Directory QA",Revision=1,CreatedAt=now,UpdatedAt=now};db.Add(item);await db.SaveChangesAsync();itemId=item.Id;
            var a=new MediaFile{ItemId=itemId,Path="/test/qa/dir-old/a.mp4",Size=3,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now};var b=new MediaFile{ItemId=itemId,Path="/test/qa/dir-old/sub/b.mp4",Size=3,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now};db.AddRange(a,b);await db.SaveChangesAsync();fileIds=[a.Id,b.Id];db.Add(new UserMediaFileState{UserId=33,ItemId=itemId,FileId=a.Id,PositionSeconds=19,AudioTrack="qa",UpdatedAt=now});await db.SaveChangesAsync();
        }
        var root=$"media/manage/works/{itemId}/resource-graph";var resourceIds=new Dictionary<long,Guid>();var units=new Dictionary<long,Guid>();
        foreach(var file in fileIds){var p=(await Api(admin,root+"/association/preview",new {fileId=file})).GetProperty("data");var c=await Api(admin,root+"/association/confirm",new{previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(c.GetProperty("code").GetInt32()).IsEqualTo(200);resourceIds[file]=c.GetProperty("data").GetProperty("resourceId").GetGuid();units[file]=c.GetProperty("data").GetProperty("unitId").GetGuid();}
        var old=factory.ResolvePath("qa/dir-old");var next=factory.ResolvePath("qa/dir-new");Directory.CreateDirectory(next);File.Move(Path.Combine(old,"a.mp4"),Path.Combine(next,"a.mp4"));
        await Assert.That((await Api(admin,root+"/identity/directory-rebind/preview",new {newDirectory="/test/qa/dir-new"})).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        File.Move(Path.Combine(next,"a.mp4"),Path.Combine(old,"a.mp4"));Directory.Delete(next,false);Directory.Move(old,next);
        var preview=await Api(admin,root+"/identity/directory-rebind/preview",new {newDirectory="/test/qa/dir-new"});await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);await Assert.That(preview.GetProperty("data").GetProperty("rows").GetArrayLength()).IsEqualTo(2);
        var target=Path.Combine(next,"sub","b.mp4");await File.WriteAllBytesAsync(target,[6,5,4]);
        var stale=await Api(admin,root+"/identity/directory-rebind/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(stale.GetProperty("code").GetInt32()).IsNotEqualTo(200);
        using(var scope=factory.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync(x=>x.Id==itemId)).DirectoryPath).IsEqualTo("/test/qa/dir-old");await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync(x=>x.Revision==2)).IsEqualTo(0);}
        await File.WriteAllBytesAsync(target,[4,5,6]);var fresh=await Api(admin,root+"/identity/directory-rebind/preview",new{newDirectory="/test/qa/dir-new"});await Assert.That(fresh.GetProperty("code").GetInt32()).IsEqualTo(200);
        var command=new{previewId=fresh.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()};var final=await Api(admin,root+"/identity/directory-rebind/confirm",command);await Assert.That(final.GetProperty("code").GetInt32()).IsEqualTo(200);await Assert.That(final.GetProperty("data").GetProperty("result").GetProperty("rows").GetArrayLength()).IsEqualTo(2);
        await Assert.That((await Api(admin,root+"/identity/directory-rebind/confirm",command)).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin,root+"/memberships/preview",new{libraryId=ids.TargetA,fileIds})).GetProperty("code").GetInt32()).IsEqualTo(200);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync(x=>x.Id==itemId)).DirectoryPath).IsEqualTo("/test/qa/dir-new");
            foreach(var id in fileIds){var link=await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==id);await Assert.That(link.ResourceId).IsEqualTo(resourceIds[id]);await Assert.That(link.UnitId).IsEqualTo(units[id]);await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==link.ResourceId)).Revision).IsEqualTo(2L);}
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x=>x.FileId==fileIds[0])).PositionSeconds).IsEqualTo(19L);await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x=>x.UnitId==units[fileIds[0]])).PositionSeconds).IsEqualTo(19L);
            await Assert.That(await db.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(4);await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(3);
        }
        await Assert.That(Directory.Exists(next)&&!Directory.Exists(old)&&File.Exists(target)).IsTrue();
    }
    [Test]
    public async Task Isolated_Real_Edge_Whole_Directory_Rebind_When_Explicitly_Requested()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_DIRECTORY_IDENTITY_EDGE_SCRIPT");if(string.IsNullOrWhiteSpace(script))return;if(!OperatingSystem.IsWindows()||!File.Exists(script))throw new InvalidOperationException("invalid directory Edge script");
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);var expected=new Dictionary<long,Guid>();
        foreach(var width in new[]{1440,390})foreach(var theme in new[]{"light","dark"})
        {
            var old=$"qa/dir-{width}-{theme}-old";var next=$"qa/dir-{width}-{theme}-new";long itemId;long[] fileIds;
            await factory.WriteFileAsync(old+"/a.mp4",[1,2,3]);await factory.WriteFileAsync(old+"/sub/b.mp4",[4,5,6]);
            using(var scope=factory.Services.CreateScope()){var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var now=DateTimeOffset.UtcNow;var item=new MediaItem{LibraryId=ids.LibraryId,DirectoryPath="/test/"+old,Title=$"Directory QA {width} {theme}",Type=MediaLibraryType.Movie,Revision=1,CreatedAt=now,UpdatedAt=now};db.Add(item);await db.SaveChangesAsync();itemId=item.Id;var a=new MediaFile{ItemId=itemId,Path="/test/"+old+"/a.mp4",Size=3,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now};var b=new MediaFile{ItemId=itemId,Path="/test/"+old+"/sub/b.mp4",Size=3,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now};db.AddRange(a,b);await db.SaveChangesAsync();fileIds=[a.Id,b.Id];}
            var root=$"media/manage/works/{itemId}/resource-graph";foreach(var fid in fileIds){var p=(await Api(admin,root+"/association/preview",new{fileId=fid})).GetProperty("data");var r=await Api(admin,root+"/association/confirm",new{previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);expected[fid]=r.GetProperty("data").GetProperty("resourceId").GetGuid();}Directory.Move(factory.ResolvePath(old),factory.ResolvePath(next));
        }
        var address=admin.BaseAddress!;await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port!=8787).IsTrue();var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);var error=(await stderr).Replace(token,"[synthetic token redacted]");if(process.ExitCode!=0)throw new InvalidOperationException("directory Edge failed: "+error);
        await Assert.That(output.Contains("PASS actual both sources rebound 390 dark")).IsTrue();using var finalScope=factory.Services.CreateScope();var final=finalScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        foreach(var kv in expected){await Assert.That((await final.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==kv.Key)).ResourceId).IsEqualTo(kv.Value);await Assert.That((await final.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==kv.Value)).Revision).IsEqualTo(2L);}
        await Assert.That(await final.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(12);await Assert.That(await final.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(16);await Assert.That(await final.Set<UserMediaFileState>().CountAsync()).IsEqualTo(2);
    }
    [Test]
    public async Task Actual_Manual_Admission_Captures_Only_A_Still_Verified_Durable_Resource_Event()
    {
        if(!OperatingSystem.IsWindows())return;
        const string prefix="OpenList:Plugins:Consumers:ResourceAdmissionCapture:";
        const string poll="OpenList__Plugins__Consumers__ResourceAdmissionCapture__PollSeconds";
        var eventRoot=Path.Combine(Path.GetTempPath(),"OpenListAdmissionEvent-"+Guid.NewGuid().ToString("N"));
        var target=Path.Combine(eventRoot,"preinstalled","samples","offline");Directory.CreateDirectory(target);
        var assembly=typeof(OpenList.Plugin.Sample.OfflineCapabilities.OfflineCapabilitiesPlugin).Assembly.Location;
        File.Copy(assembly,Path.Combine(target,Path.GetFileName(assembly)));
        File.WriteAllText(Path.Combine(target,"plugin.json"),JsonSerializer.Serialize(new{id="sample.offline-capabilities",version="1.0.0",
            displayName=new Dictionary<string,string>{{"en-US","Synthetic capabilities"}},sdkRange=">=1.1.0 <2.0.0",targetFramework="net10.0",
            runtimeIds=new[]{"any"},entryAssembly=Path.GetFileName(assembly),entryType=typeof(OpenList.Plugin.Sample.OfflineCapabilities.OfflineCapabilitiesPlugin).FullName,
            capabilities=new[]{"subtitle","download","preview","notification","event"}.Select(type=>new{type,providerId="offline",contractVersion="1.0",configSchemaVersion=1}),settings=Array.Empty<object>()}));
        var variables=new Dictionary<string,string?>{{poll,"5"},{"OpenList__Plugins__DataDirectory",Path.Combine(eventRoot,"data")},{"OpenList__Plugins__PreinstalledDirectory",Path.Combine(eventRoot,"preinstalled")}};
        var browserScript=Environment.GetEnvironmentVariable("OPENLIST_ADMISSION_EVENT_REVIEW_EDGE_SCRIPT");
        if(!string.IsNullOrWhiteSpace(browserScript))
        {
            if(!File.Exists(browserScript))throw new InvalidOperationException("invalid isolated Edge script");
            var dist=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(browserScript)!,".."));
            if(!File.Exists(Path.Combine(dist,"index.html")))throw new InvalidOperationException("Build the isolated frontend first.");
            variables["OpenList__DistDir"]=dist;
        }
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
        try
        {
            await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));s.AddSingleton(new GlobalTokenEpoch(null));});
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);
            await Assert.That(admin.BaseAddress!.IsLoopback&&admin.BaseAddress.Port!=5244).IsTrue();
            var host=factory.Services.GetRequiredService<OpenList.Plugin.Hosting.PluginHost>();
            var runtime=new OpenList.Plugin.Hosting.PluginWorkflowRuntime(host);
            var worker=factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<OpenList.Media.Hosting.ResourceAdmissionEventCaptureWorker>().Single();
            var config=factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            long owner;using(var scope=factory.Services.CreateScope()){owner=await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Users.Where(x=>x.Username=="admin").Select(x=>x.Id).SingleAsync();}
            config[prefix+"Enabled"]="false";config[prefix+"OwnerId"]=owner.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var root=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
            async Task<long> Enqueue(string name)
            {
                await factory.WriteFileAsync("qa/"+name+"/a.mp4",[1,3,5,7]);
                var p=await Api(admin,root+"/preview",new{origin="manual_selection",paths=new[]{"/test/qa/"+name+"/a.mp4"}});
                await Assert.That(p.GetProperty("code").GetInt32()).IsEqualTo(200);var d=p.GetProperty("data");
                var r=await Api(admin,root+"/queue/enqueue",new{previewId=d.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{d.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}});
                await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);return r.GetProperty("data").GetProperty("result").GetProperty("rows")[0].GetProperty("id").GetInt64();
            }
            async Task<JsonElement> Decide(long id,bool reject=false)
            {
                object input=reject?new{queueId=id,expectedRevision=1,action="reject",reason="manual"}:new{queueId=id,expectedRevision=1,action="create",title="Synthetic title must stay private",type=0,versionLabel="QA seal"};
                var p=await Api(admin,root+"/queue/decision/preview",input);await Assert.That(p.GetProperty("code").GetInt32()).IsEqualTo(200);
                var r=await Api(admin,root+"/queue/decision/confirm",new{previewId=p.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
                await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);return r.GetProperty("data").GetProperty("result");
            }
            var valid=await Enqueue("event-valid");var pending=await Enqueue("event-pending");
            config[prefix+"Enabled"]="true";await worker.CapturePageAsync(0,CancellationToken.None);
            await Assert.That(runtime.ListEvents().Count).IsEqualTo(0); // Enqueue alone is not admission.
            config[prefix+"Enabled"]="false";
            var admitted=await Decide(valid);var resource=admitted.GetProperty("resourceId").GetGuid();
            async Task Grant(long item,Guid unit,long file,bool allowed=true,long? revision=null)
            {
                var answer=await Api(admin,"media/manage/resource-graph/reader-grants",new{requestId=Guid.NewGuid(),userId=owner,libraryId=ids.LibraryId,itemId=item,unitId=unit,fileId=file,allowed,expectedRevision=revision});
                await Assert.That(answer.GetProperty("code").GetInt32()).IsEqualTo(200);
            }
            async Task GrantWork(JsonElement result)
            {
                var work=result.GetProperty("itemId").GetInt64();var unit=result.GetProperty("unitId").GetGuid();var file=result.GetProperty("fileId").GetInt64();
                await Grant(work,Guid.Empty,0);await Grant(work,unit,0);await Grant(work,unit,file);
            }
            await Grant(0,Guid.Empty,0);await GrantWork(admitted);
            var stale=await Enqueue("event-replaced");var staleAdmitted=await Decide(stale);await GrantWork(staleAdmitted);
            var physical=factory.ResolvePath("qa/event-replaced/a.mp4");var mtime=File.GetLastWriteTimeUtc(physical);
            await File.WriteAllBytesAsync(physical,[7,5,3,1]);File.SetLastWriteTimeUtc(physical,mtime);
            var denied=await Enqueue("event-rejected");await Decide(denied,true);
            var aclDenied=await Enqueue("event-acl-revoked");var aclAdmission=await Decide(aclDenied);await GrantWork(aclAdmission);
            await Grant(aclAdmission.GetProperty("itemId").GetInt64(),aclAdmission.GetProperty("unitId").GetGuid(),aclAdmission.GetProperty("fileId").GetInt64(),false,1);
            await worker.CapturePageAsync(0,CancellationToken.None);await Assert.That(runtime.ListEvents().Count).IsEqualTo(0);
            config[prefix+"OwnerId"]=(owner+100).ToString(System.Globalization.CultureInfo.InvariantCulture);config[prefix+"Enabled"]="true";
            await worker.CapturePageAsync(0,CancellationToken.None);await Assert.That(runtime.ListEvents().Count).IsEqualTo(0);
            config[prefix+"OwnerId"]=owner.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Actual hosted loop, not a fake event or direct SDK write.
            for(var i=0;i<200&&runtime.ListEvents().Count==0;i++)await Task.Delay(100);
            var evt=runtime.ListEvents().Single();await Assert.That(evt.Type).IsEqualTo(OpenList.Plugin.Event.PluginEventType.ResourceDiscovered);
            await Assert.That(evt.ResourceId).IsEqualTo(resource.ToString("N"));await Assert.That(evt.WorkId?.Length).IsEqualTo(64);
            await Assert.That(evt.CorrelationId).IsEqualTo(evt.EventId);await Assert.That(evt.CausationId).IsNull();await Assert.That(evt.Revision).IsEqualTo(1L);
            var serialized=JsonSerializer.Serialize(evt);
            await Assert.That(serialized.Contains("/test/")||serialized.Contains("Synthetic title")||serialized.Contains("a.mp4")).IsFalse();
            // A revoked scope re-enabled at revision 3 must not revive the old invitation to an event.
            await Grant(aclAdmission.GetProperty("itemId").GetInt64(),aclAdmission.GetProperty("unitId").GetGuid(),aclAdmission.GetProperty("fileId").GetInt64(),true,2);
            await worker.CapturePageAsync(0,CancellationToken.None);await worker.CapturePageAsync(0,CancellationToken.None);
            const string reviewPrefix="OpenList:Plugins:Consumers:ResourceAdmissionReview:";
            var reviewRoot=root+"/queue/"+valid+"/event-review";
            async Task<JsonElement> List()=> (await Api(admin,root+"/event-reviews")).GetProperty("data");
            async Task<JsonElement> Preview(bool allowed)
            {
                var result=await Api(admin,reviewRoot+"/preview",new{});
                await Assert.That(result.GetProperty("code").GetInt32()==200).IsEqualTo(allowed);
                return result;
            }
            await Preview(false);await Assert.That((await List()).GetProperty("enabled").GetBoolean()).IsFalse();
            config[reviewPrefix+"Enabled"]="true";config[reviewPrefix+"OwnerId"]=owner.ToString();
            config[reviewPrefix+"ProviderId"]="offline";config[reviewPrefix+"PolicyEpoch"]=Guid.NewGuid().ToString();
            var listed=await List();await Assert.That(listed.GetProperty("rows").GetArrayLength()).IsEqualTo(1);await Assert.That(listed.GetProperty("rows")[0].GetProperty("eventId").GetString()).IsEqualTo(evt.EventId);
            await Assert.That(listed.GetRawText().Contains("a.mp4")||listed.GetRawText().Contains("Synthetic title")||listed.GetRawText().Contains("ownerId")).IsFalse();
            var item=admitted.GetProperty("itemId").GetInt64();var unit=admitted.GetProperty("unitId").GetGuid();var file=admitted.GetProperty("fileId").GetInt64();
            // Admission preceded these grants. A new explicit review binds the current ordinal, not a fabricated historical revision.
            await Grant(item,unit,file,false,1);await Preview(false);await Grant(item,unit,file,true,2);
            var old=(await Preview(true)).GetProperty("data");await Assert.That(old.GetProperty("file").GetInt64()).IsEqualTo(3L);
            object ConfirmRequest(JsonElement value)=>new{previewId=value.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),eventId=evt.EventId};
            var oldRequest=ConfirmRequest(old);
            await Grant(item,unit,file,false,3);await Grant(item,unit,file,true,4);
            var obsolete=await Api(admin,reviewRoot+"/confirm",oldRequest);await Assert.That(obsolete.GetProperty("code").GetInt32()).IsEqualTo(409);
            var epochPreview=(await Preview(true)).GetProperty("data");config[reviewPrefix+"PolicyEpoch"]=Guid.NewGuid().ToString();
            await Assert.That((await Api(admin,reviewRoot+"/confirm",ConfirmRequest(epochPreview))).GetProperty("code").GetInt32()).IsEqualTo(409);
            var bindingPreview=(await Preview(true)).GetProperty("data");config[reviewPrefix+"ProviderId"]="not-a-provider";
            await Assert.That((await Api(admin,reviewRoot+"/confirm",ConfirmRequest(bindingPreview))).GetProperty("code").GetInt32()).IsEqualTo(409);
            config[reviewPrefix+"ProviderId"]="offline";config[reviewPrefix+"OwnerId"]=(owner+100).ToString();
            await Preview(false);config[reviewPrefix+"OwnerId"]=owner.ToString();
            var current=(await Preview(true)).GetProperty("data");await Assert.That(current.GetProperty("file").GetInt64()).IsEqualTo(5L);
            // A separate currently valid admin login is not the preview's exact JWT.
            await Task.Delay(1100);using var another=factory.CreateClient();await Login(another);
            await Assert.That((await Api(another,reviewRoot+"/confirm",ConfirmRequest(current))).GetProperty("code").GetInt32()).IsEqualTo(409);
            var request=ConfirmRequest(current);
            await Assert.That((await Api(admin,reviewRoot+"/history",request)).GetProperty("code").GetInt32()).IsEqualTo(404);
            var confirmedReview=await Api(admin,reviewRoot+"/confirm",request);await Assert.That(confirmedReview.GetProperty("code").GetInt32()).IsEqualTo(200);
            var reviewData=confirmedReview.GetProperty("data");await Assert.That(reviewData.GetProperty("state").GetString()).IsEqualTo("recorded-review-only");
            // The ordinary isolated resource graph still cannot enable proposals by configuration alone.
            const string proposalPrefix="OpenList:Plugins:Consumers:ResourceAdmissionProposal:";
            config[proposalPrefix+"Enabled"]="true";config[proposalPrefix+"OwnerId"]=owner.ToString();
            config[proposalPrefix+"ProviderId"]="offline";config[proposalPrefix+"InstanceId"]="default";config[proposalPrefix+"PolicyEpoch"]=Guid.NewGuid().ToString();
            var originalRequest=JsonSerializer.SerializeToElement(request);
            var closedProposal=await Api(admin,root+"/queue/"+valid+"/event-proposal/preview",new{
                reviewPreviewId=originalRequest.GetProperty("previewId").GetGuid(),reviewRequestId=originalRequest.GetProperty("requestId").GetGuid(),eventId=evt.EventId});
            await Assert.That(closedProposal.GetProperty("code").GetInt32()).IsEqualTo(403);
            config[proposalPrefix+"Enabled"]="false";
            await Assert.That(reviewData.GetProperty("dispatchAllowed").GetBoolean()).IsFalse();await Assert.That(reviewData.GetProperty("executionAllowed").GetBoolean()).IsFalse();
            await Assert.That(reviewData.GetRawText().Contains("a.mp4")||reviewData.GetRawText().Contains("Synthetic title")||reviewData.GetRawText().Contains("TokenDigest")).IsFalse();
            // No new review may replace the original, even after regrant. Exact request only reads history.
            await Grant(item,unit,file,false,5);await Grant(item,unit,file,true,6);await Preview(false);
            var replay=await Api(admin,reviewRoot+"/history",request);await Assert.That(replay.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("historical-review-only");
            await Assert.That((await Api(admin,reviewRoot+"/confirm",ConfirmRequest(current))).GetProperty("code").GetInt32()).IsEqualTo(409);
            var reloaded=new OpenList.Plugin.Hosting.PluginWorkflowRuntime(host);await Assert.That(reloaded.ListEvents().Count).IsEqualTo(1);await Assert.That(reloaded.ListEvents()[0]).IsEqualTo(evt);
            var ops=Path.Combine(host.Options.DataDirectory,"workflow-journal","operations");await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(0);
            using var finalScope=factory.Services.CreateScope();var db=finalScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(3);
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Status=="admitted")).IsEqualTo(3);
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Id==pending&&x.Status=="pending")).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.Status=="rejected")).IsEqualTo(1);
            // A second real admitted source obtains its own recorded event and preview; replacing the bytes invalidates this preview.
            var replacedQueue=await Enqueue("review-replaced");var replacedAdmission=await Decide(replacedQueue);await GrantWork(replacedAdmission);
            await worker.CapturePageAsync(0,CancellationToken.None);
            var replacedEvent=runtime.ListEvents().Single(e=>e.ResourceId==replacedAdmission.GetProperty("resourceId").GetGuid().ToString("N"));
            var replacedRoot=root+"/queue/"+replacedQueue+"/event-review";
            var replacedPreview=await Api(admin,replacedRoot+"/preview",new{});await Assert.That(replacedPreview.GetProperty("code").GetInt32()).IsEqualTo(200);
            var replacedPath=factory.ResolvePath("qa/review-replaced/a.mp4");var replacedMtime=File.GetLastWriteTimeUtc(replacedPath);
            await File.WriteAllBytesAsync(replacedPath,[7,5,3,1]);File.SetLastWriteTimeUtc(replacedPath,replacedMtime);
            var replacedConfirm=await Api(admin,replacedRoot+"/confirm",new{previewId=replacedPreview.GetProperty("data").GetProperty("previewId").GetGuid(),
                requestId=Guid.NewGuid(),eventId=replacedEvent.EventId});
            await Assert.That(replacedConfirm.GetProperty("code").GetInt32()).IsEqualTo(409);
            await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(0);
            var finalList=await List();await Assert.That(finalList.GetProperty("rows").GetArrayLength()).IsEqualTo(1);
            await Assert.That(finalList.GetProperty("rows")[0].GetProperty("reviewable").GetBoolean()).IsFalse();
            var script=Environment.GetEnvironmentVariable("OPENLIST_ADMISSION_EVENT_REVIEW_EDGE_SCRIPT");
            if(!string.IsNullOrWhiteSpace(script))
            {
                var eventIds=new List<string>();
                foreach(var layout in new[]{"1440-light","1440-dark","390-light","390-dark"})
                {
                    var q=await Enqueue("ui-review-"+layout);var admission=await Decide(q);await GrantWork(admission);
                    await worker.CapturePageAsync(0,CancellationToken.None);
                    var rid=admission.GetProperty("resourceId").GetGuid().ToString("N");
                    for(var i=0;i<100&&!runtime.ListEvents().Any(x=>x.ResourceId==rid);i++){await Task.Delay(100);await worker.CapturePageAsync(0,CancellationToken.None);}
                    eventIds.Add(runtime.ListEvents().Single(x=>x.ResourceId==rid).EventId);
                }
                var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
                psi.ArgumentList.Add(script);psi.ArgumentList.Add(admin.BaseAddress!.GetLeftPart(UriPartial.Authority));psi.ArgumentList.Add(ids.LibraryId.ToString());psi.ArgumentList.Add(string.Join(",",eventIds));
                var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_EVENT_REVIEW_EDGE_TOKEN"]=token;
                using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge runner unavailable");var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
                try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
                var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);var errors=(await stderr).Replace(token,"[synthetic token redacted]");
                if(process.ExitCode!=0)throw new InvalidOperationException("isolated Edge event review failed: "+errors);
                await Assert.That(output.Contains("PASS 390-dark")).IsTrue();
                await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(0);
                var observed=await db.Set<ResourceGraphReceipt>().AsNoTracking().CountAsync(r=>r.ResultJson.Contains("resource-event-manual-review-v1"));
                await Assert.That(observed).IsEqualTo(5);
            }
        }
        finally{foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);try{Directory.Delete(eventRoot,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    [Test]
    public async Task Actual_Resource_Proposal_Requires_New_Strong_Review_Then_Separate_One_Shot_Confirmation()
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.Combine(Path.GetTempPath(),"OpenListResourceProposal-"+Guid.NewGuid().ToString("N"));
        var target=Path.Combine(root,"preinstalled","samples","offline");Directory.CreateDirectory(target);
        var assembly=typeof(OpenList.Plugin.Sample.OfflineCapabilities.OfflineCapabilitiesPlugin).Assembly.Location;
        File.Copy(assembly,Path.Combine(target,Path.GetFileName(assembly)));
        File.WriteAllText(Path.Combine(target,"plugin.json"),JsonSerializer.Serialize(new{id="sample.offline-capabilities",version="1.0.0",
            displayName=new Dictionary<string,string>{{"en-US","Offline proposal fixture"}},sdkRange=">=1.1.0 <2.0.0",targetFramework="net10.0",
            runtimeIds=new[]{"any"},entryAssembly=Path.GetFileName(assembly),entryType=typeof(OpenList.Plugin.Sample.OfflineCapabilities.OfflineCapabilitiesPlugin).FullName,
            capabilities=new[]{"subtitle","download","preview","notification","event"}.Select(type=>new{type,providerId="offline",contractVersion="1.0",configSchemaVersion=1}),settings=Array.Empty<object>()}));
        var variables=new Dictionary<string,string?>{{"OpenList__Plugins__DataDirectory",Path.Combine(root,"data")},{"OpenList__Plugins__PreinstalledDirectory",Path.Combine(root,"preinstalled")},
            {"OpenList__Plugins__Consumers__ResourceAdmissionCapture__PollSeconds","300"}};
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
        try
        {
            await using var factory=new TestWebAppFactory(false,s=>{
                s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true,ResourceProposalTestEnabled:true)));
                s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));s.AddSingleton(new GlobalTokenEpoch(null));});
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);
            await Assert.That(admin.BaseAddress!.IsLoopback&&admin.BaseAddress.Port!=5244&&admin.BaseAddress.Port!=8787).IsTrue();
            var host=factory.Services.GetRequiredService<OpenList.Plugin.Hosting.PluginHost>();
            var runtime=new OpenList.Plugin.Hosting.PluginWorkflowRuntime(host);
            var worker=factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<OpenList.Media.Hosting.ResourceAdmissionEventCaptureWorker>().Single();
            var cfg=factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            long owner;using(var scope=factory.Services.CreateScope())owner=await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Users.Where(x=>x.Username=="admin").Select(x=>x.Id).SingleAsync();
            const string capture="OpenList:Plugins:Consumers:ResourceAdmissionCapture:",review="OpenList:Plugins:Consumers:ResourceAdmissionReview:",proposal="OpenList:Plugins:Consumers:ResourceAdmissionProposal:";
            cfg[capture+"Enabled"]="true";cfg[capture+"OwnerId"]=owner.ToString();
            cfg[review+"Enabled"]="true";cfg[review+"OwnerId"]=owner.ToString();cfg[review+"ProviderId"]="offline";cfg[review+"InstanceId"]="default";cfg[review+"PolicyEpoch"]=Guid.NewGuid().ToString();
            var lib=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
            async Task<int> Code(string path,object body,HttpClient? client=null)
                =>(await Api(client??admin,path,body)).GetProperty("code").GetInt32();
            async Task Grant(long item,Guid unit,long file,bool allowed=true,long? revision=null)
            {
                await Assert.That(await Code("media/manage/resource-graph/reader-grants",new{requestId=Guid.NewGuid(),userId=owner,libraryId=ids.LibraryId,itemId=item,unitId=unit,fileId=file,allowed,expectedRevision=revision})).IsEqualTo(200);
            }
            await Grant(0,Guid.Empty,0);
            async Task<(long Queue,long Item,Guid Unit,long File,string Event,string Resource,string Path)> Admit(string name)
            {
                var path="qa/proposal-"+name+"/a.mp4";await factory.WriteFileAsync(path,[1,3,5,7]);
                var p=await Api(admin,lib+"/preview",new{origin="manual_selection",paths=new[]{"/test/"+path}});await Assert.That(p.GetProperty("code").GetInt32()).IsEqualTo(200);
                var d=p.GetProperty("data");var en=await Api(admin,lib+"/queue/enqueue",new{previewId=d.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{d.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}});
                var queue=en.GetProperty("data").GetProperty("result").GetProperty("rows")[0].GetProperty("id").GetInt64();
                p=await Api(admin,lib+"/queue/decision/preview",new{queueId=queue,expectedRevision=1,action="create",title="Synthetic proposal must not leave source",type=0,versionLabel="QA"});
                await Assert.That(p.GetProperty("code").GetInt32()).IsEqualTo(200);
                var done=await Api(admin,lib+"/queue/decision/confirm",new{previewId=p.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
                await Assert.That(done.GetProperty("code").GetInt32()).IsEqualTo(200);var result=done.GetProperty("data").GetProperty("result");
                var item=result.GetProperty("itemId").GetInt64();var unit=result.GetProperty("unitId").GetGuid();var file=result.GetProperty("fileId").GetInt64();
                await Grant(item,Guid.Empty,0);await Grant(item,unit,0);await Grant(item,unit,file);
                var resource=result.GetProperty("resourceId").GetGuid().ToString("N");await worker.CapturePageAsync(0,CancellationToken.None);
                for(var i=0;i<50&&!runtime.ListEvents().Any(e=>e.ResourceId==resource);i++){await Task.Delay(100);await worker.CapturePageAsync(0,CancellationToken.None);}
                var evt=runtime.ListEvents().Single(e=>e.ResourceId==resource);
                return(queue,item,unit,file,evt.EventId,resource,path);
            }
            string PathOf(long queue,string kind)=>lib+"/queue/"+queue+"/event-"+kind;
            async Task<(Guid Preview,Guid Request)> Review(long queue,string evt)
            {
                var r=await Api(admin,PathOf(queue,"review")+"/preview",new{});await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);
                var preview=r.GetProperty("data").GetProperty("previewId").GetGuid();var request=Guid.NewGuid();
                r=await Api(admin,PathOf(queue,"review")+"/confirm",new{previewId=preview,requestId=request,eventId=evt});
                await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);await Assert.That(r.GetProperty("data").GetProperty("dispatchAllowed").GetBoolean()).IsFalse();
                return(preview,request);
            }
            object PreviewInput((Guid Preview,Guid Request) original,string evt)=>new{reviewPreviewId=original.Preview,reviewRequestId=original.Request,eventId=evt};
            async Task<Guid> Preview(long queue,string evt,(Guid Preview,Guid Request) original)
            {
                var r=await Api(admin,PathOf(queue,"proposal")+"/preview",PreviewInput(original,evt));
                await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);
                return r.GetProperty("data").GetProperty("previewId").GetGuid();
            }
            var legacy=await Admit("legacy");var oldReview=await Review(legacy.Queue,legacy.Event);
            await Assert.That(await Code(PathOf(legacy.Queue,"proposal")+"/preview",PreviewInput(oldReview,legacy.Event))).IsEqualTo(403);
            cfg[proposal+"Enabled"]="true";cfg[proposal+"OwnerId"]=owner.ToString();cfg[proposal+"ProviderId"]="offline";cfg[proposal+"InstanceId"]="default";cfg[proposal+"PolicyEpoch"]=Guid.NewGuid().ToString();
            await Assert.That(await Code(PathOf(legacy.Queue,"proposal")+"/preview",PreviewInput(oldReview,legacy.Event))).IsEqualTo(409);
            var valid=await Admit("valid");
            await Assert.That(await Code(PathOf(valid.Queue,"proposal")+"/preview",PreviewInput(oldReview,valid.Event))).IsEqualTo(409);
            var original=await Review(valid.Queue,valid.Event);
            var ops=Path.Combine(host.Options.DataDirectory,"workflow-journal","operations");
            await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(0); // New nonexec review does not dispatch.
            var preview=await Preview(valid.Queue,valid.Event,original);
            var request=new{previewId=preview,requestId=Guid.NewGuid(),eventId=valid.Event};
            await Assert.That(await Code(PathOf(valid.Queue,"proposal")+"/history",request)).IsEqualTo(404);
            await Task.Delay(1100);using var different=factory.CreateClient();await Login(different);
            await Assert.That(await Code(PathOf(valid.Queue,"proposal")+"/confirm",request,different)).IsEqualTo(409);
            await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(0);
            var finished=await Api(admin,PathOf(valid.Queue,"proposal")+"/confirm",request);
            await Assert.That(finished.GetProperty("code").GetInt32()).IsEqualTo(200);var result=finished.GetProperty("data");
            await Assert.That(result.GetProperty("state").GetString()).IsEqualTo("proposal-recorded-only");
            await Assert.That(result.GetProperty("executionAllowed").GetBoolean()).IsFalse();await Assert.That(result.GetProperty("externalDispatchAllowed").GetBoolean()).IsFalse();
            await Assert.That(result.GetProperty("proposalCount").GetInt32()).IsEqualTo(1);
            await Assert.That(result.GetProperty("proposals")[0].GetProperty("subjectId").GetString()).IsEqualTo(valid.Resource);
            await Assert.That(result.GetProperty("correlationId").GetString()).IsEqualTo(valid.Event);
            await Assert.That(result.GetProperty("causationId").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(result.GetRawText().Contains("Synthetic proposal")||result.GetRawText().Contains("a.mp4")).IsFalse();
            var historic=await Api(admin,PathOf(valid.Queue,"proposal")+"/confirm",request);
            await Assert.That(historic.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("historical-proposal-only");
            await Assert.That(historic.GetProperty("data").GetProperty("proposals").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(await Code(PathOf(valid.Queue,"proposal")+"/preview",PreviewInput(original,valid.Event))).IsEqualTo(409);
            // Current source/evidence changes invalidate new proposal previews before any claim.
            var changed=await Admit("acl");var changedReview=await Review(changed.Queue,changed.Event);var changedPreview=await Preview(changed.Queue,changed.Event,changedReview);
            await Grant(changed.Item,changed.Unit,changed.File,false,1);await Grant(changed.Item,changed.Unit,changed.File,true,2);
            await Assert.That(await Code(PathOf(changed.Queue,"proposal")+"/confirm",new{previewId=changedPreview,requestId=Guid.NewGuid(),eventId=changed.Event})).IsEqualTo(409);
            await Assert.That(await Code(PathOf(changed.Queue,"proposal")+"/preview",PreviewInput(changedReview,changed.Event))).IsEqualTo(409);
            var replaced=await Admit("bytes");var replacedReview=await Review(replaced.Queue,replaced.Event);var replacedPreview=await Preview(replaced.Queue,replaced.Event,replacedReview);
            var file=factory.ResolvePath(replaced.Path);var mtime=File.GetLastWriteTimeUtc(file);await File.WriteAllBytesAsync(file,[7,5,3,1]);File.SetLastWriteTimeUtc(file,mtime);
            await Assert.That(await Code(PathOf(replaced.Queue,"proposal")+"/confirm",new{previewId=replacedPreview,requestId=Guid.NewGuid(),eventId=replaced.Event})).IsEqualTo(409);
            var epochChanged=await Admit("epoch");var epochReview=await Review(epochChanged.Queue,epochChanged.Event);
            cfg[proposal+"ProviderId"]="legacy-provider";
            await Assert.That(await Code(PathOf(epochChanged.Queue,"proposal")+"/preview",PreviewInput(epochReview,epochChanged.Event))).IsEqualTo(409);
            cfg[proposal+"ProviderId"]="offline";
            var closedPreview=await Preview(epochChanged.Queue,epochChanged.Event,epochReview);var closedRequest=new{previewId=closedPreview,requestId=Guid.NewGuid(),eventId=epochChanged.Event};
            cfg[proposal+"Enabled"]="false";await Assert.That(await Code(PathOf(epochChanged.Queue,"proposal")+"/confirm",closedRequest)).IsEqualTo(403);
            cfg[proposal+"Enabled"]="true";await Assert.That(await Code(PathOf(epochChanged.Queue,"proposal")+"/confirm",closedRequest)).IsEqualTo(409);
            var epochPreview=await Preview(epochChanged.Queue,epochChanged.Event,epochReview);
            cfg[proposal+"PolicyEpoch"]=Guid.NewGuid().ToString();
            await Assert.That(await Code(PathOf(epochChanged.Queue,"proposal")+"/confirm",new{previewId=epochPreview,requestId=Guid.NewGuid(),eventId=epochChanged.Event})).IsEqualTo(409);
            var lifeChanged=await Admit("lifecycle");var lifeReview=await Review(lifeChanged.Queue,lifeChanged.Event);var lifePreview=await Preview(lifeChanged.Queue,lifeChanged.Event,lifeReview);
            host.StateStore.Mutate(state=>state.Plugins["sample.synthetic-lifecycle-change"]=new OpenList.Plugin.Hosting.PluginStateEntry{Enabled=false});
            await Assert.That(await Code(PathOf(lifeChanged.Queue,"proposal")+"/confirm",new{previewId=lifePreview,requestId=Guid.NewGuid(),eventId=lifeChanged.Event})).IsEqualTo(409);
            await Assert.That(await Code(PathOf(lifeChanged.Queue,"proposal")+"/preview",PreviewInput(lifeReview,lifeChanged.Event))).IsEqualTo(409);
            foreach(var instance in new[]{"qa-unknown","qa-retry","qa-wrong-subject"})
            {
                cfg[review+"InstanceId"]=instance;cfg[proposal+"InstanceId"]=instance;var errorEvent=await Admit(instance);
                var r=await Review(errorEvent.Queue,errorEvent.Event);var plan=await Preview(errorEvent.Queue,errorEvent.Event,r);
                var once=new{previewId=plan,requestId=Guid.NewGuid(),eventId=errorEvent.Event};
                var denied=await Api(admin,PathOf(errorEvent.Queue,"proposal")+"/confirm",once);
                await Assert.That(denied.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("proposal-unknown");
                await Assert.That(denied.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(1);
                var again=await Api(admin,PathOf(errorEvent.Queue,"proposal")+"/confirm",once);
                await Assert.That(again.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("proposal-unknown");
                await Assert.That(again.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(1);
                await Assert.That(await Code(PathOf(errorEvent.Queue,"proposal")+"/preview",PreviewInput(r,errorEvent.Event))).IsEqualTo(409);
                if(instance=="qa-unknown")
                {
                    // An absent SDK claim after a durable business intent must not initiate another attempt.
                    // Temporarily withhold the actual synthetic journal row (not a fabricated result), then restore.
                    var operation=Directory.GetFiles(ops,"*.json").Single(path=>JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)).GetProperty("Id").GetString()==errorEvent.Event);
                    var held=Path.Combine(root,"withheld-synthetic-attempt.json");File.Move(operation,held);
                    try
                    {
                        var missing=await Api(admin,PathOf(errorEvent.Queue,"proposal")+"/history",once);
                        await Assert.That(missing.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("proposal-unknown");
                        await Assert.That(missing.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(0);
                        var readAgain=await Api(admin,PathOf(errorEvent.Queue,"proposal")+"/confirm",once);
                        await Assert.That(readAgain.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(0);
                        await Assert.That(File.Exists(operation)).IsFalse();
                    }
                    finally{File.Move(held,operation);}
                }
            }
            cfg[review+"InstanceId"]="qa-hold";cfg[proposal+"InstanceId"]="qa-hold";
            var heldResource=await Admit("held");var heldReview=await Review(heldResource.Queue,heldResource.Event);
            var heldPreview=await Preview(heldResource.Queue,heldResource.Event,heldReview);
            var heldRequest=new{previewId=heldPreview,requestId=Guid.NewGuid(),eventId=heldResource.Event};
            // Hold the actual trusted offline handler open while the real ACL writer races.
            // The app intent and SDK attempt must already be durable before the provider is active.
            var pending=Api(admin,PathOf(heldResource.Queue,"proposal")+"/confirm",heldRequest);
            for(var i=0;i<100&&host.Find("sample.offline-capabilities")!.ActiveDispatchCount==0;i++)await Task.Delay(20);
            await Assert.That(host.Find("sample.offline-capabilities")!.ActiveDispatchCount>0).IsTrue();
            using(var observe=factory.Services.CreateScope())
            {
                var checking=observe.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await checking.Set<ResourceGraphReceipt>().AnyAsync(r=>r.ResultJson.Contains("resource-event-proposal-intent-v1")&&r.ResultJson.Contains(heldResource.Event))).IsTrue();
                await Assert.That(Directory.GetFiles(ops,"*.json").Any(path=>JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path)).GetProperty("Id").GetString()==heldResource.Event)).IsTrue();
            }
            var revoke=new{requestId=Guid.NewGuid(),userId=owner,libraryId=ids.LibraryId,itemId=heldResource.Item,unitId=heldResource.Unit,fileId=heldResource.File,allowed=false,expectedRevision=1L};
            await Assert.That(await Code("media/manage/resource-graph/reader-grants",revoke)).IsEqualTo(409);
            var heldOutcome=await pending;await Assert.That(heldOutcome.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("proposal-recorded-only");
            await Assert.That(heldOutcome.GetProperty("data").GetProperty("proposals")[0].GetProperty("subjectId").GetString()).IsEqualTo(heldResource.Resource);
            // The same uncommitted revoke now succeeds. Historical receipt is not another call.
            await Assert.That(await Code("media/manage/resource-graph/reader-grants",revoke)).IsEqualTo(200);
            var heldHistory=await Api(admin,PathOf(heldResource.Queue,"proposal")+"/history",heldRequest);
            await Assert.That(heldHistory.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("historical-proposal-only");
            await Assert.That(heldHistory.GetProperty("data").GetProperty("proposals").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(Directory.GetFiles(ops,"*.json").Length).IsEqualTo(5);
            using var final=factory.Services.CreateScope();var db=final.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r=>r.ResultJson.Contains("resource-event-proposal-intent-v1"))).IsEqualTo(5);
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(10);
        }
        finally{foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    [Test]
    public async Task Resource_Event_And_Real_Acl_Revocation_Use_The_Same_Library_Lease()
    {
        if(!OperatingSystem.IsWindows())return;
        const string prefix="OpenList:Plugins:Consumers:ResourceAdmissionCapture:";
        const string poll="OpenList__Plugins__Consumers__ResourceAdmissionCapture__PollSeconds";
        var eventRoot=Path.Combine(Path.GetTempPath(),"OpenListAdmissionRace-"+Guid.NewGuid().ToString("N"));
        var variables=new Dictionary<string,string?>{{poll,"300"},{"OpenList__Plugins__DataDirectory",Path.Combine(eventRoot,"data")},{"OpenList__Plugins__PreinstalledDirectory",Path.Combine(eventRoot,"empty")}};
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
        try
        {
            await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));s.AddSingleton(new GlobalTokenEpoch(null));});
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();var ids=await SeedAsync(factory);await Login(admin);
            var host=factory.Services.GetRequiredService<OpenList.Plugin.Hosting.PluginHost>();var runtime=new OpenList.Plugin.Hosting.PluginWorkflowRuntime(host);
            var worker=factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<OpenList.Media.Hosting.ResourceAdmissionEventCaptureWorker>().Single();
            var config=factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();config[prefix+"Enabled"]="false";
            long owner;using(var scope=factory.Services.CreateScope()){owner=await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Users.Where(x=>x.Username=="admin").Select(x=>x.Id).SingleAsync();}
            config[prefix+"OwnerId"]=owner.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await factory.WriteFileAsync("qa/event-race/a.mp4",[1,3,5,7]);var root=$"media/manage/resource-intake/libraries/{ids.LibraryId}";
            var pp=await Api(admin,root+"/preview",new{origin="manual_selection",paths=new[]{"/test/qa/event-race/a.mp4"}});await Assert.That(pp.GetProperty("code").GetInt32()).IsEqualTo(200);var p=pp.GetProperty("data");
            var queued=await Api(admin,root+"/queue/enqueue",new{previewId=p.GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid(),candidateIds=new[]{p.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid()}});
            await Assert.That(queued.GetProperty("code").GetInt32()).IsEqualTo(200);var q=queued.GetProperty("data").GetProperty("result").GetProperty("rows")[0].GetProperty("id").GetInt64();
            var preview=await Api(admin,root+"/queue/decision/preview",new{queueId=q,expectedRevision=1,action="create",title="QA race",type=0,versionLabel="QA"});await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
            var confirmed=await Api(admin,root+"/queue/decision/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
            var item=confirmed.GetProperty("data").GetProperty("result").GetProperty("itemId").GetInt64();var unit=confirmed.GetProperty("data").GetProperty("result").GetProperty("unitId").GetGuid();var file=confirmed.GetProperty("data").GetProperty("result").GetProperty("fileId").GetInt64();
            const string path="media/manage/resource-graph/reader-grants";
            async Task Grant(long work,Guid u,long f)
            {var x=await Api(admin,path,new{requestId=Guid.NewGuid(),userId=owner,libraryId=ids.LibraryId,itemId=work,unitId=u,fileId=f,allowed=true,expectedRevision=(long?)null});await Assert.That(x.GetProperty("code").GetInt32()).IsEqualTo(200);}
            await Grant(0,Guid.Empty,0);await Grant(item,Guid.Empty,0);await Grant(item,unit,0);await Grant(item,unit,file);
            // Hold the actual journal file lock so the real observer retains the library
            // lease while a real authenticated ACL revoke request runs concurrently.
            var journalRoot=Path.Combine(host.Options.DataDirectory,"workflow-journal");Directory.CreateDirectory(journalRoot);
            var journalLock=Path.Combine(journalRoot,"journal.lock");
            Task<long> capture;
            var revoke=new{requestId=Guid.NewGuid(),userId=owner,libraryId=ids.LibraryId,itemId=item,unitId=unit,fileId=file,allowed=false,expectedRevision=1L};
            using(var journal=new FileStream(journalLock,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            {
                config[prefix+"Enabled"]="true";capture=Task.Run(()=>worker.CapturePageAsync(0,CancellationToken.None));
                using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var held=false;
                for(var i=0;i<100;i++)
                {
                    var tryLease=MediaLibraryLease.TryAcquire(db,ids.LibraryId);
                    if(tryLease is null){held=true;break;}
                    tryLease.Dispose();await Task.Delay(10);
                }
                await Assert.That(held).IsTrue();
                await Assert.That((await Api(admin,path,revoke)).GetProperty("code").GetInt32()).IsEqualTo(409);
            }
            await capture;await Assert.That(runtime.ListEvents().Count).IsEqualTo(1);
            await Assert.That((await Api(admin,path,revoke)).GetProperty("code").GetInt32()).IsEqualTo(200);
            await worker.CapturePageAsync(0,CancellationToken.None);await Assert.That(runtime.ListEvents().Count).IsEqualTo(1);
            await Assert.That(Directory.GetFiles(Path.Combine(journalRoot,"operations"),"*.json").Length).IsEqualTo(0);
        }
        finally{foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);try{Directory.Delete(eventRoot,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
