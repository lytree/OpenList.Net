# A4–F4 验证记录

本次基线为工作区中的 A1–A3。发布时同时应用两套迁移中对应数据库的 MediaProtection、MediaWorkflow、EpisodeDownloads，并按项目启动流程执行旧列兼容步骤。升级前保留原数据库及配置。旧版程序不会检查失联证明，不得与新版并发写入。

## 使用入口

- 清理页先选具体媒体库，再按待确认、受保护、可清理筛选。每页 20 个目标，换页清空选择。保留和移除需先预览，5 分钟后过期。提交时跳过已恢复、已变化或新增保护的记录。保留决定写入维护证据，提交回执写入 media_decisions。若挂载不稳定或扫描未完成，先恢复来源再重扫。
- 文件列表开启「显示媒体关联」可查看当前页已入库文件。勾选 1–100 个文件或目录可手动入库。预览递归去重，跳过嵌套库，按页勾选。大目录超过遍历限制需拆分。详情页可定位对应文件。失联文件可选择同大小候选或输入路径，系统复核库、占用、大小、时间戳和挂载代次。核对内容后再确认，同名或同大小均不能证明内容相同。
- 详情页「检查分季缺集」只检查已知集号以内的缺口，沿用库内 RSS 候选和既有下载器。下载前再次核对候选。缺少 RSS 候选时可主动搜索，按季集过滤，核对来源、版本、工具及目标目录后确认。候选引用 5 分钟有效。重复点击核对可刷新任务。提交结果不明时保留占位并提示核对任务中心。下载与转存失败重试对应原任务，核验失败仅重新扫描。核验要求就绪后启动完整扫描，且同条目路径、大小、季集和批次匹配。任务问题入口在管理台清理页，按库、类型与原因查看。
- 标签建议读取现有题材，用户点击采纳才写入。可撤销当前页面最近采纳的一项，标签发生后续变更时拒绝撤销，避免覆盖手工修改。
- Windows 桌面设置中使用本机已登录服务，输入详情页显示的条目 ID/文件 ID。mpv.exe 需可从 PATH 启动。仅托管进程支持回传，普通外部链接不保证回传。使用临时便携版 mpv 0.42.0 实测，无系统安装。

## B2 大目录基准

用例位于 tests/OpenList.Tests/MediaScanProtectionTests.cs 的 Scan_Directory_One_Read。Windows、Debug、进程内 MemoryFileSystem，每个文件 1 字节。扫描读取含视频识别，基线仅重复调用每页 500 项的旧列表路径。时间为单次样本，分配量取 GC.GetTotalAllocatedBytes 全进程差值，受并行测试和预热影响，不能视为峰值内存或云盘耗时。

| 文件数 | 扫描读取次数 | 基线页数 | 扫描耗时 ms | 基线耗时 ms | 扫描分配 MB | 基线分配 MB |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | 1 | 1 | 0.18 | 0.09 | 0.06 | 0.05 |
| 500 | 1 | 1 | 22.45 | 11.40 | 8.60 | 7.42 |
| 501 | 1 | 2 | 59.30 | 73.73 | 14.21 | 19.09 |
| 10001 | 1 | 21 | 338.25 | 3382.04 | 115.43 | 1682.35 |

大目录收益来自减少完整枚举次数，单目录仍然需要一次性物化全部条目。小目录样本不显示耗时优势。

## F3 隔离契约矩阵

按用户指定，不访问真实云盘。选用已有可注入 HTTP 替身的 AliyundriveOpen，以及共享的 OAuth、限流、回调组件。三组测试分别通过 21、26、16 项。

| 能力 | 隔离用例 | 结论与边界 |
|---|---|---|
| 目录与分页 | AliyundriveOpenApiTests.List_FollowsNextMarker_UntilExhausted | 下一页携带 marker，实际服务端页数与限额未测 |
| 断连 | AliyundriveOpenApiTests.List_SecondPageDisconnected_DoesNotReturnPartialDirectory | 第二页断连向上抛错，不能将半页目录当作完成 |
| 写操作 | AliyundriveOpenApiTests.Remove_UsesTrashByDefault_AndDeleteWhenConfigured | 替身验证删除与回收站路由，未验证上传和服务端权限 |
| Range | CallbackConcurrencyTests.OpenAsync_ServerIgnoresRange_SlicesLocally | 可在本地切片，服务端忽略 Range 时可能增加流量 |
| 限流 | CloudDriverInfraTests、CallbackConcurrencyTests | 等待、取消、容量拒绝、许可释放由替身验证，实际配额未知 |
| 令牌 | AliyundriveOpenApiTests.TokenExpired_RefreshesToken_ThenRetriesRequestOnce | 过期后刷新并重试，未授权访问真实账号 |

## EpisodeDownloads 迁移后统一回归

- dotnet build OpenList.slnx --no-restore 通过。前端 corepack pnpm typecheck 通过，corepack pnpm test --maxWorkers=3 通过 67 个文件、554 项。
- TUnit 定向执行 242 项通过。包含 MediaBridgeApiTests 的目录去重、候选、原 ID 保留、分集占位、重复重试、旧批次拒绝与同批次核验，以及下载恢复 20 项和 F3 隔离契约 63 项。
- 另在本地临时 PostgreSQL 实例执行 SchemaAdoptionTests 的 Protection* 两项，均通过，实例已停止。未使用默认数据库服务。

## 补充闭环验证

- dotnet build OpenList.slnx --no-restore、前端类型检查和临时目录 Vite 构建通过。Vitest 67 个文件共 554 项通过。TUnit 定向 243 项通过，另在隔离 PostgreSQL 运行 2 项通过。云盘 63 项已包含在 TUnit 计数中。
- MediaCleanupTests 新增 SQLite 触发器拒绝一行的场景，失败行及文件保留，另一行提交，重试读回执。MediaBridgeApiTests 覆盖按季分页、查询任务、失败阶段筛选、请求冲突和模拟提交后进程退出再对账。重启用新依赖注入作用域与持久化任务记录模拟。
- Edge 无头模式下 verify-phone-list.mjs 通过 13 项，verify-playlist-queue.mjs 通过 37 项。文件菜单按 rowActions.ts 的 9 个操作核对。连播等待视频可解码再派发 ended。
- frontend/scripts/verify-workflow.mjs 使用独立 SQLite 服务和 Local 挂载，在 390px 视口检查首页四个分区的显隐及排序持久化、89 个文件中的目标定位与返回，在 1280px 视口模拟媒体加载失败，验证首次重取地址失败后可再次重试并播放。
- scripts/verify-mpv.cs 使用实际桌面客户端和本地 7 秒无声视频。中断播放后有进度且未标为看完，再次播放到 EOF 后已看且续播位置归零。
- 复跑时使用全新隔离服务，BASE 必须指向 127.0.0.1，ADMIN_PASS 使用临时管理员密码，FIXTURE_IDS 指向新文件。前端目录执行 node scripts/verify-workflow.mjs，再在仓库根执行 dotnet run scripts/verify-mpv.cs -- src/OpenList.Desktop/bin/Debug/net10.0/OpenList.Desktop.dll $env:FIXTURE_IDS。需要 Edge、ffmpeg 和 PATH 可找到的 mpv.exe。

## 验证边界

手机检查使用 Edge 视口模拟。未访问真实云盘，未对真实外部下载器执行断电恢复或测量实际远程性能。文件关联仅面向登录用户，重联候选需手工确认。问题清单按类型每批 100 项，可加载后续批次。缺口分页每页默认展示 25 项。扫描、局部入库及重联互斥限单服务进程。预览保存在内存，重启后需重新预览。
