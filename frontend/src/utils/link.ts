/**
 * 直链构造（对齐旧前端 `useLink().rawLink`）：
 * - 下载统一走 `/d{path}`：驱动可给直链时 302 到源站，否则服务器流式传输；
 * - 后端仅在需要签名时随 fs/list、fs/get 下发 `Obj.sign`，有则原样带上；
 * - 路径按段 encodeURIComponent，保留 `/` 分隔符。
 */
export function encodeFsPath(path: string): string {
  return path
    .split("/")
    .map((seg) => (seg ? encodeURIComponent(seg) : ""))
    .join("/")
}

export function downloadLink(path: string, sign?: string | null): string {
  const base = `${location.origin}/d${encodeFsPath(path)}`
  return sign ? `${base}?sign=${encodeURIComponent(sign)}` : base
}

/**
 * 经典迅雷协议：`thunder://` + base64(`AA{url}ZZ`)。
 *
 * 只在装了迅雷的桌面浏览器上有意义（浏览器会请求外部协议处理器）。
 * 传入的 `downloadLink` 已是 ASCII（路径逐段编码），`btoa` 不会因中文报错。
 */
export function thunderLink(url: string): string {
  return `thunder://${btoa(`AA${url}ZZ`)}`
}

/** 外部协议只允许单条下载链接，保留已有迅雷编码。 */
export function localThunderLink(input: string): string | null {
  const url = input.trim()
  if (/^thunder:\/\/[a-z0-9+/_-]+=*$/i.test(url)) return url
  if (!/^(?:https?:\/\/|ftp:\/\/|magnet:\?|ed2k:\/\/).+/i.test(url) || /[\r\n]/.test(url)) return null
  try {
    return thunderLink(new URL(url).href)
  } catch {
    return null
  }
}

/**
 * 预览用媒体源。
 *
 * 优先用 `fs/get` 下发的 `raw_url`（后端签名代理 `/p/{path}`，支持 Range，
 * 注释明确它是「前端视频/音频/pdf 预览的媒体源」）；后端未配置签名服务时
 * `raw_url` 为空，退回 `/d` 直链（驱动能给直链就 302，否则同样流式传输）。
 */
export function rawLink(
  path: string,
  rawUrl?: string | null,
  sign?: string | null,
): string {
  return rawUrl || downloadLink(path, sign)
}

/**
 * 缩略图地址：`/p/{path}?type=thumb&w=&h=`。
 *
 * 挂在 `/p/` 上而不是另开前缀：签名、匿名放行、限流、Range 语义全部复用既有下载通道
 * （见 `docs/thumbnail-service-plan.md` §3.4）。后端按扩展名决定生成方式：
 * 视频取首帧、PDF 取首页、图片/音频缩放；不支持的类型回 415。
 *
 * **调用方必须先判断 `thumb_enable`**：关闭时后端对一切类型都不生成，
 * 这时发请求只会白拿一次失败（`<video>` 的 `poster` 不会破图，但仍是无效流量）。
 */
export function thumbLink(path: string, sign?: string | null, edge = 320): string {
  const params = new URLSearchParams()
  params.set("type", "thumb")
  params.set("w", String(edge))
  params.set("h", String(edge))
  if (sign) params.set("sign", sign)
  return `${location.origin}/p${encodeFsPath(path)}?${params.toString()}`
}

/**
 * 归档内单个条目的访问地址：`/ae{归档路径}?inner={条目路径}`。
 *
 * 后端 `/ae/{path}` 在带 `inner` 时直接流式返回该条目（支持 Range），
 * 不带 `inner` 才是「解压到归档所在目录」。`pass` 对应加密归档；
 * `sign` 与下载直链同一套签名，缺了会在开启签名策略的站点上 401。
 */
export function archiveInnerLink(
  archivePath: string,
  innerPath: string,
  opts: { pass?: string; sign?: string | null } = {},
): string {
  const params = new URLSearchParams()
  params.set("inner", innerPath.startsWith("/") ? innerPath : `/${innerPath}`)
  if (opts.pass) params.set("pass", opts.pass)
  if (opts.sign) params.set("sign", opts.sign)
  return `${location.origin}/ae${encodeFsPath(archivePath)}?${params.toString()}`
}

/**
 * 公开分享页的归档内条目地址：`/sae/{分享码}{归档路径}?inner={条目路径}`。
 *
 * 分享访问没有登录态，`/ae` 要的是 URL 签名，游客拿不到；`/sae` 以分享码作为能力凭证，
 * 且**只读**（不会像旧的 `/sad` 那样把归档解压写盘）。`pwd` 是分享密码，
 * `pass` 才是加密归档的密码。
 */
export function shareArchiveInnerLink(
  shareCode: string,
  archivePath: string,
  innerPath: string,
  opts: { pass?: string; pwd?: string } = {},
): string {
  const params = new URLSearchParams()
  params.set("inner", innerPath.startsWith("/") ? innerPath : `/${innerPath}`)
  if (opts.pass) params.set("pass", opts.pass)
  if (opts.pwd) params.set("pwd", opts.pwd)
  return `${location.origin}/sae/${encodeURIComponent(shareCode)}${encodeFsPath(archivePath)}?${params.toString()}`
}
