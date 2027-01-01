// Real Edge with an isolated, restarted synthetic task and no resource writes.
import assert from 'node:assert/strict'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright'
const [base,taskId]=process.argv.slice(2), token=process.env.OPENLIST_PLUGIN_LANDING_EDGE_TOKEN
const addr=new URL(base); assert(addr.hostname==='127.0.0.1'&&![5244,8787].includes(+addr.port)&&token&&taskId)
const output=mkdtempSync(join(tmpdir(),'openlist-plugin-landing-edge-'))
const browser=await chromium.launch({channel:'msedge',headless:true})
const ck=(label,value)=>{assert(value,label); console.log('PASS',label)}
try{
  for(const [w,h,theme] of [[1440,900,'light'],[1440,900,'dark'],[390,844,'light'],[390,844,'dark']]){
    const page=await browser.newPage({locale:'en-US',viewport:{width:w,height:h}}), errors=[]
    page.on('pageerror',e=>errors.push(String(e)))
    await page.addInitScript(({token,theme})=>{localStorage.setItem('token',token);localStorage.setItem('lang','en');localStorage.setItem('theme-mode',theme)},{token,theme})
    await page.goto(base+'/@manage/tasks?type=plugin_download&done=1')
    await page.getByRole('button',{name:'Staged candidates',exact:true}).click()
    const panel=page.getByTestId('plugin-landing-authorization');await panel.waitFor()
    ck(`${w} ${theme} only authorized private target`,await panel.getByText(/will not copy, import or publish/).count()===1)
    await panel.getByRole('combobox').first().click(); await page.getByRole('option',{name:'Private QA',exact:true}).click()
    ck(`${w} ${theme} exact default directory`,await panel.locator('input').inputValue()==='/test/landing')
    const previewWait=page.waitForResponse(r=>r.url().endsWith('/plugin-download/preview')&&r.request().method()==='POST')
    await panel.getByRole('button',{name:'Review landing authorization',exact:true}).click();const preview=await (await previewWait).json()
    ck(`${w} ${theme} real preview`,preview.code===200&&preview.data.targetPath==='/test/landing/fixture.mp4'&&preview.data.transfer===false)
    await panel.getByRole('button',{name:'Record authorization only',exact:true}).waitFor()
    ck(`${w} ${theme} fit`,await panel.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1}))
    await panel.screenshot({path:join(output,`landing-${w}-${theme}.png`)})
    if(w===390&&theme==='dark'){
      const confirmWait=page.waitForResponse(r=>r.url().endsWith('/plugin-download/confirm')&&r.request().method()==='POST')
      await panel.getByRole('button',{name:'Record authorization only',exact:true}).click();const result=await (await confirmWait).json()
      ck('actual manual confirm no transfer or candidate',result.code===200&&result.data.transfer===false&&result.data.candidateCreated===false)
      await panel.getByText(/Authorization recorded, no file transferred/).waitFor()
      await panel.screenshot({path:join(output,'landing-confirmed.png')})
      console.log('LANDING_CONFIRMED',result.data.previewId,result.data.requestId)
    }
    ck(`${w} ${theme} no JS errors`,errors.length===0);await page.close()
  }
} finally{await browser.close();console.log('PLUGIN_LANDING_EDGE_ARTIFACTS',output)}