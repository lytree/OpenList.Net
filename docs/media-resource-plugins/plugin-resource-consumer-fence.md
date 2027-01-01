# 专用资源候选 → 媒体作品关联：永久消费隔离审计

## 边界

基线 `1c54277`（已完成独立资源候选，未建立媒体作品关联）。此次不是 promotion/ACL 授权、不会写文件或扩大 raw VFS 权限，不解除 claim。候选仍 `isolated_candidate` / `isolated_pending`；默认关闭既有 transfer/candidate gate。拒绝读取的保护不是生产开放许可，旧客户端与普通索引均不能因为新功能关闭而获得额外权限。

## 本批共用只读字节检查（不单独开放入口）

`MediaRootReadScope.AllowsFile` 额外受 `PluginLandingQuarantine.CaptureReadPathsAsync` 和 `AllowsReadPath` 制约。持续读取经过现有 append-only 校验的路径 claim、`ResourceCatalogEntry.Availability=isolated_candidate` 或当前 isolated pending 关联资源、不可变 `ResourceLocationHistory.Result=plugin-candidate-admitted` 的历史路径及该 ResourceID 当前路径（即使当前状态改动也不释放）。各证据集合及合并后 10,000 上限，坏 claim/非法路径/溢出拒绝；精确路径、大小写、虚拟祖先/后代重合及当前可证明 Local 物理路径别名拒绝。只要有持久证据且缺 mount，读路径不可证明独立性，拒绝字节。无隔离证据不额外限制正常读取。不会把路径推断成 stable ResourceID 或对象身份。

## 静态入口盘点及仍未证实的真实链

| 旧入口/文件 | 状态 |
| --- | --- |
| `ItemEndpoints` `/items/{id}/files`, `/stream` GET/HEAD, `/playback/locate`, `/playback/resolve`, `/playback/mpv/request|consume` 及 sprite | 主要通过 `MediaLibraryService.ListItemFilesAsync`，共享只读 path gate 覆盖普通主根文件枚举，图消费者另有四级 ACL+confirmed source。流/缓存/已签发 handoff 在新 claim 与最终字节打开之间尚需逐条同库锁、身份复验，不称关闭竞态。 |
| `MediaLibraryService` `ListItemFilesAsync`, `CanSeeItemAsync`, `CanSeeItem`, 普通 graph 关闭后的 legacy fallback、`SetFileScrapeEnabledAsync` | 文件枚举已受共享 gate；后者及 metadata-only 同步路径、EF 直接 `MediaFile` 查询仍需要请求级 ResourceID/文件关联过滤与必要字节复验。不能把未授权候选变成普通 `MediaFile`。 |
| `ClientMediaEndpoints` Jellyfin `/Items*`, `/Shows*`, `/UserItems/Resume`, `/Items/{id}/Images*`, `/PlaybackInfo`, `/Videos/{id}/stream[.ext]`, HLS `main/master.m3u8`/segment, subtitle stream；`ProtectedJellyfin*` 管理及设备票据 | 部分经 ListItemFiles/共享 root scope；直接 file-ID lookup、已签发缓存/HLS、状态写仍逐路验证。非 graph 旧 Jellyfin 与新的 protected/Jellyfin 不可用同一个 URL 证明全部覆盖。 |
| `MediaImages` / `SubtitleService` / `DanmakuService` / `PluginSubtitleWorkflow` / content artwork/person/sprites/transport/sidecars/large playback | 已共享 scope 的字节路径受限制；metadata DTO 中原始路径/附件缓存和插件外部数据交接仍需防线。 |
| `MediaRootReadScope` 其它特殊源：`LibraryRootCanonicalEndpoints` / `LibraryRootPilotBrowsingEndpoints` | 已有 pilot Resolve 的 root-overlap 拒绝，canonical `CanonicalFilesAsync` 或独立 pilot file URL 再验证是单独路线；不得因新增共享主根 scope 声称全部已验。 |
| `MediaCatalogService`, `MediaLibraryService.ListAsync`, `/items`, `/home`, `/stats`, `/facets`, `/search`、metadata/favorites/playlist/个人进度 | EF `FilterMediaDisplay` 当前含 reservation/suppression/content filters，但未按专用 candidate claim/ResourceID 过滤旧索引；同步 `CanSeeItem`、GET/POST 差异均须单独验证。未来只有真实人工 promotion receipt 证明后才允许关联可消费索引。 |
| `PlaybackMarksEndpoints` `/files/{id}/bookmarks`、`UserMediaFileStateService` `/files/{id}/state`、`WatchSessionService`、`ItemEndpoints` `/items/{id}/missing`、`LibraryProfileEndpoints` profile、`MediaBridge.Episodes` episode-downloads | 存在直接 MediaFile ID/DB 查找；需要统一永久 fence、历史行为与未授权信息隔离，不能仅依赖是否存在 item 或正常 ACL。 |
| 旧管理 `MediaBridge.Association` selection/confirm/links/display/relink、`ResourceGraphManagementEndpoints` association、扫描/普通候选/Canonical/Pilot | 前批已经真实证明 claim/alias 阻断选择、直链、旧候选/普通扫描；旧管理其他 scrape、组织、profile/历史索引操作仍须逐一审查。治理/审计仅显式管理员可以查看不可逆证据，不应获得普通消费权限。 |
| 原始资源域 `FsEndpoints` `/api/fs/list/get/dirs/playback_plan/link/other/plugin-preview/archive/*`、`SignEndpoints` `/d/{path}` 与 `/p/{path}` GET/HEAD、`WebDavEndpoints` GET/HEAD/PROPFIND、资源搜索/下载、别的协议挂载 | 独立既有 VFS 文件 ACL/Meta/签名权限；媒体 fence 不授予或撤销 raw VFS 权限。当前并未证明历史权限持有者看不到实际物理目标。不可触发实际 transfer/promotion，本批不暗改原始资源授权。 |

