# S1 / SW-05 独立作品 provider 字段候选离线基础（2027-01-01）

本批是可复用的**离线字段比较和显式确认规划**，不是已开放的 provider 功能。源码精确提交 14fa5603a0d48909b9a700e05701075ed064da77，tree c7a83bae2ca7e8ab1f8b32324b88c1da4767dd79，基于 afe49a3。没有注册路由/DI、没有调用外部服务、没有改动正式配置、没有用户授权、没有数据库写入/迁移，不涉及图片路径、片源、播放、同步。

## 已核对原文和真实代码

- 原 standalone-work-identity-plan.md S1 第67-68行、SW-05，要求人工搜索→选择→比较→明确应用→历史，以及与独立图片对象的权限校验；原有目录型 EligibleItems、自动 worker、legacy scraper 和同步不应扩大。
- IPrimaryMetadataProviderResolver 接受 ItemId/LibraryId/OwnershipRevision/PolicyRevision/ItemRevision/Fingerprint；OfficialPrimaryMetadataProviderResolver 每一次调用都会通过 PrimaryMetadataService.CaptureAsync 重核 authority，明确 DirectoryWork.Query 限制。不能通过 widening 原查询或替换 resolver 的校验将独立作品塞进原普通目录路径。
- IMetadataProvider 现有 SearchAsync/GetAsync/GetImageAsync，前两者返回候选和详情，后者处理图片。普通 PrimaryMetadataService.ApplyAsync 还涉及图片获取、WorkMetadataOperation/Revision/Asset 和同步。不能整条复用或添加 fallback；本批无任何真实 resolver/transport 绑定。
- 当前 S1 CaptureManualAsync 明确禁止非 manual history、provider operation/asset/sync target、旧 MetadataProvider/TmdbId/Code/图片路径，ManualHistoryAsync 鉴别 ManualAction/receipt；不应篡改原手工历史、自动把 provider 字段标记 manual 或伪造普通目录 identity。已有 S2 read 仍是局部元数据 DTO。

## 离线基础的明确能力

- StandaloneProviderCandidateFields.cs 在既有 S1 纯字段校验与 snapshot record 基础上，使用明确 policy（revision+digest匹配，指定官方 source、语言、有效当前 owner/member/item/history/same-library 和类型），只投影最多50行的唯一标识候选与标题/原名/年份/简介；含 URL/路径的 sourceId、错误类型数据、坏年份和重复候选拒绝；不输出海报/背景/图片令牌及其他 provider 字段。
- 输入 stamp 只是比较快照，不是权限票据；真实调用者仍须独立进行有效且当前的身份授权。本辅助方法没有能力取得 stamp、调用 provider、建立权限、产生网络请求或持久化凭证。空 policy、未知 source 或旧/变化 snapshot 拒绝比较。
- 手工明确选择已有候选的 ID，随后要求相同详情 ID；再选择允许字段，确认前重新提供新取详情，投影字段不一致/版本变化拒绝。现有 title 和人工年份/原名/简介（包括人工明确清空）不可覆盖，本批只可计划填补此前确实为空且无人为 owner 的可选字段。即使 policy 为 automatic，也没有自动选择或确认。
- 产生的只读字段 proposal 含规范化结果、source/外部 ID、明确改变字段和候选摘要，**不是持久化成功/receipt/history**，不可拿它跳过实际 actor/session、receipt 或事务锁；现有 S1 手工历史/旧 ordinary fingerprint 均未修改。
- 合成 IMetadataProvider fixture 无真实 HTTP：构造及未搜索时调用0次；显式搜索1次，显式详情及重新获取各1次，图片0次。3项用例覆盖人工保护、明确字段选择、错误/旧候选、owner/member/item/history/root/profile/policy 变化、空/异常/重复结果、未知 source、显式手工清空、无图片 token。Windows Release 0错误、77既有警告（80.61s），定向3/3（2.14s），未运行真实 SDK resolver/transport API、真实 PG、浏览器、全量回归。证据 ZIP 7067 bytes SHA256 4647BDF4530958C8CA0B9F401EBD29780B1986D119A23CB127CB4C35EF88BC34，Library libfile_fde3_f-a55e24ccd0c88191bb6221bf318657dd_3ff19058bffc8191853cb2dd5fdfac3b。

## 未完成的 SW-05 与必须先评审的设计

1. 独立 trusted host authority：需专门的 standalone resolver 与 per-call current S1 ownership/member/root/profile/policy/actor/session 检查，以及无文件/无片源/非保护的严格入口。禁止调用原目录 authority、凭旧创建 receipt 直接放行或把实际权限变成 UI 状态。仅明确配置的当前 source 和官方实例绑定，失败关闭，无自动 worker、无 fallback。
2. 独立 provider ledger：设计独立 operation/preview TTL、随机单次 ID、同一请求精确 replay、当前版本和事务内重校验；明确 source provenance、字段 owner、手工输入/显式清空与 provider 字段历史混合、唯一快照摘要/receipt 校验、恢复/撤销和旧手工 ledger 互通。要单独核查 S2 DTO 可见性、防止混合历史伪造、旧 backup/restore 后不能复活授权。此批没有应用、持久化、真正历史或对外 API/UI，不能标为整个 SW-05 通过。
3. 独立图片对象：需要明确 asset/BLOB 的当前 revision/ownership/content 类型/大小/摘要、管理与双层普通用户 ACL、专门读路由和缓存关闭、候选访问令牌不得落库/泄露；禁止借用普通 img/file/source 权限。需要另行批准的 fixture PNG + 官方 synthetic transport/真实 SDK 路径验收，无真实 provider 凭证/网络、无实际数据。
4. 后续才是 admin 搜索/候选比较/明确应用/历史 UI、旧服务隐藏及实际 Edge 深浅/窄屏验证。SW-06–09（普通回归、实际 SQLite/PG 恢复、旧用户/设备权限等）按用户优先功能完成后统一实施；S3 真片源不在本期。
