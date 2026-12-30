# 媒体库四种类型的刮削逻辑

> 状态：**现行**（2026-12-30）。对应代码：`MediaLibraryType`、`MediaNaming.ResolveItemType`、
> `MediaMetadataService.PickProviderAsync / ScrapeOneAsync / ApplyCoreAsync`、`CodeSourceChain`。
> 面向使用者的操作步骤见 [media-library-guide.md](media-library-guide.md)；
> 番号来源链的站点清单与实现细节见 [code-source-chain.md](code-source-chain.md)。

## 0. 一句话

库类型决定**条目类型**与**默认刮削路线**：

- **电影 / 剧集**：默认走 TMDB；条目能解析出番号且番号来源可用时，自动改走番号来源链。
- **番号**：恒走番号来源链，不退回 TMDB。
- **混合**：扫描时按目录逐个判定条目是电影还是剧集，之后各走各的路线。

---

## 1. 四种类型总表

| 库类型 | 枚举值 | 扫描后的条目类型 | 自动刮削路线 | NFO 根元素 | Jellyfin 集合类型 |
|---|---|---|---|---|---|
| 电影 `Movie` | 0 | `Movie` | 有番号且番号源可用 → 番号链；否则 TMDB `movie` | `<movie>` | `movies` |
| 剧集 `TvShow` | 1 | `TvShow` | 有番号且番号源可用 → 番号链；否则 TMDB `tv` | `<tvshow>` | `tvshows` |
| 混合 `Mixed` | 2 | 逐目录判定：`TvShow` / `Movie` | 同电影 / 剧集（按判定后的条目类型） | 随条目类型 | `mixed` |
| 番号 `Code` | 3 | `Code` | **恒走番号链**，解析不出番号直接记未匹配，不退回 TMDB | `<movie>` | `movies` |

补充说明：

- 条目类型在**扫描时**写入 `MediaItem.Type`；之后修改媒体库类型**不会**回改已有条目的类型，需要重新扫描或由剧集目录归类调整。
- 番号库条目在 Jellyfin / Emby 兼容层按电影形态返回（`IncludeItemTypes=Movie` 时一并包含番号条目）。
- 任何库类型都可用单条刮削弹窗**显式指定**来源（`tmdb` / `code`），显式指定优先于自动规则。

---

## 2. 条目类型如何决定（扫描阶段）

入口：`MediaNaming.ResolveItemType(libraryType, rootPath, itemDir)`。

1. **非混合库**：条目类型 = 库类型（电影库 → `Movie`，剧集库 → `TvShow`，番号库 → `Code`），目录名不参与判定。
2. **混合库**：条目目录路径含 `Season N` / `第x季` / `S01` 特征（正则 `(?i)(season\s*\d+|第\s*[0-9一二三四五六七八九十]+\s*季|s\d{1,2})`）→ `TvShow`；否则 `Movie`。
3. **剧集目录归类**（媒体库行「剧集目录」，`SeriesFolders`）：人工把某剧名目录及其季目录合并为一部剧，归入目录的条目类型强制为 `TvShow`；撤销后恢复原类型。

条目类型后续影响：

- TMDB 请求走 `movie` 还是 `tv` 接口（`TmdbMetadataProvider` 按 `type == TvShow` 判断）；
- NFO 写回用 `<movie>` 还是 `<tvshow>`；
- 前端作品详情的「类型」展示、Jellyfin 卡片类型（`Series` / `Movie`）；
- **不影响**番号链的路由：番号路由由番号形态（`CodeKind`）决定，与条目类型无关。

---

## 3. 刮削入口与 provider 选择

### 3.1 入口一览

| 入口 | 接口 | 说明 |
|---|---|---|
| 单条刮削 | `POST /api/media/items/{id}/scrape?provider=` | 对单个条目重刮；`provider` 省略为自动 |
| 按文件刮削 | `POST /api/media/items/{id}/files/{fileId}/scrape/run?provider=` | 只按该**文件名**解析线索，结果仍写回整个条目 |
| 选中批量 | `POST /api/media/items/scrape` | 后台执行，单批最多 200 条，不看当前状态（明确重刮） |
| 整库刮削 | `POST /api/media/manage/library/libraries/{id}/scrape` | 只处理 `Pending` 且存在可用、启用刮削文件的条目；每轮最多 2000 条，每条间隔 250 ms |
| 手动匹配 | `POST /api/media/items/{id}/match?provider_id=` | 人工指定 TMDB id，直接取详情并全量覆盖写回（置信度记 1） |
| 通过候选 | `POST /api/media/manage/review/items/{id}/approve` | 把番号候选快照正式写库（置信度记 1） |
| 人工修正 | `POST /api/media/manage/review/items/{id}/correct` | 改标题 / 年份 / 评分 / 简介，字段所有权记为 `manual` |

