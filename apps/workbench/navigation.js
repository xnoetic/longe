// D-27 / D-28. The host owns the rail. The app flushes its own draft and
// validates the version before changing selection or session metadata.
let directory=[],forking=false,queuedOpen=null
function modal(title,content,label,action){
  const dialog=$('organizer')
  $('organizerTitle').textContent=title
  $('organizerContent').replaceChildren(...content)
  const cancel=button(action?'取消':'关闭',()=>dialog.close(),'outline')
  const bar=$('organizerActions')
  bar.replaceChildren(cancel)
  if(action){
    const ok=button(label,async()=>{
      ok.disabled=true
      try{dialog.close();await action()}finally{ok.disabled=false}
    },'primary')
    bar.append(ok)
  }
  if(!dialog.open)dialog.showModal()
  cancel.focus({preventScroll:true})
}
function pop(anchor,options){
  const menu=$('menu')
  if(menu.matches(':popover-open'))menu.hidePopover()
  const items=options.filter(Boolean).map(([label,action,selected,disabled])=>{
    const item=button(label,()=>{
      menu.hidePopover()
      return action()
    })
    item.setAttribute('role','menuitem')
    if(selected)item.append(symbol('check'))
    item.disabled=!!disabled
    return item
  })
  menu.replaceChildren(...items)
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
  const expected=await currentVersion()
  if(expected==null||state.readOnly)return
  await call('organize',{session,expected,action,...fields})
  await fresh();await list()
}
async function forkSession(parent,through){
  const active=parent===session
  if(forking||sending||pending||opening||aborted)return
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
  await flush()
  if(dirty||conflict)return
  const sessions=await list()
  const row=sessions.find(r=>r.session===selection.session)
  const verb=selection.verb
  if(!row||row.readOnly||row.tutorial&&!showTutorial)throw Error('STALE')
  if(verb==='fork')return forkSession(row.session,row.boundary)
  const commit=async(text,expected=row.seq)=>{
    await call('organize',{session:row.session,expected,action:verb,text})
    await list()
    if(verb==='archive'&&row.session===session)await resumeWork()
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
    field.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing)$('organizerActions').lastChild.click()}
    field.focus();field.select()
  }else if(verb==='ungroup'){
    modal('从项目列表移除？',[node('p','保留目录、记录和原来的材料范围。该项目下的会话将显示在未分组中。')],'移除分组',()=>commit())
  }else if(verb==='archive'&&row.busy){
    modal('停止并归档此会话？',[node('p',row.title),node('p','会先停止当前任务，保留已写入的结果。恢复会话时不会自动继续。')],'停止并归档',async()=>{
      await call('stop',{session:row.session,task:row.task})
      for(let i=0;i<45&&!aborted;i++){
        const next=(await list()).find(t=>t.session===row.session)
        if(!next||next.task!==row.task)throw Error('STALE')
        if(!next.busy)return commit(undefined,next.seq)
        await new Promise(resolve=>setTimeout(resolve,180))
      }
      throw Error('BUSY')
    })
  }else await commit()
}
async function addProject(forceNew=false){
  if(forceNew&&(state?.bound||state?.hasTurns||input.value||state?.tutorial))await choose()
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
  await flush()
  if(dirty||conflict)return
  const targets=(await list()).filter(row=>sessions.includes(row.session))
  if(targets.length!==sessions.length||targets.some(s=>s.busy||s.orphan||s.readOnly||s.tutorial||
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
  if(!state||state.tutorial)return present('materials')
  const items=(await list()).filter(t=>!t.tutorial&&!t.readOnly&&!t.archived&&t.workspace)
  const unique=[...new Map(items.map(t=>[t.workspace,t])).values()]
  const options=unique.map(row=>{
    const name=projectTitle(row)
    const clash=unique.filter(t=>projectTitle(t)===name).length>1
    return [name+(clash?' · '+row.workspace.slice(0,6):''),
      ()=>row.workspace===state.workspace?openPanel('files'):choose(null,{projectSession:row.session}),row.workspace===state.workspace]
  })
  pop($('chooseProject'),[
    ['对话',()=>state.bound?choose():input.focus(),!state.bound],...options,
    ['添加项目…',()=>addProject(true)],['选择材料…',()=>present('materials')]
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
  if(selection.action==='compose')return state?.tutorial?resumeWork():input.focus()
  if(selection.action==='batch')return batchChange(selection)
  if(selection.action==='manage')return changeSession(selection)
  if(selection.action==='addProject')return addProject(true)
  if(selection.action==='open'){
    if(opening){ queuedOpen=selection; return }
    if(selection.session!==session)await choose(selection.session)
    if(session===selection.session&&selection.at)goMessage(selection.at)
    if(selection.unread&&session===selection.session&&directory.some(r=>r.session===session&&r.unread))
      await changeSession({...selection,verb:'read'})
    return
  }
  if(selection.action==='new')await choose(null,{projectSession:selection.projectSession})
}
function sessionOptions(){
  const can=session&&!state.readOnly
  const change=verb=>changeSession({session,verb})
  pop($('more'),[
    state.archived&&['恢复会话',()=>change('restore')],
    can&&['重命名会话',()=>change('rename')],
    can&&[state.pinned?'取消置顶':'置顶会话',()=>change(state.pinned?'unpin':'pin')],
    can&&state.hasTurns&&['分叉会话',()=>forkSession(session)],
    session&&['下载会话日志',()=>present('export')],
    can&&['反馈',feedback],
    can&&!state.tutorial&&['归档会话',()=>change('archive')],
    ['会话详情',()=>openPanel('info')],['文件',()=>openPanel('files')],['交付物',()=>openPanel('results')],
    ['编辑能力',()=>present('editor')]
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
