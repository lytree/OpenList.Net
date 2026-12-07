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
        _provider = all.FirstOrDefault(p => string.Equals(p.Name, "tmdb", StringComparison.OrdinalIgnoreCase)) ?? all[0];
        _codeProvider = all.FirstOrDefault(p => string.Equals(p.Name, "code", StringComparison.OrdinalIgnoreCase));
        _settings = settings;
        _scopeFactory = scopeFactory;
        _scrape = scrape;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> ScrapeItemAsync(long itemId, User user, string? providerName = null, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item)) return Resp<MediaItem>.Fail("permission denied", 403);

        var library = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == item.LibraryId, ct);
        if (library is null) return Resp<MediaItem>.Fail("library not found", RespCodes.NotFound);

        // 文件级「参与刮削」开关：全部关闭时这条不进入刮削（人工匹配 match 仍可用，
        // 那是显式覆盖意图，不受自动刮削的开关约束）。
        if (!await _db.MediaFiles.AnyAsync(f => f.ItemId == itemId && f.ScrapeEnabled, ct))
            return Resp<MediaItem>.Fail("scraping is disabled for all files of this item", RespCodes.BadRequest);

        var provider = await PickProviderAsync(item, providerName, ct);
        if (provider is null)
            return Resp<MediaItem>.Fail($"unknown metadata provider '{providerName}'", RespCodes.BadRequest);
        if (!await provider.IsConfiguredAsync(ct))
        {
            var hint = string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase)
                ? $"metadata provider 'code' is not configured (enable a source in {CodeSourceKeys.Enabled})"
                : "metadata provider is not configured (set media_tmdb_api_key)";
            return Resp<MediaItem>.Fail(hint, RespCodes.BadRequest);
        }

        var language = await ResolveLanguageAsync(library, ct);

        // code provider 没有"搜索候选"：番号即 id —— 条目已有番号直接用，
        // 否则从条目路径/标题里现场解析。
        string? providerId;
        if (string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase))
        {
            providerId = item.Code ?? MediaNaming.ExtractCode(item.DirectoryPath) ?? MediaNaming.ExtractCode(item.Title);
            if (providerId is null)
            {
                item.Status = MediaItemStatus.Unmatched;
                item.UpdatedAt = _time.GetUtcNow();
                await _db.SaveChangesAsync(ct);
                return Resp<MediaItem>.Fail("no code found for item", RespCodes.NotFound);
            }
        }
        else
        {
            var results = await provider.SearchAsync(item.Title, item.Year, item.Type, language, ct);
            var best = PickBest(item, results);
            if (best is null)
            {
                item.Status = MediaItemStatus.Unmatched;
                item.UpdatedAt = _time.GetUtcNow();
                await _db.SaveChangesAsync(ct);
                return Resp<MediaItem>.Fail("no metadata match found", RespCodes.NotFound);
            }
            providerId = best.Id;
        }

        var meta = await provider.GetAsync(providerId, item.Type, language, ct);
        if (meta is null)
        {
            // 番号域的「查不到」几乎都不是网络抖动：要么站上没有，要么这家站把详情页锁了。
            // 把可操作的原因带回前端，比一句 502 metadata detail unavailable 有用得多。
            if (string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase))
            {
                var hint = CodeClassifier.Classify(providerId) == CodeKind.Fc2
                    ? $"no metadata found for {providerId} (JavDB serves FC2 details only to signed-in users; set {CodeSourceKeys.Cookie(JavDbSource.SourceName)} to scrape the full page)"
                    : $"no metadata found for {providerId}";
                return Resp<MediaItem>.Fail(hint, 502);
            }
            return Resp<MediaItem>.Fail("metadata detail unavailable", 502);
        }

        // 番号来源链会把「几家来源说的一致」算成置信度放进 meta.Confidence；
        // 没表态时（TMDB）仍按标题相似度，code 单源的老口径 1.0 只作最后兜底。
        var confidence = meta.Confidence
            ?? (string.Equals(provider.Name, "code", StringComparison.OrdinalIgnoreCase)
                ? 1.0
                : TitleSimilarity(item.Title, meta.Title));
        await ApplyAsync(item, meta, provider, confidence, ct);
        return Resp<MediaItem>.Ok(item);
    }

    /// <summary>
    /// 选择刮削 provider：显式指定优先（未知名字返回 null）；省略时若条目已有番号
    /// 且 code provider 已配置则走 code，否则走默认（TMDB）。
    /// </summary>
    private async Task<IMetadataProvider?> PickProviderAsync(MediaItem item, string? providerName, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(providerName))
            return string.Equals(providerName, "code", StringComparison.OrdinalIgnoreCase) ? _codeProvider
                : string.Equals(providerName, _provider.Name, StringComparison.OrdinalIgnoreCase) ? _provider
                : null;
        if (_codeProvider is not null && !string.IsNullOrWhiteSpace(item.Code) && await _codeProvider.IsConfiguredAsync(ct))
            return _codeProvider;
        return _provider;
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> MatchItemAsync(long itemId, string providerId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item)) return Resp<MediaItem>.Fail("permission denied", 403);
        if (string.IsNullOrWhiteSpace(providerId)) return Resp<MediaItem>.Fail("provider id is required", RespCodes.BadRequest);

        var meta = await _provider.GetAsync(providerId, item.Type, await ResolveLanguageAsync(null, ct), ct);
        if (meta is null) return Resp<MediaItem>.Fail("metadata detail unavailable", 502);

        // 人工指定匹配属于明确的覆盖意图：即使条目已有 local 元数据也全量写入。
        // 人工匹配的置信度记 1（是用户确认过的），但字段所有权仍记为 provider ——
        // 之后若再做人工字段修正，会以 manual 覆盖它。
        await ApplyCoreAsync(_db, _fs, _provider, _time, item, meta, overwrite: true, 1.0, ct);
        return Resp<MediaItem>.Ok(item);
    }

    /// <inheritdoc />
    public async Task<Resp> ScrapeLibraryAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", 403);
        var library = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
        if (library is null) return Resp.Fail("library not found", RespCodes.NotFound);
        // 番号库不需要 TMDB key：只要任意一个 provider 能用就允许开跑，
        // 具体哪条走哪家由循环里的 per-item 选择决定。
        var tmdbReady = await _provider.IsConfiguredAsync(ct);
        var codeReady = _codeProvider is not null && await _codeProvider.IsConfiguredAsync(ct);
        if (!tmdbReady && !codeReady)
            return Resp.Fail(
                "metadata provider is not configured (set media_tmdb_api_key or enable a code source)",
                RespCodes.BadRequest);

        var startPending = await _db.MediaItems
            .CountAsync(i => i.LibraryId == libraryId && i.Status == MediaItemStatus.Pending
                && _db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled), ct);

        // 空批次早退：没有待刮削条目时启动一轮「什么都不做」的任务，界面会显示
        // 「已在刮削」却永远不动。管理台据此把按钮置灰，这里是服务端兜底。
        if (startPending == 0)
            return Resp.Fail("no pending items to scrape", RespCodes.BadRequest);

        // 守卫必须**同步**登记在返回之前：放到 Task.Run 里的话，两个并发请求都能通过。
        if (!_scrape.TryBegin(libraryId, startPending))
            return Resp.Fail("scrape already running", RespCodes.Conflict);

        var run = _scrape.Get(libraryId);

        // 后台批量刮削：每条之间留出间隔，避免触发 provider 频率限制。
        // provider 按条目挑：有条目番号且番号来源可用 → code（单条刮削同款规则），
        // 其余走默认 TMDB。此前整批固定走 TMDB，番号库（FC2 / 有码）永远匹配不到、
        // 50 条一口气全被标成 Unmatched，看起来就像「FC2 刮削失败」。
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
                var provider = providers.FirstOrDefault(p => string.Equals(p.Name, "tmdb", StringComparison.OrdinalIgnoreCase))
                    ?? providers[0];
                var codeProvider = providers.FirstOrDefault(p => string.Equals(p.Name, "code", StringComparison.OrdinalIgnoreCase));
                var codeReady = codeProvider is not null && await codeProvider.IsConfiguredAsync(token);
                var tmdbReady = await provider.IsConfiguredAsync(token);
                var settings = sp.GetRequiredService<ISettingService>();

                var pending = await db.MediaItems
                    .Where(i => i.LibraryId == libraryId && i.Status == MediaItemStatus.Pending)
                    .Where(i => db.MediaFiles.Any(f => f.ItemId == i.Id && f.ScrapeEnabled))
                    .OrderBy(i => i.Id)
                    .Take(MediaScrapeCoordinator.MaxBatch)
                    .ToListAsync(token);

                var language = library.MetadataLanguage;
                if (string.IsNullOrWhiteSpace(language))
                {
                    var langResp = await settings.GetAsync("media_metadata_language", token);
                    language = langResp.Code == 200 && !string.IsNullOrWhiteSpace(langResp.Data?.Value) ? langResp.Data!.Value : "zh-CN";
                }

                foreach (var item in pending)
                {
                    // 连续失败达到阈值就收工：API key 失效时每条都会抛，不熔断的话整批
                    // 会在 8 分钟里静默跑完，什么都没写，界面还以为在正常推进。
                    if (run is not null && run.ShouldAbort) break;
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        // 番号条目：番号即 provider id，没有「候选列表」这一步。
                        if (codeReady && !string.IsNullOrWhiteSpace(item.Code))
                        {
                            var codeMeta = await codeProvider!.GetAsync(item.Code!, item.Type, language, token);
                            if (codeMeta is null)
                            {
                                // 不标 Unmatched、保持 Pending：站方挡掉（登录墙 / 配额 / 出口网络）
                                // 是能恢复的，连续失败触发熔断后任务状态里会带出原因。
                                run?.RecordFailure($"code sources returned no result for {item.Code}");
                            }
                            else
                            {
                                await ApplyCoreAsync(db, fs, codeProvider!, _time, item, codeMeta,
                                    overwrite: true, codeMeta.Confidence, token);
                                run?.RecordSuccess();
                            }
                            await Task.Delay(250, token);
                            continue;
                        }

                        // 剩下的只能走 TMDB：没配 key 就跳过（保持 Pending，配好后重跑即可），
                        // 只留一条说明，不把「没配置」也算成失败。
                        if (!tmdbReady)
                        {
                            run?.RecordNote("metadata provider is not configured (set media_tmdb_api_key); items without a code were skipped");
                            await Task.Delay(250, token);
                            continue;
                        }

                        var results = await provider.SearchAsync(item.Title, item.Year, item.Type, language, token);
                        var best = PickBest(item, results);
                        if (best is null)
                        {
                            // provider 正常响应、只是没有匹配项 —— 这不算失败，
                            // 否则冷门库连撞 5 条不匹配就会被误伤熔断。
                            item.Status = MediaItemStatus.Unmatched;
                            await db.SaveChangesAsync(token);
                            run?.RecordSuccess();
                            await Task.Delay(250, token);
                            continue;
                        }
                        var meta = await provider.GetAsync(best.Id, item.Type, language, token);
                        if (meta is null)
                        {
                            run?.RecordFailure($"provider returned no detail for {best.Id}");
                            await Task.Delay(250, token);
                            continue;
                        }

                        // 批量刮削只挑 Pending 条目（local 条目已是 Matched 不会进来），按覆盖处理。
                        await ApplyCoreAsync(db, fs, provider, _time, item, meta, overwrite: true,
                            TitleSimilarity(item.Title, best.Title), token);
                        run?.RecordSuccess();
                    }
                    // 取消不是失败：不记失败计数、不把它算进熔断。
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 单条失败不影响整批；条目保持 Pending 以便下次重试。
                        run?.RecordFailure(ex.Message);
                    }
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
                // 继续算差值会让进度在界面上倒着走。
                BatchSize = running ? run!.BatchSize : 0,
                BatchDone = running ? run!.DoneOf(pending) : 0,
                Failed = run?.Failed ?? 0,
                Error = run?.Error,
            });
        }
        return Resp<List<MediaScrapeStatus>>.Ok(result);
    }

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
                              ProfilePath = p.ProfilePath,
                              Role = r.Role,
                              Character = r.Character,
                              Order = r.Order,
                          }).ToListAsync(ct);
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
        return Resp<PersonAggregate>.Ok(new PersonAggregate { Person = person, Items = visible });
    }

    /// <summary>把元数据写入条目、创作者关联与磁盘（NFO/图片）。</summary>
    private async Task ApplyAsync(
        MediaItem item, MediaMetadata meta, IMetadataProvider provider, double confidence, CancellationToken ct)
        => await ApplyCoreAsync(_db, _fs, provider, _time, item, meta,
            overwrite: !string.Equals(item.MetadataProvider, "local", StringComparison.OrdinalIgnoreCase),
            confidence, ct);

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
        var dir = item.DirectoryPath;
        var ext = Path.GetExtension(dir);
        if (!string.IsNullOrEmpty(ext) && VideoExtensions.Contains(ext))
            return dir[..dir.LastIndexOf('/')];
        return dir;
    }

    /// <summary>NFO 文件名：使用条目目录名（Jellyfin/Kodi 均识别 &lt;目录名&gt;.nfo）；散文件用文件名。</summary>
    private static string NfoFileName(MediaItem item)
    {
        var dir = item.DirectoryPath;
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

    /// <summary>选择最佳匹配：标题归一化后完全相等优先，其次年份匹配，最后取首个结果。</summary>
    private static MetadataSearchResult? PickBest(MediaItem item, List<MetadataSearchResult> results)
    {
        if (results.Count == 0) return null;
        var target = Normalize(item.Title);
        var exact = results.Where(r => Normalize(r.Title) == target).ToList();
        if (exact.Count > 0)
        {
            if (item.Year is not null)
            {
                var yearMatch = exact.FirstOrDefault(r => r.Year is not null && Math.Abs(r.Year.Value - item.Year.Value) <= 1);
                if (yearMatch is not null) return yearMatch;
            }
            return exact[0];
        }
        if (item.Year is not null)
        {
            var yearMatch = results.FirstOrDefault(r => r.Year is not null && Math.Abs(r.Year.Value - item.Year.Value) <= 1);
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
    private async Task<string> ResolveLanguageAsync(MediaLibrary? library, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(library?.MetadataLanguage)) return library.MetadataLanguage!;
        var resp = await _settings.GetAsync("media_metadata_language", ct);
        var value = resp.Code == 200 ? resp.Data?.Value : null;
        return string.IsNullOrWhiteSpace(value) ? "zh-CN" : value;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]")]
    private static partial Regex NonWordRegex();
}
