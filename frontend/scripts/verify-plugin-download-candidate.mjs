// Actual Edge, synthetic provider receipts only; invoked by PluginConsumerApiTests.
import assert from "node:assert/strict"
import { mkdtempSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"
const [base, taskId] = process.argv.slice(2)
const address = new URL(base)
const token = process.env.OPENLIST_PLUGIN_DOWNLOAD_EDGE_TOKEN
assert(address.hostname === "127.0.0.1" && ![5244, 8787].includes(+address.port))
assert(token && taskId, "synthetic token and task required")
const output = mkdtempSync(join(tmpdir(), "openlist-plugin-download-edge-"))
const browser = await chromium.launch({ headless: true, channel: "msedge" })
const check = (name, result) => { assert(result, name); console.log("PASS", name) }
try {
  for (let i = 0; i < 60; i++) {
    const response = await fetch(base + "/api/task/plugin_download/done", { headers: { Authorization: token } })
    const body = await response.json()
    if (body.code === 200 && body.data.some(row => row.id === taskId)) break
    if (i === 59) throw Error("synthetic task not complete")
    await new Promise(r => setTimeout(r, 100))
  }
  for (const [width, height, theme] of [[1440, 900, "light"], [1440, 900, "dark"], [390, 844, "light"], [390, 844, "dark"]]) {
    const page = await browser.newPage({ locale: "en-US", viewport: { width, height } })
    const errors = []
    page.on("pageerror", e => errors.push(String(e)))
    await page.addInitScript(({ token, theme }) => {
      localStorage.setItem("token", token); localStorage.setItem("lang", "en"); localStorage.setItem("theme-mode", theme)
    }, { token, theme })
    await page.goto(base + "/@manage/tasks?type=plugin_download&done=1")
    await page.getByRole("button", { name: "Staged candidates", exact: true }).click()
    const panel = page.getByTestId("plugin-download-candidate")
    await panel.getByText(/synthetic\.bin/).waitFor()
    check("actual verified receipt " + width + " " + theme, await panel.getByText("Verified", { exact: true }).count() === 1)
    check("staged only, no library link " + width + " " + theme, await panel.getByText(/Nothing has been copied/).count() === 1 && await panel.locator("a").count() === 0)
    check("candidate receipt within viewport " + width + " " + theme, await panel.evaluate(el => {
      const r = el.getBoundingClientRect(); return r.left >= -1 && r.right <= innerWidth + 1
    }))
    const dispatch=panel.getByTestId("plugin-business-dispatch")
    await dispatch.waitFor()
    await dispatch.getByRole("button",{name:"Review notification summary",exact:true}).click()
    await dispatch.getByRole("button",{name:"Confirm send summary",exact:true}).waitFor()
    check("reviewed provider visible "+width+" "+theme,await dispatch.getByText(/sample.offline-capabilities/).count()===1)
    await dispatch.getByRole("button",{name:"Confirm send summary",exact:true}).click()
    await dispatch.getByText("Completed",{exact:true}).waitFor()
    check("isolated notification completion "+width+" "+theme,await dispatch.getByText(/Attempts 1/).count()===1)
    await dispatch.getByRole("button",{name:"Review automation event",exact:true}).click()
    await dispatch.getByRole("button",{name:"Confirm event (proposals only)",exact:true}).click()
    await dispatch.getByText("Completed",{exact:true}).waitFor()
    check("isolated event and zero proposals "+width+" "+theme,await dispatch.getByText(/Proposals for review 0/).count()===1)
    await page.screenshot({ path: join(output, `candidate-${width}-${theme}.png`) })
    await panel.getByRole("button", { name: "Close", exact: true }).click()
    check("close discards visible receipt " + width + " " + theme, await panel.count() === 0)
    check("no JS errors " + width + " " + theme, errors.length === 0)
    await page.close()
  }
} finally {
  await browser.close()
  console.log("PLUGIN_DOWNLOAD_EDGE_ARTIFACTS", output)
}