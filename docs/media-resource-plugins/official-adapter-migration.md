# 官方旧驱动 / 元数据源 SDK 桥接实施记录

日期：2027-01-01。基线：1b4d15d3693cd60139304f5e94c2d0668442a3fb。仅隔离工作树开发，不切换生产消费者，不注册第二套旧服务，不访问实际用户媒体、凭据、账户或正式数据库。

## 迁移清单与注册约定

| 旧标识 | 官方 providerId | 隔离验收方式 |
|---|---|---|
| Local | legacy-storage-local | 实际 LocalDriver + 合成临时目录；ACL、链接、分页、范围 |
| WebDAV | legacy-storage-webdav | 真实 WebDavDriver + 随机回环端口认证端点；PROPFIND、原生206、拒绝忽略范围 |
| S3 | legacy-storage-s3 | 实际 S3Driver/Minio + 合成 HTTP；20 MB 文件大偏移3字节读取、错误206拒绝，避免全对象内存读取 |
| FTP | legacy-storage-ftp | 实际 FtpDriver/FluentFTP 与隔离 OpenList FTP 服务；原生 REST 偏移、旧密码与根目录 |
| SFTP | legacy-storage-sftp | 实际 SftpDriver/SSH.NET 与隔离 OpenList SFTP 服务；原生可定位流、旧密码与根目录 |
| SMB | legacy-storage-smb | 实际 SmbDriver/SmbFileSystem/SmbFileStream + 模拟 ISMBFileStore；验证旧共享配置、真实字节偏移、没有写请求；未占用系统445 |
| AliyundriveOpen | legacy-storage-aliyundriveopen | 实际旧 driver + 合成 API/回调 Range；旧 Addition，不公开签名链接 |
| 115 | legacy-storage-115 | 实际旧 driver + 合成 API/CDN；原 Cookie、范围、新鲜父目录、拒绝私网和凭据外泄 |
| PikPak | legacy-storage-pikpak | 实际旧 driver + 合成 API/CDN；原 refresh_token、范围、拒绝私网和凭据外泄 |
| tmdb | legacy-scraper-tmdb | 实际 provider + 无网络注入 HTTP；严格状态、身份、授权图片 |
| code | legacy-scraper-code | 实际 provider + Custom API 源链合成数据；安全图片读取；原多站点链保留 |

每条内置 manifest ID 为 `official.<providerId>`，以精确旧标识为 `legacyAliases`，不复制原 `Storage.Addition` 和站点设置，更不会把已有凭据放入 SDK `Context.Settings`。通过 `OfficialStorageSdkCatalog.Manifests()/Bind(...)`、`OfficialScraperSdkCatalog.Manifests()/Bind(...)` 的可信工厂创建绑定；不从目录加载该类，不做无参反射，不用动态包旁路信任。宿主必须把 11 个 alias 纳入 ReservedProviderIds、11 个 manifest ID 纳入 OfficialPluginIds，按实例/授权创建工厂绑定，且只在迁移开关明确启用后替换旧消费者。

## 安全与能力边界

- 存储实例绑定旧数据库记录 ID、旧配置摘要、实际已挂载 driver 引用、配置修订号、当前权限回调。会话不持有另一连接，不负责销毁原挂载。调用读取原 VFS；范围读取优先驱动自有 SDK 专用 `IStorageNativeRangeReader` 或已存在的 Ali RangeReader，绝不返回签名外链。未证明的 StableStorageId/StableId/Version 留空。当底层不支持精确偏移时返回 NotSupported 或 Unavailable，不无界缓冲、不假称成功。
- 只读 SDK 会话没有 Write/Move 接口；原驱动可写并不等于支持 SDK 条件写入。远程旧枚举无法证明完整性，Complete 固定 false，严禁判定资源缺失。分页游标同会话、同目录、限量、限时且单次消费。路径须规范化，拒绝越权、嵌套挂载、Local 可观察的重解析点，读取前后重校配置及 ACL；仍需要宿主既有锁定路径租约，不能代替防 TOCTOU 的物理句柄。读取提前结束报告 unavailable。
- WebDAV 使用原 endpoint/root/credentials，不自动重定向；S3 内部短效签名只允许配置的 bucket endpoint，验证206范围/总大小/长度/identity 编码；FTP 使用 REST 指定偏移，SFTP/SMB 保留原生流 Seek。SDK 不改变旧公开下载路径或正式消费者。
- 云盘 115/PikPak 原 API 源与凭据保持，原生范围下载使用独立公开 HTTPS 策略，拒绝非公开 DNS 答案、IP 字面值、非443、重定向、Cookie/凭据；连接时只使用已经验证的解析地址。若实际供应商需要私有网关、重定向或代理则 SDK 保守失败，不静默绕过。
- TMDB SDK 独有严格错误分支区分 401/403、429、明确详情 404、合法空搜索、网络失败及身份不符，原调用行为不变。图片仅接受真实详情返回的 TMDB 相对路径，16MiB 先限后读。
- Code 保留原 CodeSourceChain（custom/r18/1pondo/fc2/javbus/javdb/avsox）设置、优先级、置信与 hints 路径；聚合无结果若无法确认来源不存在，报告 unavailable。图片只能通过与来源/作品/修订绑定的短期不透明票据读取，内置 catalog 默认提供公开 HTTPS DNS 固定连接策略，禁重定向/凭据/代理，16MiB 先限后读；可信宿主可替换该 reader，外部调用不得提供任意 URL。
- 下游如需具体人员原始 ID、逐站置信和剧集集级字段，应先扩展 SDK 公开协议，不能凭空生成。此记录为隔离开发证据；正式内置宿主注册、正式运行消费者切换、真实外部供应商账号与 SMB 网络联调、原子条件写/移动仍需专项授权和验收，没有将其计为正式上线。

## 合成测试

Windows Release 编译通过，OfficialLegacyAdapterTests 14/14。9 个实际旧驱动类型均已验证：本地临时目录、合成注入 HTTP、随机回环 WebDAV / FTP / SFTP（独立临时 SQLite、内存 VFS），SMB 使用模拟 FileStore、不接触系统445。额外验证 TMDB/Code 实际 provider，11 份 manifest 结构与兼容性、外部伪造及重复来源拒绝；所有外部 HTTP 均为注入响应，从未访问真实外部供应商。已安装 SDK 及本地仓库包复用，无新增第三方包。
