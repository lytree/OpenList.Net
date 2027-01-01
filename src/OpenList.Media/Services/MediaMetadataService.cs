using OpenList.Media.Hosting;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;
using OpenList.Media.Providers.Code;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体元数据服务：刮削调度 + NFO/海报写回。
/// 刮削结果写入数据库（全局共享），同时把 Kodi 兼容的 <c>.nfo</c>、<c>poster.jpg</c>、
/// <c>fanart.jpg</c> 写回媒体目录，使 Jellyfin 等外部媒体中心可直接识别。
/// </summary>
public sealed partial class MediaMetadataService : IMediaMetadataService
{
    /// <summary>写文件时使用的内部管理员身份。</summary>
    private static readonly User WriterUser = User.System("media-scraper");

    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly IFileSystemService _fs;
    /// <summary>全部注册的 provider（按名解析；顺序不作为语义，选中默认源看下面的 _provider）。</summary>
    private readonly IMetadataProvider[] _providers;
    private readonly IMetadataProvider _provider;
    private readonly IMetadataProvider? _codeProvider;
    private readonly ISettingService _settings;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MediaScrapeCoordinator _scrape;
    private readonly TimeProvider _time;

    /// <summary>创建元数据服务实例。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="libraries">媒体库服务（可见性判定）。</param>
    /// <param name="fs">文件系统服务（NFO/图片写回）。</param>
    /// <param name="providers">全部已注册 provider（默认取 Name=tmdb 的那个，code 按名解析）。</param>
    /// <param name="settings">设置服务。</param>
    /// <param name="scopeFactory">作用域工厂（批量刮削后台任务）。</param>
    /// <param name="scrape">整库刮削运行态（单例；本服务是 Scoped，持有不了跨请求状态）。</param>
    /// <param name="time">时间源。</param>
    public MediaMetadataService(
        OpenListDbContext db,
        IMediaLibraryService libraries,
        IFileSystemService fs,
        IEnumerable<IMetadataProvider> providers,
        ISettingService settings,
        IServiceScopeFactory scopeFactory,
        MediaScrapeCoordinator scrape,
        TimeProvider? time = null)
    {
        _db = db;
        _libraries = libraries;
        _fs = fs;
        var all = providers.ToArray();
        _providers = all;
        _provider = all.FirstOrDefault(p => string.Equals(p.Name, "tmdb", StringComparison.OrdinalIgnoreCase)) ?? all[0];
        _codeProvider = all.FirstOrDefault(p => string.Equals(p.Name, "code", StringComparison.OrdinalIgnoreCase));
        _settings = settings;
        _scopeFactory = scopeFactory;
        _scrape = scrape;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>选中批次一次最多处理多少条：再多就该用「整库刮削」而不是手选。</summary>
    private const int MaxSelectionItems = 200;

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> ScrapeItemAsync(
        long itemId, User user, string? providerName = null, long? fileId = null, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || !DirectoryWork.IsDirectory(item)) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item)) return Resp<MediaItem>.Fail("permission denied", 403);

        var library = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == item.LibraryId, ct);
        if (library is null) return Resp<MediaItem>.Fail("library not found", RespCodes.NotFound);

        // 指定了「只刮这一个视频」：文件必须真的属于该条目（否则等于拿任意 fileId 去套元数据）。
        MediaFile? file = null;
        if (fileId is not null)
        {
            file = await _db.MediaFiles.FirstOrDefaultAsync(f => f.Id == fileId && f.ItemId == itemId, ct);
            if (file is null) return Resp<MediaItem>.Fail("file not found", RespCodes.NotFound);
        }
        // 文件级「参与刮削」开关：全部关闭时这条不进入自动刮削（人工匹配 match 仍可用，
        // 那是显式覆盖意图，不受自动刮削的开关约束）。点名刮某个文件同样是显式意图，
        // 上面分支已经取到 file，这里只约束「整条自动刮」。
        else if (!await _db.MediaFiles.AnyAsync(f => f.ItemId == itemId && f.ScrapeEnabled, ct))
            return Resp<MediaItem>.Fail("scraping is disabled for all files of this item", RespCodes.BadRequest);

        var outcome = await ScrapeOneAsync(
            _db, _fs, _providers, _settings, _time, item, library, providerName, file,
            await ResolveLanguageAsync(library, ct),
            overwrite: !string.Equals(item.MetadataProvider, "local", StringComparison.OrdinalIgnoreCase), ct);

        return outcome.Kind switch
        {
            ScrapeOutcomeKind.Success => Resp<MediaItem>.Ok(item),
            ScrapeOutcomeKind.PrimaryManaged => Resp<MediaItem>.Fail("primary_metadata_managed", 409),
            ScrapeOutcomeKind.Unmatched or ScrapeOutcomeKind.NoCode
                => Resp<MediaItem>.Fail(outcome.Message, RespCodes.NotFound),
            ScrapeOutcomeKind.Skipped => Resp<MediaItem>.Fail(outcome.Message, RespCodes.BadRequest),
            ScrapeOutcomeKind.NoDetail => Resp<MediaItem>.Fail(outcome.Message, 502),
            _ => Resp<MediaItem>.Fail(outcome.Message, RespCodes.BadRequest),
        };
    }

    /// <inheritdoc />
    public async Task<Resp<MediaScrapeLaunch>> ScrapeItemsAsync(
        IReadOnlyList<long> itemIds, User user, string? providerName = null, CancellationToken ct = default)
    {
        var ids = itemIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return Resp<MediaScrapeLaunch>.Fail("no items selected", RespCodes.BadRequest);
        if (ids.Count > MaxSelectionItems)
            return Resp<MediaScrapeLaunch>.Fail(
                $"too many items selected (max {MaxSelectionItems} per batch)", RespCodes.BadRequest);

        // 未知 provider 名在入口就拒绝：丢进后台只会让批次里每一条都以同样理由失败。
        var name = string.IsNullOrWhiteSpace(providerName) ? null : providerName.Trim();
        var explicitProvider = name is null
            ? null
            : _providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (name is not null && explicitProvider is null)
            return Resp<MediaScrapeLaunch>.Fail($"unknown metadata provider '{name}'", RespCodes.BadRequest);
        if (explicitProvider is not null && !await explicitProvider.IsConfiguredAsync(ct))
            return Resp<MediaScrapeLaunch>.Fail(ProviderHint(explicitProvider.Name), RespCodes.BadRequest);
        if (explicitProvider is null && !await AnyProviderConfiguredAsync(ct))
            return Resp<MediaScrapeLaunch>.Fail(
                "metadata provider is not configured (set media_tmdb_api_key or enable a code source)",
                RespCodes.BadRequest);

        var items = await _db.MediaItems.AsNoTracking().Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var allowed = items.Where(i => _libraries.CanSeeItem(user, i)).Select(i => i.Id).ToList();
        if (allowed.Count == 0) return Resp<MediaScrapeLaunch>.Fail("item not found", RespCodes.NotFound);

        // 守卫与整库刮削同款：登记必须在返回之前（放到 Task.Run 里两个并发请求都能通过）。
        var runKey = Guid.NewGuid().ToString("N");
        if (!_scrape.TryBeginSelection(runKey, allowed.Count))
            return Resp<MediaScrapeLaunch>.Fail("scrape already running", RespCodes.Conflict);

        _ = Task.Run(async () =>
        {
            var run = _scrape.GetSelection(runKey);
            var token = run?.Token ?? CancellationToken.None;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var sp = scope.ServiceProvider;
                var db = sp.GetRequiredService<OpenListDbContext>();
                var fs = sp.GetRequiredService<IFileSystemService>();
                var providers = sp.GetServices<IMetadataProvider>().ToArray();
                var settings = sp.GetRequiredService<ISettingService>();

                // 一批可能跨库（媒体首页/搜索页都能勾选），语言与自动路由都按条目所属库决定。
                var libraries = await MediaLibrariesByIdAsync(db, allowed, token);
                var fallback = await ResolveLanguageAsync(settings, null, token);

                foreach (var id in allowed)
                {
                    // 连续失败达阈值就收工：key 失效时每条都会失败，不熔断就只是把 200 条跑完。
                    if (run is not null && run.ShouldAbort) break;
                    token.ThrowIfCancellationRequested();

                    var item = await db.MediaItems.FirstOrDefaultAsync(i => i.Id == id, token);
                    if (item is null)
                    {
                        run?.RecordDone();
                        continue;
                    }

                    if (!libraries.TryGetValue(item.LibraryId, out var itemLibrary))
                    {
                        run?.RecordDone();
                        continue;
                    }
                    var language = !string.IsNullOrWhiteSpace(itemLibrary.MetadataLanguage)
                        ? itemLibrary.MetadataLanguage
                        : fallback;
                    try
                    {
                        var outcome = await ScrapeOneAsync(
                            db, fs, providers, settings, _time, item, itemLibrary, name, null, language!, overwrite: true, token);
                        if (outcome.Kind == ScrapeOutcomeKind.PrimaryManaged) { run?.RecordDone(); continue; }
                        item.ScrapeIssue = outcome.Kind switch
                        {
                            ScrapeOutcomeKind.Success => null,
                            ScrapeOutcomeKind.Unmatched => "unmatched",
                            ScrapeOutcomeKind.NoCode => "no_code",
                            ScrapeOutcomeKind.NotConfigured => "not_configured",
                            // 这类番号不参与自动刮削（MIB / 国产欧美 / 认不出）：原因已由 ScrapeOneAsync 写好。
                            ScrapeOutcomeKind.Skipped => item.ScrapeIssue,
                            _ => "provider_error",
                        };
                        await db.SaveChangesAsync(token);
                        switch (outcome.Kind)
                        {
                            case ScrapeOutcomeKind.Success:
                                run?.RecordSuccess();
                                break;
                            // 没匹配上也计进失败数（用户要看到「6 条里 2 条没匹配」），
                            // 但不推熔断：冷门条目连撞几条不该把整批停掉。
                            case ScrapeOutcomeKind.Unmatched or ScrapeOutcomeKind.NoCode:
                                run?.RecordMiss();
                                run?.RecordNote(outcome.Message);
                                break;
                            // 按类型跳过的番号（没有内置来源）与混合库规则跳过：不算失败，也不推熔断。
                            case ScrapeOutcomeKind.Skipped:
                                run?.RecordSuccess();
                                run?.RecordNote(outcome.Message);
                                break;
                            default:
                                run?.RecordFailure(outcome.Message);
                                break;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 单条失败不影响整批，条目保持原状态以便再选再刮。
                        var reason = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                            ? "rate_limited" : "provider_error";
                        db.ChangeTracker.Clear();
                        await db.MediaItems.Where(i => i.Id == item.Id)
                            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ScrapeIssue, reason), token);
                        run?.RecordFailure(ex.Message);
                    }
                    run?.RecordDone();
                    await Task.Delay(250, token);
                }
            }
            catch (OperationCanceledException)
            {
                // 批次被中止（或进程退出）：已处理的条目都已落库，重新勾选即可继续。
            }
            catch (Exception ex)
            {
                run?.RecordFailure(ex.Message);
            }
            finally
            {
                // 无论如何都要摘掉运行态，否则前端会永远轮询到「还在跑」。
                _scrape.EndSelection(runKey);
            }
        }, CancellationToken.None);

        return Resp<MediaScrapeLaunch>.Ok(new MediaScrapeLaunch { RunKey = runKey, Total = allowed.Count });
    }

    /// <inheritdoc />
    public Task<Resp<MediaScrapeRunStatus>> GetScrapeRunAsync(string runKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(runKey))
            return Task.FromResult(Resp<MediaScrapeRunStatus>.Fail("run key is required", RespCodes.BadRequest));
        var run = _scrape.GetSelection(runKey);
        if (run is null)
            return Task.FromResult(Resp<MediaScrapeRunStatus>.Fail("scrape run not found", RespCodes.NotFound));
        return Task.FromResult(Resp<MediaScrapeRunStatus>.Ok(new MediaScrapeRunStatus
        {
            Running = run.Running,
            Total = run.BatchSize,
            Done = run.Done,
            Failed = run.Failed,
            Error = run.Error,
        }));
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaScrapeSource>>> ListScrapeSourcesAsync(User user, CancellationToken ct = default)
    {
        // 游客只能看元数据，不能触发刮削：未登录直接拒绝，免得前端把它当成空列表处理。
        if (user.Id == 0) return Resp<List<MediaScrapeSource>>.Fail("permission denied", 403);

        var codeSites = await EnabledCodeSitesAsync(ct);
        var result = new List<MediaScrapeSource>(_providers.Length);
        // 稳定顺序：默认源（TMDB）在前，番号在后 —— 下拉框的顺序不该随 DI 注册顺序变。
        foreach (var provider in _providers
                     .OrderBy(p => ReferenceEquals(p, _provider) ? 0 : 1)
                     .ThenBy(p => p.Name, StringComparer.Ordinal))
        {
            var isCode = string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase);
            var configured = await provider.IsConfiguredAsync(ct);
            result.Add(new MediaScrapeSource
            {
                Name = provider.Name,
                Default = ReferenceEquals(provider, _provider),
                Configured = configured,
                Detail = configured ? null : ProviderHint(provider.Name),
                Sites = isCode ? codeSites : [],
            });
        }
        return Resp<List<MediaScrapeSource>>.Ok(result);
    }

    /// <summary>某一条 provider 未配置时给用户的提示（与单条刮削的报错文案保持一致）。</summary>
    private static string ProviderHint(string providerName)
        => string.Equals(providerName, "code", StringComparison.OrdinalIgnoreCase)
            ? $"metadata provider 'code' is not configured (enable a source in {CodeSourceKeys.Enabled})"
            : "metadata provider is not configured (set media_tmdb_api_key)";

    /// <summary>番号域当前启用的站点名（含自定义 API），用于在源列表里说明「这一项到底问哪些站」。</summary>
    private async Task<List<string>> EnabledCodeSitesAsync(CancellationToken ct)
    {
        var enabled = await _settings.GetAsync(CodeSourceKeys.Enabled, ct);
        var raw = enabled.Code == 200 ? enabled.Data?.Value : null;
        var names = string.IsNullOrWhiteSpace(raw) ? CodeSourceKeys.DefaultEnabled : raw;
        var sites = names
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => !string.Equals(n, "none", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // 自定义 JSON API 配了就是额外一家（且排在最前，见 CodeSourceChain）。
        var custom = await _settings.GetAsync(CodeSourceKeys.CustomApiUrl, ct);
        if (custom.Code == 200 && !string.IsNullOrWhiteSpace(custom.Data?.Value)) sites.Insert(0, "custom");
        return sites;
    }

    /// <summary>批量库信息解析：一次取本批涉及的全部库，避免逐条回表（语言、混合库规则、库类型都要用）。</summary>
    private static async Task<Dictionary<long, MediaLibrary>> MediaLibrariesByIdAsync(
        OpenListDbContext db, IReadOnlyList<long> itemIds, CancellationToken ct)
    {
        var libraryIds = await db.MediaItems.AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .Select(i => i.LibraryId)
            .Distinct()
            .ToListAsync(ct);
        var rows = await db.MediaLibraries.AsNoTracking()
            .Where(l => libraryIds.Contains(l.Id))
            .ToListAsync(ct);
        return rows.ToDictionary(l => l.Id);
    }

    /// <summary>任一 provider 可用即视为「可以刮削」（番号库不需要 TMDB key）。</summary>
    private async Task<bool> AnyProviderConfiguredAsync(CancellationToken ct)
    {
        foreach (var provider in _providers)
            if (await provider.IsConfiguredAsync(ct)) return true;
        return false;
    }

    /// <summary>
    /// 单条刮削的唯一实现（单条接口 / 整库批量 / 选中批量三条路径共用）。
    /// <para>
    /// 抽出来的原因：三条路径此前各抄一份「挑 provider → 搜索/番号 → 取详情 → 写回」，
    /// 连错误文案都在漂移；现在只剩一处，行为差异由参数表达（<paramref name="file"/> 指定检索线索、
    /// <paramref name="overwrite"/> 决定是覆盖还是只补缺）。
    /// </para>
    /// <para>
    /// 自动选源按<strong>所属库类型</strong>（<paramref name="library"/>）而不是条目类型/番号猜测：
    /// Movie / TvShow 恒走 TMDB；Code 恒走番号链；Mixed 只走自定义规则，未命中或 none 规则不刮削。
    /// 显式 <paramref name="providerName"/>（人工指定 tmdb / code）始终优先。
    /// </para>
    /// </summary>
    private static async Task<ScrapeOutcome> ScrapeOneAsync(
        OpenListDbContext db,
        IFileSystemService fs,
        IMetadataProvider[] providers,
        ISettingService settings,
        TimeProvider time,
        MediaItem item,
        MediaLibrary library,
        string? providerName,
        MediaFile? file,
        string language,
        bool overwrite,
        CancellationToken ct)
    {
        if(!DirectoryWork.IsDirectory(item))return new ScrapeOutcome(ScrapeOutcomeKind.Skipped, "directory-origin metadata required");
        using var primaryLease = MediaLibraryLease.TryAcquire(db, item.LibraryId);
        if (primaryLease == null || await PrimaryMetadataService.OwnedByPrimaryPipelineAsync(db, item.Id, ct))
            return new ScrapeOutcome(ScrapeOutcomeKind.PrimaryManaged, "primary_metadata_managed");
        if (await db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == item.LibraryId && p.Offline, ct))
            return new ScrapeOutcome(ScrapeOutcomeKind.NotConfigured, "Offline library");

        string targetName;
        var searchType = item.Type;
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            targetName = providerName.Trim();
            if (!providers.Any(p => string.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase)))
                return new ScrapeOutcome(ScrapeOutcomeKind.UnknownProvider, $"unknown metadata provider '{providerName}'");
        }
        else if (library.Type is MediaLibraryType.Movie or MediaLibraryType.TvShow)
        {
            // 电影库 / 剧集库固定走 TMDB（即使文件名看起来像番号也不再自动改走番号源）。
            targetName = "tmdb";
            searchType = library.Type;
        }
        else if (library.Type == MediaLibraryType.Code)
        {
            // 番号库恒走番号来源链，解析不出番号记 NoCode，不退回 TMDB。
            targetName = "code";
        }
        else
        {
            // 混合库：只按自定义刮削规则路由；未命中规则或命中 none 规则时不刮削（不改状态、不发请求）。
            var rule = MixedScrapeRules.Match(library.ScrapeRules, library.Path, DirectoryWork.Require(item).Path, file?.Path);
            if (!MixedScrapeRules.IsScrapingRule(rule))
            {
                return new ScrapeOutcome(ScrapeOutcomeKind.Skipped, rule is null
                    ? "no matching scrape rule in mixed library (item not scraped)"
                    : "skipped by mixed library scrape rule (provider none)");
            }

            targetName = rule!.Provider;
            if (string.Equals(rule.Provider, "tmdb", StringComparison.OrdinalIgnoreCase))
            {
                searchType = rule.MediaType switch
                {
                    "tv" => MediaLibraryType.TvShow,
                    "movie" => MediaLibraryType.Movie,
                    _ => item.Type == MediaLibraryType.TvShow ? MediaLibraryType.TvShow : MediaLibraryType.Movie,
                };
            }
        }

        var provider = providers.FirstOrDefault(p => string.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
            return new ScrapeOutcome(ScrapeOutcomeKind.UnknownProvider, $"metadata provider '{targetName}' is not available");
        if (!await provider.IsConfiguredAsync(ct))
            return new ScrapeOutcome(ScrapeOutcomeKind.NotConfigured, ProviderHint(provider.Name));

        var isCode = string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase);
        var (searchTitle, searchYear) = SearchHint(item, file);

        string? providerId;
        IReadOnlyList<string>? codeHints = null;
        if (isCode)
        {
            // 番号 provider 没有"搜索候选"：番号即 id。
            providerId = CodeForSearch(item, file);
            if (providerId is null)
            {
                item.Status = MediaItemStatus.Unmatched;
                item.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
                return new ScrapeOutcome(ScrapeOutcomeKind.NoCode, "no code found for item");
            }

            // 番号类型单独处理：韩国 MIB、国产/欧美、认不出的番号没有内置来源，
            // 直接记原因不发起任何请求（配了自定义 API 时仍交给链问它）。
            codeHints = CodeHints(item, file);
            var kind = CodeClassifier.Classify(providerId, codeHints);
            var skip = CodeKindPolicy.SkipReason(kind);
            if (skip is not null && !await HasCustomCodeApiAsync(settings, ct))
            {
                item.Status = MediaItemStatus.Unmatched;
                item.ScrapeIssue = skip;
                item.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
                return new ScrapeOutcome(
                    ScrapeOutcomeKind.Skipped,
                    $"{skip}: {providerId} ({CodeKindPolicy.DisplayName(kind)})");
            }
        }
        else
        {
            var results = await provider.SearchAsync(searchTitle, searchYear, searchType, language, ct);
            var best = PickBest(searchTitle, searchYear, results);
            if (best is null)
            {
                item.Status = MediaItemStatus.Unmatched;
                item.UpdatedAt = time.GetUtcNow();
                await db.SaveChangesAsync(ct);
                return new ScrapeOutcome(ScrapeOutcomeKind.Unmatched, "no metadata match found");
            }
            providerId = best.Id;
        }

        var meta = await provider.GetAsync(providerId, searchType, language, codeHints, ct);
        if (meta is null)
        {
            // 番号域的「查不到」几乎都不是网络抖动：要么站上没有，要么这家站把详情页锁了。
            // 把可操作的原因带回前端，比一句 502 metadata detail unavailable 有用得多。
            if (isCode)
            {
                var hint = CodeClassifier.Classify(providerId, codeHints) == CodeKind.Fc2
                    ? $"no metadata found for {providerId} (JavDB serves FC2 details only to signed-in users; set {CodeSourceKeys.Cookie(JavDbSource.SourceName)} to scrape the full page)"
                    : $"no metadata found for {providerId}";
                return new ScrapeOutcome(ScrapeOutcomeKind.NoDetail, hint);
            }
            return new ScrapeOutcome(ScrapeOutcomeKind.NoDetail, "metadata detail unavailable");
        }

        // 番号来源链会把「几家来源说的一致」算成置信度放进 meta.Confidence；
        // 没表态时（TMDB）仍按标题相似度，code 单源的老口径 1.0 只作最后兜底。
        var confidence = meta.Confidence ?? (isCode ? 1.0 : TitleSimilarity(searchTitle, meta.Title));

        // 番号来源只有单源社区结果（置信度低于复核阈值）：不落库、不写盘，存成候选等人工确认。
        // 对齐 Peach「只有一家来源不自动落库、进候选队列」；官方单源（0.85）仍直接落库。
        if (isCode && confidence < CandidateThreshold)
        {
            item.CandidateJson = JsonSerializer.Serialize(new MediaScrapeCandidate
            {
                Provider = provider.Name,
                Metadata = meta,
            });
            item.Status = MediaItemStatus.Candidate;
            item.MatchConfidence = Math.Clamp(confidence, 0, 1);
            item.ScrapeIssue = null;
            item.UpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            return new ScrapeOutcome(ScrapeOutcomeKind.Success, string.Empty);
        }

        await ApplyCoreAsync(db, fs, provider, time, item, meta, overwrite, confidence, ct);
        return new ScrapeOutcome(ScrapeOutcomeKind.Success, string.Empty);
    }

    /// <summary>单源社区结果进入候选队列的置信度阈值（与复核页默认阈值一致）。</summary>
    private const double CandidateThreshold = 0.75;

    /// <summary>
    /// 检索线索：点名了某个视频文件就以**文件名**为准。
    /// 目录名不可靠（"新建文件夹"、"下载"）而文件名规整（"The.Matrix.1999.1080p.mkv"）时，
    /// 这就是把条目救回来的唯一入口；文件名解析不出有效标题则退回条目本身。
    /// </summary>
    private static (string Title, int? Year) SearchHint(MediaItem item, MediaFile? file)
    {
        if (file is null) return (item.Title, item.Year);

        var name = file.Path[(file.Path.LastIndexOf('/') + 1)..];
        var (title, year) = MediaNaming.ParseTitle(name, "/");
        // "1.mkv" / "movie.mkv" / "sample.mkv" 这类通用名不是标题，直接用会让检索更糟。
        if (string.IsNullOrWhiteSpace(title)
            || title.All(char.IsDigit)
            || GenericFileNameRegex().IsMatch(title))
            return (item.Title, item.Year);
        return (title, year ?? item.Year);
    }

    /// <summary>番号的检索键：文件名优先（同一目录下可能混着多条番号），其次条目自身的记录与路径。</summary>
    private static string? CodeForSearch(MediaItem item, MediaFile? file)
    {
        var fromFile = file is null
            ? null
            : MediaNaming.ExtractCode(file.Path[(file.Path.LastIndexOf('/') + 1)..]);
        return fromFile
            ?? item.Code
            ?? MediaNaming.ExtractCode(DirectoryWork.Require(item).Path)
            ?? MediaNaming.ExtractCode(item.Title);
    }

    /// <summary>
    /// 番号刮削的本机线索（文件名、完整路径、条目目录、标题）：给分类器判断
    /// 素人前缀（<c>259LUXU-688</c>）、国产/欧美体系与读错号，也决定要不要问一本道。
    /// </summary>
    private static IReadOnlyList<string> CodeHints(MediaItem item, MediaFile? file)
    {
        var hints = new List<string>(4);
        if (file is not null && !string.IsNullOrWhiteSpace(file.Path))
        {
            hints.Add(file.Path[(file.Path.LastIndexOf('/') + 1)..]);
            hints.Add(file.Path);
        }
        var directory=DirectoryWork.Require(item).Path;
        if (!string.IsNullOrWhiteSpace(directory)) hints.Add(directory);
        if (!string.IsNullOrWhiteSpace(item.Title)) hints.Add(item.Title);
        return hints;
    }

    /// <summary>有没有配置自定义番号 JSON API（配了以后它对所有番号类型都生效）。</summary>
    private static async Task<bool> HasCustomCodeApiAsync(ISettingService settings, CancellationToken ct)
    {
        var resp = await settings.GetAsync(CodeSourceKeys.CustomApiUrl, ct);
        return resp.Code == 200 && !string.IsNullOrWhiteSpace(resp.Data?.Value);
    }

    [GeneratedRegex(@"^(movie|video|sample|index|main|title|cd\d?|part\d?|disc\d?)$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericFileNameRegex();

    /// <summary>单条刮削的结局：调用方（接口 / 批量循环）据此决定 HTTP 码与失败计数。</summary>
    private enum ScrapeOutcomeKind
    {
        /// <summary>已写入元数据。</summary>
        Success,
        /// <summary>provider 正常响应但没有匹配项。</summary>
        Unmatched,
        /// <summary>匹配到了、详情页却取不到（站点挡了 / 已下架）。</summary>
        NoDetail,
        /// <summary>番号源要求番号，但条目与文件名里都解析不出。</summary>
        NoCode,
        /// <summary>跳过刮削：番号按类型没有内置来源，或混合库未命中可刮削规则 / 命中 none 规则。</summary>
        Skipped,
        /// <summary>provider 未配置。</summary>
        NotConfigured,
        /// <summary>provider 名不存在。</summary>
        UnknownProvider,
        PrimaryManaged,
    }

    /// <summary>一条刮削结果（<see cref="Message"/> 直接作为接口错误文案 / 批量失败原因）。</summary>
    private readonly record struct ScrapeOutcome(ScrapeOutcomeKind Kind, string Message);

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> MatchItemAsync(long itemId, string providerId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || !DirectoryWork.IsDirectory(item)) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item)) return Resp<MediaItem>.Fail("permission denied", 403);
        if (string.IsNullOrWhiteSpace(providerId)) return Resp<MediaItem>.Fail("provider id is required", RespCodes.BadRequest);
        using var primaryLease = MediaLibraryLease.TryAcquire(_db, item.LibraryId);
        if (primaryLease == null || await PrimaryMetadataService.OwnedByPrimaryPipelineAsync(_db, item.Id, ct))
            return Resp<MediaItem>.Fail("primary_metadata_managed", 409);

        if (await _db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == item.LibraryId && p.Offline, ct))
            return Resp<MediaItem>.Fail("Offline library", RespCodes.BadRequest);
        var meta = await _provider.GetAsync(providerId, item.Type, await ResolveLanguageAsync(null, ct), ct);
        if (meta is null) return Resp<MediaItem>.Fail("metadata detail unavailable", 502);

        // 人工指定匹配属于明确的覆盖意图：即使条目已有 local 元数据也全量写入。
        // 人工匹配的置信度记 1（是用户确认过的），但字段所有权仍记为 provider ——
        // 之后若再做人工字段修正，会以 manual 覆盖它。
        _db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "manual_match" });
        item.Provenance = MediaProvenance.Manual;
        await ApplyCoreAsync(_db, _fs, _provider, _time, item, meta, overwrite: true, 1.0, ct);
        return Resp<MediaItem>.Ok(item);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> ApproveCandidateAsync(long itemId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaItem>.Fail("permission denied", 403);
        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null || !DirectoryWork.IsDirectory(item)) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        using var primaryLease = MediaLibraryLease.TryAcquire(_db, item.LibraryId);
        if (primaryLease == null || await PrimaryMetadataService.OwnedByPrimaryPipelineAsync(_db, item.Id, ct))
            return Resp<MediaItem>.Fail("primary_metadata_managed", 409);
        if (string.IsNullOrWhiteSpace(item.CandidateJson))
            return Resp<MediaItem>.Fail("no candidate to approve", RespCodes.BadRequest);

        MediaScrapeCandidate? candidate;
        try
        {
            candidate = JsonSerializer.Deserialize<MediaScrapeCandidate>(item.CandidateJson);
        }
        catch (JsonException)
        {
            candidate = null;
        }
        if (candidate is null) return Resp<MediaItem>.Fail("candidate is corrupted", RespCodes.BadRequest);

        var provider = _providers.FirstOrDefault(p =>
                string.Equals(p.Name, candidate.Provider, StringComparison.OrdinalIgnoreCase))
            ?? _codeProvider ?? _provider;

        // 人工确认即覆盖：字段所有权仍记 provider（后续人工修正可用 manual 覆盖它），
        // 置信度记 1（人确认过），并写回 NFO 与图片。
        item.CandidateJson = null;
        item.ScrapeIssue = null;
        item.Provenance = MediaProvenance.Manual;
        _db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "candidate_approved" });
        await ApplyCoreAsync(_db, _fs, provider, _time, item, candidate.Metadata, overwrite: true, 1.0, ct);
        return Resp<MediaItem>.Ok(item);
    }

    /// <inheritdoc />
    public async Task<Resp> ScrapeLibraryAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", 403);
        var library = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
        if (library is null) return Resp.Fail("library not found", RespCodes.NotFound);
        if (await _db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == libraryId && p.Offline, ct))
            return Resp.Fail("Offline library", RespCodes.BadRequest);
        // 开跑前按库类型检查真正会用的来源：Movie/TvShow 只看 TMDB，Code 只看番号链；
        // Mixed 先看有没有启用且非 none 的规则，再看规则涉及来源是否至少有一家可用。
        var tmdbReady = await _provider.IsConfiguredAsync(ct);
        var codeReady = _codeProvider is not null && await _codeProvider.IsConfiguredAsync(ct);
        var isMixed = library.Type == MediaLibraryType.Mixed;
        switch (library.Type)
        {
            case MediaLibraryType.Movie or MediaLibraryType.TvShow when !tmdbReady:
                return Resp.Fail(ProviderHint("tmdb"), RespCodes.BadRequest);
            case MediaLibraryType.Code when !codeReady:
                return Resp.Fail(ProviderHint("code"), RespCodes.BadRequest);
            case MediaLibraryType.Mixed:
            {
                var rules = library.ScrapeRules;
                if (!MixedScrapeRules.HasActiveRules(rules))
                    return Resp.Fail(
                        "mixed library scraping is disabled (configure at least one enabled tmdb/code scrape rule first)",
                        RespCodes.BadRequest);
                var needTmdb = rules.Any(r => r is { Enabled: true } && string.Equals(r.Provider, "tmdb", StringComparison.Ordinal));
                var needCode = rules.Any(r => r is { Enabled: true } && string.Equals(r.Provider, "code", StringComparison.Ordinal));
                if (!((needTmdb && tmdbReady) || (needCode && codeReady)))
                    return Resp.Fail(
                        "metadata provider for mixed scrape rules is not configured (set media_tmdb_api_key or enable a code source)",
                        RespCodes.BadRequest);
                break;
            }
        }

        int startPending;
        if (isMixed)
        {
            // SQL 表达不了自定义规则匹配，取出候选目录路径在内存里按规则数一遍（只取路径列，开销很小）。
            var pendingDirs = await _db.MediaItems.AsNoTracking()
                .Where(i => i.LibraryId == libraryId && i.Status == MediaItemStatus.Pending
                    && _db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled))
                .Select(i => i.DirectoryPath).ToListAsync(ct);
            startPending = pendingDirs.Count(dir => IsMixedScrapeTarget(library, dir));
        }
        else
        {
            startPending = await _db.MediaItems
                .CountAsync(i => i.LibraryId == libraryId && i.Status == MediaItemStatus.Pending
                    && _db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled), ct);
        }

        // 空批次早退：没有待刮削条目时启动一轮「什么都不做」的任务，界面会显示
        // 「已在刮削」却永远不动。管理台据此把按钮置灰，这里是服务端兜底。
        if (startPending == 0)
            return Resp.Fail("no pending items to scrape", RespCodes.BadRequest);

        // 守卫必须**同步**登记在返回之前：放到 Task.Run 里的话，两个并发请求都能通过。
        if (!_scrape.TryBegin(libraryId, startPending))
            return Resp.Fail("scrape already running", RespCodes.Conflict);

        var run = _scrape.Get(libraryId);
        long job;
        try { job = await MediaOperationRecovery.BeginAsync(_db, libraryId, "scrape", ct); }
        catch { _scrape.End(libraryId); throw; }

        // 后台批量刮削：每条之间留出间隔，避免触发 provider 频率限制。
        // provider 路由与单条刮削完全一致（ScrapeOneAsync 按库类型 / 混合库规则挑源）。
        _ = Task.Run(async () =>
        {
            // 本轮的中止令牌：管理员可通过 POST /libraries/{id}/scrape/cancel 停掉整批。
            var token = run?.Token ?? CancellationToken.None;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var sp = scope.ServiceProvider;
                var db = sp.GetRequiredService<OpenListDbContext>();
                var fs = sp.GetRequiredService<IFileSystemService>();
                // 多 provider 注册后单个解析会取到最后一个，必须按名挑。
                var providers = sp.GetServices<IMetadataProvider>().ToArray();
                var settings = sp.GetRequiredService<ISettingService>();

                var candidates = db.MediaItems
                    .Where(i => i.LibraryId == libraryId && i.Status == MediaItemStatus.Pending)
                    .Where(i => db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled))
                    .Where(i => db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled &&
                        f.Availability != MediaAvailability.Missing));
                async IAsyncEnumerable<MediaItem> Pending()
                {
                    long cursor = 0;
                    var remaining = MediaScrapeCoordinator.MaxBatch;
                    var end = await candidates.MaxAsync(i => (long?)i.Id, token) ?? 0;
                    while (cursor < end && remaining > 0)
                    {
                        var batch = await candidates.Where(i => i.Id > cursor && i.Id <= end)
                            .OrderBy(i => i.Id).Take(100).ToListAsync(token);
                        if (batch.Count == 0) yield break;
                        foreach (var candidate in batch)
                        {
                            token.ThrowIfCancellationRequested();
                            cursor = candidate.Id;
                            // 混合库只把命中可刮削规则的条目放进本批；未命中 / none 规则保持原样，不占批次名额。
                            if (!DirectoryWork.IsDirectory(candidate) || isMixed && !IsMixedScrapeTarget(library, DirectoryWork.Require(candidate).Path)) continue;
                            if (db.Entry(candidate).State == EntityState.Detached) db.Attach(candidate);
                            yield return candidate;
                            if (--remaining == 0) yield break;
                        }
                        await db.SaveChangesAsync(token);
                        db.ChangeTracker.Clear();
                    }
                }

                var language = library.MetadataLanguage;
                if (string.IsNullOrWhiteSpace(language))
                {
                    var langResp = await settings.GetAsync("media_metadata_language", token);
                    language = langResp.Code == 200 && !string.IsNullOrWhiteSpace(langResp.Data?.Value) ? langResp.Data!.Value : "zh-CN";
                }

                await foreach (var item in Pending())
                {
                    // 连续失败达到阈值就收工：API key 失效时每条都会抛，不熔断的话整批
                    // 会在 8 分钟里静默跑完，什么都没写，界面还以为在正常推进。
                    if (run is not null && run.ShouldAbort) break;
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        // provider 由 ScrapeOneAsync 按所属库类型与混合库自定义规则决定。
                        var outcome = await ScrapeOneAsync(
                            db, fs, providers, settings, _time, item, library, null, null, language,
                            overwrite: true, token);
                        if (outcome.Kind == ScrapeOutcomeKind.PrimaryManaged) { run?.RecordDone(); continue; }
                        item.ScrapeIssue = outcome.Kind switch
                        {
                            ScrapeOutcomeKind.Success => null,
                            ScrapeOutcomeKind.Unmatched => "unmatched",
                            ScrapeOutcomeKind.NoCode => "no_code",
                            ScrapeOutcomeKind.NotConfigured => "not_configured",
                            ScrapeOutcomeKind.Skipped => item.ScrapeIssue,
                            _ => "provider_error",
                        };
                        await db.SaveChangesAsync(token);
                        switch (outcome.Kind)
                        {
                            case ScrapeOutcomeKind.Success:
                            // provider 正常响应、只是没有匹配项 —— 这不算失败，
                            // 否则冷门库连撞 5 条不匹配就会被误伤熔断。
                            case ScrapeOutcomeKind.Unmatched:
                            // 按类型跳过的番号（没有内置来源）：不算失败，不推熔断。
                            case ScrapeOutcomeKind.Skipped:
                                run?.RecordSuccess();
                                break;
                            // 没配置不是站点错误，只留一条说明（保持 Pending，配好后重跑即可）。
                            case ScrapeOutcomeKind.NotConfigured:
                                run?.RecordNote(outcome.Message);
                                break;
                            default:
                                run?.RecordFailure(outcome.Message);
                                break;
                        }
                    }
                    // 取消不是失败：不记失败计数、不把它算进熔断。
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 单条失败不影响整批；条目保持 Pending 以便下次重试。
                        var reason = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                            ? "rate_limited" : "provider_error";
                        db.ChangeTracker.Clear();
                        await db.MediaItems.Where(i => i.Id == item.Id)
                            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ScrapeIssue, reason), token);
                        run?.RecordFailure(ex.Message);
                    }
                    // 混合库进度按「已处理条数」推进（库内未命中规则的 Pending 不在本批分母里，不能用差值推算）。
                    run?.RecordDone();
                    await Task.Delay(250, token);
                }
            }
            catch (OperationCanceledException)
            {
                // 管理员请求中止（或本轮被替换）：已刮削的条目都已落库，
                // 剩下的仍为 Pending —— 下次点「整库刮削」自然从断点继续。
            }
            catch (Exception ex)
            {
                run?.RecordFailure(ex.Message);
            }
            finally
            {
                // 无论如何都要摘掉守卫，否则这一库会永远停在「正在刮削」。
                await MediaOperationRecovery.FinishAsync(_scopeFactory, job,
                    run?.Cancelled == true ? "cancelled" : run?.Failed > 0 ? "failed" : "completed", run?.Error);
                _scrape.End(libraryId);
            }
        }, CancellationToken.None);

        return Resp.Ok();
    }

    /// <inheritdoc />
    public Task<Resp> CancelScrapeAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Task.FromResult(Resp.Fail("permission denied", 403));
        // 只校验「有没有在跑」：库已存在这一点由 ScrapeLibraryAsync 入口保证，
        // 取消动作本身只作用于内存里的运行态。
        return Task.FromResult(_scrape.Cancel(libraryId)
            ? Resp.Ok()
            : Resp.Fail("scrape not running", RespCodes.BadRequest));
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaScrapeStatus>>> ListScrapeTasksAsync(User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<MediaScrapeStatus>>.Fail("permission denied", 403);

        var libraries = await _db.MediaLibraries.AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);

        // 一次 GROUP BY 取全部库的三种状态计数，避免逐库查询。
        var counts = await _db.MediaItems.AsNoTracking()
            .GroupBy(i => new { i.LibraryId, i.Status })
            .Select(g => new { g.Key.LibraryId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);
        var byLibrary = counts.GroupBy(c => c.LibraryId).ToDictionary(g => g.Key, g => g.ToList());

        // 「待刮削」要扣掉全部文件都关闭了刮削开关的条目：否则管理台会显示还有待刮削，
        // 点「整库刮削」却得到 400（服务端只挑有启用文件的条目）。
        var scrapeablePending = await _db.MediaItems.AsNoTracking()
            .Where(i => i.Status == MediaItemStatus.Pending)
            .Where(i => _db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled))
            .GroupBy(i => i.LibraryId)
            .Select(g => new { LibraryId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var pendingByLibrary = scrapeablePending.ToDictionary(x => x.LibraryId, x => x.Count);

        var result = new List<MediaScrapeStatus>(libraries.Count);
        foreach (var lib in libraries)
        {
            // 有 manage_media 但 BasePath 受限的委派管理员只能看到自己管得到的库。
            if (!_libraries.CanSeeLibrary(user, lib)) continue;

            var rows = byLibrary.GetValueOrDefault(lib.Id) ?? [];
            int CountOf(MediaItemStatus status) => rows.Where(r => r.Status == status).Sum(r => r.Count);

            var pending = pendingByLibrary.GetValueOrDefault(lib.Id);
            var run = _scrape.Get(lib.Id);
            // 结束的一轮会保留记录（为了带上失败原因），所以「在跑」看的是 Running 而不是记录是否存在。
            var running = run?.Running == true;
            result.Add(new MediaScrapeStatus
            {
                LibraryId = lib.Id,
                LibraryName = lib.Name,
                Pending = pending,
                Unmatched = CountOf(MediaItemStatus.Unmatched),
                Matched = CountOf(MediaItemStatus.Matched),
                Running = running,
                // 批次数只在运行中有意义：结束后 pending 还会被别的路径改动，
                // 继续算差值会让进度在界面上倒着走。混合库分母是规则过滤后的本批条数，进度用已处理计数。
                BatchSize = running ? run!.BatchSize : 0,
                BatchDone = running
                    ? lib.Type == MediaLibraryType.Mixed ? Math.Min(run!.Done, run.BatchSize) : run!.DoneOf(pending)
                    : 0,
                Failed = run?.Failed ?? 0,
                Error = run?.Error,
                ScrapeDisabled = lib.Type == MediaLibraryType.Mixed && !MixedScrapeRules.HasActiveRules(lib.ScrapeRules),
            });
        }
        return Resp<List<MediaScrapeStatus>>.Ok(result);
    }

    /// <summary>混合库条目目录是否命中「启用且 provider 非 none」的刮削规则。</summary>
    private static bool IsMixedScrapeTarget(MediaLibrary library, string itemDirectoryPath)
        => MixedScrapeRules.IsScrapingRule(
            MixedScrapeRules.Match(library.ScrapeRules, library.Path, itemDirectoryPath));

    /// <inheritdoc />
    public async Task<Resp<List<MediaItemPersonCredit>>> ListItemCreditsAsync(long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<MediaItemPersonCredit>>.Fail("item not found", RespCodes.NotFound);
        // 私有库对游客按「不存在」处理（口径同 GetItemAsync）：演员表也是元数据。
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<List<MediaItemPersonCredit>>.Fail("item not found", RespCodes.NotFound);

        var rows = await (from r in _db.MediaItemPersons.AsNoTracking()
                          join p in _db.MediaPersons.AsNoTracking() on r.PersonId equals p.Id
                          where r.ItemId == itemId
                          orderby r.Order, r.Id
                          select new MediaItemPersonCredit
                          {
                              PersonId = p.Id,
                              Name = p.Name,
                              ProfilePath = _db.FilterContentDisplay ? null : p.ProfilePath,
                              Role = r.Role,
                              Character = r.Character,
                              Order = r.Order,
                          }).ToListAsync(ct);
        if(_db.FilterContentDisplay)
            foreach(var row in rows)row.ProfileAvailable=_db.ContentPersonArtworkEvidence.ContainsKey(row.PersonId);
        return Resp<List<MediaItemPersonCredit>>.Ok(rows);
    }

    /// <inheritdoc />
    public async Task<Resp<PersonAggregate>> GetPersonAsync(long personId, User user, CancellationToken ct = default)
    {
        // 旧 id 深链：沿用合并链解析到目标人物，作品列表也按目标 id 取。
        var person = await MediaPersonService.ResolveAsync(_db, personId, ct);
        if (person is null) return Resp<PersonAggregate>.Fail("person not found", RespCodes.NotFound);

        var rows = await (from r in _db.MediaItemPersons.AsNoTracking()
                          join i in _db.MediaItems.AsNoTracking() on r.ItemId equals i.Id
                          where r.PersonId == person.Id
                          orderby i.Year descending, i.Title
                          select new { Item = i, r.Role, r.Character }).ToListAsync(ct);

        // 人物页是匿名可看的：先取一次「可见库 id 集合」，再在内存里筛，避免逐行回表
        // （一个人可能挂着上百条条目，逐条问库就是上百次查询）。
        var visibleLibs = (await _libraries.ListAsync(user, ct)).Data?
            .Select(l => l.Id).ToHashSet() ?? [];
        var visible = rows
            .Where(x => visibleLibs.Contains(x.Item.LibraryId) && _libraries.CanSeeItem(user, x.Item))
            .Select(x => new PersonAggregateItem { Item = x.Item, Role = x.Role, Character = x.Character })
            .ToList();
        if(_db.FilterContentDisplay)
        {
            if(visible.Count==0||person.MergedIntoId!=null)
                return Resp<PersonAggregate>.Fail("person not found",RespCodes.NotFound);
            // Merged aliases and global image paths have no per-source evidence.
            person.ProfileAvailable=_db.ContentPersonArtworkEvidence.ContainsKey(person.Id);
            person.ProfilePath=null;
            person.AliasesJson=null;
            foreach(var entry in visible) MediaLibraryService.MaskUnauditedArt(_db,entry.Item);
        }
        return Resp<PersonAggregate>.Ok(new PersonAggregate { Person = person, Items = visible });
    }

    /// <summary>
    /// 元数据落库 + 落盘的核心实现（静态以便批量任务复用独立作用域）。
    /// <paramref name="overwrite"/> 为 false 时进入「只补缺」模式（NFO 双向化的另一半）：
    /// 元数据来源为 local（扫描期 NFO/图片识别）的条目只补空缺字段与缺失的演职员/图片，
    /// 不覆盖本地已有的信息；此时也不改写 MetadataProvider —— 本地元数据仍是事实来源，
    /// TMDB 只是补齐外部 id 与缺漏。
    /// </summary>
    private static async Task ApplyCoreAsync(
        OpenListDbContext db, IFileSystemService fs, IMetadataProvider provider, TimeProvider time,
        MediaItem item, MediaMetadata meta, bool overwrite, double? confidence, CancellationToken ct)
    {
        _ = DirectoryWork.Require(item); // before applying any legacy metadata or local sidecar writes
        bool Missing(string? s) => string.IsNullOrWhiteSpace(s);

        // 字段所有权：人工 > nfo > provider。低优先级来源不得改写高优先级来源写下的字段，
        // 否则一次整库刮削就会把用户在管理台手工修正的标题/年份打回原样。
        var source = provider.Name;
        var owners = new Dictionary<string, string>(MediaFieldOwners.Parse(item.FieldOwnersJson), StringComparer.Ordinal);
        bool CanWrite(string field) => MediaFieldOwners.CanWrite(owners, field, source);
        void Mark(string field)
        {
            if (MediaFieldOwners.CanWrite(owners, field, source)) owners[field] = source;
        }

        if (overwrite || Missing(item.Title))
        {
            if (!Missing(meta.Title) && CanWrite("title"))
            {
                item.Title = meta.Title;
                Mark("title");
            }
        }
        if (overwrite || Missing(item.OriginalTitle))
        {
            if (!Missing(meta.OriginalTitle) && CanWrite("original_title"))
            {
                item.OriginalTitle = meta.OriginalTitle;
                Mark("original_title");
            }
        }
        if (overwrite || Missing(item.Overview))
        {
            if (!Missing(meta.Overview) && CanWrite("overview"))
            {
                item.Overview = meta.Overview;
                Mark("overview");
            }
        }
        if ((overwrite || item.Rating is null) && meta.Rating is not null && CanWrite("rating"))
        {
            item.Rating = meta.Rating;
            Mark("rating");
        }
        if ((overwrite || item.Genres.Count == 0) && meta.Genres.Count > 0 && CanWrite("genres"))
        {
            item.SetGenres(meta.Genres);
            Mark("genres");
        }
        if (item.Year is null && meta.Year is not null && CanWrite("year"))
        {
            item.Year = meta.Year;
            Mark("year");
        }

        if (string.Equals(source, "code", StringComparison.OrdinalIgnoreCase))
        {
            // 番号 provider：meta.Id 是番号本体，写入 Code 而不是 TmdbId；
            // 片商/系列也只由该 provider 维护（TMDB 结果不含这两个字段，不触碰既有关联）。
            if ((overwrite || Missing(item.Code)) && CanWrite("code"))
            {
                item.Code = meta.Id;
                Mark("code");
            }
            var now = time.GetUtcNow();
            if ((overwrite || item.StudioId is null) && !string.IsNullOrWhiteSpace(meta.Studio) && CanWrite("studio"))
            {
                item.StudioId = await MediaTaxonomySync.ResolveStudioAsync(db, now, meta.Studio, ct);
                Mark("studio");
            }
            if ((overwrite || item.SeriesId is null) && !string.IsNullOrWhiteSpace(meta.Series) && CanWrite("series"))
            {
                item.SeriesId = await MediaTaxonomySync.ResolveSeriesAsync(db, now, meta.Series, ct);
                Mark("series");
            }
        }
        else if (CanWrite("tmdb_id"))
        {
            item.TmdbId = meta.Id;
            Mark("tmdb_id");
        }

        item.ScrapeIssue = null;
        item.Status = MediaItemStatus.Matched;
        if (overwrite) item.MetadataProvider = source;
        if (confidence is not null) item.MatchConfidence = Math.Clamp(confidence.Value, 0, 1);
        item.UpdatedAt = time.GetUtcNow();

        var dir = NfoDirectory(item);

        // 图片：先下载到内存，写回成功后才记录路径；只补缺模式下本地已有图片则跳过下载。
        if ((overwrite || Missing(item.PosterPath)) && CanWrite("poster_path")
            && !string.IsNullOrWhiteSpace(meta.PosterPath))
        {
            var bytes = await provider.GetImageAsync(meta.PosterPath, ct);
            if (bytes is not null && await WriteFileAsync(fs, dir + "/poster.jpg", bytes, ct))
            {
                item.PosterPath = dir + "/poster.jpg";
                Mark("poster_path");
            }
        }
        if ((overwrite || Missing(item.BackdropPath)) && CanWrite("backdrop_path")
            && !string.IsNullOrWhiteSpace(meta.BackdropPath))
        {
            var bytes = await provider.GetImageAsync(meta.BackdropPath, ct);
            if (bytes is not null && await WriteFileAsync(fs, dir + "/fanart.jpg", bytes, ct))
            {
                item.BackdropPath = dir + "/fanart.jpg";
                Mark("backdrop_path");
            }
        }

        if (CanWrite("persons"))
        {
            await UpsertPersonsAsync(db, time, item, meta, overwrite, ct);
            Mark("persons");
        }
        item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
        // 覆盖模式直接写回；只补缺模式条目可能自带手写 NFO（local 事实来源），
        // 仅当目标 NFO 不存在时才补写，避免抹掉用户的本地数据。
        if (overwrite || !await NfoExistsAsync(fs, item, dir, ct))
            await WriteNfoAsync(fs, item, meta, dir, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>检查条目目标位置的 NFO 是否已存在（maxBytes=1 的探测读取：存在但超限返回 BadRequest）。</summary>
    private static async Task<bool> NfoExistsAsync(IFileSystemService fs, MediaItem item, string dir, CancellationToken ct)
    {
        var read = await fs.ReadFileAsync(dir + "/" + NfoFileName(item) + ".nfo", maxBytes: 1, WriterUser, ct);
        return read.Code is RespCodes.Ok or RespCodes.BadRequest;
    }

    /// <summary>写入 Kodi 兼容 NFO（电影用 movie，剧集用 tvshow）。</summary>
    private static async Task WriteNfoAsync(IFileSystemService fs, MediaItem item, MediaMetadata meta, string dir, CancellationToken ct)
    {
        var root = new XElement(item.Type == MediaLibraryType.TvShow ? "tvshow" : "movie");
        root.Add(new XElement("title", item.Title));
        if (!string.IsNullOrWhiteSpace(item.OriginalTitle)) root.Add(new XElement("originaltitle", item.OriginalTitle));
        if (item.Year is not null) root.Add(new XElement("year", item.Year));
        if (!string.IsNullOrWhiteSpace(item.Overview)) root.Add(new XElement("plot", item.Overview));
        if (item.Rating is not null) root.Add(new XElement("rating", item.Rating.Value.ToString("0.0")));
        foreach (var g in meta.Genres) root.Add(new XElement("genre", g));
        // uniqueid 的 type 跟随来源：code provider 写 type=code（番号本体）。
        var idType = string.Equals(item.MetadataProvider, "code", StringComparison.OrdinalIgnoreCase) ? "code" : "tmdb";
        root.Add(new XElement("uniqueid", new XAttribute("type", idType), new XAttribute("default", "true"), meta.Id));
        // 番号域的片商/系列随 NFO 落盘：Kodi/Jellyfin 认 <studio> 与 <set>。
        if (!string.IsNullOrWhiteSpace(meta.Studio)) root.Add(new XElement("studio", meta.Studio));
        if (!string.IsNullOrWhiteSpace(meta.Series)) root.Add(new XElement("set", meta.Series));

        foreach (var d in meta.Persons.Where(p => p.Role == "director")) root.Add(new XElement("director", d.Name));
        foreach (var c in meta.Persons.Where(p => p.Role == "creator")) root.Add(new XElement("showtitle", c.Name));
        // Kodi 的 actor 为多个独立节点，逐个追加。
        foreach (var a in meta.Persons.Where(p => p.Role == "actor"))
        {
            var actor = new XElement("actor", new XElement("name", a.Name), new XElement("order", a.Order));
            if (!string.IsNullOrWhiteSpace(a.Character)) actor.Add(new XElement("role", a.Character));
            // 头像只写文件名（外链原样）：NFO 要能拿到别的机器上用，写绝对 VFS 路径
            // 会把文件绑死在这台服务器的挂载布局上（见 MediaPersonImage）。
            var thumb = MediaPersonImage.ToNfoValue(a.ProfilePath);
            if (thumb is not null) actor.Add(new XElement("thumb", thumb));
            root.Add(actor);
        }

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
        var bytes = Encoding.UTF8.GetBytes(doc.Declaration + Environment.NewLine + doc);
        await WriteFileAsync(fs, dir + "/" + NfoFileName(item) + ".nfo", bytes, ct);
    }

    /// <summary>写文件到 VFS；失败返回 false（元数据仍保留在数据库）。</summary>
    private static async Task<bool> WriteFileAsync(IFileSystemService fs, string path, byte[] bytes, CancellationToken ct)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var resp = await fs.PutStreamAsync(path, ms, WriterUser, ct);
            return resp.Code == 200;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>条目对应的目录（若条目键是库根散文件，则取其所在目录）。</summary>
    private static string NfoDirectory(MediaItem item)
    {
        var dir = DirectoryWork.Require(item).Path;
        var ext = Path.GetExtension(dir);
        if (!string.IsNullOrEmpty(ext) && VideoExtensions.Contains(ext))
            return dir[..dir.LastIndexOf('/')];
        return dir;
    }

    /// <summary>NFO 文件名：使用条目目录名（Jellyfin/Kodi 均识别 &lt;目录名&gt;.nfo）；散文件用文件名。</summary>
    private static string NfoFileName(MediaItem item)
    {
        var dir = DirectoryWork.Require(item).Path;
        var ext = Path.GetExtension(dir);
        var name = !string.IsNullOrEmpty(ext) && VideoExtensions.Contains(ext)
            ? Path.GetFileNameWithoutExtension(dir)
            : dir[(dir.LastIndexOf('/') + 1)..];
        var clean = new string(name.Where(c => !MediaExternal.IsInvalidNameChar(c)).ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "movie" : clean;
    }

    /// <summary>写入创作者关联：覆盖模式重建名单；只补缺模式在条目已有任何关联时跳过。</summary>
    private static async Task UpsertPersonsAsync(
        OpenListDbContext db, TimeProvider time, MediaItem item, MediaMetadata meta, bool overwrite, CancellationToken ct)
    {
        if (!overwrite)
        {
            var hasLinks = await db.MediaItemPersons.AnyAsync(r => r.ItemId == item.Id, ct);
            if (hasLinks) return;
        }
        await MediaPersonSync.ReplaceAsync(db, time, item.Id,
            meta.Persons.Select(p => new MediaPersonSync.Entry(
                p.Name, p.ProviderId, p.Role, p.Character, p.ProfilePath, p.Order)), ct);
    }

    /// <summary>扫描器与服务共用的视频扩展名集合（判定条目键是否为散文件）。</summary>
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".ts",
        ".m2ts", ".mpg", ".mpeg", ".rmvb", ".rm", ".3gp", ".vob", ".iso", ".strm",
    };

    /// <summary>
    /// 选择最佳匹配：标题归一化后完全相等优先，其次年份匹配，最后取首个结果。
    /// 检索词显式传入 —— 点名刮某个文件时它来自文件名，而不是条目标题。
    /// </summary>
    private static MetadataSearchResult? PickBest(string title, int? year, List<MetadataSearchResult> results)
    {
        if (results.Count == 0) return null;
        var target = Normalize(title);
        var exact = results.Where(r => Normalize(r.Title) == target).ToList();
        if (exact.Count > 0)
        {
            if (year is not null)
            {
                var yearMatch = exact.FirstOrDefault(r => r.Year is not null && Math.Abs(r.Year.Value - year.Value) <= 1);
                if (yearMatch is not null) return yearMatch;
            }
            return exact[0];
        }
        if (year is not null)
        {
            var yearMatch = results.FirstOrDefault(r => r.Year is not null && Math.Abs(r.Year.Value - year.Value) <= 1);
            if (yearMatch is not null) return yearMatch;
        }
        return results[0];
    }

    /// <summary>标题归一化：去标点、空白、大小写，便于宽松比较。</summary>
    private static string Normalize(string s)
        => NonWordRegex().Replace(s.ToLowerInvariant(), string.Empty);

    /// <summary>
    /// 标题相似度（0–1）：归一化后完全相等为 1，否则用编辑距离比例。
    /// 用于写入 <c>MediaItem.MatchConfidence</c>，管理台据此挑出「低置信度、需要人工复核」的条目。
    /// </summary>
    private static double TitleSimilarity(string? left, string? right)
    {
        var a = Normalize(left ?? string.Empty);
        var b = Normalize(right ?? string.Empty);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (string.Equals(a, b, StringComparison.Ordinal)) return 1;

        var max = Math.Max(a.Length, b.Length);
        var distance = Levenshtein(a, b);
        return Math.Clamp(1d - (double)distance / max, 0, 1);
    }

    /// <summary>标准 Levenshtein 距离（标题一般不长的，O(n*m) 足够）。</summary>
    private static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>解析刮削语言：库级优先，其次全局设置，默认 zh-CN。</summary>
    private Task<string> ResolveLanguageAsync(MediaLibrary? library, CancellationToken ct)
        => ResolveLanguageAsync(_settings, library, ct);

    /// <summary>同上，但显式接收设置服务 —— 后台批次在自己的作用域里拿的是另一个实例。</summary>
    private static async Task<string> ResolveLanguageAsync(
        ISettingService settings, MediaLibrary? library, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(library?.MetadataLanguage)) return library.MetadataLanguage!;
        var resp = await settings.GetAsync("media_metadata_language", ct);
        var value = resp.Code == 200 ? resp.Data?.Value : null;
        return string.IsNullOrWhiteSpace(value) ? "zh-CN" : value;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]")]
    private static partial Regex NonWordRegex();
}
