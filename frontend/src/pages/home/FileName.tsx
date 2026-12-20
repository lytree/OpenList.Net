import type { Obj } from "~/api/types"

export default function FileName({ obj }: { obj: Obj }) {
  const dot = obj.name.lastIndexOf(".")
  const split = !obj.is_dir && dot > 0 && obj.name.length - dot <= 12
  return <span class="ol-file-label" title={obj.name}>
    <span>{split ? obj.name.slice(0, dot) : obj.name}</span>
    {split && <span>{obj.name.slice(dot)}</span>}
  </span>
}
