# OpenList.Net 使用指南

本文面向**使用者与部署者**，按「部署 → 日常使用 → 管理运维 → 排障」组织，描述当前版本（**v0.15.0**，2026-12-30）的实际行为。开发、构建与代码约定见 [AGENTS.md](../AGENTS.md)，版本变更见 [CHANGELOG.md](../CHANGELOG.md)，设计与方案存档见 [docs/README.md](README.md)。

> 文档口径：功能以当前代码与 `CHANGELOG.md` 为准；「实验性 / 已知限制」以文末为准，不要当作承诺。

---

## 1. 产品概览

OpenList.Net 是单用户个人资源管理与媒体中心：保留 OpenList 的文件、存储驱动与协议底座，自研虚拟文件系统 `OpenList.Vfs`，并在其上提供「文件管理 + 媒体库 + 播放」一体的 Web 应用，附带桌面端与运维 CLI。

**三种身份**（系统只保留一个内置管理员，不提供多用户注册、分享链接与站内信）：

| 身份 | 判定 | 能力 |
|---|---|---|
| 匿名访客 | 未登录 / token 无效 | 只读浏览，受两个门面的访客开关与目录 Meta 的隐藏 / 密码约束 |
| 内置管理员 | 持有有效 JWT | 全部读写与管理权限 |
| 系统内部身份 | 索引 / 扫描 / 刮削任务使用 | 非真实账号 |

---

## 2. 部署与首次启动

### 2.1 环境要求

