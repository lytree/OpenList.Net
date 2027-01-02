# P3-S1a 独立管理后台只读 HTTP 验收

状态：**SQLite / 实际 Kestrel 6/6 通过**。本批仅独立 acceptance host 内部映射 capability/search/preview/history，未注册正式管理路由或生产 DI、无 confirm/readback/writer。真实供应商、S3 来源播放联动、容量并发均保持暂停。C 混合历史解读和第二轮 provider 适配未纳入 S1a，遇 provider event、pending 或其它非全人工链默认拒绝。完整 S2 计划见 [独立设计](standalone-provider-admin-confirm-bridge-p3-s2-plan.md)。

## 源码及测试修复边界

- 产品候选 e0ba1fd4b23012ec0b7dd691dbc756f487fb1783，三个独立契约/Store/route 文件不变；无原 `StandaloneWorkEndpoints.MapStandaloneWorks` 或 MediaModule 代码修改。
- 独立 runner dcbbb7419ca1eb3de0625d5a2f51a7d81fce5040；第一次 full Release 0 错/92 warnings，首fixture在原辅助类 DB precondition 拒绝：PowerShell Process env setter 的 null 实际是空字符串，未启动真实 test server。保留 stdout SHA 678C0DDF71C405ED45B440DC3E53EAB5C90299C19FD11A8ACB61E57F9F2B0F26；独立合成 key probe 证明确切 null binder 行为。QA 603245f90484cc51434b88aa9bfe79ecdd1551bb 改为精确移除 Process env 名称并验证不存在。
- 第二轮真实 Kestrel/SQLite seed 成功，mini host 的 capability 实际返回 HTTP500，原 exception 指明 DisableCors metadata 无对应 middleware。保留 stdout SHA 2C249E19A3C8578E416C5F97EB3B39BE5E9A6D0F6BD5A636C8863C373A62D3FB。仅 QA 0e825388a88cbd77f0e4f146ac0f369a1e1ec0b6 补独立 mini-host 的 AddCors/UseCors，无 allow policy，不改产品 route metadata/授权或所有验收断言；已确证其独立 SQLite/空 lock 清理并留 hash，原日志保留。

## 最终真实证据

- 精确产品 e0ba1fd + QA0e825388，SDK10.0.405、E本地唯一 NuGet source/disable audit、137 已有包库存 SHA 6A3C223FE7BD212DCB4A4B734300991F64545075DCCFE8CBBBE915C4969B514A；C独立候选 Restore exit0，单worker Release 构建0错误/92 warnings（1:46.74）。
- Release 测试 assembly SHA256 247BF0544944B5BA54AB9E153F51F7447DC7AA83A668D92D54931E67952BAF27。每个方法独立真实 SQLite/Kestrel fixture，测试进程分别检查 TUnit 精确1/1、0失败/跳过。
- 全部六个方法实际通过：默认关/未映射 confirm/readback；actual JWT admin/root/current scope 下 opaque search/compare/history，确证合成计数只各1、业务快照不变；cross-session 不烧 owner handle、strict JSON/Origin/候选错误；TTL/config host/restore generation 失效；not configured/empty/invalid/dispatch 后 scope变化；pending 和跨库恰当拒绝。
- 最终 run.log SHA256 7E43FECA8BA008872D808BF4E3FD5886F4FD4971F3932A76009B6260F48C27C4；Release build SHA256 0F48009C8FC72891B86CC931C46554E169C51F2D685FB307ED11939830923F3D。E 137 package path/metadata SHA/size/mtime 前后 snapshot 完全一致 SHA C3A83D64C2A60D578379D06898FE44F8E82DFE43261C5EE5002B6FCE05099458。
- 此轮已确证的八个 runner PID 全部退出，owned LISTENING=0；六 fixture 各独立合成 DB 和空锁逐项 SHA 在 cleanup receipt 留证后清理 12 文件，残留0。cleanup receipt SHA256 093D1F0EB704351FEC98801168EF13B22E5EBAAB847A0DB0201AB698BCE11E40。未运行 PostgreSQL、Edge、正式服务器、真实 provider 或业务权限写入。

下一步仅在根代理批准后进行 C mixed 历史的独立 admin 读取、S2 private one-shot bridge 和最终综合验收；此批不能称正式管理后台已开放。
