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

- 存储实例绑定旧数据库记录 ID、旧配置摘要、实际已挂载 driver 引用、配置修订号、当前权限回调。会话不持有另一连接，不负责销毁原挂载。调用读取原 VFS；范围读取优先驱动自有 SDK 专用 `IStorageNativeRangeReader` 或已存在的 Ali RangeReader，绝不返回签名外链。未证明的 StableStorageId/StableId/Version 留空（第三批阿里云盘原生 ID、S3 HEAD ETag 特例见下文）。当底层不支持精确偏移时返回 NotSupported 或 Unavailable，不无界缓冲、不假称成功。
- 普通 SDK 会话没有 Write/Move 接口；原驱动可写并不等于支持 SDK 条件写入。第三批新增的 S3 专用条件写是明确 opt-in 的特例，见下文。远程旧枚举无法证明完整性，Complete 固定 false，严禁判定资源缺失。分页游标同会话、同目录、限量、限时且单次消费。路径须规范化，拒绝越权、嵌套挂载、Local 可观察的重解析点，读取前后重校配置及 ACL；仍需要宿主既有锁定路径租约，不能代替防 TOCTOU 的物理句柄。读取提前结束报告 unavailable。
- WebDAV 使用原 endpoint/root/credentials，不自动重定向；S3 内部短效签名只允许配置的 bucket endpoint，验证206范围/总大小/长度/identity 编码；FTP 使用 REST 指定偏移，SFTP/SMB 保留原生流 Seek。SDK 不改变旧公开下载路径或正式消费者。
- 云盘 115/PikPak 原 API 源与凭据保持，原生范围下载使用独立公开 HTTPS 策略，拒绝非公开 DNS 答案、IP 字面值、非443、重定向、Cookie/凭据；连接时只使用已经验证的解析地址。若实际供应商需要私有网关、重定向或代理则 SDK 保守失败，不静默绕过。
- TMDB SDK 独有严格错误分支区分 401/403、429、明确详情 404、合法空搜索、网络失败及身份不符，原调用行为不变。图片仅接受真实详情返回的 TMDB 相对路径，16MiB 先限后读。
- Code 保留原 CodeSourceChain（custom/r18/1pondo/fc2/javbus/javdb/avsox）设置、优先级、置信与 hints 路径；聚合无结果若无法确认来源不存在，报告 unavailable。图片只能通过与来源/作品/修订绑定的短期不透明票据读取，内置 catalog 默认提供公开 HTTPS DNS 固定连接策略，禁重定向/凭据/代理，16MiB 先限后读；可信宿主可替换该 reader，外部调用不得提供任意 URL。
- 下游如需具体人员原始 ID、逐站置信和剧集集级字段，应先扩展 SDK 公开协议，不能凭空生成。此记录为隔离开发证据；正式内置宿主注册、正式运行消费者切换、真实外部供应商账号与 SMB 网络联调、实际供应商原子条件写/移动仍需专项授权和验收，没有将其计为正式上线。

## 合成测试

Windows Release 编译通过，OfficialLegacyAdapterTests 14/14。9 个实际旧驱动类型均已验证：本地临时目录、合成注入 HTTP、随机回环 WebDAV / FTP / SFTP（独立临时 SQLite、内存 VFS），SMB 使用模拟 FileStore、不接触系统445。额外验证 TMDB/Code 实际 provider，11 份 manifest 结构与兼容性、外部伪造及重复来源拒绝；所有外部 HTTP 均为注入响应，从未访问真实外部供应商。已安装 SDK 及本地仓库包复用，无新增第三方包。

## 第三批：稳定对象身份、版本与条件操作（默认关闭）

| 旧标识 | 原生稳定仓/对象 ID | 版本 | SDK 条件创建/更新 | SDK 移动 |
|---|---|---|---|---|
| AliyundriveOpen | 原生 user_id + drive_id 组成透明度受控的仓标识；file_id 在该域内派生 opaque ID | 旧模型 content_hash 不是原子更新版本，不提供 | 未证明原子条件上传，不开放 | 旧 rename/move API 的拒绝覆盖与实际竞争未验证，不开放 |
| S3 | 无（bucket/key/access key 不是稳定账户/对象身份） | HEAD 官方 ETag，保留大小写、拒绝弱/异常 token；用于 If-Match 内容验证，不等于不可重用历史代次 | CreateOnly 仅既有已验证 HTTPS `direct_upload`；MatchVersion 再需单独验证并启用 `sdk_match_version`（默认 false）与精确宿主授权 | 既有 Copy/Delete 非原子，拒绝 |
| Local | 不由路径/mtime/size/散列伪造；物理文件ID须原生句柄专项 | 未证明 | 不绕过既有 NTFS 路径/租约/原子写防护 | 不绕过原既有物理执行门 |
| WebDAV | 旧 VFS 不提供可靠仓账户/资源扩展 ID | 旧 VFS 未提供强条件验证器 | 未证明实际服务 If-Match / If-None-Match 原子实现，不开放 | 未证明 Overwrite:F 在实际竞争中生效，不开放 |
| FTP / SFTP / SMB | 当前旧挂载未验证服务器内不可重用原生身份 | 未证明 | 不从普通可写流推断条件写，不开放 | FTP/SFTP 服务器行为及 SMB FILE_RENAME_INFORMATION 真实竞争未证明，不开放 |
| 115 / PikPak | 有内部远端 ID，但旧配置无法可靠绑定已验证账户/稳定仓域，不暴露为稳定 ID | 无强条件版本 | 原 NoUpload/无安全原子条件合同，不开放 | 原改名/移动 API 未证明目标不覆盖，不开放 |

