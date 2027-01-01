# 无文件作品 S0：隔离 schema 可行性演练记录

状态：**真实合成双数据库演练通过；S0 产品兼容实现、正式迁移及无文件创建仍未完成、未启用。** 本文补充 [独立身份设计方案](standalone-work-identity-plan.md)，不改变其 S0→S1→S2→S3 顺序。

## 1. 精确范围及可复验方法

- 设计基线 `a00c6273c7500828d22b27c8d68347d9b7ac2816`，其父为 `63d64c6023515b8a034b5a8c83a6a4e05171c3a3`。
- test-only 提交 `0f85d823471194deb35f557ab1b6da7eae0ef7ae`，tree `c0f9dd0e2588fa64c92d178fe3379ca92077af14`。唯一新增 `tests/OpenList.Tests/StandaloneWorkSchemaRehearsalTests.cs`；未修改任何产品 Domain/DbContext、已有 migration/模型 snapshot、业务服务、API/路由、UI、运行时配置或真实数据库。
- 使用已登记的真实旧 provider migration 创建全新的合成旧库（不是制作简化假表）。试验代码反射调用实际 provider ModelSnapshot 的 BuildModel，在**测试自身**构造假设目标 snapshot，验证旧 snapshot 与精确运行设计模型差分为零、目标差分严格为 3 项：WorkOrigin（非空整数，默认0）、DirectoryPath nullable、类型/路径 CHECK；使用现有 EF ModelDiffer 与 provider SQL generator 输出实际 SQL。不注册该 migration、不让业务服务读写新列。
- 测试创建旧3条有真实格式的合成目录目录记录：同名不同 ItemId 的普通有片源与旧零文件作品，以及带 Missing File 的历史普通作品；保存原文件/个人状态/观看/维护、ownership/membership、主控策略/版本、receipt 等11个依赖表。没有真实 VFS 文件、实际媒体、用户记录或播放权限。新2条 NULL-path 行是**仅数据库约束样本**，没有创建任何业务 ownership/片源/资源/ACL 或 API receipt，不可认为无文件作品产品已实现。
- Windows `dotnet run --project tests/OpenList.Tests -- --treenode-filter '/*/*/StandaloneWorkSchemaRehearsalTests/*'` 可重复前述测试。未指定 `OPENLIST_STANDALONE_REHEARSAL_POSTGRES` 时 PostgreSQL 用例只生成 DDL、连接始终关闭；不得将其计为实库。可选实库只接受专用的 127.0.0.1 高端口、`standalone_qa_*` 数据库和用户、空 public schema；在独立临时PG server准备并确认空库后才运行。可选证据目录须为当前临时目录下已创建的独立 rehearsal 路径。禁止连接现有数据库或真实服务。

## 2. 实际结果：Windows SQLite 与真实 LegacySchemaAdopter

最终 3/3，0 fail/skip，7.790s。包括真实旧 SQLite 升级演练、真实旧库 adoption 和 PostgreSQL **生成 DDL（无连接）**；初次 PG DDL 断言未兼容 Npgsql 对小写表名不加引号，已修正精确匹配，语义断言仍要求 DROP NOT NULL、ADD WorkOrigin、ADD CHECK、无 DROP TABLE。最终 SQL 证据真实保存。

SQLite 实际生成顺序：

1. ADD WorkOrigin INTEGER NOT NULL DEFAULT 0。
2. CREATE TABLE ef_temp_x_media_items，保留 Id 主键/AUTOINCREMENT，DirectoryPath 可空、CHECK 限定类型/路径；COPY 旧所有列及 WorkOrigin。
3. PRAGMA foreign_keys=0；DROP 旧 x_media_items；重命名新表；PRAGMA foreign_keys=1。
4. 恢复原7个索引，包括 `IX_x_media_items_LibraryId_DirectoryPath` 唯一约束。保留已有唯一键，无需换成人为目录路径、全库唯一空串或另造公开 ID；SQLite NULL-distinct 实测成立。

真实临时旧库逐条检查：

