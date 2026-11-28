import { defineComponent, reactive, ref, onMounted } from "vue"
import { UiAlert, UiButton, UiCard, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiForm, UiFormField, UiIcon, UiInput, UiSwitch, UiTag, confirm, toast } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Delete, Edit, Plus, Refresh } from "@element-plus/icons-vue"
import { deleteMeta, listMetas, saveMeta } from "~/api/admin"
import type { Meta } from "~/api/types"
import { t } from "~/i18n"

/**
 * 路径元数据（M2）。
 *
 * 一个 Meta = 一条路径上的三类规则：密码、隐藏、readme/header，
 * 每类各带一个 `*_sub`（是否对子目录生效）。
 *
 * 后端 `POST /admin/meta/save` 按 `Id` 分派 create/update，且 update 是整体覆盖，
 * 所以这里每次提交都带全字段（含各 sub 开关），避免把未显示的规则清成默认值。
 */

interface MetaForm {
  id: number
  path: string
  password: string
  pSub: boolean
  hide: string
  hSub: boolean
  readme: string
  rSub: boolean
  header: string
  headerSub: boolean
}

function emptyForm(): MetaForm {
  return {
    id: 0,
    path: "/",
    password: "",
    pSub: false,
    hide: "",
    hSub: false,
    readme: "",
    rSub: false,
    header: "",
    headerSub: false,
  }
}

function toForm(meta: Meta): MetaForm {
  return {
    id: meta.id,
    path: meta.path,
    password: meta.password ?? "",
    pSub: meta.p_sub,
    hide: meta.hide ?? "",
    hSub: meta.h_sub,
    readme: meta.readme ?? "",
    rSub: meta.r_sub,
    header: meta.header ?? "",
    headerSub: meta.header_sub,
  }
}

