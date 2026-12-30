# 番号来源链（Code Source Chain）

> 状态：**2026-12-30 更新**（来源链补齐：分档停法、失败记忆与冷却、JavBus 兜底降权、
> 1pondo / FC2 官方源、单源候选不落库）。对应 `docs/peach-openlist-merge-plan.md` §9，
> 来源清单与顺序参照 Peach `docs/zh-CN/guide/SOURCES.md`（只对齐行为，不复制代码）。

## 0. 一句话

`code` provider 不再是一条「用户自填的 URL 模板」，而是**按番号形态挑来源、分档问、按档停、交叉印证**的链：
r18.dev / 1pondo / FC2 官方页开箱可用，JavBus / JavDB / AVSOX 补缺与交叉印证，自定义 JSON API 配了就排第一。

## 1. 代码位置

| 文件 | 职责 |
|---|---|
| `src/OpenList.Media/Providers/Code/CodeKind.cs` | 番号形态分类（有码 / 素人 / 无码 / FC2 / 韩国 / 国产欧美 / 读错号 / 认不出）、`CodeKindPolicy` 每类差异规则 |
| `src/OpenList.Media/Providers/Code/CodeSource.cs` | `ICodeSource`、档位 `CodeSourceTier`、结果模型、设置项键名、共用的 HTTP 读取 |
| `src/OpenList.Media/Providers/Code/CodeMissMemory.cs` | 失败记忆（单例）：MISS 7 天 + 站点冷却（挡门 30 分钟 / 抖动 5 分钟） |
| `src/OpenList.Media/Providers/Code/CodePage.cs` | HTML → 「一行一个 `标签: 值`」的解析助手（标题 / `og:image` / 年份 / 评分） |
| `src/OpenList.Media/Providers/Code/CodeSourceChain.cs` | 路由表、分档与停法、单家超时预算、字段合并、交叉印证置信度 |
| `src/OpenList.Media/Providers/Code/R18DevSource.cs` | r18.dev 官方 JSON API（官方档） |
| `src/OpenList.Media/Providers/Code/OnePondoSource.cs` | 一本道官网作品 JSON（官方档，只在本机线索指着一本道时问） |
| `src/OpenList.Media/Providers/Code/Fc2Source.cs` | FC2 官方商品页（JSON-LD，官方档） |
| `src/OpenList.Media/Providers/Code/JavBusLikeSource.cs` | JavBus（兜底档）/ AVSOX（社区档）共用模板（同一套 DOM） |
| `src/OpenList.Media/Providers/Code/JavDbSource.cs` | JavDB：先搜索再进详情（社区档） |
| `src/OpenList.Media/Providers/Code/CustomApiCodeSource.cs` | `media_code_api_url` 模板（官方档，配了就排第一） |

## 2. 支持哪些站

| 来源 | 标识 | 档位 | 覆盖 | 需要什么 | 给什么 |
|---|---|---|---|---|---|
| r18.dev | `r18` | 官方 | 有码 / 素人 / 无码 | 无（内置默认地址） | 标题、女优、片商、系列、发行日、类别、封面 |
| 一本道 | `1pondo` | 官方 | 无码（日期式番号） | 无；**本机线索要指着一本道**才问 | 标题、说明、女优、片商（一本道）、系列、发行日、标签、封面 |
| FC2 官方 | `fc2` | 官方 | FC2 | 无 | 标题、说明、卖家（作片商 `FC2-PPV`）、販売日、标签、存储原件封面 |
| JavBus | `javbus` | 兜底 | 有码 / 素人 / 无码 / 读错号 | 年龄确认 Cookie | 标题、片商、发行商、系列、发行日、类别、封面、女优 |
| JavDB | `javdb` | 社区 | 有码 / 素人 / 无码 / FC2 / 读错号 | FC2 详情页强制登录，要 Cookie | 标题、片商、系列、日期、类别、女优、评分、封面；**无 Cookie 时 FC2 只有搜索卡片字段**（标题/封面/日期/评分） |
| AVSOX | `avsox` | 社区 | 无码 | 无 | 标题、片商、系列、发行日、类别、封面、女优 |
| 自定义 API | `custom` | 官方 | 全部（含韩国 / 国产欧美 / 认不出） | `media_code_api_url` | 由模板响应决定（见 §5） |