- 原3条 MediaItem 的所有旧列（含原 ID 41/57/63、原路径、标题、revision 等）修改前后 SHA 完全一致；旧3条均 WorkOrigin=0 且旧 DirectoryPath 不变。旧零文件作品仍0文件，Missing 文件仍为原记录。
- 11个原依赖表所有列及行 SHA 一致（media_libraries、media_files、user_media_states、user_media_file_states、media_watch_sessions、media_maintenance_evidence、media_work_ownership、media_library_item_links、primary_metadata_policies、work_metadata_revisions、resource_graph_receipts）；原索引名称、unique/partial/列集合精确一致。
- 两个同库同名 WorkOrigin=1、DirectoryPath SQL NULL 的 schema-only 行成功分配大于旧最大 ID 的不同 ID；没有 MediaFile。Directory+NULL、Standalone+非NULL、非法种类及重复旧目录键4项均 SQLite constraint error（19）明确拒绝。
- PRAGMA foreign_keys 恢复为1，`foreign_key_check` 空结果，`integrity_check` 为 ok。测试直接执行 provider 生成的 SQL 命令在 disposable SQLite 旧库，并**没有**注册实际 migration 或模拟 crash/retry，不能由成功路径推出 SQLite 失败原子性。

LegacySchemaAdopter 实测：先用原模型实际迁移并以历史替代 history table 建库、写旧3条，之后以正常 history table 调用现有 `TryAdoptAsync`；返回 true，旧实际 migrations 均已登记且 pending=0，DirectoryPath 仍 NOT NULL、没有 WorkOrigin，旧3条及 integrity 正常。本结论证明**现有 adoption 保留已有表形状并盖章的真实行为**；假设 standalone 迁移未注册，因此不是对未来生产 adoption 的通过证明。

## 3. 独立 Linux / PostgreSQL 17.12 实库结果

- 授权的 test-only 精确 Git 源 ZIP 6,000,541 bytes，SHA256 `9a0d50a4114befb62ade26272b69c9e06dd3edb8b25866e21b8b2678a542b89c`，Library `libfile_fde3_f-34f142d692188191976bfd80548bc0b9_3ff19058bffc8191853cb2dd5fdfac3b`。独立云端一次 materialize、CRC/comment/SHA 校验，归档 1704 个文本 CRLF→LF 后重算 Git tree 与上述 c0f9dd0e 完全一致；测试前后树未改变。无未提交用户素材。
- Microsoft SDK 10.0.405 官方 release metadata SHA512 与真实下载一致，runtime10.0.16；PG17.12 官方源码 SHA256 核验，缺失 build tool 的官方发行包仅解出到独立目录。Linux Release 真实 build 0errors、29 warning diagnostics。真实同步运行同一3组测试（此处 PG 组含真实数据库），3/3、0 fail/skip、8.940s，不与 Windows 重复用例累加作为不同业务验收项。
- 创建全新独立 PG17.12 临时服务器，首次 Unix-domain socket 环境不支持，确认失败自动停机、60953端口拒绝连接。随后仅用 PostgreSQL 支持的 TCP-only 127.0.0.1:59455，不再请求 Unix socket，空专用库+明确账号，实际运行目标 SQL 在单个事务中：
  - `ALTER TABLE x_media_items ALTER COLUMN "DirectoryPath" DROP NOT NULL;`
  - `ALTER TABLE x_media_items ADD "WorkOrigin" integer NOT NULL DEFAULT 0;`
  - `ALTER TABLE x_media_items ADD CONSTRAINT "CK_x_media_items_work_origin_path" CHECK (...);`
- 真实 PG 旧3作品全列 hash 一致、11依赖表逐表 hash 一致，实际 index 定义和全部旧 FK 定义 hash 精确相同、无未验证外键；旧正常零文件和 Missing 未改变；原生成的 ItemId sequence 继续分配不同新 ID；两个 NULL path schema-only 行，无片源。三个非法 kind/path 组合分别 PostgreSQL CHECK 23514 拒绝，重复旧目录键 23505 拒绝。同一独立 Linux 真实 SQLite 及当前 legacy adoption 也通过。
- 实际服务已由 pg_ctl fast stop 等待停止，59455 连通性 connect_ex=111、无 postmaster.pid；没有输出/打包任何测试数据库内容或连接真实服务。