阿里云盘每次独立从当前远端根 ID 遍历目录、验证唯一同名/唯一 file_id、类型与尺寸、提供方返回的父/Drive（有值时），不使用旧路径缓存作身份依据。相同 file_id 改名保留 opaque 稳定 ID，同一路径替换 file_id 改变 ID。原生身份不用于绕过当前路由/ACL/挂载配置。

S3 SDK 自身默认不暴露写 session。宿主必须显式提供单次授权回调 `OfficialStorageWriteAuthorization(VirtualPath, Mode, ExpectedVersion, Length, Sha256)`，并要求现有旧桶 DirectUploadEnabled 的 HTTPS/原子条件创建验证。更新还需单独确认新 `sdk_match_version` 开关。服务端只接收最大16MiB精确长度，不返回签名地址，绑定 If-None-Match 或 If-Match、SHA-256 checksum 和一次性写入标记，签名后 PUT 至配置的同桶端点。412 / 409 返回 conflict；请求成功需 HEAD 核验新 ETag、大小和唯一写入标记，未知结果或写后配置/ACL失效显式 `Unknown` 且 retryable=false。无条件 Overwrite、任意未验证模式和所有 SDK 移动拒绝。保留旧消费者原配置与行为。

验收包含真实 SDK/S3Driver 生成已签名请求传入合成原子供应商（原子临界区检查强条件、验证实际签名头域与内容校验和），两次并发条件创建/更新各只成功一次，另一请求 conflict；错误写后收据仅尝试一次且不自动重试；无宿主写授权不暴露写接口，未单独启用 MatchVersion 拒绝更新。此测试证实客户端的条件协议与失败契约，**不证明实际外部供应商的真实原子性**；真正桶须先单独验收才能启用。无真实媒体、真实账户、外部网络或正式数据库操作。Windows 环境无 WSL 分发版，Linux 实机验收由独立综合环境补充。

第三批最终 Windows Release 16 warnings / 0 errors；OfficialLegacyAdapterTests 15/15、AliyundriveOpenApiTests 21/21、S3DirectUploadTests 3/3、DriverTests 20/20（59/59，无失败跳过）。中英驱动 JSON 均合法。

## 第四批：SDK S3 精确对象缺失语义

SDK `StatAsync` 的 S3 非目录对象使用专用 SigV4 HEAD，签名同一挂载配置的 endpoint、bucket、root prefix、精确 object key，兼容 session token；不返回内部签名地址、不跳转、不输出凭据。通过当前授权和父目录读取后，已明确观察到的虚拟目录仍按目录处理；没有目录命中的精确对象只以 HEAD 状态判定：200 且显式长度为存在，返回原生 ETag/修改时间；明确 HTTP 404（无额外错误码或 NoSuchKey/NotFound）为 NotFound。NoSuchBucket、其他错误码、403、超时、网络异常、重定向、响应对象不一致、缺失内容长度，以及失败列表/未知状态保持 unavailable。空列表或 Complete=false 本身不能证明不存在。此语义供经额外授权的条件 CreateOnly 使用，仍不代替真实供应商条件写原子验证、目标目录租约或业务授权；不会改变旧消费者行为。

第四批 Windows Release 编译0错误；OfficialLegacyAdapterTests 16/16、S3DirectUploadTests 3/3、DriverTests 20/20（39/39）。独立合成签名HEAD精确键与session token、404/403/timeout、错误桶、未知状态、重定向、缺失长度、空/失败列表、ACL拒绝均验证。

## 2027-01-01 · 主管元数据实际消费与独立浏览器验收

- 主管库刮削的生产 DI 已接入官方可信 resolver；选择 tmdb/code 后，仅使用现有 provider 实例、既有设置、官方已注册宿主，以及当次 scope/revision；每次 API 查当前主管库、作品、收录、策略、指纹、离线和受保护状态。禁用、未配置及等待宿主重启时明确不可用，不退回旧刮削或其他来源。
- SDK 详情保留人物来源标识及结构化字段。原图 URL 仅保存在本次 SDK 绑定，候选可持久化的是版本化、不透明 SHA256 描述，不包含原始 URL 或凭据。Apply 重新从相同来源取完整候选并核对，图片变化拒绝；本次详情才能使用对应短期艺术资源票据。任何授权变化、跨源或未授权 URL 均拒绝。
- Windows Release 0 错误；OfficialLegacyAdapterTests 17/17，包括合成真实 TMDB HTTP 的独立 scope 新票据、人物来源ID、稳定描述及已撤销授权无额外请求。实际 Kestrel、临时 SQLite 及合成 TMDB HTTP 的 OfficialPrimaryMetadataResolverTests 1/1：拒绝非官方来源，签发真实预览，图像描述变化旧确认拒绝，重新预览并应用后手工标题保留且只新增一个元数据修订和一个独立原图，原片源数量不变，错误指纹/未选来源拒绝，宿主禁用后不再发供应商请求。
- 独立真实 Edge 插件界面 28/28 断言（桌面/390、深浅主题），新调用停用后立即封锁、重新启用仍待重启、其他存储继续可用、无 JS 错误和横向溢出。旧脚本 404 原因是测试宿主 dist 相对目录，改为脚本同仓库的绝对前端 build 路径，测试结束恢复原环境变量。实际数据库/挂载/供应商、正式服务和开关均未触碰；新流程仍为默认关闭的实验功能。
- 补验：同一实际主管 API 另建独立合成 Code 作品和库，只注册既有 CustomApiCodeSource，采用旧 media_code_api_url 配置及假 HTTP handler；TMDB 已停用时独立 Code 预览及确认仍成功，studio/series/confidence/源ID一致，两个独立主管元数据修订正确记录。真实 Kestrel 1/1、Release 0 错误。Web 全量 105 文件 706/706 通过，TypeScript/production build通过。
