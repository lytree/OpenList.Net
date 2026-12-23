using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Infrastructure.Transcode;
using OpenList.Server.Middleware;
using OpenList.Vfs;

namespace OpenList.Server.Endpoints;

/// <summary>
/// 签名 URL 端点：/d/（直接下载）、/p/（代理下载）、
/// /ad/（归档下载/列表）、/ap/（归档代理）、/ae/（归档内部解压）。
/// 对应 OpenList Go <c>server/handles/down.go</c> 与 <c>server/handles/archive.go</c>。
/// 全部公开（无需 JWT）；<b>是否要求 <c>?sign=</c> 由签名策略决定</b> ——
/// 只有 <c>sign_all</c> 开启、路径所属存储勾了 <c>enable_sign</c>、或路径落在设了密码的 meta 目录下时才校验，
/// 其余情况放行（对齐 Go <c>middlewares.Down</c> 的 <c>needSign</c>）。
/// 否则 <c>.strm</c>、播放器书签、第三方下载器等不经过 <c>fs/get</c> 的直链会一律 401。
/// GET 与 HEAD 均受支持，便于播放器/下载器探测大小与 Range 支持。
/// </summary>
public static class SignEndpoints
{
    /// <summary>签名 URL 端点使用的访客用户（无 JWT，仅凭签名访问）。</summary>
    private static readonly User GuestUser = new() { Id = 0, Username = "" };

    /// <summary>归档内条目的 MIME 推断（按扩展名，缺省 octet-stream）。</summary>
    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

