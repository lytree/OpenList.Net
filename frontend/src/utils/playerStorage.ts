export const preferences = {
  getItem(k:string) { try { return localStorage.getItem(k) } catch { return null } },
  setItem(k:string,v:string) { try { localStorage.setItem(k,v) } catch { /* optional */ } },
}