**1pondo 的防串片**：日期式番号（`MMDDYY_nnn`）是一本道与カリビアンコム共用写法，光看番号分不出是谁家的。
因此 `1pondo` 只在**本机线索**（路径、文件名、标题）写着「一本道 / 1pondo」时才进链；返回的 `MovieID`
还必须与查询番号一致，否则按「站上没有」处理 —— 否则会把同一天发行的另一部片的资料写过来。

**FC2 的登录墙**：JavDB 对未登录访客把 `/v/{id}` 302 到 `/login`（登录页同样返回 200，只看状态码会
把登录页当详情页解析、结果全空）。搜索页仍可用，因此 `JavDbSource` 会检测登录页/重定向，
退回搜索结果卡片的字段；填了 `media_code_javdb_cookie` 才走完整详情页（片商、类别、女优、评分）。
卡片上的 FC2 番号写作 `FC2-5003435`（省掉 PPV），匹配时只比数字段且必须完全相等，
不会把 `FC2-453062` 当成 `FC2-PPV-4530624`。
FC2 链是 `javdb → fc2`：JavDB 缺字段（演员 / 标签）时继续问 FC2 官方商品页；官方页只有卖家没有片商，
所以 FC2 的必填标量**不要求片商**（`CodeKindPolicy.RequiresStudio`）。

**刻意没接**：DMM / FANZA（要独立解析 + 登录，且图片主机在国内运营商直连不通）、MGStage（年龄确认页要浏览器）、
FC2 存档站（FC2PPV-DB / JAVten / fc2cmadb 要过 Cloudflare 人机验证）、Prestige/FALENO/DAHLIA 片商官网（各家页面差异大且频繁改版）。
这些在 Peach 里都带「本机浏览器」或「逐站代理」依赖，属于后续可加的 `ICodeSource`，不影响现有链路。

> 图床/站点连不上属于**出口网络**问题，与来源实现无关：见 §5.1 的出站代理。

## 3. 按形态选源（`CodeSourceChain.Routes`）

| 形态 | 识别 | 依次问 |
|---|---|---|
| 有码 | `LABEL-123` 普通番号；本机线索写得出完整番号 | r18 → JavBus → JavDB |
| 素人 | `SIRO` / `STP` / `STN` / `MIUM` / `LUXU`…；`300MIUM-1239` 三位数字前缀；或线索里写着 `259LUXU-688` | JavBus → JavDB → r18 |
| 无码 | `HEYZO-1234`、`123123-001`、`n0780` | 1pondo（仅线索指一本道）→ JavBus → JavDB → AVSOX |
| FC2 | `FC2-` / `FC2-PPV-` / `FC-43768` 开头 | JavDB → FC2 官方 |
| 韩国 MIB | `MIB-1234` | **一家都不问**（日本目录站会答回同一天发行的另一部片） |
| 国产 / 欧美 | 线索带「国产 / 网红 / 兔子先生 / 麻豆」等标记，或欧美片站写法（`wankzvr-elena-koshka-GFE-180…`） | **一家都不问**（没有对应来源，问日本站只会查空或撞同号） |
| 读错号 | 形状像有码、线索里有字母段却写不出完整番号（`UWFr85dczsVeysGg.mp4` 读成 `UWFR-085`） | 只问综合索引一档：JavBus → JavDB（不碰官方源） |
| 认不出 | 不符合任何番号写法（`hello` / 空值） | **一家都不问** |

**分类会看本机线索**：`CodeClassifier.Classify(code, hints)` 的 `hints` 来自文件名、完整路径、条目目录与标题
（`MediaMetadataService.CodeHints`）。没有线索时只按番号形状判断，有码形状一律归有码。
韩国 MIB、国产/欧美、认不出的番号在 `ScrapeOneAsync` 里直接跳过（不发起任何请求、记 `ScrapeIssue`，
批处理不计失败、不推熔断），配了自定义 API 时仍交给链问它。

### 3.1 分档、停法与预算

- **分档**：自定义 API 与官方来源**逐个成档**；社区与兜底来源**合成一档**（最多 3 家），**整档一起问**，
  不逐家短路 —— 两家一致才能免复核，逐家短路就永远只有一家。
- **停法**（`Settles`）：必填标量（标题、演员、发行日、片商；FC2 不要求片商）齐了才停；
  缺标签且下一档仍是官方档时多问一家换标签；下一档是社区档就照样停。
- **预算**：单家 12s、整链 40s；一家失败/超时只记 debug 日志，不影响后面的来源。

