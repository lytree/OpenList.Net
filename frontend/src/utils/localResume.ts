export function localResume(identity: string, path: string, file: {size:number, modified:string}) {
  const key = "ol.resume." + JSON.stringify([identity, path.replace(/\/{2,}/g, "/")])
  const size = file.size
  const modified = Date.parse(file.modified) || 0
  const valid = (s:number,d:number) => Number.isFinite(s) && Number.isFinite(d) && s > 5 && d-s > 10
  return {
    read() {
      try {
        const r = JSON.parse(localStorage.getItem(key) || "null")
        return r?.size === size && r.modified === modified && valid(r.seconds,r.duration) ? r.seconds : 0
      } catch { return 0 }
    },
    save(seconds:number,duration:number) {
      try {
        if (!(duration > 0)) return
        if (!valid(seconds,duration)) localStorage.removeItem(key)
        else localStorage.setItem(key, JSON.stringify({size,modified,seconds,duration,updated:Date.now()}))
      } catch { /* Storage is optional */ }
    },
    clear() { try { localStorage.removeItem(key) } catch { /* optional */ } },
  }
}
