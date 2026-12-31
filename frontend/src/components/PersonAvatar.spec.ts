import { mount } from "@vue/test-utils"
import { describe, expect, it, vi } from "vitest"
import PersonAvatar from "./PersonAvatar"
vi.mock("~/api/media",()=>({mediaPersonImageLink:(id:number)=>"/api/media/persons/"+id+"/image"}))
describe("person artwork availability",()=>{
  it("explicit protected false overrides any legacy path",()=>{
    const w=mount(PersonAvatar,{props:{personId:1,name:"Alice",profilePath:"https://example.invalid/photo.jpg",profileAvailable:false}})
    expect(w.find("img").exists()).toBe(false)
    expect(w.text()).toBe("A")
    w.unmount()
  })
  it("renders only the id route for a protected true hint and falls back on failure",async()=>{
    const w=mount(PersonAvatar,{props:{personId:2,name:"Bob",profileAvailable:true,compact:true}})
    expect(w.get("img").attributes("src")).toBe("/api/media/persons/2/image")
    await w.get("img").trigger("error")
    expect(w.find("img").exists()).toBe(false)
    expect(w.text()).toBe("B")
    await w.setProps({personId:3,name:"Chris"})
    expect(w.get("img").attributes("src")).toBe("/api/media/persons/3/image")
    w.unmount()
  })
  it("preserves legacy path hint and normal sizing when availability is absent",()=>{
    const w=mount(PersonAvatar,{props:{personId:4,name:"Dave",profilePath:"/test/portrait.png",large:true}})
    expect(w.get(".ol-media-avatar").classes()).toContain("is-lg")
    expect(w.get("img").attributes("src")).toBe("/api/media/persons/4/image")
    w.unmount()
  })
})
