# S2 隔离无文件作品元数据可见性（2027-01-01）

- 精确已测试源码 `5c2301cf67daecb1dd90a972c6c415d6c29fd951` / tree `3862a9f1d6020ce55853acbb7eb654def957f703`，父提交 S1 封存 `32d5a61`。本片只实现独立 API 的结构化元数据读与精确权限管理配置；生产默认关，不代表普通 UI 已开放。
- 新 `StandaloneMetadataRuntime(false)` 独立 DI 门，必须同时启用 StandaloneWorkRuntime、ResourceGraphRuntime、MediaGraphConsumerRuntime，且为实际本地环回、当前 JWT 会话；管理操作严格要求 S1/Graph 同一指定管理员。不是公开配置开关，不操作真实账号或正式库。
- 新管理 API：`GET /api/media/manage/standalone-metadata/capability`；指定库和作品的 `GET .../libraries/{libraryId}/works/{itemId}/readers`、`POST .../grant`。管理候选只来自当前已有明确 library grant 的有效登录账号；不创建 library grant，不允许匿名/no-owner/跨库、源/单元/文件 grant；当前作用域摘要、库 ACL revision、work grant expected revision 必须精确一致。原请求不明仅原请求重放，绑定原管理员会话与不可变收据；旧 grant revocation 保留，不删除行。
- 新读 API：`GET /api/media/standalone-metadata/libraries/{libraryId}/works`（有界游标）、`GET .../works/{itemId}`。普通原 graph/DirectoryWork 消费者、CanSeeItem、普通列表、图像/播放、历史、用户聚合及 Jellyfin 原样隔离。返回明确的小型元数据 DTO：ItemId、库 ID、版本、标题、类型、原名、年份、说明，fileCount=0、hasSource=false；详情 files=[]。不返回物理/虚拟路径、文件 ID、图片地址、源授权或观看状态；不是从空/NULL 目录映射库根。只验证当前库配置根，不读取作品文件或访问外部 provider。
- 启用时，必须保留真实 S1 创建收据与新作品 ID/创建时间/主库关系；standalone/null/no-file，归属与会员修订当前，库为该管理员创建的私有普通非保护库（包括所有已发布、历史、草案范围拒绝），库身份/根版本合法，当前读者和库 grant/work grant 两层均有明确证据。独立收据绑定读者身份摘要、库/作品真实身份、库 root version/path 摘要、ownership/membership 版本、库 grant revision/actor/time 与 exact work revision；未匹配独立收据的历史 allowed 行不能取得新 DTO。读取前后重新比对当前会话及作用域，失效不泄露 metadata。保留既有备份 ACL 恢复守卫（恢复时禁用有效 grant、不可恢复旧 revision）；本片不改备份/播放消费者。
- Windows SDK 10.0.405 真实 Release 单并发构建 0 错误、77 个既有文件警告，新增 S2 代码和测试文件无告警。实际 TUnit 类 `StandaloneMetadataApiTests` 精确过滤执行 2/2（0 失败、0 跳过、27s660ms）。一项默认门关闭；另一项使用临时 SQLite、独立 Kestrel 随机回环端口、真实合成账号和 S1 创建 API，验证匿名/其他账号/跨库/无库授权阻断、仅 library grant 不足、明确 work grant 后只读 DTO、同请求幂等、无文件/Unit/Resource 源、旧普通详情仍 404、库撤销再授权不复活、重新人工复核后有效、根版本变化失效。旧权限路径未改，未运行正式账号或触及正式库。
- Windows 构建/定向原始日志证据 ZIP 7324 bytes，SHA256 `6B054958485A661E75538C6F7170B82A07687EE4DB1235C25DAF524532EE210E`，Library `libfile_fde3_f-57bac21cb7648191afabcf48aa100e64_3ff19058bffc8191853cb2dd5fdfac3b`。完整原始 TUnit HTML 在独立本机保留，其摘要亦在清单；ZIP 不含原始 HTML、真实凭据或生产数据。
- 新路由库存测试已同步三个管理入口和两只读入口，管理路由数 223（Jellyfin +2）；编译通过，未执行路由全库存、完整回归、S2 真实 PG、真实 Edge/UI。按用户 17:52 要求先实现优先功能，待全部完成后统一验收。不宣称 S2 已正式开放或新 UI、图片、PG 已完整通过。

## 剩余优先范围（以冻结原文为准）

- 原 S1 身份计划明确指定普通且非 offline 私有库，并单列无文件作品人工元数据策略/字段所有者、SDK 搜索/候选预览/应用/历史/独立图片授权；目前 S1 实际只完成创建及独立列表，普通 EligibleItems 仍为目录型。此项未完成；S1/S2 对 library profile offline 的明确检查专项仍待补核，不用根路径替代离线判定。
- S2 本片为 metadata-only API，未增加独立实际前端消费、图片 BLOB 读取或个人作品状态。图片须独立对象授权而非旧文件路由；待设计的作品收藏/待看不改个人聚合/旧历史。继续保留普通/公开及兼容客户端入口关闭。
- S3 原文标注“另行设计，本期不实现”：首次真实片源必须另行证明忠实 ResourceId、当前根/claim/storage/原生身份与明确权限，保留 ItemId、不可伪造目录、FileId 或借旧 path fallback。将来版本若改变作品来源类型，还必须明确旧元数据授权失效并重新审查；本片不实现 S3，不扩大源或播放权限。