可用来源列表：`GET /api/media/scrape/providers`（`tmdb` 在前、`code` 在后，带 `configured` 与当前启用的番号站点 `sites`）。

### 3.2 provider 选择规则（`PickProviderAsync`）

```
有显式 provider 参数?
├─ "code" → code provider（无论条目类型、能否解析番号）
├─ "tmdb" → tmdb provider（即使条目能解析出番号也走 TMDB）
└─ 其他   → 未知来源（400）

自动（未指定 provider）:
1. 条目类型 == Code（番号库）        → code provider（即使解析不出番号）
2. 能解析出番号 且 code 已配置/可用   → code provider
3. 其他                               → tmdb provider
```

- **能解析出番号**：`CodeForSearch(item, file)` 非空。顺序：被点名文件的文件名 → `item.Code` → 条目目录名 → 条目标题（`MediaNaming.ExtractCode`，支持括号番号、FC2、日期式无码番号 `112312_478`、普通字母数字番号）。
- **code 可用**：`CodeMetadataProvider.IsConfiguredAsync` = 至少有一个「已启用且可用」的内置来源或已配置自定义 JSON API（`CodeSourceChain.ActiveSourceNamesAsync`）。
- **前置条件**：
  - 库勾选「禁用在线元数据匹配」（`LibraryProfile.Offline`）→ 返回 `Offline library`（400）；
  - 条目下所有文件都关闭「参与刮削」→ 整条自动刮削被拒（400，`scraping is disabled for all files of this item`）；点名某个文件或人工匹配不受此限；
  - provider 未配置 → `NotConfigured`（400），提示配置 TMDB Key 或启用番号来源。

---

## 4. 四种类型的刮削流程

### 4.1 电影（`Movie`）

1. **检索线索** `SearchHint`：默认用条目 `Title` / `Year`；点名文件时优先按文件名解析标题与年份，但 `1.mkv` / `movie.mkv` / `sample.mkv` 这类通用名退回条目信息。
2. **TMDB 搜索**：`GET /search/movie?query=&year=&language=`；`language` 取库级「元数据语言」，留空取全局 `media_metadata_language`（默认 `zh-CN`）。
3. **挑选最佳结果** `PickBest`：归一化标题（去标点、空白、小写）完全相等优先，其中年份相差 ≤1 的优先；否则取年份相差 ≤1 的首个；再否则取首个结果。无结果 → `Unmatched`。
4. **取详情**：`GET /movie/{id}?append_to_response=credits&language=`；取不到 → `NoDetail`（502）。
5. **置信度**：TMDB 不返回置信度，按 `TitleSimilarity(检索标题, 详情标题)` 计算——归一化后相等为 1，否则 `1 - 编辑距离 / 最长长度`（0–1）。
6. **写回**：标题、原始标题、简介、评分、题材、年份（年份只在条目为空时写）、`tmdb_id`、海报 / 背景图、演职员；NFO 为 `<movie>`，`<uniqueid type="tmdb">`。

### 4.2 剧集（`TvShow`）

与电影同一套流程，差别只在 TMDB 接口：

- 搜索走 `GET /search/tv?query=&first_air_date_year=&language=`，标题字段取 `name` / `original_name`；
- 详情走 `GET /tv/{id}?append_to_response=credits&language=`；
- NFO 根元素为 `<tvshow>`；
- 刮削粒度是**剧条目**（整部剧一条元数据），不逐集刮；季号 / 集号由扫描与剧集目录归类写入 `MediaFile.Season` / `Episode`；
- 置信度仍为标题相似度。

> 注意：剧集库中若某条目（目录名或点名文件）能解析出番号且番号来源可用，**自动模式仍会改走番号链**（与库类型无关，见 §3.2）。不希望这样时，可在单条刮削弹窗显式选择 TMDB。

### 4.3 番号（`Code`）

番号库条目强制 `code` provider；解析不出番号直接记 `NoCode`（404），不会改用 TMDB 按标题搜索。

**第 1 步：解析番号与线索**

- 番号：`CodeForSearch`（文件 basename → `item.Code` → 目录名 → 标题）；为空 → `NoCode`。
- 本机线索 `CodeHints`：文件名、完整路径、条目目录、条目标题，用于把番号形状进一步分类，也决定无码链是否问一本道。

**第 2 步：番号形态分类**（`CodeClassifier.Classify(code, hints)`，不联网）

