# OpenList.Net 已实现能力统一验收（2027-01-01，进行中）

范围：用户已选择先验收现有已实现功能，另开专项。A1/A2/B 的真实独立 provider、持久 ledger、独立 BLOB（以及普通用户对象 ACL）与 S3 真片源不纳入本轮，不作测试通过声明。禁止正式5244、真实用户/媒体、外部 provider、正式权限、旧问题涉及的播放/HLS路径。所有数据必须是本轮独立合成夹具，无发布或合并主分支。

## 冻结与综合候选

- 冻结独立实现 68420d14fdd370a0594b6d4d674dd4e19c04a784 / tree fc6064b02deb064293159d62e9ad456f11540490；已推主分支 f2b14dfc9676029120a84f2693f51c04f9e2a6f3 并非其祖先；共同祖先 a6b72ac6cde5f9f634212004118312a9cbf771d6。
- 经批准在原独立工作树正常合并，两父不变的综合候选 78e9c02ee9294f02667382448de20047b1b59c50 / tree 96607090506956aea13de16a7a5a438577b3b278。唯一05文档追加冲突保全两段；18主独有文件、102独立独有文件逐项 index vs 对应父提交 blob 对比，120/120完全一致；PrimaryMetadataService 两侧 SourceCatalog 与普通 DirectoryWork authority 均保留，PrimaryMetadataApiTests 两侧 source catalogue 与独立worker保护均保留。独立普通列表、文件/播放、真实权限与默认 gate 不变；main 仍为 f2b14df，未推送。
- 原 Windows 默认 autocrlf=true 的 archive 1769/1774 个 blob 改为 CRLF；云重建 tree 不等于候选，因此没有用于任何验收。重新明确 git -c core.autocrlf=false archive；大小6202520B、SHA256 9575F62AD03E6852E70EBB213136850A5C6E24B8FFDBDC1C7E89AF0E8BBABBFA，Library libfile_fde3_f-95915cdaca908191962407a260bbd32a_3ff19058bffc8191853cb2dd5fdfac3b。Windows git ls-tree blob/mode manifest 191053B SHA256 161460B42CF6B0F56EFDE323956A6B69EAC2715C15945FA6329B4632727E0B15，Library libfile_fde3_f-1d1d67660bdc8191b6e615006e9ab9dd_3ff19058bffc8191853cb2dd5fdfac3b。云逐个 1774/1774 blob+mode一致，CRC/commit注释一致，重建 Git tree 精确96607090506956aea13de16a7a5a438577b3b278。
- QA-only 增补 a7f9349a4f3e59648bb8a90d5cab3536b234c9c5 / tree af26f5fb70e0941934a7646bcbc28bb16014a7e6，只有新 tests/OpenList.Tests/StandaloneFullEdgeRegressionTests.cs 和 frontend/scripts/verify-standalone-full-edge.mjs。验证传输SHA；MJS node --check 成功，尚未编译或真实运行。产品冻结源仍 exact 78e9c02。

## 实际完成：云真实 PostgreSQL

云独立 Debian13 x64 scratch，官方 SDK10.0.405 metadata SHA512 校验及 Debian trixie InRelease 三有效签名、SHA256 Packages.xz、PG17.12三个deb SHA256/size核对；仅 scratch提取，未系统安装。官方 NuGet 单源 restore，首次无详细异常退出，明确 scratch TMPDIR/cache 后成功0错/0警告（3:05.92）。Release 单 worker 无restore编译0错/77既有警告（68.22s），精确业务树。首次 PG 实例 initdb成功且高位loopback绑定，但 Unix domain socket 操作不允许，退出且 port connect111；未开始验收。经批准使用仅 loopback TCP、禁用 Unix socket 的新实例，SCRAM、新高位50878、7个专用空QA库，schema fixture 另独立临时 schema。真实 server version、listen_addresses=127.0.0.1、unix_socket_directories为空均确认。

