# 番号来源链（Code Source Chain）

> 状态：**2026-12-03 落地**。对应 `docs/peach-openlist-merge-plan.md` §9，
> 来源清单与顺序参照 Peach `docs/zh-CN/guide/SOURCES.md`（只对齐行为，不复制代码）。

## 0. 一句话

`code` provider 不再是一条「用户自填的 URL 模板」，而是**按番号形态挑来源、逐家问、交叉印证**的链：
r18.dev 开箱可用，JavBus / JavDB / AVSOX 补缺，自定义 JSON API 配了就排第一。

## 1. 代码位置

| 文件 | 职责 |
|---|---|
| `src/OpenList.Media/Providers/Code/CodeKind.cs` | 番号形态分类（有码 / 素人 / 无码 / FC2 / 韩国 / 其它） |
| `src/OpenList.Media/Providers/Code/CodeSource.cs` | `ICodeSource`、结果模型、设置项键名、共用的 HTTP 读取 |
| `src/OpenList.Media/Providers/Code/CodePage.cs` | HTML → 「一行一个 `标签: 值`」的解析助手（标题 / `og:image` / 年份 / 评分） |
| `src/OpenList.Media/Providers/Code/CodeSourceChain.cs` | 路由表、单家超时预算、字段合并、交叉印证置信度 |
| `src/OpenList.Media/Providers/Code/R18DevSource.cs` | r18.dev 官方 JSON API |
| `src/OpenList.Media/Providers/Code/JavBusLikeSource.cs` | JavBus / AVSOX 共用模板（同一套 DOM） |
| `src/OpenList.Media/Providers/Code/JavDbSource.cs` | JavDB：先搜索再进详情 |
| `src/OpenList.Media/Providers/Code/CustomApiCodeSource.cs` | `media_code_api_url` 模板（合并前的老实现） |

## 2. 支持哪些站

| 来源 | 标识 | 覆盖 | 需要什么 | 给什么 |
|---|---|---|---|---|
| r18.dev | `r18` | 有码 / 素人 / 无码 | 无（内置默认地址） | 标题、女优、片商、系列、发行日、类别、封面 |
| JavBus | `javbus` | 有码 / 素人 / 无码 | 年龄确认 Cookie | 标题、片商、发行商、系列、发行日、类别、封面、女优 |
| JavDB | `javdb` | 有码 / 素人 / 无码 / FC2 | FC2 详情页强制登录，要 Cookie | 标题、片商、系列、日期、类别、女优、评分、封面；**无 Cookie 时 FC2 只有搜索卡片字段**（标题/封面/日期/评分） |
| AVSOX | `avsox` | 无码 | 无 | 标题、片商、系列、发行日、类别、封面、女优 |
| 自定义 API | `custom` | 全部 | `media_code_api_url` | 由模板响应决定（见 §5） |

**FC2 的登录墙**：JavDB 对未登录访客把 `/v/{id}` 302 到 `/login`（登录页同样返回 200，只看状态码会
把登录页当详情页解析、结果全空）。搜索页仍可用，因此 `JavDbSource` 会检测登录页/重定向，
退回搜索结果卡片的字段；填了 `media_code_javdb_cookie` 才走完整详情页（片商、类别、女优、评分）。
卡片上的 FC2 番号写作 `FC2-5003435`（省掉 PPV），匹配时只比数字段且必须完全相等，
不会把 `FC2-453062` 当成 `FC2-PPV-4530624`。

**刻意没接**：DMM / FANZA（要独立解析 + 登录，且图片主机在国内运营商直连不通）、MGStage（年龄确认页要浏览器）、
FC2 专站（FC2PPV-DB / JAVten 要过 Cloudflare 人机验证）、Prestige/FALENO/DAHLIA 片商官网（各家页面差异大且频繁改版）。
这些在 Peach 里都带「本机浏览器」或「逐站代理」依赖，属于后续可加的 `ICodeSource`，不影响现有链路。

> 图床/站点连不上属于**出口网络**问题，与来源实现无关：见 §5.1 的出站代理。

## 3. 按形态选源（`CodeSourceChain.Routes`）

| 形态 | 识别 | 依次问 |
|---|---|---|
| 有码 | `LABEL-123` 普通番号 | r18 → JavBus → JavDB |
| 素人 | `SIRO` / `STP` / `STN` / `MIUM` / `LUXU`…；或 `300MIUM-1239` 这种三位数字前缀 | JavBus → JavDB → r18 |
| 无码 | `HEYZO-1234`、`123123-001`、`n0780` | JavBus → JavDB → AVSOX → r18 |
| FC2 | `FC2-` / `FC2-PPV-` 开头 | JavDB |
| 韩国 MIB | `MIB-1234` | **一家都不问**（日本目录站会答回同一天发行的另一部片） |
| 其它 | 认不出的形态 | r18 → JavBus → JavDB |

停法：标题 + 封面 + 年份 + 演员四项齐了就不再往下问（`IsComplete`）。
单家预算 12s、整链 25s；一家失败/超时只记 debug 日志，不影响后面的来源。

## 4. 置信度与人工复核

合并后按「几家独立来源说的一致」给 `MediaItem.MatchConfidence`：

| 情况 | 置信度 | 后果 |
|---|---|---|
| ≥2 家给出同一标题（去标点后相等） | 0.95 | 自动采用 |
| 只有 1 家，且是 r18 / 自定义 API | 0.85 | 自动采用（高于复核线 0.75） |
| 只有 1 家，且是社区索引站 | 0.65 | 落到「管理 → 人工复核」 |
| 多家但说法不一 | 0.50 | 落到「管理 → 人工复核」 |

这条对应 Peach 的「两家互不相干的来源一致才自动采用」，也复用本项目已有的复核页
（`GET /api/media/review?threshold=` 默认 0.75）。

## 5. 设置项（Group 12 MEDIA）

| 键 | 默认 | 说明 |
|---|---|---|
| `media_code_sources` | `r18,javbus,javdb` | 启用的内置来源，逗号分隔；`none` = 全关（只用自定义 API） |
| `media_code_r18_base_url` | `https://r18.dev` | 换域名/镜像 |
| `media_code_javbus_base_url` | `https://www.javbus.com` | 同上 |
| `media_code_javdb_base_url` | `https://javdb.com` | 同上 |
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

1. 实现 `ICodeSource`（`Name` / `DisplayName` / `Accepts(kind)` / `IsAvailableAsync` / `LookupAsync`）；
   HTML 站优先继承 `JavBusLikeSource`，或直接用 `CodePage` 的 `ToText` + `LabelValue`。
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
  置信度按「单一社区索引站」记为 0.65，会落在「管理 → 人工复核」；填了 JavDB Cookie 才拿全。
- **多段文件**：`FC2-PPV-4999223_1.mp4` / `SSIS-001_1.mp4` 这类分段命名，番号仍解析为前段
  （`FC2-PPV-4999223` / `SSIS-001`），分段号的条目共用同一部片的元数据。
