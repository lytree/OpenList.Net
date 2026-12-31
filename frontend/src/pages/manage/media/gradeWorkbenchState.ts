/** The shared client resolves transport failures as non-HTTP envelopes.
 * Only explicit rejection codes are treated as uncommitted; all other
 * failures leave the precise confirmation request available for replay.
 */
export const knownRejected=(code:number|undefined)=>[400,401,403,404,409,410,422].includes(code??0)
export const isGradeDraft=(value:{isDraft:boolean;enforced:boolean})=>value.isDraft===true&&value.enforced===false
export const isProjectionCandidate=(value:{isCandidate:boolean;enforced:boolean})=>value.isCandidate===true&&value.enforced===false
export function validRelativeGrade(path:string){
  return path===""||path.length<=8191&&!path.includes(":")&&!path.startsWith("/")&&!path.endsWith("/")&&!path.includes("\\")&&
    !/[\x00-\x1f\x7f-\x9f]/.test(path)&&!path.split("/").some(part=>!part||part==="."||part==="..")
}
