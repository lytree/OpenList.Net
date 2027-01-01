# S0-b：作品来源字段的严格目录型迁移基础

状态：**已实现并在隔离合成 SQLite / PostgreSQL 实测通过，未开放独立无文件作品功能。** 基线 `a6b72ac`；代码实现、两个正式迁移定义与本阶段验收测试的精确提交 `1c6186ad62223d1fc3155fb933691e239e2bf6b6`，tree `bbd00c01b4b8f2226ade27f106aa3e499db6048d`。未执行正式数据库迁移、变更权限、替换服务、推送或发布。

## 1. 最小兼容范围及尚未实施的功能

S0-a 的假设型 `DirectoryPath NULL` 模型仅用于验证提供方 DDL 和旧关系保留。S0-b 选择先做**纯加法、当前目录语义不变**，不提前放宽旧消费者。新增 `MediaWorkOrigin`/`MediaItem.WorkOrigin`，取值 `Directory=0`，`Standalone=1` 仅保留数字定义；字段私有 setter、`JsonIgnore`，原 DTO 不新增该属性。DB 字段 `INTEGER NOT NULL DEFAULT 0`，命名 CHECK `CK_media_items_work_origin_directory_only` 必须仅允许 `WorkOrigin=0`，物理上禁止写入 1、99、NULL。原 `DirectoryPath NOT NULL`、唯一 `(LibraryId,DirectoryPath)`、路径、ID、普通无文件/真实 Missing 状态、ACL、业务 API 和外部插件入口均保持。

这里没有创建独立作品的 API 或管理 UI、没有新增/开启能力门、不产生虚拟 VFS 目录、没有新资源或播放授权；不能把此阶段报告为真正支持无路径作品。旧目录型消费者仍然可以依赖非空路径。后续需要先核实原方案中 39 个路径引用文件及 69 个忽略全局过滤器调用并分类处理，再决定 nullable 迁移，不应因本字段存在而直接放开独立作品创建。

## 2. 迁移与旧库接管

- SQLite `20270101091628_DirectoryOnlyWorkOrigin` 和 PostgreSQL `20270101091649_DirectoryOnlyWorkOrigin` 来自真实 EF 提供方快照；快照差异仅有新列、严格缺省及命名 CHECK。实际 Up 单条 `ALTER TABLE ... ADD COLUMN ... CHECK`，保留旧表、不重建、不临时关 FK、不重写旧作品资料。旧二进制写入不携带该列时数据库自动补上 0，旧序列继续递增。
- `LegacySchemaAdopter` 接管并盖章前调用 `MediaWorkOriginSchema.EnsureDirectoryOnlyAsync`。仅确认真实旧表的 `DirectoryPath NOT NULL` 与完整无条件唯一 `(LibraryId,DirectoryPath)` 后，可在旧表缺少新字段时添加这一列；已存在字段必须具有正确类型/非空/default=0/命名且等价于严格零值 CHECK，并无非零/NULL 记录。SQLite 解析实际 schema 中的 CHECK token，PG 校验实际 catalog constraint 与有效 index，而非只凭历史名或注释文本。
- `DbInitializer.MigrateSchemaAsync` 始终在启动兼容路径末尾复核。已盖章缺列、半成品、错误 CHECK、缺失旧唯一索引均拒绝，不新增错误迁移历史，不自动放开或修复不确定旧结构。新建模型已具正确列时接管幂等，不重复添加。
- 真实注册的 Up→Down→Up 在两个 provider 上保留全部原表业务行、旧索引/FK/序列及 11 个依赖表。Down 仅原生 `ALTER TABLE ... DROP COLUMN WorkOrigin`；不级联、不重建。标准 migration 的列级 CHECK 随该列移除；旧 EnsureCreated 上可能为表级 CHECK，SQLite 原生删列若拒绝则须人工复核，未声称任意老库均可降级。现有深层历史迁移保护的 SQLite 回归通过。
- 完整备份恢复原有严格列集合核验保持不变：本阶段未放松旧版本备份恢复授权；跨版本旧归档需独立复核/旧版本恢复路径。当前 schema 的同版本普通备份恢复通过现有回归；旧归档跨版本自动恢复未在本片声称完成。`WorkOrigin` 启动复核有旧作品表扫描，未测试正式超大库迁移时延。

## 3. 真实隔离测试与证据（2027-01-01）

