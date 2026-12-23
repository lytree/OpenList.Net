import { defineComponent, onMounted, ref } from "vue"
import { getStorageCapacity, type StorageCapacity } from "~/api/admin"
import { t } from "~/i18n"
import { UiButton } from "~/ui"
import { formatTime, humanSize } from "~/utils/format"

export default defineComponent({
  name: "CapacityCell",
  props: { id: { type: Number, required: true } },
  setup(props) {
    const sample = ref<StorageCapacity>()
    const busy = ref(false)

    async function load(refresh = false) {
      if (busy.value) return
      busy.value = true
      try {
        const response = await getStorageCapacity(props.id, refresh)
        sample.value = response.code === 200 && response.data ? response.data : { status: "failed" }
      } catch {
        sample.value = { status: "failed" }
      } finally {
        busy.value = false
      }
    }
    onMounted(() => load())

    return () => {
      const value = sample.value
      if (!value) return t("global.loading")
      if (value.status === "disabled") return "—"
      if (value.status === "unknown") return t("storages.capacity.unknown")
      const failed = value.status === "failed"
      return (
        <div>
          <div>
            {failed ? t("storages.capacity.failed") : (
              <span>
                {value.status === "full" && <strong>{t("storages.capacity.full")} </strong>}
                {humanSize(value.availableBytes)} / {humanSize(value.totalBytes)}
              </span>
            )}
            <UiButton size="small" text={true} loading={busy.value} onClick={() => load(true)}>
              {failed ? t("storages.capacity.retry") : t("global.refresh")}
            </UiButton>
          </div>
          {value.sampledAt && <small>{t("storages.capacity.sampled")} {formatTime(value.sampledAt)}</small>}
        </div>
      )
    }
  },
})
