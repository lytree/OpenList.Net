using System.Text;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;

namespace OpenList.Plugin.Official.OfflineScraper;

/// <summary>
/// 离线示例刮削器：内置固定作品数据，不访问网络，不读写磁盘。
/// 用于验证搜索候选、详情字段、人员、图片描述与图片流读取。
/// </summary>
public sealed class OfflineScraperPlugin : IScraperPlugin
{
    public const string Source = "offline-sample";
    private const string SourceId = "sample-1";

    public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var title = (request.Title ?? string.Empty).Trim();
        string? providedId = null;
        request.ExternalIds?.TryGetValue(Source, out providedId);

        var matches = providedId == SourceId ||
                      title.Length == 0 ||
                      title.Contains("Sample", StringComparison.OrdinalIgnoreCase) ||
                      title.Contains("示例", StringComparison.OrdinalIgnoreCase) ||
                      "openlist plugin sample".Contains(title, StringComparison.OrdinalIgnoreCase);

        if (!matches) return Task.FromResult(new ScraperSearchResult());
        if (request.Year is { } year && Math.Abs(year - 2027) > 1) return Task.FromResult(new ScraperSearchResult());

        var exact = string.Equals(title, "OpenList Plugin Sample", StringComparison.OrdinalIgnoreCase);
        var reason = providedId == SourceId
            ? "按外部编号匹配"
            : exact ? "标题完全一致" : title.Length == 0 ? "无标题，返回离线样本" : "标题包含匹配";
        var confidence = providedId == SourceId ? 1.0 : exact ? 1.0 : title.Length == 0 ? 0.2 : 0.7;
        return Task.FromResult(new ScraperSearchResult
        {
            Candidates =
            [
                new ScraperCandidate
                {
                    Source = Source,
                    SourceId = SourceId,
                    Title = "OpenList Plugin Sample",
                    OriginalTitle = "OpenList 插件示例",
                    Year = 2027,
                    Overview = "离线示例作品，用于验证刮削插件契约。",
                    MatchReason = reason,
                    Confidence = confidence,
                },
            ],
        });
    }

    public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(request.Source, Source, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(request.SourceId, SourceId, StringComparison.OrdinalIgnoreCase))
            throw PluginErrors.NotFound($"No offline sample entry for {request.Source}/{request.SourceId}.");

        return Task.FromResult(new ScraperDetails
        {
            Source = Source,
            SourceId = SourceId,
            Fields = new Dictionary<string, ScraperFieldValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = ScraperFieldValue.FromText("OpenList Plugin Sample"),
                ["originalTitle"] = ScraperFieldValue.FromText("OpenList 插件示例"),
                ["year"] = ScraperFieldValue.FromInteger(2027),
                ["overview"] = ScraperFieldValue.FromText("离线示例作品，用于验证刮削插件契约。"),
                ["releaseDate"] = ScraperFieldValue.FromText("2027-01-01"),
                ["runtimeMinutes"] = ScraperFieldValue.FromInteger(120),
                ["rating"] = ScraperFieldValue.FromNumber(8.4),
            },
            Genres = ["Sci-Fi", "Drama"],
            People =
            [
                new ScraperPerson { Name = "Sample Director", Role = "director" },
                new ScraperPerson { Name = "Sample Actor", Role = "actor", Character = "Lead", Order = 1, ArtworkId = "person-1" },
            ],
            Artworks =
            [
                new ScraperArtworkDescriptor { Id = "poster", Kind = "poster", Width = 300, Height = 450 },
                new ScraperArtworkDescriptor { Id = "backdrop", Kind = "backdrop", Width = 800, Height = 450 },
            ],
        });
    }

    public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(request.Source, Source, StringComparison.OrdinalIgnoreCase))
            throw PluginErrors.NotFound($"Unknown artwork source {request.Source}.");
        var label = request.ArtworkId switch
        {
            "poster" => "Poster",
            "backdrop" => "Backdrop",
            "person-1" => "Person",
            _ => throw PluginErrors.NotFound($"Unknown artwork {request.ArtworkId}."),
        };
        var bytes = Encoding.UTF8.GetBytes(
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"300\" height=\"450\"><rect width=\"100%\" height=\"100%\" fill=\"#1f2937\"/><text x=\"50%\" y=\"50%\" fill=\"#f9fafb\" font-size=\"24\" text-anchor=\"middle\">{label}</text></svg>");
        return Task.FromResult(new ScraperArtworkContent
        {
            ContentType = "image/svg+xml",
            Content = new MemoryStream(bytes, writable: false),
            Version = "offline-1",
        });
    }
}
