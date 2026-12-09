# 更新日志

本项目遵循语义化版本，发布包由 `v*` tag 触发构建（见 `.github/workflows/release.yml`）。
格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，日期为 tag 创建日期。

## [0.6.0-beta.17] - 2026-12-09

### 变更

- **深色主题去紫调，改中性黑灰阶**（雾白紫 v2.0 / v2.1 终稿）。此前浅色已对齐雾白紫，深色却还是 v1.x 的紫调实色海拔（`#1B1729` / `#221D33` / `#342D4B`），紫色铺满画布、卡片与描边，和浅色侧不成体系。现在：
  - 画布 `#0E0E0E` / 侧栏 `#171717` / 卡片 `#202020` / 浮层 `#2C2C2C`；描边 `#2E2E2E` → `#4D4D4D`；文字 `#EDEDED` / `#B3B3B3` / `#969696` / `#757575` / `#4D4D4D`；品牌实底上的文字 `#050505`（8.98:1）。**紫色只保留为主色与点缀**，不再作为背景海拔。浅色未改。
  - 品牌阶梯 `useBrandColor` 的暗色 7/8/9 档由「实色紫阶」改为**透明紫淡染**（26% / 16% / 12%），自定义主色也按同一规则算 rgba —— 中性黑底上不会再出现一整块脏紫。
  - 新增语义令牌并接入原本零散的硬编码：`--ol-bg-glass`（顶栏毛玻璃 78% 雾白 / 82% 中性黑 + blur 16）、`--ol-bg-backdrop`（登录页遮罩）、`--ol-deep-1/2`（hero、详情头图、海报深底、剧院）、`--ol-toast-bg`（反馈浮层与卡片分档）。5 处写死的 `#120f1c` / `#221d33` / `#1b1729` 全部收进 `--ol-deep-*`。
  - 分层修正：暗色侧栏（管理台 + 媒体门面）显式落 `#171717`，与卡片 `#202020` 拉开；弹窗改站浮层海拔 `#2C2C2C` + `#404040` 描边（原来的 `#2E2E2E` 在它上面只有 1.03:1，等于没有边界）。

### 修复

- **开关与海报块的无障碍收口**：`ui-switch` 白滑块在浅灰 / 淡紫轨上原本只有 1.4~2.9:1，补 1px 品牌描边把边界提到 5:1；禁用态从 `opacity: .55` 改为实色降级（透明会透出底层杂色）。暗色海报占位块补 1px 描边，不再融进画布。

## [0.6.0-beta.16] - 2026-12-09

### 变更

- **刮削入口从客户侧收口到管理台**（代码随 `0.6.0-beta.14` 发出，本条为补记，并更正同批已失效的描述）：新增「媒体条目」页（`/@manage/media-items`，管理台 → 媒体库 → 工具栏「媒体条目」进入，不占侧栏位），支持按媒体库 / 状态 / 关键词筛选与分页，行内「刮削这条」走单条同步接口，点「视频文件」展开面板后可对**单个视频**「刮削此视频」（按文件名检索，适合目录名不可靠或一个目录混装多部的情况）并逐个开关「参与刮削」。客户访问界面同时移除浏览页「选择模式 / 刮削选中 / 批次进度」与详情页「刮削」「刮削此视频」「参与刮削」入口 —— 客户侧只负责浏览与播放，元数据维护收敛为管理动作。`ScrapeDialog` 组件与 `mediaScrapeItem` / `mediaScrapeItems` / `mediaSetFileScrape` 等封装全部保留，恢复入口只需改几行 JSX。
  - 因此 `0.6.0-beta.13` 中「详情页可只刮某个视频」「媒体库新增选择模式，勾选条目后只刮选中的」两条所指的**客户侧入口已不存在**，同等能力现在在管理台「媒体条目」页；批量刮削仍可用整库刮削，单条 / 单文件用新页面。
  - 单条与单文件都是同步接口，失败原因（未匹配、源未配置、FC2 需 Cookie）由后端原文透出；失败同样会刷新列表，因为未匹配会把条目状态落成「未匹配」。

