type Progress = { watched: boolean; position_seconds: number; last_played_at?: string | null }

export function resumeIndex(files: { id: number }[], states: Record<number, Progress>) {
  let newest = -1
  let index = -1
  files.forEach((file, i) => {
    const row = states[file.id]
    if (!row || row.watched || row.position_seconds <= 0) return
    const time = Date.parse(row.last_played_at || "") || 0
    if (time > newest) {
      newest = time
      index = i
    }
  })
  if (index >= 0) return index
  return Math.max(0, files.findIndex(file => !states[file.id]?.watched))
}

export function resumeSeconds(id: number, first: boolean, states: Record<number, Progress>, legacy = 0) {
  const row = states[id]
  if (row) return row.watched ? 0 : Math.max(0, row.position_seconds)
  return first && !Object.keys(states).length ? Math.max(0, legacy) : 0
}