### 3.2 失败记忆与冷却（`CodeMissMemory`）

两类记忆分开记，语义完全不同：

| 情况 | 记什么 | 多久 | 期内行为 |
|---|---|---|---|
| 站方明确答复「没有」（404/410 / 解析不到） | MISS（按 `来源 + 番号`） | 7 天 | 同一家不再为同一番号发请求 |
| 401/403/429（挡门 / 限流） | 站点冷却 | 30 分钟 | 冷却中的站直接跳过，**不记 MISS** |
| 网络失败 / 超时 / 5xx | 站点冷却 | 5 分钟 | 同上 |

刻意不落盘：进程重启记忆归零，最多多问一轮，不会造成错误结论。

### 3.3 JavBus 兜底降权

JavBus 在查询顺序上常排前面（便宜、好问），但在**合并与置信度**里是兜底来源：
合并时排到最后（同字段有别家可用时不抢值），置信度里**不算证据**（只有它作答时按无有效来源处理）。

## 4. 置信度、候选与人工复核

合并后按「几家独立来源说的一致」给 `MediaItem.MatchConfidence`（兜底来源不计入证据）：

| 情况 | 置信度 | 后果 |
|---|---|---|
| ≥2 家非兜底来源给出同一标题（去标点后相等） | 0.95 | 自动落库 |
| 只有 1 家，且是官方来源（r18 / 1pondo / fc2 / 自定义 API） | 0.85 | 自动落库（高于复核线 0.75） |
| 只有 1 家，且是社区索引站（JavDB / AVSOX） | 0.65 | **不落库**，存为候选，进「管理 → 人工复核」 |
| 只有兜底来源（JavBus）、多家说法不一、或无标题 | 0.50 | 同上 |

**单源候选不落库**：低于 0.75 的番号刮削结果不写条目、不写 NFO/图片，而是把元数据快照存进
`MediaItem.CandidateJson`（状态 `Candidate`），复核页可「通过」（按候选正式写库，置信度记 1）或「拒绝」
（丢弃快照、置为未匹配并记 `candidate_rejected`）。

## 5. 设置项（Group 12 MEDIA）

| 键 | 默认 | 说明 |
|---|---|---|
| `media_code_sources` | `r18,javbus,javdb,1pondo,fc2` | 启用的内置来源，逗号分隔；`none` = 全关（只用自定义 API） |
| `media_code_r18_base_url` | `https://r18.dev` | 换域名/镜像 |
| `media_code_javbus_base_url` | `https://www.javbus.com` | 同上 |
| `media_code_javdb_base_url` | `https://javdb.com` | 同上 |
| `media_code_1pondo_base_url` | `https://www.1pondo.tv` | 同上 |
| `media_code_fc2_base_url` | `https://adult.contents.fc2.com` | 同上 |
| `media_code_avsox_base_url` | `https://avsox.click` | 同上 |
| `media_code_javbus_cookie` | 空 | 过年龄确认后的整段 Cookie（要含 `existmag=mag`） |
| `media_code_javdb_cookie` | 空 | 只在遇登录墙时用；JavDB 按出口 IP 计配额。**FC2 详情页对未登录访客强制跳登录**，不填就只有搜索卡片字段 |
| `media_code_api_url` | 空 | 自定义 JSON API 模板，含 `{code}`；配了就参与且排第一 |

自定义 API 的宽松映射字段：`title / original_title / year / overview / rating / studio / series /
genres[] / poster / backdrop / actors[]`（对象或字符串，对象可带 `character`）。

## 5.1 出站代理（进程级参数）

刮削与取封面都由**服务端**发起（浏览器只发一个 `POST /api/media/items/{id}/scrape`），
所以出口 IP 是服务器的出口 IP。番号站与 DMM 图床在国内线路经常直连不通，JavDB 又「不接受日本出口」——
这类问题只能靠服务端代理解决。代理因此做成**进程级配置**，不落数据库：

| 来源 | 写法 | 优先级 |
|---|---|---|
| 命令行 | `--proxy http://127.0.0.1:7890` | 最高 |
| 环境变量 | `OpenList__Proxy=...` | 中 |
| 配置文件 | `appsettings.json` 的 `"Proxy"` | 最低 |

```bash
# 直接起核心
./OpenList.Server --proxy http://127.0.0.1:7890 --proxy-bypass "localhost,*.lan"

# 经 CLI 起（参数原样透传给核心子进程）
./openlist --proxy socks5://127.0.0.1:1080

# 关闭（等同于不配置）
./OpenList.Server --proxy none
```

