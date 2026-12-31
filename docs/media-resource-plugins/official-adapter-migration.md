# 官方旧驱动 / 元数据源 SDK 桥接实施记录

日期：2027-01-01。基线：1b4d15d3693cd60139304f5e94c2d0668442a3fb。仅隔离工作树开发，不切换生产消费者，不注册第二套旧服务，不读写实际媒体、凭据或正式数据库。

## 迁移清单与注册约定

| 旧标识 | 官方 providerId | 状态 |
|---|---|---|
| Local | legacy-storage-local | 实际 LocalDriver + 合成临时目录通过 |
| WebDAV | legacy-storage-webdav | 复用原 DriverBase；未完成实际远程服务联调 |
| S3 | legacy-storage-s3 | 复用原 DriverBase；旧 S3 全对象内存读超过 16 MiB 禁止，待原生分段读取 |
| FTP | legacy-storage-ftp | 复用原 DriverBase；未完成实际远程服务联调 |
| SFTP | legacy-storage-sftp | 复用原 DriverBase；未完成实际远程服务联调 |
| SMB | legacy-storage-smb | 复用原 DriverBase；未完成实际远程服务联调 |
| AliyundriveOpen | legacy-storage-aliyundriveopen | 实际旧 driver + 合成 API/回调 Range 通过 |
| 115 | legacy-storage-115 | 复用原 DriverBase；未完成真实服务联调；无可验证偏移能力时 NotSupported |
| PikPak | legacy-storage-pikpak | 同上 |
| tmdb | legacy-scraper-tmdb | 实际 provider + 无网络注入 HTTP 通过 |
| code | legacy-scraper-code | 实际 provider + Custom API 源链合成数据通过；原多站点链保留 |

每条内置 manifest ID 为 `official.<providerId>`，以精确旧标识为 `legacyAliases`，不复制原 `Storage.Addition` 和站点设置，更不会把已有凭据放入 SDK `Context.Settings`。通过 `OfficialStorageSdkCatalog.Manifests()/Bind(...)`、`OfficialScraperSdkCatalog.Manifests()/Bind(...)` 的可信工厂创建绑定；不从目录加载该类，不做无参反射，不用动态包旁路信任。宿主必须把 11 个 alias 纳入 ReservedProviderIds、11 个 manifest ID 纳入 OfficialPluginIds，按实例/授权创建工厂绑定，且只在迁移开关明确启用后替换旧消费者。

## 安全与能力边界

- 存储实例绑定旧数据库记录 ID、旧配置摘要、实际已挂载 driver 引用、配置修订号、当前权限回调。会话不持有另一连接，不负责销毁原挂载。调用读取原 VFS；范围读取优先驱动自有 RangeReader，绝不返回签名外链。未证明的 StableStorageId/StableId/Version 留空。
- 只读 SDK 会话没有 Write/Move 接口；原驱动可写并不等于支持 SDK 条件写入。远程旧枚举无法证明完整性，Complete 固定 false，严禁判定资源缺失。分页游标同会话、同目录、限量、限时且单次消费。路径须规范化，拒绝越权、嵌套挂载、Local 可观察的重解析点，读取前后重校配置及 ACL；仍需要宿主既有锁定路径租约，不能代替防 TOCTOU 的物理句柄。
- TMDB SDK 独有严格错误分支区分实际 401/403、429、明确详情 404、合法空搜索、网络失败及身份不符，原调用行为不变。图片仅接受真实详情返回的 TMDB 相对路径，16MiB 先限后读。
- Code 来源保留原 CodeSourceChain（custom/r18/1pondo/fc2/javbus/javdb/avsox）设置、优先级、置信与 hints 路径；聚合无结果若无法确认来源不存在，报告 unavailable。SDK 不接受任意外链作为 ArtworkId。仅在宿主提供已经校验出站、限长的 reader 时开放 Code 图片，默认拒绝旧任意 URL fetch。下游若需具体人员原始 ID、逐站置信和剧集集级字段，应先扩展 SDK 公开协议，不能凭空生成。
- 此记录为隔离开发证据；正式内置宿主注册、正式运行消费者切换、7 类未联调驱动的真实协议测试、Code 图片安全网络 reader、S3 原生大文件范围、文件原子匹配写/移动均仍需要后续专项验收；没有把它们计为正式上线。

## 合成测试

Windows Release 单元/集成：OfficialLegacyAdapterTests 8/8 验证实际 Local、AliyundriveOpen、TMDB、Code；旧配置、凭据使用、ACL 撤销、范围读取、失败状态、空结果、真实详情身份、只读接口、恶意图片票据/外链、11 份 manifest 结构与兼容性、外部伪造及重复来源拒绝。所有 HTTP 均为注入响应，从未访问真实外部供应商。
