# 文档索引

本目录存放 OpenList.Net 的架构说明、功能方案、实施记录与历史审计存档。入口类文档请看仓库根目录的 [README.md](../README.md)，开发与构建约定见 [AGENTS.md](../AGENTS.md)，版本变更见 [CHANGELOG.md](../CHANGELOG.md)。

> **维护约定**
>
> 1. 本文档目录**不移动、不改名**已有文件：`AGENTS.md`、`CHANGELOG.md` 与源码注释大量引用旧路径与 `§` 编号（如 `unified-media-product-plan.md` §44）。新增文档前先 `grep "docs/"` 检查引用。
> 2. 超出时效的文档不删除，在文首标注状态并归入「存档」，保留问题背景与决策记录。
> 3. 新的实现记录优先追加到对应专题文档的「实施记录」章节；主计划只保留跨域决策与长线日志。
> 4. 文档状态变化时同步更新本索引。

## 状态图例

| 状态 | 含义 |
|---|---|
| **现行** | 描述当前实现或架构，可据此开发 |
| **已实施** | 方案已落地，文档保留为专题说明与实现记录 |
| **部分实施** | 方案中部分里程碑已落地，其余待排期 |
| **规划** | 未实施或未全部实施的计划 / 路线图，不代表承诺 |
| **存档** | 历史快照或已失效的选型记录，仅作追溯 |

## 目录

### 使用文档

| 文档 | 状态 | 最后更新 | 内容 |
|---|---|---|---|
| [usage.md](usage.md) | 现行 | 2026-12-30 | 面向使用者与部署者的使用指南：部署与首次初始化、三个门面导览、存储与文件、媒体库与整理、个人观看与播放、管理台与设置、CLI、配置、升级排障与已知边界（对应当前版本 v0.15.0） |
| [media-library-guide.md](media-library-guide.md) | 现行 | 2026-12-30 | 媒体库与刮削使用指南：添加媒体库（表单字段、命名识别、扫描、剧集目录）、刮削源配置（TMDB / 番号来源链 / 离线开关）、整库与单条 / 按文件刮削、字段所有权、人工复核与常见问题 |
| [media-root-rollout.md](media-root-rollout.md) | 实施中 | 2026-12-30 | 多存储根草稿、后续激活及内容分级权限实施边界 |

### 架构

| 文档 | 状态 | 最后更新 | 内容 |
|---|---|---|---|
| [media-backend-architecture.md](media-backend-architecture.md) | 现行 | 2026-12-07 | 媒体域后端分层：`OpenList.Media.Domain` / `OpenList.Media` / `Infrastructure` / `Server` 的依赖方向、职责边界、请求链路、数据表与迁移、扫描子域拆分 |

### 专题与实现记录

[媒体播放与自定义资料](media-workbench.md)（2026-12-17）记录文件级续播、组合筛选、来源优先级、批量预览、规则历史及降级注意事项。

| 文档 | 状态 | 最后更新 | 内容 |
|---|---|---|---|
| [code-source-chain.md](code-source-chain.md) | 已实施 | 2026-12-30 | 番号来源链：支持站点、按番号形态选源与置信度、设置项与出站代理、缓存、新增来源步骤 |
| [media-scrape-logic.md](media-scrape-logic.md) | 现行 | 2026-12-30 | 媒体库四种类型（电影 / 剧集恒走 TMDB、番号走来源链、混合库自定义规则且默认不刮削）的刮削逻辑：条目类型判定、选源规则、混合库规则方案、置信度与候选、字段所有权、批量差异与原因码 |
| [media-person-review-subtitle-api.md](media-person-review-subtitle-api.md) | 已实施 | 2026-12-02 | 人物合并与别名、字段所有权与人工复核、字幕列表与原文读取接口说明 |
| [thumbnail-service-plan.md](thumbnail-service-plan.md) | 已实施 | 2026-11-16 | 缩略图服务：外部 ffmpeg / PDFium 生成、缓存键、并发与降级、列表槽位与 E2E 记录 |
| [video-playback-jellyfin-plan.md](video-playback-jellyfin-plan.md) | 部分实施 | 2026-12-16 | 视频播放优化与 Jellyfin 客户端兼容：M1 / P0 播放整改、连续编码会话与 M2（媒体探测 / 统一播放决策 / Remux / 仅音频转码 + Web 播放器接入 `playback_plan`）已落地（§9），部分播放器工具和实验性 `/jellyfin` 路由已接入，完整客户端兼容性待验证 |

