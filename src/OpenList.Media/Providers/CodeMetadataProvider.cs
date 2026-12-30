using System.Net.Http.Headers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers.Code;
using OpenList.Media.Services;

namespace OpenList.Media.Providers;

/// <summary>
/// 番号元数据 provider（<see cref="IMetadataProvider"/> 的第二个实现，Name=<c>code</c>）。
/// <para>
/// 本 provider 自己不认识任何站点：真正的查询交给 <see cref="CodeSourceChain"/> ——
/// r18.dev（官方 JSON）、JavBus、JavDB、AVSOX 这几家内置来源，加上用户自己的 JSON API 模板。
/// 顺序按番号形态（有码 / 素人 / 无码 / FC2）决定，缺的字段由下一家补，两家说的一致才算确认。
/// </para>
/// <para>
/// 与合并前的差别：以前整条链路依赖设置项 <c>media_code_api_url</c>（没配就完全不可用），
/// 现在内置来源开箱可用，自定义 API 变成「配了就排第一」的可选增强。
/// </para>
/// </summary>
public sealed class CodeMetadataProvider(CodeSourceChain chain, IHttpClientFactory httpFactory) : IMetadataProvider
{
    /// <summary>自定义 JSON API 模板的设置项键（保留旧名字，避免外部引用断掉）。</summary>
    public const string ApiUrlSetting = CodeSourceKeys.CustomApiUrl;

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    /// <inheritdoc />
    public string Name => "code";

    /// <inheritdoc />
    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default)
        => (await chain.ActiveSourceNamesAsync(ct)).Count > 0;

    /// <inheritdoc />
    public async Task<List<MetadataSearchResult>> SearchAsync(
        string title, int? year, MediaLibraryType type, string language, CancellationToken ct = default)
    {
        // 番号域没有"搜索候选"概念：能从文本里解析出番号就算唯一候选。
        var code = MediaNaming.ExtractCode(title ?? string.Empty);
        if (code is null) return [];
        return [new MetadataSearchResult { Id = code, Title = code }];
    }

    /// <inheritdoc />
    public Task<MediaMetadata?> GetAsync(
        string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
        => GetAsync(providerId, type, language, null, ct);

    /// <inheritdoc />
    public async Task<MediaMetadata?> GetAsync(
        string providerId, MediaLibraryType type, string language, IReadOnlyList<string>? hints, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;

        // 韩国 MIB、国产/欧美、认不出的番号：内置来源一家都不问（自定义 API 仍可在链里接住）。
        if (!CodeKindPolicy.HasBuiltinSources(CodeClassifier.Classify(providerId, hints)))
        {
            var names = await chain.ActiveSourceNamesAsync(ct);
            if (!names.Contains(CustomApiCodeSource.SourceName, StringComparer.OrdinalIgnoreCase)) return null;
        }

        var outcome = await chain.LookupAsync(providerId, hints, ct);
        if (outcome is null) return null;

        var merged = outcome.Merged;
        var meta = new MediaMetadata
        {
            Id = CodeClassifier.Normalize(providerId),
            Title = merged.Title ?? string.Empty,
            OriginalTitle = merged.OriginalTitle,
            Overview = merged.Overview,
            Year = merged.Year,
            Rating = merged.Rating,
            Studio = merged.Studio,
            Series = merged.Series,
            PosterPath = merged.PosterUrl,
            BackdropPath = merged.BackdropUrl,
            // 置信度由「几家来源说的一致」算出：单家社区索引站给的结果会落到复核阈值以下。
            Confidence = outcome.Confidence,
        };
        meta.Genres.AddRange(merged.Genres);

        var order = 0;
        foreach (var name in merged.Actresses)
            meta.Persons.Add(new MetadataPerson
            {
                Name = name,
                Role = "actor",
                Character = merged.Characters.TryGetValue(name, out var character) ? character : null,
                Order = order++,
            });

        return meta;
    }

    /// <inheritdoc />
    public async Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        if (!imagePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, imagePath);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
            // 番号站的图床普遍防盗链：带上同源 Referer 才给图（JavBus 尤其严格）。
            if (Uri.TryCreate(imagePath, UriKind.Absolute, out var uri))
                request.Headers.Referrer = new Uri($"{uri.Scheme}://{uri.Host}/");

            var client = httpFactory.CreateClient(CodeHttp.ClientName);
            using var resp = await client.SendAsync(request, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
