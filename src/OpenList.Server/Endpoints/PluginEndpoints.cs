using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Server.Endpoints;

/// <summary>
/// 插件管理端点（<c>/api/admin/plugins</c>，仅管理员）：
/// 查看运行版本 / 待生效版本 / 兼容性与脱敏错误、上传预检与确认安装、
/// 启用 / 停用 / 回退 / 卸载（先返回影响再凭预览确认）、按实例读写脱敏配置。
/// </summary>
public static class PluginEndpoints
{
    public sealed class PluginOverview
    {
        public IReadOnlyList<PluginDescriptor> Plugins { get; init; } = [];
        public IReadOnlyList<PluginDiagnostic> Diagnostics { get; init; } = [];
        public string TrustNotice { get; init; } = PluginInstaller.TrustNotice;
        public string DataDirectoryMasked { get; init; } = string.Empty;
        public bool SkipExternal { get; init; }
    }

    public sealed class InstallConfirmRequest
    {
        public string PreviewId { get; set; } = string.Empty;
        public string? RequestId { get; set; }
    }

    public sealed class PluginActionRequest
    {
        public string Action { get; set; } = string.Empty;
        public string? Version { get; set; }
        public string? PreviewId { get; set; }
        public string? RequestId { get; set; }
    }

    public sealed class PluginSettingsSaveRequest
    {
        public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public long ExpectedRevision { get; set; }
        public string? Language { get; set; }
    }

    public static IEndpointRouteBuilder MapPluginApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/plugins").WithTags("Plugins").RequireAuthorization("admin");