| 真实 PG 定向 | 通过 | 覆盖 |
| --- | ---: | --- |
| StandaloneWorkOriginFoundationTests | 8/8 | 真实双 provider schema 的 PG 迁移、旧库adoption和失败关闭、Up/Down/Up |
| StandaloneWorkNoFileSchemaTests | 3/3 | 真迁移、目录历史/孤儿、无文件触发器RC/RR、同版备份/拒绝坏结构 |
| StandaloneWorkSchemaRehearsalTests/Postgres_provider... | 1/1 | 真实 PG 原历史3行/11依赖的 nullable shape 验证，不只是 generated SQL |
| PrimaryMetadataApiTests/Real_relational_provider... | 1/1 | 普通 work metadata revision / synthetic provider / 真实 PG |
| ResourceWorkGraphTests 三个 backup 指定项 | 3/3 | graph 备份键/证据、普通 primary metadata bytes 与 pending、reader grant不得借旧备份复活 |
| 合计 | **16/16** | 0失败、0跳过，合成数据，无真实网络provider |

成功完成后 pg_ctl stop，postmaster.pid不存在，重新验证127.0.0.1:50878 connect=111。原始DB、口令未上传。证据 ZIP43733B SHA256 97E689D2814B774CCD46214EBA31BEB5130DB43DA2CA2D147F244189DE221317 / Library libfile_fde3_f-4c0a92bf204c8191bd93c2887f79ef89_3ff19058bffc8191853cb2dd5fdfac3b。含首轮 socket 起服失败/关停、官方版本及包完整性、恢复/编译、7组真实测试日志与 DDL/恢复结果、后续关服；不含密码或数据库。当前只是实际 PG schema/guard/普通<->独立边界及备份项目完成，S1/S2 Kestrel 真实 PG业务API仍未验证。

## Windows 待执行：一次独立构建、选择性普通及已实现全范围回归

需根协调独占重型窗口，避免与其他项目同时运行造成OOM。预计完整前端2–4分钟加一次Vite构建；后端Release约1.5分钟、多个真实SQLite类按单worker约10–20分钟（取决fixture），Edge三个脚本约3–8分钟，如资源异常立即中止，不缓存旧成功当本轮结果。Vite实际输出隔离 frontend/ 目录（不是dist/），测试必须显式 OpenList__DistDir 指向本工作树的 frontend 绝对路径，绝不使用Vite dev默认5244代理。

| 验收 | 实际命令/范围 | 当前状态 |
| --- | --- | --- |
| 前端全部已实现业务回归 | 在独立frontend内 pnpm exec vitest run --maxWorkers 1；再 pnpm typecheck；pnpm build；记录实际文件/测试/跳过数 | 未运行 |
| 后端窄范围一次编译 | dotnet build tests/OpenList.Tests/OpenList.Tests.csproj -c Release --no-restore -m:1 -p:UseSharedCompilation=false -p:BuildInParallel=false -p:RunAnalyzers=false | 云exact产品已成功；Windows+QA-only未运行 |
| SQLite真实Schema和S0/S1/S2 | 单worker TUnit依次过滤 StandaloneWorkOriginFoundationTests、StandaloneWorkSchemaRehearsalTests、StandaloneWorkNoFileSchemaTests、StandaloneWorkManagementApiTests（真实Edge另计）、StandaloneManualMetadataApiTests、StandaloneMetadataApiTests、StandaloneProviderCandidateFieldsTests | 未运行 |
| 普通消费者保护 | DirectoryWorkProcessingTests、DirectoryReadCompatibilityTests、DirectoryManagementCompatibilityTests、DirectoryBackupDeleteCompatibilityTests、MediaRootCanonicalTests、MediaManagementMigrationApiTests、MediaScanProtectionTests、MediaLibraryPrivacyTests、SeriesFolderTests、MediaCleanupTests；先核查各类只用synthetic，排除先前拒绝的source/HLS | 未运行 |
| 旧普通metadata、worker、Graph及backup | PrimaryMetadataApiTests（Edge另计）、OfficialPrimaryMetadataResolverTests（官方synthetic transport）、ResourceWorkGraphTests、FullBackupTests、SchemaAdoptionTests、MediaRootDraftTests；拒绝任何真实provider/正式库。确认实际旧file association/source catalog UI已在综合树 | 未运行 |
| 真实Edge旧普通primary及S1创建 | 设置各opt-in script env为本树 frontend/scripts/verify-primary-metadata.mjs、verify-standalone-work-management.mjs；实际启动合成Kestrel并通过同源实际API/截图，测试方法必须有真实 PASS marker；不传正式token或端口 | 未运行 |
| 真实Edge S1手工历史/S2面板 | 新测试 env OPENLIST_STANDALONE_FULL_EDGE_SCRIPT 指向 verify-standalone-full-edge.mjs；临时SQLite、指定合成admin/两合成普通账号、真实本地现有创建/人工preview-confirm/history及exact ACL API；只做一次人工修改、老grant失效、明确synthetic revoke/regrant、4组深浅及桌面窄屏、另一同库无work授权账号无面板、再撤销立即清空；阻断所有页面外源、无图片/source路径、无实际账号；最终DB确认无source和未增加资源。截图/summary，不保留 token | MJS语法通过，未编译/真实Edge |
| 完整回归判定 | 明确剔除 opt-in env未配置而提前return的测试，不能计入真实Edge；WindowsPG design-only不重复计算实际PG测试 | 待验收 |

