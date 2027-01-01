using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>安装预检结果：列出能力、版本、影响的挂载与媒体库、冲突与信任提示。</summary>
public sealed class PluginInstallPreview
{
    public string PreviewId { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
    public string PackageSha256 { get; init; } = string.Empty;
    public long PackageBytes { get; init; }
    public string PluginId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string SdkRange { get; init; } = string.Empty;
    public string TargetFramework { get; init; } = string.Empty;
    public bool Official { get; init; }
    public bool IsUpgrade { get; init; }
    public string? UpgradeFromVersion { get; init; }
    public bool Valid => Issues.All(i => !i.IsError);
    public bool RequiresRestart { get; init; } = true;
    public string TrustNotice { get; init; } = PluginInstaller.TrustNotice;
    public IReadOnlyList<PluginIssue> Issues { get; init; } = [];
    public IReadOnlyList<PluginCapabilityDescriptor> Capabilities { get; init; } = [];
    public IReadOnlyList<PluginSettingField> Settings { get; init; } = [];
    public IReadOnlyList<string> LegacyAliases { get; init; } = [];
    public IReadOnlyList<string> AffectedMounts { get; init; } = [];
    public IReadOnlyList<string> AffectedLibraries { get; init; } = [];
}

/// <summary>安装确认结果。</summary>
public sealed class PluginInstallConfirmation
{
    public string RequestId { get; init; } = string.Empty;
    public string PluginId { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string? PendingVersion { get; init; }
    public string? PreviousVersion { get; init; }
    public bool RequiresRestart { get; init; } = true;
    public string Message { get; init; } = "插件已安装并暂存，重启服务后生效。";
}

/// <summary>插件启停 / 回退 / 卸载操作的影响预览。</summary>
public sealed class PluginActionPreview
{
    public string PreviewId { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
    public string PluginId { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string? FromVersion { get; init; }
    public string? ToVersion { get; init; }
    public bool RequiresRestart { get; init; } = true;
    public IReadOnlyList<string> Affects { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>操作确认结果。</summary>
public sealed class PluginActionConfirmation
{
    public string RequestId { get; init; } = string.Empty;
    public string PluginId { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public string? TargetVersion { get; init; }
    public bool RequiresRestart { get; init; } = true;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 插件包安装与生命周期操作：预检 → 确认安装（暂存，重启生效）→ 启用 / 停用 / 回退 / 卸载。
/// 所有变更写入持久状态文档；相同 requestId 与相同操作内容返回第一次结果。
/// </summary>
public sealed class PluginInstaller
{
    public const string TrustNotice =
        "插件将在服务进程内运行，拥有与服务相同的系统权限，只适用于可信来源的代码；进程内加载不能隔离恶意代码或进程崩溃。";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record InstallPreviewRecord(PluginInstallPreview Preview, string Actor, string StateStamp);
    private sealed record ActionPreviewRecord(PluginActionPreview Preview, DateTimeOffset ExpiresAt, string Actor, string StateStamp);

    // Serialize all lifecycle confirmations and the snapshot portions of
    // previews; another request may not consume or change a reviewed plan.
    private readonly SemaphoreSlim _mutationGate = new(1, 1);

    private readonly PluginHost _host;
    private readonly PluginHostOptions _options;
    private readonly PluginStateStore _stateStore;
    private readonly PluginReceiptStore _receipts;
    private readonly ConcurrentDictionary<string, ActionPreviewRecord> _actionPreviews = new(StringComparer.Ordinal);

    public PluginInstaller(PluginHost host, PluginStateStore stateStore, PluginReceiptStore receipts)
    {
        _host = host;
        _options = host.Options;
        if (_options.RequirePrototypeRootFence || _options.PrototypeRootFence is not null)
            throw new PluginHostException(PluginHostErrorCode.Unavailable,
                "Prototype root lease does not authorize package installation or lifecycle changes.");
        _stateStore = stateStore;
        _receipts = receipts;
    }

    private string PreviewsDirectory => Path.Combine(_options.DataDirectory, "previews");

    /// <summary>
    /// 接收上传的插件包并返回预检结果。包体在预检通过前不会展开到插件目录；
    /// 预检结果与上传的包摘要绑定，确认时校验同一份内容。
    /// </summary>
    public async Task<PluginInstallPreview> CreateInstallPreviewAsync(
        Stream packageStream, long? declaredLength, CancellationToken ct = default, string actor = "internal")
    {
        Directory.CreateDirectory(PreviewsDirectory);

        var previewId = Guid.NewGuid().ToString("N");
        var tempZip = Path.Combine(PreviewsDirectory, previewId + ".uploading");
        long total = 0;
        try
        {
            await using (var output = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await packageStream.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > _options.MaxPackageBytes)
                        throw new PluginHostException(PluginHostErrorCode.InvalidRequest,
                            $"插件包超过大小上限 {_options.MaxPackageBytes} 字节。");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            _ = declaredLength;

            var inspection = await PluginPackageInspector.InspectAsync(tempZip, _options, ct);
            await _mutationGate.WaitAsync(ct);
            try
            {
                CleanupExpiredPreviews();
                var preview = BuildPreview(previewId, inspection, DateTimeOffset.UtcNow + _options.PreviewLifetime);
                var zipPath = Path.Combine(PreviewsDirectory, previewId + ".zip");
                File.Move(tempZip, zipPath, overwrite: false);
                var record = new InstallPreviewRecord(preview, actor, StateStamp(preview.PluginId));
                try
                {
                    await File.WriteAllTextAsync(Path.Combine(PreviewsDirectory, previewId + ".json"),
                        JsonSerializer.Serialize(record, Json), ct);
                }
                catch { TryDelete(zipPath); throw; }
                return preview;
            }
            finally { _mutationGate.Release(); }
        }
        finally
        {
            if (File.Exists(tempZip)) TryDelete(tempZip);
        }
    }

    /// <summary>确认安装：使用与预检相同的包展开到独立版本目录并登记待生效版本。</summary>
    public async Task<PluginInstallConfirmation> ConfirmInstallAsync(
        string previewId, string? requestId, CancellationToken ct = default, string actor = "internal")
    {
        await _mutationGate.WaitAsync(ct);
        try { return await ConfirmInstallCoreAsync(previewId, requestId, actor, ct); }
        finally { _mutationGate.Release(); }
    }

    private async Task<PluginInstallConfirmation> ConfirmInstallCoreAsync(
        string previewId, string? requestId, string actor, CancellationToken ct)
    {
        if (!Guid.TryParseExact(previewId, "N", out _))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "安装预检不存在或已使用，请重新上传插件包。");
        ValidateRequestId(requestId);
        var fingerprint = "install:" + previewId + ":" + actor;
        _stateStore.RecoverPendingLifecycle();
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            var replay = _receipts.TryReplay(requestId, fingerprint);
            if (replay is not null) return JsonSerializer.Deserialize<PluginInstallConfirmation>(replay, Json)!;
        }

        var metaPath = Path.Combine(PreviewsDirectory, previewId + ".json");
        var zipPath = Path.Combine(PreviewsDirectory, previewId + ".zip");
        if (!File.Exists(metaPath) || !File.Exists(zipPath))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "安装预检不存在或已使用，请重新上传插件包。");
        InstallPreviewRecord? record;
        try { record = JsonSerializer.Deserialize<InstallPreviewRecord>(await File.ReadAllTextAsync(metaPath, ct), Json); }
        catch (JsonException) { record = null; }
        if (record?.Preview is not { } preview || preview.PreviewId != previewId ||
            !string.Equals(record.Actor, actor, StringComparison.Ordinal))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "安装预检不存在或不属于当前会话。");
        if (!preview.Valid)
            throw new PluginHostException(PluginHostErrorCode.Conflict, "未通过预检的包不能确认安装。");
        if (!string.Equals(record.StateStamp, StateStamp(preview.PluginId), StringComparison.Ordinal))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件状态已改变，请重新预检。");
        if (preview.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new PluginHostException(PluginHostErrorCode.Conflict, "安装预检已过期，请重新上传插件包。");

        var inspection = await PluginPackageInspector.InspectAsync(zipPath, _options, ct);
        if (!string.Equals(inspection.Sha256, preview.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件包内容与预检时不一致，请重新上传。");

        // 重新核对：预检之后其他安装可能已占用同一提供方 / 版本。
        var fresh = BuildPreview(previewId, inspection, preview.ExpiresAt);
        if (!fresh.Valid)
        {
            var messages = string.Join("；", fresh.Issues.Where(i => i.IsError).Select(i => i.Message));
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件包当前无法安装：" + messages);
        }

        var manifest = inspection.Manifest!;
        if (!string.Equals(manifest.Id, preview.PluginId, StringComparison.Ordinal) ||
            !string.Equals(manifest.Version, preview.Version, StringComparison.Ordinal))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件身份与预检不一致。");
        var packagesDir = Path.Combine(_options.DataDirectory, "packages", manifest.Id);
        var finalDir = Path.Combine(packagesDir, manifest.Version);
        var packageRoot = Path.GetDirectoryName(packagesDir)!;
        if (HasReparsePoint(packageRoot) || HasReparsePoint(packagesDir))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件安装目录不允许链接。");
        Directory.CreateDirectory(packagesDir);
        if (Directory.Exists(finalDir))
            throw new PluginHostException(PluginHostErrorCode.Conflict, $"版本 {manifest.Version} 已安装。");

        var staging = Path.Combine(packagesDir, ".staging-" + Guid.NewGuid().ToString("N"));
        var prepared = false;
        PluginInstallConfirmation result;
        try
        {
            await PluginPackageInspector.ExtractAsync(zipPath, staging, _options, ct);
            if (!string.Equals(await PluginPackageInspector.ComputeSha256Async(zipPath, ct),
                preview.PackageSha256, StringComparison.OrdinalIgnoreCase))
                throw new PluginHostException(PluginHostErrorCode.Conflict, "Reviewed package bytes changed.");
            var current = _stateStore.Load();
            if(current.PendingRemovals.Contains(manifest.Id))
                throw new PluginHostException(PluginHostErrorCode.Conflict,"Complete pending uninstall cleanup before installing.");
            current.Plugins.TryGetValue(manifest.Id,out var prior);
            var priorDesired = prior?.DesiredVersion ?? prior?.ActiveVersion;
            var previous = priorDesired is not null && !string.Equals(priorDesired, manifest.Version, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(Path.Combine(packagesDir, priorDesired))
                ? priorDesired : prior?.PreviousVersion;
            var next = new PluginStateEntry
            {
                Enabled = true, DesiredVersion = manifest.Version, PendingVersion = manifest.Version,
                ActiveVersion = prior?.ActiveVersion,
                PreviousVersion = previous is not null && !string.Equals(previous,manifest.Version,StringComparison.OrdinalIgnoreCase)
                    ? previous : prior?.PreviousVersion
            };
            result = new PluginInstallConfirmation
            {
                RequestId = requestId ?? string.Empty, PluginId = manifest.Id, Version = manifest.Version,
                PendingVersion = manifest.Version, PreviousVersion = previous, RequiresRestart = true,
            };
            var intent=new PluginPendingInstall(manifest.Id,manifest.Version,Path.GetFileName(staging),
                PluginStateStore.HashPackageTree(staging,_options),prior,next,MakeReceipt(requestId,"install.confirm",fingerprint,result));
            _stateStore.BeginPendingInstall(intent);
            prepared=true;
            _stateStore.RecoverPendingLifecycle();
        }
        catch
        {
            // Once an intent exists, never erase its evidence.
            if(!prepared) TryDeleteDirectory(staging);
            throw;
        }
        TryDelete(metaPath);
        TryDelete(zipPath);
        return result;
    }

    /// <summary>启停 / 回退 / 卸载的第一步：校验并返回影响预览。</summary>
    public PluginActionPreview PreviewAction(string pluginId, string action, string? version = null, string actor = "internal")
    {
        _mutationGate.Wait();
        try { return PreviewActionCore(pluginId, action, version, actor); }
        finally { _mutationGate.Release(); }
    }

    private PluginActionPreview PreviewActionCore(string pluginId, string action, string? version, string actor)
    {
        action = (action ?? string.Empty).Trim().ToLowerInvariant();
        var descriptor = _host.Find(pluginId)
                         ?? throw new PluginHostException(PluginHostErrorCode.NotFound, $"插件 {pluginId} 不存在。");
        var state = _stateStore.Load();
        state.Plugins.TryGetValue(descriptor.Id, out var entry);
        var normalized = NormalizeAction(action);

        string? fromVersion = descriptor.DesiredVersion ?? descriptor.ActiveVersion ?? descriptor.Version;
        string? toVersion = null;
        var affects = new List<string>();
        var warnings = new List<string>();

        switch (normalized)
        {
            case "enable":
                if (descriptor.Enabled)
                    throw new PluginHostException(PluginHostErrorCode.Conflict, "插件已处于启用状态。");
                if (version is not null && !descriptor.InstalledVersions.Contains(version, StringComparer.OrdinalIgnoreCase))
                    throw new PluginHostException(PluginHostErrorCode.NotFound, $"版本 {version} 未安装。");
                toVersion = version ?? descriptor.DesiredVersion ?? descriptor.Version;
                RequireCompatibleVersion(descriptor, toVersion);
                affects.Add($"启用后加载插件版本 {toVersion}。");
                break;

            case "disable":
                if (!descriptor.Enabled)
                    throw new PluginHostException(PluginHostErrorCode.Conflict, "插件已处于停用状态。");
                affects.Add("确认后立即阻止新宿主调用，保留原设置、作品数据和资源关联。");
                if (descriptor.Source == "builtin")
                    affects.Add("只停用官方 SDK 桥接；现有旧业务路径尚未切换，不影响原挂载配置。");
                affects.Add("已接收的调用和已打开的流可自然结束；不强行卸载程序集。重新启用需重启服务。");
                break;

            case "rollback":
                {
                    var target = version ?? entry?.PreviousVersion;
                    if (string.IsNullOrWhiteSpace(target) ||
                        !descriptor.InstalledVersions.Contains(target, StringComparer.OrdinalIgnoreCase))
                        throw new PluginHostException(PluginHostErrorCode.Conflict, "没有可回退的已安装版本。");
                    var current = descriptor.DesiredVersion ?? descriptor.ActiveVersion ?? descriptor.Version;
                    if (string.Equals(target, current, StringComparison.OrdinalIgnoreCase))
                        throw new PluginHostException(PluginHostErrorCode.Conflict, "目标版本已是当前版本。");
                    // 回退前核对目标版本兼容性。
                    RequireCompatibleVersion(descriptor, target);
                    toVersion = target;
                    affects.Add($"将版本从 {current} 回退到 {target}，重启后生效。");
                    affects.Add("回退保留元数据、配置与关联；旧版本可能无法读取新版本写入的数据格式。");
                    break;
                }

            case "uninstall":
                if (descriptor.ActiveVersion != null)
                    throw new PluginHostException(PluginHostErrorCode.Conflict, "请先停用并重启服务，避免卸载仍可能被已接收调用使用的程序集。");
                if (descriptor.Source is "preinstalled" or "builtin")
                    throw new PluginHostException(PluginHostErrorCode.Conflict, "预装插件不能卸载，只能停用。");
                if (entry is null)
                    throw new PluginHostException(PluginHostErrorCode.NotFound, $"插件 {descriptor.Id} 没有安装记录。");
                affects.Add("卸载将移除插件包文件并停止加载，默认保留配置与业务数据。");
                affects.Add("正在使用该插件的挂载与任务在重启后标记来源不可用。");
                break;
        }

        var previewId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow + _options.ActionPreviewLifetime;
        var preview = new PluginActionPreview
        {
            PreviewId = previewId,
            ExpiresAt = expiresAt,
            PluginId = descriptor.Id,
            Action = normalized,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            RequiresRestart = true,
            Affects = affects,
            Warnings = warnings,
        };
        _actionPreviews[previewId] = new ActionPreviewRecord(preview, expiresAt, actor, StateStamp(descriptor.Id));
        PruneActionPreviews();
        return preview;
    }

    /// <summary>启停 / 回退 / 卸载的第二步：凭影响预览确认提交。</summary>
    public PluginActionConfirmation ConfirmAction(string previewId, string? requestId, string? expectedPluginId = null,
        string? expectedAction = null, string actor = "internal")
    {
        _mutationGate.Wait();
        try { return ConfirmActionCore(previewId, requestId, expectedPluginId, expectedAction, actor); }
        finally { _mutationGate.Release(); }
    }

    private PluginActionConfirmation ConfirmActionCore(string previewId, string? requestId, string? expectedPluginId,
        string? expectedAction, string actor)
    {
        if (!Guid.TryParseExact(previewId, "N", out _))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "操作预览不存在或已过期，请重新发起。");
        ValidateRequestId(requestId);

        // 回执重放：同 requestId + 同预览（由此确定同操作内容）。
        _actionPreviews.TryGetValue(previewId, out var record);
        var existing = record?.Preview;
        if (record is not null && !string.Equals(record.Actor, actor, StringComparison.Ordinal))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "操作预览不属于当前会话。");
        if (existing is not null)
            RequireActionMatches(existing.PluginId, existing.Action, expectedPluginId, expectedAction);
        // 预览 ID 与操作内容一一绑定（存于同一条预览记录），因此指纹只需预览 ID：
        // 预览消费后仍可按同一 requestId 重放，而同一 requestId 配不同预览视为不同内容。
        var fingerprint = "action:" + previewId + ":" + actor;
        _stateStore.RecoverPendingLifecycle();
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            var replay = _receipts.TryReplay(requestId, fingerprint);
            if (replay is not null)
            {
                var replayed = JsonSerializer.Deserialize<PluginActionConfirmation>(replay, Json)!;
                RequireActionMatches(replayed.PluginId, replayed.Action, expectedPluginId, expectedAction);
                return replayed;
            }

            // 没有预览也没有回执：若 requestId 曾用于别的预览，TryReplay 可能因指纹不同而冲突；
            // 这里直接按缺失处理。
        }

        if (existing is null || record is null || existing.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new PluginHostException(PluginHostErrorCode.NotFound, "操作预览不存在或已过期，请重新发起。");
        if (!string.Equals(record.StateStamp, StateStamp(existing.PluginId), StringComparison.Ordinal))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "插件状态已改变，请重新预览操作。");
        if (!_actionPreviews.TryRemove(previewId, out var removed))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "操作预览已使用，请重新发起。");
        var preview = removed.Preview;

        var descriptor = _host.Find(preview.PluginId)
                         ?? throw new PluginHostException(PluginHostErrorCode.NotFound, $"插件 {preview.PluginId} 不存在。");
        var message = preview.Action switch
        {
            "enable" => "插件已启用，重启服务后生效。",
            "disable" => "已停用新宿主调用；已接收的调用和已打开的流可完成，设置与业务记录保留；重新启用须重启。",
            "rollback" => $"已安排回退到版本 {preview.ToVersion}，重启服务后生效。",
            "uninstall" => "插件已卸载，配置已保留；重启服务后不再加载。",
            _ => throw new PluginHostException(PluginHostErrorCode.InvalidRequest,"Unsupported lifecycle action.")
        };
        var result = new PluginActionConfirmation
        {
            RequestId = requestId ?? string.Empty, PluginId = descriptor.Id, Action = preview.Action,
            TargetVersion = preview.ToVersion, RequiresRestart = true, Message = message,
        };
        void Commit(Action<PluginStateDocument> action) => _stateStore.Mutate(state=>
        {
            action(state);
            PluginStateStore.AddReceipt(state,MakeReceipt(requestId,"plugin."+preview.Action,fingerprint,result));
        });
        switch (preview.Action)
        {
            case "enable":
                Commit(state =>
                {
                    if (!state.Plugins.TryGetValue(descriptor.Id, out var entry))
                    {
                        entry = new PluginStateEntry { DesiredVersion = descriptor.DesiredVersion ?? descriptor.Version };
                        state.Plugins[descriptor.Id] = entry;
                    }
                    entry.Enabled = true;
                    entry.DesiredVersion = preview.ToVersion;
                    entry.PendingVersion = preview.ToVersion;
                });
                break;

            case "disable":
                Commit(state =>
                {
                    if (!state.Plugins.TryGetValue(descriptor.Id, out var entry))
                    {
                        entry = new PluginStateEntry
                        {
                            DesiredVersion = descriptor.DesiredVersion ?? descriptor.ActiveVersion ?? descriptor.Version,
                            ActiveVersion = descriptor.ActiveVersion,
                        };
                        state.Plugins[descriptor.Id] = entry;
                    }
                    entry.Enabled = false;
                    entry.PendingVersion = null;
                });
                _host.QuiesceDispatch(descriptor.Id);
                break;

            case "rollback":
                Commit(state =>
                {
                    if (!state.Plugins.TryGetValue(descriptor.Id, out var entry))
                    {
                        entry = new PluginStateEntry
                        {
                            DesiredVersion = descriptor.ActiveVersion ?? descriptor.Version,
                            ActiveVersion = descriptor.ActiveVersion,
                        };
                        state.Plugins[descriptor.Id] = entry;
                    }
                    var current = entry.DesiredVersion ?? entry.ActiveVersion;
                    entry.Enabled = true;
                    entry.DesiredVersion = preview.ToVersion;
                    entry.PendingVersion = preview.ToVersion;
                    if (current is not null && !string.Equals(current, preview.ToVersion, StringComparison.OrdinalIgnoreCase))
                        entry.PreviousVersion = current;
                });
                break;

            case "uninstall":
                if (descriptor.ActiveVersion != null)
                    throw new PluginHostException(PluginHostErrorCode.Conflict, "请先停用并重启服务，避免卸载仍可能被已接收调用使用的程序集。");
                Commit(state => { state.Plugins.Remove(descriptor.Id); state.PendingRemovals.Add(descriptor.Id); });
                _host.QuiesceDispatch(descriptor.Id);
                _stateStore.RecoverPendingLifecycle();
                break;

            default:
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"不支持的操作 {preview.Action}。");
        }

        return result;
    }

    private static PluginReceiptRecord? MakeReceipt<T>(string? requestId,string action,string fingerprint,T result) =>
        string.IsNullOrWhiteSpace(requestId)?null:new PluginReceiptRecord
        { RequestId=requestId, Action=action, Fingerprint=fingerprint, ResultJson=JsonSerializer.Serialize(result,Json) };

    private void RequireCompatibleVersion(PluginDescriptor descriptor, string? version)
    {
        var manifest = _host.EnumerateKnownManifests().FirstOrDefault(m =>
            string.Equals(m.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.Version, version, StringComparison.Ordinal));
        if (manifest is null)
            throw new PluginHostException(PluginHostErrorCode.NotFound, "目标版本缺少有效包清单。");
        var issues = PluginManifestValidator.ValidateCompatibility(manifest, _options, descriptor.Source is "preinstalled" or "builtin");
        if (issues.Any(i => i.IsError))
            throw new PluginHostException(PluginHostErrorCode.Incompatible,
                "目标版本与当前宿主不兼容：" + string.Join("；", issues.Select(i => i.Message)));
    }

    private static void ValidateRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128 ||
            requestId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "缺少或无法识别 requestId。");
    }

