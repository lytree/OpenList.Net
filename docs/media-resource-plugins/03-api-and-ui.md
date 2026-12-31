# 03 · 管理界面、API 与同步流程

> **规划稿 · 2027-01-01**　[返回总体设计](./README.md) · [文档索引](../README.md)

本页描述拟议交互和接口。标为“扩展”的路由已有实现，新增字段与行为仍需开发。新增接口采用项目现有 Minimal API、`Resp<T>` 和 camelCase DTO 约定，保留旧客户端已依赖的字段映射。

## 界面与权限

| 入口 | 用户操作 | 提交后或异常时 |
| --- | --- | --- |
| `/files` 资源库 | 勾选文件，查看关联作品，选择添加到已有作品或新建作品 | 返回原目录与选中位置，同一路径可查看获准的多个收录库。 |
| `/@manage/media-import` 入库工作台 | 切换手动选择、扫描待确认、失效重联。逐行核对作品、季集、版本与目标库 | 已处理候选不重复出现。目标变化时保留选择并重新预览。 |
| `/@manage/media-items` 作品管理 | 无文件建作品、搜索刮削来源、添加播放源、加入其他库、转交主管库 | 显示新旧主管库及规则差异，列出影响的任务和同步目标。 |
| `/@manage/media` 库设置 | 选择扫描范围、刮削模式、插件顺序、语言和更新规则 | 更改前展示将影响的主管作品数量，收录的其他库作品不参与自动更新。 |
| `/media/item/{id}` 作品详情 | 按版本或季集选播放源、切换清晰度、继续观看 | 无可用来源时保留海报和详情，禁用播放。受限来源不显示。 |
| `/@manage/plugins` 新增插件管理 | 上传预检、查看来源与版本、配置、安装、启停、升级、回退 | 标记待重启、可用、不兼容和缺依赖，展示受影响的挂载和任务。 |

管理入口仅管理员可见。同步问题纳入现有任务管理，提供按作品、目标和结果筛选。冲突详情显示上次写入时间、当前版本与冲突原因，提供保留现有文件、重新核验或确认覆盖。显式覆盖必须再校验用户刚查看的文件版本。

