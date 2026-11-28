import fs from "node:fs"
import path from "node:path"
import { defineConfig } from "vite"
import vueJsx from "vue-jsx/vite"
import ElementPlus from "unplugin-element-plus/vite"

const srcDir = path.resolve(import.meta.dirname, "src")

/**
 * 代理守卫：dev 的源码根是 `src/`，所以**站点的 URL 空间就等于源码目录**——
 * `src/api/config.ts` 的 dev URL 是 `/api/config.ts`，`src/p/x.ts` 就是 `/p/x.ts`。
 * 这跟下面几个后端代理前缀（`/api` `/d` `/p` `/ad` `/ap` `/ae`）在同一层命名空间里，
 * 会撞车：代理把模块请求转给后端，后端 SPA fallback 回 index.html，
 * 浏览器就报 `Failed to load module script ... MIME type of "text/html"`（整页白屏）。
 *
 * 所以每个代理前先问一句：这个路径在源码根里真的有文件吗？有就交回 vite 自己处理
 *（返回字符串 = 沿用该 URL 并 `next()`，不走代理）；没有才是真正的后端接口。
 */
function serveFromSource(req: { url?: string }) {
  const raw = req.url || ""
  try {
    const abs = path.resolve(srcDir, "." + decodeURIComponent(raw.split("?")[0]))
    if (!abs.startsWith(srcDir + path.sep)) return undefined
    if (fs.statSync(abs).isFile()) return raw
  } catch {
    // 源码里没有这个文件 → 是后端接口，继续代理
  }
  return undefined
}

// 所有后端路由共用一个代理配置：目标地址可被 DEV_PROXY_TARGET 覆盖。
const proxyTo = () => ({
  target: process.env.DEV_PROXY_TARGET || "http://localhost:5244",
  changeOrigin: true,
  bypass: serveFromSource,
})

// 前端基线：Vue 3 + TSX（vue-jsx），**VDOM 优先**。
// 默认全量 VDOM 编译，不含 Vapor 运行时特技，插件生态（pinia/router/query）完全兼容。
//
// 若后续需要为性能敏感区域启用 Vapor 叶子（.vapor.tsx），按以下三步打开
//（已在 vue 3.6.0-rc.12 实测，结论见 docs/unified-media-product-plan.md 第 3 节）：
//   1) 解开下方 vue alias（Vapor 运行时只存在于 with-vapor 构建）
//   2) main.tsx 中 createApp(App).use(vaporInteropPlugin)
//   3) 目标文件命名为 *.vapor.tsx
export default defineConfig(() => {
  return {
    // 源码根是 `src/`（入口 html 也就是 `src/index.html`），**构建产物直接落在
    // `frontend/` 根**：`index.html` + `assets/` + `public/` 的副本与源码同级，
    // 不再有 `frontend/dist/` 这一层。这样发布包里就是 `frontend/index.html`，
    // 后端 `DistDir` 指到 `frontend` 即可，包内少一层无意义的目录。
    //
    // 代价是产物与源码混在一个目录里，所以：
    //   · `emptyOutDir` 必须是 false（父目录里全是源码，清空就没了）；
    //   · 每次构建前先跑 `scripts/clean-out.mjs` 删掉上一次的产物（否则旧 hash 的
    //     assets 会一直堆着，打包体积只增不减）。
    root: "src",
    publicDir: "../public",
    // root 挪进 src/ 后，envDir 默认也跟着变成 src/ —— .env 一直是在 frontend/ 放的，
    // 这里显式改回来，免得以后加 .env 时静默读不到。
    envDir: "..",
    build: {
      outDir: "..",
      emptyOutDir: false,
      assetsDir: "assets",
    },
    resolve: {
      alias: [
        // { find: /^vue$/, replacement: "vue/dist/vue.runtime-with-vapor.esm-browser.prod.js" },
        { find: /^~/, replacement: path.resolve(import.meta.dirname, "src") },
      ],
    },
    plugins: [
      vueJsx({
        vapor: false,
      }),
      // 按需样式：对源码里的 `import { ElXxx } from "element-plus"` 自动补
      // `element-plus/es/components/xxx/style/css`，取代全量 dist/index.css。
      // ElMessage / ElMessageBox 同样按导入位置注入，弹层样式不会丢。
      ElementPlus({}),
    ],
    server: {
      host: "0.0.0.0",
      port: 5173,
      proxy: {
        // /api 之外，/d /p /ad /ap /ae 是后端的签名下载路由（SignEndpoints），
        // 不代理的话 dev 下点「下载」会落进 SPA fallback 返回 index.html。
        // 每个条目都带 `bypass: serveFromSource`，见文件顶部的说明——否则 `/api/*.ts`
        // 这类**源码模块**会被代理抢走，前端直接白屏。
        "/api": proxyTo(),
        "/d": proxyTo(),
        "/p": proxyTo(),
        "/ad": proxyTo(),
        "/ap": proxyTo(),
        "/ae": proxyTo(),
      },
    },
  }
})
