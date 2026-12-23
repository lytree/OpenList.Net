// Windows 隔离回归。SERVER_DLL 和 ARIA_EXE 均为绝对路径，保留隔离目录供核查。
import assert from "node:assert/strict"
import { spawn, execFileSync } from "node:child_process"
import { randomBytes } from "node:crypto"
import { once } from "node:events"
import { mkdir, mkdtemp, readFile } from "node:fs/promises"
import { createServer } from "node:http"
import { join, resolve } from "node:path"
import { setTimeout as wait } from "node:timers/promises"

const { SERVER_DLL, ARIA_EXE } = process.env
assert.ok(SERVER_DLL && ARIA_EXE)
const cwd = await mkdtemp(resolve(".e2e/aria-recovery-"))
const mount = join(cwd, "mount")
await mkdir(mount)
console.log(cwd)
async function listen(server) {
  server.listen(0, "127.0.0.1")
  await once(server, "listening")
  return server.address().port
}
async function port() {
  const server = createServer()
  const p = await listen(server)
  await new Promise(done => server.close(done))
  return p
}
const rpcPort = await port()
const base = "http://127.0.0.1:" + await port()
const password = randomBytes(24).toString("hex")
const env = { ...process.env, BASE: base, ASPNETCORE_URLS: base, AdminPassword: password, ADMIN_PASS: password }
const options = { cwd, windowsHide: true, stdio: "ignore" }
const rpc = "http://127.0.0.1:" + rpcPort + "/jsonrpc"
const bytes = randomBytes(262144)
const web = createServer((req, res) => {
  let pos = Number(/bytes=(\d+)/.exec(req.headers.range)?.[1] ?? 0)
  if (pos) {
    res.statusCode = 206
    res.setHeader("Content-Range", "bytes " + pos + "-" + (bytes.length - 1) + "/" + bytes.length)
  }
  res.setHeader("Content-Length", bytes.length - pos)
  const timer = setInterval(() => {
    res.write(bytes.subarray(pos, pos + 4096))
    pos += 4096
    if (pos >= bytes.length) res.end()
  }, 100)
  res.on("close", () => clearInterval(timer))
})
const source = "http://127.0.0.1:" + await listen(web)
let token, server, aria
async function api(route, data) {
  const r = await (await fetch(base + "/api" + route, {
    headers: { Authorization: token ?? "", "Content-Type": "application/json", Connection: "close" },
    method: data ? "POST" : "GET", body: JSON.stringify(data),
  })).json()
  assert.equal(r.code, 200, route + " " + r.message)
  return r.data
}
async function call(method, gid) {
  const r = await (await fetch(rpc, { method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: "test", method: "aria2." + method, params: [gid] }) })).json()
  assert.ok(!r.error, method)
  return r.result
}
async function until(label, check) {
  for (let i = 0; i < 120; i++) {
    const result = await check()
    if (result) return result
    await wait(250)
  }
  throw Error("timeout: " + label)
}
async function stop(child) {
  if (!child?.pid || child.exitCode !== null || child.signalCode !== null) return
  const done = once(child, "exit")
  child.kill("SIGKILL")
  await done
}
async function start() {
  server = spawn("dotnet", [SERVER_DLL], { ...options, env })
  await until("server", async () => {
    assert.equal(server.exitCode, null)
    return fetch(base + "/ping").then(r => r.ok).catch(() => false)
  })
  token = (await api("/auth/login", { username: "admin", password })).token
}
const detail = id => api("/task/offline_detail?tid=" + id)
async function submit(name) {
  await api("/fs/add_offline_download", { path: "/e2e", urls: [source + "/" + name], tool: "aria2", delete_policy: 2 })
  return until("downloading", async () => {
    const row = (await api("/task/aria2_down/undone"))[0]
    if (!row) return
    const d = await detail(row.id)
    if (d.externalId && Number((await call("tellStatus", d.externalId)).completedLength) > 0) return d
  })
}
try {
  aria = spawn(ARIA_EXE, ["--no-conf", "--enable-rpc", "--rpc-listen-all=false", "--rpc-listen-port=" + rpcPort,
    "--enable-dht=false", "--enable-dht6=false", "--no-proxy=127.0.0.1"], options)
  await start()
  execFileSync(process.execPath, ["frontend/scripts/fixtures/setup.mjs", "mount", "/e2e", mount], { env })
  await api("/admin/setting/save", [{ key: "aria2_uri", value: rpc }, { key: "offline_download_temp_dir", value: join(cwd, "temp") }])
  const d = await submit("resume.bin")
  await call("pause", d.externalId)
  await until("paused", async () => (await call("tellStatus", d.externalId)).status === "paused")
  await stop(server)
  await call("unpause", d.externalId)
  await start()
  await until("transfer", async () => (await detail(d.parentId)).transferState === 2)
  assert.equal((await detail(d.parentId)).externalId, d.externalId)
  assert.deepEqual(await readFile(join(mount, "resume.bin")), bytes)
  console.log("PASS pause, resume, server restart, same GID, byte comparison")
  const c = await submit("cancel.bin")
  await api("/task/aria2_down/cancel?tid=" + c.parentId, {})
  await until("removed", async () => (await call("tellStatus", c.externalId)).status === "removed")
  await until("canceled", async () => (await detail(c.parentId)).downloadState === 5)
  assert.ok(!(await detail(c.parentId)).transferId)
  console.log("PASS cancel, no transfer")
} finally {
  web.close()
  web.closeAllConnections()
  await Promise.all([stop(server), stop(aria)])
}