    /// <summary>
    /// 注册 /d、/p、/ad、/ap、/ae 签名路由（匿名 + 路径签名校验）。
    /// 校验失败返回 401；GET 负责下载/列表/解压，HEAD 用于探测而不产生副作用。
    /// </summary>
    public static IEndpointRouteBuilder MapSignApi(this IEndpointRouteBuilder app)
    {
        // /d/{path}?sign=... — 直接下载：当驱动实现了 IFileSystemLinkProvider 且能给出直链时
        // 302 跳转到原始文件 URL，否则回退为流式传输（与 /p/ 一致）。本地驱动始终走流式传输。
        app.MapGet("/d/{**path}", async (
            string path,
            string? sign,
            ISignService signs,
            IFileSystemService fs,
            MountService mount,
            ISettingService settings,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await DownloadAsync(mount, fullPath, ctx, preferProxy: false, settings, limits);
        }).AllowAnonymous();

        // /p/{path}?sign=... — 代理下载：始终通过服务器流式传输文件
        // （用于驱动必须代理的场景，或需要 Range 支持的多媒体播放）。
        // 驱动能提供区间读取器时（阿里云盘等有回调并发配额的服务）优先走驱动读端，
        // 否则回退为通用 VFS 流式传输。
        // 同一挂载点上的 ?type=thumb 是缩略图服务（对齐 Go 上游），在鉴权之后分流；
        // ?type=hls 是按需转码（播放器「自定义清晰度」），同样在鉴权之后分流。
        app.MapGet("/p/{**path}", async (
            string path,
            string? sign,
            string? type,
            string? w,
            string? h,
            string? at,
            string? fmt,
            string? q,
            string? seg,
            string? a,
            string? ss,
            ISignService signs,
            IFileSystemService fs,
            MountService mount,
            ThumbnailService thumbs,
            VideoTranscodeService transcodes,
            PlaybackService playback,
            ISettingService settings,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            if (IsThumbRequest(type))
                return await ThumbnailAsync(thumbs, fullPath, w, h, at, fmt, q, ctx, head: false);
            // 旧播放器按 track 选轨，播放决策使用 a / fmt（无音轨时可省略 a）。
            if (type == "vtt" || ((type is "remux" or "audio") && ctx.Request.Query.ContainsKey("track")))
            {
                if (!int.TryParse(ctx.Request.Query["track"], out var track)) return Results.BadRequest();
                ctx.Response.ContentType = type == "vtt" ? "text/vtt; charset=utf-8" : "video/mp4";
                ctx.Response.Headers.CacheControl = "private, no-store";
                var ok = await transcodes.PipeAsync(fullPath, type, track, ctx.Response.Body, ctx.RequestAborted);
                return ok || ctx.Response.HasStarted ? Results.Empty : Results.StatusCode(415);
            }
            if (IsHlsRequest(type))
                return await HlsAsync(transcodes, fullPath, q, seg, ctx);
            if (IsRemuxRequest(type))
                return await PlaybackStreamAsync(playback, fullPath, PlaybackMode.Remux, a, fmt, ss, ctx, head: false);
            if (IsAudioTranscodeRequest(type))
                return await PlaybackStreamAsync(playback, fullPath, PlaybackMode.AudioTranscode, a, fmt, ss, ctx, head: false);
            return await DownloadAsync(mount, fullPath, ctx, preferProxy: true, settings, limits);
        }).AllowAnonymous();

        // HEAD /d/ 与 /p/ — Go 在 GET 之外同时注册了 HEAD。播放器与下载管理器
        // 常先发 HEAD 探测文件大小/Range 支持，再发起实际 GET。
        // 两条路径均只写响应头不读内容（代理路径尤其重要：HEAD 不应消耗远端并发配额）。
        app.MapMethods("/d/{**path}", new[] { "HEAD" }, async (
            string path,
            string? sign,
            ISignService signs,
            MountService mount,
            ISettingService settings,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await DownloadAsync(mount, fullPath, ctx, preferProxy: false, settings, limits);
        }).AllowAnonymous();
        app.MapMethods("/p/{**path}", new[] { "HEAD" }, async (
            string path,
            string? sign,
            string? type,
            string? w,
            string? h,
            string? a,
            string? fmt,
            string? ss,
            ISignService signs,
            MountService mount,
            ThumbnailService thumbs,
            PlaybackService playback,
            ISettingService settings,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            if (IsThumbRequest(type))
                return await ThumbnailAsync(thumbs, fullPath, w, h, null, null, null, ctx, head: true);
            if (IsRemuxRequest(type))
                return await PlaybackStreamAsync(playback, fullPath, PlaybackMode.Remux, a, fmt, ss, ctx, head: true);
            if (IsAudioTranscodeRequest(type))
                return await PlaybackStreamAsync(playback, fullPath, PlaybackMode.AudioTranscode, a, fmt, ss, ctx, head: true);
            return await DownloadAsync(mount, fullPath, ctx, preferProxy: true, settings, limits);
        }).AllowAnonymous();

        // --- 归档签名路由（对齐 Go /ad/、/ap/、/ae/）---
        // /ad/{path}?sign=... — 归档列表：将归档内的条目列表以 JSON 返回。
        // 委托给 IFileSystemService.ArchiveListAsync；当底层驱动未实现
        // IFileSystemArchiveReader 时返回 501（路由与签名已就位，驱动层待接入）。
        app.MapGet("/ad/{**path}", async (
            string path,
            string? sign,
            ISignService signs,
            IFileSystemService fs,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return Results.Ok(await fs.ArchiveListAsync(fullPath, null, GuestUser));
        }).AllowAnonymous();

        // /ap/{path}?sign=... — 归档代理：直接流式传输归档文件本身（行为与 /d/ 相同），
        // 但语义上与 /d/ 区分，便于未来对归档流量做差异化限流或日志记录。
        app.MapGet("/ap/{**path}", async (
            string path,
            string? sign,
            ISignService signs,
            MountService mount,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await FileDownloadHelper.StreamFileAsync(mount, fullPath, ctx, limits);
        }).AllowAnonymous();

        // /ae/{path}?sign=...&inner=/a/b.txt&pass=... — 归档内联访问（只读）。
        // - 带 `inner`：把归档内该条目流式返回（可 Range），供预览器直接渲染；
        // - 不带 `inner`：**拒绝**。历史行为是「解压到归档所在目录」，但这条路由是匿名的，
        //   只凭 URL 签名放行，等于让任何拿到链接的人（包括 <c>.strm</c>、播放器书签、
        //   第三方下载器）在服务器上写文件。解压属于写操作，只能走登录态的
        //   /api/fs/archive/decompress（带权限位 + meta 双重门禁）。
        app.MapGet("/ae/{**path}", async (
            string path,
            string? sign,
            string? inner,
            string? pass,
            ISignService signs,
            IFileSystemService fs,
            RateLimitManager limits,
            HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();

            if (string.IsNullOrEmpty(inner))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Results.Json(
                    Resp.Fail("archive extraction requires an authenticated session", RespCodes.Forbidden),
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var resp = await fs.OpenArchiveEntryAsync(fullPath, inner, pass, GuestUser);
            if (resp.Code != 200 || resp.Data is null)
                return Results.NotFound(resp.Message);
            // 用条目自身扩展名推 MIME，浏览器才能直接渲染图片/视频/PDF
            var name = inner.TrimEnd('/').Split('/').Last();
            var contentType = ContentTypeProvider.TryGetContentType(name, out var mapped)
                ? mapped
                : "application/octet-stream";
            // 归档条目由框架直接拷给客户端，只能从读端限速（对应服务端下载预算）。
            await limits.EnsureFreshAsync(ctx.RequestAborted);
            return Results.File(
                TrafficLimit.LimitRead(resp.Data, limits.ServerDownload), contentType, enableRangeProcessing: true);
        }).AllowAnonymous();

        // HEAD /ad/、/ap/、/ae/ — 仅探测大小/Range 支持，不触发归档逻辑。
        // 注意：此处仍调用 StreamFileAsync，若目标是归档文件则实际输出其二进制流。
        app.MapMethods("/ad/{**path}", new[] { "HEAD" }, async (
            string path, string? sign, ISignService signs, MountService mount,
            RateLimitManager limits, HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await FileDownloadHelper.StreamFileAsync(mount, fullPath, ctx, limits);
        }).AllowAnonymous();
        app.MapMethods("/ap/{**path}", new[] { "HEAD" }, async (
            string path, string? sign, ISignService signs, MountService mount,
            RateLimitManager limits, HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await FileDownloadHelper.StreamFileAsync(mount, fullPath, ctx, limits);
        }).AllowAnonymous();
        app.MapMethods("/ae/{**path}", new[] { "HEAD" }, async (
            string path, string? sign, ISignService signs, MountService mount,
            RateLimitManager limits, HttpContext ctx) =>
        {
            var fullPath = NormalizePath(path);
            if (!await IsAllowedAsync(signs, fullPath, sign, ctx)) return Results.Unauthorized();
            return await FileDownloadHelper.StreamFileAsync(mount, fullPath, ctx, limits);
        }).AllowAnonymous();

        return app;
    }

    /// <summary>
    /// 是否为缩略图请求（<c>?type=thumb</c>）。其它 <c>type</c> 值一律按普通下载处理，
    /// 保证旧客户端、旧播放器、外来下载器拼的任何 query 都不改变既有行为。
    /// </summary>
    private static bool IsThumbRequest(string? type)
        => string.Equals(type, "thumb", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为按需转码请求（<c>?type=hls</c>）。</summary>
    private static bool IsHlsRequest(string? type)
        => string.Equals(type, "hls", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为无损转封装请求（<c>?type=remux</c>）。</summary>
    private static bool IsRemuxRequest(string? type)
        => string.Equals(type, "remux", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为仅音频转码请求（<c>?type=audio</c>）。</summary>
    private static bool IsAudioTranscodeRequest(string? type)
        => string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Remux / 仅音频转码的流式输出（M2 / §4.2）：ffmpeg stdout 直接写响应体。
    /// 输出是无损转封装或音频转 AAC 的分片 MP4 / Matroska，不支持 Range；拖动通过
    /// <c>ss</c> 参数从指定位置重新起流。HEAD 只回头信息、不启动 ffmpeg。
    /// </summary>
    private static async Task<IResult> PlaybackStreamAsync(
        PlaybackService playback,
        string path,
        PlaybackMode mode,
        string? audioRaw,
        string? containerRaw,
        string? startRaw,
        HttpContext ctx,
        bool head)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var container = string.IsNullOrWhiteSpace(containerRaw)
            ? "mp4"
            : MediaNaming.NormalizeContainerAlias(containerRaw);
        var contentType = container switch
        {
            "mkv" => "video/x-matroska",
            "webm" => "video/webm",
            _ => "video/mp4",
        };

        if (head)
        {
            ctx.Response.ContentType = contentType;
            ctx.Response.Headers.AcceptRanges = "none";
            return Results.Empty;
        }

        int? audio = int.TryParse(audioRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var audioIndex)
            ? audioIndex
            : null;
        var start = double.TryParse(startRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedStart) &&
                    parsedStart > 0
            ? parsedStart
            : 0d;

        ctx.Response.ContentType = contentType;
        ctx.Response.Headers.AcceptRanges = "none";
        try
        {
            var outcome = await playback.StreamAsync(
                path, mode, container, audio, start, ctx.Response.Body, ctx.RequestAborted);
            if (!outcome.Started)
            {
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers["X-Playback-Reason"] = outcome.Reason ?? "unavailable";
                ctx.Response.StatusCode = outcome.Reason == "not-found"
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status415UnsupportedMediaType;
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端提前断开（拖动 / 关闭页面）：不写任何响应，进程已在 StreamAsync 里被杀掉。
        }
        return Results.Empty;
    }

    /// <summary>
    /// 按需转码分支：
    /// <list type="bullet">
    /// <item>不带 <c>seg</c>：返回 m3u8 播放列表，分片 URL 沿用同一个签名；</item>
    /// <item>带 <c>seg=N</c>：返回第 N 个 mpegts 分片（命中缓存则不再编码）。</item>
    /// </list>
    /// 不可用（挂载关闭 / 非本地盘 / ffmpeg 缺失 / 无法探测时长）一律 415 并带
    /// <c>X-Transcode-Reason</c>，前端据此不展示清晰度入口。
    /// </summary>
    private static async Task<IResult> HlsAsync(
        VideoTranscodeService transcodes,
        string path,
        string? quality,
        string? segment,
        HttpContext ctx)
    {
        var audio = 0;
        if (ctx.Request.Query.TryGetValue("audio", out var selected) &&
            !int.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out audio)) return Results.BadRequest();

        if (quality == "auto" && string.IsNullOrEmpty(segment))
        {
            var status = await transcodes.GetStatusAsync(path, ctx.RequestAborted);
            if (!status.Enabled || audio > 0 && audio >= (status.Probe?.Audio.Count ?? 0))
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            var master = new System.Text.StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
            var args = ctx.Request.Query.ToDictionary(x => x.Key, x => (string?)x.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            args.Remove("seg");
            foreach (var variant in status.Qualities)
            {
                args["q"] = variant.Id;
                master.Append("#EXT-X-STREAM-INF:BANDWIDTH=").Append((variant.VideoBitrateKbps + variant.AudioBitrateKbps) * 1200).Append('\n');
                master.Append(QueryHelpers.AddQueryString(ctx.Request.Path.ToUriComponent(), args)).Append('\n');
            }
            ctx.Response.Headers.CacheControl = "private, max-age=30";
            return Results.Text(master.ToString(), "application/vnd.apple.mpegurl");
        }
        var burn = -1;
        if (ctx.Request.Query.TryGetValue("burn", out var sub) &&
            !int.TryParse(sub, NumberStyles.None, CultureInfo.InvariantCulture, out burn)) return Results.BadRequest();
        var (plan, reason) = await transcodes.PlanAsync(path, quality, ctx.RequestAborted, audio, burn);
        if (plan is null)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Transcode-Reason"] = reason ?? "unavailable";
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (string.IsNullOrEmpty(segment))
        {
            // 分片 URL 必须带上原请求的全部 query（尤其是 sign），再补一个 seg。
            var query = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var pair in ctx.Request.Query)
            {
                if (pair.Key.Equals("seg", StringComparison.OrdinalIgnoreCase)) continue;
                query[pair.Key] = pair.Value.ToString();
            }
            var basePath = ctx.Request.Path.ToUriComponent();
            var playlist = HlsLayout.BuildPlaylist(plan.Duration, index =>
            {
                var copy = new Dictionary<string, string?>(query, StringComparer.Ordinal)
                {
                    ["seg"] = index.ToString(CultureInfo.InvariantCulture),
                };
                return QueryHelpers.AddQueryString(basePath, copy);
            }, plan.SegmentSeconds);
            ctx.Response.Headers.CacheControl = "private, max-age=30";
            return Results.Text(playlist, "application/vnd.apple.mpegurl");
        }

        if (!int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        var result = await transcodes.GetSegmentAsync(plan, index, ctx.RequestAborted, ctx.Request.Query["player"].ToString());
        if (!result.Ok || result.Data is null)
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Transcode-Reason"] = result.Reason ?? "unavailable";
            // busy（并发槽排满）与 timeout（编码卡死被杀）都是「稍后重试可能就好」的临时状态，
            // 用 503 让播放器按退避重试；其余（越界、编码失败）是确定的失败，回 404。
            return Results.StatusCode(result.Reason is "busy" or "timeout"
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status404NotFound);
        }

        ctx.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(result.Data, "video/mp2t");
    }

    /// <summary>
    /// 缩略图分支：命中缓存/生成成功返回图片字节，失败按可枚举原因映射状态码。
    /// </summary>
    /// <remarks>
    /// 状态码口径与 <c>MediaImages</c> 一致：文件不存在与无权访问都回 <b>404</b>，
    /// 不用 403 —— 403 等于确认「这个路径存在」。
    /// </remarks>
    /// <param name="thumbs">缩略图服务。</param>
    /// <param name="path">文件的完整挂载路径。</param>
    /// <param name="w">目标宽度。</param>
    /// <param name="h">目标高度。</param>
    /// <param name="at">视频抽帧位置。</param>
    /// <param name="fmt">编码格式。</param>
    /// <param name="q">编码质量。</param>
    /// <param name="ctx">当前 HTTP 上下文。</param>
    /// <param name="head">是否为 HEAD 探测（不生成、不写体）。</param>
    private static async Task<IResult> ThumbnailAsync(
        ThumbnailService thumbs,
        string path,
        string? w,
        string? h,
        string? at,
        string? fmt,
        string? q,
        HttpContext ctx,
        bool head)
    {
        // 所有 query 都按字符串收、再自行解析：非法值（w=abc）必须被忽略，
        // 而不是让模型绑定把整个请求判成 400 —— 同一个路由还承担普通下载。
        var request = new ThumbnailRequest(path, ToInt(w), ToInt(h), at, fmt, ToInt(q));
        var result = head ? thumbs.Probe(request) : await thumbs.GetAsync(request, ctx.RequestAborted);

        switch (result.Status)
        {
            case ThumbnailStatus.Ok:
                // 只有成功结果可以长缓存：失败如果也带 max-age=604800，浏览器/CDN 会把
                // 一次临时故障（云盘限流、ffmpeg 正在装）钉一周。
                ctx.Response.Headers.CacheControl = "public, max-age=604800";
                ctx.Response.ContentType = result.ContentType;
                if (result.Data is null)
                {
                    // HEAD：只回头信息，绝不生成。
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    return Results.Empty;
                }

                ctx.Response.Headers.ETag = BuildETag(result.Data);
                ctx.Response.Headers["X-Thumb-Cache"] = result.FromCache ? "hit" : "generated";
                ctx.Response.ContentLength = result.Data.Length;
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.Body.WriteAsync(result.Data, ctx.RequestAborted);
                return Results.Empty;

            case ThumbnailStatus.Busy:
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers.RetryAfter = "1";
                ctx.Response.Headers["X-Thumb-Reason"] = result.Reason;
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            case ThumbnailStatus.Unsupported:
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers["X-Thumb-Reason"] = result.Reason;
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

            default:
                ctx.Response.Headers.CacheControl = "no-store";
                if (!string.IsNullOrEmpty(result.Reason))
                    ctx.Response.Headers["X-Thumb-Reason"] = result.Reason;
                return Results.StatusCode(StatusCodes.Status404NotFound);
        }
    }

    /// <summary>把 query 里的整数解析成 <c>int?</c>；空/非法一律视为"未指定"，由设置项兜底。</summary>
    private static int? ToInt(string? raw)
        => int.TryParse(raw, out var value) ? value : null;

    /// <summary>
    /// 由内容算 ETag：同一张图（同尺寸/同格式/同源文件）字节相同，因此 ETag 相同，
    /// 命中缓存与刚生成的结果一致，浏览器可以放心走 304。
    /// </summary>
    private static string BuildETag(byte[] data)
    {
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(data, hash);
        return $"\"t1-{Convert.ToHexStringLower(hash[..8])}\"";
    }

    /// <summary>
    /// 按驱动能力选择下载方式，是 <c>/d/</c> 与 <c>/p/</c>（含 HEAD）的共用决策逻辑：
    /// </summary>
    /// <list type="number">
    /// <item><c>/d/</c>（<paramref name="preferProxy"/> = false）：驱动给出直链则 302 跳转，
    /// 让客户端直连源站（省服务器带宽）。</item>
    /// <item><c>/p/</c>（<paramref name="preferProxy"/> = true）：驱动提供区间读取器则由服务器
    /// 按请求区间转发（阿里云盘等需要保配额/鉴权的场景）。</item>
    /// <item>以上都不适用时回退到挂载文件系统的通用流式传输（本地驱动、普通网络驱动）。</item>
    /// </list>
    /// <para>
    /// 传给驱动的是**相对挂载点**的路径 —— 驱动的 <c>System</c> 以其挂载点为根，
    /// 与 <c>MountService.ToDriverRelativePath</c> 的约定一致。
    /// </para>
    /// <param name="mount">挂载服务。</param>
    /// <param name="fullPath">请求的完整挂载路径。</param>
    /// <param name="ctx">当前 HTTP 上下文。</param>
    /// <param name="preferProxy">true 走代理通道，false 优先直链。</param>
    /// <param name="settings">设置服务（直链参数转发规则）。</param>
    private static async Task<IResult> DownloadAsync(
        MountService mount, string fullPath, HttpContext ctx, bool preferProxy,
        ISettingService settings, RateLimitManager? limits = null)
    {
        if (ctx.Request.Query["type"] == "play" && mount.Root.FileExists(new UPath(fullPath)))
        {
            if (limits != null) await limits.EnsureFreshAsync(ctx.RequestAborted);
            var repairs = ctx.RequestServices.GetRequiredService<Mp4RepairService>();
            if (await repairs.OpenAsync(mount, fullPath, ctx.RequestAborted) is { } repaired)
                return Results.Stream(TrafficLimit.LimitRead(repaired, limits?.ClientDownload),
                    "video/mp4", enableRangeProcessing: true);
        }
        if (mount.FindDriverForPath(fullPath) is IFileSystemLinkProvider linkProvider)
        {
            var relative = mount.ToDriverRelativePath(fullPath);
            FileLink? link;
            try
            {
                link = await linkProvider.GetFileLinkAsync(relative, preferProxy, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 取链接失败（远端报错、token 失效等）不应把请求打死 —— 结构上仍可能通过
                // VFS 层读到内容，因此退化为通用流式传输，由它给出最终错误。
                link = null;
            }

            if (!preferProxy && link?.Url is { Length: > 0 } url)
            {
                // 直链默认不带请求参数；forward_direct_link_params 打开后按黑名单转发
                // （见 DirectLinkParams）。sign 恒不下发，避免把本站签名泄漏给上游。
                var target = await DirectLinkParams.ApplyAsync(
                    url,
                    ctx.Request.Query.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value.ToString())),
                    settings,
                    ctx.RequestAborted);
                return Results.Redirect(target, permanent: false);
            }

            if (preferProxy && link?.RangeReader is { } reader)
            {
                var upath = new UPath(fullPath);
                if (mount.Root.FileExists(upath))
                {
                    var entry = mount.Root.GetFileEntry(upath);
                    return await FileDownloadHelper.StreamViaProxyAsync(
                        reader, entry.Length, entry.Name, new DateTimeOffset(entry.LastWriteTime), ctx, limits);
                }
                // 挂载视图里查不到该文件（例如驱动尚未挂载）时同样回退，由通用路径返回 404。
            }
        }

        return await FileDownloadHelper.StreamFileAsync(mount, fullPath, ctx, limits);
    }

    /// <summary>
    /// 规范化路径：空字符串归一化为根路径 "/"，并补充缺失的前导 "/"。
    /// 供签名校验与实际下载使用统一、可比的路径形式。
    /// </summary>
    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        if (!path.StartsWith('/')) path = "/" + path;
        return path;
    }

    /// <summary>
    /// 是否放行本次请求：仅当签名策略判定「该路径需要签名」时才校验 <c>?sign=</c>，
    /// 否则直接放行。对齐 Go <c>middlewares.Down</c>：
    /// <code>
    /// if needSign(meta, rawPath) { verify(...) }
    /// </code>
    /// 判定必须与生成侧（<c>fs/list</c>、<c>fs/get</c> 的 <c>Obj.Sign</c>）用同一个策略，
    /// 否则会出现「发了签名但不校验」或「校验了却没发签名」。
    /// </summary>
    private static async Task<bool> IsAllowedAsync(ISignService signs, string path, string? sign, HttpContext ctx)
    {
        var signCtx = await signs.GetContextAsync(path, ctx.RequestAborted);
        if (!signCtx.NeedSign) return true;
        return VerifySign(signs, path, sign, ctx);
    }

    /// <summary>
    /// 校验请求路径上的 HMAC 签名（?sign=）。签名为空或校验失败均视为无效，
    /// 并在失败时向响应写入 401 状态码。调用方据此返回 Unauthorized。
    /// </summary>
    private static bool VerifySign(ISignService signs, string path, string? sign, HttpContext ctx)
    {
        if (string.IsNullOrEmpty(sign)) return false;
        if (!signs.Verify(path, sign))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return false;
        }
        return true;
    }
}
