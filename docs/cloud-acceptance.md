# 云端隔离验收记录（开发中）

基于 409a905 与已核验 UI 574dec0。各节对应同一分支独立提交，尚不可发布。

## A01–A07
资源预览定位成功为空后按身份、VFS 路径、大小与时间戳在本机续播，切文件清理、重签请求代次、播放偏好存储容错。Linux Vitest 3.2.7 运行 VideoPreview MediaPlayer localResume，19/19。注入空定位，1122/2000 秒暂停再开，出现 18:42、完成清除且无观看请求。原工具栏脚本仅替换 Edge 为 Chromium 156.0.8078.79，合成 VP9，桌面和窄屏各 11 槽、滚轮及双指通过。未验证实际跨端进度、迟到字幕、音轨和失效重试、共享转码释放及三次基准计时。回退本阶段前端可保留 UI，忽略 ol.resume.*。

## B01–B05
已关联文件菜单签发 60 秒单次码，Windows 桌面端设置输入框粘贴，复用登录、回环校验、文件归属检查及 IPC。手动交接，网页仅暂停，尚未解决退出时旧进度竞争。Jellyfin 添加 DirectPlayProfiles、保守声道/HDR、音轨映射及按观看状态筛选 NextUp。Linux .NET 10.0.405 既有 JellyfinClientTests 5/5、PlaybackPolicyTests 18/18，未覆盖新增所有协商组合或票据。Web、Windows、Android、Android TV、iOS、Apple TV 均待实际客户端版本测试，mpv 未实机测试。异常时关闭 Jellyfin 开关，保留网页播放，回退本提交。
