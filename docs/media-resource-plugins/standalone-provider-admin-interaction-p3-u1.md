# P3-U1 独立作品管理后台文本交互（隔离候选）

基线：`ccc83d6c02f14f60db883c191c362745f49edb8e`。此批为独立 Vue 3 TSX 前端合同和可操作合成界面，不注册后台路由、不接入正式供应商或正式管理页。真实供应商、来源与播放联动、容量并发均按用户 2027-01-02 指示暂缓。海报读权限由独立 B2 实施，不在本批授予。

## 界面与合成网关

- `StandaloneProviderEditor` 默认没有网关、没有 capability，不渲染。只有调用者显式授予隔离 gate、传入 `IsolatedProviderTextGateway.mode === "isolatedSynthetic"`、当前有效 token/作品/策略 scope 且收到匹配的 capability 才显示。组件中**没有 HTTP 客户端或供应商连接**；网关为显式注入的测试 seam，不能据此启用生产功能。
- 已配置状态是合成 fixture 明确的 capability 结果，不能由 DB 配置代次推导。支持按正确类型选择 TMDB/编号来源，点击后才搜索，显示至多 50 个仅文本候选，空列表独立状态。
- 比较结果绑定 scope（库、作品、作品 revision、policy revision）、来源、搜索句柄及当前已返回的 opaque candidateId。禁止原始 provider ID/URL、令牌、路径、图片、远程 payload。标题和其他受到保护的字段不允许改写；只能选中服务器明确提供的非空补充值且当前为空的行，每次确认明确选择至少一项。
- 搜索与比较最长五分钟，服务端 UTC deadline 与本地单调时钟同时约束，比较不得延长搜索 deadline。切换账号、作品、版本、gate、取消、卸载或 pagehide 时清空临时界面、取消在途、丢弃迟到响应。历史只读分页，不显示底层授权证明。
- 用户明确选择并点击确认才创建一次 requestId，确认前本地烧掉预览，发送一次。未知结果（异常、超时、无法核验的成功信封、冲突）只保留当前内存中的 exact command + preview 供单独 readback；未找到/待处理回执不能证明未提交，不提供重发按钮，不自动重新准备。已验证结果要求原 scope/source/operation/request/选字段、完整目标值、相邻版本、fileCount=0/sourceGrant=false。账号/权限失效时隐藏界面，不保留跨账号信息。
- 布局使用当前 UI 组件库、自定义局部紧凑样式和独立 zh/en JSON（现有 i18n glob 自动发现），不改 StandaloneWorkPanel、旧手工编辑器、海报读界面、共享样式或共享语言配置。真实 390/1440 亮暗主题验收后续独立进行。

## 后端接口合同（待后续阶段）

接口基于现有设计 §2.2，仍未注册，不在本文件提前开放：

| 合同动作 | 拟议后台入口 | 信封 |
| --- | --- | --- |
| capability | GET 独立 provider capability | exact scope、显式合成 mode、enabled、来源与配置状态 |
| search | POST /search | exact scope 与 source；服务端从当前作品导出查询；opaque search/candidate UUID、UTC expiry、四文本字段 |
| preview | POST /preview | searchId/candidateId 与 scope，返回 operationId、current/proposed、available/protected fields |
| confirm | POST /confirm | scope/source/operationId/requestId/selectedFields；不得由客户端 DTO 构造授权或 DB apply |
| readback | GET /readback | 对原 operationId/requestId/selection 做只读 exact durable 状态；pending/notFound/unknown 仍为未知 |
| history | GET /history | exact scope、afterRevision；有界按版本排序、source/changedFields/time |

拟议前缀为 `/api/media/manage/standalone-works/libraries/{libraryId}/works/{itemId}/metadata/provider`。网关方法仅为类型化 fixture 合同；真正 same-origin/auth/CORS/no-store、有限 body、错误状态和实际 DI/数据库绑定均留待 P3-S1/S2 阶段。

S1 仅可在实际 gate/admin/current-scope 重捕、短 lease 和严格 typed synthetic source 下建立隔离 capability/history/search/preview（独立私有 server 句柄）。S2 不能把 P2c2 的纯 compare/confirm 当作 durable apply，也不能调用真实供应商；必须封装已验收的 A2 first 或 C continuation 的持久 intent、一次 fresh detail、原子 terminal/history/receipt 和独立同库 readback。已知/未知 commit 保持独立语义，无自动重派；C 目前在独立分支，未集成前不得声称真实确认接口可用。普通用户元数据及海报 ACL 均不从该管理界面继承。

## 定向验收计划

- API 合同单测 6 项：隔离 capability 与 scope/type；候选边界、重复、越界、地址/额外属性；当前/保护字段与 TTL；UTC+monotonic；精确确认及 readback；有界历史与禁止文件/播放授权。
- Vue 组件单测 12 项：默认无网关/请求；延迟 capability 的旧代次与同步卸载拒绝；拒绝非隔离或权限关闭；明确搜索/唯一确认/保护字段；未配置/空结果；无效跨 scope 数据；取消/过期；账号切换丢弃迟到结果；未知不重发且只读回执；畸形成功与 scope 切换迟到确认；确认超时和 404 回执仍未知；历史分页及权限撤销。
- 实际 Vitest、全前端 TypeScript 已完成，Edge 四布局仍待后续综合验收；未读取正式数据库、供应商配置或凭据。

- 初次实际 Vitest：API 6/6、组件 10/11（共16/17）；真实失败是 Vue 同步多prop更新期间出现临时 enabled+旧gateway 组合，未运行 TypeScript。保留原失败日志（stdout F6F3A46CF387A49EA0F4031DA3D52B3D43D341F4A269436502821E3B38C61A78，stderr DF2BD21C1DD7AB883EB2F88B62079889D2128F70FC1A607610B6FEAC95552297）。仅修复同步clear/abort后按最终generation微任务加载capability，并新增卸载/连续代次定向测试；最终18项已复验通过。

- 最终精确候选 a2efa1604476410bc932b96f2610bf3a566d7611，runner 7458390891be9ed7a0d2525e2efafef89911eb65：Vitest 18/18（API 6，Vue 12，4.87 秒），全前端 tsc --noEmit 退出 0，stdout/stderr 均空。Vitest stdout SHA256 31054EF4E7F326DBA3C104DC5EB86C9EEF973F574587BC88A1647DD991A6335E，运行记录 26FF0FA2A61B0228BFED865969B9C969D8CD4D899C5323371641DBF83092AC17。原 G cache path/mtime/size 前后 SHA358780B6549C3A11AC6DC1129B860A2B582335F076803F444AE8926A41F9958A 相同；47 个原依赖 manifest/target/mtime 前后 SHA6063121354E14DED615B43E2FDEACA00784438788E3AC59E6F7919D4D46218CB 相同。隔离 PID15532/33472 均已退出。首次 Node 多PATH项预检失败与16/17真实失败均保留。仅 C 独立逐包 junction 和本地缓存，无真实供应商、无实际后台入口或 Edge 验收。
