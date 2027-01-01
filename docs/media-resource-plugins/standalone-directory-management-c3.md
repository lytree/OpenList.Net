# S0-c3 既有目录型管理与元数据入口兼容

状态：本片实现完成、Windows 必要定向测试通过；实际 PG 和全量联合回归延至优先功能完成后。精确代码 `006d443ca7393530ba5dc0550d47a4715acdf36d` / tree `6ae769023d3be072a4887475c650b05e33b61da5`，独立基线 `041bdd5`。`DirectoryPath` 仍非空、数据库仍严格 origin0，无独立作品/来源绑定功能新增，无新授权、正式迁移、外部真实来源访问、媒体文件操作或发布/HLS/远端推送。

## 已完成

- `DirectoryWork.IntakeDirectory` 将“选中已有普通目录型作品”和“真实新目录作品的候选父级”严格区分。已有作品必须是明确目录来源且有目录值；不允许用候选父级补一个已有无路径作品。只对确实没有已选作品的真实观察值推导父目录；此 helper 不是路径验证和权限，原 root/claim/Local/path exists/revision/native evidence 判断继续执行。`ResourceIntakeDecisionEndpoints` 预览目标筛选、实际确认前重复目录型身份检查、创建/关联前核对与 plan 相同目录；原 raw 目录冲突索引保留。
- 旧 Graph status、source capture 与原 receipt replay 已经需要当前有效作品时增加目录型约束；目录重绑和文件身份捕获在物理读取前增加同样的明确来源检查。原既有的文件、资源、版本、根范围、native evidence、ACL 与 idempotency 条件不变。`ResourceGraphFoundation` 旧关联和含片源的 membership 确认要求当前明确目录型，已有管理 membership/ownership 的 current target 检查同理。未改变低层已有撤销、历史/账本审计或备份原始查询；未来独立作品的撤销/owner lifecycle 仍待单独设计。
- 旧 `MediaBridge.Association` 的目录获取/旧重绑保护明确目录来源；不能把无路径作品当作旧目录重新定位。原目录冲突 raw checks 保留。
- `PrimaryMetadataService.EligibleItems` 与 `CaptureAsync` 当前只处理明确目录来源，现有普通**真正无文件**作品仍可经原授权政策、ownership/membership/provider 和字段证据流程处理。保护性 `OwnedByPrimaryPipelineAsync` 的 raw 旧记录查询不缩窄，不打开 legacy fallback。Legacy scrape/match/approve、批量路径及实际 `ApplyCoreAsync` 前明确目录来源；代码提示、混合规则和本地 NFO 路径通过 typed view 取原目录，不改 provider 优先级、文件所有权或调用条件。
- 本片尚未实现普通目录之外的 metadata-only 读取/写入、创建或真正资源绑定；未改 EpisodeDownload 的外部来源链路、额外 root 完整消费者、全局文件过滤、低层复用历史与所有直接 FileId 客户端。严格 schema 保持禁止其他 origin；未创建伪来源数据去绕过它。剩余消费者需在后续 c4/独立新片审查，不能把现有条件当作未来全域 authorization。

## 定向验证

| Windows 实际测试 | 通过 |
|---|---:|
| `DirectoryManagementCompatibilityTests`（真实合成 SQLite current migration、2 个普通真实目录型项、其中无文件；现存选择与新目录推导分离；zero MediaFile/绑定写） | 1/1 |
| `PrimaryMetadataApiTests/No_files_explicit_provider_original_image_manual_lock_and_authority_fencing`（真实隔离 Kestrel、合成 fixture provider，真正普通无文件作品仍可经现有政策、手工锁、图片/历史、明确状态与重放/陈旧拒绝） | 1/1 |
| `ResourceGraphManagementApiTests/Default_Runtime_Closed_And_Anonymous_Management_Is_Denied`（现有关闭门和匿名管理拒绝） | 1/1 |
| `MediaScrapeTargetTests/Scrape_File_Uses_File_Name_As_Search_Hint`（合成 provider） | 1/1 |
| `MediaScrapeTargetTests/Scrape_File_Rejects_File_From_Another_Item`（不调用其他文件的 provider） | 1/1 |
| 合计 | **5/5** |

编译通过，零失败/跳过。全部合成 fixture，无真实 provider 或生产源请求。未在此片实际重新执行完整目录重绑/Graph 新资源绑定/授权测试（保持用户优先功能后一次性验收指示）；原路径权限、旧直接 API、现有物理冲突和管理接口在最终合并候选再作完整归纳。新测试在严格 current schema 上通过，可复用实际独立 PG fixture；本片实际 PG 未运行，之前 S0-b 的实际 PG 不能计入此片。

证据 ZIP SHA256 `2c5c0f95d770d97303a5962c037c383aadeb070d8c07d23e78d22e7aed60426b`，5,358 bytes；Library `libfile_fde3_f-79be7fddbb588191b4d45bc25cf0fe52_3ff19058bffc8191853cb2dd5fdfac3b`。

下一片 c4 删除、备份及旧兼容防误处理；不自动开放任何新的来源/业务权能。c1 14/14、c2 9/9、c3 5/5 为独立阶段定向记录，非合并后的全项目回归；待优先功能完成统一验收。