前端沿用 Vue TSX、现有 UI 组件、真实路径、中文与英文语言包。窄屏将多列预览改成可展开的逐行确认，不能隐藏目标库和版本。现有路由见 [`frontend/src/router.ts:78–120`](../../frontend/src/router.ts#L78-L120)、[`L319–358`](../../frontend/src/router.ts#L319-L358)。资源页逻辑见 [`frontend/src/pages/home/index.tsx:124–163`](../../frontend/src/pages/home/index.tsx#L124-L163)。

> **2A-2a 隔离实现状态：** 新增只管理影子关系的 GET /api/media/manage/works/{id}/resource-graph 与同组 /association/preview、/association/confirm；原有正式入库路由暂未扩展。作品管理页由图标打开当前真实关系窗口。默认生产可查看，影子写门关闭；只有独立测试注入启用后才允许当前注入实例中的 loopback 管理员进行本地 NTFS 人工确认。不授予新播放权限，不创建/修改实际资源，不自动迁移既有观看记录。详见 [实施记录](./05-implementation-status.md)。

## API 边界

### 入库与关联

下表以 `/api/media/manage` 为前缀，沿用管理员权限。对会改变数据的操作使用 requestId，编辑已有对象时带 expectedRevision。服务端校验身份、挂载、范围与并发修订，客户端不能通过传入路径绕过检查。

| 操作 | 路由与状态 | 重点参数和返回值 |
| --- | --- | --- |
| 批量查关联 | 扩展 `POST /association/files/links` | 保留 paths 查询，返回 resourceId、itemId、fileId 与库收录范围。前端从单命中改为按路径分组。 |
| 待入库列表 | 新增 `GET /association/candidates` | libraryId、状态、游标。只列该范围内有权处理的候选。 |
| 预览 | 扩展 `POST /association/libraries/{id}/selection/preview` | 兼容 paths，新增资源选择、目标作品或新建草案、版本或单集。返回 previewId、expiresAt、逐行结果和风险提示。 |
| 确认 | 扩展 `POST /association/libraries/{id}/selection/confirm` | previewId、requestId、确认行，兼容原 paths。返回作品、片源、跳过原因及任务号。 |
| 重新关联 | 沿用 `GET /association/files/{fileId}/relink/candidates` | 只返回允许访问的候选，复用预览和确认后才更新。 |
| 无文件创建 | 新增 `POST /works` | 创建媒体库、标题、类型、可选年份。返回 itemId 和主管库。 |
| 收录与移出 | 新增 `POST /works/{id}/memberships/preview` 和 `/confirm` | 指定加入或移出、目标库、对该库公开的片源。显示变更后的权限和受影响对象。 |
| 转交主管库 | 新增 `POST /works/{id}/owner/transfer` | 原主管库、目标库、expectedRevision、requestId。返回新归属版本与暂停的任务。 |

**预览与确认示例。** 用户给已有作品 7 的剧场版 13 添加云盘资源 42。预览返回选中行、资源修订和当前主管库。确认只接受本次预览中允许的行，后端重新验证实际对象。若预览后云盘改绑账号，即使路径完全相同，也返回范围冲突并要求刷新。

重放相同 requestId 和相同操作内容时返回第一次结果，不重复建作品或入队。相同请求号提交不同内容、预览过期或归属变更时返回冲突。预览不持久化正式关联。批量提交先展示无法处理的行，已确认的有效集合如在提交前变化，不悄悄改为部分成功。

现有路由与回执见 [`src/OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs:11–29`](../../src/OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs#L11-L29)、[`src/OpenList.Media/Endpoints/MediaBridge.Association.cs:19–26`](../../src/OpenList.Media/Endpoints/MediaBridge.Association.cs#L19-L26)、[`L72–89`](../../src/OpenList.Media/Endpoints/MediaBridge.Association.cs#L72-L89)、[`L263–348`](../../src/OpenList.Media/Endpoints/MediaBridge.Association.cs#L263-L348)。

### 播放与状态

保留 `/api/media/items/{id}`、`/api/media/items/{id}/files`、`/api/media/playback/resolve` 和 `/api/media/playback/locate` 的现有调用方式。建议增加 libraryId 上下文及 unitId、版本、可播放状态。解析播放地址前再次验证库、作品、来源权限及资源当前修订。

保留文件状态读写。服务端从 fileId 解析所属播放单元，续播与已看状态写入用户的单元进度。首选音轨与字幕仍按文件保存。聚合详情、历史、播放队列、清除进度和兼容客户端使用同一转换规则。切换到另一剪辑版时读取其自身进度。

旧客户端只传 itemId 时按获准范围解析，不能通过未知 ID 推断私有库。匿名浏览保持现有访客开关，用户状态端点仍需登录。参见 [`src/OpenList.Media/Endpoints/ItemEndpoints.cs:71–85`](../../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L71-L85)、[`L129–191`](../../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L129-L191)、[`L297–320`](../../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L297-L320)、[`StateEndpoints.cs:13–48`](../../src/OpenList.Media/Endpoints/StateEndpoints.cs#L13-L48)。

### 刮削、同步与插件管理

| 拟议接口 | 行为与约束 |
| --- | --- |
| 扩展 `GET /api/media/manage/scrape/providers` | 从注册表读取已启用的来源、支持类型、配置状态及排序信息。不返回凭据。 |
| `POST /api/media/manage/works/{id}/scrape/preview` | 以当前主管库上下文执行搜索或预览详情，展示来源、字段差异和受保护字段。 |
| `POST /api/media/manage/works/{id}/scrape/apply` | 核验预览、字段修订及归属，保存选定结果并按策略生成同步任务。 |
| `GET /api/media/manage/works/{id}/sync` | 按目标返回等待、成功、冲突、只读、离线及错误原因。 |
| `POST /api/media/manage/sync/{id}/resolve` | 选择保留、重新核验或明确覆盖。目标已变化时须重新确认。 |
| `GET /api/admin/plugins` | 查看运行版本、待生效版本、兼容性、依赖者与脱敏错误。 |
| `POST /api/admin/plugins/install/preview` 与 `/confirm` | 上传后返回预检结果与包摘要，确认使用同一包，重启后生效。 |
| `POST /api/admin/plugins/{id}/actions` | 操作类型为启用、停用、回退或卸载。先返回影响，再凭预览确认提交。 |
| `POST /api/admin/plugins/{id}/instances/{instanceId}/settings` | 按配置模式和实例归属校验，敏感字段单独更新，返回是否需重启。 |

刮削候选审批、任务与库设置优先复用现有管理路由。上述新增命名在编码前与端点清单核对，避免同一操作保留两个写入实现。管理员组见 [`src/OpenList.Server/Endpoints/AdminEndpoints.cs:31`](../../src/OpenList.Server/Endpoints/AdminEndpoints.cs#L31) 和 [`src/OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs:11–29`](../../src/OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs#L11-L29)。

## 从刮削到目录同步

1. **选取规则。** 按作品找到主管库，获取策略与归属版本。完全手动模式等待用户确认，首次确认模式后续仅补缺，全自动模式对可信结果应用规则。混合库的路径规则只使用已确认的来源线索。无文件、没有规则命中或来源冲突时可按作品信息手动选源。

2. **生成主副本。** 读取详情、验证字段归属，下载成功的图片写入新的持久对象。数据库事务一次提交元数据、图片引用、修订和待同步记录。下载不完整时保留上一张可用图片，记录缺失任务。无片源时同样能保存作品。

3. **规划目标。** 按已启用目标生成 NFO 和图片，按存储身份、目标路径、作品修订和文件类型合并重复任务。独占目录可使用 `poster.jpg`。多作品共用目录建议按视频文件名区分。目标命名冲突须阻止写入，不能让后加入的作品覆盖原有海报。

4. **智能保护。** 重新解析 ResourceId，检查挂载身份、写权限、主管库和策略版本。新文件以仅创建方式写入，已有文件须能证明由同一作品生成且内容未改。优先使用存储的条件写入功能。若无法确保安全替换则报告冲突，不能把一次读取当作并发保证。

5. **恢复和防循环。** 成功后记录实际版本和摘要。超时导致结果不明时先比对目标，内容已一致则核对任务凭据后记账。只读跳过，离线和限流按可重试状态恢复，旧修订任务失效。扫描器识别自身写入，避免触发反向导入和反复刮削。

**验收例子。** 本地 NFO 被用户修改，云盘海报未改，第三个来源离线。一次更新后本地 NFO 原样保留并产生冲突，云盘海报更新，离线任务等待恢复。即使重启或转交主管库，旧任务也不能越权写入。
