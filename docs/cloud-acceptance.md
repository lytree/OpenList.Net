# 云端隔离验收记录（开发中）

基于 409a905 与已核验 UI 574dec0。各节对应同一分支独立提交，尚不可发布。

## A01–A07
资源预览定位成功为空后按身份、VFS 路径、大小与时间戳在本机续播，切文件清理、重签请求代次、播放偏好存储容错。Linux Vitest 3.2.7 运行 VideoPreview MediaPlayer localResume，19/19。注入空定位，1122/2000 秒暂停再开，出现 18:42、完成清除且无观看请求。原工具栏脚本仅替换 Edge 为 Chromium 156.0.8078.79，合成 VP9，桌面和窄屏各 11 槽、滚轮及双指通过。未验证实际跨端进度、迟到字幕、音轨和失效重试、共享转码释放及三次基准计时。回退本阶段前端可保留 UI，忽略 ol.resume.*。

## B01–B05
已关联文件菜单签发 60 秒单次码，Windows 桌面端设置输入框粘贴，复用登录、回环校验、文件归属检查及 IPC。手动交接，网页仅暂停，尚未解决退出时旧进度竞争。Jellyfin 添加 DirectPlayProfiles、保守声道/HDR、音轨映射及按观看状态筛选 NextUp。Linux .NET 10.0.405 既有 JellyfinClientTests 5/5、PlaybackPolicyTests 18/18，未覆盖新增所有协商组合或票据。Web、Windows、Android、Android TV、iOS、Apple TV 均待实际客户端版本测试，mpv 未实机测试。异常时关闭 Jellyfin 开关，保留网页播放，回退本提交。

## C01–C09
旧的整条删除协议对管理员返回 409。重复列表只从数据库取大小、时长和路径，UI 仅供复核。MediaCleanupTests 隔离样本 26/26，包括有无回收站均拒绝旧请求。未做云端调用计数、物理独立性核验与按文件执行，万条分页、驱动提示及批量归档撤销待补。异常时停用清理，禁止恢复旧删除接口。数据库回滚不能恢复文件。

## D01–D08
在现有查询上按空白切词，保留编号，逐词跨字段 AND。SQLite MediaSearchTests 8/8（含深海与纪录片、移除标签），SearchServiceTests 20/20，MediaTagTests 10/10。尚未实现中文词典及独立倒排索引。检索回退可先禁用数据库文件索引。
在线服务默认无路由，管理员通过服务端环境 OPENLIST_AI_ENABLED=1、OPENLIST_AI_URL（完整 HTTPS Chat Completions 地址）、OPENLIST_AI_KEY、OPENLIST_AI_MODEL 配置后重启。只发送单次查询或已选标题和题材。用户确认后本地筛选或逐项追加标签。OnlineSuggestionTests 模拟响应 2/2，拒绝额外指令字段、越界及非 JSON。未调用真实服务。待测超时、取消、并发、管理页面和六端 UI。关闭开关并重启即可停止调用。

## C05–C07 补验
EF 双迁移 IndexedModificationTime，旧行缺时间时回退实时检索。增量更新同名记录，流式读取后按可见性排序、分页。SQLite SearchServiceTests 21/21。PostgreSQL 19 独立 Unix 套接字，首次测试遗漏 DbInitializer 兼容步骤导致 x_metas 旧列缺失，补齐后单例通过。两库 10000 条、隐藏一条、同名变更一条，20 页与独立排序基准一致。未采集前后耗时内存与远端计数。回退前在副本备份，停写后回迁到 SeriesFolderRules 并重建索引。115/PikPak 目录提示及复制目标拒绝，未连接云盘。

## C08–C09 补验
管理端多选作品，按名称或人物别名预览追加演员、替换片商或系列，显式新建，手动字段跳过。序列化事务按批次存储修订与前后关联。撤销只动仍匹配的关联，不删新建实体。SQLite MediaSearchTests 9/9，包括三个字段的预览、重复确认、搜索和撤销。MediaItems 既有组件 8/8。未验人物合并并发、重刮削及重启后界面撤销。异常时停用批量入口，保留 media_decisions 回执，回退前先撤销。

