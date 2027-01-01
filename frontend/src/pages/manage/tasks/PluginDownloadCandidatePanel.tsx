import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { pluginDownloadCandidate, type PluginDownloadCandidateReceipt } from "~/api/tasks"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiCard, UiTag } from "~/ui"
import { humanSize } from "~/utils/format"
import PluginBusinessDispatchPanel from "./PluginBusinessDispatchPanel"
import PluginLandingAuthorizationPanel from "./PluginLandingAuthorizationPanel"
import PluginLandingReviewStatusPanel from "./PluginLandingReviewStatusPanel"

export default defineComponent({
  name: "PluginDownloadCandidatePanel",
  props: { taskId: { type: String, required: true } },
  emits: { close: () => true },
  setup(props, { emit }) {
    const receipt = ref<PluginDownloadCandidateReceipt>()
    const loading = ref(false)
    const unavailable = ref(false)
    let sequence = 0

    async function load() {
      const request = ++sequence
      const taskId = props.taskId
      const token = getToken()
      receipt.value = undefined
      unavailable.value = false
      if (!taskId || !token) { unavailable.value = true; return }
      loading.value = true
      const active = () => request === sequence && taskId === props.taskId && token === getToken()
      try {
        const result = await pluginDownloadCandidate(taskId)
        if (!active()) return
        const data = result.data
        if (result.code !== 200 || data?.taskId !== taskId || !Array.isArray(data.candidates) ||
            !data.candidates.length || data.candidates.some(c => !c.verified ||
              typeof c.artifact?.relativePath !== "string" || !/^[a-f0-9]{64}$/i.test(c.artifact?.sha256) ||
              !Number.isSafeInteger(c.artifact?.size) || c.artifact.size < 0)) {
          unavailable.value = true
          return
        }
        receipt.value = data
      } catch {
        if (active()) unavailable.value = true
      } finally {
        if (active()) loading.value = false
      }
    }

    watch(() => props.taskId, () => void load(), { immediate: true })
    watch(getToken, () => {
      ++sequence
      receipt.value = undefined
      unavailable.value = false
      loading.value = false
      emit("close")
    })
    onBeforeUnmount(() => { ++sequence })

    return () => (
      <UiCard shadow="never" data-testid="plugin-download-candidate">
        <div class="ol-manage-toolbar">
          <strong>{t("tasks.plugin_candidate_title")}</strong>
          <UiButton size="small" loading={loading.value} onClick={() => void load()}>{t("global.refresh")}</UiButton>
          <UiButton size="small" onClick={() => { ++sequence; receipt.value = undefined; emit("close") }}>{t("global.close")}</UiButton>
        </div>
        <p class="ol-field-help">{t("tasks.plugin_candidate_hint")}</p>
        {unavailable.value && <UiAlert type="warning">{t("tasks.plugin_candidate_unavailable")}</UiAlert>}
        {receipt.value && <div style={{ maxHeight: "240px", overflow: "auto", overflowWrap: "anywhere" }}>
          {receipt.value.candidates.map((candidate) => (
            <div key={candidate.artifact.relativePath}>
              <UiTag size="small" type="success">{t("tasks.plugin_candidate_verified")}</UiTag>
              {" "}{candidate.artifact.relativePath} · {humanSize(candidate.artifact.size)}
              <div class="ol-mono ol-muted">SHA-256 {candidate.artifact.sha256}</div>
            </div>
          ))}
        </div>}
        {receipt.value&&<PluginBusinessDispatchPanel taskId={props.taskId}/> }
        {receipt.value && <PluginLandingAuthorizationPanel receipt={receipt.value} />}
        {receipt.value && <PluginLandingReviewStatusPanel taskId={receipt.value.taskId} />}
      </UiCard>
    )
  },
})