import { describe, expect, it } from "vitest"
import type { MediaAssociationLink as Link } from "~/api/media/association"
import { associationAction, collectAssociations, currentAssociation } from "./mediaAssociationChoices"
const a: Link = { libraryId:1,itemId:2,fileId:3,path:"/fixture/a.mp4",title:"Work A",revision:4,hidden:false,missing:false }
const b: Link = { ...a,libraryId:5,itemId:6,fileId:7,title:"Work B",revision:8,hidden:true }

describe("existing file association choices", () => {
  it("retains both exact previously returned library rows on one path, without adding other paths", () => {
    const groups = collectAssociations([a.path], [b, a, {...a}, {...a,path:"/fixture/other.mp4"}])
    expect(groups.get(a.path)).toEqual([a,b])
    expect(groups.has("/fixture/other.mp4")).toBe(false)
  })
  it("keeps the single visible/hidden actions and existing display-permission boundary", () => {
    expect(collectAssociations([a.path],[a]).get(a.path)).toEqual([a])
    expect(associationAction(a,"open",false)).toBe("open")
    expect(associationAction(b,"open",true)).toBe("display")
    expect(associationAction(b,"open",false)).toBeNull()
    expect(associationAction(a,"display",true)).toBe("display")
    expect(associationAction(a,"display",false)).toBeNull()
  })
  it("selects exactly the chosen row and rejects a changed revision or inconsistent duplicate", () => {
    const groups = collectAssociations([a.path],[a,b])
    expect(currentAssociation(groups.get(a.path)!,b)).toBe(b)
    expect(currentAssociation([a,{...b,revision:9}],b)).toBeUndefined()
    expect(collectAssociations([a.path],[a,b,{...b,revision:9}]).get(a.path)).toEqual([a])
  })
})