import { expect, it, vi } from "vitest"
import { localResume } from "./localResume"
it("isolates identity, path and replacements and rejects near-end resume", () => {
  const file = {size:44, modified:"2026-01-01"}
  const entry = localResume("guest","/x/a",file)
  entry.save(1122,1800)
  expect(entry.read()).toBe(1122)
  expect(localResume("admin","/x/a",file).read()).toBe(0)
  expect(localResume("guest","/y/a",file).read()).toBe(0)
  expect(localResume("guest","/x/a",{...file,size:45}).read()).toBe(0)
  expect(localResume("guest","/x/a",{...file,modified:"2026-01-02"}).read()).toBe(0)
  entry.save(1790,1800)
  expect(entry.read()).toBe(0)
  vi.stubGlobal("localStorage",undefined)
  try { entry.save(1122,1800); expect(entry.read()).toBe(0); entry.clear() }
  finally { vi.unstubAllGlobals() }
})