证据：
- Windows `OpenList-standalone-S0-Windows-evidence-20270101.zip`，7项/5,365 bytes，SHA256 `654e527faeba95509edb2a90e57cf0bc97d312b6d2d3866182714e17d1eb0c32`，Library `libfile_fde3_f-18ca4cdffb408191a8be75b0dfc1fb6a_3ff19058bffc8191853cb2dd5fdfac3b`。
- Linux `OpenList-standalone-S0-Linux-PG-evidence-20270101.zip`，21项/12,821 bytes，SHA256 `77a4f162e926d278b48c94fbfc45a20ad41dd5a3be7416226191b19150ce1ed9`，Library `libfile_fde3_f-ee7c1b77e9a08191afecffae94b68133_3ff19058bffc8191853cb2dd5fdfac3b`。包含实际测试日志、生成 SQL、hash 比较报告、工具校验、服务器初次失败及最终关闭证明；无数据库备份/原始用户数据。Linux archive CRC 校验通过。

## 4. LegacySchemaAdopter 最小修正设计（下一独立评审；本次不改生产）

实际基线 `LegacySchemaAdopter.cs` 按当前关系模型补缺失的表及其新索引；白名单旧迁移只补 AddColumn 及部分 index，随后登记所有 migrations。新 standalone transition 涉及 ALTER nullable/CHECK，不能靠此白名单“追加列成功即全部已应用”，更不能在任何不完整形状下盖章。最小可审计路径：

1. 先明确命名一个 reviewed standalone migration，并实现真实状态分类：原旧 shape（DirectoryPath NOT NULL、无新列、已有正确唯一索引）、目标 shape（nullable+WorkOrigin非空默认0+canonical CHECK+完整旧索引/FK）、或异常/部分完成。检查实际 schema，不仅 EF history 名字；既有 DirectoryPath 值不重写。
2. 对没有历史的旧库且 x_media_items 已存在、形状明确为**原旧**：adhoc adoption 只登记可证实的旧迁移；不要登记新 standalone migration；正常迁移执行器随后负责同一 reviewed transition。对原表本来就不存在、adoption 由当前模型新建的**完整目标**表：仅通过精确目标 shape 验证后才可登记对应迁移；不能再尝试重复 ADD WorkOrigin。对已存在新列但 NOT NULL/约束/索引/历史不一致的中间态，保持阻断，不自动猜测修复或继续盖章。
3. SQLite 实际生成的 ADD COLUMN 与后续 FK OFF / table rebuild / FK ON存在事务边界，现有旧库可能有非模型中的扩展列、触发器、自定义索引；本次只证明合法、实际模型旧库的正常完成。正式迁移前必须预检实际对象并保存可恢复备份、验证可接受的事务/中断恢复合同；不能从本次成功测试推断 drop/copy/recreate 在断电后安全。建议 reviewed SQLite 事务内保留 copy/rename/index 及完整 FK/integrity 检查，FK 的 PRAGMA 必须在允许的事务外切换并确保最终恢复；若 SQLite EF 驱动实际边界无法满足，单独设计受控恢复/拒绝策略。PostgreSQL 本次确实同一事务执行三条 DDL，正式 migration history/重试机制仍须另证。
4. `DbInitializer.MigrateSchemaAsync` 及跨库 `DatabaseMigrator` 亦需统一最终 shape 守卫，覆盖既有已登记历史但结构无效的 DB；不能吞 schema 异常后继续默认。新业务 gate 仍默认 false，只有确切 target shape + 已审查兼容 inventory + 升级/失败恢复验收均成立才可继续 S1。备份恢复/降级不得将真实 NULL 数据改为伪路径或丢失身份/receipt。
5. 增补针对真实 provider migration（未来正式实现才有）的未登记旧库、已登记旧库、新建库、预先已有正确目标 shape、中断后 WorkOrigin-only、缺 CHECK/索引、存在未知扩展、恢复/跨库、进程中断等测试；当前 test-only prototype **没有**替代它们。

## 5. 仍禁止跨过的边界

本次仅验证 nullable身份模型的正常 SQL 可行性及当前旧库 adoption 的真实风险，并非完成 S0 迁移产品。旧正常目录的**数据库内容、约束和依赖历史**按 synthetic 回归保持，旧 ordinary 服务路径（扫描/清理/删库/旧客户端/graph consumer/工作台查询）未在本批改造、未声称全面兼容。正式 migration, LegacySchemaAdopter修正、DB真实生产升级、故障原子性、旧消费者69处分类与39个路径依赖文件的兼容迁移仍待评审和实施；S1创建 API、管理入口、metadata授权、S2用户消费及S3片源一律未做。无正式服务替换、真实媒体、外部刮削服务、远端推送或数据库改动。
