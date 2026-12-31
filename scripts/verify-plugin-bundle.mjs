// Verify the official, independently loadable plugin files adjacent to the server.
// Called in release staging for both server and desktop layouts.
import assert from "node:assert/strict"
import { readFileSync, statSync, realpathSync, lstatSync } from "node:fs"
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

