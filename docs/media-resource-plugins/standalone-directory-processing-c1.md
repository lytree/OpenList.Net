# S0-c1 普通目录扫描、series 和 Missing 模型适配

状态：已完成本片实现及 Windows 必要定向回归；**完整联合回归与本片实际 PostgreSQL 测试待最终阶段**。代码与精确清单提交 `f369f0bd63129879873a92899400ffab8c473776`、tree `5aeacefb27a2167dc17bef9e730421ab0d75d33f`，独立基线 S0-b `de6aae3`。没有开放独立无路径作品功能、没有修改数据库约束、权限、插件、发布、HLS 或正式库。原工作区和远端未写。

## 本片实现范围

- `DirectoryWork.Query` 给 SQL 查询明确 `WorkOrigin=Directory`；`Require` 为目录型实体建立非空路径 typed view，路径值按原样保留，不替代 root 权限/路径校验，不把文件数当来源类型。不伪造源路径。
- `MediaScanSession` 的目录键字典改为 typed view，保留既有 ordinal 字符串比较、老普通无文件目录、旧实体 ID 和 pending/sidecar 处理。普通 `CreateAsync` 以及 root-scoped 主扫描均先明确目录来源，扫描收尾仍仅处理原目录型文件及历史，不触发自动移除。Root-scoped 跨根原始 `MediaItems/MediaFiles.IgnoreQueryFilters` 联合查询刻意不加来源过滤，完整保留物理文件冲突检测。未知新类型没有目录索引资格不代表其文件不存在。S3 实际非目录源绑定尚未实现，旧非 root-scoped 路径后续仍须验证。
- `SeriesFolderRules` 目录目标/源字典由 typed view 建立，原 raw 物理附件和关联冲突逻辑不变；`SeriesFolders.ApplyType` 通过 typed view 获路径。已存在的 ID、分组回滚、用户进度与历史引用保持。
- `MissingReview` 仅选择已确认是目录型的旧 Missing 作品；实际 `WorkOrigin` 验证在 confirm 时再次核对，单独 materialize 原始目录型 IDs，避免嵌入 `IgnoreQueryFilters` 改变外层 MediaFiles 原查询过滤语义。原 root/revision/proof/replay/保留条件保持。旧普通无文件不被视作 Missing 或 standalone。
- 精确消费者盘点及四片计划见 [standalone-directory-consumer-inventory.md](standalone-directory-consumer-inventory.md)。本片未适配其他 root canonical 字典、一般物理 cleanup、发布、读取授权、Graph/管理路径和备份，未打开任何能力门。

## 定向验收（2027-01-01）

遵循用户“先完成优先功能，最后统一完整回归”，本片仅实施必要的编译/关键不变量定向回归。

| Windows 实际测试 | 通过 |
|---|---:|
| `DirectoryWorkProcessingTests` 新合成真实 SQLite migration + in-memory VFS walk/series preview+confirm/真实文件删除后的缺失分类及 Missing list、ordinary fileless/history/邻接保持；跨根原始索引冲突拒绝 | 2/2 |
| `SeriesFolderTests` | 5/5 |
| `MediaCleanupTests/Review_*` | 2/2 |
| `MissingAndOrphanCleanupRequireCurrentRootProofAndRejectOldPreview` | 1/1 |
| `Missing_Review_Rechecks_Ownership_Changed_After_Preview` | 1/1 |
| `MediaScanProtectionTests/Cross_Root_Association_Is_Not_Reassigned_Or_Marked_Missing` | 1/1 |
| `MediaScanProtectionTests/Multi_Root_Core_Classifies_Only_Completed_Roots_And_Preserves_Identities` | 1/1 |
| `MediaScanProtectionTests/Complete_Scan_Adds_New_Files_And_Never_Removes_Missing_Records` | 1/1 |
| 合计 | **14/14** |

零失败、零跳过。新的两条实际使用真实提供方隔离 fixture：初始目录、两季文件和普通文件由合成内存 VFS walk，真实 series preview/confirm 后原 FileId、所属工作 ID 和用户播放位置保留；移除合成内存文件触发真实 complete scan 分类，原 Missing ID/历史仍在、实际 Missing 查询只含真实 Missing，不包含正常无文件的收藏作品；邻接普通目录与历史保持。另一条使用旧普通目录型跨 root 文件关联验证 raw 冲突不被新 typed index 隐藏、不自动重新绑定。没有建立 pseudo standalone、虚拟占位路径或真实媒体读取。

Windows 日志证据 ZIP：SHA256 `a7fce2605bcc538b363bb6d3184a672a6220abbc8a57df149f8495cc473a7e58`，6,673 bytes；Library `libfile_fde3_f-f328cf0631188191a73b80b1fac9e159_3ff19058bffc8191853cb2dd5fdfac3b`。此前 S0-b 真实 PG 8/8 证据为不同提交，不计入本片。当前云端 offline、之前独立运行环境在重连后多次被重建，依用户优先实现后整体验收指示，本片不耗时重新安装工具；`DirectoryWorkProcessingTests` 已复用严格 loopback high-port 独立 PG fixture，可在最终综合的 actual PG 环境以同一测试类执行。尚未声称本片通过实际 PG 或完整全项目回归。

后续优先 c2 普通读取查询与 DTO 安全收口，保持已有 ACL/正常无文件历史；c3 管理/Graph 和元数据入口，c4 删除/备份及兼容；逐片仅必要定向测试，全部优先代码完成后再统一合并候选回归。不执行正式迁移、实际数据操作、对外授权或发布/推送。
