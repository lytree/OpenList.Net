# 主管资料关联弹窗真实验收补充（2027-01-01）

复现：abc55fd 的合成 Kestrel / SQLite、真实 Edge 发现关联弹窗主体 flex 缩小而溢出覆盖固定底栏，候选「Apply candidate」不可点。不是正式服务事故；未访问真实媒体。

独立修复基于综合 28594aa：仅 ResourceGraph 弹窗的宽度、主体独立滚动区、header/footer 收缩约束；主管资料 grid 子项、选择器和操作行可换行、缩窄不横溢；不改变 SDK、API、ACL、门禁、用户数据及写入语义。

前端 TypeScript、production build 通过。合成测试采用原 abc55fd 已构建真实 API 测试程序集与本修复的前端静态产物；Windows Kestrel 随机 loopback 1/1、真实 Edge 21/21（1440×900 / 390×844 × light/dark），8截图，0 JS异常。四组同一合成业务状态下实际选择提供方候选、Playwright actionability 验证应用按钮无遮挡、正文滚动且 footer 保持可见、无横溢。最后390px暗色实际点击应用，主管独立 revision 保留人工标题，历史API证实只有1条修订。首轮1440浅色应用已成功，但后续按旧列表标题匹配超时；修改测试于最后一组实际应用，消除前一组写入影响四组对照，重跑全部成功。此批无生产DB、5244或真实刮削数据。
