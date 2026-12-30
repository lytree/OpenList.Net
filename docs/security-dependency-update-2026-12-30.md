# 2026-12-30 .NET 依赖安全更新

## 范围

- [CVE-2026-128145 / GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)：现有 IdentityModel 8.23.0 间接引入 Microsoft.Bcl.Cryptography 10.0.2；升级至官方修复版 10.0.16。
- [CVE-2026-118747 / GHSA-vmv3-wvjp-wqpj](https://github.com/advisories/GHSA-vmv3-wvjp-wqpj)：现有 Fido2 4.2.0 间接引入 System.Formats.Cbor 9.0.0；保留 9.0 系列并升级至 9.0.24。
- 仅在 Infrastructure 中显式引用上述依赖，继续由中央包版本管理；不改变 JWT、通行密钥、权限、配置开关或业务数据。
- 进一步在实际 Cake 打包运行中发现 Cake.NuGet 6.2.0 间接使用 Pkcs 10.0.8，涉及 [CVE-2026-70162](https://github.com/advisories/GHSA-2fmv-rv2c-59x7) 和 [CVE-2026-84008](https://github.com/advisories/GHSA-846f-f764-76mx)。仅在文件式打包脚本显式引用中央版本 10.0.16；此项为构建工具依赖，不属于部署服务器的解决方案依赖。Runtime task 仅需一个 RID，串行还原适配受限构建环境。
- SDK 最低 10.0.405（官方 release metadata 对应 .NET / ASP.NET Core 10.0.16），允许同一主版本的更高 feature band。Server/CLI/Desktop 的 framework-dependent runtimeconfig 也要求 10.0.16（Server 和 CLI 同时要求 ASP.NET Core 10.0.16），独立发布包运行时组装拒绝低于 10.0.16 的 framework packs；Docker 的 SDK 与 ASP.NET Core 镜像分别指定 10.0.405 与 10.0.16。镜像更新需继续维护补丁号。
- Docker 预还原项目图补齐现有 Media 与 Media.Domain，复制 global.json，避免容器先用不完整项目图还原。

## 已发布 v0.15.0 的证据

[Release #71](https://github.com/lytree/OpenList.Net/actions/runs/52692733126) 的 14 个 Server/Desktop 打包任务均明确记录 Microsoft.NETCore.App 10.0.16、Microsoft.AspNetCore.App 10.0.16，亦均记录上述两项旧 NuGet 间接包的 NU1903/NU1902 警告。这证明发行构建的运行时版本已达修复版，但不能据此忽略包依赖或推断任意本地安装。正式服务未访问或改动。

## 验收

- 官方 NuGet 索引确认两个补丁版本均已发布；官方 SDK 元数据与本次安装输出确认 10.0.405 / 10.0.16。Microsoft 容器注册表确认两个指定镜像标签具有 linux amd64/arm/arm64 清单。
- 检查所有解决方案项目的还原资产（包括 CLI、Server、Infrastructure 和测试）中实际解析版本，以及审计警告。普通 CBOR map 编解码、JWT 发行/验证/撤销、登录与 2FA、WebAuthn 启用后的 options 与鉴权是兼容性验收范围。
- 通行密钥的真实硬件认证、Windows 所有包的实际安装及正式服务不在云端验收范围内。不得在真实账户或正式库上进行测试。

自行使用 framework-dependent 输出时，请同时安装 Microsoft.NETCore.App 与 Microsoft.AspNetCore.App 10.0.16 或更新安全补丁；发布包和 Docker 自带的运行时不等于系统全局运行时。SDK 10.0.405 的框架剪裁规则会在 Server/Media 中由 ASP.NET Core 共享框架提供 System.Formats.Cbor 10.0.16；CLI 同样使用 ASP.NET Core 共享框架；Infrastructure、数据库迁移和测试的 NuGet 资产解析到 9.0.24。两个来源均为修复版本，并非所有项目都需要复制同一 DLL。

### 云端实际验收（隔离 Linux x64）

- 11 个解决方案项目强制还原成功，包资产与 NuGet 漏洞扫描核实无已报告的 NU190 漏洞；Cake 文件式项目解析 Pkcs 10.0.16 且无 NU190 警告。
- Server、CLI、Desktop 输出 runtimeconfig 实际要求 10.0.16；CLI 与 Server 同时要求 Microsoft.AspNetCore.App。CLI `--help` 正常。
- JWT 9、登录/2FA/WebAuthn 16、CBOR 1、SSO 安全目标源 6、用户服务 14、访客权限 5、管理接口迁移 3，共 54/54。WebAuthn 已启用选项生成及注册鉴权通过；真实硬件注册和认证未测试。
- Cake Runtime task 实际从官方 NuGet RID runtime packs 组装 332 个文件，两个 framework 均为 10.0.16，实际启动 apphost 的 host trace 确认加载这两个新组装的框架；临时 SQLite、回环 15347 验证登录、me、退出吊销、WebAuthn 默认关闭、管理 API 与旧路由隔离成功，临时进程停止。
- 未推送、未发布、未替换正式服务；Docker 已验证指定镜像清单，当前云端无 Docker daemon、无 Windows 设备，未执行容器构建及全部 14 个平台包的重新发布。
- 最终解决方案构建 0 errors（26 个既有编译/分析警告）；没有新增或压制 NuGet 漏洞警告。未运行与此次仅后端/构建安全补丁无关的前端全套测试。
