import { defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import { http } from "~/api/client"
import { UiButton, toast } from "~/ui"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"

interface Field {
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
      rows.value = rows.value.map(row => row.key === field.key ? field : row)
      edit.value = undefined
    }
    return () => rows.value.length ? <div class="ol-custom-fields">
      {rows.value.filter(row => user.isLogin || row.visible && row.value).map(row =>
        <span key={row.key}>
          {row.label} · {row.filterable && row.value ?
            <UiButton text={true} size="small" onClick={() => router.push({ path: "/media/library", query: {
              library: String(props.library), field: row.key, field_value: row.value,
            } })}>{row.value}</UiButton> : row.value || "—"}
          {user.isLogin && <UiButton text={true} size="small" onClick={() => edit.value = { ...row, locked: true }}>{t("media.field_edit")}</UiButton>}
        </span>)}
      {edit.value && <form class="ol-custom-fields" onSubmit={e => { e.preventDefault(); if (edit.value) void save(edit.value) }}>
        <input aria-label={edit.value.label} value={edit.value.value || ""} onInput={e => { if (edit.value) edit.value.value = (e.target as HTMLInputElement).value }} />
        <label><input type="checkbox" checked={edit.value.locked} onChange={() => { if (edit.value) edit.value.locked = !edit.value.locked }} /> {t("media.locked")}</label>
        <button type="submit">{t("media.save_field")}</button>
        <button type="button" onClick={() => edit.value = undefined}>{t("media.settings_close")}</button>
      </form>}
    </div> : null
  },
})
