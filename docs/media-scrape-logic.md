# 媒体库四种类型的刮削逻辑

> 状态：**现行**（2026-12-30）。对应代码：`MediaLibraryType`、`MixedScrapeRule`、`MediaNaming.ResolveItemType`、
> `MediaMetadataService.ScrapeOneAsync / ScrapeLibraryAsync / ApplyCoreAsync`、`CodeSourceChain`。
> 面向使用者的操作步骤见 [media-library-guide.md](media-library-guide.md)；
> 番号来源链的站点清单与实现细节见 [code-source-chain.md](code-source-chain.md)。

## 0. 一句话

库类型决定**条目类型**与**自动刮削路线**：

- **电影 / 剧集**：自动刮削**恒走 TMDB**（`movie` / `tv`），不再因为解析出番号而自动改走番号源。
- **番号**：恒走番号来源链，不退回 TMDB。
- **混合**：设计为**自定义配置方案**，**默认不自动刮削**——只有命中库上配置的自定义刮削规则时才按规则指定的来源（TMDB / 番号链）刮削；未配置、未命中或命中 `none` 规则时不刮削。

---

## 1. 四种类型总表

| 库类型 | 枚举值 | 扫描后的条目类型 | 自动刮削路线 | NFO 根元素 | Jellyfin 集合类型 |
|---|---|---|---|---|---|
| 电影 `Movie` | 0 | `Movie` | **恒走 TMDB `movie`**（与能否解析出番号无关） | `<movie>` | `movies` |
| 剧集 `TvShow` | 1 | `TvShow` | **恒走 TMDB `tv`**（与能否解析出番号无关） | `<tvshow>` | `tvshows` |
| 混合 `Mixed` | 2 | 逐目录判定：`TvShow` / `Movie` | **仅走自定义刮削规则 `scrape_rules`**；未配置 / 未命中 / `none` 规则 → 不刮削 | 随条目类型 | `mixed` |
| 番号 `Code` | 3 | `Code` | **恒走番号链**，解析不出番号直接记未匹配（`no_code`），不退回 TMDB | `<movie>` | `movies` |

补充说明：

- 条目类型在**扫描时**写入 `MediaItem.Type`；之后修改媒体库类型**不会**回改已有条目的类型，需要重新扫描或由剧集目录归类调整。自动选源看的是**条目所属库的类型**（`library.Type`），不是 `item.Type`。
- 番号库条目在 Jellyfin / Emby 兼容层按电影形态返回（`IncludeItemTypes=Movie` 时一并包含番号条目）。
- 任何库类型都可用单条 / 选中批量刮削**显式指定**来源（`provider=tmdb` 或 `provider=code`），显式指定优先于自动规则（混合库即使未配置规则也可手动指定来源单条刮削）。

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

### 3.2 provider 选择规则（`ScrapeOneAsync` 内自动路由）

```
有显式 provider 参数?
├─ "code" → code provider（无论库类型、能否解析番号）
├─ "tmdb" → tmdb provider（无论库类型）
└─ 其他   → 未知来源（400）

自动（未指定 provider，按所属库类型 library.Type）:
1. 库类型 == Movie              → tmdb provider（TMDB 检索类型固定 Movie）
2. 库类型 == TvShow             → tmdb provider（TMDB 检索类型固定 TvShow）
3. 库类型 == Code（番号库）      → code provider（解析不出番号记 NoCode，不退回 TMDB）
4. 库类型 == Mixed（混合库）     → 按 ScrapeRules 顺序取首条启用且命中规则：
   ├─ 无命中规则（含规则为空）   → 不刮削（Skipped，不改条目状态，不发请求）
   ├─ rule.provider == "none"  → 不刮削（Skipped，同上）
   ├─ rule.provider == "tmdb"  → tmdb provider（检索类型取 rule.media_type，空则跟随 item.Type）
   └─ rule.provider == "code"  → code provider（与番号库同一套番号来源链）
```