| 类别 `CodeKind` | 识别要点 | 是否有内置来源 | 路由 |
|---|---|---|---|
| `Censored` 有码 | 普通 `LABEL-123`，线索写得出完整番号 | 是 | r18 → JavBus → JavDB |
| `Amateur` 素人 | 素人厂牌字母段（SIRO / STP / STN / MIUM / LUXU…）、三位数字前缀（`300MIUM-1239`）、线索里写着 `259LUXU-688` | 是 | JavBus → JavDB → r18 |
| `Uncensored` 无码 | `HEYZO-1380`、`n0780`、日期式 `123123-001` | 是 | 1pondo（仅线索指一本道）→ JavBus → JavDB → AVSOX |
| `Fc2` FC2 | `FC2-` / `FC2-PPV-` / `FC-43768` | 是 | JavDB → FC2 官方页 |
| `Unsure` 读错号 | 形状像有码，但线索里只有字母段、写不出完整番号（如 `UWFr85dczsVeysGg.mp4` → `UWFR-085`） | 是（仅索引） | JavBus → JavDB |
| `Korean` 韩国 MIB | `MIB-123` / `KMIB-123` / `MIB123` | **否** | 不询问 |
| `Other` 国产 / 欧美 | 线索带「国产 / 网红 / 兔子先生 / 麻豆」或欧美片站文件名写法 | **否** | 不询问 |
| `Unknown` 认不出 | 不符合任何番号写法 | **否** | 不询问 |

**第 3 步：按类型跳过（`CodeKindPolicy.SkipReason`）**

`Korean` / `Other` / `Unknown` 三类**没有内置来源**：

- 未配置自定义 JSON API（`media_code_api_url`）时，直接跳过、不发任何请求，条目置 `Unmatched` 并写入 `ScrapeIssue`：
  - `korean_mib_unsupported`、`non_japanese_code_system`、`unknown_code_kind`；
  - 单条接口返回 400（`Skipped`），批处理计为成功、不计失败、不推熔断。
- 配了自定义 API 时仍交给来源链询问（自定义 API 对所有番号类型生效，且排最前）。

**第 4 步：来源链查询**（`CodeSourceChain.LookupAsync`）

- 按路由表过滤「已启用（`media_code_sources`）+ 可用 + 认可该类型」的来源；自定义 API 恒排最前；`1pondo` 仅在线索指着一本道时进链。
- 分档：官方来源与自定义 API 各自成档；社区 / 兜底来源合成一档（最多 3 家）整档同问。
- 停法：合并后的必填标量（标题、演员、发行日、片商；FC2 不要求片商）齐了才停；缺题材且下一档仍是官方档时多问一家。
- 失败语义：站方明确没有 → 记 7 天 MISS（按来源 + 番号）；401/403/429 → 冷却 30 分钟；网络失败 / 超时 / 5xx → 冷却 5 分钟；冷却期间跳过该站且**不记 MISS**。
- 合并：先到先得、后面补缺，题材与演员取并集；JavBus 作为兜底来源排到最后，同一字段有别家时不抢值。
- 完整规则与站点细节见 [code-source-chain.md](code-source-chain.md)。

**第 5 步：置信度与候选**（`ComputeConfidence`）

| 情况 | 置信度 | 结果 |
|---|---|---|
| ≥2 家非兜底来源给出同一标题（去标点后相等） | 0.95 | 自动写库 |
| 仅 1 家且为官方档（r18 / 1pondo / fc2 / 自定义 API） | 0.85 | 自动写库 |
| 仅 1 家且为社区档（JavDB / AVSOX） | 0.65 | **不写库**，存为候选 |
| 仅兜底来源 JavBus 作答 / 多家说法不一 / 无标题 | 0.50 | 同上 |

候选阈值 `0.75`（与复核页默认阈值一致）：`code` 结果置信度低于 0.75 时不写条目、不写 NFO / 图片，只把元数据快照序列化进 `MediaItem.CandidateJson`，`Status = Candidate`，`MatchConfidence` 记该置信度；复核页「通过」按候选正式写库（置信度 1），「拒绝」清空快照、置 `Unmatched`、记 `candidate_rejected`。

**第 6 步：写回**

标题、原始标题、简介、评分、题材、年份、番号（`item.Code`）、片商（studio 关联）、系列（series 关联）、演员（含角色）、海报 / 背景图；NFO 为 `<movie>`（`<uniqueid type="code">`，并写 `<studio>`、`<set>`）。片商与系列只由 `code` provider 维护，TMDB 不触碰这两个关联。

