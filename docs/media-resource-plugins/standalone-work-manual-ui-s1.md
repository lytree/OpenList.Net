# S1 无文件作品手工编辑与历史管理界面（2027-01-01）

- 精确代码 `1ae65411d627e5b0a0a8877f0f95dfefb384e7b7` / tree `ba5aa6d6bb21a23d664e30d5cc0a38a3a33f991b`，父 `bae38e1`。沿用现有 `/@manage/media-items` 独立作品对话框与既有 UI 组件、紧凑布局及中英文，新增单作品人工编辑、历史，不新增独立服务、真实授权或公开入口。
- 现有 capability 响应新增 `manualMetadataEnabled`，仅 S1 指定当前管理员和 PrimaryMetadata 独立门同时开启返回 true。默认关闭或旧服务器无字段时不显示人工编辑按钮、不发起历史请求；原 S1 新建逻辑仍可独立保留。只有当前管理员明确选中列表作品才读取当前版本、初次创建及有界人工历史。
- 表单只允许标题、原名、年份、简介；清楚展示版本、既有 manual 字段标记、无文件状态及前后值确认。年份、可选字段清空与服务器规范相符，必须明确预览再确认。强校验返回 ItemId/LibraryId/创建时刻/类型/当前 revision/修改值、fileCount=0、sourceGrant=false，拒绝不匹配响应。历史保留原创建与各版快照、分页及当前版本刷新；账户变化清除旧状态、迟到响应忽略。
- 提交结果不明保留原 previewId/RequestId/JWT 关联、锁定退出和其他写动作，仅允许同一请求重试；确认后刷新权威历史及原作品行，不重复创建、不改变 ItemId。旧普通媒体管理/源/文件/播放/权限/图片入口不改。无外部 provider 调用。
- 实际前端两个组件文件 Vitest 单 worker 7/7，0失败（既有 StandaloneWorkPanel 4、StandaloneManualEditor 3）；TS `tsc --noEmit` 退出0。覆盖明确 capability/显式选中、原创建快照、预览前不写、同请求未知重试、保存后历史、拒绝带来源授权的异常响应及迟到旧会话隔离。Windows Release 单并发编译 0错误、77既有文件 warning；真实合成 Kestrel/SQLite 精确 S1 人工类 2/2、0败0跳过（25.748s），包含新增 capability 默认关闭及隔离开启断言。S2 受影响的 2/2 在上一 `386fd82` 代码批次已通过，不冒称本次重跑。无真实账号/正式库操作。
- 证据 ZIP 8010 bytes，SHA256 `22020C74B68C55745F78CD13AE9D26107CE32095C2838962192164EC9C829819`，Library `libfile_fde3_f-fd72b27e14048191b15bba0dcf32ebd6_3ff19058bffc8191853cb2dd5fdfac3b`，前后端实际日志与校验清单。未运行全量测试、生产 frontend build、真实 Edge/视觉、S2/S1 本 API 的真实 PostgreSQL、路由库存实际执行；遵循用户先优先实现、后集中回归。
- 已补齐 S1 初始真实手工字段、新建、手工编辑/历史 UI 与 offline 约束。原文独立作品 provider 搜索/选择/应用、独立图像 BLOB，以及 S2 普通用户新前端仍未开放；真实外部调用、源/图片权限须另行核验，不虚称完成。S3 首次真实片源在身份设计中明确另行设计，本期不做，不因人工修改开放任何源权限。未合并/推送/发版/正式门开启。
