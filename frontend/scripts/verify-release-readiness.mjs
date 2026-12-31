// Release-readiness regression: each legacy script receives a fresh ephemeral SQLite backend.
// No caller-supplied BASE or DataDir is accepted.
import assert from "node:assert/strict"
import { mkdtempSync,mkdirSync,createWriteStream,existsSync,writeFileSync } from "node:fs"
import { join,resolve,dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
const frontend=resolve(dirname(fileURLToPath(import.meta.url)),".."),repo=resolve(frontend,".."),out=mkdtempSync(join(tmpdir(),"openlist-readiness-"))
const dll=join(repo,"src","OpenList.Server","bin","Debug","net10.0","OpenList.Server.dll")
assert(existsSync(dll));assert(existsSync(join(frontend,"index.html")))
const scripts=["verify-footer-navigation.mjs","verify-management-association.mjs","verify-root-canonical-playback.mjs","verify-root-operation-boundaries.mjs"]
const selected=process.argv.slice(2);assert(selected.every(s=>scripts.includes(s)),"Only approved isolated regression scripts may run")
const wait=ms=>new Promise(ok=>setTimeout(ok,ms)),results=[]
async function run(name){
 const dir=join(out,name.replace(".mjs","")),data=join(dir,"data");mkdirSync(data,{recursive:true})
 const socket=createServer();await new Promise((ok,fail)=>{socket.once("error",fail);socket.listen(0,"127.0.0.1",ok)})
 const port=socket.address().port;await new Promise(ok=>socket.close(ok));assert(port!==5244&&port!==8787)
 const base="http://127.0.0.1:"+port,password="Qa-"+randomUUID()
 const log=createWriteStream(join(dir,"server.log")),child=spawn("dotnet",[dll],{cwd:dir,windowsHide:true,env:{...process.env,AdminPassword:password,ASPNETCORE_URLS:base,DistDir:frontend,DataDir:data,OpenList__Database__Type:"sqlite",OpenList__Database__DBFile:join(data,"qa.db"),OpenList__FTP__Enable:"false",OpenList__SFTP__Enable:"false"},stdio:["ignore","pipe","pipe"]})
 child.stdout.pipe(log);child.stderr.pipe(log)
 try{
  let ready=false;for(let i=0;i<100;i++){if(child.exitCode!==null)throw Error("server exited "+name);try{if((await fetch(base+"/ping")).ok){ready=true;break}}catch{}await wait(250)}
  assert(ready,"server not ready "+name)
  const args=join(frontend,"scripts",name),testLog=createWriteStream(join(dir,"test.log"))
  const test=spawn(process.execPath,[args],{cwd:frontend,windowsHide:true,env:{...process.env,BASE:base,ADMIN_PASS:password,QA_ISOLATED:"1",QA_API_ONLY:"0",QA_DB_FILE:join(data,"qa.db")},stdio:["ignore","pipe","pipe"]})
  test.stdout.pipe(testLog,{end:false});test.stderr.pipe(testLog,{end:false});test.stdout.pipe(process.stdout,{end:false});test.stderr.pipe(process.stderr,{end:false})
  const code=await new Promise((ok,fail)=>{test.once("error",fail);test.once("close",ok)});testLog.end()
  assert.equal(code,0,name+" failed");results.push({name,passed:true});console.log("PASS readiness regression",name)
 }catch(e){results.push({name,passed:false,error:String(e)});throw e}
 finally{if(child.exitCode===null&&child.signalCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}log.end();assert(child.exitCode!==null||child.signalCode!==null,"isolated child did not exit");let reachable=false;try{reachable=(await fetch(base+"/ping",{signal:AbortSignal.timeout(1000)})).ok}catch{}assert(!reachable,"isolated port remained reachable")}
}
try{for(const name of selected.length?selected:scripts)await run(name)}
catch(e){console.error(e);process.exitCode=1}
finally{writeFileSync(join(out,"result.json"),JSON.stringify({results,allPassed:results.length===(selected.length||scripts.length)&&results.every(r=>r.passed)},null,2));console.log("READINESS_ARTIFACTS",out)}