- **番号检索键**（仅走 `code` provider 时使用）：`CodeForSearch(item, file)` 顺序为被点名文件的文件名 → `item.Code` → 条目目录名 → 条目标题（`MediaNaming.ExtractCode`）。Movie / TvShow 库不再用 `CodeForSearch` 决定是否切到番号源。
- **code 可用**：`CodeMetadataProvider.IsConfiguredAsync` = 至少有一个「已启用且可用」的内置来源或已配置自定义 JSON API（`CodeSourceChain.ActiveSourceNamesAsync`）。
- **前置条件**：
  - 库勾选「禁用在线元数据匹配」（`LibraryProfile.Offline`）→ 返回 `Offline library`（400）；
  - 条目下所有文件都关闭「参与刮削」→ 整条刮削被拒（400，`scraping is disabled for all files of this item`）；点名某个文件或人工匹配不受此限；
  - provider 未配置 → `NotConfigured`（400），提示配置 TMDB Key 或启用番号来源。

---

## 4. 四种类型的刮削流程

### 4.1 电影（`Movie`）

1. **检索线索** `SearchHint`：默认用条目 `Title` / `Year`；点名文件时优先按文件名解析标题与年份，但 `1.mkv` / `movie.mkv` / `sample.mkv` 这类通用名退回条目信息。
2. **TMDB 搜索**：`GET /search/movie?query=&year=&language=`（Movie 库检索类型恒为 `Movie`）；`language` 取库级「元数据语言」，留空取全局 `media_metadata_language`（默认 `zh-CN`）。即使目录 / 文件名像番号也不会自动切去番号链（想刮番号可在弹窗显式选番号源，或改建番号库）。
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
- 剧集库检索类型恒为 `TvShow`（`item.Type` 不会因库类型变化自动回改，但自动 TMDB 检索类型取库类型 `library.Type`）。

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

### 4.4 混合（`Mixed`）——自定义配置方案，默认不刮削

混合库不再自动猜测来源：扫描阶段仍按目录是否含 `Season` / `第x季` 判条目类型 `TvShow` / `Movie`（影响前端展示与 Jellyfin 卡片），但**自动刮削完全由自定义刮削规则决定**。未配置规则、未命中规则或命中 `none` 规则时**不进行刮削**：返回 `ScrapeOutcomeKind.Skipped`（单条接口 400），**不修改条目 `Status` / `ScrapeIssue`**，也不向任何 provider 发起请求（「不刮削」不同于「刮了没匹配上」，条目保持 `Pending`）。

#### 4.4.1 存储与接口字段

- 数据库存储列：`x_media_libraries.ScrapeRulesJson`（`TEXT NULL`，迁移 `AddMediaLibraryScrapeRules`）。
- `MediaLibrary` 实体：`ScrapeRulesJson` 标 `[JsonIgnore]`，对外暴露 `[JsonPropertyName("scrape_rules")]` 的非持久化属性 `ScrapeRules`（`MixedScrapeRule[]`，读取时 `ScrapeRulesJson` 为空或损坏 JSON 返回 `[]`）。
- 创建 / 更新库请求（`CreateMediaLibraryReq` / `UpdateMediaLibraryReq`）均支持 `scrape_rules`：`null` 表示不修改；空数组 `[]` 清空规则（同时把 `ScrapeRulesJson` 置回 `NULL`）。
- 管理端「媒体库」编辑弹窗在库类型选「混合」时直接展示规则列表编辑器；「整库刮削」按钮通过任务状态里的 `scrape_disabled` 字段置灰。

#### 4.4.2 规则模型（`MixedScrapeRule`）

| 字段（JSON） | 类型 | 必填 / 默认 | 说明 |
|---|---|---|---|
| `name` | string \| null | 可选，≤80 字符 | 备注名，仅展示用 |
| `enabled` | bool | 默认 `true` | 停用的规则直接跳过，不删除配置 |
| `match` | string | 默认 `prefix` | `prefix`（前缀，忽略大小写）/ `contains`（包含子串，忽略大小写）/ `regex`（正则，默认区分大小写，`RegexOptions.CultureInvariant`） |
| `pattern` | string | 必填，≤512 字符 | 匹配表达式；正则须语法合法，运行时带 100ms 超时防 ReDoS（超时视为未命中） |
| `provider` | string | 必填 | `tmdb` / `code` / `none`（`none` 用于显式排除某些目录，不进 provider 请求） |
| `media_type` | string \| null | 可选：`movie` / `tv` / `""` | 仅 `provider=tmdb` 生效：指定 TMDB 检索类型；空 / null 时 `item.Type == TvShow` 用 `tv`，否则 `movie` |