## 必须先解决的 promotion 阻塞

- 当前资源路径标记不等于 NTFS FileId。同一目录真实别名可阻断，但硬链接、不同驱动/挂载的同物理对象、未知结果后外部移动、跨进程目录换名均不能靠字符串证明。需从现有不可变 admission+ResourceID 绑定实际 native scope/object，真正打开目标 handle 并在当前授权/全 SHA/租约下复核，不能用路径推断稳定 ID。
- 普通请求 `MediaRootOwnershipLease.TryRead` 对 transfer intent 也是 read lease；后者另持 `MediaLibraryLease` 并先写 durable claim。普通旧流可能只持 root read 或没有同一 library lease，单次快照不能证明同时写入 claim 与传输之间的无竞态。新流程不得自动创建/解除 claim、不得发布源或生成可播放 ACL；必须先统一 request/query 与 byte/handle 生命周期读取门、验证所有消费面，覆盖默认闭门 fallback。
- promotion 须新增耐久 preview/confirm 手动证据，绑定原 claim、精确 ResourceID/path/native 当前 revision、现 owner/JWT/membership/link/ACL，显式选择现有作品或另行新建；不得将孤立候选自动挂接作品，不得把历史 raw VFS 权限当作媒体授予。当前未实现该操作。

## B 批：实际返回文件的 exact key 再检查

`AllowedReadPathsAsync` 对本次实际待返回路径先捕获永久 claim/ResourceID/历史路径并作当前 Local 路径别名检查，再将候选虚拟路径的 exact `PluginLandingQuarantine.Key`（大小写归一）分批 256 查询任意 ledger receipt，即使该 receipt marker 或 JSON 损坏也不允许对应 exact path；最大 20,000 个本次待返回 path，不扫描或限制无关业务 ledger 条数。新增覆盖 `MediaLibraryService.ListItemFilesAsync` 的 legacy/Graph/额外 canonical 三条枚举，`MediaGraphConsumerAccess.ReadSourcesAsync`/Artwork、普通 `MediaImages`、本地字幕和弹幕的来源、目录条目及 raw 路径、旧字幕/弹幕受控保存目的、插件字幕既有授权源。旧授权、bind、Meta/root 检查均保留，新增仅拒绝，不触发任何外部请求或新的写入行为。

损坏标记时 exact key 保护**精确 VFS 路径**，不等于未解析历史 claim 的物理别名证明；如果 marker/JSON 都毁损且尚无 admission history，另一个任意 alias 不能从 key 逆推出原路径，故仍关闭实际转存/promotion；需完整身份及持久证据，而非猜测。测试使用已有合成拒绝场景中的历史索引、同原 claim，在独立 SQLite 先断言正常 EF append-only 拒绝，再用直接 SQL 模拟 marker corruption；在路径快照为空时，exact key 仍排除原路径/大小写并允许正常相邻候选，真实旧文件列表无隔离 ID、GET bytes 404。未新造任何关联记录。

后续请求级 EF 遮罩、旧 bookmarks/state/history/missing/profile及播放事件、缓存/已签发票据/独立 protected transport、跨别名对象身份、读时绑定同库租约和持真实 NTFS handle 均需继续。此批不能宣称完整永久消费无旁路，也不能将 existing resource raw ACL 改成媒体消费许可。

**B 批精确 Windows 证据**：Release 最终增量0错误12既有警告（初次测试局部变量名遮蔽编译错误，已修正并重编；未改 append-only 保护）。实际 root read1/1、privacy7/7、Jellyfin5/5、canonical playback1/1、ResourceGraphManagementApiTests21/21、PluginConsumerApiTests5/5、PluginDownloadLandingApiTests14/14（3m01s990ms），共54个不同合同，0失败/跳过。独立末组中的 exact marker corruption 测试另单跑1/1（26s054ms），重复合同不计55个独立测试。真实Kestrel/临时合成 SQLite 与回环合成协议；未执行真实Edge、真实PostgreSQL或外部供应商，这些仍须综合复验。日志 `%TEMP%/openlist-consumer-exact-key-6e62fa43b27341c0a2a243dc13521e9a`。仍保持正式门关闭，未连接/写任何正式数据，未推送发版。
