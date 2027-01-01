import { computed, defineComponent, onUnmounted, ref, watch } from "vue"
import {
  UiAlert,
  UiButton,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiInput,
  UiSelect,
  UiSelectOption,
  toast,
} from "~/ui"
import { localThunderLink } from "~/utils/link"
import { DeletePolicy, fetchOfflineDownloadTools, fsAddOfflineDownload, checkOfflineDownload, type OfflineCheck } from "~/api/fs"

import { pluginDownloadAvailable, pluginDownloadSubmit } from "~/api/tasks"
import { getToken } from "~/api/client"
const PLUGIN = "plugin-download"
const LOCAL = "local-thunder"
const POLICIES: { value: DeletePolicy; label: string }[] = [
  { value: DeletePolicy.DeleteOnUploadSucceed, label: "上传成功后删除" },
  { value: DeletePolicy.DeleteOnUploadFailed, label: "上传失败后删除" },
  { value: DeletePolicy.DeleteNever, label: "从不删除" },
  { value: DeletePolicy.DeleteAlways, label: "总是删除" },
  { value: DeletePolicy.UploadDownloadStream, label: "边下边传（仅 SimpleHttp）" },
]

export default defineComponent({
  name: "OfflineDownloadDialog",
  props: {
    visible: { type: Boolean, required: true },
    dir: { type: String, required: true },
    /**
     * 打开时预填的链接。种子预览里的「离线下载」会把磁力链接塞进来；
     * 每次打开都按它重置，避免上一次残留的文本混进来。
     */
    initialUrls: { type: Array as () => string[], default: () => [] },
  },
  emits: {
    "update:visible": (_v: boolean) => true,
    done: () => true,
  },
  setup(props, { emit }) {
    const tools = ref<string[]>([])
    const tool = ref("")
    const local = computed(() => tool.value === LOCAL)
    const plugin = computed(() => tool.value === PLUGIN)
    let selected = false
    const policy = ref<DeletePolicy>(DeletePolicy.DeleteOnUploadSucceed)
    const urlsText = ref("")
    const busy = ref(false)
    const loading = ref(false)
    const check = ref<OfflineCheck>()
    const checking = ref(false)
    let sequence = 0
    async function probe() {
      const current = ++sequence
      check.value = undefined
      checking.value = !plugin.value && !local.value && !!tool.value && props.visible
      if (!checking.value) return
      try {
        const resp = await checkOfflineDownload(tool.value, props.dir)
        if (sequence === current && resp.code === 200) check.value = resp.data
      } finally {
        if (current === sequence) checking.value = false
      }
    }
    watch([tool, () => props.dir, () => props.visible], probe)
    const ready = computed(() => plugin.value || local.value || check.value?.configured && check.value.writable && check.value.connected !== false)

    const urls = computed(() =>
      urlsText.value
        .split("\n")
        .map((line) => line.trim())
        .filter(Boolean),
    )

    let available: string[] = []
    let toolsGeneration = 0
    function chooseTool() {
      if (selected) return
      const qbit = available.find(name => /^(qbit|qbittorrent)$/i.test(name))
      const torrent = urls.value.length > 0 && urls.value.every(url => /^magnet:|\.torrent(?:[?#]|$)/i.test(url))
      if (urls.value.some(url => /^thunder:\/\//i.test(url))) tool.value = LOCAL
      else if (torrent) tool.value = qbit ?? available.find(name => name !== "SimpleHttp") ?? LOCAL
      else tool.value = (!urls.value.length && qbit) || available[0] || LOCAL
      if (tool.value !== "SimpleHttp") policy.value = DeletePolicy.DeleteOnUploadSucceed
    }
    watch(urls, chooseTool)

    async function loadTools() {
      const generation = ++toolsGeneration
      const token = getToken()
      const current = () => props.visible && generation === toolsGeneration && token === getToken()
      loading.value = true
      // The existing downloader choice and readiness never wait on the optional plugin probe.
      const pluginReady = token ? pluginDownloadAvailable().catch(() => null) : null
      try {
        const resp = await fetchOfflineDownloadTools().catch(() => null)
        if (!current()) return
        available = resp?.code === 200 ? (resp.data ?? []) : []
        tools.value = [...new Set(["qBittorrent", LOCAL, ...available, "aria2", "Transmission", "Thunder"])]
        chooseTool()
      } finally {
        if (current()) loading.value = false
      }
      if (pluginReady) void pluginReady.then(result => {
        if (current() && result?.code === 200 && result.data && !tools.value.includes(PLUGIN)) tools.value.push(PLUGIN)
      })
    }

    watch(getToken, () => {
      toolsGeneration++
      tools.value = tools.value.filter(name => name !== PLUGIN)
      if (plugin.value) { selected = false; chooseTool() }
      if (props.visible) void loadTools()
    })

    watch(
      () => props.visible,
      (open) => {
        if (!open) { toolsGeneration++; loading.value = false; return }
        selected = false
        available = []
        tool.value = ""
        urlsText.value = props.initialUrls.join("\n")
        policy.value = DeletePolicy.DeleteOnUploadSucceed
        void loadTools()
      },
      { immediate: true },
    )

    onUnmounted(() => { toolsGeneration++ })
    function close() {
      emit("update:visible", false)
    }

    async function submit() {
      if (!tool.value) {
        toast.warning("站点未启用任何离线下载工具")
        return
      }
      if (urls.value.length === 0) {
        toast.warning("请至少填写一个链接")
        return
      }
      if (!ready.value || busy.value) return
      if (local.value) {
        const link = urls.value.length === 1 && localThunderLink(urls.value[0])
        if (!link) {
          toast.warning("请填写一条有效的下载链接")
          return
        }
        window.location.href = link
        toast.info("已请求打开本机迅雷，请在客户端确认下载")
        close()
        return
      }
      if (plugin.value) {
        if (urls.value.length !== 1) { toast.warning("插件下载一次仅接受一条链接"); return }
        busy.value = true
        try {
          const token = getToken()
          const resp = await pluginDownloadSubmit(urls.value[0])
          if (token !== getToken()) return
          if (resp.code !== 200) { toast.error(resp.message || "提交失败"); return }
          toast.success("已提交插件下载候选；不会写入当前目录")
          emit("done"); close()
        } finally { busy.value = false }
        return
      }
      if (urls.value.some((url) => !check.value?.schemes.includes(url.split(":")[0].toLowerCase()))) {
        toast.warning("链接类型与所选工具不匹配")
        return
      }
      busy.value = true
      try {
        const resp = await fsAddOfflineDownload(props.dir, urls.value, tool.value, policy.value)
        if (resp.code !== 200) {
          toast.error(resp.message || "提交失败")
          return
        }
        toast.success("已提交离线下载任务")
        emit("done")
        close()
      } finally {
        busy.value = false
      }
    }

    return () => (
      <UiDialog
        open={props.visible}
        onOpenChange={(open: boolean) => emit("update:visible", open)}
      >
        <UiDialogPortal>
          <UiDialogBackdrop />
          <UiDialogPopup style={{ "--ui-dialog-width": "560px" }}>
            <UiDialogHeader>
              <UiDialogTitle>离线下载</UiDialogTitle>
            </UiDialogHeader>
            <UiDialogBody>
              <div class="ol-dialog-col">
                {!loading.value && tools.value.length === 0 && (
                  <UiAlert
                    type="warning"
                    showIcon={true}
                    closable={false}
                    title="当前站点没有启用任何离线下载工具（aria2 / qBittorrent / Transmission），请先在管理台设置里启用。"
                  />
                )}
                <div class="ol-dialog-field">
                  <span class="ol-dialog-label">下载工具</span>
                  <UiSelect
                    modelValue={tool.value}
                    size="sm"
                    disabled={tools.value.length === 0}
                    style={{ width: "220px" }}
                    onUpdate:modelValue={(value: string | number) => {
                      selected = true
                      tool.value = String(value)
                      if (tool.value !== "SimpleHttp") policy.value = DeletePolicy.DeleteOnUploadSucceed
                    }}
                  >
                    {tools.value.map((name) => (
                      <UiSelectOption key={name} label={name === PLUGIN ? "插件下载候选" : name === LOCAL ? "本机迅雷" : name === "Thunder" ? "迅雷云离线" : name} value={name} />
                    ))}
                  </UiSelect>
                </div>
                <div class="ol-dialog-field">
                  {plugin.value ? <span class="ol-dialog-hint">仅下载到隔离暂存并核对完整摘要；不会转存当前目录或自动入库。</span> : local.value ? <span class="ol-dialog-hint">
                    仅打开浏览器所在设备的迅雷。保存目录和进度由迅雷管理，不提交到云盘或 OpenList 任务中心。
                  </span> : <span class="ol-dialog-hint">
                    {checking.value ? "正在检查…" : !check.value ? "检查失败" :
                      !check.value.configured ? "未配置，请先在管理台设置下载工具" :
                      check.value.connected === false ? "连接或认证失败" :
                      check.value.connected ? "已配置，连接正常" :
                      tool.value === "SimpleHttp" ? "内置工具，无需配置" : "已配置，连接状态未知"}
                    <UiButton size="sm" variant="ghost" disabled={checking.value} onClick={probe}>重新检查</UiButton>
                  </span>}
                  {!plugin.value && !local.value && check.value && <span class="ol-dialog-hint">
                    支持 {check.value.schemes.join(" / ")}{check.value.torrentOnly ? "（仅种子链接或磁力链接）" : ""}。
                    {tool.value === "Thunder" && "需在管理台配置迅雷 refresh_token。链接会提交至迅雷云盘，完成后经服务器暂存并转存。"}
                    {check.value.sharedDirectory && "下载器和服务端须能访问同一路径的暂存目录。"}
                    {!check.value.writable && "目标目录不存在、只读或不支持上传。"}
                  </span>}
                  <span class="ol-dialog-label">{local.value || plugin.value ? "链接（一次一条）" : "链接（每行一个）"}</span>
                  <UiInput
                    modelValue={urlsText.value}
                    type="textarea"
                    rows={6}
                    placeholder={"https://example.com/file.iso\nmagnet:?xt=urn:btih:..."}
                    onUpdate:modelValue={(value: string) => (urlsText.value = value)}
                  />
                </div>
                {!plugin.value && !local.value && <div class="ol-dialog-field">
                  <span class="ol-dialog-label">下载完成后</span>
                  <UiSelect
                    modelValue={policy.value}
                    size="sm"
                    style={{ width: "260px" }}
                    onUpdate:modelValue={(value: string | number) =>
                      (policy.value = Number(value) as DeletePolicy)
                    }
                  >
                    {POLICIES.filter(
                      (p) => p.value !== DeletePolicy.UploadDownloadStream || tool.value === "SimpleHttp",
                    ).map((p) => (
                      <UiSelectOption key={p.value} label={p.label} value={p.value} />
                    ))}
                  </UiSelect>
                </div>}
                {!plugin.value && !local.value && <span class="ol-dialog-hint">
                  保存目录：{props.dir}。任务在后台执行，可到管理台「任务」查看进度。
                </span>}
              </div>
            </UiDialogBody>
            <UiDialogFooter>
              <UiDialogClose asChild>
                <UiButton>取消</UiButton>
              </UiDialogClose>
              <UiButton
                variant="default"
                loading={busy.value}
                disabled={!ready.value || busy.value}
                onClick={submit}
              >
                {local.value ? "打开本机迅雷" : "提交任务"}
              </UiButton>
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
    )
  },
})
