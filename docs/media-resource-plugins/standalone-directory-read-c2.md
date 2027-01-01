# S0-c2 普通业务读取与既有 DTO 兼容基础

状态：本片已实现、Windows 定向测试通过；**实际 c2 PostgreSQL 和完整联合回归待优先功能完成后**。代码提交 `d4fd7816b6e2ea207ad0658601f090fb9747be8b` / tree `3f209e46f30abf125fee2f1c745dbb53ba3ec15d`，独立基线 `61bfec9`。没有执行 nullable migration、独立作品创建、真实媒体操作、权限扩授、正式数据库升级、发布/HLS代码或主分支/远端变更。

## 已完成范围

- 当前 EF `MediaItem` 普通全局读取/显示明确限定 `WorkOrigin=Directory`，放在原根范围、折叠、附加源、内容过滤之外，不改原条件。实际 `IgnoreQueryFilters` 仍提供完整原始记录给既有影子/审计/物理冲突路径。严格数据库当前只允许 origin0，旧业务行语义不变；无文件不是来源类型。
- `MediaLibraryService` 普通 list/union、sync/async `CanSeeItem` 均先限定目录型，避免将未来未知来源传给现有 `IsPathVisible`（原实现始终 true）。不替代、不放松原 Library/Root/Graph/文件许可。`MediaCatalogService` 统一的可见条目+ID 投影，以及 `MediaKeywords` 目录/文件名检索，都明确目录来源；普通目录下没有文件、真正 Missing、相邻有效目录和个人状态继续保有。
- `MediaGraphConsumerAccess` 现有普通 Graph 读取入口使用目录限定；既有 Graph grant、实际目录和读取根证明、源版本/真实路径、艺术图和文件保护逻辑未增加任何新 grant。若有效成员资格到后续取项时消失，返回空结果而不是抛异常；不回退到其他 scope。未实现独立作品的 metadata-only 读取权限。
- **既有 wire contract 不变**：`directory_path` 仍为普通目录实际值；`WorkOrigin` 仍 `JsonIgnore`。已存在 Graph DTO 空字符串掩码不能用于证明来源类型；前端原非空 path 动作保护保持现状。当前不增加“虚拟目录”、不把空路径或库根视为独立作品权能，也不提前声明客户端支持 nullable。后续 metadata-only 需要明确独立授权/DTO 新路径，再核实旧客户端头部兼容与无路径文案。
- 明确未改 **全局 MediaFile 查询过滤器**。独立作品目前 DB 禁用、源附着未实施；未来允许其他来源前须单独审查现有直接 FileId、旧兼容、孤儿记录、个人历史、播放/图片等消费者，不可依赖项过滤器推断原始文件权限。未触动曾被阻止的 HLS/发布模块及其新验证。

## 定向验证

| Windows 实际测试 | 通过 |
|---|---:|
| `DirectoryReadCompatibilityTests`（真实合成 SQLite 当前 migrations） | 1/1 |
| `MediaLibraryPrivacyTests`（原普通可见性、隐私、详情与统计） | 7/7 |
| `ResourceGraphManagementApiTests/Explicit_Consumer_Grants_Scope_Real_Readers_And_Share_Only_Confirmed_Unit_Progress`（既有隔离真实 API 普通 reader grant、列表/详情/普通直读、图片/字幕/历史与撤销；无正式 grant 或 HLS/发布） | 1/1 |
| 合计 | **9/9** |

编译通过，零失败、零跳过。新用例在原库根=`/`、邻接公共目录/私有目录、开启现有 FilterMediaDisplay 状态下，核对真实提供方生成 `WorkOrigin=0` 查询条件而 raw reconciliation 查询没有该新增条件。正常无文件的收藏作品、真实旧 Missing 文件不被当作可播（详情仍在），普通邻接文件照旧可见，私有作品对访客404、不出现在搜索/聚合。列表/详情/文件名单/keyword/home/facets/stats/收藏/历史实际验证；既有 JSON 路径值及不序列化 WorkOrigin 已验证。没有创建 pseudo standalone 或用假路径代替实际 work identity。

Windows 日志证据 ZIP SHA256 `328d7a315c720a84c36a668e05f30b669a94742ca7e0aee777dae758c50a3405`，4,386 bytes；Library `libfile_fde3_f-ad2d6d619f948191980fb3bd221a3938_3ff19058bffc8191853cb2dd5fdfac3b`。已完成的 S0-b PG 是不同提交，不计入此片。此片 `DirectoryReadCompatibilityTests` 可复用严格的真实隔离 PG fixture，按用户优先功能后全量验收要求暂不重新初始化云 SDK/PG，不冒称已运行 PG。

下一片 c3 需逐步收口 directory-specific 管理/Graph capture、资源候选绑定、路径重绑、legacy 元数据入口；c4 再核对删除/备份和兼容剩余。鉴于当前 strict schema，建立未来 pathless 业务入口并不是本片任务。完整合并候选尚未批准。