    private static void RequireActionMatches(string pluginId, string action, string? expectedPluginId, string? expectedAction)
    {
        if (expectedPluginId is not null && !string.Equals(pluginId, expectedPluginId, StringComparison.OrdinalIgnoreCase))
            throw new PluginHostException(PluginHostErrorCode.NotFound, "操作预览或回执不属于该插件。");
        if (expectedAction is not null && !string.Equals(action, expectedAction.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new PluginHostException(PluginHostErrorCode.Conflict, "确认的操作类型与预览不符。");
    }

    private string StateStamp(string pluginId)
    {
        if (!PluginManifestValidator.IsValidPluginId(pluginId)) return string.Empty;
        var state = _stateStore.Load();
        state.Plugins.TryGetValue(pluginId, out var entry);
        var current = _host.Find(pluginId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            State = entry,
            Source = current?.Source,
            ActiveVersion = current?.ActiveVersion,
            Enabled = current?.Enabled,
            Versions = current?.InstalledVersions.OrderBy(v => v, StringComparer.Ordinal).ToArray()
        }, Json))));
    }

    private static string NormalizeAction(string action) => action switch
    {
        "enable" or "disable" or "rollback" or "uninstall" => action,
        _ => throw new PluginHostException(PluginHostErrorCode.InvalidRequest,
            "action 必须是 enable / disable / rollback / uninstall。"),
    };

    private PluginInstallPreview BuildPreview(string previewId, PluginPackageInspection inspection, DateTimeOffset expiresAt)
    {
        var issues = new List<PluginIssue>(inspection.Issues);
        var manifest = inspection.Manifest;
        if (manifest is null || !inspection.Valid)
        {
            return new PluginInstallPreview
            {
                PreviewId = previewId,
                ExpiresAt = expiresAt,
                PackageSha256 = inspection.Sha256,
                PackageBytes = inspection.PackageBytes,
                PluginId = manifest?.Id ?? string.Empty,
                Version = manifest?.Version ?? string.Empty,
                Issues = issues,
            };
        }

        // All uploaded packages are external; only the preinstalled path is trusted.
        const bool official = false;
        issues.AddRange(PluginManifestValidator.ValidateCompatibility(manifest, _options));

        // 与已安装 / 预装插件对照：重复提供方、预装 ID 冲突、同版本重复安装。
        var known = _host.EnumerateKnownManifests();
        string? upgradeFrom = null;
        foreach (var other in known.Where(m => string.Equals(m.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.Equals(other.Version, manifest.Version, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new PluginIssue("conflict.versionExists",
                    $"版本 {manifest.Version} 已安装；如需升级请使用更高版本号。"));
            }
            upgradeFrom = MaxVersion(upgradeFrom, other.Version);
        }

        // 预装插件 ID 不允许第三方外部包占用（官方升级仍走新版本发布）。
        if (_host.IsPreinstalledPluginId(manifest.Id))
        {
            issues.Add(new PluginIssue("conflict.pluginId", $"插件 ID {manifest.Id} 已被预装插件占用。"));
        }

        foreach (var other in known.Where(m => !string.Equals(m.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var cap in manifest.Capabilities)
            {
                var duplicate = other.Capabilities.FirstOrDefault(c =>
                    c.Type.Equals(cap.Type, StringComparison.OrdinalIgnoreCase) &&
                    c.ProviderId.Equals(cap.ProviderId, StringComparison.OrdinalIgnoreCase));
                if (duplicate is not null)
                {
                    issues.Add(new PluginIssue("conflict.provider",
                        $"能力 {cap.Type}/{cap.ProviderId} 已由插件 {other.Id} 占用。"));
                }
            }
        }

        // 同一清单内重复声明也会被结构校验发现；这里补充与当前已注册提供方的即时对照。
        foreach (var cap in manifest.Capabilities)
        {
            if (_host.RegisteredExtraOwner(cap.Type, cap.ProviderId) is { } owner &&
                !string.Equals(owner, manifest.Id, StringComparison.OrdinalIgnoreCase))
                issues.Add(new PluginIssue("conflict.provider", $"{cap.Type}/{cap.ProviderId} already belongs to {owner}."));
            if (cap.Type.Equals(PluginSdk.StorageCapability, StringComparison.OrdinalIgnoreCase) &&
                _host.StorageProviders.TryGetValue(cap.ProviderId, out var sp) &&
                !string.Equals(sp.PluginId, manifest.Id, StringComparison.OrdinalIgnoreCase))
                issues.Add(new PluginIssue("conflict.provider", $"storage/{cap.ProviderId} 已由运行中的插件 {sp.PluginId} 提供。"));
            if (cap.Type.Equals(PluginSdk.ScraperCapability, StringComparison.OrdinalIgnoreCase) &&
                _host.ScraperProviders.TryGetValue(cap.ProviderId, out var sc) &&
                !string.Equals(sc.PluginId, manifest.Id, StringComparison.OrdinalIgnoreCase))
                issues.Add(new PluginIssue("conflict.provider", $"scraper/{cap.ProviderId} 已由运行中的插件 {sc.PluginId} 提供。"));
        }

        var isUpgrade = upgradeFrom is not null &&
                        PluginSemVer.TryParse(upgradeFrom, out var oldV) &&
                        PluginSemVer.TryParse(manifest.Version, out var newV) &&
                        newV > oldV;
        if (upgradeFrom is not null && !isUpgrade)
            issues.Add(new PluginIssue("conflict.versionOrder", "安装包的版本须高于已安装版本；回退请使用已有版本的回退操作。"));
        if (isUpgrade)
        {
            issues.Add(new PluginIssue("upgrade.available",
                $"将升级现有版本 {upgradeFrom} 到 {manifest.Version}；原版本保留，可用于回退。", IsError: false));
        }
        issues.Add(new PluginIssue("install.requiresRestart", "安装后需重启服务后生效，界面将并列显示当前版本与待生效版本。", IsError: false));

        return new PluginInstallPreview
        {
            PreviewId = previewId,
            ExpiresAt = expiresAt,
            PackageSha256 = inspection.Sha256,
            PackageBytes = inspection.PackageBytes,
            PluginId = manifest.Id,
            DisplayName = manifest.ResolveDisplayName(),
            Version = manifest.Version,
            SdkRange = manifest.SdkRange,
            TargetFramework = manifest.TargetFramework,
            Official = official,
            IsUpgrade = isUpgrade,
            UpgradeFromVersion = isUpgrade ? upgradeFrom : null,
            Issues = DeduplicateIssues(issues),
            Capabilities = manifest.Capabilities.Select(c => new PluginCapabilityDescriptor
            {
                Type = c.Type.ToLowerInvariant(),
                ProviderId = c.ProviderId,
                ContractVersion = c.ContractVersion,
                ConfigSchemaVersion = c.ConfigSchemaVersion,
                Implemented = false,
            }).ToList(),
            Settings = manifest.Settings ?? [],
            LegacyAliases = manifest.LegacyAliases ?? [],
        };
    }

    private static List<PluginIssue> DeduplicateIssues(List<PluginIssue> issues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PluginIssue>();
        foreach (var issue in issues)
        {
            if (seen.Add($"{issue.Code}|{issue.Message}")) result.Add(issue);
        }
        return result;
    }

    private static string? MaxVersion(string? a, string b)
    {
        if (a is null) return b;
        if (!PluginSemVer.TryParse(a, out var va)) return b;
        if (!PluginSemVer.TryParse(b, out var vb)) return a;
        return vb > va ? b : a;
    }

    private void CleanupExpiredPreviews()
    {
        try
        {
            foreach (var meta in Directory.EnumerateFiles(PreviewsDirectory, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(meta);
                var expired = true;
                try
                {
                    var record = JsonSerializer.Deserialize<InstallPreviewRecord>(File.ReadAllText(meta), Json);
                    expired = record?.Preview is null || record.Preview.ExpiresAt <= DateTimeOffset.UtcNow;
                }
                catch (JsonException)
                {
                    expired = true;
                }
                if (expired)
                {
                    TryDelete(meta);
                    TryDelete(Path.Combine(PreviewsDirectory, id + ".zip"));
                }
            }
            foreach (var orphan in Directory.EnumerateFiles(PreviewsDirectory, "*.uploading"))
            {
                if (File.GetLastWriteTimeUtc(orphan) < DateTime.UtcNow.AddHours(-1)) TryDelete(orphan);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响预检。
        }
    }

    private void PruneActionPreviews()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _actionPreviews)
        {
            if (value.ExpiresAt <= now) _actionPreviews.TryRemove(key, out _);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool HasReparsePoint(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private void TryDeleteDirectory(string path)
    {
        try
        {
            var root = Path.GetFullPath(Path.Combine(_options.DataDirectory, "packages"));
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                HasReparsePoint(root) || HasReparsePoint(full) || HasReparsePoint(Path.GetDirectoryName(full)!))
                throw new PluginHostException(PluginHostErrorCode.Conflict, "包目录不符合安全清理条件，文件已保留。");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
        catch (IOException)
        {
            // 已加载的插件程序集在 Windows 上会被锁定：登记待删除，下次启动时重试。
            PluginPendingDeletions.Enqueue(_options.DataDirectory, path);
        }
        catch (UnauthorizedAccessException)
        {
            PluginPendingDeletions.Enqueue(_options.DataDirectory, path);
        }
    }
}
