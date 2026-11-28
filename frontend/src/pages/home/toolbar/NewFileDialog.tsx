import { defineComponent, ref, watch } from "vue"
import {
  UiButton,
  UiCheckbox,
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
  toast,
} from "~/ui"
import { fsPutFile } from "~/api/fs"
import { pathJoin } from "~/utils/path"

/**
 * 新建空文件。
 *
 * 走 `PUT /fs/put`（与上传同一条通道），文件名为空体 + `File-Path` 头。
 * 这个接口本来就是「流式写文件」，零字节写即创建空文件；因此不需要后端加端点。
 *
 * 权限：`/fs/put` 要求 `CanWriteContent` + meta 写入校验，只读目录会 403，
 * 与「新建文件夹」的报错口径一致。
 */
export default defineComponent({
  name: "NewFileDialog",
  props: {
    visible: { type: Boolean, required: true },
    dir: { type: String, required: true },
    password: { type: String, default: "" },
  },
  emits: {
    "update:visible": (_v: boolean) => true,
    saved: () => true,
  },
  setup(props, { emit }) {
    const name = ref("")
    const overwrite = ref(false)
    const saving = ref(false)

    // 每次打开都重置：上一次输入的文件名留在这里只会让人误创建。
    watch(
      () => props.visible,
      (open) => {
        if (open) {
          name.value = ""
          overwrite.value = false
        }
      },
    )

    function close() {
      emit("update:visible", false)
    }

    async function submit() {
      const trimmed = name.value.trim()
      if (!trimmed) {
        toast.warning("请输入文件名")
        return
      }
      if (trimmed.includes("/") || trimmed.includes("\\")) {
        toast.warning("文件名不能包含路径分隔符")
        return
      }
      saving.value = true
      try {
        const resp = await fsPutFile(
          pathJoin(props.dir, trimmed),
          props.password,
          overwrite.value,
        )
        if (resp.code !== 200) {
          toast.error(resp.message || "创建失败")
          return
        }
        toast.success("已创建")
        emit("saved")
        close()
      } finally {
        saving.value = false
      }
    }

    // 弹窗是「零件」拼的：Root 管状态、Portal 决定去哪、Popup 才是那张卡片。
    // 调用方仍然只写 `visible` / `onUpdate:visible`，页面代码不用跟着改。
    return () => (
      <UiDialog
        open={props.visible}
        onOpenChange={(open: boolean) => emit("update:visible", open)}
      >
        <UiDialogPortal>
          <UiDialogBackdrop />
          <UiDialogPopup
            style={{ "--ui-dialog-width": "420px" }}
            onKeydown={(event: KeyboardEvent) => {
              if (event.key === "Enter" && !event.isComposing) void submit()
            }}
          >
            <UiDialogHeader>
              <UiDialogTitle>新建文件</UiDialogTitle>
            </UiDialogHeader>
            <UiDialogBody>
              <div class="ol-dialog-col">
                <UiInput
                  modelValue={name.value}
                  placeholder="文件名（含扩展名，如 notes.md）"
                  data-autofocus=""
                  onUpdate:modelValue={(value: string) => (name.value = value)}
                />
                <UiCheckbox
                  modelValue={overwrite.value}
                  onUpdate:modelValue={(value: string | number | boolean) =>
                    (overwrite.value = Boolean(value))
                  }
                >
                  覆盖同名文件
                </UiCheckbox>
              </div>
            </UiDialogBody>
            <UiDialogFooter>
              <UiDialogClose asChild>
                <UiButton>取消</UiButton>
              </UiDialogClose>
              <UiButton variant="default" loading={saving.value} onClick={submit}>
                创建
              </UiButton>
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
    )
  },
})
