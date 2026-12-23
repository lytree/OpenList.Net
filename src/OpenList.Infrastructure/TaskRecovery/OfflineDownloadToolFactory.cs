using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Services;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>Rebuilds offline download tools from current settings.</summary>
public interface IOfflineDownloadToolFactory
{
    Task<IOfflineDownloadTool?> ResolveAsync(string toolKey, CancellationToken ct = default);
    HttpClient CreateStreamingClient();
}

/// <summary>Default tool factory backed by settings, HTTP clients and MountService.</summary>
public sealed class OfflineDownloadToolFactory : IOfflineDownloadToolFactory
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly MountService _mount;
    private readonly Func<IFileSystemService> _fsFactory;

    public OfflineDownloadToolFactory(
        IServiceScopeFactory scopes,
        IHttpClientFactory http,
        MountService mount,
        Func<IFileSystemService> fsFactory)
    {
        _scopes = scopes;
        _http = http;
        _mount = mount;
        _fsFactory = fsFactory;
    }

    public async Task<IOfflineDownloadTool?> ResolveAsync(string toolKey, CancellationToken ct = default)
    {
        return toolKey switch
        {
            "aria2" => await BuildAria2Async(ct),
            "qbit" => await BuildQbitAsync(ct),
            "transmission" => await BuildTransmissionAsync(ct),
            "thunder" => await BuildThunderAsync(ct),
            "115" => await BuildPan115Async(ct),
            "pikpak" => await BuildPikPakAsync(ct),
            OfflineDownloadCatalog.SimpleHttp => BuildSimpleHttp(),
            _ => null,
        };
    }

    public HttpClient CreateStreamingClient()
        => _http.CreateClient("offline_download_simple_http");

    private async Task<IOfflineDownloadTool> BuildAria2Async(CancellationToken ct)
    {
        var uri = await GetSettingAsync("aria2_uri", "");
        var secret = await GetSettingAsync("aria2_secret", "");
        return new Aria2Tool(_http.CreateClient("offline_download_aria2"), uri, secret);
    }

    private async Task<IOfflineDownloadTool> BuildQbitAsync(CancellationToken ct)
    {
        var url = await GetSettingAsync("qbittorrent_url", "");
        var user = await GetSettingAsync("qbittorrent_user", "");
        var pass = await GetSettingAsync("qbittorrent_password", "");
        return new QbitTool(_http.CreateClient("offline_download_qbit"), url, user, pass);
    }

    private async Task<IOfflineDownloadTool> BuildTransmissionAsync(CancellationToken ct)
    {
        var uri = await GetSettingAsync("transmission_uri", "");
        var user = await GetSettingAsync("transmission_user", "");
        var pass = await GetSettingAsync("transmission_password", "");
        return new TransmissionTool(
            _http.CreateClient("offline_download_transmission"), uri, user, pass);
    }

    private IOfflineDownloadTool BuildSimpleHttp()
        => new SimpleHttpTool(CreateStreamingClient());

    private async Task<IOfflineDownloadTool> BuildThunderAsync(CancellationToken ct)
    {
        var token = await GetSettingAsync("thunder_refresh_token", "");
        var deviceId = await GetSettingAsync("thunder_device_id", "");
        var parentId = await GetSettingAsync("thunder_offline_parent_id", "");
        return new ThunderTool(
            _http.CreateClient("offline_download_thunder"),
            token,
            deviceId,
            parentId,
            loadLatestRefreshToken: () => GetSettingAsync("thunder_refresh_token", ""),
            persistRefreshToken: value => SaveSettingAsync("thunder_refresh_token", value));
    }

    private async Task<IOfflineDownloadTool> BuildPan115Async(CancellationToken ct)
    {
        var tempDir = await GetSettingAsync("115_temp_dir", "");
        return new CloudOfflineTool("115 Cloud", tempDir, _mount, _fsFactory);
    }

    private async Task<IOfflineDownloadTool> BuildPikPakAsync(CancellationToken ct)
    {
        var tempDir = await GetSettingAsync("pikpak_temp_dir", "");
        return new CloudOfflineTool("PikPak", tempDir, _mount, _fsFactory);
    }

    private async Task<string> GetSettingAsync(string key, string fallback)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<ISettingService>();
            var r = await svc.GetAsync(key);
            return (r.Code == 200 && r.Data is not null && !string.IsNullOrWhiteSpace(r.Data.Value))
                ? r.Data.Value
                : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private async Task SaveSettingAsync(string key, string value)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<ISettingService>();
            var r = await svc.GetAsync(key);
            if (r.Code != 200 || r.Data is null || r.Data.Value == value) return;
            r.Data.Value = value;
            await svc.SaveAsync(new List<SettingItem> { r.Data });
        }
        catch
        {
            // best effort writeback
        }
    }
}