### 4.4 混合（`Mixed`）

- 扫描时按条目目录是否含 `Season` / `第x季` 判 `TvShow` / `Movie`；同一库可同时存在电影与剧集条目。
- 判定后各走各的流程：电影条目同 §4.1，剧集条目同 §4.2。
- 混合库里的番号条目（目录不是季目录）类型为 `Movie`，自动模式仍会因解析出番号而走番号链；**与番号库的区别**：混合库解析不出番号时会退回 TMDB，而番号库直接记 `NoCode`。
- 混合库不强制番号路线，也不会把条目类型改成 `Code`。

---

## 5. 写回、字段所有权与落盘（各类型共用）

### 5.1 覆盖模式

| 场景 | `overwrite` | 行为 |
|---|---|---|
| 单条刮削 / 按文件刮削（条目来源不是 `local`） | `true` | 覆盖写回（仍受字段所有权约束） |
| 单条刮削 / 按文件刮削（条目来源是 `local`，即扫描期 NFO / 图片识别） | `false` | **只补缺**：只填空缺字段与缺失的演职员 / 图片；不改 `MetadataProvider`；目标 NFO 已存在则不写 NFO |
| 整库刮削 / 选中批量 | `true` | 覆盖写回 |
| 手动匹配 / 通过候选 | `true` | 全量写回，置信度记 1，`Provenance = Manual` |

### 5.2 字段所有权（`MediaFieldOwners`）

优先级：`manual`（3）> `nfo`（2）> 任一 provider（1）> 无来源（0）。

- 低优先级来源不得改写高优先级来源写下的字段：一次整库重刮不会把人工修正的标题 / 年份 / 评分 / 简介打回原样。
- 人工修正（`CorrectAsync`）把对应字段所有权记为 `manual`，置信度记 1，`Provenance = Manual`，状态保持 / 置为 `Matched`。
- 手动匹配与通过候选同样记 `Provenance = Manual`，但字段所有权仍记为 provider，之后人工修正可再覆盖。

### 5.3 落盘

- 图片：下载成功才写 `poster.jpg` / `fanart.jpg` 并记录路径；只补缺模式下已有图片则跳过。
- NFO：`<目录名>.nfo`（散文件条目为 `<文件名>.nfo`），Kodi 兼容结构（`title`、`originaltitle`、`year`、`plot`、`rating`、`genre`、`uniqueid`、`studio`、`set`、`director`、`showtitle`、`actor` 等）。
- 写盘失败（目录只读、驱动不支持写入）不影响库内元数据，只是该文件未落盘。

---

## 6. 批量行为差异

| 项目 | 单条 / 按文件 | 选中批量 | 整库刮削 |
|---|---|---|---|
| 处理范围 | 指定条目（或文件） | 选中条目，不看当前状态 | 仅 `Pending`、且存在启用且非 `Missing` 的文件 |
| 数量上限 | 1 | 200 条 | 每轮 2000 条 |
| 条目间隔 | 无 | 250 ms | 250 ms |
| 运行方式 | 同步返回结果 | 后台任务，`run_key` 轮询进度 | 后台任务，`GET /api/media/scrape/tasks` |
| `Unmatched` / `NoCode` | 404 | 计入失败数（`RecordMiss`），**不推熔断** | 视为正常结束，不计失败 |
| `Skipped`（按类型跳过） | 400 | 计为成功并记说明 | 计为成功，不推熔断 |
| `NotConfigured` | 400 | 计失败 | 只记说明（保持 `Pending`）；`tmdb` 未配置时无番号条目直接记 `not_configured` 并跳过 |
| 连续失败熔断 | — | 连续失败 5 条中止本轮 | 连续失败 5 条中止本轮 |
| 异常 / 单条报错 | 返回错误 | 该条保持原状态，记 `rate_limited` / `provider_error` | 该条保持 `Pending`，记 `rate_limited` / `provider_error` |

取消 / 中止：已处理的条目均已落库，剩余保持 `Pending`，下次重刮从断点继续。

---

## 7. 状态、原因码与 HTTP 返回

### 7.1 条目状态

| 状态 | 含义 |
|---|---|
| `Pending`（0） | 待刮削 |
| `Matched`（1） | 已匹配（含本地 NFO / 图片与人工修正） |
| `Unmatched`（2） | 刮削过但没有可靠结果（含按类型跳过、候选被拒绝） |
| `Ignored`（3） | 已忽略，不再参与自动刮削 |
| `Candidate`（4） | 番号单源低置信度候选，快照存 `CandidateJson`，等待人工通过 / 拒绝 |

