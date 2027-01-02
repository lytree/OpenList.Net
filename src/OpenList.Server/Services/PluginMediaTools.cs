using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Server.Services;

internal sealed class PluginDownloads(PluginHost host) : IDownloadExtensionCatalog
{
    public IOfflineDownloadTool? Find(string key)
    {
        if (!key.StartsWith("plugin:", StringComparison.Ordinal)) return null;
        var id = key[7..];
        return host.Providers<IDownloadPlugin>().Contains(id, StringComparer.OrdinalIgnoreCase)
            ? new Tool(host, id) : null;
    }

    private sealed class Tool(PluginHost host, string id) : IOfflineDownloadTool
    {
        public string Name => "plugin:" + id;
        public bool Enabled => host.Providers<IDownloadPlugin>().Contains(id, StringComparer.OrdinalIgnoreCase);

        public async Task<Resp<string>> AddDownloadAsync(string url, string downloadDir, CancellationToken ct = default)
        {
            var request = new DownloadRequest(Path.GetFileName(Path.TrimEndingDirectorySeparator(downloadDir)), url, downloadDir);
            return Resp<string>.Ok(await host.InvokeAsync<IDownloadPlugin, string>(id, (p, c) => p.SubmitAsync(c, request), ct));
        }

        public Task<Resp> CancelAsync(string taskId, CancellationToken ct = default) =>
            host.InvokeAsync<IDownloadPlugin, Resp>(id, async (p, c) =>
            {
                await p.CancelAsync(c, taskId);
                return Resp.Ok();
            }, ct);

        public async Task<Resp<OfflineDownloadStatus>> GetStatusAsync(string taskId, CancellationToken ct = default)
        {
            var result = await host.InvokeAsync<IDownloadPlugin, DownloadStatus>(id, (p, c) => p.GetStatusAsync(c, taskId), ct);
            // Only the host-assigned staging directory can become a transfer source.
            return Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
            {
                State = result.State, Downloaded = result.Downloaded, Total = result.Total, Error = result.Error
            });
        }
    }
}

internal sealed class PluginSubtitles(PluginHost host) : ISubtitleProvider
{
    public string Name => "plugin";
    public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(host.Providers<ISubtitlePlugin>().Any());

    public async Task<List<SubtitleCandidate>> SearchAsync(string title, int? year, string language, CancellationToken ct = default)
    {
        var results = new List<SubtitleCandidate>();
        var query = new SubtitleQuery(title, year, language);
        foreach (var id in host.Providers<ISubtitlePlugin>())
        {
            try
            {
                var matches = await host.InvokeAsync<ISubtitlePlugin, IReadOnlyList<SubtitleMatch>>(id,
                    (p, c) => p.SearchAsync(c, query), ct);
                results.AddRange(matches.Take(50).Select(m => new SubtitleCandidate
                {
                    Provider = Name, Id = id + ":" + m.Id, Name = m.Name, Downloads = m.Downloads,
                    Language = m.Language, Format = m.Format
                }));
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Keep the other sources available. */ }
        }
        return results;
    }

    public async Task<byte[]?> DownloadAsync(SubtitleCandidate candidate, CancellationToken ct = default)
    {
        var parts = candidate.Id.Split(':', 2);
        if (parts.Length != 2) return null;
        return await host.InvokeAsync<ISubtitlePlugin, byte[]>(parts[0], (p, c) => p.DownloadAsync(c, parts[1]), ct);
    }
}
