import assert from "node:assert/strict"
import { chromium } from "playwright"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
assert.equal(new URL(BASE).hostname, "127.0.0.1")
assert.notEqual(new URL(BASE).port, "5244")
const res = await fetch(BASE+"/api/auth/login", {
  method: "POST", headers: {"Content-Type":"application/json"},
  body: JSON.stringify({username:"admin",password:ADMIN_PASS}),
})
const auth = await res.json()
assert.equal(auth.code,200)
const browser = await chromium.launch({channel:"msedge",headless:true})
try {
  for (const theme of ["dark","light"]) {
    for (const width of [390,1440]) {
      const page = await browser.newPage({locale:"en-US",viewport:{width,height:844}})
      const errors=[]
      page.on("pageerror",e=>errors.push(String(e)))
      await page.addInitScript(({token,theme})=>{
        localStorage.setItem("token",token)
        localStorage.setItem("lang","en")
        localStorage.setItem("theme-mode",theme)
      },{token:auth.data.token,theme})
      await page.goto(BASE+"/files")
      const footer=page.locator(".ol-view-footer")
      await footer.getByRole("link",{name:"Media library",exact:true}).waitFor()
      const links=await footer.locator("a").evaluateAll(els=>els.map(x=>x.getAttribute("href")))
      assert.deepEqual(links,["/media","/@manage"])
      assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true)
      await footer.getByRole("link",{name:"Media library",exact:true}).click()
      await page.waitForURL("**/media")
      await page.locator(".olm-main").waitFor()
      assert.equal(await page.locator(".olm-footer").count(),0)
      assert.equal(await page.locator("html").evaluate(el=>el.classList.contains("dark")),theme==="dark")
      assert.deepEqual(errors,[])
      await page.close()
      console.log("PASS footer navigation",theme,width)
    }
  }
} finally {await browser.close()}