## [0.6.0-beta.15] - 2026-12-09

### 修复

- **补齐「雾白紫」收尾三处**（0.6.0-beta.13 换令牌时漏掉的部分）：
  - `favicon.svg` 仍是旧的高饱和紫罗兰 `#7c4dff`（点缀还是 `#c9b0ff`），与站点配色对不上；换成暮霭深紫 `#3b3355` 底 + 雾白圆环 / 播放三角 + 晨曦微金点，16px 下轮廓更清楚。
  - 22 处「主色当正文」还在用 `--ol-brand`：烟霞紫压白底只有 2.95:1，达不到 AA。统一换成已有的 `--ol-brand-text`（浅色 violet-700 `#6f5fa0` = 5.50:1，深色自动向白提亮），涉及顶栏链接 / 面包屑 / 文件名 hover、Markdown 链接、播放列表当前集、抽屉与归档 / 种子图标等；播放器进度点这类「品牌实心件」保持 `--ol-brand`，不跟着变深。
  - 6 处品牌实底上的白字改 `--ol-text-on-brand`：顶栏 logo、登录 logo、媒体外壳 logo、媒体首屏 logo 首字母（上一版继承正文色，深色主题下近白压浅紫会糊掉）、「已关注」徽章（继承基类的 `#fff`）、弹幕面板主按钮。

## [0.6.0-beta.14] - 2026-12-09

### 新增

- **播放器换成「B 站观感」+ 弹幕**：控制条按 B 站习惯重排，新增弹幕开关、弹幕设置、宽屏、全屏四个自定义按钮；单击延迟 220ms 切换播放（给双击让路），双击全屏的是**播放器外壳**而不是 `player.el()`（否则弹幕画布不在全屏元素里），3 秒无操作收起控制条，键位补齐（空格 / ←→ / ↑↓ / M / F / D / `[` `]`）。新增 Canvas 弹幕引擎（轨道预排布 + 游标二分、透明度 / 字号 / 速度 / 显示区域 / 屏蔽词可调，偏好存 localStorage）。弹幕来源两条：视频同目录的 `.danmaku.xml` / `.json` 自动加载；B 站按 BV 号 / av 号 / 链接**手动**拉取（服务端代理带 Referer），可直接落盘到视频同目录的 `<视频名>.danmaku.xml`，再次拉取即覆盖更新。宽屏模式右侧新增选集列表，切集不再需要退出宽屏。

### 变更

- **版本号改由 git tag 直接决定，移除 GitVersion**：GitVersion 的预发布序号随提交数自增，`v0.6.0-beta.2` 之后累积 11 个提交就直接算成 `beta.13`，于是每次发布都跳过一批序号，tag 号与计算结果也永远对不上。现在规则只有两条：tag 构建用 tag 本身（`v1.2.3` → `1.2.3`），其它构建用 `<最近 tag>-edge.<shortsha>`（无 tag 时 `0.0.0-edge.<sha>`），一眼能区分「正式版本」和「某次提交的临时构建」。规则集中在新增的 `.github/scripts/resolve-version.sh`，CI 与本地共用（`bash .github/scripts/resolve-version.sh` 可自查）；`build/build.cs` 的 `--target=Version` 用同一套规则，不再 `dotnet tool restore`。顺带删掉 `GitVersion.yml` 与 `.config/dotnet-tools.json` 里的 `gitversion.tool`，`resolve-version` 作业也不再需要 .NET SDK（省掉一次 setup + tool restore）。

## [0.6.0-beta.13] - 2026-12-08

### 新增