- [.NET SDK 10.0.100+](https://dotnet.microsoft.com/)（版本由 `global.json` 锁定）
- 构建前端需要 Node.js >= 22 与 pnpm 12
- 可选：`ffmpeg` / `ffprobe`（缩略图、按需 HLS 转码、媒体探测；未安装时相关功能自动降级为禁用）
- 可选：`mpv.exe`（Windows 桌面端托管播放交接）
- 数据库：SQLite（默认）或 PostgreSQL

### 2.2 源码运行

```bash
dotnet build OpenList.slnx

# 首次或前端有改动时构建 SPA（产物直接写到 frontend/ 根目录：index.html + assets/）
pnpm -C frontend install
pnpm -C frontend build

# 启动服务，默认监听 http://0.0.0.0:5244
dotnet run --project src/OpenList.Server
```

Windows Git Bash 下 `dotnet restore` / `dotnet build` 需要补 `ProgramFiles(x86)` 等环境变量，见 [AGENTS.md](../AGENTS.md) 的「Build & Test」。

### 2.3 Docker

```bash
docker compose up -d                          # 默认 SQLite
docker compose --profile postgres up -d       # 追加 PostgreSQL 服务
```

或 `docker build -t openlist-net .`。镜像内置构建好的前端与 ffmpeg，数据卷为 `/app/data`，默认端口 `5244`。

> `docker-compose.yml` 中另有 `mysql` profile，但服务端启动校验只接受 `sqlite` / `postgres`，该 profile 当前不可用。

### 2.4 发布包

由 `v*` tag 触发 GitHub Actions 构建，也可本地打包：

```bash
dotnet run build/build.cs -- --target=CI
dotnet run build/build.cs -- --target=Publish --semver=1.2.3
dotnet run build/build.cs -- --target=Package --app=desktop --rid=win-x64
```

服务端发布包内为 `app/`（Web 服务）与 `cli/`（`openlist` 运维命令）；桌面端包根目录包含 `OpenList.Desktop`、`OpenList.Server`、`openlist` 及共享运行时 `host/`、`shared/`，配置位于 `config/appsettings.json`。

### 2.5 首次初始化

- 首次访问且库中没有任何账号时，全站会跳到 `/@init` 安装向导：填写管理员用户名、密码（至少 4 位，两次一致）和站点名称，提交后创建唯一管理员并进入登录页。
- 也可以预先在 `appsettings.json` 或环境变量 `OpenList__AdminPassword` 中设置初始密码，首次启动自动建号；**留空则不建号**，改走向导，避免留下可猜的默认密码。
- 开发环境（`ASPNETCORE_ENVIRONMENT=Development`）下未配置密码时默认使用 `admin`。
- 已存在的管理员不会被配置覆盖，凭据以数据库为准。

### 2.6 访问入口

前端使用真实路径（history 模式），刷新与深链可直接使用：

| 路径 | 说明 |
|---|---|
| `/` | 重定向到 `/media`；带 `?path=` 时转到文件门面 |
| `/media/**` | 媒体门面（公开，默认落地页） |
| `/files?path=/a/b` | 文件门面（默认需要登录，可放开游客只读） |
| `/@login`、`/@init` | 登录页、安装向导 |
| `/@manage/**` | 管理台 |
| `/ping` | 健康检查，返回 `pong` |
| `/swagger`、`/scalar` | 接口文档（仅开发环境） |
| `/dav`、`/s3`、`/mcp` | 协议入口，见 §4.8 |

**游客准入**由管理台「设置 → 访问控制」的两个开关控制：

- `media_guest_access`（默认 `true`）：关闭后游客不能浏览媒体门面；
- `home_guest_access`（默认 `false`）：开启后游客可只读浏览文件门面（写操作仍对游客隐藏）。

「想看 / 历史 / 播放列表 / 收藏 / 口味 / 待下载」等个人页面与整个管理台始终需要登录，与开关无关。

---

## 3. 界面导览

### 3.1 媒体门面 `/media`

| 页面 | 路径 | 说明 |
|---|---|---|
| 媒体首页 | `/media` | 继续观看、想看、最近入库、最近收藏等分区，可调整分区排序与显隐 |
| 媒体库 | `/media/library` | 按库、题材、年份、评分与自定义字段筛选，支持网格 / 列表视图与保存常用筛选 |
| 搜索 | `/media/search` | 跨库搜索条目，并列出人物 / 片商 / 系列 / 标签 |
| 详情 / 播放 | `/media/item/:id`、`/media/play/:id` | 作品详情、选集、版本切换、播放器 |
| 人物 / 片商 / 系列 | `/media/persons`、`/media/studios`、`/media/series` | 维度列表与详情 |
| 个人栏目 | `/media/watch-later`、`/history`、`/favorites`、`/playlists`、`/flagged`、`/unseen`、`/taste`、`/wants` | 需登录 |
| 关注更新 | `/media/follow` | 关注更新流、已关注；登录后可快捷进入管理台 RSS 订阅 |
| RSS 订阅管理 | `/@manage/media-rss` | 管理员订阅配置、试读、候选确认与重试 |

### 3.2 文件门面 `/files`

资源库式文件浏览：面包屑与上一级导航、列表 / 网格 / 图墙视图、分页、搜索、目录导航抽屉（可固定目录、查看最近访问）、预览侧栏、批量工具栏。文件路径通过 query 传递（`/files?path=...`），目录名可含中文、空格等任意字符。

### 3.3 管理台 `/@manage`

侧栏按组划分：

- **控制台**：仪表盘（任务概况、系统信息）
- **资源管理**：存储、元信息、索引、任务中心、备份还原
- **媒体管理**：媒体库、入库工作台、处理策略、作品管理、人工复核、数据清理、标签、统计
- **系统**：设置、关于、用户管理

---

## 4. 存储与文件管理

### 4.1 挂载存储

在「管理台 → 存储」新建存储：选择驱动、填写挂载路径与配置，保存后启用。驱动配置表单由后端声明的配置项自动渲染。

当前内置驱动（9 个）：

| 驱动 | 说明 |
|---|---|
| Local | 本地磁盘 |
| S3 | S3 兼容对象存储 |
| WebDAV | WebDAV 服务 |
| FTP / SFTP / SMB | 网络文件协议 |
| AliyundriveOpen | 阿里云盘开放平台，完整读写 |
| Pan115 | 115 网盘，只读云下载来源 |
| PikPak | PikPak，只读云下载来源 |

- 存储列表可查看启用状态、挂载异常原因与容量（视驱动支持）；支持启用 / 禁用 / 编辑 / 删除。
- 某个存储初始化失败不会影响其他存储挂载。
- 云盘驱动的刷新令牌等运行期配置会自动回写数据库。

### 4.2 文件操作

- 列表、搜索、新建目录 / 文件、重命名（含批量与正则）、复制、移动（含递归）、删除。
- 删除、移动等重操作以任务形式执行，可在任务中心查看进度、暂停 / 继续 / 取消 / 重试。
- 单文件与目录路径均做穿越校验，名称中含 `/`、`\`、`..` 的批量操作会被拒绝。

### 4.3 上传

- 普通流式上传与表单上传。
- 分片上传：`multipart_enabled` 开关（默认开启）、`multipart_chunk_size`（默认 10 MB）控制分片大小；支持断点续传、会话过期回收，服务重启后可继续服务器中转分片。
- 驱动与配置允许时可使用 S3 浏览器直传。
- 文件页会展示当前目录可用的上传方式与限制原因。

### 4.4 预览、缩略图与归档

- 预览类型：图片（缩放 / 旋转 / 滑动切换 / 幻灯片）、音频（上一首 / 下一首 / 封面）、视频、PDF、Office（docx / xlsx / pptx）、Markdown / HTML / 文本、压缩包、种子、Flash（Ruffle）、asciinema、IPA / plist 等。
- 归档：列出与解压 zip / rar / 7z / tar / gz（含 ZipSlip 防护），带签名归档路由 `/ad` `/ap` `/ae`。
- 缩略图服务默认关闭（`thumb_enable=false`），开启后按扩展名白名单为图片、音频封面、视频首帧、PDF 首页生成缩略图；缓存目录、容量上限、并发、ffmpeg 路径可在「设置 → 缩略图」调整。
- 签名直链 `/d`（直连）与 `/p`（代理）支持 Range 与 HEAD；直链有效期由 `link_expiration` 控制。

### 4.5 搜索索引

- 「设置 → 索引」可切换 `search_index`：`database` 使用持久化索引表 `x_search_index`，文件写操作自动增量更新；`none` / 其它值回落实时文件系统搜索。
- 管理台「索引」页可构建 / 更新 / 停止 / 清空索引并查看进度；`auto_update_index` 开启后写操作自动更新索引。

### 4.6 目录元信息（Meta）

「管理台 → 元信息」为任意路径设置：隐藏、访问密码、README、Header。隐藏与密码只约束匿名访客，管理员始终可见可访问。

### 4.7 离线下载与任务中心

- 离线下载工具：Aria2、qBittorrent、Transmission、SimpleHttp、迅雷、115 Cloud、PikPak，在「设置 → 离线下载」配置地址 / 密钥 / 暂存目录。
- 下载、复制、移动、解压、上传等任务统一进入「任务中心」：按类型展示可用操作（暂停 / 继续 / 取消 / 重试），支持批量操作与筛选。
- 服务重启后会对下载、复制、移动任务对账：能确认的自动补记，状态不明的进入「待确认任务」列表，由人工确认或重新核对；默认不自动删除源文件、不覆盖已有文件、不重复提交外部任务。
- 任务并发上限在「设置 → 流量」按类型配置（`*_task_threads_num`），超出上限的任务显示为等待中。

### 4.8 协议访问

| 协议 | 入口 | 开启方式 |
|---|---|---|
| WebDAV | `/dav` | 默认可用，使用管理员账号登录 |
| S3 网关 | `/s3` | `S3.Enable=true`；支持 Multipart、ListObjectsV2、Range、CopyObject、DeleteObjects |
| FTP | `FTP.Listen`（默认 `:5221`） | `FTP.Enable=true` |
| SFTP | `SFTP.Listen`（默认 `:5222`） | `SFTP.Enable=true`；仅密码登录，主机密钥保存在数据库同目录 `sftp_host_key` |
| MCP | `/mcp` | `MCP.Enable=true`；仅管理员，提供 `openlist.fs.list/get/link` 工具 |

协议服务端与文件门面使用同一套权限判定；单用户产品没有目录隔离。

---

## 5. 媒体中心

### 5.1 创建媒体库与扫描

「管理台 → 媒体库」新建库：填写名称、绑定存储路径，按需设置递归扫描、包含 / 排除规则、自动扫描与默认偏好（音轨 / 字幕语言、画面适配、卡片标题模板等）。

- 支持手动扫描、自动增量扫描（`media_auto_scan_interval_hours`，0 为关闭）、查看扫描进度与历史、取消扫描。
- 扫描只增改识别到的媒体记录；不完整扫描不会删除已有记录，避免挂载抖动导致误删。
- 库可配置位于库目录之外的**回收站目录**，清理操作会把文件移入回收站而不是直接删除。

> 建库字段、命名识别规则、刮削源配置与刮削操作详见 [media-library-guide.md](media-library-guide.md)。

### 5.2 剧集目录归类

在媒体库列表中对剧名目录点击「预览归类」→「归为一部剧」：直属视频与一层季目录（如 `Season 02`、`第二季`）会合并为同一部剧，后续扫描沿用规则。支持 `S01E02`、`第2集`、`EP02`、`02.mkv` 等命名，无集号视频按文件名自然排序；可撤销并恢复默认归类，原文件不会被移动或改名。

### 5.3 自定义资料与字段提取

在媒体库行点击「自定义资料」：

- 字段类型：`text`、`number`、`boolean`、`date`、`list`、`select`、`multi`、`link`、`image`。
- 数据来源：`filename`、`folder`、`parent`、`path`、`manual`、`json`、`xml`、`nfo`、`txt`、`probe`，可配正则（优先同名捕获组）与备用来源。
- 支持指定条目预览、批量试运行前 10 个条目、批次暂停 / 恢复 / 取消 / 按记录撤销；规则保留最近 10 版历史，支持导入导出；字段可手动编辑或锁定。
- 可选来源：`html`（仅限 `OPENLIST_MEDIA_HOSTS` 白名单域名）、`javascript`（需 `OPENLIST_MEDIA_SCRIPTS=1`，Jint 沙箱）、`plugin`（服务端 `media-plugins` 目录程序集，需 `OPENLIST_MEDIA_PLUGINS`）。详见 [media-workbench.md](media-workbench.md)。
- 媒体库列表可叠加最多 16 个自定义字段条件筛选，条件随 URL 保存。

### 5.4 元数据刮削与人工复核

- 在线源：TMDB（`media_tmdb_api_key`）、番号来源链（`r18.dev` / 一本道 / FC2 官方 / JavBus / JavDB / AVSOX / 自定义 JSON API，按番号类型分档选源并交叉印证，见 [code-source-chain.md](code-source-chain.md)）、OpenSubtitles 字幕搜索。
- 番号按类型单独处理：有码 / 素人 / 无码 / FC2 / 读错号各有自己的来源链；韩国 MIB、国产/欧美与认不出的番号直接跳过不询问。
- 字段有所有权与锁定概念：手动编辑或导入的值可锁定，自动刮削不会覆盖；低置信度结果与单源候选进入「人工复核」页，可人工修正或通过 / 拒绝候选。
- 人物支持别名与合并；NFO 支持双向读写。

### 5.5 入库工作台与展示关联

- 「管理台 → 入库工作台」：对文件做入库、展示关联与重联，先预览后确认；不移动、不复制、不删除源文件。
- 文件页开启「显示媒体关联」后，可对当前页 1–100 个文件或目录手动入库（预览递归去重、跳过嵌套库），也可取消 / 恢复媒体库展示。隐藏后重新扫描仍生效，原文件、观看进度与同一作品的其他文件均保留。
- 失联文件可按同大小候选或手动输入路径重联，系统会复核库、占用、大小、时间戳与挂载代次；同名或同大小不能证明内容相同，需人工确认。

### 5.6 处理策略

「管理台 → 处理策略」独立配置媒体库的处理流程：离线策略、字段与提取规则、执行记录，供入库与整理复用。

### 5.7 批量整理

在媒体库选中条目后按预设或自定义模板（标题、年份、季集、版本）生成整理计划：

- 按组预览源路径、目标路径与随片子幕 / NFO；分类列出缺值、非法名称、越界、跨挂载、缺源、目标已存在、同批重名等冲突。
- 预览只保存计划，不创建目录、不移动文件；可切换预设、修改模板重新生成。
- 按组确认执行，执行前逐项复查；组内任一项失败即停止后续并展示部分成功结果。
- 支持撤销（逆序复核），媒体文件 ID、播放进度与收藏状态保持不变。
- 记录保留在「数据清理」页的整理批次中，可查看历史、取消未执行计划、撤销已完成项。

### 5.8 数据清理、回收站与失联文件

「管理台 → 数据清理」：

- 先选具体媒体库，再按待确认 / 受保护 / 可清理筛选；保留与移除都需先预览（预览 5 分钟后过期）。
- 受保护记录（如扫描未完成、挂载不稳定、仍有有效文件）会显示保护原因，提交时自动跳过已恢复或新增保护的记录。
- 清理把文件移入库配置的回收站目录，可在清理页查看回收站清单、恢复或清空；留存天数由 `media_trash_retention_days`（默认 7）控制。
- 重复项列表只做复核展示；整条删除旧协议已被拒绝，按文件处理并记录回执（`media_decisions`）。
- 失联文件分组复核、清理预览与保留回执见 §5.5。

### 5.9 标签、人物、片商、系列与统计

- 标签支持创建、删除、合并与批量加减；标签建议需人工点击采纳，可撤销最近一次采纳。
- 作品管理支持全选本页批量加减标签、统一修改标题 / 年份 / 评分 / 简介；支持按名称或人物别名批量追加演员、替换片商或系列并撤销。
- 「统计」展示库数量、体积、时长、年份与题材分布。

### 5.10 缺集检查与补集下载

在剧集详情页点击「检查分季缺集」：

1. 只检查已知集号以内的缺口，列出缺集；
2. 可沿用库内 RSS 候选，或手动搜索资源（按季集过滤，核对来源、版本、工具与目标目录）；
3. 提交下载后由后台对账下载、转存、整理与扫描；失败按阶段重试（下载 / 转存重试原任务，核验失败仅重新扫描）；
4. 核验要求就绪后的完整扫描，且条目路径、大小、季集与批次匹配。

---

## 6. 个人观看

### 6.1 媒体首页

分区展示继续观看、想看、最近入库、最近收藏等；可调整分区顺序与显隐并持久化。卡片可显示时长与播放进度。

### 6.2 浏览、搜索与筛选

- 媒体库支持按库、题材、年份、评分、自定义字段组合筛选，可保存常用筛选。
- 搜索支持跨字段关键词（空格分词、逐词 AND），中文单字 / 双字词项缩小候选后再按原文复核；`POST /api/media/manage/catalog/search/rebuild` 可重建词项，`OPENLIST_TERM_INDEX=0` 可临时绕过词项预筛。
- 详情页按季分页展示集数，支持切换版本、查看续播时间与缺集提示（缺集仅按文件名推测）。

### 6.3 个人状态

| 栏目 | 说明 |
|---|---|
| 继续观看 / 观看历史 | 按文件记录进度；条目支持清除进度 |
| 收藏 / 想看 / 已标记 / 未看 | 个人清单，可筛选 |
| 播放列表 | 手动创建，支持固定与排序 |
| 口味 | 按观看记录生成画像，支持 `?days=` 时间窗 |
| 待下载 | 库外作品清单，可提交离线下载 |

### 6.4 关注更新与 RSS 订阅

- 「关注更新」展示人物 / 系列 / 搜索条件的新增条目，检查间隔由 `media_follow_check_interval_hours` 控制（0 为仅手动）。
- 管理台「RSS 订阅」（`/@manage/media-rss`，需登录管理员）支持新增 / 编辑 / 删除 / 暂停订阅：订阅地址、检查间隔（5–10080 分钟）、包含 / 排除关键词、下载工具与暂存目录、自动整理目标媒体库与模板。
- 默认只记录候选并提示，不下载、不移动；可先「试读」查看命中、重复、已入库、排除原因与等待确认条目，再决定是否应用。
- 去重按条目 GUID / 规范化链接，并与库内库存和在途候选比对（同版本记重复，不同版本允许作为新版本）。
- 自动整理在文件稳定（两次快照一致）后执行，冲突会暂停等待处理；未开启自动整理时文件保留在暂存目录。
- 安全限制：抓取限制超时、响应大小与重定向次数，拒绝本机 / 内网目标、非 http(s) 与含凭据地址，禁用 XML DTD 与外部实体，列表与错误信息中的订阅地址会脱敏。

### 6.5 播放器

- **统一播放决策**：按浏览器能力与文件探测结果选择直放、转封装、仅音频转码或 HLS 转码；「播放信息」面板展示实际播放方式、触发原因、清晰度、音轨 / 字幕编码、自动重试预算，可复制脱敏诊断信息或手动切换方案。
- **清晰度与转码**：本地盘按需 HLS 转码（原画 / 360P / 480P / 720P / 1080P / 2K / 4K），连续编码会话与缓存治理（目录、上限、TTL、并发、ffmpeg 路径见「设置 → 视频转码」）。
- **续播**：按文件记录，优先最近未看完的文件，其次首个未看完的文件；全部看完后从第一集开始。
- **字幕**：外挂同目录同名同源字幕、OpenSubtitles 搜索、字幕轨道切换、字体与背景样式、偏移调整。
- **弹幕**：本地 `.danmaku.xml` / `.json` 与按 BV / av 号拉取，支持密度与预设。
- **工具**：书签、A-B、片头尾、双击快进快退、长按倍速、音画同步、画面比例 / 镜像 / 循环、宽屏 / 网页全屏 / 浏览器全屏、剧院 / 沉浸布局、快捷键。
- **失败处理**：横幅展示具体原因与仍可换用的方案，多版本条目可直接切换版本重新起播。
- **mpv 交接**（Windows 桌面端）：网页端暂停后生成 60 秒一次性交接码，在桌面端设置中输入条目 / 文件 ID 或交接码，由桌面端托管 `mpv.exe` 播放并回传观看进度；`mpv.exe` 需在 PATH 中。普通外部链接不保证回传。
- **Jellyfin / Emby 兼容层（实验性）**：设置环境变量 `OPENLIST_JELLYFIN=1` 并重启后启用 `/jellyfin/*`（登录、媒体库与列表、搜索、图片、详情与季集、播放协商、直链 / Range / HLS、字幕、进度上报与续播、收藏与已看）。未启用时路由不注册。管理台「关于」页展示服务地址、开关状态与客户端验证记录。
- 外部播放器菜单可通过设置项 `media_external_players` 自定义。

### 6.6 播放相关环境变量

以下变量由服务器管理员设置，重启生效：

| 变量 | 作用 |
|---|---|
| `OPENLIST_FFMPEG` | ffmpeg 路径（优先级低于设置项 `thumb_ffmpeg_path` / `transcode_ffmpeg_path`，高于 PATH） |
| `OPENLIST_VIDEO_ENCODER` | 默认 `libx264`；可选 `auto`、`h264_nvenc`、`h264_qsv`、`h264_amf`，探测失败回退软件编码 |
| `OPENLIST_REMOTE_TRANSCODE=1` | 允许云盘远程转码（仅对提供代理 RangeReader 的驱动；启动本机回环临时读取服务，1 MiB 分块，缓存上限 96 MiB） |
| `OPENLIST_JELLYFIN=1` | 启用实验性 `/jellyfin` 路由 |
| `OPENLIST_AI_ENABLED` / `OPENLIST_AI_URL` / `OPENLIST_AI_KEY` / `OPENLIST_AI_MODEL` | 开启可选的在线建议（默认无路由；仅发送单次查询或已选标题和题材，需人工确认后写入） |
| `OPENLIST_MEDIA_HOSTS` / `OPENLIST_MEDIA_SCRIPTS` / `OPENLIST_MEDIA_PLUGINS` | 自定义资料的网页来源白名单 / JavaScript 规则 / 插件程序集 |

---

## 7. 管理台

### 7.1 仪表盘与用户管理

- 仪表盘汇总任务概况与系统信息，可跳转到对应任务；手机端双列显示指标。
- 单用户产品只保留一个内置管理员：「用户管理」页为只读列表 + 编辑（用户名、密码、禁用状态）。不提供新增 / 删除账号入口。
- 忘记密码的恢复路径：`POST /api/admin/user/reset_admin_password`、桌面端设置页、`openlist admin random`。

### 7.2 设置

「设置」页按分组选项卡展示，每组可单独恢复默认值；带 `*` 的标签表示有未保存修改：

| 分组 | 主要内容 |
|---|---|
| 站点 | 站点标题、公告、`robots.txt`、是否允许索引 / 挂载 |
| 外观 | Logo、主色、首页图标、容器宽度、自定义 head / body、favicon 等 |
| 预览 | 各类型扩展名、自动播放、README 渲染、打包下载、归档默认预览等 |
| 全局 | 隐藏文件规则、分页、默认页大小、忽略路径、直链参数、签名与有效期 |
| 离线下载 | Aria2 / qBittorrent / Transmission / 迅雷凭据，各工具暂存目录 |
| 索引 | 索引后端、自动更新、最大深度 |
| SSO | Casdoor / GitLab / Google / Microsoft 等 OIDC 登录配置（仅认证，不自动开通账号） |
| LDAP | 服务器、Bind 信息、搜索 Base / Filter（仅认证，需已有同名本地账号） |
| FTP | 被动端口范围、TLS 等（修改后需重启生效） |
| 流量 | 上传 / 下载限速（KiB/s，-1 不限）、分片上传开关与分片大小、各类任务并发上限 |
| 媒体 | TMDB / OpenSubtitles 密钥、番号来源链与站点地址、元数据与字幕语言、自动扫描间隔、回收站留存、关注检查间隔、外部播放器、找资源站点 |
| 访问控制 | `media_guest_access`、`home_guest_access` |
| 缩略图 | 总开关、边长、质量、类型白名单、缓存目录 / 上限、并发、ffmpeg 路径 |
| 视频转码 | 缓存目录 / 上限 / TTL、并发、空闲宽限、预读秒数、ffmpeg 路径 |

### 7.3 备份与还原

「管理台 → 备份还原」：

- **手动备份 / 导出**：整库逻辑备份，可选口令加密；恢复前会做预检（来源版本与数据库类型、迁移差异、不包含的表、预计恢复行数、登录失效提醒），确认前自动生成并校验当前库的应急备份，失败则停止恢复。
- **定时备份计划**：默认关闭；可配置时区、执行时间、本地保留份数、绝对存放目录，并展示下次运行与最近成功时间。同一计划同一时间窗只执行一次，恢复维护期间暂停；停机错过多个时间窗仅补最近一次。
- **异地副本**：先写临时文件并校验完整性，通过后才标记可恢复；按目的地独立保留份数，失败时保留本地有效副本并标为部分完成，可在执行记录中单独重传。
- **凭据保护**：计划密码使用 AES-GCM 加密保存，密钥文件为数据库同目录的 `backup-plan.key`；密钥缺失时计划停止并提示，不会自动改用明文。
- **重要边界**：数据库备份不包含媒体原文件；恢复数据库不会还原已删除的视频、海报或字幕，也无法撤销之前的磁盘文件移动。

### 7.4 关于

展示版本、提交与构建信息、系统信息；「关于」页还包含 Jellyfin 兼容卡片（服务地址、开关状态、活跃会话数、客户端验证记录与最近请求日志）。

---

## 8. 运维 CLI（`openlist`）

CLI 直连数据库，不经过 DI 容器也不挂载存储驱动，Web 层不可用时仍可使用。不带子命令时转发启动 Web Server。

```text
openlist admin info | set <password> | random
openlist storage list | info <id|mount-path> | enable <mount-path> | disable <mount-path> | delete <id> [--force]
openlist cancel2fa <username>
openlist db migrate [--source <sqlite-file>] [--force]     # SQLite 数据迁移到 PostgreSQL
openlist doctor                                          # 配置 / 数据库 / 迁移 / 管理员 / 存储 / 服务端 / 日志 / 端口体检
openlist diagnostics [--output <zip>]                    # 诊断包：report.json + 脱敏配置 + 最近日志
openlist version
```

- `doctor` / `diagnostics` 为只读操作（不建库、不迁移）；`storage info` 与诊断包中的凭据会脱敏。
- 启动时也可传 `--proxy` / `--proxy-bypass` 指定媒体刮削 / 封面 / 字幕的出站代理。

---

## 9. 配置文件与环境变量

主配置位于 `src/OpenList.Server/appsettings.json`（桌面端为 `config/appsettings.json`）。任意键可用 `OpenList__` 前缀的环境变量覆盖，例如 `OpenList__Database__Type=postgres`、`OpenList__Scheme__HttpPort=8080`。

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `Database.Type` | `sqlite` | `sqlite` 或 `postgres`（兼容 `postgresql` 别名） |
| `Database.DBFile` | `data/data.db` | SQLite 数据文件路径 |
| `Database.Host/Port/User/Password/Name` | — | PostgreSQL 连接参数 |
| `Scheme.Address` / `Scheme.HttpPort` | `0.0.0.0` / `5244` | 监听地址与端口 |
| `AdminUsername` / `AdminPassword` | `admin` / 空 | 首次启动自动建管理员；密码留空走向导 |
| `JwtSecret` / `TokenExpiresIn` | 空 / 48 | 为空时启动自动生成并持久化；token 有效期（小时） |
| `DistDir` | `../../frontend` | SPA 静态文件目录 |
| `TempDir` | `data/temp` | 临时目录 |
| `Proxy` / `ProxyBypass` | 空 | 出站代理与直连名单 |
| `FTP.Enable` / `SFTP.Enable` / `S3.Enable` / `MCP.Enable` | `false` | 内嵌协议服务端开关 |
| `MaxConnections` | `0` | 全局并发闸门（0 不限） |
| `SearchIndex` | `database` | 搜索索引后端 |
| `Log.*` / `Serilog` | 见文件 | 日志级别、滚动文件、请求日志过滤规则 |

运行期设置（站点名称、刮削源、转码与缩略图参数、限速、访客开关等）保存在数据库设置表，由管理台「设置」页维护；重启后仍生效。修改 FTP 相关设置需重启服务。

---

## 10. 升级、备份与排障

### 10.1 升级前

1. 用「备份还原」导出数据库，或直接复制 SQLite 数据文件；确认备份可恢复。
2. 阅读 `CHANGELOG.md` 中目标版本的「破坏性变更 / 已知限制」。
3. 大版本升级（如 0.15.0 移除旧管理接口）需前后端一起更新，第三方管理客户端按对应方案文档迁移。

### 10.2 升级与回退

- 服务启动时自动执行 EF Core 迁移（SQLite 与 PostgreSQL 各有独立迁移工程）；早期 `EnsureCreated` 数据库会被接管到迁移轨道。
- 回退前先停止写入并用升级前的备份恢复；数据库回滚不能恢复已移动或删除的磁盘文件。
- 媒体词项表（`MediaTextTerms`）不随逻辑备份导出，恢复后建议调用 `POST /api/media/manage/catalog/search/rebuild` 重建。

### 10.3 常见问题

| 现象 | 处理 |
|---|---|
| 忘记管理员密码 | 用 `openlist admin random`（或 `admin set`）直连数据库重置；或桌面端设置页 / `reset_admin_password` 接口 |
| 验证器丢失 | `openlist cancel2fa <username>` |
| Web 起不来 | `openlist doctor` 体检；`openlist diagnostics` 导出诊断包（报告 + 脱敏配置 + 最近日志） |
| 存储挂载失败 | 管理台存储页查看失败原因；`openlist storage info <id|路径>` 查看脱敏详情；可先 `disable` 再排查 |
| 缩略图 / 转码不工作 | 检查 ffmpeg 是否可用与路径优先级（设置项 → `OPENLIST_FFMPEG` → PATH），确认开关与并发配置 |
| 媒体库条目消失 | 检查挂载是否正常、扫描是否完整；不完整扫描不会删除记录；失联文件可在清理页复核重联 |
| 登录后立即失效 | 修改 / 禁用账号、登出、轮换 JWT 密钥会使已签发 token 立即失效；重启会清空内存中的吊销表 |
| 游客看不到文件 / 媒体 | 检查「设置 → 访问控制」两个开关与目录 Meta 的隐藏 / 密码 |

---

## 11. 已知边界

- **单用户模型**：没有多用户注册、角色权限、分享链接、站内信与目录隔离；只保留一个内置管理员。
- **云驱动**：仅移植 `AliyundriveOpen`（完整读写）与 `Pan115` / `PikPak`（只读云下载来源），其余 Go 版云盘驱动未移植；均未在真实账号上完成完整验证。
- **BitTorrent**：没有内置下载引擎；`/api/fs/torrent/*` 仅部分实现（解析 / 秒传），其余返回 501。
- **搜索索引**：仅实现 `database` 持久化索引；`bleve` 未实现，回落实时搜索。
- **媒体兼容**：Jellyfin / Emby 兼容层为实验性（需 `OPENLIST_JELLYFIN=1`），未在 Android TV / 移动端真机完成全流程验证；NFO / 封面 / 字幕仅文件级互通。
- **数据库**：仅支持 SQLite 与 PostgreSQL；`docker-compose.yml` 的 mysql profile 不可用。
- **转码**：转封装与仅音频转码通过管道输出碎片 MP4，任意定位优先使用原画或 HLS；HLS 自动档、音轨与章节依赖 FFprobe。
- **桌面端**：不提供文件管理 UI；rclone 挂载在 Windows 需要预装 WinFsp；mpv 交接仅在 Windows 桌面端托管进程时保证回传进度。
- **备份**：数据库备份不包含媒体原文件与整理操作对磁盘的移动。
- **验证边界**：部分能力（云盘真实账号、Windows 正向文件处理、真实公网 RSS 源、PostgreSQL 生产实例）尚未完成端到端验收，正式使用前请在隔离副本验证。

---

## 相关文档

| 文档 | 内容 |
|---|---|
| [media-workbench.md](media-workbench.md) | 播放器工具、自定义资料、可选来源与环境变量 |
| [media-library-guide.md](media-library-guide.md) | 添加媒体库与元数据刮削：建库、扫描、刮削源、整库 / 单条刮削、人工复核与排障 |
| [media-workflow-verification.md](media-workflow-verification.md) | 入库、重联、缺集、清理与验证边界 |
| [code-source-chain.md](code-source-chain.md) | 番号来源链 |
| [media-scrape-logic.md](media-scrape-logic.md) | 电影 / 剧集 / 番号 / 混合四种媒体库类型的刮削逻辑 |
| [media-backend-architecture.md](media-backend-architecture.md) | 媒体域后端架构 |
| [media-management-modularity-plan.md](media-management-modularity-plan.md) | 0.15.0 管理接口拆分与迁移 |
| [../CHANGELOG.md](../CHANGELOG.md) | 版本变更记录 |
