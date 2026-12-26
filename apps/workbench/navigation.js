// D-27 / D-28. The host owns the rail. The app flushes its own draft and
// validates the version before changing selection or session metadata.
let directory=[],forking=false,queuedOpen=null,starting=false,queuedStart=null,preparing=false
// The rail is in the host's document, so it stays clickable while this page is still busy.
// What it asks for then waits for its turn. Only the newest request is kept.
const unsettled=()=>opening||starting||applying||sending
function modal(title,content,label,action){
  const dialog=$('organizer')
  if(dialog.open)dialog.close()
  delete dialog.dataset.kind
  $('organizerTitle').textContent=title
  $('organizerContent').replaceChildren(...content)
  const cancel=button(action?'取消':'关闭',()=>dialog.close(),'outline')
  const bar=$('organizerActions')
  bar.replaceChildren(cancel)
  if(action){
    const ok=button(label,async()=>{
      if(ok.disabled||aborted)return
      ok.disabled=true
      try{dialog.close();await action()}finally{ok.disabled=false}
    },'primary')
    bar.append(ok)
  }
  dialog.showModal()
  cancel.focus({preventScroll:true})
}
function pop(anchor,options){
  const menu=$('menu')
  if(menu.matches(':popover-open'))menu.hidePopover()
  const nodes=[],items=[]
  for(const entry of options){
    if(entry===false||entry===undefined)continue
    if(entry===null){
      if(nodes.length&&nodes.at(-1).tagName!=='HR'){
        const hr=document.createElement('hr')
        hr.setAttribute('role','separator')
        nodes.push(hr)
      }
      continue
    }
    const spec=Array.isArray(entry)?{label:entry[0],action:entry[1],selected:entry[2],disabled:entry[3]}:entry
    const item=button(spec.label,()=>{
      menu.hidePopover()
      return spec.action()
    },spec.subtitle?'rich':'')
    item.setAttribute('role','menuitem')
    if(spec.subtitle||spec.icon){
      item.replaceChildren()
      if(spec.icon)item.append(symbol(spec.icon))
      if(spec.subtitle){
        const text=node('span',null,'menuText')
        text.append(node('strong',spec.label),node('small',spec.subtitle))
        item.append(text)
      }else item.append(node('span',spec.label,'menuLabel'))
    }
    if(spec.selected)item.append(symbol('check'))
    item.disabled=!!spec.disabled
    nodes.push(item)
    items.push(item)
  }
  while(nodes.at(-1)?.tagName==='HR')nodes.pop()
  menu.replaceChildren(...nodes)
  menu.showPopover()
  const r=anchor.getBoundingClientRect()
  menu.style.top=Math.max(6,Math.min(innerHeight-menu.offsetHeight-6,r.bottom+menu.offsetHeight+8>innerHeight?r.top-menu.offsetHeight-5:r.bottom+5))+'px'
  menu.style.left=Math.max(6,Math.min(innerWidth-menu.offsetWidth-6,r.left))+'px'
  menu.onkeydown=e=>{
    const enabled=items.filter(b=>!b.disabled)
    const i=enabled.indexOf(e.target)
    if(e.key==='Escape'){anchor.focus();return}
    if(!['ArrowDown','ArrowUp','Home','End'].includes(e.key))return
    e.preventDefault()
    enabled[e.key==='Home'?0:e.key==='End'?enabled.length-1:(i+enabled.length+(e.key==='ArrowDown'?1:-1))%enabled.length]?.focus()
  }
  items.find(i=>!i.disabled)?.focus({preventScroll:true})
}
async function currentVersion(){
  if(sending||pending||aborted||opening||composing)return
  await flush()
  if(conflict||dirty)return
  if(!session)return
  await fresh()
  return state.seq
}
async function editSession(action,fields={}){
  if(spacePaused())throw Error('STORAGE_PAUSED')
  const expected=await currentVersion()
  if(expected==null||state.readOnly)return
  await call('organize',{session,expected,action,...fields})
  await fresh();await list()
}
// R-12, D-33. One unsent conversation per project is enough. Starting again returns to
// it, with its draft, instead of leaving another empty row behind.
async function startSession(request={}){
  const {projectSession,clean=false,carry=false}=request
  // A click while the last one is still saving its draft is a request, not noise.
  if(starting){queuedStart=request;return}
  if(sending||opening||aborted||composing||(presenting&&!applying))return
  starting=true
  actions()
  try{
    await flush()
    if(dirty&&!spacePaused()||conflict||pending){if(pending)unsure();return}
    const rows=await list()
    const workspace=projectSession?rows.find(r=>r.session===projectSession)?.workspace:''
    if(projectSession&&!workspace)throw Error('STALE')
    const unsent=!!state&&!state.tutorial&&!state.hasTurns&&!state.readOnly
    const filled=!!input.value||!!draftFiles().length
    const want=nextSeat||(steward==='longe'&&preferredAgent==='liupei'?'liupei':steward)
    const blanks=rows.filter(r=>r.blank&&(r.agent||'longe')===want&&!r.tutorial&&r.session!==session&&r.workspace===workspace&&!(clean&&r.hasDraft))
    if(unsent&&(state.workspace||'')===workspace&&!(clean&&filled)&&(session||clean||carry||!blanks.some(r=>r.hasDraft))&&
      activeAgentId()===want&&(!nextSeat||session)){
      takeFocus()
      return
    }
    const spare=(!clean&&!carry&&blanks.find(r=>r.hasDraft))||blanks[0]
    const from=carry&&unsent&&session&&filled&&!spare?.hasDraft?{session,version,text:input.value,files:draftFiles()}:null
    if(spare)await choose(spare.session)
    // R-51. The owner's word covers this one conversation, so it is created now and not when the first words are sent.
    else await choose(null,projectSession||nextSeat?{projectSession}:{empty:true})
    if(from&&session!==from.session&&!input.value){
      // Keep the original until the new place has saved the same text.
      input.value=from.text
      queueSave()
      await flush()
      if(!dirty&&!conflict){
        await call('draft',{session:from.session,version:await moveFiles(from),text:''})
        await list()
      }
    }else if(spare?.hasDraft&&session===spare.session)toast('已找回这里未发送的草稿')
  }finally{
    starting=false
    nextSeat=null
    actions()
    const next=queuedStart
    queuedStart=null
    if(queuedOpen&&!opening&&!sending&&!presenting&&!pending&&!conflict&&!dirty&&!aborted){
      const replay=queuedOpen
      queuedOpen=null
      await workspaceAction(replay)
    }else if(next&&!aborted)await startSession(next)
  }
}
async function forkSession(parent,through){
  const active=parent===session
  if(forking||sending||pending||opening||aborted)return
  if(spacePaused())throw Error('STORAGE_PAUSED')
  forking=true
  try{
    await flush()
    if(conflict||dirty)return
    const source=(await list()).find(r=>r.session===parent)
    if(!source||!source.boundary)throw Error('NO_TURN')
    if(active&&parent!==session)return
    const child=id()
    await call('fork',{session:parent,expected:source.seq,child,through:through||source.boundary})
    await choose(child,{tutorial:source.tutorial})
    toast('已分支 · 按需重新选择交接内容')
  }finally{forking=false}
}
async function changeSession(selection){
  if(sending||pending||opening||aborted||composing)return
  if(spacePaused())throw Error('STORAGE_PAUSED')
  await flush()
  if(dirty||conflict||aborted)return
  const sessions=await list()
  const row=sessions.find(r=>r.session===selection.session)
  const verb=selection.verb
  if(!row||row.readOnly)throw Error('STALE')
  if(verb==='fork')return forkSession(row.session,row.boundary)
  const commit=async(text,expected=row.seq)=>{
    await call('organize',{session:row.session,expected,action:verb,text})
    await list()
    if(verb==='archive'){
      const active=row.session===session
      if(active)await resumeWork()
      toast(row.busy?'已停止并归档':'会话已归档','撤销',()=>undoArchive(row.session,active))
    }
    else if(verb==='restore')await choose(row.session)
    else if(row.session===session||verb==='projectName')await fresh()
  }
  if(verb==='rename'||verb==='projectName'){
    const project=verb==='projectName'
    const field=node('input')
    field.maxLength=128;field.value=project?row.alias||row.project:row.title
    field.setAttribute('aria-label',project?'项目名称':'会话名称')
    modal(project?'重命名项目':'重命名会话',[field],'保存',()=>{
      if(!field.value.trim())throw Error('BAD_INPUT')
      return commit(field.value.trim())
    })
    const save=$('organizerActions').lastChild
    const check=()=>{save.disabled=!field.value.trim()}
    field.oninput=check
    field.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&!save.disabled)save.click()}
    check()
    field.focus();field.select()
  }else if(verb==='ungroup'){
    modal('从项目列表移除？',[node('p','保留目录、记录和原来的材料范围。该项目下的会话将显示在未分组中。')],'移除分组',()=>commit())
  }else if(verb==='archive'&&row.busy){
    modal('停止并归档此会话？',[node('p',row.title),node('p','会先停止当前任务，保留已写入的结果。恢复会话时不会自动继续。')],'停止并归档',async()=>{
      await call('stop',{session:row.session,task:row.task})
      for(let i=0;i<45&&!aborted;i++){
        const next=(await list()).find(t=>t.session===row.session)
        if(aborted)return
        if(!next||next.task!==row.task)throw Error('STALE')
        if(!next.busy)return commit(undefined,next.seq)
        await new Promise(resolve=>setTimeout(resolve,180))
      }
      if(aborted)return
      throw Error('BUSY')
    })
  }else await commit()
}
async function undoArchive(target,reopen){
  const row=(await list()).find(r=>r.session===target)
  if(!row?.archived)return
  await call('organize',{session:target,expected:row.seq,action:'restore'})
  await list()
  if(reopen)await choose(target)
  toast('已恢复会话')
}
async function addProject(forceNew=false){
  // A second click asks for the view that is already on its way.
  if(preparing||presenting&&!applying)return
  if(unsettled()){queuedOpen={action:'addProject'};return}
  preparing=true
  try{
    if(forceNew&&(state?.bound||state?.hasTurns||input.value||draftFiles().length||state?.tutorial))await startSession({clean:true})
  }finally{preparing=false}
  if(state?.bound||state?.tutorial||pending||conflict||opening)return
  return present('project')
}
// Project display names and grouping are presentation events. Never substitute
// a display name for an identity when opening a project or authorizing a file.
function projectTitle(row) {
  if(!row?.workspace)return row?.project || (row?.bound?'已关联项目':'对话')
  return directory.filter(s=>!s.tutorial&&s.workspace===row.workspace&&s.aliasTime)
    .sort((a,b)=>Date.parse(b.aliasTime)-Date.parse(a.aliasTime))[0]?.alias || row.project || '项目'
}
async function batchChange({verb,sessions}) {
  const title={pin:'置顶',unpin:'取消置顶',archive:'归档',restore:'恢复'}[verb]
  if(!title||!sessions.length||sending||pending||opening||aborted||composing)return
  if(spacePaused())throw Error('STORAGE_PAUSED')
  await flush()
  if(dirty||conflict||aborted)return
  const targets=(await list()).filter(row=>sessions.includes(row.session))
  if(targets.length!==sessions.length||targets.some(s=>s.busy||s.blank||s.orphan||s.readOnly||s.tutorial||
    !!s.archived!==(verb==='restore')))throw Error('STALE')
  const names=node('ul')
  for(const row of targets)names.append(node('li',row.title||'新会话'))
  modal(title+' '+targets.length+' 个会话？',[names,node('p','逐项保存，遇到版本变化即停止。')],title,async()=>{
    let done=0
    try{
      for(const row of targets){
        if(aborted)break
        await call('organize',{session:row.session,expected:row.seq,action:verb})
        done++
      }
    }finally{
      if(!aborted){
        const updated=await list()
        if(updated.find(r=>r.session===session)?.archived&&verb==='archive')await resumeWork()
        else if(session)await fresh()
        toast('已'+title+' '+done+' / '+targets.length+' 个会话')
      }
    }
  })
}
async function projectMenu(){
  if(!state)return
  if(state.tutorial)return openPanel('files')
  const items=(await list()).filter(t=>!t.tutorial&&!t.readOnly&&!t.archived&&t.workspace)
  const unique=[...new Map(items.map(t=>[t.workspace,t])).values()]
  const options=unique.map(row=>{
    const name=projectTitle(row)
    const clash=unique.filter(t=>projectTitle(t)===name).length>1
    return [name+(clash?' · '+row.workspace.slice(0,6):''),
      ()=>row.workspace===state.workspace?openPanel('files'):startSession({projectSession:row.session,carry:true}),row.workspace===state.workspace]
  })
  pop($('chooseProject'),[
    ['对话',()=>state.bound?startSession({carry:true}):input.focus(),!state.bound],...options,
    ['添加项目…',()=>addProject(true)]
  ])
}
async function workspaceAction(selection){
  if(!selection||aborted)return
  if(selection.action==='refresh'){
    await list()
    if(session&&!sending&&!opening)await fresh()
    return
  }
  if(selection.action==='search'){
    return call('search',{query:selection.query,tag:selection.tag})
  }
  if(selection.action==='focus'){
    if(!document.querySelector('dialog[open],:popover-open'))input.focus({preventScroll:true})
    return
  }
  if(selection.action==='compose')return state?.tutorial?resumeWork():takeFocus()
  if(selection.action==='tutorial'){
    if(unsettled()){queuedOpen=selection;return}
    if(selection.session)return choose(selection.session,{tutorial:true})
    return choose(null,{tutorial:true,exercise:selection.exercise!==false})
  }
  if(selection.action==='batch'){
    if(unsettled()){queuedOpen=selection;return}
    return batchChange(selection)
  }
  if(selection.action==='command'){
    if(unsettled()&&selection.name!=='help'){queuedOpen=selection;return}
    return runCommand(selection.name)
  }
  if(selection.action==='manage'){
    // A double click opens the row first. Rename it once that switch has finished.
    if(unsettled()){queuedOpen=selection;return}
    return changeSession(selection)
  }
  if(selection.action==='addProject')return addProject(true)
  if(selection.action==='quoteFile')return quoteFilePath(selection.path,selection.folder)
  if(selection.action==='panelAction'){
    if(selection.kind==='model')return present('model')
    if(selection.kind==='access')return isLocalAgent(activeAgentId())?undefined:present('access')
    if(selection.kind==='normsCheckup')return present('normsCheckup')
    if(selection.kind==='trace')return state?.hasTurns?showView('trace'):undefined
    if(selection.kind==='locateTrace'){
      const row=traceModel.rows.find(r=>r.key===selection.key||r.seq===selection.seq)
      if(row)locateTrace(row)
      return
    }
    if(selection.kind==='goMessage'&&selection.seq)return goMessage(selection.seq)
    if(selection.kind==='receipt'&&selection.seq){
      goMessage(selection.seq)
      const box=$('event-'+selection.seq)?.querySelector('details')
      if(box)box.open=true
      return
    }
    if(selection.kind==='publication')return present('publication')
    return
  }
  if(selection.action==='open'){
    if(unsettled()){ queuedOpen=selection; return }
    if(selection.session!==session)await choose(selection.session)
    else takeFocus()
    if(session===selection.session&&selection.at)goMessage(selection.at,hasKeyboard())
    if(selection.unread&&session===selection.session&&directory.some(r=>r.session===session&&r.unread))
      // Opening is reading. The mark that it was read is a write, and it can wait.
      if(!spacePaused())await changeSession({...selection,verb:'read'}).catch(e=>{if(e.message!=='STORAGE_PAUSED')throw e})
    return
  }
  if(selection.action==='new'){
    if(unsettled()){ queuedOpen=selection; return }
    // S-85, R-53. The owner named one on the desk: a new conversation with that agent.
    if(selection.agent){
      await list()
      nextSeat=agentChoices().some(a=>a.id===selection.agent)?selection.agent:null
    }
    await startSession({projectSession:selection.projectSession,clean:!!selection.text})
    if(selection.text&&!input.value)insertText(selection.text)
  }
}
function sessionOptions(){
  const can=session&&!state.readOnly,sent=can&&(state.hasTurns||state.tutorial)
  const change=verb=>changeSession({session,verb})
  pop($('more'),[
    !state.tutorial&&['管理个人与项目记忆…',()=>openMemoryDialog()],
    !state.tutorial&&['新建无痕会话（零记忆）',()=>choose(null,{incognito:true})],
    can&&state.bound&&!state.tutorial&&['过往会话检索允许跨项目',async()=>{
      const next=!state.memory?.crossProjectArchiveSearch
      await call('memorySave',{action:'settings',session,crossProjectArchiveSearch:next})
      await fresh()
      toast(next?'当前会话已允许跨项目只读检索过往会话':'已恢复为仅检索当前项目与未绑定会话')
    },!!state.memory?.crossProjectArchiveSearch],
    null,
    state.archived&&['恢复会话',()=>change('restore')],
    sent&&['重命名会话',()=>change('rename')],
    sent&&[state.pinned?'取消置顶':'置顶会话',()=>change(state.pinned?'unpin':'pin')],
    can&&state.hasTurns&&['分叉会话',()=>forkSession(session)],
    session&&['下载会话日志',()=>present('export')],
    can&&['反馈',feedback],
    sent&&!state.tutorial&&['归档会话',()=>change('archive')],
    ['会话详情',()=>openPanel('info')],['文件',()=>openPanel('files')],['交付物',()=>openPanel('results')],
    ['快捷键',()=>runCommand('help')]
  ])
}
function feedback(){
  const area=node('textarea')
  area.maxLength=2000;area.setAttribute('aria-label','反馈内容')
  modal('会话反馈',[node('p','只保存到当前会话。不会发送给模型或开发者。'),area],'保存反馈',async()=>{
    await ensureSession()
    await editSession('feedback',{text:area.value})
    toast('已保存到本机会话')
  })
  area.focus()
}
// D-33. The same session commands and web key positions as the classic workbench.
// The host sends a name when the rail has the focus. Keys are matched by position,
// because Option changes the typed character on macOS.
const shortcuts=[
  ['new','KeyN','alt','新建会话'],['search','KeyK','alt','搜索会话'],['add','KeyO','alt','添加项目'],
  ['rename','KeyG','alt','重命名会话'],['fork','KeyF','shift','分叉会话'],['archive','KeyA','alt','归档会话'],
  ['help','Slash','','查看快捷键']
]
const apple=/Mac|iPhone|iPad/.test(navigator.platform)
function commandFor(e){
  if(!(apple?e.metaKey&&!e.ctrlKey:e.ctrlKey&&!e.metaKey)||e.repeat||e.isComposing)return
  const extra=e.altKey&&e.shiftKey?'both':e.altKey?'alt':e.shiftKey?'shift':''
  return shortcuts.find(([,code,with_])=>code===e.code&&with_===extra)?.[0]
}
async function runCommand(name){
  if(aborted||!state)return
  if(name==='help'){
    if($('organizer').open&&$('organizer').dataset.kind==='help'){$('organizer').close();return}
    if(document.querySelector('dialog[open]'))return
    const key=(code,extra)=>(apple?'⌘ ':'Ctrl ')+({alt:apple?'⌥ ':'Alt ',shift:apple?'⇧ ':'Shift '}[extra]||'')+
      (code==='Slash'?'/':code.slice(3))
    const sendKey=sendShortcut==='mod-enter'?(apple?'⌘ Enter':'Ctrl Enter'):'Enter'
    const newlineKey=sendShortcut==='mod-enter'?'Enter':(apple?'⇧ ':'Shift ')+'Enter'
    const rows=[...shortcuts.map(([,code,extra,label])=>[label,key(code,extra)]),
      ['发送消息',sendKey],['换行',newlineKey],['停止当前任务','Esc Esc']]
    modal('快捷键',rows.map(([label,keys])=>{
      const line=node('div',null,'keyRow')
      line.append(node('span',label),node('kbd',keys))
      return line
    }),null)
    $('organizer').dataset.kind='help'
    return
  }
  if(document.querySelector('dialog[open]'))return
  if(name==='new')return startSession()
  if(name==='add')return addProject(true)
  if(name==='search')return Longe.rail?.('search')
  if(state.archived)return toast('已归档的会话请先恢复后再操作')
  if(state.readOnly)return toast('历史只读，无法执行这项操作')
  if(!session||!state.hasTurns)return toast('当前会话还没有发送过消息')
  if(name==='fork')return forkSession(session)
  if(state.tutorial&&name==='archive')return toast('教程会话不能归档')
  return changeSession({session,verb:name})
}