### 主计划与方案

| 文档 | 状态 | 最后更新 | 内容 |
|---|---|---|---|
| [资源库与媒体库联动及插件设计](media-resource-plugins/README.md) | 部分实施 | 2027-01-01 | [资源身份与跨库权限](media-resource-plugins/01-resource-model.md)、[七类插件 SDK](media-resource-plugins/02-plugin-sdk.md)、[管理界面与 API](media-resource-plugins/03-api-and-ui.md)、[分期实施与迁移验收](media-resource-plugins/04-implementation-plan.md)。首期插件 SDK / 宿主 / 管理 API 与页面 / 官方示例已落地，见[落地记录](media-resource-plugins/05-implementation-status.md) |
| [project-development-spec-2026-12.md](project-development-spec-2026-12.md) | 部分实施 | 2026-12-27 | 文件与媒体协同开发手册，含任务依赖、接口契约、数据模型、迁移回退与 19 组验收场景。A1 扫描保护已落地（不完整扫描不删记录、旧孤儿清理入口按保留判定拒绝未复核移除）；A2 挂载状态已落地（运行时快照 `GET /api/admin/storage/runtime`、挂载代次与脱敏原因、扫描/清理挂载范围核对、存储页与媒体库失败行展示）；A3–E1 待实施，见 §11.4 |
| [project-audit-and-roadmap-2026-12.md](project-audit-and-roadmap-2026-12.md) | 规划 | 2026-12-26 | 对照 OpenList 与 Peach 的项目审计，含 14 项改进建议、5 项产品决定及 P0 数据保护验收清单 |
| [v0.10.x-development-plan.md](v0.10.x-development-plan.md) | 部分实施 | 2026-12-23 | 存储与下载，覆盖上传能力、挂载容量、S3 直传、跨重启续传及下载转存验收 |
| [v0.9.x-development-plan.md](v0.9.x-development-plan.md) | 已实施 | 2026-12-23 | 0.9.0–0.9.4 实施记录见 §9–§13，含 RSS 订阅入库。Jellyfin 保持实验性，真机与外部环境验证待补 |
| [ui-development-plan.md](ui-development-plan.md) | 部分实施 | 2026-12-23 | 界面优化与后续开发计划：v0.8.0–v0.8.5 已发布，§6–§15 记录各轮实施与验证边界；E1 / E3 任务恢复已落地，0.9.0 批量整理、0.9.1 定时备份已落地 |
| [unified-media-product-plan.md](unified-media-product-plan.md) | 现行（主计划 + 日志） | 2026-12-09 | 最大的长期主计划：Vue 3 前端改造、媒体域后端、里程碑 M0–M5、各批次交付记录与排障注记。**内部 `§` 编号是外部引用锚点，请勿重排**；标题中的 Element Plus 已于 2026-11-28 移除，现状见 §62 |
| [peach-openlist-merge-plan.md](peach-openlist-merge-plan.md) | 规划（持续复核） | 2026-12-03 | OpenList × Peach 功能合并方案：差距矩阵、合并顺序、许可证边界与各轮源码复核记录 |
| [high-value-media-roadmap-2026-12.md](high-value-media-roadmap-2026-12.md) | 规划 | 2026-12-07 | 高价值媒体能力实施路线图：备份恢复、Emby / Jellyfin / OpenSubsonic 兼容、整理与任务治理（实施规划，不代表已完成） |
| [source-engine-design.md](source-engine-design.md) | 规划（设计提案） | 2026-11-16 | 通用数据源引擎设计：可插拔数据源、信封解码管线、解密、缓存与安全边界；尚未实施 |

### 存档

| 文档 | 状态 | 最后更新 | 内容 |
|---|---|---|---|
| [frontend-reference-analysis.md](frontend-reference-analysis.md) | 存档 | 2026-11-16 | 上游 `OpenList-Frontend` 与 Peach 前端的参考分析及 Vue 3 移植对照；其中 Element Plus 等选型已被后续实现取代 |
| [frontend-stack-decision.md](frontend-stack-decision.md) | 存档 | 2026-10-26 | 前端技术栈决策备忘录（SolidJS vs React）；最终决策为 Vue 3 + TSX，本文保留决策过程 |
| [settings-gap-audit.md](settings-gap-audit.md) | 存档 | 2026-11-05 | 设置项与功能缺口审计清单及首批接线进度；后续批次已陆续闭环，保留作问题背景与源码注释引用 |
