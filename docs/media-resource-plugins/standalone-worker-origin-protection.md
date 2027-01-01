# S1 防护补批：普通 primary worker 候选按目录身份排除 standalone

2027-01-01。源码 5afc830b0210606bed7ba3c7d1699d61964d9390/tree 5a907657231e95b36a3d36ac047033b0d8c256cb。基于 SW-05 独立 authority/BLOB 后续方案 da64e12。

现存 PrimaryMetadataWorker.TickAsync 先按 owner+policy 取轮转200候选，再选10个刷新工作，RefreshOneAsync 才调用普通 DirectoryWork-only Capture。早期 standalone 虽被后续 Capture 拒绝，却会占满10个刷新名额，延迟普通目录型作品。此次只在原候选 join 添加 DirectoryWork.Query(raw MediaItems)，显式只取目录身份，不将普通历史/隐藏行改按普通 UI 过滤；仍由原 RefreshOneAsync 检验有效 ordinary authority。旧普通工作、policy 类型、confirm_first 记录、冷却、同步等待/处理、worker gate 均未改变。无效无对应 MediaItem 的孤立 owner 同样不会进入队列，历史数据不改。未修改 DirectoryWork、PrimaryMetadataService、trusted resolver、任何真实授权或源/图片权限。

真实 Windows 隔离 Kestrel/SQLite、合成 fixture provider，新增测试先存12个更早 ID 的真实 standalone（NULL directory 和无文件的结构）及1个普通非NULL目录但零文件作品，同一 automatic policy。第一 Tick 普通作品应成功，fake search1次/detail2次；第二 Tick 冷却不重试，确切 ordinary refresh_completed/revision 各1，12个 standalone revision仍为1、provider/图片路径 NULL、无 operation/metadata revision/asset、两个来源类型均无真实文件，未触发真实网络或新授权。原 worker opt-in/durable claim/cooldown 定向测试同时通过。

首轮 Release 编译出现新测试误用 MediaFile.Availability 为 MediaItem 字段的 CS0117，生产 assembly 成功生成；更正夹具字段（真实 ordinary 零文件，不伪造 Missing 标记），保持并加强无 file/asset 断言。随后单并发 test project Release 增量编译0错误、18既有警告（19.41s）；实际 Worker* 定向2/2、0失败（20.122s）。不重复编译全项目及不执行全量回归。证据 ZIP 9074B，SHA256 348F3B5E0D7B5B3EE95FCC3EA6D491CB3117F3291D018F532B5B43C07F7735F9，Library libfile_fde3_f-483a452f6b908191a2a462643e81b1f4_3ff19058bffc8191853cb2dd5fdfac3b（首轮失败和修正后的编译、定向日志及精确 source manifest 均保留）。

## 后续边界

本次已补 SW-05 后续方案 P1 所列的 worker 轮转保护，不能认为 P1 全部或 SW-05 已通过。普通目录 fingerprint、API/SDK、所有旧消费者和分页/更大数据量仍纳入最终 SW-06–09；之前 S1/S2 API/S2 用户面板和离线候选计划的窄测证据保持独立。真正 standalone provider 需要后续方案 A1/A2（独立可信 authority/host gate、operation/receipt/混合历史和恢复、真实隔离 SDK/fixture transport 的人工确认），独立 BLOB 另待 B（资产专属管理批准、完整校验、对象 ACL/恢复）；普通用户对象权限单独决定，不能由文本 ACL 推导。未注册或启用以上任一能力、不接真实 provider/网络/资产/源。S3 首次真实片源继续另行设计。待用户统一最终回归验收，未合并、推送、发布。
