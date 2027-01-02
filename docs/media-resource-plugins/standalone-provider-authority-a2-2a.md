# A2.2a 首条独立 provider 历史链验证（隔离候选）

A2.1b 已验基线 94ce86a；本轮产品/测试对象 b24278be2986d0defbd9ffd666026ea003fa44c9，tree 1f8e57648504dcc734e6872119f867d068d0cb9b。主分支 19c9741 与原冻结 aee7f45 均保持。独立候选仍未注册、默认关闭，无真实 SDK、外网、资产、权限或正式数据库操作。

- Infrastructure 内部纯 verifier 接受调用者提供的完整限定链，不自行查询/授权。仅 S1 唯一创建、原连续手工 0–128 条、首次 provider 应用和唯一 intent/applied 两事件；任何额外/缺失/类型不符、JSON 非规范、owner/字段/revision/current/receipt 不一致均拒绝。旧手工 strict owner replay，人工清空和未选字段仍保护。Provider snapshot/receipt/event 检查精确 scope/candidate/selection、operation/request/库/作品、持久 UTC、重新计算 provider GraphReceipt fingerprint。
- 旧创建/manual fingerprint 的历史 scope 未完整保留，仅能检查原摘要和连续前缀；候选及历史 scope 摘要也不能还原历史数据，更不抵抗完全控制数据库的写入者。此验证成功不是 ACL、资产、播放或来源授权。其他事件（包括 pending）不被视为合法已应用链，待恢复/隔离策略另批。
- 真实合成首条 fixture 增加当前对象与原创建/手工/typed provider/实际四行的验证，拒绝错误 actor、遗漏/额外历史/receipt/event、篡改 current selected/unselected、owner、manual/provider snapshot、receipt fingerprint、event selection/time；全部脱离跟踪的对象变更，不写测试数据库。原旧 grant 404 和旧 manual 拒绝仍保留。
- Windows Release 78.06 秒，0 错、77 既有警告；真实隔离 SQLite/Kestrel 7/7（包含新增历史链断言），纯 pipeline 5/5、字段 3/3，共 15/15，0 跳过。测试进程已退出，未猜测 Kestrel 端口；G 剩 4.20GiB。
- 初次日志 SHA256: release A2596944D74174E90959EB4B08C8A9625418B95DD177508B83E82677BE7E3AD1；capture C4040AE232D8DD6788B3719CB6B744F1210C78417BC3EE523D22B1FD2465684F；pipeline 69D4C7C5FE101DC5B0D2A299942E0E37B39712879C1AAAE7C26FE9A4519F3DB1；fields ECD083F1AFF81FA3E0FD7313C104475856F0366A830D8D44D05EFCA1AC8973AC。所有结果保留于隔离临时 QA 目录。
- 真实 PostgreSQL A2.2a 首链尚未运行。只读 Plan / PowerShell AST 已通过的 run-standalone-provider-a2-2a-pg-qa.ps1 仅指定原成功合成 fixture 一个；需要另独占的 SQLite proof 和同 SHA 真实 PG，新独立数据库、角色、端口。不得因 A2.1b 已验 PG 冒称 A2.2a 已通过。
- A2.2b restore guard、A2.2c S2 revision/grant gate/epoch、后续 mixed manual writer/历史、B 图片权限和 S3 真来源另批设计/实施；本轮无真实注册或正式启用。

## PostgreSQL 补验（735f13729caee32b0a0944e3b680ac0161f0a972）

- 精确 tree 6b9889152a7cdbff1c6943858df1520229265765 未变，21份源/脚本 SHA、6个程序集以及 test runner SHA256 6E00981E892473C75FD03E370D5666E4D0B4593C6BDB6595A84E38465C41C49E 同一证明。test-only 增量 Release 20.10 秒、0错、18既有警告。
- SQLite 精确单例 1/1（已包含前述7个集成案例之一，不重复累计）；真实 PostgreSQL17.12 单例 1/1，0失败/0跳过，真实新库、独立有限角色、本库owner、空库、loopback/Npgsql宿主证明通过。首链与原全部篡改负例成功。
- 独立临时 PostgreSQL PID8056 / 127.0.0.1:53055 已正常关闭，无 postmaster.pid、无监听、TCP拒绝；独立复核 PID不存在/TCP拒绝。全程无正式库、外部 provider、注册、真实授权或用户资产。
- 日志 SHA256：SQLite case E49B78F1967516C605515E58721B23415A60DC4B5E65F114251AA836E395BD2F，SQLite status C164FC40CEA5731CF87C46C5ED238A6CEC1ADA218EBD49C672AFE8FA5427C77C，SQLite build 9117E6695840D8DCBE072A67E1E7D195E8DE53203978EE752018F7A213F81F85；PG case 6F99E1279A7BF3C522016857C8E59211EB8EC9A69F0AE894EA23204F26DADF79，PG status 40CB4BB0C52E2D13ECF9290758D5E93595FBE43B95AD1D814C8431C5AF1734E0，PG proof 5A8F2B65E9CDCD7693095F90DBD80DEEF0AD525AF9BB9DD566C3399536F56072，PG server 6B6591557DED9C937972A954432570FEFE115CF30238E46833E6A89F9330B316。隔离记录保留，未删除。
- A2.2b/2c、后续 mixed manual、B/S3仍未实施；本次不注册、启用或合并正式环境。
