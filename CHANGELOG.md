# 更新日志

本项目遵循语义化版本，发布包由 `v*` tag 触发构建（见 `.github/workflows/release.yml`）。
格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，日期为 tag 创建日期。

## [未发布]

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

[未发布]: https://github.com/lytree/OpenList.Net/compare/v0.5.0-beta.16...main
[0.5.0-beta.16]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.16
[0.5.0-beta.15]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.15
[0.5.0-beta.14]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.14
[0.5.0-beta.13]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.13
[0.5.0-beta.12]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.12
[0.5.0-beta.11]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.11
[0.5.0-beta.10]: https://github.com/lytree/OpenList.Net/releases/tag/v0.5.0-beta.10
