// D-27 / D-28 / D-106. The host owns the rail. The app flushes its own draft and
// validates the version before changing selection or session metadata.
let directory=[],orgState={orgRevision:0,organizationBroken:false,tags:[],groups:[]},forking=false,queuedOpen=null,starting=false,queuedStart=null,preparing=false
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
// True once the change is on record. A change belongs to the conversation it was asked for, never to one opened meanwhile.
async function editSession(action,fields={}){
  if(spacePaused())throw Error('STORAGE_PAUSED')
  const own=session
  const expected=await currentVersion()
  if(expected==null||own&&session!==own||state.readOnly)return false
  await call('organize',{session,expected,action,...fields})
  await fresh();await list()
  return true
}
// R-12, D-33, D-106. One unsent conversation per (workspace, agent, pendingGroupId) is enough.
// Different groups and standalone sessions never share or bleed unsent drafts.
async function startSession(request={}){
  const {projectSession,clean=false,carry=false,pendingGroupId='',pendingTagIds=[]}=request
  const wantGroup=pendingGroupId||''
  // A click while the last one is still saving its draft is a request, not noise.
  if(starting){queuedStart=request;return}
  if(sending||opening||aborted||composing||(presenting&&!applying))return
  starting=true
  actions()
  try{
    await flush()
    if(dirty&&!spacePaused()&&!state?.memory?.incognito||conflict||pending){if(pending)unsure();return}
    if(request.creatorProvider){await startSkillCreation(request.creatorProvider);return}
    const rows=await list()
    const workspace=projectSession?rows.find(r=>r.session===projectSession)?.workspace:''
    if(projectSession&&!workspace)throw Error('STALE')
    const unsent=!!state&&!state.tutorial&&!state.hasTurns&&!state.readOnly
    const filled=!!input.value||!!draftFiles().length
    const want=nextSeat||(steward==='longe'&&preferredAgent==='liupei'?'liupei':steward)
    const curRow=session?rows.find(r=>r.session===session):null
    const curGroup=curRow?.pendingGroupId||''
    const blanks=rows.filter(r=>r.blank&&(r.agent||'longe')===want&&!r.tutorial&&r.session!==session&&
      r.workspace===workspace&&(r.pendingGroupId||'')===wantGroup&&!(clean&&r.hasDraft))
    if(unsent&&(state.workspace||'')===workspace&&curGroup===wantGroup&&!(clean&&filled)&&
      (session||clean||carry||!blanks.some(r=>r.hasDraft))&&
      activeAgentId()===want&&(!nextSeat||session)&&(!wantGroup||session)){
      takeFocus()
      return
    }
    const spare=(!clean&&!carry&&blanks.find(r=>r.hasDraft))||blanks[0]
    // D-127 / A-191. A project switch must never copy an incognito composer into a persistent draft.
    const from=carry&&unsent&&!state.memory?.incognito&&session&&filled&&!spare?.hasDraft?{session,version,text:input.value,files:draftFiles()}:null
    if(spare)await choose(spare.session)
    // R-51 / D-106. Persisted blank session is created upfront when projectSession, local agent nod or pendingGroupId is set.
    else await choose(null,projectSession||nextSeat||wantGroup?{projectSession}:{empty:true})
    if(wantGroup&&session){
      const afterRow=directory.find(r=>r.session===session)
      const needIntent=(afterRow?.pendingGroupId||'')!==wantGroup||
        (pendingTagIds.length&&JSON.stringify(afterRow?.pendingTagIds||[])!==JSON.stringify(pendingTagIds))
      if(needIntent&&!orgState.organizationBroken){
        await callOrg({action:'setPendingIntent',session,groupId:wantGroup,tagIds:pendingTagIds})
      }
    }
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
    const forked=await call('fork',{session:parent,expected:source.seq,child,through:through||source.boundary})
    await choose(child,{tutorial:source.tutorial})
    if(forked?.groupAttachSkipped==='LIMIT')toast('已分支 · 原会话组已满 50 条上限，未自动入组',null,null,4200)
    else toast('已分支 · 按需重新选择交接内容')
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
    const rows=await list()
    if(verb==='archive'){
      const active=row.session===session
      if(active)await resumeWork(rows)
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
        if(updated.find(r=>r.session===session)?.archived&&verb==='archive')await resumeWork(updated)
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
  const curRow=session&&!state.hasTurns?directory.find(r=>r.session===session):null
  const pg=curRow?.pendingGroupId||'',pt=curRow?.pendingTagIds||[]
  const pgGroup=pg?orgState.groups.find(g=>g.id===pg):null
  const unique=[...new Map(items.map(t=>[t.workspace,t])).values()]
  const options=unique.map(row=>{
    const name=projectTitle(row)
    const clash=unique.filter(t=>projectTitle(t)===name).length>1
    const keepGroup=pgGroup&&(!pgGroup.anchoredWorkspace||pgGroup.anchoredWorkspace===row.workspace)?pg:''
    return [name+(clash?' · '+row.workspace.slice(0,6):''),
      ()=>row.workspace===state.workspace?openPanel('files'):startSession({projectSession:row.session,carry:true,pendingGroupId:keepGroup,pendingTagIds:keepGroup?pt:[]}),row.workspace===state.workspace]
  })
  pop($('chooseProject'),[
    ['对话',()=>state.bound?startSession({carry:true,pendingGroupId:pg,pendingTagIds:pt}):input.focus(),!state.bound],...options,
    ['添加项目…',()=>addProject(true)]
  ])
}
// D-106 (#261). Session organization helpers, top sibling switcher bar, pending intent chip & lightweight tag/group modals.
async function callOrg(payload){
  if(spacePaused())throw Error('STORAGE_PAUSED')
  try{
    const res=await call('organization',{expectedOrgRevision:orgState.orgRevision,...payload})
    await list()
    return res
  }catch(e){
    if(e?.message==='STALE'||e?.message==='BUSY')await list().catch(()=>{})
    throw e
  }
}
// Keep the revision shown when the dialog opened. Only this dialog's own writes
// advance it. Background refreshes and other windows cannot renew a stale choice.
function orgDialogWriter(){
  let expectedOrgRevision=orgState.orgRevision
  return async payload=>{
    const result=await callOrg({...payload,expectedOrgRevision})
    expectedOrgRevision=result.orgRevision
    return result
  }
}
function renderPendingOrgChip(){
  const chip=$('pendingOrgChip')
  if(!chip)return
  const curRow=session&&state&&!state.hasTurns?directory.find(r=>r.session===session):null
  const pg=curRow?.pendingGroupId||''
  const group=pg?orgState.groups.find(g=>g.id===pg):null
  chip.hidden=!group
  if(group){
    const tagMap=new Map(orgState.tags.map(t=>[t.id,t.name]))
    const names=(curRow.pendingTagIds||[]).map(tid=>tagMap.get(tid)).filter(Boolean)
    $('pendingOrgName').textContent=names.length?group.name+' · '+names.join('、'):'将加入「'+group.name+'」'
    chip.title='首次发送后自动加入会话组「'+group.name+'」'+(names.length?'并贴上标签：'+names.join('、'):'（点击可预选标签）')
  }
  syncActiveTags()
}
async function clearPendingOrg(){
  if(!session||orgState.organizationBroken)return
  await callOrg({action:'setPendingIntent',session,groupId:null,tagIds:[]})
  renderPendingOrgChip()
  input.focus({preventScroll:true})
}
function renderGroupBar(){
  const bar=$('groupBar')
  if(!bar)return
  const curRow=session?directory.find(r=>r.session===session):null
  const gid=curRow?.groupId||null
  const group=gid?orgState.groups.find(g=>g.id===gid):null
  bar.hidden=!group
  if(!group){bar.replaceChildren();return}
  const tagMap=new Map(orgState.tags.map(t=>[t.id,t]))
  const members=directory.filter(r=>!r.blank&&r.groupId===group.id&&(!r.archived||r.session===session)).sort((a,b)=>{
    const ap=Number(!!a.pinned&&!a.archived),bp=Number(!!b.pinned&&!b.archived)
    if(ap!==bp)return bp-ap
    const apr=group.preferredTagId&&a.tagIds?.includes(group.preferredTagId)?1:0
    const bpr=group.preferredTagId&&b.tagIds?.includes(group.preferredTagId)?1:0
    if(apr!==bpr)return bpr-apr
    const dt=(Date.parse(b.updated)||0)-(Date.parse(a.updated)||0)
    if(dt!==0)return dt
    return a.session<b.session?-1:a.session>b.session?1:0
  })

  const head=node('span',null,'gbGroupName')
  if(group.pinned)head.append(symbol('pin'))
  head.append(node('span',group.name,'gbGroupText'))
  head.title='会话组：'+group.name+'（'+members.length+' 条会话）'

  const track=node('div',null,'gbTrack')
  track.setAttribute('role','list')
  for(const row of members){
    const pill=node('button',null,'gbPill')
    pill.type='button'
    pill.dataset.session=row.session
    if(row.session===session)pill.setAttribute('aria-current','page')
    if(row.pending)pill.append(node('span',null,'gbDot waiting'))
    else if(row.busy)pill.append(node('span',null,'gbDot active'))
    if(row.agent&&localIcons[row.agent])pill.append(symbol(localIcons[row.agent]))
    const rowTags=(row.tagIds||[]).filter(tid=>tagMap.has(tid))
    const primaryTid=(group.preferredTagId&&rowTags.includes(group.preferredTagId))?group.preferredTagId:rowTags[0]
    if(primaryTid){
      const isPref=primaryTid===group.preferredTagId
      pill.append(node('span',tagMap.get(primaryTid).name,'gbTag'+(isPref?' pref':'')))
    }
    pill.append(node('span',row.title||'新会话','gbTitle'))
    const agentLabel=localNames[row.agent]||(row.agent==='liupei'?'六辔 Agent':'Longe Agent')
    const place=row.workspace?projectTitle(row):'未绑定项目'
    const tagList=rowTags.map(tid=>tagMap.get(tid).name).join('、')
    pill.title=[row.title||'新会话',agentLabel,row.modelLabel,tagList?'标签：'+tagList:'',place].filter(Boolean).join('\n')
    pill.disabled=!!row.broken
    pill.onclick=guard(async()=>{
      if(row.session!==session)await choose(row.session)
      else takeFocus()
    })
    track.append(pill)
  }

  const acts=node('div',null,'gbActions')
  const addBtn=button('在此会话组新建会话',()=>newInGroup(group.id),'gbIconBtn','plus')
  addBtn.disabled=orgState.organizationBroken||spacePaused()
  const moreBtn=button('会话组操作',()=>{
    const can=!orgState.organizationBroken&&!spacePaused()
    pop(moreBtn,[
      ['管理当前会话标签…',()=>openTagDialog([session]),false,!can||!session||!!state?.archived||!!state?.readOnly],
      ['设为首选标签…',()=>setPreferredTagDialog(group.id),false,!can],
      ['重命名组',()=>renameGroupDialog(group.id),false,!can],
      [group.pinned?'取消置顶':'置顶分组',()=>callOrg({action:'pinGroup',groupId:group.id,pinned:!group.pinned}),false,!can],
      null,
      ['移出当前会话',()=>removeFromGroupAction(session),false,!can||!session||!!state?.archived],
      ['拆散分组',()=>disbandGroupAction(group.id),false,!can],
      ['归档整组',()=>archiveGroupDialog(group.id),false,!can||!directory.some(r=>r.groupId===group.id&&!r.archived&&!r.broken&&!r.blank)]
    ])
  },'gbIconBtn','more')
  moreBtn.setAttribute('aria-haspopup','menu')
  acts.append(addBtn,moreBtn)
  // This runs with every step of a running task. A press on a bar that is drawn anew meanwhile would be lost.
  const next=bar.cloneNode(false)
  next.append(head,track,acts)
  if(bar.dataset.group===group.id&&bar.innerHTML===next.innerHTML)return
  bar.dataset.group=group.id
  bar.replaceChildren(...next.childNodes)
}
async function newInGroup(groupId){
  await list()
  const group=orgState.groups.find(g=>g.id===groupId)
  if(!group)throw Error('STALE')
  let projectSession
  if(group.anchoredWorkspace){
    projectSession=directory.find(r=>!r.tutorial&&!r.broken&&!r.archived&&!r.readOnly&&r.workspace===group.anchoredWorkspace)?.session
  }
  await startSession({projectSession,pendingGroupId:groupId})
}
async function removeFromGroupAction(targetSession){
  await callOrg({action:'removeFromGroup',session:targetSession})
  toast('已移出会话组，原有标签已保留')
}
async function restoreDisbandedGroup(snapshot,expectedOrgRevision){
  if(!snapshot)return
  await callOrg({action:'restoreGroup',snapshot,expectedOrgRevision})
  toast('已恢复会话组「'+snapshot.name+'」')
}
async function disbandGroupAction(groupId){
  const res=await callOrg({action:'disbandGroup',groupId})
  toast('已拆散会话组，成员标签已保留','撤销',()=>restoreDisbandedGroup(res.snapshot,res.orgRevision),7000)
}
async function renameGroupDialog(groupId){
  await list()
  const saveOrg=orgDialogWriter()
  const group=orgState.groups.find(g=>g.id===groupId)
  if(!group)throw Error('STALE')
  const field=node('input')
  field.maxLength=128;field.value=group.name;field.setAttribute('aria-label','会话组名称')
  modal('重命名会话组',[field],'保存',async()=>{
    if(!field.value.trim())throw Error('BAD_INPUT')
    await saveOrg({action:'renameGroup',groupId,name:field.value.trim()})
    toast('已重命名会话组')
  })
  const save=$('organizerActions').lastChild
  const check=()=>{save.disabled=!field.value.trim()}
  field.oninput=check
  field.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&!save.disabled)save.click()}
  check();field.focus();field.select()
}
async function setPreferredTagDialog(groupId){
  await list()
  const saveOrg=orgDialogWriter()
  const group=orgState.groups.find(g=>g.id===groupId)
  if(!group)throw Error('STALE')
  const box=node('div',null,'orgChoiceList')
  let picked=group.preferredTagId||''
  const btns=[]
  const paint=()=>{for(const [val,b] of btns)b.setAttribute('aria-pressed',String(val===picked))}
  const addOpt=(val,label)=>{
    const b=node('button',label,'outline orgGroupChoice')
    b.type='button'
    b.onclick=()=>{picked=val;paint()}
    btns.push([val,b])
    box.append(b)
  }
  addOpt('','不设首选标签（按最近更新直达）')
  for(const t of orgState.tags)addOpt(t.id,t.name)
  paint()
  const note=orgState.tags.length?node('p','收起会话组时，单击组行会优先直达带有首选标签的活跃会话。'):
    node('p','还没有自定义标签。先给会话打标签或在「设置 → 通用」中新建标签。')
  modal('设置首选标签 · '+group.name,[note,box],'保存',async()=>{
    await saveOrg({action:'setPreferredTag',groupId,tagId:picked||null})
    toast(picked?'已更新首选标签':'已取消首选标签')
  })
}
async function createGroupDialog(sessionIds){
  await list()
  const saveOrg=orgDialogWriter()
  const unique=[...new Set(sessionIds||[])]
  const rows=unique.map(sid=>directory.find(r=>r.session===sid)).filter(Boolean)
  if(!rows.length||rows.length!==unique.length)throw Error('STALE')
  const workspaces=new Set(rows.map(r=>r.workspace).filter(Boolean))
  if(workspaces.size>1)throw Error('CROSS_PROJECT')
  const field=node('input')
  field.maxLength=128
  field.value=(rows[0].title||'新会话组').slice(0,32)
  field.setAttribute('aria-label','会话组名称')
  const prefWrap=node('div',null,'orgField')
  let prefSelect=null
  if(orgState.tags.length){
    prefWrap.append(node('label','首选标签（可选）'))
    prefSelect=node('select')
    const none=node('option','不设首选标签');none.value='';prefSelect.append(none)
    for(const t of orgState.tags){
      const opt=node('option',t.name);opt.value=t.id;prefSelect.append(opt)
    }
    prefWrap.append(prefSelect)
  }
  const summary=node('p','将 '+rows.length+' 条会话聚成一组（同项目或未绑定对话；不共享目录权限与隐藏历史）。')
  modal('新建会话组',[summary,field,...(prefSelect?[prefWrap]:[])],'创建会话组',async()=>{
    if(!field.value.trim())throw Error('BAD_INPUT')
    const res=await saveOrg({action:'createGroup',name:field.value.trim(),sessions:unique,preferredTagId:prefSelect?.value||null})
    toast('已创建会话组「'+res.group.name+'」')
  })
  const save=$('organizerActions').lastChild
  const check=()=>{save.disabled=!field.value.trim()}
  field.oninput=check
  field.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&!save.disabled)save.click()}
  check();field.focus();field.select()
}
async function joinGroupDialog(targetSession){
  await list()
  const saveOrg=orgDialogWriter()
  const row=directory.find(r=>r.session===targetSession)
  if(!row)throw Error('STALE')
  const compatible=orgState.groups.filter(g=>{
    const members=directory.filter(r=>r.groupId===g.id)
    if(members.length>=50)return false
    if(!row.workspace)return true
    if(g.anchoredWorkspace)return g.anchoredWorkspace===row.workspace
    return !members.some(m=>m.broken)
  })
  const box=node('div',null,'orgChoiceList')
  for(const g of compatible){
    const b=button(g.name+'（'+directory.filter(r=>r.groupId===g.id&&!r.archived).length+' 条）',async()=>{
      $('organizer').close()
      await saveOrg({action:'addToGroup',groupId:g.id,sessions:[targetSession]})
      toast('已加入会话组「'+g.name+'」')
    },'outline orgGroupChoice')
    box.append(b)
  }
  const createBtn=button('+ 新建会话组…',()=>{
    $('organizer').close()
    return createGroupDialog([targetSession])
  },'outline orgGroupChoice')
  box.append(createBtn)
  modal('加入会话组',[node('p',compatible.length?'选择一个兼容的会话组，或新建分组：':'当前没有兼容的会话组，可直接新建分组：'),box],null)
}
async function openTagDialog(sessionIds,{pending=false}={}){
  await list()
  const saveOrg=orgDialogWriter()
  const unique=[...new Set(sessionIds||[])]
  const rows=unique.map(sid=>directory.find(r=>r.session===sid)).filter(Boolean)
  if(!rows.length||rows.length!==unique.length)throw Error('STALE')
  const single=rows.length===1
  const initial=single?(pending?(rows[0].pendingTagIds||[]):(rows[0].tagIds||[])):[]
  const picked=new Set(initial)
  const body=node('div',null,'orgTagModal')
  const countEl=node('p','','orgTagCount')
  const grid=node('div',null,'orgTagGrid')
  const quickRow=node('div',null,'orgQuickAdd')
  const quickInput=node('input')
  quickInput.type='text';quickInput.maxLength=24;quickInput.placeholder='新建标签（1–24 字）'
  quickInput.setAttribute('aria-label','新建标签名称')
  const quickBtn=button('新建',async()=>{
    const clean=quickInput.value.trim()
    if(!clean)return
    const res=await saveOrg({action:'createTag',name:clean})
    quickInput.value=''
    if(picked.size<5)picked.add(res.tag.id)
    paintTags()
  },'outline')
  quickInput.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&quickInput.value.trim()){e.preventDefault();quickBtn.click()}}
  quickRow.append(quickInput,quickBtn)
  const suggestWrap=node('div',null,'orgSuggestRow')

  const paintTags=()=>{
    countEl.textContent=single?'已选 '+picked.size+' / 5 枚标签':'将为 '+rows.length+' 条会话追加/同步所选标签（最多 5 枚）'
    grid.replaceChildren()
    for(const t of orgState.tags){
      const on=picked.has(t.id)
      const b=node('button',t.name,'outline orgTagBtn')
      b.type='button'
      b.setAttribute('aria-pressed',String(on))
      b.disabled=!on&&picked.size>=5
      b.onclick=()=>{
        if(picked.has(t.id))picked.delete(t.id)
        else if(picked.size<5)picked.add(t.id)
        paintTags()
        grid.querySelectorAll('button')[orgState.tags.indexOf(t)]?.focus({preventScroll:true})
      }
      grid.append(b)
    }
    suggestWrap.hidden=orgState.tags.length>0
    if(!orgState.tags.length){
      suggestWrap.replaceChildren(node('span','首次使用可一键创建：','secondary'))
      for(const word of ['设计','实现','Review','验证']){
        const chip=button('+ '+word,async()=>{
          const res=await saveOrg({action:'createTag',name:word})
          if(picked.size<5)picked.add(res.tag.id)
          paintTags()
        },'outline orgSuggestChip')
        suggestWrap.append(chip)
      }
    }
  }
  paintTags()
  body.append(countEl,grid,quickRow,suggestWrap)
  modal(single?'管理会话标签':'批量打标签',[body],'保存',async()=>{
    const ordered=orgState.tags.map(t=>t.id).filter(tid=>picked.has(tid))
    if(pending&&single){
      const cur=directory.find(r=>r.session===unique[0])
      await saveOrg({action:'setPendingIntent',session:unique[0],groupId:cur?.pendingGroupId||null,tagIds:ordered})
      renderPendingOrgChip()
      toast('已更新待贴标签')
      return
    }
    if(single){
      await saveOrg({action:'setSessionTags',session:unique[0],tagIds:ordered})
      toast('已更新会话标签')
      return
    }
    let done=0
    for(const sid of unique){
      if(aborted)break
      const r=directory.find(x=>x.session===sid)
      if(!r||r.archived||r.broken||r.readOnly)continue
      const merged=[...new Set([...(r.tagIds||[]),...ordered])]
      if(merged.length>5)continue
      await saveOrg({action:'setSessionTags',session:sid,tagIds:merged})
      done++
    }
    toast('已为 '+done+' 条会话更新标签'+(done<unique.length?'，另有 '+(unique.length-done)+' 条只读或超出 5 枚上限，未改动':''))
  })
}
async function undoArchiveGroup(archivedIds,versions){
  if(!archivedIds?.length)return
  const rows=await list()
  let restored=0
  for(const sid of archivedIds){
    const r=rows.find(x=>x.session===sid)
    // A later restore/archive cycle belongs to a different action.
    if(!r?.archived||r.seq!==versions.get(sid))continue
    await call('organize',{session:sid,expected:r.seq,action:'restore'})
    restored++
  }
  await list()
  toast('已恢复 '+restored+' 条会话'+(restored<archivedIds.length?'，其余已更改，未恢复':''))
}
async function archiveGroupDialog(groupId){
  await list()
  const saveOrg=orgDialogWriter()
  const group=orgState.groups.find(g=>g.id===groupId)
  if(!group)throw Error('STALE')
  const members=directory.filter(r=>r.groupId===groupId&&!r.archived&&!r.broken&&!r.blank)
  if(!members.length){toast('组内没有可归档的活跃会话');return}
  const showBusy=()=>{
    const names=directory.filter(r=>r.groupId===groupId&&(r.busy||r.orphan)).map(r=>r.title||'新会话')
    if(!names.length)return false
    alertBox('正在执行或已中断的会话有「'+names.join('」、「')+'」。请先停止或处理后再归档整组。')
    return true
  }
  if(showBusy())return
  const ul=node('ul')
  for(const r of members)ul.append(node('li',r.title||'新会话'))
  modal('归档整组「'+group.name+'」？',[node('p','将依次归档组内 '+members.length+' 条活跃会话（保留标签与分组归属，可一键撤销）：'),ul],'归档整组',async()=>{
    const payloadMembers=members.map(r=>({session:r.session,expected:r.seq}))
    let res
    try{res=await saveOrg({action:'archiveGroup',groupId,members:payloadMembers})}
    catch(e){if(e?.message==='BUSY'&&showBusy())return;throw e}
    const versions=new Map(payloadMembers.map(m=>[m.session,m.expected+1]))
    const archived=res.archived||[],failed=res.failed||[],remaining=res.remaining||[]
    // D-33. saveOrg has just read the list. Reading it again would leave time for a click that this would then undo.
    if(session&&archived.includes(session))await resumeWork(directory)
    else if(session)await fresh()
    if(failed.length||res.stopped||remaining.length){
      const reason=msg(res.stopped||failed[0]?.code||'STORAGE')
      toast('已归档 '+archived.length+' 条'+(failed.length?'，失败 '+failed.length+' 条':'，写入中断')+'（'+reason+'），剩余 '+remaining.length+' 条未处理',
        archived.length?'撤销已归档':null,archived.length?()=>undoArchiveGroup(archived,versions):null,8000)
    }else{
      toast('已归档整组（'+archived.length+' 条会话）','撤销',()=>undoArchiveGroup(archived,versions),7000)
    }
  })
}
async function handleOrgSelection(selection){
  if(sending||pending||opening||aborted||composing)return
  if(spacePaused())throw Error('STORAGE_PAUSED')
  await flush()
  if(dirty||conflict||aborted)return
  switch(selection.op){
    case 'newInGroup':return newInGroup(selection.groupId)
    case 'createGroup':return createGroupDialog(selection.sessions)
    case 'joinGroup':return joinGroupDialog(selection.session)
    case 'addToGroup':{
      await callOrg({action:'addToGroup',groupId:selection.groupId,sessions:selection.sessions})
      toast('已加入会话组')
      return
    }
    case 'removeFromGroup':return removeFromGroupAction(selection.session)
    case 'renameGroup':return renameGroupDialog(selection.groupId)
    case 'pinGroup':{
      await callOrg({action:'pinGroup',groupId:selection.groupId,pinned:!!selection.pinned})
      toast(selection.pinned?'已置顶会话组':'已取消置顶')
      return
    }
    case 'setPreferredTag':return setPreferredTagDialog(selection.groupId)
    case 'disbandGroup':return disbandGroupAction(selection.groupId)
    case 'archiveGroup':return archiveGroupDialog(selection.groupId)
    case 'manageTags':return openTagDialog([selection.session])
    case 'batchTag':return openTagDialog(selection.sessions)
  }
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
    // R-23, D-96, #147. The Host calls iframe.focus() before posting action:'focus', but MessageChannel
    // can arrive before the frame's focus event. Focus #input only if that transfer actually lands here.
    focusComposerIfOwned()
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
  if(selection.action==='org'){
    if(unsettled()){queuedOpen=selection;return}
    return handleOrgSelection(selection)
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
    if(selection.kind==='scrollMessage'&&selection.seq)return scrollMessageTo(selection.seq)
    if(selection.kind==='goMessage'&&selection.seq)return goMessage(selection.seq,selection.focus!==false)
    if(selection.kind==='openAttachment'&&selection.file)return openAttachment(selection.file)
    if(selection.kind==='presentMaterial'&&selection.id)return present('material',selection.id)
    if(selection.kind==='openTypesetSetup'&&selection.manuscriptId&&typeof window.Longe?.openTypesetSetup==='function'){
      return window.Longe.openTypesetSetup(selection.manuscriptId,selection.action)
    }
    if(selection.kind==='openReference'&&selection.uri&&typeof window.Longe?.openReference==='function'){
      const res=await window.Longe.openReference(selection.uri)
      if(res?.code==='DETACHED_WINDOW')toast(res.message)
      return
    }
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
  // Skills R-10. Queue while an earlier navigation or send is settling, including cold boot.
  if(selection.action==='createSkill'){
    if(unsettled()){queuedOpen=selection;return}
    if(presenting||composing){toast('请先完成当前操作，再点「创建技能」。');return}
    if(/^ai[.]longe[.]jineng@[a-f0-9]{64}$/.test(selection.provider))return startSession({creatorProvider:selection.provider})
    return alertBox('技能库身份已变，请重新打开技能库。')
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
  const curRow=session?directory.find(r=>r.session===session):null
  const canOrg=sent&&!state.tutorial&&!state.archived&&!orgState.organizationBroken&&!spacePaused()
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
    canOrg&&['管理标签…',()=>openTagDialog([session])],
    canOrg&&!curRow?.groupId&&orgState.groups.length>0&&['加入会话组…',()=>joinGroupDialog(session)],
    canOrg&&!curRow?.groupId&&['新建会话组…',()=>createGroupDialog([session])],
    canOrg&&!!curRow?.groupId&&['移出会话组',()=>removeFromGroupAction(session)],
    sent&&['重命名会话',()=>change('rename')],
    sent&&[state.pinned?'取消置顶':'置顶会话',()=>change(state.pinned?'unpin':'pin')],
    can&&state.hasTurns&&['分叉会话',()=>forkSession(session)],
    session&&['下载会话日志',()=>present('export')],
    can&&['反馈',feedback],
    sent&&!state.tutorial&&['归档会话',()=>change('archive')],
    ['会话详情',()=>openPanel('info')],['文件',()=>openPanel('files')],['轨迹',()=>openPanel('trace')],['交付物',()=>openPanel('results')],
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