TUnit执行格式 dotnet tests/OpenList.Tests/bin/Release/net10.0/OpenList.Tests.dll --treenode-filter '/*/*/<Class>/<Test或*>' --maximum-parallel-tests 1，实际已启用的浏览器脚本与无浏览器回归分开计数。此前各阶段窄验证不是当前综合候选Windows全套。产品缺陷才修复、单独证据，由最终用户另行决定合并/发布。

## 尚缺：S1/S2 实际业务API的 PostgreSQL fixture 最小方案（未实现）

现有 TestWebAppFactory 在 ConfigureWebHost 设置随机临时 SQLite DBFile 和FTP/SFTP关闭，Program 先读取环境 appConfig，再选 database Type/Host/Port/User/Password/Name，因此 generic OPENLIST_TEST_EMPTY_POSTGRES 或 foundation专用连接变量无法将真实 Kestrel 业务 API 切换到PG；仅当前 schema/guard/ordinary/backup通过不代表S1/S2 API PG。
建议下一轮新增仅测试项目的 opt-in 独立 PostgreSQL fixture，不改变正式 Program/服务/权限/默认gate：专用 OPENLIST_STANDALONE_API_QA_POSTGRES 只接受 exact localhost127.0.0.1、49152–65535、唯一新DB/role前缀standalone_qa_、无 arbitrary SearchPath、数据库创建者明确、先验空public/schema和 pg server_addr/port/database；每个真实Kestrel测试实例由外置launcher单独新空DB，不共用正式配置。单worker独立运行进程、snapshot环境变量并 finally 恢复，测试host的 DBFile仍是随机临时文件以隔离日志/存储，PG Type/Host/Port/Name/User/Password 仅设置在这一测试进程并从不记录密码、初始化后由 DI provider name/数据库实况再次断言真正PG。整个 host 退出后 launcher关服、角色/库仅在该临时cluster内部，无真实媒体、网络、用户、授权。
最小合成业务链沿用现有 S1/S2真实API：新建两个同名独立NULL作品与旧普通目录隔离，明确manual preview/confirm/history及版本/重复请求，当前合成reader无库grant/仅库grant/明确work grant、错账号/跨库和旧item/root/profile grant失效，无file/unit/source；加PG现有backup guard对当前回执/历史与旧grant恢复不复活的确证。另行批准fixture设计与实际运行后才可标记真实 S1/S2业务API PG完成，目前不注册或改变任何产品业务权限。

## Windows 完整前端实测补记

综合冻结产品78e9c02、含QA和文档HEAD 3f66d2577dc3946dc495d890225143a78edba33c（无产品改动）：本地已有依赖，offline模式，单worker Vitest 119/119文件、776/776测试、0失败、183.76秒；tsc --noEmit exit0；Vite 生产build exit0，只有原chunk体积/dashjs ESM-CJS提示（build reporter 1.82s）。生成路径核对仅本隔离frontend，不涉及tracked源或链接；无正式5244/Vite代理启动、无未知依赖安装，无源改动。原始证据8733B SHA256 B6976259E93B3BD756E12080E1BF72B85D6975B882A2321EBE7958CCBFA60597 / Library libfile_fde3_f-5383551898108191ba94b0dfd1eadd9e_3ff19058bffc8191853cb2dd5fdfac3b。Windows后端合同组/真实Edge仍须独立窗口，不将此前云PG结果当成本轮UI验收。