        g.MapGet("", (PluginHost host) =>
        {
            var options = host.Options;
            IReadOnlyList<PluginDescriptor> plugins;
            try { plugins = host.Describe(); }
            catch (PluginHostException ex) { return Fail<PluginOverview>(ex); }
            var overview = new PluginOverview
            {
                Plugins = plugins,
                Diagnostics = host.Diagnostics,
                DataDirectoryMasked = Path.GetFileName(options.DataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                SkipExternal = options.SkipExternal,
            };
            return Results.Ok(Resp<PluginOverview>.Ok(overview));
        });

        // 上传插件包并预检：不展开、不执行入口代码。
        g.MapPost("/install/preview", async (HttpContext ctx, PluginInstaller installer, CancellationToken ct) =>
        {
            try
            {
                Stream stream;
                long? length = null;
                if (ctx.Request.HasFormContentType)
                {
                    var form = await ctx.Request.ReadFormAsync(ct);
                    var file = form.Files.GetFile("package") ?? form.Files.FirstOrDefault();
                    if (file is null)
                        return Results.Ok(Resp<object>.Fail("缺少上传的插件包文件（表单字段 package）。", RespCodes.BadRequest));
                    stream = file.OpenReadStream();
                    length = file.Length;
                }
                else
                {
                    stream = ctx.Request.Body;
                    length = ctx.Request.ContentLength;
                }

                await using (stream)
                {
                    var preview = await installer.CreateInstallPreviewAsync(stream, length, ct, RequireActor(ctx));
                    return Results.Ok(Resp<PluginInstallPreview>.Ok(preview));
                }
            }
            catch (PluginHostException ex)
            {
                return Fail<PluginInstallPreview>(ex);
            }
        });

        g.MapPost("/install/confirm", async (InstallConfirmRequest req, HttpContext ctx, PluginInstaller installer, CancellationToken ct) =>
        {
            try
            {
                var result = await installer.ConfirmInstallAsync(req.PreviewId, req.RequestId, ct, RequireActor(ctx));
                return Results.Ok(Resp<PluginInstallConfirmation>.Ok(result));
            }
            catch (PluginHostException ex)
            {
                return Fail<PluginInstallConfirmation>(ex);
            }
        });

        // 操作类型：enable / disable / rollback / uninstall。
        // 不带 previewId 时只返回影响预览；带 previewId 时确认提交（凭预览确认）。
        g.MapPost("/{id}/actions", (string id, PluginActionRequest req, HttpContext ctx, PluginInstaller installer) =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(req.PreviewId))
                {
                    var confirmed = installer.ConfirmAction(req.PreviewId, req.RequestId, id, req.Action, RequireActor(ctx));
                    return Results.Ok(Resp<object>.Ok(confirmed));
                }
                var preview = installer.PreviewAction(id, req.Action, req.Version, RequireActor(ctx));
                return Results.Ok(Resp<object>.Ok(preview));
            }
            catch (PluginHostException ex)
            {
                return Fail<object>(ex);
            }
        });

        g.MapGet("/{id}/instances/{instanceId}/settings", async (
            string id, string instanceId, HttpContext ctx, PluginHost host, PluginSettingsStore store, CancellationToken ct) =>
        {
            try
            {
                var descriptor = host.Find(id);
                if (descriptor is null)
                    return Results.Ok(Resp<object>.Fail($"插件 {id} 不存在。", RespCodes.NotFound));
                var language = ResolveLanguage(ctx, null);
                var manifest = ToManifest(descriptor);
                var form = await store.GetFormAsync(descriptor.Id, instanceId, manifest, language, ct);
                return Results.Ok(Resp<PluginSettingsForm>.Ok(form));
            }
            catch (PluginHostException ex)
            {
                return Fail<PluginSettingsForm>(ex);
            }
        });

        g.MapPost("/{id}/instances/{instanceId}/settings", async (
            string id, string instanceId, PluginSettingsSaveRequest req, HttpContext ctx,
            PluginHost host, PluginSettingsStore store, CancellationToken ct) =>
        {
            try
            {
                var descriptor = host.Find(id);
                if (descriptor is null)
                    return Results.Ok(Resp<object>.Fail($"插件 {id} 不存在。", RespCodes.NotFound));
                var language = ResolveLanguage(ctx, req.Language);
                var manifest = ToManifest(descriptor);
                var result = await store.SaveAsync(descriptor.Id, instanceId, manifest, req.Values ?? [],
                    req.ExpectedRevision, language, ct);
                return Results.Ok(Resp<PluginSettingsSaveResult>.Ok(result));
            }
            catch (PluginHostException ex)
            {
                return Fail<PluginSettingsSaveResult>(ex);
            }
        });

        return app;
    }

    private static string RequireActor(HttpContext ctx)
    {
        var id = ctx.User.UserId();
        var session = ctx.User.FindFirst("jti")?.Value;
        if (id is not > 0 || !Guid.TryParseExact(session, "N", out _))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "会话无效，请重新登录后操作。");
        return $"{id}:{session}";
    }

    private static PluginManifest ToManifest(PluginDescriptor descriptor)
        => new()
        {
            Id = descriptor.Id,
            Version = descriptor.ActiveVersion ?? descriptor.DesiredVersion ?? descriptor.Version ?? string.Empty,
            SdkRange = descriptor.SdkRange ?? string.Empty,
            TargetFramework = descriptor.TargetFramework ?? string.Empty,
            Settings = descriptor.Settings.ToList(),
        };

    private static string? ResolveLanguage(HttpContext ctx, string? explicitLanguage)
    {
        if (!string.IsNullOrWhiteSpace(explicitLanguage)) return explicitLanguage.Trim();
        var header = ctx.Request.Headers.AcceptLanguage.ToString();
        if (string.IsNullOrWhiteSpace(header)) return "zh-CN";
        var first = header.Split(',')[0].Split(';')[0].Trim();
        return first.Length > 0 ? first : "zh-CN";
    }

    private static IResult Fail<T>(PluginHostException ex)
    {
        var code = ex.Code switch
        {
            PluginHostErrorCode.InvalidRequest => RespCodes.BadRequest,
            PluginHostErrorCode.NotFound => RespCodes.NotFound,
            PluginHostErrorCode.Conflict => RespCodes.Conflict,
            PluginHostErrorCode.Incompatible => RespCodes.Conflict,
            PluginHostErrorCode.Unavailable => RespCodes.InternalError,
            _ => RespCodes.InternalError,
        };
        return Results.Ok(Resp<T>.Fail(ex.Message, code));
    }
}
