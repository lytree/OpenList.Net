import assert from 'node:assert/strict'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright'
const [base,taskId]=process.argv.slice(2), token=process.env.OPENLIST_PLUGIN_LANDING_REVIEW_EDGE_TOKEN
const addr=new URL(base);assert(addr.hostname==='127.0.0.1'&&![5244,8787].includes(+addr.port)&&token&&taskId)
const output=mkdtempSync(join(tmpdir(),'openlist-plugin-landing-review-edge-'))
const browser=await chromium.launch({channel:'msedge',headless:true})
const ck=(label,value)=>{assert(value,label);console.log('PASS',label)}
try{
  for(const [w,h,theme] of [[1440,900,'light'],[1440,900,'dark'],[390,844,'light'],[390,844,'dark']]){
    const page=await browser.newPage({locale:'en-US',viewport:{width:w,height:h}}),errors=[]
    page.on('pageerror',e=>errors.push(String(e)))
    await page.addInitScript(({token,theme})=>{localStorage.setItem('token',token);localStorage.setItem('lang','en');localStorage.setItem('theme-mode',theme)},{token,theme})
    await page.goto(base+'/@manage/tasks?type=plugin_download&done=1')
    const response=page.waitForResponse(r=>r.url().includes('/plugin-download/review-status?')&&r.request().method()==='GET')
    await page.getByRole('button',{name:'Staged candidates',exact:true}).click()
    const result=await (await response).json();const panel=page.getByTestId('plugin-landing-review-status')
    await panel.getByText('Isolated pending candidate',{exact:true}).waitFor()
    ck(`${w} ${theme} real read-only isolated status`,result.code===200&&result.data.readOnly===true&&result.data.rows[0].state==='isolated_pending_review'&&result.data.rows[0].currentVerified===true)
    ck(`${w} ${theme} granted library`,await panel.getByText('Private QA',{exact:true}).count()===1)
    ck(`${w} ${theme} no execution or paths`,await panel.locator('button').count()===1&&await panel.locator('a').count()===0&&!(await panel.innerText()).includes('fixture.mp4'))
    ck(`${w} ${theme} fits`,await panel.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1}))
    const refresh=page.waitForResponse(r=>r.url().includes('/plugin-download/review-status?')&&r.request().method()==='GET')
    await panel.getByRole('button',{name:'Refresh',exact:true}).click();const refreshed=await (await refresh).json();await panel.getByText('Isolated pending candidate',{exact:true}).waitFor()
    ck(`${w} ${theme} actual refreshing GET`,refreshed.code===200&&refreshed.data.rows.length===1)
    ck(`${w} ${theme} no JS errors`,errors.length===0);await panel.screenshot({path:join(output,`review-${w}-${theme}.png`)});await page.close()
  }
} finally{await browser.close();console.log('PLUGIN_LANDING_REVIEW_EDGE_ARTIFACTS',output)}