## Windows 后端及真实 Edge 联合验收（本轮实际完成）

- 冻结综合产品 78e9c02；Windows Release 首次成功（0 错误、77 个既有警告，75.38s）。管理路由库存首次 3/4：新增 standalone 管理前缀未映射成应不存在的旧别名；实际路由总数、管理前缀不变。QA-only 0c84749667ed726edd055cf0312d31ab676573c2 明确列举两个用户 GET、非匿名/非管理员专属授权及旧管理别名不存在；增量 Release 0 错误，原四项 4/4 重跑。保留首败日志 SHA256 A021A917542B238F65C12DBB6B5D66DDBB512D6E91230F10097C2189805FD64B 和 HTML SHA256 DC27FFDB012A8D9FC6389A0185974D23CE4FEEF2BDFB76AD0898EB422C1C6195。
- SchemaAdoption 首次 6/8：PowerShell/.NET 将清空变量写成空字符串使两项误进未初始化 Npgsql，日志 SHA256 927F8DE53FC56AB19EDCDA1ACBEF3BDE3E1F84BBF4E5D0A327CDFFA042805143；改由 Env: Remove-Item 并逐项验证真正 null、再指定 SQLite 合成独立数据。原八项真实重跑 7/8，旧历史分支进入产品路径后，SQLite table rebuild 缺 CandidateJson（日志 SHA256 2CD89C0672EA9A7FD4B014BC2D34CE3CDEDF2CADC1EDA21AB6ECE4F3A60F95；HTML BE8116F9FABD30AC29B6A633B107FCD3AB1D3FBDDF4B1EEDACF571F214F713B2）。
- 产品最小修复+加强合成旧行测试 287381049ac458b443c5b9f1c12a05d1d7e641eb / tree ab5c6b360cf3a53ea6814d18d8ac686ffc0c0c90：明确将旧有 AddMediaScrapeCandidate 两 provider 迁移中的可空列纳入既有缺列白名单，在 StandaloneWorkPathShape 重建前实际补齐；不改变历史标记、安全约束、授权、默认开关及备份判据。合成历史行真正保留原 ID、库、路径、标题、Directory origin、CandidateJson null，备份恢复后仍保持两条原样记录。增量 Release 0 错误/23 既有警告，21.58s。原 SchemaAdoption 8/8（12.389s），之后按影响面和剩余组顺序真实运行合计66/66：Origin8、schema rehearsal3（其中1 PG设计检查）、no-file3、canonical1、full backup18、graph8、root drafts5、tasks12。综合历次已成功重跑后的 Windows 后端唯一用例187/187（186 真实运行的合成/SQLite合同及1仅设计检查）；没有把复跑重复计数或把 PG 设计检查当真实数据库。先前的真实 PostgreSQL 16/16 对应 78e9c02，最新补列修复后的 PostgreSQL 旧历史分支、S1/S2真实API仍须独占隔离库复验。
- 原普通 primary / S1 creation 两实际 Edge QA 脚本增加同源白名单、阻断 off-origin、阻止 service worker、Node 同源请求拒绝重定向；保留原业务断言，新增 off-origin=0 判据，QA-only 7a891b8ff6923e061218b0b88f223aed316f09f3 / tree 8d6df2e25aca325afb25b19bdcc86e4bf7d480b6。业务前端未变，继续使用 Windows 119/119文件、776/776测试、TS/Vite 已通过的真实构建静态目录；最新后端程序集真实 Kestrel 绑定独立随机 loopback，合成临时 SQLite/测试账号及独立浏览器 context，显式 opt-in 3/3 实际通过。
- 普通 primary 67项浏览器检查、14张截图、20.861s；独立新建 S1 37项/4张/14.821s；手工编辑/历史与双层ACL的 S2纯元数据面板 41项/10张/20.564s；合计145项检查、28张真实合成界面截图。普通 primary 与 creation 的新增无外联判据实际通过；full summary excludedOffOriginRequests=0。四布局为1440×900、390×844各浅深。实际普通主元数据策略优先级、兼容投影、合成普通图片元数据历史；独立无文件 S1创建仅一次真实确认；人工修正及历史、旧授权因版本变更立即失效、明确合成重新授权、同库另一账户缺少工作级授权、再次撤销后面板消失，服务端复核无文件/播放单元/源关联/资产或额外授权。未触及正式5244、真实账号/媒体数据、真实provider或此前排除路径。
- 三个进程runner/Node/Edge均正常退出，测试已实际完成 C# 异步 factory 释放、MJS finally browser.close()。独立 OS CIM 观察接口不可用，没有额外端口级核查数据，不猜测实际随机端口，也不称已外部扫描验证。Windows 重型窗口结束。
- 本轮原始 Windows backend+Edge 验收 ZIP 1962737B，SHA256 BC87811237F63F2835A2FEF1F02DFAD17748FAFABE2F41FE79189D3FD39DE0EE，Library libfile_fde3_f-1a59056b97488191a8e1b56087da843e_3ff19058bffc8191853cb2dd5fdfac3b。91条文件/目录项，28 PNG、3 JSON、5 HTML，0数据库；含每项原始日志、完整首次失败/复验及证据 SHA256 manifest。未上传临时数据库、profile 或真实数据。本轮未合并 main、推送、发布、替换正式服务。


