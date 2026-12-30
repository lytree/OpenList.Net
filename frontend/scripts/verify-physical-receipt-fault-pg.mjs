import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { execFileSync } from "node:child_process"

const {BASE, ADMIN_PASS, QA_ISOLATED, QA_PG_FAULTS, QA_PG_PSQL, PGHOST, PGPORT, PGDATABASE} = process.env
assert.equal(QA_ISOLATED, "1")
assert.equal(QA_PG_FAULTS, "1")
assert.equal(PGHOST, "127.0.0.1")
assert.equal(PGPORT, "55438")
assert.equal(PGDATABASE, "ol20_faults")
const u = new URL(BASE)
assert.equal(u.hostname, "127.0.0.1")
assert.equal(u.port, "15348")
assert(ADMIN_PASS && QA_PG_PSQL)
function sql(statement) {
  return execFileSync(QA_PG_PSQL, ["-X", "-v", "ON_ERROR_STOP=1", "-Atc", statement], {encoding: "utf8"}).trim()
}
assert.equal(sql("select current_database()"), "ol20_faults")
let token
async function req(path, data, expected=200) {
  const r = await fetch(BASE+"/api/"+path, {
    method:data===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:token??""},
    body:data===undefined?undefined:JSON.stringify(data),
  })
  assert.equal(r.status,200,path)
  const j=await r.json()
  assert.equal(j.code,expected,path+" "+JSON.stringify(j))
  return j.data
}
token=(await req("auth/login",{username:"admin",password:ADMIN_PASS})).token
const root=mkdtempSync(join(tmpdir(),"ol20-pg-faults-"))
mkdirSync(join(root,"library/show"),{recursive:true})
const bytes=Buffer.from([11,12,13])
const src=join(root,"library/show/a.mp4")
writeFileSync(src,bytes)
const mount="/qa-receipt-fault-"+Date.now()
await req("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const libs="media/manage/library/libraries", cleanup="media/manage/cleanup"
const lib=await req(libs,{name:"QA Faults",path:mount+"/library",type:2,auto_scan:false,private:true})
const scan=libs+"/"+lib.id+"/scan"
await req(scan,{})
let state
for(let i=0;i<200;i++){state=await req(scan);if(state.state!=="running")break;await new Promise(r=>setTimeout(r,100))}
assert.equal(state.state,"completed")
const item=(await req("media/items?library_id="+lib.id)).content[0]
const del=cleanup+"/items/"+item.id+"/delete"
const history=()=>req(cleanup+"/receipts?libraryId="+lib.id)
const p1=await req(del+"/preview",{})
assert.equal(p1.permanent,true)
sql("CREATE FUNCTION qa_receipt_insert_fail() RETURNS trigger AS $$ BEGIN IF NEW.\"RequestId\" LIKE 'physical-v1:%' THEN RAISE EXCEPTION 'synthetic QA insert failure'; END IF; RETURN NEW; END; $$ LANGUAGE plpgsql; CREATE TRIGGER qa_receipt_insert_fail BEFORE INSERT ON x_media_decisions FOR EACH ROW EXECUTE FUNCTION qa_receipt_insert_fail();")
await req(del,{delete_files:true,token:p1.token,confirm_permanent:true},409)
assert.deepEqual(readFileSync(src),bytes)
assert.equal((await history()).content.length,0)
sql("DROP TRIGGER qa_receipt_insert_fail ON x_media_decisions; DROP FUNCTION qa_receipt_insert_fail();")
const p2=await req(del+"/preview",{})
sql("CREATE FUNCTION qa_receipt_outcome_fail() RETURNS trigger AS $$ BEGIN IF OLD.\"Result\"='intent' OR (OLD.\"Result\"='executing' AND NEW.\"Result\"='review_required') THEN RAISE EXCEPTION 'synthetic QA outcome failure'; END IF; RETURN NEW; END; $$ LANGUAGE plpgsql; CREATE TRIGGER qa_receipt_outcome_fail BEFORE UPDATE ON x_media_decisions FOR EACH ROW EXECUTE FUNCTION qa_receipt_outcome_fail();")
await req(del,{delete_files:true,token:p2.token,confirm_permanent:true},409)
assert(!existsSync(src))
const page=await history()
assert.equal(page.content.length,1)
assert.equal(page.content[0].status,"review_required")
const detail=await req(cleanup+"/receipts/"+page.content[0].id+"?libraryId="+lib.id)
assert.equal(detail.entries.length,1)
assert.equal(detail.entries[0].status,"uncertain")
assert.equal(sql("SELECT count(*) FROM x_media_decisions WHERE \"Result\"='intent'"),"1")
assert.equal(sql("SELECT count(*) FROM x_media_items"),"1")
await req(del,{delete_files:true,token:p2.token,confirm_permanent:true},409)
await req(del+"/preview",{},409)
sql("DROP TRIGGER qa_receipt_outcome_fail ON x_media_decisions; DROP FUNCTION qa_receipt_outcome_fail();")
console.log("PASS PostgreSQL receipt fault injection: initial write refused before physical I/O; post-I/O write loss leaves durable intent and database item; no replay")