- **品牌配色换成「雾白紫」跨端设计系统**：主色由高饱和紫罗兰 `#7C4DFF` 换为烟霞紫 `#9D8EC7`，品牌底上的文字改用暮霭深紫 `#221D33`（5.52:1；白字压在 `#9D8EC7` 上只有 2.95:1，因此全局不再用白字）。前端在 token 层整份重写：品牌 11 阶、晨曦微金 6 阶、语义色双轨（`-text` / `-subtle`）、深色主题改紫调实色海拔、焦点环换 2px 实色以达 ≥3:1；桌面端 Avalonia 浅/深两套字典同步换色，主按钮与压在品牌底上的图标一律改深紫前景。自定义主色时按亮度自动挑 on-brand 前景，旧主色自动迁移到新调色板。
- **刮削三种粒度 + 刮削源可选**：详情页可只刮某个视频（搜索词取文件名解析出的标题与年份，不再用条目名，且不受该文件「参与批量刮削」开关限制）；媒体库新增选择模式，勾选条目后只刮选中的（后台任务、单批上限 200 条、可按 run key 回读进度）；三处入口共用同一个源选择对话框，可指定 TMDB 或番号源，未配置的源置灰并指出缺哪个设置项。三种粒度收敛到同一条实现，字段归属与封面 / NFO 写回口径一致。
- **整库逻辑备份与还原**：按表导出 `payload.bin` + 清单（记录 schema 迁移、排除表与告警），可选口令加密（AES-GCM 分块 + PBKDF2 21 万次）；上传上限 4 GiB、解压上限 16 GiB。还原期间挂起扫描与下载监听等后台任务，还原后作废旧令牌强制重新登录。
- **媒体库白 / 黑名单**：扫描按库配置的路径白 / 黑名单过滤（`MediaLibraryFilter`），条目内每个文件也可单独开关是否参与刮削。
- **PDF 预览改用 pdf.js 渲染**：不再依赖浏览器内嵌阅读器，带翻页与缩放。
- **JavDB 登录墙降级**：命中登录墙时降级处理，不再让整条番号源链失败。
- **视频预览剧院模式**：预览页可切剧院模式，播放列表改竖排，全屏状态有独立指示。

### 修复

- **桌面端设置页改密后首页不同步**：设置页只调了服务端 `reset_admin_password`，没有回写本机的 `AppSettings.AdminPassword`，首页「登录凭据」卡片（以及「复制密码」、下次自动登录、首页「重置密码」的兜底登录）都还在用旧密码。现在改密成功后把新密码写回本机并 `Save()`，由新增的 `AppSettings.AdminCredentialsChanged` 广播让首页立即刷新；切回首页时也会重读一次，覆盖网页端改密 / 核心日志读到新密码这类外部变更。顺带把设置页硬编码的 `admin` 登录名换成本机记录的管理员名。
- **存储编辑页不显示已保存配置**：编辑态回填原先只反序列化 `addition`，而挂载路径 / 排序 / 备注 / 网页代理 / WebDAV 策略 / 启用签名 / 文件夹位置 / 排序字段与方向是 `x_storages` 的独立列，导致这些格子始终停在默认值（挂载路径空白、排序 0、开关全关）；改为「列 + addition」两条来源回填，并按字段类型归一旧数据里的字符串数字 / 布尔。同时去掉 `driver` 上的 watcher —— 它在回填之后的微任务里又跑一遍 `applyDefaults()`，会把刚填好的值抹掉。

## [0.5.0-beta.16] - 2026-12-03

### 变更

- **前端三套门面视觉重构**：统一精炼雾白紫配色，重排媒体门面 / 文件门面 / 管理台布局与响应式细节，卡片、表格与弹窗观感同步收敛。
- **桌面端界面重构**：新增「暖纸画布 + 钴蓝电光」设计系统（浅 / 深双主题），重做侧栏品牌区与导航高亮；首页改为控制台布局（核心状态、实时指标、登录凭据、心跳与进程监控），图表增加面积渐变与末点光晕。
- 桌面端浅色主题侧栏改为与内容区同色系的暖纸色，并移除首页底部的文档资源卡。