## 最新综合候选 PostgreSQL 真实业务与双 provider 回执兼容（独立验收）

- QA-only PoC 接线 0a27c44b382f9b2225f1153cf06fcaaa95d6be82：原 S1 默认/真实创建、人工默认/真实编辑、S2 默认/真实纯元数据读取共6个原非Edge合约，新增严格独立 PG preflight / post-host 检查。默认无 opt-in 固定 SQLite 且拒绝其他 provider 配置；真实 opt-in 必须同一 127.0.0.1 高位、standalone_qa_<32hex> 独立同名数据库和有限role、所有连接配置完全一致。数据库必须是独立新空库，无额外 schema / public 对象、role 非superuser、非CREATEDB、非CREATEROLE、非replication、非bypassrls、无membership；实际 Kestrel host 启动后重新核验真实Npgsql、同数据库/role/端口、历史物理存在且无pending迁移。测试代码不创建或删除数据库、不新增产品权限、不改原业务断言。
- QA launcher 默认 Plan 不启动任何进程；实际 PG 阶段必须持有原六 SQLite 全通过、新 runner SHA 与精确源文件哈希的证据；每个方法独立新空合成数据库/role，参数化 origin/legacy 每个子例使用原有绝不复用的 schema 夹具。Windows使用已验证官方只读便携 PG17.12 archive SHA256 A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08，每轮新 PGDATA、随机高位127、SCRAM及仅专用role。不复用其他项目的数据库、账户或权限，不查询受限 setting；启动配置及独立真实日志证明无 Unix socket；父进程 Hidden 重定向、仅等待自身进程；停止仅允许已验证的 own PID/Data/port，最后实际 PID/pidfile/message/精确端口拒绝。禁止正式数据/网络/真实账户或此前排除路径。
- 首次 SQLite六项真实6/6，PG起服成功（own PID13096、127.0.0.1:58859）但启动器读/删除重定向原文件阶段提前进入 finally，实际立即关停。首次原异常被1.5s连接关闭探针超时覆盖，无法确定具体异常；保留原始 pg_ctl 和 PG 日志，后验实际 native10061 ConnectionRefused / 无PID/无pidfile/无listener、server log明确正常fast shutdown。PG实际0/24、没有任何创建角色/业务验证。最小QA修正：pg-start父进程退出后延迟读/删raw至停机，自有活跃server日志用共享只读打开，主catch脱敏保留原始异常，12秒关闭验证。首次证据ZIP9355B SHA256 3BE1265AE144735A555B868D3532C31E5B682FA193787CECAA39337044DCB003 / Library libfile_fde3_f-6d505fa85d1c8191ab33ccb12738180f_3ff19058bffc8191853cb2dd5fdfac3b。
- QA修正后独立新SQLite6/6再次证实 exact runner/source，第二次 PG正常启动 own PID14860、127.0.0.1:61918，每个S1 case独占新空库且实际proof。真实S1默认1/1；创建的首次confirm成功，重复同RequestId/PreviewId在原测试第88行失败，应用状态409 standalone_receipt_review_required，不是权限拒绝或DB SQLSTATE（原失败无SQLSTATE/PostgresException）。后续22未执行。立即按安全策略关闭own PG、无PID/pidfile/精确listener0/连接拒绝。第二次证据ZIP65871B SHA256 CF362B76386C64E2D142F1A12B5D7BED6327DD96260CCAD78A6E0CF7DAFAA4F4 / Library libfile_fde3_f-689bded26ea88191bc7c55a1db8bbb31_3ff19058bffc8191853cb2dd5fdfac3b，原失败日志 SHA256 BC81B3BBA76294195B91DC0FC97B84BC219C8C6D03139F2F7FD209E783629CDB；HTML 3E6B74C93271A692BA3DF4DA58BF232542DD1778F844A02F124A9003CAB16C35。
- 实际根因由确定性双provider合成回归证明：TimeProvider把100ns最后一位固定7 tick；SQLite持久保留7，PG timestamp with time zone 持久精度为0最后一位，对原未重读的receipt导致严格record comparison失败。产品修复96fd956db95885fdcacd6e9931fffaa5254963a3/tree ad9b44bbc0e51425a472c3630018faa9f8b2b61f：原Serializable同一事务、首次insert及历史检查后，只按身份/所属库/Standalone/NULL/Revision1读刚持久的真实行（AsNoTracking），Result取持久值。现存replay的actor/binding/当前库/VisibleAdminWorks/精确Result及认证全不变，不容忍误差、不修改旧回执、不扩大权限。增强原test实际首响应、独立DB读取、不可变JSON receipt三者完全相等；原回放、历史孤儿保护、所有原判据保留，并确认后续人工合成title发生改变后旧receipt仍409 review_required。
- 最新完整Release产品及测试程序集实际0错/77既有警告84.71s，日志SHA256 ACCAEEDA0B20AACA10056C957C647CBA10A3FB3B48E2BB4E56A86E1CC62B3663；产品文件SHA256 B313E2B8C09BA7C74FBBA218E4DB52B7D76DACA4E98D11CA8FE154A5C139E5E6，强化test SHA256 2135341CC8C71245A8A9DA207D67AE8DE6CA63BB8ACBCA78F24C183BE80412E6，实际runner SHA256 71F36469568575C9291B57EBA81AC9F57D3082AABA012A8C8F3842A4B76315C5，实际OpenList.Media.dll SHA256 040D8DD7844A8D65CDFC8962F9499D3B839DE7D14AC5ADD4C82348947C22B525。独立源码先构建实测，随后按同字节提交。
- 最新业务最终真实SQLite六项均通过（含固定7 tick及精确首响应/持久化/receipt回放与后续不复活）。随后使用完全新实例（own PID30664、127.0.0.1:53311、SCRAM、仅一个IPv4 listener）逐方法18个独占role/库证明全通过；实际 PostgreSQL 24/24、0失败0跳过：S1两项、人工两项、S2两项（6）/旧SchemaAdoption真实False/True（2）/Origin8/NoFile图与文件guard3/实际PG形状rehearsal1/普通primary真实PG1/Graph、primary、reader备份各1（原16）。创建真实PG确定性7 tick输入、存储0 tick、首响应/DB/JSON一致、相同request成功及之后修改title拒绝原receipt等确证；两次原失败不是跳过或放宽测试。最新业务Provider无静默SQLite堆叠、无扩权。PG真实两旧历史迁移分支也已复验前项CandidateJson修复。自己的PID30664已退出、pidfile不存在、精确listener0、own端口ConnectionRefused；日志显示正常停服。无正式服务变更。
- 最新真实PG24 + SQLite6 + 完整产品Release证据ZIP46767B SHA256 4FB14C3718E212B656D78F6858BBE3DED8E422FE79D8F55E64176E87ABAA9D69 / Library libfile_fde3_f-019c473b36c081918bcf088367eeedd3_3ff19058bffc8191853cb2dd5fdfac3b。123项，包括24个实际测试计数（18方法）、18个独立数据库证明、schema实际DDL/digest、关停、精确源/程序集哈希、0 DB文件；不含密码或真实数据。当前既有Windows187唯一后端、776前端及145真实Edge检查是先前候选证据；最新两处最小产品修复受影响的SQLite/schema/backup和三真实Edge将做最后窄复验，不冒称全部旧候选结果已对应最新源码。A1/A2/B/S3仍另专项，未经指示未合并/推送/发布/正式替换。


