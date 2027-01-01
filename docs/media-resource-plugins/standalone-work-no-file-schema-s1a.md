# S1 前置真实主表形状与无文件不变量（2027-01-01）

- 精确代码 `fe5fef9a8557a15d44f7c14e9969e84d74163c66` / tree `0fa2663a00fa80ca45dbbfc1438791b697862f7d`。在独立工作树真实注册双库 nullable shape 与紧邻 guard 迁移；普通 origin0 非 NULL、独立 origin1 真 NULL，原目录唯一索引、旧 ID、原无文件及 Missing 历史、孤立 MediaFile 关系不重写。未新增独立作品业务 API、前端、用户可见或实际权限。
- SQLite 两向触发器利用单写事务；PG 两向 volatile guard 先对同一 ItemId 的内部 mutex 行进行原子冲突写，再校验另一张表（RC 新快照、RR/serializable 冲突可拒绝），不是永久身份登记、不是权限。mutex 仅协调，未进入业务模型与备份，恢复后按需产生。保留旧普通 orphan ID 合法回归：普通目录可重新使用仍对应目录的旧 orphan ID；独立作品不得绑定有文件的 ID。实际 PG 并发尚待独立合成验收，不宣称证明完毕。
- 由于 SQLite provider 会把自定义 Sql 排到表重建前，真实首试失败后拆为 shape 与 guard 两迁移。应用启动需要完整真实约束与触发器/函数/主键校验，不能在仅 shape 状态启动或以历史 stamp 代替；旧接管精确写旧阶段史后执行新迁移。无版本历史的 EnsureCreated 模型仅在完整形状、无现独立数据且完全无guard对象时安装；部分/已登记破损拒绝。降级先拒绝含真独立作品；普通回退发现原 raw DROP COLUMN 遇重建后 table-level CHECK，改用 provider 删除CHECK和列；实际 Up/Down/Up 持续保留旧行/索引/历史。
- 备份维持原版本/列/权限合同，支持同版真正独立 NULL 及普通历史，预检先读作品、记录独立 ID，检查文件表交叉关系；实际恢复仍受 DB 触发器。首次试验发现 BackupSchema.Null 解码为 DBNull，已修复，不将其转换为假路径。旧普通 backup contract 不放宽。
- Windows 最终定向16/16：Standalone14/14（含 Windows PG provider SQL 生成 1 项仅设计、真实 SQLite 其余，最新 schema 备份/降级/普通历史及两方向单写并发），普通C4同版备份删除1/1、普通C5 canonical真实合成HTTP1/1；0失败/0跳过。独立真实PG正在验收，未提前启用业务；不含全项目综合回归。已生成源码ZIP SHA256 `fbb3f26578714ce9e3fa7cbcae8363a44231a6d74ee4ce61887aa2aa57ae1809` (6,127,176 bytes) Library `libfile_fde3_f-8d7618c5c0b48191b324b8579dfa301c_3ff19058bffc8191853cb2dd5fdfac3b`，git注释精确提交、1739文件可读。Windows成功证据 SHA256 `71744635bd17b534883a1537274e203506cc7ef15e48c62235f448d65bee7a16` (2152 bytes) Library `libfile_fde3_f-1b5ea24417a48191b12378dfb49af6b5_3ff19058bffc8191853cb2dd5fdfac3b`。
- 下一最小业务片：仅默认关闭的后台明确私有普通库，管理员当前JWT/明确指定账号，preview/confirm/RequestId receipt，使用真实 ItemId，事务内验证不撞旧历史 ID，零文件/播放单元/资源/源链接，普通读取继续 Origin0。不能将此次数据库结构候选冒称已开启业务或正式迁移。

## 独立真实 PostgreSQL 补验

独立云临时 PostgreSQL 17（随机 TCP 58187，非正式库）对精确源码 `fe5fef9` 初测 2/3：一条 RepeatableRead 的真实 SQLSTATE 40001 已出现，但 EF 将 DbUpdateException 包在 InvalidOperationException 内，旧测试观察失败且未完成该条终断言。仅修正测试异常捕获，严格匹配 PG + RR + DbUpdateException 内层 PostgresException 40001，不改变生产 DDL、原检查和终态断言。补验精确云 tree `e138059e3d0c7da873d2fb45082884f8dc331df3`，测试归一 blob `37d8472632676892c3b630c974ffa2013bc87150`，新的专用空 DB 实际 3/3、0失败/跳过：真实注册迁移、同版备份、普通/orphan历史、拒绝降级以及双向 RC23514/RR40001 并发；最终只允许一种状态，真实临时服务已关闭。Windows 原精确生产代码 16/16，测试补丁本地独立提交 `a8c67abc556f92d645f36d898ec7b08f3828cf3a`（blob 与云精确一致；tree包含已记录文档），无生产启用。其他 PG 用例证据与最终综合回归分开统计。
