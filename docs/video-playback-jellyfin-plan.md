# 视频播放优化与 Jellyfin 客户端兼容方案

审查日期 2026-12-12 · 状态为待实施方案 · 范围包括审查时工作区尚未提交的播放器与转码代码

## 1. 结论与边界

OpenList.Net 已有媒体库、VFS、签名视频流、观看会话和 FFmpeg 基础，具备实现 Jellyfin 客户端 API 子集的条件。**目前不能宣称 Jellyfin 客户端可以直接连接。** 现有 NFO、封面和字幕文件互通解决了磁盘元数据交换，客户端还需要服务器信息、登录、目录查询、播放协商和状态回写。

建议先修正现有播放问题，再让 Web 和 Jellyfin 共用播放决策、流输出及观看状态。首版以一个指定版本的 Jellyfin 客户端完成端到端播放为准。完整服务端管理 API、多用户体系、Emby 和 OpenSubsonic 兼容不在本方案验收范围内。

本文细化[高价值媒体路线图 §6](high-value-media-roadmap-2026-12.md#L217)的视频部分。原路线图的 10–17 日涵盖多个协议的最小实现，本文估算还包含播放内核、硬件加速和远程存储，两者范围有交集，不能直接相加。下文 P0–P3 表示本文内部优先级。

## 2. 审查依据与验证范围

| 领域 | 现有基础 | 后续缺口 |
|---|---|---|
| 存储与原画 | [签名直链、代理及 HEAD](../src/OpenList.Server/Endpoints/SignEndpoints.cs#L41) | 按驱动描述随机读取、直链有效期及并发能力 |
| 媒体信息 | [NFO 读入](../src/OpenList.Media/Services/MediaNfoReader.cs#L41)、[元数据写回](../src/OpenList.Media/Services/MediaMetadataService.cs#L21) | 技术轨道、章节、HDR、版本选择 |
| Web 播放 | [Video.js 换源](../frontend/src/components/player/VideoJsStage.tsx#L187)、[选集和错误状态](../frontend/src/pages/media/MediaPlayer.tsx#L281) | 自动恢复、轨道选择、跨端一致性 |
| 按需转码 | [本地文件解析与探测](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L190)、[HLS 清单](../src/OpenList.Infrastructure/Transcode/VideoQuality.cs#L48) | 时间线、实际分辨率、缓存治理、远程输入 |
| 观看状态 | [条目进度](../src/OpenList.Media.Domain/Domain/UserMediaState.cs#L39)、[会话文件 ID](../src/OpenList.Media.Domain/Domain/MediaWatchSession.cs#L34) | 按文件续播及多设备写回顺序 |
| 外部客户端 | [现有媒体 API](../src/OpenList.Media/Endpoints/MediaEndpoints.cs#L33) 使用项目自己的路由和响应模型 | 独立 Jellyfin 协议适配与客户端验收 |

### 2.1 已执行的验证

在 Windows PowerShell 下运行以下命令。测试项目构建结果为 0 警告、0 错误，筛选出的 9 项测试全部通过。

```powershell
dotnet build tests/OpenList.Tests --no-restore -v:q
dotnet tests/OpenList.Tests/bin/Debug/net10.0/OpenList.Tests.dll --treenode-filter '/*/*/*Transcode*/*'
```

[现有测试](../tests/OpenList.Tests/VideoTranscodeTests.cs#L12)覆盖档位过滤、分片计算、清单和本地驱动开关。另用合成视频复现当前缩放和分片参数，使用 FFprobe 读完每段所有帧。以下命令仅生成内存中的无音轨样本。

```powershell
# PowerShell 7.4+，原生进程间传递二进制流
foreach ($offset in 0, 6) {
    ffmpeg -hide_banner -nostdin -loglevel error -ss $offset -t 6 -f lavfi -i 'color=c=blue:s=1920x1080:r=25:d=14' -map 0:v:0 -sn -dn -vf 'scale=720:720:force_original_aspect_ratio=decrease:force_divisible_by=2' -c:v libx264 -preset veryfast -pix_fmt yuv420p -b:v 2500k -maxrate 2500k -bufsize 5000k -f mpegts pipe:1 |
        ffprobe -v error -count_frames -show_entries stream=width,height,start_time,nb_read_frames -of csv=p=0 pipe:0
}
```

| 输入起点 | 实际输出 | 起始时间戳 | 帧数 |
|---:|---:|---:|---:|
| 0 秒 | 720×406 | 1.480 秒 | 150 |
| 6 秒 | 720×406 | 1.480 秒 | 150 |

已确认缩放尺寸异常和独立编码时的时间戳重置。此实验没有经过完整 HTTP 播放链路，也没有验证音频、浏览器或电视端表现。未执行全量回归、硬件加速测试及 Jellyfin 客户端实机测试。下文的卡顿、黑屏和音画漂移属于待验证风险。

## 3. P0 播放整改

### 3.1 让清晰度和实际像素一致

[档位定义](../src/OpenList.Infrastructure/Transcode/VideoQuality.cs#L11)以短边为准，[编码参数](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L382)却将画面限制在正方形内。16∶9 视频选择 720P 时只有 720×406。

- 先处理旋转和像素宽高比，再按显示短边计算缩放比例。保持画面比例，尺寸按编码器要求取偶数，禁止放大。
- 更新转码缓存版本，避免继续命中旧尺寸的分片。
- 验收覆盖 1920×1080 → 1280×720、1080×1920 → 720×1280、超宽屏、旋转视频及低分辨率源。以实际编码输出为准。

### 3.2 保持 HLS 时间线连续

[每段独立启动 FFmpeg](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L377)，[清单生成逻辑](../src/OpenList.Infrastructure/Transcode/VideoQuality.cs#L90)没有标记时间戳重置。参见 [RFC 8216 §4.3.2.3](https://www.rfc-editor.org/rfc/rfc8216#section-4.3.2.3)。

- 短期让独立分片输出正确的时间偏移。若时间序列确实发生重置，在清单对应边界声明 `EXT-X-DISCONTINUITY`，并验证目标播放器表现。
- 中期按会话持续编码，顺序播放复用进程。拖动时优先命中已有分片，超出已编码窗口后从目标位置重启，隔离旧任务结果。
- 用含音频、可识别帧序号、非整数帧率及短尾段的样本检查音视频 PTS/DTS、关键帧、实际片长与清单一致性。验证跨段、反复拖动、切档及两小时播放。

### 3.3 换源与失败恢复

[当前错误分支](../frontend/src/pages/media/MediaPlayer.tsx#L281)会替换播放器区域。[清晰度切换](../frontend/src/components/player/VideoJsStage.tsx#L174)直接改写原地址并等待元数据。后续由服务端返回可用播放方案和地址，前端保留播放器外壳。

| 场景 | 恢复策略 |
|---|---|
| 网络中断或分片暂时失败 | 有限退避重试，恢复后回到最近有效位置 |
| 地址过期 | 重新取得播放地址，保留位置和选轨 |
| 容器不兼容 | 尝试无损转封装 |
| 仅音频不兼容 | 复制视频并转码音频 |
| 视频解码失败 | 有可用编码器时切换至兼容视频编码 |
| 手动切档失败 | 回到上一可用档位，提示原因 |
| 自动档带宽不足 | 按缓冲和吞吐量降档，稳定后再升档 |
| 无可用方案 | 显示具体原因、重试及可选操作 |

每次换源分配递增请求序号，忽略旧回调。保存播放位置、暂停状态、音量、倍速、字幕和全屏状态。首次续播与清晰度切换分别处理。每种方案限定尝试次数，避免循环切换。验收连续快速切档、暂停中切档、换集时网络请求乱序及失败重试。

### 3.4 按文件续播

[详情页起播](../frontend/src/pages/media/ItemDetail.tsx#L218)仅为第一个文件恢复条目进度，[结束处理](../frontend/src/pages/media/ItemDetail.tsx#L360)按条目标记已看。多集、分段影片和同一影片的不同版本需要区分。

| 数据层 | 责任 |
|---|---|
| MediaItem | 收藏、评分、聚合观看状态 |
| 文件观看状态 | 文件、位置、时长、已看、最后活动时间和首选音字幕轨 |
| PlaybackSession | 设备、会话标识、事件序号、实际观看时长及退出位置 |

- 继续观看优先定位最近未看完的集和文件。播完一集仅结束该集，按剧集顺序推荐下一集。多版本影片避免把不同版本当作连续剧集。
- 暂停、换集、关闭与播放结束时保存最终位置。结束事件优先于迟到的进度心跳，重复停止事件不得累计观看时长。
- 存量进度优先结合含 FileId 的历史会话归属。无法确定时保留原条目进度，避免复制给所有文件。
- 新增表或列时同步提供 SQLite 和 PostgreSQL 两套 EF 迁移。验证升级、重启、旧数据回读和跨端续播。

### 3.5 控制转码资源占用

[当前服务](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L69)使用时间清理和基于处理器数量的并发限制。[共享任务](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L171)在请求退出时检查完成状态，[编码执行](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L340)未绑定消费者生命周期。所有等待者提前退出时，任务完成后有残留风险。

建议让任务自身负责完成清理。单个请求取消不影响其他消费者，最后一个消费者离开后按宽限期回收。服务停止时终止子进程并处理临时文件。缓存键纳入源版本、编码参数、音轨、烧录字幕及生成器版本。活跃分片不参与淘汰。

| 初始配置建议 | 值 |
|---|---|
| CPU 并发 | 2，按基准测试调整 |
| GPU 并发 | 按设备及实际编码测试调整 |
| 缓存 | 可指定目录，建议上限 10 GB，LRU + TTL |
| 提前编码 | 60 秒，达到上限后暂停生产 |
| 暂停后停止预编码 | 30 秒 |
| 无消费者会话回收 | 60 秒 |

## 4. P1 统一播放服务

### 4.1 模块边界

建议先明确接口，再按依赖关系决定是否独立建项目。现有媒体模块管理目录和观看状态，播放模块管理媒体输入、探测、决策、转码与流输出，兼容模块仅适配协议。

```mermaid
flowchart TD
    Web[OpenList Web] --> API[现有 Media API]
    Client[Jellyfin 客户端] --> Adapter[OpenList.Compatibility.Jellyfin]
    API --> Media[媒体目录与观看状态]
    Adapter --> Media
    API --> Playback[OpenList.Playback]
    Adapter --> Playback
    Playback --> Input[统一媒体输入]
    Playback --> FFmpeg[FFmpeg 转封装与转码]
    Input --> VFS[OpenList VFS]
    Media --> DB[(SQLite / PostgreSQL)]
```

建议拆出公共 FFmpeg 工具配置，保留通用进程执行器，分离缩略图和播放策略。前端沿用 Video.js 与现有样式，将换源、字幕、音轨、手势和播放统计逐步拆分，减少组件间重复状态。

### 4.2 媒体探测与播放决策

扩展[现有探测](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L232)，本地媒体扫描期采集，远程文件按需采集。以文件身份、大小及修改时间或驱动提供的版本标识失效。

| 信息 | 字段 |
|---|---|
| 文件与容器 | 容器、大小、片长、总码率、版本、随机读取能力 |
| 视频 | 编码、Profile、Level、分辨率、旋转、帧率、像素宽高比、位深、色彩和 HDR 标记 |
| 音轨 | 流编号、编码、声道、采样率、语言、标题、默认标记 |
| 字幕 | 流编号、内封或外挂、格式、语言、默认及强制标记 |
| 章节 | 标题、起止时间 |

将源媒体信息、客户端声明能力、所选音字幕轨、最大码率和服务端资源共同传入播放决策。返回播放模式、可选源、轨道、地址、会话 ID 和选择原因。参见 [Jellyfin 转码能力协商](https://jellyfin.org/docs/general/post-install/transcoding/)。

| 顺序 | 模式 | 适用条件 |
|---:|---|---|
| 1 | Direct Play | 容器、选中轨道、码率及显示能力均满足 |
| 2 | Remux | 仅封装不兼容，音视频均可复制 |
| 3 | 仅音频转码 | 视频可复制，音频需要转换 |
| 4 | GPU 视频转码 | 视频不兼容、限码率、需要色调映射或字幕烧录，且设备通过测试 |
| 5 | CPU 视频转码 | 缺少可用硬件路径且资源允许 |

例：MKV 中的 H.264 可解码但 DTS 不兼容时，优先复制视频并将音频转为 AAC，按客户端能力选择容器。不要把所有 MKV 统一转成 H.264。

### 4.3 硬件加速与自适应码率

优先验证 Intel QSV、NVIDIA NVENC/NVDEC、AMD AMF，后续按部署平台验证 VAAPI、VideoToolbox。管理端分别展示编解码、滤镜和 HDR → SDR 测试结果。仅枚举编码器不能证明当前设备可以成功处理目标样本。

保留手动档位，增加自动档。HLS Master Playlist 仅公布服务端可提供的变体，统一关键帧和时间线，按实际请求生成。以下为待基准测试的初始视频码率。

| 档位 | 原画 | 4K | 1440P | 1080P 高 | 1080P | 720P | 480P | 360P |
|---|---|---|---|---|---|---|---|---|
| Mbps | 源码率 | 12–25 | 8–12 | 8 | 5 | 2.5 | 1.2 | 0.64 |

允许按设备记忆选择，分别配置局域网、外网和移动网络上限。明确区分用户手动锁档与自动策略，转码关闭时不展示不可用档位。

### 4.4 播放器功能

| 优先级 | 功能与验收重点 |
|---|---|
| P1 | 音轨切换与语言记忆、字幕选择、时间偏移、音画同步、倍速记忆。换源后恢复选项 |
| P1 | 手动片头片尾区间、可取消连播倒计时、进度缩略图、画中画 |
| P1 | 移动端双击快进快退、长按临时倍速、进度手势，亮度和音量按平台能力开放 |
| P2 | 章节跳转、A-B 循环、跨设备播放队列、播放统计、DLNA 投屏 |
| P3 | 自动片头片尾识别，优先验证误跳率及人工修正体验 |

字幕优先使用 WebVTT。SRT 按需转换，内封文本轨提取并缓存。ASS/SSA 评估 libass WASM 的字体、性能与授权条件。PGS/VobSub 根据终端能力选择原生显示、专用渲染或烧录。保留外挂匹配，支持强制字幕、双语、字号、描边、背景、位置及偏移记忆。

## 5. P2 Jellyfin 客户端 API 兼容

### 5.1 先锁定验收客户端

建议首选 Jellyfin Android TV，记录客户端版本、操作系统、播放器内核及对照服务端版本。随后扩展至 Jellyfin Mobile、Swiftfin、Jellyfin MPV Shim。全部为候选目标，尚未完成实机验证。

先对照指定版本的 API 定义和实际客户端行为，冻结路由、参数、响应字段、错误码及可选能力。下表为候选集合，部分路径存在版本差异。官方源码链接指向主分支，实施时应固定到对应版本。

| 阶段 | 候选请求 | 验收结果 |
|---|---|---|
| 连接与登录 | `GET /System/Info/Public`、`GET /System/Info`、`GET /Users/Public`、`POST /Users/AuthenticateByName`、`GET /Users/Me`、`GET /Branding/Configuration`、`POST /Sessions/Capabilities/Full` | 客户端可添加服务器、登录并识别设备 |
| 目录与图片 | `GET /UserViews`、`/Items`、`/Items/{id}`、`/Items/{id}/Images/{type}`、`/Items/Latest`、`/UserItems/Resume`、`/Search/Hints` | 可分页浏览、搜索、查看海报和继续观看 |
| 剧集 | `GET /Shows/{id}/Seasons`、`/Shows/{id}/Episodes`、`/Shows/NextUp` | 季集顺序、下一集和观看状态正确 |
| 播放协商 | `GET/POST /Items/{id}/PlaybackInfo` | 返回真实 MediaSources、MediaStreams、播放模式与会话标识 |
| 媒体流 | `/Videos/{id}/stream`、`/Videos/{id}/stream.{container}`、`/Videos/{id}/master.m3u8`、`/Videos/{id}/main.m3u8`、分片和字幕流 | 验证 HEAD、Range、MIME、拖动、切轨、取消及关闭转码 |
| 进度 | `POST /Sessions/Playing`、`/Sessions/Playing/Progress`、`/Sessions/Playing/Stopped` | 在电视端暂停或退出，Web 从同一文件和位置继续 |
| 状态 | `POST/DELETE /UserPlayedItems/{id}`、`/UserFavoriteItems/{id}` | 已看和收藏跨端一致，重复请求幂等 |

按客户端实际调用补充旧版 `/Users/{userId}/...` 路由。自动发现、WebSocket、远程控制及 Quick Connect 单独评估，若目标客户端启动依赖其中某项则提前处理。

参考 Jellyfin 官方源码：[SystemController](https://github.com/jellyfin/jellyfin/blob/master/Jellyfin.Api/Controllers/SystemController.cs)、[MediaInfoController](https://github.com/jellyfin/jellyfin/blob/master/Jellyfin.Api/Controllers/MediaInfoController.cs)、[VideosController](https://github.com/jellyfin/jellyfin/blob/master/Jellyfin.Api/Controllers/VideosController.cs)、[PlaystateController](https://github.com/jellyfin/jellyfin/blob/master/Jellyfin.Api/Controllers/PlaystateController.cs)。

### 5.2 映射与部署

- **稳定标识**。将库、条目、季、集、文件等不同类型的内部 ID 映射为稳定 GUID，服务器重启和常规重扫后保持一致。区分剧集与同片多版本。
- **响应契约**。使用独立 DTO、字段大小写、错误码和日期格式。避免套用现有 Resp&lt;T&gt;。1 秒等于 10,000,000 Ticks，在协议边界统一转换并处理未知时长。
- **媒体映射**。文件对应 MediaSourceInfo，轨道对应 MediaStream，PlaySessionId 关联统一会话。跨设备更新沿用文件级进度规则。
- **身份边界**。保持单管理员模型。建议提供独立、可撤销的设备访问凭据，仅用于授权的媒体接口，禁止用于管理后台。公开握手只提供必要信息，媒体数据不继承 Web 游客开关。日志避免记录敏感凭据和完整签名地址。
- **路由**。建议兼容服务默认关闭，启用后优先提供独立端口的根路径，8096 仅为示例。可选子路径部署需验证反向代理、图片和分片地址。隔离 [SPA 回落](../src/OpenList.Server/Program.cs#L536)，未知 API 不得返回首页 HTML。
- **能力声明**。只公布实际可用能力。未实现的接口按契约明确返回错误，只有结果确实为空时才返回空集合。

### 5.3 发布条件

先完成登录、浏览、搜索、详情、海报、原画播放、拖动、字幕、进度和收藏闭环，再开放转码与多设备扩展。支持矩阵逐项记录客户端版本、样本、预期、结果及已知限制。没有真实客户端验收时，只能标注“契约测试通过，真机待验”。

## 6. P3 远程存储与配套能力

[当前转码输入](../src/OpenList.Infrastructure/Transcode/VideoTranscodeService.cs#L190)要求驱动能提供本地物理路径。建议先保留本地快路径，再为 WebDAV、SMB、SFTP、S3 和云盘提供统一输入能力描述。

1. 探测文件长度、版本、可否随机读取、直链期限及驱动并发限制，选择直放、代理或受控转码输入。
2. 支持按需分块缓存、相邻块预读、重复读取复用。拖动后取消无用预读，避免默认下载完整视频。
3. 地址失效时重新解析，核对源版本后从原偏移续接。不可随机读取的源明确限制拖动能力。
4. 分别统计远程流量、缓存命中率、首帧耗时和转码速度。按驱动逐个验收，不把本地播放结论外推到云盘。

配套管理页建议展示正在播放、设备、转码模式与原因、FFmpeg 速度、网络吞吐、缓存占用及失败原因。播放器信息面板展示实际编码、分辨率、帧率、动态范围、音轨、字幕、缓冲和丢帧。无法取得的指标显示未知。

媒体库另行评估增量扫描、多版本合并、重复影片和缺集检测、刮削人工修正、集合、预告片、智能列表及技术参数筛选。先核查已有能力，避免重复开发。

## 7. 验收矩阵与建议指标

| 样本或操作 | 核心断言 |
|---|---|
| MP4 H.264/AAC | 兼容客户端直放，不启动视频编码 |
| MKV H.264/AAC、MKV H.264/DTS | 依能力验证转封装和仅音频转码，保留原视频 |
| 4K HEVC HDR10、AV1 10bit | 验证硬件路径、软件回退及 SDR 显示结果 |
| 多音轨、内封 ASS、PGS、外挂 SRT | 切轨正确，字幕同步，换源后选择保留 |
| 旋转竖屏、超宽屏、低分辨率 | 短边符合档位，比例正确，不放大 |
| 长片、非整数帧率、短尾段 | 连续播放、跨段和拖动后无累计音画漂移 |
| 多集、多版本、两个客户端交替播放 | 文件归属正确，停止幂等，迟到事件不覆盖已看 |
| 并发、取消、缓存满、进程异常退出 | 共享任务不误杀，临时文件与资源回收，可重新播放 |
| 远程挂载、弱网、地址刷新 | 限制预读流量，恢复位置正确，失败原因可见 |

以下为建议目标，尚无整机性能基线。固定硬件、驱动、客户端版本、网络和媒体样本，分开记录冷缓存与热缓存。首帧从点击播放计至画面呈现，拖动从释放进度条计至目标画面恢复。记录样本数、失败率和 P95，失败请求单列。

| 指标 | 初始目标 |
|---|---:|
| 本地原画首帧 P95 | ≤ 1.5 秒 |
| 本地原画拖动恢复 P95 | ≤ 1 秒 |
| 硬件转码首帧 P95 | ≤ 4 秒 |
| 清晰度切换恢复 P95 | ≤ 3 秒 |
| 正常退出后的续播误差 | ≤ 2 秒 |
| 无消费者后的资源回收 | ≤ 60 秒 |
| 两小时连续播放 | 无累计音画漂移 |
| 指定 Jellyfin 客户端 | 首版约定用例全部通过 |

## 8. 实施顺序与估算

按单人全职开发并包含基础测试估算。硬件与客户端可用性、远程驱动差异和字幕渲染方案会影响实际周期。

| 阶段 | 交付及验收重点 | 工作日 |
|---|---|---:|
| M1 | 分辨率、分片时间线、失败恢复、文件续播及任务回收 | 3–5 |
| M2 | 探测、统一播放决策、无损转封装、仅音频转码 | 5–8 |
| M3 | 连续转码会话、硬件加速、缓存治理及自动档 | 6–10 |
| M4 | 多音轨、字幕、手势、连播与播放信息 | 5–8 |
| M5 | Jellyfin 登录、媒体库、搜索、季集与图片 | 4–7 |
| M6 | Jellyfin 播放协商、流输出、进度与收藏同步 | 5–8 |
| M7 | 远程输入、分块缓存、云盘转码 | 5–9 |
| M8 | 管理后台、性能调优、多客户端回归及支持矩阵 | 5–8 |
| **合计** | **本方案首版范围** | **38–63** |

建议分四次发布。M1 先交付稳定性修复。M2–M4 交付统一播放能力。M5–M6 完成首个 Jellyfin 客户端闭环。M7–M8 再扩展远程来源和多客户端覆盖。目标客户端的版本与关键请求可在 M2 设计时提前确认，减少播放接口返工。