## C01–C04 Windows 实现补充
重复列表显示每个文件，指定保留和待处理各一份。仅本机 Windows 固定 NTFS 可进行句柄核验，拒绝多硬链接、重解析点、不可确认挂载及跨挂载回收站。预览与提交都全量 SHA-256；回收站须已存在，失败不会永久删除。永久删除需二次确认。先记 review，再按句柄处理并将该文件标为失联。异常核对 media_decisions 及文件，禁止盲重试，永久删除无法恢复。27/27 隔离测试只覆盖非 Windows 拒绝、伪造票据及既有流程。未验证 Windows 正向删除、目录锁、回收站恢复、数据库故障、调用计数，交付仅供隔离测试。需停用时撤销本节提交，保留旧请求 409。

## D04 旧库接管
无迁移历史的旧库曾因缺 Folded 列导致首写失败。LegacySchemaAdopter 已同步 SeriesFolderRules 与 IndexedModificationTime 两个迁移。SchemaAdoptionTests SQLite 8/8，PostgreSQL 19 Protection 分支 2/2，覆盖有无历史、首写修改时间、备份导出与恢复。回退前停止写入并用升级前副本恢复。

## B04 补验
相同用户、文件和 PlaySessionId 的已结束会话在进程内缓存六小时，最多 4096 条。测试对 119 秒结束后补发 40 秒 Progress 与 Stopped，确认保持已看及零进度。JellyfinClientTests 5/5。无会话 ID、驱逐或重启后不承诺去重。Linux dotnet build src/OpenList.Desktop 编译成功，未运行 Windows IPC。

## A01、A05、A06 补验
Linux Chromium 156，QA_BROWSER=/usr/bin/chromium QA_RESUME=1 node scripts/verify-preview-toolbar.mjs。真实 PreviewHost 播放合成 1200 秒 VP9，空定位、接口拦截。暂停拖至 1122 秒，重载点击继续，实测 1122 秒，偏差 0。再注入媒体 error，fs/get 刷新一次，保持暂停、音量 0.4 与 1.5 倍，重载从头播放，观看请求及页面错误均为 0。未模拟实际 CDN 过期、限流或多端计时。明暗两主题、两宽度调色板通过。工具栏窄屏按钮一次在并行构建期间超时，单独复跑通过。最新 PreviewHost、VideoPreview、MediaPlayer、localResume、siblingSubtitle 27/27。外挂字幕仅取授权目录同名同源小文件。

## D01–D04 词项表与最终复核
MediaTextTerms 双迁移。作品常用字段随 EF 跟踪写入增删中文单字、双字与英文编号词项，中文双字缩小候选，原文复核。文件名、人物、片商、系列、标签、自定义字段仍按实时关联查询，未建覆盖全部字段的倒排索引。无词项旧行仍可普通查询，管理员 POST /api/media/search/rebuild 每批 64 条重建。OPENLIST_TERM_INDEX=0 重启绕开查询预筛，仍需完整迁移才能写入。绕过 EF 的直接更新需重建。词项表不随逻辑备份导出，恢复后建议重建。回迁需停写并先回退应用，MediaTextTerms 的 Down 删除派生表，恢复前先验证副本。
前端类型检查、构建及 581/581 单测通过。Linux .NET 8 组定向测试共 101/101，非全套。构建仍有 NU1903 Microsoft.Bcl.Cryptography 与 NU1902 System.Formats.Cbor 等既有警告。未验证批量索引峰值、所有权限变化与异常降级、AI 配置页或完整故障矩阵，仍需隔离复核。各节为增量记录，后续补验更新早期结果。
升级后新增「深海 Sample」写入、重开后校验「深海」词项及「深海 sample」组合命中。SQLite 8/8，PostgreSQL 19 两种历史路径 2/2。
