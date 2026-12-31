// Verify the official, independently loadable plugin files adjacent to the server.
// Called in release staging for both server and desktop layouts.
import assert from "node:assert/strict"
import { readFileSync, statSync, realpathSync, lstatSync, existsSync } from "node:fs"
import { resolve, join, dirname, relative, isAbsolute } from "node:path"

const [directory] = process.argv.slice(2)
assert(directory, "Usage: node scripts/verify-plugin-bundle.mjs <server-directory>")
const root = realpathSync(resolve(directory))
const packages = [
  ["readonly-storage", "official.readonly-storage", "OpenList.Plugin.Official.ReadOnlyStorage.dll"],
  ["offline-scraper", "official.offline-scraper", "OpenList.Plugin.Official.OfflineScraper.dll"],
]
for (const [folder, id, dll] of packages) {
  const dir = join(root, "plugins", "official", folder)
  const manifest = join(dir, "plugin.json")
  const assembly = join(dir, dll)
  for (const file of [manifest, assembly]) {
    assert(lstatSync(file).isFile() && !lstatSync(file).isSymbolicLink(), "Plugin entry is not an independent file: " + file)
    const rel = relative(root, realpathSync(file))
    assert(!isAbsolute(rel) && !rel.startsWith(".."), "Plugin entry escaped published server directory")
    assert(statSync(file).size > 0, "Empty plugin entry: " + file)
  }
  const value = JSON.parse(readFileSync(manifest, "utf8"))
  assert.equal(value.id, id)
  assert.equal(value.entryAssembly, dll)
  const bytes = readFileSync(assembly)
  assert.equal(bytes.subarray(0, 2).toString("ascii"), "MZ", "Expected managed PE DLL: " + assembly)
  console.log("PASS independent official package", id, value.version, bytes.length)
}


const sample = join(root, "plugin-samples", "offline-capabilities")
const sampleManifest = join(sample, "plugin.json")
const sampleDll = join(sample, "OpenList.Plugin.Sample.OfflineCapabilities.dll")
const sampleZip = join(root, "plugin-samples", "offline-capabilities.zip")
for (const file of [sampleManifest, sampleDll, sampleZip]) {
  assert(lstatSync(file).isFile() && !lstatSync(file).isSymbolicLink(), "Invalid optional sample file: " + file)
  assert(statSync(file).size > 0, "Empty optional sample file: " + file)
  const rel = relative(root, realpathSync(file))
  assert(!isAbsolute(rel) && !rel.startsWith(".."), "Sample escaped bundle directory")
}
const sampleValue = JSON.parse(readFileSync(sampleManifest, "utf8"))
assert.equal(sampleValue.id, "sample.offline-capabilities")
assert.equal(sampleValue.entryAssembly, "OpenList.Plugin.Sample.OfflineCapabilities.dll")
assert.deepEqual(sampleValue.capabilities.map(c => c.type).sort(), ["download", "event", "notification", "preview", "subtitle"])
assert.equal(readFileSync(sampleDll).subarray(0, 2).toString("ascii"), "MZ")
assert.equal(readFileSync(sampleZip).subarray(0, 2).toString("ascii"), "PK")
assert(!existsSync(join(root, "plugins", "samples")), "Optional sample must not be auto-discovered by the host")
console.log("PASS optional independent sample ZIP (five capabilities, not preinstalled)", sampleValue.id)