// D-42, S-50 to S-53, R-24. The project file tree now lives in the trusted Host right sidebar.
// This module keeps @-mention autocomplete and location quoting in the composer, carrying names
// and relative paths only — never file contents.
const parentOf=path=>path.slice(0,Math.max(0,path.lastIndexOf('/')))
let fileHits={key:'',rows:[]},fileAskKey='',fileReqId=0
function staleFiles(){fileHits={key:'',rows:[]};fileAskKey='';fileReqId++}
const mentionOf=(path,folder)=>{
  const place=path+(folder?'/':'')
  return /\s/.test(place)?'@"'+place+'"':'@'+place
}
function quoteFilePath(path,folder){
  if(!path||input.readOnly)return
  const at=input.selectionStart
  insertText((at&&!/\s/.test(input.value[at-1])?' ':'')+mentionOf(path,!!folder)+' ')
  resize()
  actions()
  toast('已把位置放进输入框，没有附上文件内容。')
}
// S-52. The @ menu. Search runs in the executor, so rows arrive a moment after the key.
function atTrigger(prior){
  const quoted=prior.match(/(?:^|\s)@"([^"\n]{0,160})$/u),plain=prior.match(/(?:^|\s)@([^\s"]{0,160})$/u)
  return quoted?{sign:'@',term:quoted[1],lead:2}:plain?{sign:'@',term:plain[1],lead:1}:null
}
function fileChoices(term){
  if(!state.bound||!session)return []
  const key=session+'\n'+state.workspace+'\n'+term,fresh=fileHits.key===key
  if(!fresh&&fileAskKey!==key){
    fileAskKey=key
    const req=++fileReqId
    call('find',{session,query:term}).then(result=>{
      if(req!==fileReqId||aborted)return
      fileHits={key,rows:result.matches||[],reason:result.reason}
      const now=atTrigger(input.value.slice(0,input.selectionStart))
      if(now?.term===term&&document.activeElement===input)suggestions(true)
    }).catch(()=>{}).finally(()=>{if(req===fileReqId)fileAskKey=''})
  }
  if(fresh&&fileHits.reason&&fileHits.reason!=='readOnly'&&!state.tutorial)
    return [['选择项目目录…','重新选择后才能引用文件',()=>present('project')]]
  const word=term.toLocaleLowerCase()
  // Until the answer is in, keep the earlier rows that still fit.
  return (fresh?fileHits.rows:fileHits.rows.filter(r=>fileHits.key.startsWith(session+'\n'+state.workspace+'\n')&&
    r.path.toLocaleLowerCase().includes(word)&&word)).slice(0,20).map(row=>{
    const folder=row.kind==='folder'
    return [row.name+(folder?'/':''),(parentOf(row.path)||'项目根目录')+(folder?' · 目录':' · 项目文件'),drill=>{
      if(folder&&drill===true){
        insertText((/\s/.test(row.path)?'@"':'@')+row.path+'/')
        suggestions()
      }else insertText(mentionOf(row.path,folder)+' ')
    }]
  })
}
