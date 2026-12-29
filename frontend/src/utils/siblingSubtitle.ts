export function siblingSubtitle(video:string, sibling:string) {
  if (!video || /[\\/]/.test(sibling)) return false
  const stem = video.replace(/\.[^.]+$/, "").toLowerCase()
  const name = sibling.toLowerCase()
  if (!stem || !name.startsWith(stem)) return false
  return /^(?:\.[a-z]{2,3}(?:-[a-z]{2,4})?)?(?:\.(?:forced|sdh))?\.(?:vtt|srt|ass|ssa)$/.test(name.slice(stem.length))
}