export default defineComponent({
  name: "MetasPage",
  setup() {
    const rows = ref<Meta[]>([])
    const loading = ref(false)
    const error = ref("")

    const dialogVisible = ref(false)
    const saving = ref(false)
    const form = reactive<MetaForm>(emptyForm())

    async function load() {
      loading.value = true
      error.value = ""
      const resp = await listMetas()
      loading.value = false
      if (resp.code !== 200) {
        error.value = resp.message
        return
      }
      rows.value = resp.data.content
    }

    onMounted(() => {
      void load()
    })

    function openCreate() {
      Object.assign(form, emptyForm())
      dialogVisible.value = true
    }

    function openEdit(row: Meta) {
      Object.assign(form, toForm(row))
      dialogVisible.value = true
    }

    async function onSave() {
      if (!form.path.trim()) {
        toast.warning(t("global.empty_input"))
        return
      }
      const payload: Meta = {
        id: form.id,
        path: form.path,
        password: form.password || null,
        p_sub: form.pSub,
        // hide 必须给字符串：旧库该列是 INTEGER NOT NULL，null 会被后端拒绝（500）
        hide: form.hide,
        h_sub: form.hSub,
        readme: form.readme || null,
        r_sub: form.rSub,
        header: form.header || null,
        header_sub: form.headerSub,
      }
      saving.value = true
      const resp = await saveMeta(payload)
      saving.value = false
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t(form.id ? "global.update_success" : "global.save_success"))
      dialogVisible.value = false
      await load()
    }

    async function onDelete(row: Meta) {
      const ok = await confirm({
        title: t("global.delete"),
        description: t("global.delete_confirm", { name: row.path }),
        danger: true,
        confirmText: t("global.delete"),
        cancelText: t("global.cancel"),
      })
      if (!ok) return
      const resp = await deleteMeta(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("global.delete_success"))
      await load()
    }

    /** 一行「开关 + 说明」的通用渲染，避免 7 个 sub 开关重复抄写。 */
    function SubSwitch(props: {
      modelValue: boolean
      onUpdate: (v: boolean) => void
      label: string
    }) {
      return (
        <div class="ol-sub-switch">
          <UiSwitch
            modelValue={props.modelValue}
            size="sm"
            onUpdate:modelValue={(v: string | number | boolean) => props.onUpdate(Boolean(v))}
          />
          <span class="ol-field-help">{props.label}</span>
        </div>
      )
    }

    return () => (
      <div class="ol-manage-page">
        <UiCard shadow="never">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("manage.sidemenu.metas")}</h2>
            <div class="ol-manage-actions">
              <UiButton size="small" loading={loading.value} onClick={load}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("global.refresh")}
              </UiButton>
              <UiButton size="small" type="primary" onClick={openCreate}>
                <UiIcon>
                  <Plus />
                </UiIcon>
                {t("global.add")}
              </UiButton>
            </div>
          </div>

          <UiAlert
            type="info"
            showIcon={true}
            closable={false}
            title={t("metas.tips")}
            class="ol-manage-tip"
          />

          {error.value && (
            <UiAlert type="error" showIcon={true} title={error.value} closable={false} />
          )}

          <VexTable data={rows.value} size="small" style={{ width: "100%" }}>
            <VexColumn label={t("metas.path")} prop="path" minWidth={180}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return <span class="ol-mono">{r.path}</span>
                },
              }}
            </VexColumn>
            <VexColumn label={t("metas.password")} width={110}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return r.password ? (
                    <UiTag size="small" type="warning">
                      {r.p_sub ? t("metas.sub_mark") : "•••"}
                    </UiTag>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("metas.hide")} minWidth={140} showOverflowTooltip={true}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return r.hide ? (
                    <span class="ol-mono">{r.hide.replace(/\n/g, " · ")}</span>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("metas.readme")} width={100}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return r.readme ? (
                    <UiTag size="small" type="info">
                      {r.r_sub ? t("metas.sub_mark") : "ON"}
                    </UiTag>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("metas.header")} width={100}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return r.header ? (
                    <UiTag size="small" type="info">
                      {r.header_sub ? t("metas.sub_mark") : "ON"}
                    </UiTag>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("global.operations")} width={170} align="center">
              {{
                default: ({ row }) => {
                  const r = row as unknown as Meta
                  return (
                    <div class="ol-manage-row-ops">
                      <UiButton size="small" text={true} type="primary" onClick={() => openEdit(r)}>
                        <UiIcon>
                          <Edit />
                        </UiIcon>
                        {t("global.edit")}
                      </UiButton>
                      <UiButton size="small" text={true} type="danger" onClick={() => onDelete(r)}>
                        <UiIcon>
                          <Delete />
                        </UiIcon>
                        {t("global.delete")}
                      </UiButton>
                    </div>
                  )
                },
              }}
            </VexColumn>
          </VexTable>
        </UiCard>

        <UiDialog
          open={dialogVisible.value}
          onOpenChange={(open: boolean) => (dialogVisible.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup
              style={{ "--ui-dialog-width": "720px" }}
              onKeydown={(event: KeyboardEvent) => {
                if (event.key === "Enter" && !event.isComposing) void onSave()
              }}
            >
              <UiDialogHeader>
                <UiDialogTitle>{t(form.id ? "global.edit" : "global.add")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <UiForm labelWidth="170px">
                  <UiFormField label={t("metas.path")} required={true}>
                    <UiInput
                      modelValue={form.path}
                      placeholder="/foo"
                      data-autofocus=""
                      onUpdate:modelValue={(v: string) => (form.path = v)}
                    />
                  </UiFormField>

                  <h4 class="ol-manage-section">{t("metas.section_password")}</h4>
                  <UiFormField label={t("metas.password")}>
                    <div class="ol-field-col">
                      <UiInput
                        type="password"
                        showPassword={true}
                        modelValue={form.password}
                        onUpdate:modelValue={(v: string) => (form.password = v)}
                      />
                      <SubSwitch
                        modelValue={form.pSub}
                        onUpdate={(v) => (form.pSub = v)}
                        label={t("metas.apply_sub")}
                      />
                    </div>
                  </UiFormField>

                  <h4 class="ol-manage-section">{t("metas.section_view")}</h4>
                  <UiFormField label={t("metas.hide")}>
                    <div class="ol-field-col">
                      <UiInput
                        type="textarea"
                        rows={3}
                        modelValue={form.hide}
                        placeholder={t("metas.hide_help")}
                        onUpdate:modelValue={(v: string) => (form.hide = v)}
                      />
                      <SubSwitch
                        modelValue={form.hSub}
                        onUpdate={(v) => (form.hSub = v)}
                        label={t("metas.apply_sub")}
                      />
                    </div>
                  </UiFormField>
                  <UiFormField label={t("metas.readme")}>
                    <div class="ol-field-col">
                      <UiInput
                        modelValue={form.readme}
                        placeholder={t("metas.readme_help")}
                        onUpdate:modelValue={(v: string) => (form.readme = v)}
                      />
                      <SubSwitch
                        modelValue={form.rSub}
                        onUpdate={(v) => (form.rSub = v)}
                        label={t("metas.apply_sub")}
                      />
                    </div>
                  </UiFormField>
                  <UiFormField label={t("metas.header")}>
                    <div class="ol-field-col">
                      <UiInput
                        modelValue={form.header}
                        placeholder={t("metas.header_help")}
                        onUpdate:modelValue={(v: string) => (form.header = v)}
                      />
                      <SubSwitch
                        modelValue={form.headerSub}
                        onUpdate={(v) => (form.headerSub = v)}
                        label={t("metas.apply_sub")}
                      />
                    </div>
                  </UiFormField>
                </UiForm>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton variant="default" loading={saving.value} onClick={onSave}>
                  {t("global.save")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