## 本轮已实现功能统一验收结论（已完成、独立候选封存）

最终实际二进制与最新产品源核对：测试时 HEAD 646e59aca033f437593089a9e318d0009581a394 / tree 6dd5e7e11d8137a7df9d5a41aa6365f353bf2cd0，工作树 clean。相较冻结综合业务78e9c02，产品源码仅两处：LegacySchemaAdopter（历史CandidateJson前置补列，2873810）及StandaloneWorkEndpoints（精确持久回执，96fd956）；其余为QA/实施记录。实际 runner、Media/Infrastructure/Server DLL SHA 完全等同最新PG24/S1六SQLite一轮的已重编Release产品，未无意义重复编译。前端 src/package/lock 对冻结业务 tree 无变更，实际静态 index.html SHA256 ABD82790D6464F089C015DE004A2A5205D647CEE17FC83F583C3519D206511FE，与既有真实构建同目录。

| 验收层 | 最终结果 | 准确范围与计数边界 |
| --- | ---: | --- |
| Windows冻结综合候选完整Web | 776/776；119/119文件 | 原实际全量Vitest、TS及生产Vite build通过；两处后端兼容调整未修改产品前端，无额外前端改动；当前真实Edge仍用该静态构建 |
| Windows冻结综合后端选定全范围 | 187/187唯一 | 186项真实合成/SQLite合同、1项PG设计检查；修正后的路由库存初败及旧库初败均保留，已成功复跑；不是全仓所有测试；当前最终受影响子集见下 |
| 最新准确产品受影响SQLite | **49/49**，0失败0跳过 | 新真实43项（SchemaAdoption8、Origin8、NoFile3、SQLite真实rehearsal2、普通目录备份1、FullBackup18、Graph/primary/reader三备份3）及最新真实六API6，覆盖两处最小后端修复；重跑与187基准重合，不能相加成236 |
| 最新准确产品真实PostgreSQL17.12 | **24/24**，0失败0跳过 | 当前六真实HTTP/Kestrel API6、两真实历史迁移、原16实际PG（含RC/RR无文件约束/实际schema/ordinary primary/graph及reader备份）；18专用新DB/非CREATEDB非超管有限role证明；真实24，不含先前设计检查，亦不重复相加原PG16 |
| 最终准确产品真实Edge | **3/3，145/145检查** | 原 ordinary primary策略/优先级/合成元数据历史67、S1创建37、人工历史+S2独立纯元数据面板41，28张新真实截图；各1440×900和390×844浅/深场景，primary与creation无off-origin判据通过、full excludedOffOriginRequests=0。只使用隔离真实SQLite Kestrel、实际已有静态build和明确生成的合成数据 |
| 已批准但本轮不做 | A1/A2/B/S3 | 独立真实provider authority/候选来源链，持久provider receipt/ledger，中立独立BLOB资产及S3真实源关系为另行专项设计，不作为本轮已实现或验收；既有离线字段候选基础不等于这些生产能力 |

最后43项SQLite与3真实Edge原始日志及新截图ZIP1847582B SHA256 1C30264CD65FD57D417A09EF979862C2A64E23A4A0A806D5777D3C44C01DE01F / Library libfile_fde3_f-583ed17d81708191bb11632c8fa5d8cf_3ff19058bffc8191853cb2dd5fdfac3b；50项、28PNG、0数据库。最新PG24+SQLite6+完整Release证据另档，之前管理路由库存、历史CandidateJson及PG回执失败均另留原始证据与修复复验。全部真实测试进程已退出；最新实际PG own PID/端口/实例关停三证齐全，浏览器finally关闭及fixture释放正常，独立浏览器监听端口数字未额外从系统取得。

**已批准的既有优先功能合成验收通过**；正式管理/用户gate、实际真实provider/真实源/资产/用户与媒体数据、正式数据库/部署、此前排除播放/HLS路径均未实际启用或接触。不声称全仓完整回归或生产环境验收、安装包/发布/Docker已验证。当前验证分支固定，保留构建/证据及全部范围，不合并main、推送、发布或替换现有服务。后续新专项仅在另候选、单独设计与授权范围内实施，不能复用验证结果冒称新增功能已验收。
