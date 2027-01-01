import assert from 'node:assert/strict'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright'
const [base,taskId]=process.argv.slice(2),token=process.env.OPENLIST_PLUGIN_LANDING_EDGE_TOKEN
const addr=new URL(base);assert(addr.hostname==='127.0.0.1'&&![5244,8787].includes(+addr.port)&&token&&taskId)
const output=mkdtempSync(join(tmpdir(),'openlist-plugin-landing-admission-edge-'))
const browser=await chromium.launch({channel:'msedge',headless:true})
const ck=(label,value)=>{assert(value,label);console.log('PASS',label)}
const isStatus=r=>r.url().includes('/plugin-download/review-status?')&&r.request().method()==='GET'
try{
  for(const [w,h,theme] of [[1440,900,'light'],[1440,900,'dark'],[390,844,'light'],[390,844,'dark']]){
    const page=await browser.newPage({locale:'en-US',viewport:{width:w,height:h}}),errors=[];let confirmations=0
    page.on('pageerror',e=>errors.push(String(e)))
    page.on('request',r=>{if(r.url().endsWith('/plugin-download/admission/confirm'))confirmations++})
    await page.addInitScript(({token,theme})=>{localStorage.setItem('token',token);localStorage.setItem('lang','en');localStorage.setItem('theme-mode',theme)},{token,theme})
    await page.goto(base+'/@manage/tasks?type=plugin_download&done=1')
    const status=page.waitForResponse(isStatus)
    await page.getByRole('button',{name:'Staged candidates',exact:true}).click()
    const initial=await (await status).json(),panel=page.getByTestId('plugin-landing-review-status')
    const preview=panel.getByRole('button',{name:'Review isolated resource candidate',exact:true})
    const confirm=panel.getByRole('button',{name:'Record isolated resource candidate only',exact:true})
    await preview.waitFor()
    ck(`${w} ${theme} verified private pending and explicit capability`,initial.code===200&&initial.data.candidateAdmissionEnabled===true&&initial.data.transferEnabled===false&&initial.data.rows[0].state==='isolated_pending_review'&&initial.data.rows[0].currentVerified===true)
    ck(`${w} ${theme} confirm not presented before preview`,await confirm.count()===0&&confirmations===0)
    const previewResponse=page.waitForResponse(r=>r.url().endsWith('/plugin-download/admission/preview')&&r.request().method()==='POST')
    await preview.click();const p=await (await previewResponse).json();await confirm.waitFor()
    ck(`${w} ${theme} real preview no work playback or transfer`,p.code===200&&p.data.state==='isolated_candidate_admission_review'&&p.data.workAssociated===false&&p.data.playbackGrant===false&&p.data.transfer===false)
    ck(`${w} ${theme} explicit review never automatically confirms`,confirmations===0&&await panel.getByText(/Keep quarantine/).count()===1)
    ck(`${w} ${theme} no path or link`,!(await panel.innerText()).includes('fixture.mp4')&&await panel.locator('a').count()===0)
    ck(`${w} ${theme} width fits`,await panel.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1}))
    await panel.screenshot({path:join(output,`candidate-${w}-${theme}.png`)})
    if(w===390&&theme==='dark'){
      const response=page.waitForResponse(r=>r.url().endsWith('/plugin-download/admission/confirm')&&r.request().method()==='POST')
      const refreshed=page.waitForResponse(isStatus)
      await confirm.click();const result=await (await response).json();const h=await (await refreshed).json()
      await panel.getByText('Isolated resource candidate recorded',{exact:true}).waitFor()
      ck('real manual candidate confirm once',confirmations===1&&result.code===200&&result.data.createdNow===true&&result.data.currentVerified===true&&result.data.replay===false&&result.data.state==='isolated_resource_candidate')
      ck('confirmed still no work playback or physical transfer',result.data.workAssociated===false&&result.data.playbackGrant===false&&result.data.transfer===false)
      ck('historical status only and no repeated action',h.code===200&&h.data.rows[0].state==='isolated_resource_candidate'&&h.data.rows[0].currentVerified===false&&h.data.rows[0].isolatedPending===false&&await preview.count()===0&&await confirm.count()===0)
      ck('history is not a playable source',await panel.getByText(/not a media work or playable source/).count()===1)
      await panel.screenshot({path:join(output,'candidate-confirmed.png')})
      console.log('LANDING_CONFIRMED',result.data.previewId,result.data.requestId)
    }
    ck(`${w} ${theme} no JS errors`,errors.length===0);await page.close()
  }
}finally{await browser.close();console.log('PLUGIN_LANDING_ADMISSION_EDGE_ARTIFACTS',output)}