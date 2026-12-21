using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Transcode;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static class ClientMediaEndpoints
{
    private sealed record Login(string Username, string Pw);
    private sealed record Position(string ItemId, string? MediaSourceId, long PositionTicks);
    private sealed record Device(long UserId, string Stamp);
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = null };
    private static readonly MemoryCache Devices = new(new MemoryCacheOptions { SizeLimit = 256 });
    private static readonly string ServerId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        Environment.MachineName + AppContext.BaseDirectory)))[..32];

    private static IResult Json(object value) => Results.Json(value, Wire);
    private static string Id(char type, long value) => type + value.ToString("x31");
    private static long Parse(string? value, char type) =>
        Guid.TryParse(value, out var id) && id.ToString("N")[0] == type &&
        long.TryParse(id.ToString("N").AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var n) && n > 0 ? n : 0;
    private static User Viewer(HttpContext ctx) => (User)ctx.Items[typeof(Device)]!;
    private static object Account(User user) => new { Id = Id('a', user.Id), Name = user.Username, ServerId };
    private static string Stamp(User user) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        user.Username + "\n" + user.PasswordHash + "\n" + user.Password + "\n" + user.TwoFactorEnabled)));
    private static string Token(HttpRequest request)
    {
        var token = request.Headers["X-Emby-Token"].ToString();
        if (token == "") token = request.Headers["X-MediaBrowser-Token"].ToString();
        if (token == "") token = request.Query["api_key"].ToString();
        if (token == "") token = Regex.Match(request.Headers.Authorization.ToString(),
            "Token=\"([a-f0-9]{64})\"", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50)).Groups[1].Value;
        return token;
    }

    internal static void MapClientMedia(this IEndpointRouteBuilder app)
    {
        if (Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN") != "1") return;
        var root = app.MapGroup("/jellyfin").AllowAnonymous();
        var info = new { Id = ServerId, ServerName = "OpenList.Net", ProductName = "OpenList.Net",
            Version = typeof(ClientMediaEndpoints).Assembly.GetName().Version?.ToString(), StartupWizardCompleted = true };
        root.MapGet("/System/Info/Public", () => Json(info));
        root.MapGet("/Users/Public", () => Json(Array.Empty<object>()));
        root.MapGet("/Branding/Configuration", () => Json(new { }));
        root.MapPost("/Users/AuthenticateByName", async (Login input, IAuthService auth, IUserService users, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Username) || string.IsNullOrEmpty(input.Pw)) return Results.Unauthorized();
            var result = await auth.LoginAsync(input.Username, input.Pw, null, ct);
            if (result.Code != 200 || string.IsNullOrEmpty(result.Data)) return Results.Unauthorized();
            var user = (await users.GetByNameAsync(input.Username, ct)).Data;
            if (user is null || user.Disabled || user.TwoFactorEnabled) return Results.Unauthorized();
            var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            Devices.Set(key, new Device(user.Id, Stamp(user)), new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromDays(7)));
            return Json(new { AccessToken = key, ServerId, User = Account(user) });
        });
        var g = root.MapGroup("");
        g.AddEndpointFilter(async (context, next) =>
        {
            var ctx = context.HttpContext;
            if (!Devices.TryGetValue<Device>(Token(ctx.Request), out var device) || device is null) return Results.Unauthorized();
            var user = (await ctx.RequestServices.GetRequiredService<IUserService>().GetAsync(device.UserId, ctx.RequestAborted)).Data;
            if (user is null || user.Disabled || Stamp(user) != device.Stamp) return Results.Unauthorized();
            ctx.Items[typeof(Device)] = user;
            return await next(context);
        });
        g.MapGet("/System/Info", () => Json(info));
        g.MapGet("/Users/Me", (HttpContext ctx) => Json(Account(Viewer(ctx))));
        g.MapPost("/Sessions/Logout", (HttpContext ctx) => { Devices.Remove(Token(ctx.Request)); return Results.NoContent(); });
        g.MapGet("/UserViews", async (HttpContext ctx, IMediaLibraryService libs, CancellationToken ct) =>
        {
            var list = (await libs.ListAsync(Viewer(ctx), ct)).Data ?? [];
            return Json(new { Items = list.Select(l => new { Id = Id('b', l.Id), Name = l.Name, Type = "CollectionFolder", IsFolder = true, ServerId }), TotalRecordCount = list.Count });
        });
        g.MapGet("/Items", Browse);
        g.MapGet("/UserItems/Resume", Browse);
        g.MapGet("/Items/{id}", async (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, CancellationToken ct) =>
        {
            var user = Viewer(ctx);
            var item = (await libs.GetItemAsync(Parse(id, 'c'), user, ct)).Data;
            return item is null ? Results.NotFound() : Json(Card(item, (await states.GetAsync(item.Id, user, ct)).Data));
        });
        g.MapGet("/Items/{id}/Images/{kind}", async (string id, string kind, HttpContext ctx, IMediaLibraryService libs, IFileSystemService fs, CancellationToken ct) =>
        {
            var user = Viewer(ctx);
            var item = (await libs.GetItemAsync(Parse(id, 'c'), user, ct)).Data;
            var path = kind.Equals("Backdrop", StringComparison.OrdinalIgnoreCase) ? item?.BackdropPath : item?.PosterPath;
            if (string.IsNullOrEmpty(path) || MediaImages.IsRemote(path)) return Results.NotFound();
            return await MediaImages.ServeAsync(path, user, fs, ct);
        });
        g.MapMethods("/Items/{id}/PlaybackInfo", ["GET", "POST"], async (string id, HttpContext ctx, IMediaLibraryService libs, CancellationToken ct) =>
        {
            var files = (await libs.ListItemFilesAsync(Parse(id, 'c'), Viewer(ctx), ct)).Data;
            if (files is not { Count: > 0 }) return Results.NotFound();
            var sources = files.Select(file => new {
                Id = Id('d', file.Id), Name = Path.GetFileName(file.Path), Protocol = "Http", Type = "Default",
                Container = Path.GetExtension(file.Path).TrimStart('.'), Size = file.Size,
                RunTimeTicks = file.DurationSeconds * TimeSpan.TicksPerSecond, SupportsDirectPlay = false,
                SupportsDirectStream = true, SupportsTranscoding = false,
                DirectStreamUrl = $"/Videos/{Id('c', file.ItemId)}/stream?MediaSourceId={Id('d', file.Id)}"
            });
            return Json(new { MediaSources = sources, PlaySessionId = Guid.NewGuid().ToString("N") });
        });
        g.MapMethods("/Videos/{id}/stream", ["GET", "HEAD"], Stream);
        g.MapMethods("/Videos/{id}/stream.{container}", ["GET", "HEAD"], Stream);
        g.MapPost("/Sessions/Playing", Progress);
        g.MapPost("/Sessions/Playing/Progress", Progress);
        g.MapPost("/Sessions/Playing/Stopped", Progress);
        g.MapMethods("/UserFavoriteItems/{id}", ["POST", "DELETE"], Update);
        g.MapMethods("/UserPlayedItems/{id}", ["POST", "DELETE"], Update);
        root.Map("/{**unmatched}", () => Results.NotFound());
    }

    private static object Card(MediaItem item, UserMediaState? state) => new
    {
        Id = Id('c', item.Id), ServerId, Name = item.Title, Type = "Movie", MediaType = "Video", IsFolder = false,
        ProductionYear = item.Year, item.Overview, item.Genres,
        ImageTags = item.PosterPath == null ? new Dictionary<string, string>() : new() { ["Primary"] = item.Id.ToString() },
        UserData = new { Played = state?.Watched ?? false, IsFavorite = state?.Favorite ?? false,
            PlaybackPositionTicks = (state?.ProgressSeconds ?? 0) * TimeSpan.TicksPerSecond }
    };

    private static async Task<IResult> Browse(HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var q = ctx.Request.Query;
        int.TryParse(q["StartIndex"], out var offset);
        offset = Math.Clamp(offset, 0, 10000000);
        var limit = int.TryParse(q["Limit"], out var requested) ? Math.Clamp(requested, 1, 200) : 50;
        var query = new MediaItemQuery { Page = offset / limit + 1, PerPage = limit, Keyword = q["SearchTerm"],
            LibraryId = Parse(q["ParentId"], 'b'), State = ctx.Request.Path.Value!.EndsWith("/Resume", StringComparison.OrdinalIgnoreCase) ? "in-progress" : null };
        var page = (await libs.ListItemsAsync(query, user, ct)).Data;
        if (page is null) return Results.NotFound();
        var rows = page.Content.Skip(offset % limit).ToList();
        if (rows.Count < limit && offset + rows.Count < page.Total)
        {
            query.Page++;
            var more = (await libs.ListItemsAsync(query, user, ct)).Data;
            if (more != null) rows.AddRange(more.Content.Take(limit - rows.Count));
        }
        var progress = (await states.GetStatesAsync(rows.Select(i => i.Id).ToList(), user, ct)).Data?.ToDictionary(s => s.ItemId);
        return Json(new { Items = rows.Select(i => Card(i, progress?.GetValueOrDefault(i.Id))), TotalRecordCount = page.Total, StartIndex = offset });
    }

    private static async Task<IResult> Stream(string id, HttpContext ctx, IMediaLibraryService libs, MountService mount, CancellationToken ct)
    {
        var files = (await libs.ListItemFilesAsync(Parse(id, 'c'), Viewer(ctx), ct)).Data;
        var source = ctx.Request.Query["MediaSourceId"].ToString();
        var file = source == "" ? files?.FirstOrDefault() : files?.FirstOrDefault(f => f.Id == Parse(source, 'd'));
        if (file is null) return Results.NotFound();
        var path = new UPath(file.Path);
        if (!mount.Root.FileExists(path)) return Results.NotFound();
        var repairs = ctx.RequestServices.GetRequiredService<Mp4RepairService>();
        if (await repairs.OpenAsync(mount, file.Path, ct) is { } repaired)
            return Results.Stream(repaired, "video/mp4", enableRangeProcessing: true);
        return Results.Stream(mount.Root.OpenFile(path, FileMode.Open, FileAccess.Read), new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider().TryGetContentType(file.Path, out var mime) ? mime : "application/octet-stream", enableRangeProcessing: true);
    }

    private static async Task<IResult> Progress(Position input, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states,
        IUserMediaFileStateService fileStates, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var id = Parse(input.ItemId, 'c');
        var files = (await libs.ListItemFilesAsync(id, user, ct)).Data;
        var file = string.IsNullOrEmpty(input.MediaSourceId) ? files?.FirstOrDefault() : files?.FirstOrDefault(f => f.Id == Parse(input.MediaSourceId, 'd'));
        if (file is null) return Results.NotFound();
        var seconds = Math.Max(0, input.PositionTicks / TimeSpan.TicksPerSecond);
        if (seconds > 0)
        {
            await fileStates.UpdateAsync(file.Id, new() { PositionSeconds = seconds }, user, ct);
            await states.UpdateAsync(id, new() { ProgressSeconds = seconds }, user, ct);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> Update(string id, HttpContext ctx, IUserMediaStateService states, CancellationToken ct)
    {
        var set = HttpMethods.IsPost(ctx.Request.Method);
        var patch = ctx.Request.Path.Value!.Contains("/UserPlayedItems/", StringComparison.OrdinalIgnoreCase)
            ? new UpdateUserMediaStateReq { Watched = set, ProgressSeconds = 0 } : new UpdateUserMediaStateReq { Favorite = set };
        var state = (await states.UpdateAsync(Parse(id, 'c'), patch, Viewer(ctx), ct)).Data;
        return state is null ? Results.NotFound() : Json(new { Played = state.Watched, IsFavorite = state.Favorite });
    }
}