| 实际环境/测试类 | 通过 | 说明 |
|---|---:|---|
| Windows SQLite `StandaloneWorkOriginFoundationTests` | 8/8 | versioned migration、实际 legacy adoption、实际 EnsureCreated adoption、四种坏结构拒绝、Up/Down/Up |
| Windows `StandaloneWorkSchemaRehearsalTests` | 3/3 | 延续既有假设型下一阶段测试，其中 PostgreSQL 是 provider SQL 生成而非连接 |
| Windows `SchemaAdoptionTests` | 8/8 | 普通旧库接管 |
| Windows `ResourceWorkGraphTests` | 8/8 | 旧 graph migration/IDs、普通资源联动/授权和备份；历史旧写夹具明确只写旧列，保留同样数据和业务断言 |
| Windows `MediaRootDraftTests` | 5/5 | 普通根配置及深层 migration downgrade 保护 |
| Windows `MediaScanProtectionTests` | 36/36 | 旧扫描/缺失保护 |
| Windows `MediaLibraryPrivacyTests` | 7/7 | 普通目录/媒体库读权限 |
| Windows `FullBackupTests` | 18/18 | 同版本备份/恢复 |
| Linux / **真实 PostgreSQL 17.12** `StandaloneWorkOriginFoundationTests` | 8/8 | 与 Windows 对应的完整 8 条，本地独立临时高 TCP 端口，非 SQLite 模拟 |
| 合计 | **101/101** | Windows 93，Linux 实际 PG 8；零失败/跳过，Windows 的 PG design-only 条目不算实际 PG |

真实 upgrade/adoption 两条各验证原 3 个不同普通作品及 11 个依赖表完整列哈希、ID/目录、普通无文件、Missing 文件；原 unique index/FK 不变、旧写者默认目录型、序列递增。真实约束拒绝不支持的 origin、NULL/重复目录。4 类合成坏结构均由真实接管/启动兼容路径拒绝，原行哈希保留且不伪造新历史盖章。另独立 Up/Down/Up 测试对原 3 行、11 依赖及已有索引/FK 反复核验。双提供方离线生成的实际注册迁移 Up/Down 脚本均只有一条新增/删除列的 ALTER、历史表 DML 及事务边界，无 table rebuild。

云端使用精确源码 ZIP 校验 SHA256、CRC、commit 注释，重建 Git tree 实际等于上述 tree。官方 .NET 10.0.405 SHA512；Debian 发布 HTTPS metadata 中 Packages.xz 及 PostgreSQL17.12 包 SHA256/大小核验，解包在专属 scratch，无系统安装。Linux Release 构建 0 错误/29 既有警告。真实独立 PG 测试端口 54862，全程仅新合成库/独立 schema；public schema 最终 0 表。测试完毕已停服务、无 postmaster.pid，loopback 连接拒绝 111。首次测试 runner 因 Unix socket 路径长度未能启动任何测试，先正常停掉独立 port63944，再只改 launcher 临时路径、使用新隔离库/新端口运行完整 8 条；未把未运行记为通过。未连接正式 DB、真实媒体或正式 5244；未测试另一未获批准的播放/HLS 分支。

### 可核验证据

- 精确本阶段 tracked-source archive：SHA256 `498c916bac96c730be2c3cea6b13d7741adae3d52ff40ce920fe06be9f267c12`，6,040,310 bytes；Library `libfile_fde3_f-8e5bd42be104819198039a3122c2f6f6_3ff19058bffc8191853cb2dd5fdfac3b`。
- Windows 成功日志、两提供方实际 Up/Down SQL、合成行哈希：SHA256 `feff65a9e469ada52e6f6043b9913f20b175b8b940d427661abcb67dde82985f`，10,541 bytes；Library `libfile_fde3_f-2f0024798fd88191924fd6fbea084e3e_3ff19058bffc8191853cb2dd5fdfac3b`。
- 真实 Linux PostgreSQL 8/8，合成哈希/DDL 接管、构建、PG 版本、独立端口停机与官方工具包 checksums，仅保留脱敏证据，无 DB 文件/原始 server 日志：SHA256 `65ba9b0d07ae12a2f2cb3070d8f8bb19df53ad6da41acd227da9a3df01b24c21`，9,860 bytes；Library `libfile_fde3_f-54d1206b4c188191a52ef91e5954c3a1_3ff19058bffc8191853cb2dd5fdfac3b`。

## 4. 后续边界

下一片仍需对真实旧目录 shape/旧 API 的读写与 scanner dictionary、路径可见性、管理列表、Graph capture/ACL、metadata source/历史、删除和备份复核。只有 consumer matrix、空路径字段可信区分与旧目录原样兼容、不可误继承 root ACL 获真实证据后，才可准备 nullable schema 新阶段；创建、管理 UI、元数据读取/写入、真实资源绑定仍独立验收。不预先开启、不设假路径、不伪造资源或授权。正式数据库迁移与回滚窗口需单独明确基线和确认，本阶段未执行。
