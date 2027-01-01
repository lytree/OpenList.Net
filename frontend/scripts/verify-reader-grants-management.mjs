import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [url,item,library,user,unit,file]=process.argv.slice(2),base=new URL(url)
const token=process.env.OPENLIST_GRAPH_GRANT_UI_TOKEN
assert(base.hostname==="127.0.0.1"&&![5244,8787].includes(+base.port)&&token)
const path=base.origin+"/api/media/manage/resource-graph/reader-grants"
const out=mkdtempSync(join(tmpdir(),"openlist-reader-grants-ui-")),checks=[]
function check(name,good){assert(good,name);checks.push(name);console.log("PASS",name)}
async function rows(){const r=await fetch(path+"?libraryId="+library,{headers:{Authorization:token}});const j=await r.json();assert.equal(j.code,200);return j.data}
let success=false
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
   const p=await browser.newPage({locale:"en-US",viewport:{width,height}})
   const errors=[],requests=[]
   p.on("pageerror",e=>errors.push(String(e)));p.on("request",r=>requests.push(r.url()))
   await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
   await p.goto(base.origin+"/@manage/media-items")
   try{await p.getByRole("button",{name:"Reader permissions",exact:true}).waitFor({timeout:20000})}catch(e){await p.screenshot({path:join(out,"load-debug.png")});console.error("UI state",p.url(),(await p.locator("body").innerText()).slice(0,1200),errors);throw e}
   await p.getByRole("button",{name:"Reader permissions",exact:true}).click()
   const picker=p.getByRole("dialog",{name:"Choose a confirmed work"})
   await picker.getByRole("combobox").click()
   await p.getByRole("option",{name:"Synthetic work (#"+item+")",exact:true}).click()
   await picker.getByRole("button",{name:"Open permissions",exact:true}).click()
   const dialog=p.getByRole("dialog",{name:"Resource and work associations"}),panel=dialog.locator("[data-reader-grants]")
   await panel.waitFor()
   check("no account fetch before explicit library "+width+" "+theme,!requests.some(x=>x.includes("/admin/user/list")))
   async function select(slot,label){await panel.locator("[data-reader-"+slot+"]").getByRole("combobox").click();await p.getByRole("option",{name:label,exact:true}).click()}
   await select("library","QA target A")
   await panel.locator("[data-reader-account]").waitFor()
   check("explicit account required "+width+" "+theme,await panel.getByRole("button",{name:"Grant selected scope"}).isDisabled())
   await p.screenshot({path:join(out,"grants-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
   check("no horizontal overflow "+width+" "+theme,await dialog.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
   check("footer does not overlap scroll body "+width+" "+theme,await dialog.evaluate(el=>{const b=el.querySelector(":scope > .ui-dialog__body").getBoundingClientRect(),f=el.querySelector(":scope > .ui-dialog__footer").getBoundingClientRect();return b.bottom<=f.top+1&&[...el.querySelectorAll(":scope > .ui-dialog__footer button")].every(x=>{const r=x.getBoundingClientRect();return r.left>=f.left-1&&r.right<=f.right+1})}))
   if(width===1440&&theme==="light"){
      for(const name of ["Library","Work","Playback unit","Source file"]){
        await select("account","grant-reader-qa (#"+user+")")
        await select("scope",name)
        if(name==="Playback unit"||name==="Source file")await select("unit",unit)
        if(name==="Source file")await select("file","/test/qa/one.mp4")
        await panel.getByRole("button",{name:"Grant selected scope"}).click()
        const confirmation=p.getByRole("alertdialog",{name:"Confirm explicit reader grant"})
        await confirmation.waitFor()
        const observed=[]
        if(name==="Source file"){
          const lost=async route=>{if(route.request().method()!=="POST"){await route.continue();return};observed.push(route.request().postDataJSON());const response=await route.fetch();assert.equal((await response.json()).code,200);await route.abort("failed")}
          await p.route("**/reader-grants",lost)
          await confirmation.getByRole("button",{name:"Confirm",exact:true}).click()
          const retry=panel.getByRole("button",{name:"Retry same permission request"})
          await retry.waitFor()
          await panel.getByText("Response uncertain. Retry the same request only.",{exact:true}).waitFor()
          check("actual unknown source grant committed",(await rows()).some(x=>x.fileId===+file&&x.allowed))
          check("parent close locked while uncertain",await dialog.getByRole("button",{name:"Close",exact:true}).isDisabled())
          await p.unroute("**/reader-grants",lost)
          await p.route("**/reader-grants",async route=>{if(route.request().method()==="POST")observed.push(route.request().postDataJSON());await route.continue()})
          await retry.click()
          await panel.getByText("Permission change recorded.",{exact:true}).waitFor()
          check("exact request and revision replay",observed.length===2&&JSON.stringify(observed[0])===JSON.stringify(observed[1]))
          await p.unroute("**/reader-grants")
        }else{
          await confirmation.getByRole("button",{name:"Confirm",exact:true}).click()
          await panel.getByText("Permission change recorded.",{exact:true}).waitFor()
        }
        await panel.locator("[data-reader-account]").waitFor()
      }
      const granted=await rows()
      check("four exact layered grants no extra anonymous",granted.length===4&&granted.every(x=>x.userId===+user&&x.allowed&&x.revision===1))
      await p.screenshot({path:join(out,"all-granted.png"),fullPage:true,animations:"disabled"})
      await panel.getByRole("button",{name:/Revoke .*one\.mp4/}).click()
      await p.getByRole("alertdialog",{name:"Confirm reader revocation"}).getByRole("button",{name:"Confirm",exact:true}).click()
      await panel.getByText("Revoked",{exact:true}).waitFor()
      check("source revocation retained without expanding other grants",(await rows()).filter(x=>x.fileId===+file&&!x.allowed&&x.revision===2).length===1)
      await p.screenshot({path:join(out,"revoked.png"),fullPage:true,animations:"disabled"})
   }else{
     await panel.getByText("Revoked",{exact:true}).waitFor()
     check("retained revoked history "+width+" "+theme,await panel.getByText("Revoked",{exact:true}).count()===1)
   }
   check("no runtime errors "+width+" "+theme,errors.length===0)
   await p.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2));console.log("GRAPH_GRANT_UI_EDGE_ARTIFACTS",out)}
