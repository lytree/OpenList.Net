using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Services;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Server.Middleware;

namespace OpenList.Server.Endpoints;

public static class BackupEndpoints
{
    public static void MapBackupApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/backup").WithTags("Admin").RequireAuthorization("admin");

        group.MapPost("/export", async (
            FullBackupService backup,
            BackupExportRequest? request,
            CancellationToken ct) =>
        {
            // 先完整落到临时文件：导出失败时错误中间件仍能返回统一 JSON，
            // 不会在已经写出部分 ZIP 后才报告 200。
            var path = Path.Combine(Path.GetTempPath(), $"openlist-export-{Guid.NewGuid():N}.zip");
            var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            try
            {
                await backup.ExportAsync(output, request?.Password, ct);
                output.Position = 0;
                var now = DateTimeOffset.UtcNow;
                var name = $"openlist-full-{now:yyyyMMdd-HHmmss}.zip";
                // 成功时流由 FileStreamResult 在响应完成后释放（DeleteOnClose 同时清理临时文件）。
                return Results.File(output, "application/zip", name);
            }
            catch
            {
                await output.DisposeAsync();
                throw;
            }
        });

        group.MapPost("/preview", async (
            HttpRequest request,
            FullBackupService backup,
            CancellationToken ct) =>
        {
            await using var stream = await SaveUploadAsync(request, ct);
            var password = request.Form["password"].FirstOrDefault();
            var preview = await backup.PreviewAsync(stream, password, ct);
            return Results.Ok(Resp<BackupPreview>.Ok(preview));
        }).WithMetadata(new RequestSizeLimitAttribute(FullBackupFormat.MaxArchiveBytes))
          .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = FullBackupFormat.MaxArchiveBytes });

        group.MapPost("/restore", async (
            HttpRequest request,
            FullBackupService backup,
            DatabaseConfig database,
            UserTokenCutoffRegistry cutoffs,
            GlobalTokenEpoch tokenEpoch,
            ISettingService settings,
            IOptionsMonitor<JwtBearerOptions> bearerOptions,
            IAuthService auth,
            ITaskService tasks,
            IGuestAccessService guests,
            RateLimitManager rateLimits,
            MountService mounts,
            OpenListDbContext db,
            ILogger<Program> logger,
            CancellationToken ct) =>
        {
            await using var stream = await SaveUploadAsync(request, ct);
            var password = request.Form["password"].FirstOrDefault();
            var backupDir = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(database.DBFile)) ?? AppContext.BaseDirectory,
                "backups");
            var result = await backup.RestoreAsync(stream, password, backupDir, ct);

            // 数据库已经提交。后续缓存/挂载/令牌刷新失败不能把结果伪装成“回滚失败”，
            // 但必须作为警告返回并记录，尤其是旧 token 未失效这一安全问题。
            try
            {
                guests.InvalidateCache();
                rateLimits.Invalidate();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to invalidate caches after backup restore");
                result.Warnings.Add("Database restored, but cached settings could not be refreshed. Restart the server if access or rate-limit settings look stale.");
            }

            foreach (var path in mounts.Mounted.Keys.ToList())
            {
                try { await mounts.UnloadAsync(path, CancellationToken.None); }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to unload mount {MountPath} after backup restore", path);
                    result.Warnings.Add($"Database restored, but mount {path} could not be unloaded safely.");
                }
            }

            try
            {
                using var scope = request.HttpContext.RequestServices.CreateScope();
                var storage = scope.ServiceProvider.GetRequiredService<IStorageService>();
                await storage.LoadAllAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to reload storages after backup restore");
                result.Warnings.Add("Database restored, but storage remounting failed. Review the mounts page and reload manually.");
            }

            // 全局失效边界与密钥轮换分开处理：epoch 文件写失败时内存边界仍已推进，
            // 但重启后可能复活旧 token，必须单独告警。
            try
            {
                tokenEpoch.InvalidateAll(DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to persist global token epoch after backup restore");
                result.Warnings.Add("Database restored, but the global token revocation marker could not be persisted. Restarting the server may revive previously issued tokens; rotate the JWT secret before exposing it to untrusted clients.");
            }

            try
            {
                // 全局轮换签名密钥比逐个用户 cutoff 更彻底：被备份删除的旧用户、
                // 以及服务重启后的旧 token 也无法继续通过已认证策略。
                await settings.ResetTokenAsync(CancellationToken.None);
                var jwt = auth as JwtService ?? throw new InvalidOperationException("JWT service is unavailable.");
                bearerOptions.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters = jwt.BuildValidationParameters();
                var userIds = await db.Users.AsNoTracking().Select(u => u.Id).ToListAsync(CancellationToken.None);
                foreach (var userId in userIds.Where(id => id > 0))
                    cutoffs.InvalidateUser(userId, DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to rotate JWT secret after backup restore");
                result.Warnings.Add("Database restored, but existing sign-in tokens could not be invalidated. Restart the server and rotate the JWT secret before exposing it to untrusted clients.");
            }

            logger.LogInformation("Full backup restore completed: {Rows} rows; {Warnings} warnings",
                result.RestoredRows, result.Warnings.Count);
            return Results.Ok(Resp<BackupRestoreResult>.Ok(result));
        }).WithMetadata(new RequestSizeLimitAttribute(FullBackupFormat.MaxArchiveBytes))
          .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = FullBackupFormat.MaxArchiveBytes });
    }

    private static async Task<FileStream> SaveUploadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            throw new BackupException("Multipart form with a backup file is required.");
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0) throw new BackupException("No backup file was uploaded.");
        if (file.Length > FullBackupFormat.MaxArchiveBytes)
            throw new BackupException("Backup archive exceeds the 4 GiB upload limit.");

        var path = Path.Combine(Path.GetTempPath(), $"openlist-upload-{Guid.NewGuid():N}.zip");
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        try
        {
            await using (var input = file.OpenReadStream())
                await input.CopyToAsync(output, 64 * 1024, ct);
            output.Position = 0;
            return output;
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }
}