- 支持 `http` / `https` / `socks4` / `socks4a` / `socks5`；写错协议或漏了 `http://` 会在**启动期**报错退出。
- `--proxy-bypass` 逗号分隔，支持 `localhost`、`example.com`、`*.example.com`、`.example.com`（后两者含子域）。
  `WebProxy` 本身对回环地址（127.0.0.1 / localhost）始终直连。
- **作用范围**：`tmdb` / `opensubtitles` / `code` / `resource_search` 四个命名 HttpClient
  （见 `MediaModule.AddMediaModule(MediaProxy)`）。存储驱动的出网不走这里，仍由每个存储自己的下载代理字段决定。
- **不配置时**不替换 primary handler：系统代理与 `HTTPS_PROXY` / `ALL_PROXY` 环境变量的既有行为完全不变。
- 桌面端「设置 → OpenList 服务 → 出站代理」填地址与直连名单，保存后拼成 `--proxy` / `--proxy-bypass`
  传给核心子进程；**改完要重启核心**才生效（保存时界面会提示）。
- **逐源预留**：`MediaProxy.Resolve(source)` 已经是「按来源取地址」的签名，今天恒返回全局值。
  将来要「r18 直连、JavDB 走另一条线」，只需在该方法里查表，并为每个来源注册各自命名的客户端，调用点不用改。

实现：`src/OpenList.Media/MediaProxy.cs`（解析、校验、直连名单、handler），
日志里以 `Outbound proxy for media requests: ...` 打印实际生效值。

## 6. 缓存与图片

- 封面地址直接写进 `MediaMetadata.PosterPath`，下载仍走 `CodeMetadataProvider.GetImageAsync`；
  番号站图床普遍防盗链，因此请求会自动带**同源 Referer**。
- 没有额外磁盘缓存：同一部片重复刮削由「条目已有 `poster_path` 就不下载」这条既有规则挡住。

## 7. 新增一家来源

1. 实现 `ICodeSource`（`Name` / `DisplayName` / `Accepts(kind)` / `Tier` / `IsAvailableAsync` / `LookupAsync`）；
   HTML 站优先继承 `JavBusLikeSource`，或直接用 `CodePage` 的 `ToText` + `LabelValue`。
   取不到（401/403/429/5xx、网络失败）要抛 `CodeSourceUnavailableException`（由 `CodeHttp` 统一处理），
   只有「站上没有」才返回 null。
2. `MediaModule.AddMediaModule` 里 `services.AddScoped<ICodeSource, YourSource>();`（一行）。
3. `CodeSourceChain.Routes` 把它的 `Name` 放进对应形态的顺序里。
4. 需要配置就在 `DbInitializer` 加设置行（`CodeSourceKeys.BaseUrl/Cookie` 命名约定），并补 `lang/{zh,en}/settings.json` 文案。
5. 测试照 `tests/OpenList.Tests/MediaCodeSourceTests.cs`：假 HTML 夹具 + `StubHttp`，不打真实站点。

## 8. 已知边界

- **只做元数据，不做磁力/资源搜索**：资源搜索仍是 `media_resource_search_sites` 那套 JSON/RSS 配置。
- **不解析 DMM 图片主机**：r18 给的封面就是 DMM 图床，国内线路可能取不到（配了 §5.1 的出站代理后一般能取到）；
  取不到时条目仍有标题/演员，封面留空。
- **JavBus / JavDB 的 DOM 可能改版**：解析只用「`标签: 值` + `og:` 元信息」这些稳定特征，
  真被改坏时是「取不到该字段」而不是「取到错字段」，条目会落到人工复核。
- **FC2 无 Cookie 时字段不全**：只有搜索卡片能给的标题 / 封面 / 发行日 / 评分（没有女优、类别、片商），
  置信度按「单一社区索引站」记为 0.65，会进候选队列；填了 JavDB Cookie 或 FC2 官方页补齐才拿全。
- **多段文件**：`FC2-PPV-4999223_1.mp4` / `SSIS-001_1.mp4` 这类分段命名，番号仍解析为前段
  （`FC2-PPV-4999223` / `SSIS-001`），分段号的条目共用同一部片的元数据。
- **失败记忆不落盘**：重启后 MISS 与冷却清零，会重新询问一轮。
