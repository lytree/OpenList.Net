import { computed, defineComponent, onMounted, ref } from "vue"
import { useRoute } from "vue-router"
import { UiAlert, UiButton, UiCard, UiFormField, UiSelect, UiSelectOption } from "~/ui"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { t } from "~/i18n"
import LibraryProfileEditor from "./LibraryProfileEditor"
import "./mediaManagement.scss"

export default defineComponent({
  name: "MediaPolicyWorkbench",
  setup() {
    const route = useRoute()
    const libraries = ref<MediaLibrary[]>([])
    const selectedId = ref<number>()
    const selected = computed(() => libraries.value.find(l => l.id === selectedId.value))
    const loading = ref(false), error = ref("")
    const initial = Number(route.query.library)
    async function load() {
      loading.value = true; error.value = ""
      try {
        const r = await mediaListLibraries()
        if (r.code !== 200 || !r.data) { error.value = r.message; return }
        libraries.value = r.data
        if (!selectedId.value && r.data.some(l => l.id === initial)) selectedId.value = initial
          else if (selectedId.value && !r.data.some(l => l.id === selectedId.value)) selectedId.value = undefined
      } finally { loading.value = false }
    }
    onMounted(load)
    return () => <div class="ol-media-management">
      <header class="ol-media-management-heading"><div><h2>{t("media.workbench.policy")}</h2><p>{t("media.workbench.policy_description")}</p></div>
        <UiButton size="small" disabled={loading.value} onClick={() => void load()}>{t("global.refresh")}</UiButton></header>
      <UiCard shadow="never">
        <UiFormField label={t("media.workbench.target")}>
          <UiSelect modelValue={selectedId.value} disabled={loading.value} placeholder={t("media.workbench.choose_library")}
            onUpdate:modelValue={(v: number) => selectedId.value = v}>
            {libraries.value.map(lib => <UiSelectOption key={lib.id} label={lib.name + " · " + lib.path} value={lib.id}/>)}
          </UiSelect>
        </UiFormField>
        {error.value && <UiAlert type="error" title={error.value}/>}
      </UiCard>
      {selected.value ? <LibraryProfileEditor key={selected.value.id} id={selected.value.id} name={selected.value.name} embedded={true} onClose={() => selectedId.value = undefined}/> :
        <UiAlert type="info" title={t("media.workbench.choose_library")}/>}
    </div>
  },
})
