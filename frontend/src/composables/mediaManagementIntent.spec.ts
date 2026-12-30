import { describe, expect, it } from "vitest"
import { clearMediaManagement, consumeMediaManagement, eligibleMediaLibraries, stageMediaManagement } from "./mediaManagementIntent"
import type { MediaLibrary } from "~/api/media"
const lib = (id: number,path: string) => ({ id, path } as MediaLibrary)
describe("media management handoff", () => {
  it("only consumes a navigation intent once; clear discards it", () => {
    const intent = { kind:"import" as const, paths:["/test/a.mp4"], returnTo:"/files?path=/test" }
    stageMediaManagement(intent)
    expect(consumeMediaManagement()).toEqual(intent)
    expect(consumeMediaManagement()).toBeUndefined()
    stageMediaManagement(intent)
    clearMediaManagement()
    expect(consumeMediaManagement()).toBeUndefined()
  })
  it("matches path segments, root and nested candidates without guessing one", () => {
    const libs=[lib(1,"/video"),lib(2,"/video2"),lib(3,"/video/series"),lib(4,"/")]
    expect(eligibleMediaLibraries(libs,["/video/series/x.mp4"]).map(x=>x.id)).toEqual([1,3,4])
    expect(eligibleMediaLibraries(libs,["/video2/a.mp4"]).map(x=>x.id)).toEqual([2,4])
  })
})
