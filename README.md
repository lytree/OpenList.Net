# OpenList.Net

基于 **.NET 10** 的 [OpenList](https://github.com/OpenListTeam/OpenList) 移植与个人媒体中心：保留 OpenList 的文件、存储驱动与协议底座，使用自研虚拟文件系统 `OpenList.Vfs`，并在其上构建「文件管理 + 媒体库 + 播放」一体的单用户产品。媒体门面的产品模型参考 [Peach](https://github.com/peach-mitao/peach)。

当前版本 **v0.15.0**（2026-12-30），完整变更记录见 [CHANGELOG.md](CHANGELOG.md)。

> **产品定位**：单用户个人资源管理。系统只保留一个内置管理员，不提供多用户注册、分享链接与站内信。身份只有三种：匿名访客（只读浏览，受访客开关与目录隐藏/密码约束）、内置管理员（全部读写与管理权限）、系统内部身份（索引 / 扫描 / 刮削使用）。

---

## 功能概览

### 文件与存储

- **虚拟文件系统**：自研 `OpenList.Vfs`（`UPath`、`MountFileSystem` 最长前缀路由、`SubFileSystem`、`PhysicalFileSystem`、`MemoryFileSystem`），不依赖第三方 VFS。
- **存储驱动**（9 个）：Local、S3、WebDAV、FTP、SFTP、SMB，以及云盘 `AliyundriveOpen`（完整读写）、`Pan115`、`PikPak`（只读云下载来源）。
- **文件操作**：列表 / 搜索 / 新建 / 重命名（含批量、正则）/ 复制 / 移动 / 删除、流式上传、Multipart 分片上传（断点续传、会话 GC）、签名直链 `/d` `/p`（支持 Range 与 HEAD）。
- **归档**：列出与解压 zip / rar / 7z / tar / gz（SharpCompress，ZipSlip 防护），签名归档路由 `/ad` `/ap` `/ae`。
- **搜索索引**：`database` 后端持久化到 `x_search_index`，文件写操作自动增量更新（按父目录串行化）；未建索引时回落实时文件系统搜索。
- **文件预览**：图片（缩放 / 旋转 / 快捷键）、音频、视频（含 360° / 混合连续浏览）、PDF（pdf.js）、Office（docx / xlsx / pptx）、Markdown / HTML / 文本、压缩包、种子、Flash（Ruffle）、asciinema、IPA / plist 等。
- **缩略图服务**：图片、音频封面、视频首帧、PDF 首页；由外部 ffmpeg 与进程内 PDFium 生成，默认关闭（`thumb_enable=false`）。
- **离线下载**：Aria2、qBittorrent、Transmission、SimpleHttp、迅雷、115 Cloud、PikPak，任务统一接入任务中心。
- **协议服务端**：WebDAV `/dav`、S3 网关 `/s3`（Multipart、ListObjectsV2、Range、CopyObject、DeleteObjects）、FTP、SFTP（默认关闭）、MCP `/mcp`（Streamable HTTP，admin-only）。

### 媒体中心

- **媒体库**：按路径创建库、扫描（递归、白 / 黑名单过滤、自动扫描）、扫描历史与任务中心。
- **剧集目录**可在管理台的媒体库列表中设置。选择剧名目录，点击「预览归类」再点「归为一部剧」。直属视频和一层季目录（如 `Season 02`、`第二季`）会合并显示，后续扫描沿用规则。支持 `S01E02`、`第2集`、`EP02`、`02.mkv` 等命名。无集号的视频按文件名自然排序。可预览撤销并恢复默认归类，原文件不会移动或改名。
- **自定义媒体资料**支持本地字段提取、预览、批次撤销与可选网页、脚本和插件。配置方式见[媒体播放与自定义资料](docs/media-workbench.md)。
- **元数据刮削**：TMDB、番号来源链（r18.dev / JavBus / JavDB / AVSOX / 自定义 JSON API，按番号形态选源并交叉印证）、OpenSubtitles 字幕搜索；NFO 双向读写；字段所有权与低置信度人工复核、人物别名与合并。
- **内容组织**：人物、片商、系列、标签（含标签合并）、播放列表；条目按库 / 题材 / 年份 / 评分筛选，全局搜索与资源库递归搜索。
- **个人状态**：收藏、想看、继续观看、观看历史、标记、未看、口味画像、统计、关注更新、待下载。
- **播放**：Video.js 播放器；本地盘按需 HLS 转码（原画 / 360P / 480P / 720P / 1080P / 2K / 4K，连续编码会话与缓存治理）、统一播放决策（直放 / 转封装 / 仅音频转码 / HLS）与播放诊断、按文件续播、字幕轨道切换、弹幕（本地 `.danmaku.xml` / `.json` 与按 BV/av 号拉取）、宽屏 / 剧院 / 沉浸模式、快捷键；Windows 桌面端支持 mpv 托管播放并回传进度；实验性 Jellyfin / Emby 兼容层（`OPENLIST_JELLYFIN=1`）。
- **RSS 订阅入库**：订阅源试读、去重与库存核对、自动下载、稳定后自动整理并扫描核验入库；另有「关注更新」「待下载」等个人栏目。
- **数据运维**：媒体条目管理与单条 / 单文件刮削、数据清理（孤儿、重复、回收站、失联复核）、批量整理（预设 / 自定义模板、分组预览、执行与撤销）、整库逻辑备份与还原（可选口令加密、定时计划、异地副本、恢复预检与应急备份）。

### 客户端

| 客户端 | 说明 |
|---|---|
| **Web SPA**（`frontend/`） | Vue 3 + TSX（`vue-jsx`），三套界面：`/media/**` 媒体门面（公开，默认落地页，游客准入由 `media_guest_access` 控制）、`/files/**` 文件门面（默认需登录，`home_guest_access` 可放开只读）、`/@manage/**` 管理台 |
| **桌面端**（`src/OpenList.Desktop`） | Avalonia 12：托管核心子进程、托盘图标、rclone 安装与 WebDAV 挂载管理、实时日志、更新检查；不提供文件管理 UI |
| **运维 CLI**（`src/OpenList.Cli`） | `openlist` 命令直连数据库，Web 层不可用时也能改密 / 禁用存储 / 排障 |

### 认证与安全

- JWT 认证、TOTP 双因素、WebAuthn（Fido2）、SSO、LDAP；首次安装走 `/@init` 向导或由 `AdminPassword` 配置自动建号。
- 登出、禁用、删除账号即时吊销已签发 token；出站代理可独立配置用于刮削 / 封面 / 字幕等外网请求。
- 全局并发闸门、下载 / 上传速率限制（字节级令牌桶）、Serilog 请求日志（CIDR / 路径 / 方法过滤与滚动）、统一异常响应、启动配置校验。

---

## 技术栈

| 层 | 技术 |
|---|---|
| 后端 | .NET 10（`net10.0`）、ASP.NET Core Minimal API、EF Core 10、SQLite（默认）或 PostgreSQL |
| 测试 | TUnit（`tests/OpenList.Tests`） |
| 前端 | Vue 3.5 + TSX（`vue-jsx`）、TypeScript 5.9、Vite 8、Pinia、`@tanstack/vue-query`、Video.js 8、vxe-table、ECharts、自研 UI 组件（`frontend/src/ui`） |
| 桌面端 | Avalonia 12、CommunityToolkit.Mvvm |
| 构建与发布 | Cake.Sdk（`build/build.cs`）、pnpm 12、Node.js >= 22、GitHub Actions（`v*` tag 触发发布） |

---

## 项目结构

| 路径 | 说明 |
|---|---|
| `src/OpenList.Core` | 模型、`DriverBase`、驱动扩展接口、服务接口、自研 VFS（`OpenList.Vfs`）、配置对象 |
| `src/OpenList.Drivers` | 存储驱动实现：`Local/`、`S3/`、`WebDAV/`、`FtpSftpSmb/`、`Cloud/`、`Archive/` |
| `src/OpenList.Infrastructure` | EF Core `DbContext` 与模型映射、服务实现、JWT 认证、`MountService`、离线下载工具、限流与缩略图 |
| `src/OpenList.Media.Domain` | 媒体域实体 / 枚举 / DTO / 服务接口（不依赖 EF 与宿主） |
| `src/OpenList.Media` | 媒体域实现：服务、TMDB / 番号 / OpenSubtitles 提供者、`/api/media` 端点、后台任务 |
| `src/OpenList.Server` | ASP.NET 入口（`Program.cs`）、`Endpoints/`、`Middleware/`、宿主服务 |
| `src/OpenList.Cli` | 运维 CLI（`openlist`） |
| `src/OpenList.Desktop` | Avalonia 12 桌面端 |
| `src/OpenList.Migrations.Sqlite` / `.Postgres` | 两个数据库提供者各自的 EF Core 迁移 |
| `tests/OpenList.Tests` | 单元 / 集成 / 驱动 / 媒体 / 端点测试 |
| `frontend/` | Vue 3 SPA；`pnpm build` 直接把产物写到 `frontend/` 根（`index.html` + `assets/`） |
| `build/` | Cake 构建脚本（CI / 打包 / 发布） |
| `docs/` | 设计、方案、路线图与审计存档，索引见 [docs/README.md](docs/README.md) |

---

## 快速开始

### 环境要求

- [.NET SDK 10.0.100+](https://dotnet.microsoft.com/)（版本由 `global.json` 锁定）
- 构建前端时需要 Node.js >= 22 与 pnpm 12
- 可选：`ffmpeg`（缩略图与按需 HLS 转码需要；服务通过外部进程调用，未安装时相关功能自动降级为禁用）

### 构建与运行

```bash
dotnet build OpenList.slnx

# 首次或前端有改动时构建 SPA（产物落在 frontend/ 根目录）
pnpm -C frontend install
pnpm -C frontend build

# 启动服务，默认监听 http://0.0.0.0:5244
dotnet run --project src/OpenList.Server
```

首次访问时若库中还没有管理员，会进入 `/@init` 安装向导创建账号；也可以在 `appsettings.json` 或环境变量中设置 `AdminPassword` 自动建号（开发环境下默认密码为 `admin`）。

> **Windows Git Bash 提示**：`dotnet restore` / `dotnet build` 需要补 `ProgramFiles(x86)` 等环境变量，具体命令与 NuGet 镜像说明见 [AGENTS.md](AGENTS.md) 的「Build & Test」一节。

### 开发模式

分别启动后端与 Vite 开发服务器，前端把 `/api`、`/d`、`/p`、`/ad`、`/ap`、`/ae` 代理到 `DEV_PROXY_TARGET`（默认 `http://localhost:5244`）：

```bash
dotnet run --project src/OpenList.Server
pnpm -C frontend dev
```

### Docker

```bash
docker compose up -d            # 默认 SQLite
docker compose --profile postgres up -d
```

或直接 `docker build -t openlist-net .`。镜像内置构建好的前端与 ffmpeg，数据卷为 `/app/data`，默认端口 `5244`。

### 桌面端与 CLI

```bash
dotnet run --project src/OpenList.Desktop
```

`openlist`（不带子命令时转发启动 Web Server）：

```text
openlist admin info | set <password> | random
openlist storage list | info <id|mount-path> | enable <mount-path> | disable <mount-path> | delete <id> [--force]
openlist cancel2fa <username>
openlist db migrate [--source <sqlite-file>] [--force]   # SQLite 数据迁移到 PostgreSQL
openlist doctor                       # 配置 / 数据库 / 迁移 / 管理员 / 存储 / 服务端 / 日志 / 端口体检
openlist diagnostics [--output <zip>] # 诊断包：report.json + 脱敏配置 + 最近日志
openlist version
```

#### Rclone 本地挂载

桌面端负责 rclone 的安装、接入与运行控制：

- **安装**：主页「Rclone 管理」或「设置 → Rclone 存储」可一键安装 / 更新。桌面端从 GitHub Release 下载当前平台与架构的 rclone，解压到用户数据目录下的 `rclone/`（Windows 为 `%APPDATA%\OpenList.Desktop\rclone\`）并自动切换过去；也可以使用 PATH 中的 `rclone`，或在设置中填写自定义可执行文件路径。
- **接入**：「挂载」页新增远程时自动填入本机核心的 WebDAV 地址（`http://127.0.0.1:<端口>/dav`）与管理员凭据，可用「测试连接」执行 `rclone lsd` 验证。
- **运行**：每个挂载项对应一个 `rclone mount :webdav,url=...:` 子进程，由桌面端启动 / 卸载；开启自动挂载后，核心就绪时自动挂起，退出桌面端时统一停止。Windows 需要预先安装 [WinFsp](https://github.com/winfsp/winfsp/releases)。
- **手动命令**（不使用桌面端时）：

```bash
rclone obscure <password>
rclone mount :webdav,url=http://127.0.0.1:5244/dav: X: \
  --webdav-vendor other --vfs-cache-mode full \
  --webdav-user admin --webdav-pass <obscured>
```

### 发布打包

```bash
dotnet run build/build.cs -- --target=CI
dotnet run build/build.cs -- --target=Publish --semver=1.2.3
dotnet run build/build.cs -- --target=Package --app=desktop --rid=win-x64
```

支持的 `--target` / `--app` / `--rid` 参数与产物布局见 [AGENTS.md](AGENTS.md) 与 `build/build.cs`。

---

## 配置

主配置位于 `src/OpenList.Server/appsettings.json`，可用 `OpenList__` 前缀的环境变量覆盖任意键（例如 `OpenList__Database__Type=postgres`）。

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `Database.Type` | `sqlite` | `sqlite` 或 `postgres`（支持 `postgresql` 别名） |
| `Database.DBFile` | `data/data.db` | SQLite 数据文件路径 |
| `Scheme.Address` / `Scheme.HttpPort` | `0.0.0.0` / `5244` | 监听地址与端口 |
| `AdminUsername` / `AdminPassword` | `admin` / 空 | 首次启动自动建管理员；留空则走向导 |
| `JwtSecret` | 空 | 为空时启动自动生成并持久化 |
| `DistDir` | `../../frontend` | SPA 静态文件目录 |
| `Proxy` / `ProxyBypass` | 空 | 媒体刮削 / 字幕等出站代理，也可用启动参数 `--proxy` / `--proxy-bypass` |
| `FTP.Enable` / `SFTP.Enable` / `S3.Enable` | `false` | 内嵌协议服务端开关 |
| `SearchIndex` | `database` | 搜索索引后端 |
| `Log.*` / `Serilog` | 见文件 | 日志级别、滚动文件、请求日志过滤 |

站点名称、刮削源、转码与缩略图参数、限速、访客开关等运行期设置保存在数据库设置表，由管理台「设置」页维护。ffmpeg 路径优先级为设置项（`thumb_ffmpeg_path` / `transcode_ffmpeg_path`）→ `OPENLIST_FFMPEG` → `PATH`。

---

## 数据库与升级

- 表前缀默认 `x_`，数据库结构由 EF Core 迁移维护；SQLite 与 PostgreSQL 各有独立迁移工程，启动时执行 `MigrateAsync()`（并兼容 `EnsureCreated` 早期库的接管）。
- 修改模型后必须为两个提供者各生成一份迁移，不要手写建表 DDL；详细命令见 [AGENTS.md](AGENTS.md)。
- 整库逻辑备份 / 还原位于管理台「备份还原」（`/@manage/backup-restore`）。
- 忘记管理员密码的三条恢复路径：`POST /api/admin/user/reset_admin_password`、桌面端设置页、`openlist admin random`。

---

## 测试

```bash
dotnet test                                                    # TUnit 测试套件
pnpm -C frontend typecheck                                     # 前端类型检查
pnpm -C frontend test                                          # Vitest 单测
bash frontend/scripts/run-regression.sh                        # Playwright 端到端验收（真实后端）
```

端到端验收依赖前端构建产物、本地 Python 虚拟环境与 ffmpeg 等准备步骤，详见 [AGENTS.md](AGENTS.md)。

---

## 文档

完整文档索引与状态标注见 **[docs/README.md](docs/README.md)**。

| 文档 | 内容 |
|---|---|
| [docs/usage.md](docs/usage.md) | **使用指南**：部署与初始化、界面导览、文件与媒体库、播放、管理台、CLI、配置、升级排障与已知边界 |
| [docs/unified-media-product-plan.md](docs/unified-media-product-plan.md) | 长期主计划与实施日志（含各阶段交付记录与排障注记，§ 编号被源码注释引用） |
| [docs/media-backend-architecture.md](docs/media-backend-architecture.md) | 媒体域后端分层与职责边界 |
| [docs/code-source-chain.md](docs/code-source-chain.md) | 番号来源链（选源策略、置信度、缓存与出站代理） |
| [docs/thumbnail-service-plan.md](docs/thumbnail-service-plan.md) | 缩略图服务方案与实现记录 |
| [docs/video-playback-jellyfin-plan.md](docs/video-playback-jellyfin-plan.md) | 视频播放优化与 Jellyfin 兼容方案（M1 已落地，其余待实施） |
| [docs/peach-openlist-merge-plan.md](docs/peach-openlist-merge-plan.md) | OpenList × Peach 功能合并方案与进度复核 |
| [docs/high-value-media-roadmap-2026-12.md](docs/high-value-media-roadmap-2026-12.md) | 高价值媒体能力实施路线图（规划） |
| [docs/source-engine-design.md](docs/source-engine-design.md) | 通用数据源引擎设计（提案，未实施） |
| [AGENTS.md](AGENTS.md) | 开发、构建、测试与代码约定（面向贡献者与 AI 代理） |
| [CHANGELOG.md](CHANGELOG.md) | 版本更新日志 |

---

## 已知边界

- **云驱动**：仅移植 `AliyundriveOpen`（完整读写）与 `Pan115` / `PikPak`（只读云下载来源），Go 版其余云盘驱动尚未移植。
- **BitTorrent**：没有内置下载引擎；`/api/fs/torrent/*` 仅部分实现（解析 / 秒传），其余返回 501。
- **媒体扩展规划**：Jellyfin 客户端兼容为实验性实现——M1 / P0 播放整改、连续编码会话与 M2 统一播放服务（媒体探测、Direct Play / Remux / 仅音频转码决策与流式输出，Web 播放器已接入 `playback_plan`）已落地；`/jellyfin/*` 兼容路由需 `OPENLIST_JELLYFIN=1` 启用，未在 Android TV / 移动端真机完成全流程验证；NFO / 封面 / 字幕仅做到文件级互通；通用数据源引擎仍是设计提案；高价值媒体路线图处于规划阶段（备份还原、定时备份等能力已先行落地）。
- **搜索索引**：仅实现 `database` 持久化索引（`x_search_index`，文件写操作自动增量更新）；`bleve` 未实现，`none` / `bleve` 以及按修改时间排序均回落实时文件系统搜索。
- **驱动扩展接口**：`IFileSystemDirectUploader`、`IFileSystemWithDetails` 已定义但暂无驱动实现。
- **单用户模型**：分享、站内信、多用户 CRUD 与角色权限体系已移除。

---

## 参考与致谢

- [OpenList](https://github.com/OpenListTeam/OpenList) — 文件 / 驱动 / 协议层的行为基准
- [Peach](https://github.com/peach-mitao/peach) — 媒体库门面与个人媒体中心的产品模型参考