## [0.5.0-beta.15] - 2026-12-03

### 新增

- **播放器切换为 Video.js**：控制条、倍速、字幕轨道与时间轴预览统一由 `VideoJsStage` 提供，媒体播放页与文件预览共用同一实现。
- **115 / PikPak 云离线下载**（P1-4）：
  - Core 新增 `IOfflineDownloadDriver`（提交 / 列表 / 删除云任务），由 `Pan115Driver`、`PikPakDriver` 实现；
  - 新增 `CloudOfflineTool`，在 `115_temp_dir` / `pikpak_temp_dir` 下为每个任务建云端子目录，轮询完成后取回产物，再走既有 transfer 阶段；
  - 115 的「添加任务」使用 `lixian.115.com` 的 m115 加密报文（`M115Crypto`，移植自 `SheltonZhu/115driver`）；
  - 工具在 `/api/public/offline_download_tools` 中以 `115 Cloud` / `PikPak` 暴露，新增任务类型 `115_down` / `115_transfer` / `pikpak_down` / `pikpak_transfer`，前端任务中心同步展示。
  - 注意：两条链路尚未在真实账号上验证。

### 修复

- 注册 `media_code_api_url` 设置项并补齐媒体设置文案，避免设置页出现未翻译键与保存后失效。

## [0.5.0-beta.14] - 2026-12-02

### 新增

- **接入迅雷下载**（thunder:// 推送与云离线工具）：
  - 前端文件行 / 右键菜单 / 手机端「更多」新增「用迅雷下载」，直链转 `thunder://` 交给本机客户端；
  - 后端新增 Thunder 离线下载工具：refresh_token 续期、验证码签名、任务增删查，产物取回后走 transfer；
  - 新增 `thunder_refresh_token` / `device_id` / `offline_parent_id` 设置与 Thunder 工具发现；
  - 新增 `IOfflineDownloadFetcher` 与 `thunder_down` / `thunder_transfer` 任务类型，补充 9 个迅雷工具单测。

## [0.5.0-beta.13] - 2026-12-01

### 新增

- **人物身份治理**：新增 `IMediaPersonService` / `MediaPersonService`，支持别名整体替换与人物合并（旧 id 沿合并链解析到目标），补 `/api/media/persons/{id}/{merge,aliases}`。
- **元数据复核**：新增 `IMediaReviewService` / `MediaReviewService` 与字段所有权（manual 优先），补 `/api/media/review/*` 与前端 MediaReview 管理页。
- **字幕**：`ISubtitleService` 增加条目字幕列表与原文读取，播放器支持字幕轨道切换。
- **CLI**：新增 `diagnostics` 诊断包命令（`report.json` + 脱敏配置 + 最近日志）。
- 迁移 `AddMediaReviewAndPersonMerge`（sqlite + postgres 各一份）；桌面端本地化文案与启动流程更新。

## [0.5.0-beta.12] - 2026-11-30

### 变更

- 紫色主题界面强化：氛围光、品牌渐变与层次统一。

## [0.5.0-beta.11] - 2026-11-30

### 变更

- CI 拆分：`main` 分支只构建并跑单元测试，打包改由 `v*` tag 发布触发。

## [0.5.0-beta.10] - 2026-11-28

### 变更

- 前端整体观感对齐 shadcn/ui，移除 Element Plus，表格引擎保留 vxe。

[未发布]: https://github.com/lytree/OpenList.Net/compare/v0.6.0-beta.13...main
[0.6.0-beta.13]: https://github.com/lytree/OpenList.Net/releases/tag/v0.6.0-beta.13
[0.5.0-beta.16]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.16
[0.5.0-beta.15]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.15
[0.5.0-beta.14]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.14
[0.5.0-beta.13]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.13
[0.5.0-beta.12]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.12
[0.5.0-beta.11]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.11
[0.5.0-beta.10]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.10