### 7.2 `ScrapeIssue` 原因码

| 值 | 含义 |
|---|---|
| `unmatched` | 搜索没有匹配结果 |
| `no_code` | 番号源要求番号，但条目与文件名都解析不出 |
| `korean_mib_unsupported` | 韩国 MIB 番号，没有内置来源 |
| `non_japanese_code_system` | 国产 / 欧美体系番号，没有内置来源 |
| `unknown_code_kind` | 认不出番号形态 |
| `not_configured` | provider 未配置（或整库时 TMDB 未配置且条目无番号） |
| `rate_limited` | 批量中单条抛 429 |
| `provider_error` | 批量中单条其他异常 |
| `candidate_rejected` | 候选被人工拒绝 |

### 7.3 单条刮削 HTTP 码

| 结果 `ScrapeOutcomeKind` | HTTP | 说明 |
|---|---|---|
| `Success` | 200 | 已写库，或已存为候选（候选也返回 200） |
| `Unmatched` / `NoCode` | 404 | 无匹配 / 解析不出番号 |
| `Skipped` | 400 | 按番号类型跳过（MIB / 国产欧美 / 认不出） |
| `NoDetail` | 502 | 搜索到了但详情取不到 |
| `NotConfigured` / `UnknownProvider` / 其他 | 400 | 未配置 / 未知来源 / 文件全关 |

---

## 8. 置信度与人工复核

- 复核队列 `GET /api/media/manage/review/queue?threshold=0.75`：列出「`Matched` 且置信度 < 阈值」的条目，以及**全部** `Candidate` 条目（不受阈值限制），按置信度升序。
- 阈值默认 `0.75`，前端可切换 `0.5 / 0.7 / 0.85 / 0.95`。
- 置信度来源：TMDB = 标题相似度；番号 = 来源链交叉印证（§4.3 第 5 步）；人工匹配 / 修正 / 通过候选 = 1。
- 人工修正字段：标题（不能为空）、年份（1800–2200）、评分（0–10）、简介；批量修正只应用填写的字段。

---

## 9. 设置与前置条件速查

| 设置 / 条件 | 影响 |
|---|---|
| `media_tmdb_api_key` | TMDB 是否可用（v3 32 位 Key 或 v4 `eyJ` 开头 Bearer） |
| `media_metadata_language` | 全局刮削语言（默认 `zh-CN`），库级 `metadata_language` 优先 |
| `media_code_sources` | 启用的内置番号来源，默认 `r18,javbus,javdb,1pondo,fc2`；`none` = 全关（只用自定义 API） |
| `media_code_api_url` | 自定义番号 JSON API 模板（含 `{code}`），配了排最前且对所有番号类型生效 |
| `media_code_*_base_url` / Cookie | 各来源站点地址、JavBus 年龄确认 Cookie、JavDB 登录 Cookie（FC2 详情需要） |
| 库级「禁用在线元数据匹配」 | 整库拒绝刮削（`Offline library`） |
| 文件级「参与刮削」 | 全部关闭时条目不再自动刮削（人工匹配仍可用） |

---

## 10. 代码索引

| 职责 | 文件 |
|---|---|
| 库类型枚举 | `src/OpenList.Media.Domain/Domain/MediaLibrary.cs` |
| 条目类型判定（混合 / 剧集目录） | `src/OpenList.Media/Services/MediaNaming.cs`、`SeriesFolders.cs` |
| 选源、单条 / 批量刮削、写回 | `src/OpenList.Media/Services/MediaMetadataService.cs` |
| 批量运行态与熔断 | `src/OpenList.Media/Services/MediaScrapeCoordinator.cs` |
| 番号 provider 适配 | `src/OpenList.Media/Providers/CodeMetadataProvider.cs` |
| 番号分类与类型策略 | `src/OpenList.Media/Providers/Code/CodeKind.cs` |
| 番号来源链 | `src/OpenList.Media/Providers/Code/CodeSourceChain.cs`、`CodeMissMemory.cs` |
| TMDB provider | `src/OpenList.Media/Providers/TmdbMetadataProvider.cs` |
| 字段所有权 | `src/OpenList.Media.Domain/Domain/MediaFieldOwners.cs` |
| 复核队列与修正 | `src/OpenList.Media/Services/MediaReviewService.cs`、`Endpoints/ReviewEndpoints.cs` |

相关文档：[media-library-guide.md](media-library-guide.md)（操作指南）、[code-source-chain.md](code-source-chain.md)（番号来源链细节）、[media-workbench.md](media-workbench.md)（自定义资料与播放）。
