import { defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import { http } from "~/api/client"
import { UiButton, toast } from "~/ui"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"

interface Field {
  personId?: number
  placement?: string
  type: string
  options?: string
  key: string
  label: string
  value?: string
  locked: boolean
  visible: boolean
  filterable: boolean
}

export default defineComponent({
  props: { id: { type: Number, required: true }, library: { type: Number, required: true } },
  setup(props) {
    const router = useRouter()
    const user = useUserStore()
    const rows = ref<Field[]>([])
    const edit = ref<Field>()
    const url = "/media/items/" + props.id + "/fields"
    onMounted(async () => {
      const res = await http.get<Field[]>(url)
      if (res.code === 200) rows.value = res.data ?? []
    })
    async function save(field: Field) {
      const res = await http.post(url, { key: field.key, value: field.value ?? "", locked: field.locked })
      if (res.code !== 200) return toast.error(res.message)
      const fresh = await http.get<Field[]>(url)
      if (fresh.code === 200) rows.value = fresh.data ?? []
      edit.value = undefined
    }
    function editor(field: Field) {
      if (["multi", "select", "boolean"].includes(field.type)) {
        const options = field.type === "boolean" ? ["true", "false"] : (field.options || "").split(",").map(v => v.trim())
        const selected = (field.value || "").split(",").map(v => v.trim())
        return <select multiple={field.type === "multi"} aria-label={field.label} onChange={e => {
          field.value = Array.from((e.target as HTMLSelectElement).selectedOptions, o => o.value).join(", ")
        }}>
          {field.type !== "multi" && <option value="">—</option>}
          {options.map(v => <option value={v} selected={selected.includes(v)}>{v}</option>)}
        </select>
      }
      const type = ["image", "link"].includes(field.type) ? "url" : ["number", "date"].includes(field.type) ? field.type : "text"
      return <input aria-label={field.label} type={type} step={type === "number" ? "any" : undefined}
        value={field.value || ""} onInput={e => field.value = (e.target as HTMLInputElement).value} />
    }
    return () => rows.value.length ? <div class="ol-custom-fields">
      {rows.value.filter(row => user.isLogin || row.visible && row.placement !== "card" && row.value).map(row =>
        <span key={row.key}>
          {row.label} · {row.personId ? <a href={"/media/persons/" + row.personId}>{row.value}</a> : ["link", "image"].includes(row.type) && row.value && /^https?:\/\//i.test(row.value) ?
            <a href={row.value} target="_blank" rel="noopener noreferrer">{row.value}</a> : row.filterable && row.value ?
            <UiButton text={true} size="small" onClick={() => router.push({ path: "/media/library", query: {
              library: String(props.library), field: row.key, field_value: row.value,
            } })}>{row.value}</UiButton> : row.value || "—"}
          {user.isLogin && <UiButton text={true} size="small" onClick={() => edit.value = { ...row, locked: true }}>{t("media.field_edit")}</UiButton>}
        </span>)}
      {edit.value && <form class="ol-custom-fields" onSubmit={e => { e.preventDefault(); if (edit.value) void save(edit.value) }}>
        {editor(edit.value)}
        <label><input type="checkbox" checked={edit.value.locked} onChange={() => { if (edit.value) edit.value.locked = !edit.value.locked }} /> {t("media.locked")}</label>
        <button type="submit">{t("media.save_field")}</button>
        <button type="button" onClick={() => edit.value = undefined}>{t("media.settings_close")}</button>
      </form>}
    </div> : null
  },
})
