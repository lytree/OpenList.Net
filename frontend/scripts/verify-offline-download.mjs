// 仅用于隔离回归库，需先挂载 /e2e。两个下载器与服务端共享本地暂存目录。
import assert from "node:assert/strict"
import { createServer } from "node:http"
import { randomBytes, createHash } from "node:crypto"
import { readFile } from "node:fs/promises"
import { join } from "node:path"
import { setTimeout as wait } from "node:timers/promises"

const { BASE, ADMIN_PASS, MOUNT_ROOT, ARIA_RPC, TRANS_RPC, STAGING } = process.env
assert.ok(BASE?.startsWith("http://127.0.0.1:") && ADMIN_PASS && MOUNT_ROOT && STAGING && ARIA_RPC && TRANS_RPC)
let token
async function api(route, data) {
  const response = await fetch(BASE + "/api" + route, {
    method: data ? "POST" : "GET",
    headers: { "Content-Type": "application/json", Authorization: token ?? "", Connection: "close" },
    body: data ? JSON.stringify(data) : undefined,
  })
  const result = await response.json()
  assert.equal(result.code, 200, route + " " + result.message)
  return result.data
}

function encode(value) {
  if (typeof value === "number") return Buffer.from("i" + value + "e")
  if (typeof value === "string") return encode(Buffer.from(value))
  if (Buffer.isBuffer(value)) return Buffer.concat([Buffer.from(value.length + ":"), value])
  return Buffer.concat([Buffer.from("d"), ...Object.keys(value).sort().flatMap(k => [encode(k), encode(value[k])]), Buffer.from("e")])
}

const content = randomBytes(16384)
let torrent
const web = createServer((req, res) => {
  const file = req.url === "/sample.torrent" ? torrent : content
  const range = /bytes=(\d+)-(\d*)/.exec(req.headers.range ?? "")
  const start = Number(range?.[1] || 0)
  const end = Number(range?.[2] || file.length - 1)
  if (range) {
    res.statusCode = 206
    res.setHeader("Content-Range", "bytes " + start + "-" + end + "/" + file.length)
  }
  res.setHeader("Accept-Ranges", "bytes")
  res.setHeader("Content-Length", end - start + 1)
  res.end(file.subarray(start, end + 1))
})
await new Promise(resolve => web.listen(0, "127.0.0.1", resolve))
try {
  const source = "http://127.0.0.1:" + web.address().port
  torrent = encode({
    "url-list": source + "/seed.bin",
    info: { name: "seed.bin", length: content.length, "piece length": content.length,
      pieces: createHash("sha1").update(content).digest(), private: 1 },
  })
  token = (await api("/auth/login", { username: "admin", password: ADMIN_PASS })).token
  await api("/admin/setting/save", [
    { key: "aria2_uri", value: ARIA_RPC }, { key: "transmission_uri", value: TRANS_RPC },
    { key: "offline_download_temp_dir", value: STAGING },
  ])
  for (const [tool, url, name] of [["aria2", "/direct.bin", "direct.bin"], ["transmission", "/sample.torrent", "seed.bin"]]) {
    const check = await api("/fs/offline_download_check?path=/e2e&tool=" + tool)
    assert.ok(check.configured && check.connected && check.writable, JSON.stringify(check))
    const request = { tool, path: "/e2e", urls: [source + url, source + url], delete_policy: 2 }
    await Promise.all([api("/fs/add_offline_download", request), api("/fs/add_offline_download", request)])
    let detail
    for (let i = 0; i < 60; i++) {
      await wait(500)
      const rows = await api("/task/" + tool + "_down/done")
      if (!rows.length) continue
      assert.equal(rows.length, 1)
      assert.equal(rows[0].state, 2, rows[0].error)
      detail = await api("/task/offline_detail?tid=" + rows[0].id)
      if (detail.transferState === 2) break
    }
    assert.equal(detail?.transferState, 2, tool + " transfer incomplete")
    assert.ok(detail.externalId)
    assert.deepEqual(detail.files, [{ path: "/e2e/" + name, stage: "Completed" }])
    const child = await api("/task/offline_detail?tid=" + detail.transferId)
    assert.equal(child.parentId, detail.parentId)
    assert.ok((await readFile(join(MOUNT_ROOT, name))).equals(content))
    console.log("PASS", tool, "probe, duplicate submission, transfer, task detail, byte comparison")
  }
} finally {
  web.close()
  web.closeAllConnections()
}