- **校验**：`MixedScrapeRules.Validate` 在创建 / 更新库时执行：最多 `32` 条规则、枚举值合法、`pattern` 非空、正则语法合法；失败返回 400 且不写入。
- **匹配对象**：条目**相对库根的路径**（`item.DirectoryPath` 去掉 `library.Path` 前缀后补前导 `/`，如 `/Movies/The.Matrix`；根库 `library.Path = "/"` 时直接以原路径为准）。点名文件刮削（传了 `file`）时，额外对**文件的相对路径**也做同样匹配（任一候选命中即算该规则命中）。`prefix` / `contains` 使用 `OrdinalIgnoreCase`；`prefix` 是纯字符串前缀（希望限定目录边界可写 `/Movies/` 或用正则）。
- **顺序语义**：从上往下第一条**已启用且命中**的规则胜出，后面的规则不再考虑；因此 `provider: none` 规则放在最前可实现「排除目录」。

#### 4.4.3 各入口行为

- **单条 / 按文件 / 选中批量（自动模式）**：无命中或 `none` → `Skipped`。单条返回 400 + 原因文案；选中批量计为已处理（`RecordSuccess` + `RecordNote`，不计 `Failed`、不推熔断），条目保持 `Pending`。
- **显式 `provider=tmdb` / `provider=code`**：不受混合库规则限制，直接按指定来源刮（人工覆盖）。
- **整库刮削（`ScrapeLibraryAsync`）**：
  - 无「启用且 `provider` 非 `none`」的规则 → 400 `mixed library scraping is disabled ...`；
  - 规则涉及 `tmdb` / `code` 的来源全部未配置 → 400（提示配置 `media_tmdb_api_key` 或启用番号源）；
  - 只处理 `Pending`、有启用刮削文件、且**命中可刮削规则**的条目（未命中 / `none` 条目直接略过，不占批次名额、不改状态）；
  - 命中规则但对应 provider 未配置的条目按 `NotConfigured` 处理：保持 `Pending`、记 `ScrapeIssue = not_configured`，只记说明不推熔断；
  - 本轮 `startPending` 按规则过滤后的条目数计算，`batch_done` 用已处理计数（`run.Done`）推进，避免被未命中规则的 `Pending` 条目卡在 0%。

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
| `Skipped`（番号按类型跳过 / 混合库规则不刮削） | 400 | 计为成功并记说明（混合库跳过保持 `Pending`） | 计为成功，不推熔断（混合库未命中条目在迭代前已过滤，不进入循环） |
| `NotConfigured` | 400 | 计失败 | 只记说明（保持 `Pending`） |
| 连续失败熔断 | — | 连续失败 5 条中止本轮 | 连续失败 5 条中止本轮 |
| 异常 / 单条报错 | 返回错误 | 该条保持原状态，记 `rate_limited` / `provider_error` | 该条保持 `Pending`，记 `rate_limited` / `provider_error` |

整库开跑前的库级来源预检（不满足直接 400，不登记运行态）：Movie / TvShow 要求 `tmdb` 已配置；Code 要求 `code` 已配置；Mixed 要求至少一条可刮削规则且规则涉及的来源至少一家已配置。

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
| `Skipped` | 400 | 不刮削：番号按类型跳过（MIB / 国产欧美 / 认不出），或混合库未命中可刮削规则 / 命中 `none` 规则（混合库跳过不改条目状态） |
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
| 混合库 `scrape_rules`（`ScrapeRulesJson` 列） | 混合库唯一自动刮削依据；空或未命中即不刮削（`scrape_disabled` 状态供前端置灰） |
| 库级「禁用在线元数据匹配」 | 整库拒绝刮削（`Offline library`） |
| 文件级「参与刮削」 | 全部关闭时条目不再自动刮削（人工匹配仍可用） |

---

## 10. 代码索引

| 职责 | 文件 |
|---|---|
| 库类型枚举与 `scrape_rules` 字段 | `src/OpenList.Media.Domain/Domain/MediaLibrary.cs` |
| 混合库规则模型 / 校验 / 匹配 | `src/OpenList.Media.Domain/Domain/MixedScrapeRule.cs` |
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
