import { defineComponent, ref } from "vue"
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
  toast,
} from "~/ui"
import { fsRemoveEmptyDirectory } from "~/api/fs"

/**
 * 删除当前目录下的空子目录（递归）。
 *
 * 只删**空**目录：后端 `RemoveEmptyDirectoryAsync` 自底向上清理，遇到非空目录就停。
 * 这是「整理下载目录」最常用的收尾操作，不会碰任何文件。
 */
export default defineComponent({
  name: "RemoveEmptyDirDialog",
  props: {
    visible: { type: Boolean, required: true },
    dir: { type: String, required: true },
  },
  emits: {
    "update:visible": (_v: boolean) => true,
    done: () => true,
  },
  setup(props, { emit }) {
    const busy = ref(false)

    function close() {
      emit("update:visible", false)
    }

    async function submit() {
      busy.value = true
      try {
        const resp = await fsRemoveEmptyDirectory(props.dir)
        if (resp.code !== 200) {
          toast.error(resp.message || "操作失败")
          return
        }
        toast.success("已清理空目录")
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
          <UiDialogPopup style={{ "--ui-dialog-width": "440px" }}>
            <UiDialogHeader>
              <UiDialogTitle>删除空目录</UiDialogTitle>
            </UiDialogHeader>
            <UiDialogBody>
              <div class="ol-dialog-col">
                <UiAlert
                  type="info"
                  showIcon={true}
                  closable={false}
                  title="将递归删除此目录下所有不含文件的子目录，文件本身不受影响。"
                />
                <span class="ol-dialog-path">{props.dir}</span>
              </div>
            </UiDialogBody>
            <UiDialogFooter>
              <UiDialogClose asChild>
                <UiButton>取消</UiButton>
              </UiDialogClose>
              <UiButton variant="destructive" loading={busy.value} onClick={submit}>
                开始清理
              </UiButton>
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
    )
  },
})
