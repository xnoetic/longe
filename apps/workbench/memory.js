// M11 (#215), D-102, Memory R-1..R-8, A-1, A-3..A-12.
// Desktop workbench memory UI:
// - Live cache resolved from SQLite (`memoryList`), ensuring zero prose in session journal (.events)
// - Inline `memorySaved` bar (source + edit + one-click undo) & non-blocking `memoryProposed` card (external warning + promote/ignore)
// - `<dialog id="memoryDialog">` with fixed geometry, custom accessible controls (zero native select/search/switch),
//   Active memories, Pending Candidates (monotonic floor), and 30-day Soft Archive restore (LIFO / diff confirm).

const memCatLabels={preference:'偏好',context:'背景',lesson:'经验',status:'状态'}
const memCatHints={preference:'长期有效，不衰减',context:'个人或项目背景，低衰减',lesson:'避坑与经验，低衰减',status:'阶段进展，快衰减'}
const memSensLabels={Public:'公开',Internal:'内部',Confidential:'机密',Secret:'绝密'}
const memSensOrder=['Public','Internal','Confidential','Secret']

const memoryCache={
  loaded:false,
  sessionId:null,
  autoSaveEnabled:true,
  sessionIncognito:false,
  crossProjectArchiveSearch:false,
  activeScopeKind:'global',
  activeScopeId:'',
  activeProjectName:'',
  pinnedBytesUsed:0,
  pinnedBytesLimit:2048,
  candidateQueueLimit:50,
  memories:[],
  candidates:[],
  archivedBatches:[],
  byId:new Map(),
  candById:new Map()
}

let memDialogTab='active'
let memFilterScope='all'
let memFilterCat='all'
let memSearchTerm=''
let memAddOpen=false
let memAddDraft={content:'',category:'preference',scopeKind:null,sensitivityLevel:'Public',pinned:false}
let memEditingId=null
let memPromotingCandId=null
let memStatusMsg=''
let memStatusError=false
let memDiffConfirmBatchId=null
let memDiffConfirmSummary=''
let memExportState=null
let memOpenPopup=null
let memPopupDismissed=false
let memScrollView=''

function memSensRank(level){
  const i=memSensOrder.indexOf(level||'Public')
  return i<0?0:i
}

function memSensClass(level){
  if(level==='Secret')return 'memTag memTagSensSecret'
  if(level==='Confidential'||level==='Internal')return 'memTag memTagSensHigh'
  return 'memTag'
}

function formatMemDate(iso){
  if(!iso)return ''
  try{
    return new Date(iso).toLocaleString('zh-CN',{year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit'})
  }catch{return String(iso).slice(0,16)}
}

function formatAnchorLine(item){
  const a=item?.originAnchors
  if(!a||!a.anchors?.length)return ''
  const resolved=a.anchors.map(x=>x.phrase+' → '+x.resolvedDate).join('，')
  return '时间锚定：'+resolved+(a.baseDate?'（基准 '+a.baseDate+'）':'')
}

function closeMemPopup(restore=false){
  const last=memOpenPopup
  memOpenPopup=null
  if(!last)return false
  if(last.popup.isConnected){
    try{if(last.popup.matches(':popover-open'))last.popup.hidePopover()}catch{}
    last.popup.remove()
  }
  last.trigger.setAttribute('aria-expanded','false')
  if(restore&&last.trigger.isConnected)last.trigger.focus({preventScroll:true})
  return true
}

function showMemPopup(trigger,popup){
  closeMemPopup(false)
  popup.popover='manual'
  const host=trigger.closest('dialog')||document.body
  host.append(popup)
  popup.showPopover()
  const r=trigger.getBoundingClientRect(),gap=4,edge=8
  popup.style.minWidth=Math.max(140,Math.round(r.width))+'px'
  const below=innerHeight-r.bottom-gap-edge,above=r.top-gap-edge
  const up=popup.offsetHeight>below&&above>below
  popup.style.maxHeight=Math.max(120,Math.min(280,up?above:below))+'px'
  const w=popup.offsetWidth,h=popup.offsetHeight
  popup.style.left=Math.max(edge,Math.min(innerWidth-w-edge,r.left))+'px'
  popup.style.top=(up?Math.max(edge,r.top-gap-h):Math.min(innerHeight-h-edge,r.bottom+gap))+'px'
  trigger.setAttribute('aria-expanded','true')
  memOpenPopup={trigger,popup,top:r.top}
}

function makeMemSelect(idName,labelText,options,selectedValue,onChange){
  const box=node('div',null,'memFormField')
  const lbl=node('label',labelText,'memFieldLabel')
  lbl.htmlFor=idName

  const btn=node('button',null,'memSelect')
  btn.type='button'
  btn.id=idName
  btn.setAttribute('role','combobox')
  btn.setAttribute('aria-haspopup','listbox')
  btn.setAttribute('aria-expanded','false')

  const shown=node('span',null,'memSelectText')
  btn.append(shown,symbol('down'))

  const normalized=options.map(opt=>Array.isArray(opt)?{value:opt[0],label:opt[1],hint:opt[2]||''}:opt)
  let current=normalized.some(o=>o.value===selectedValue)?selectedValue:(normalized[0]?.value??'')

  const paint=()=>{
    const match=normalized.find(o=>o.value===current)
    shown.textContent=match?match.label:''
    btn.dataset.value=current
    btn.setAttribute('aria-label',labelText+'：'+shown.textContent)
  }
  Object.defineProperty(btn,'value',{
    get:()=>current,
    set:v=>{
      if(normalized.some(o=>o.value===v)){current=v;paint()}
    }
  })
  paint()

  const open=()=>{
    if(btn.disabled)return
    const popup=node('div',null,'memSelectPopup')
    popup.setAttribute('role','listbox')
    popup.setAttribute('aria-label',labelText)
    popup.tabIndex=-1
    const rows=[]
    let at=-1
    const mark=idx=>{
      if(rows[at])rows[at].el.classList.remove('active')
      at=idx
      const row=rows[at]
      if(!row)return
      row.el.classList.add('active')
      row.el.scrollIntoView({block:'nearest'})
      popup.setAttribute('aria-activedescendant',row.el.id)
    }
    const pick=row=>{
      closeMemPopup(true)
      if(row.opt.value===current)return
      current=row.opt.value
      paint()
      if(onChange)onChange(current)
      btn.dispatchEvent(new Event('change',{bubbles:true}))
    }
    normalized.forEach((opt,idx)=>{
      const el=node('div',null,'memSelectOption')
      el.id=idName+'-opt-'+idx
      el.setAttribute('role','option')
      el.dataset.value=opt.value
      el.setAttribute('aria-selected',String(opt.value===current))
      const textWrap=node('span',null,'memSelectOptText')
      textWrap.append(node('span',opt.label,'memSelectOptLabel'))
      if(opt.hint)textWrap.append(node('span',opt.hint,'memSelectOptHint'))
      el.append(textWrap,symbol('check'))
      const row={el,opt}
      el.onpointermove=()=>{if(rows[at]!==row)mark(idx)}
      el.onclick=()=>pick(row)
      rows.push(row)
      popup.append(el)
    })
    showMemPopup(btn,popup)
    const curIdx=Math.max(0,rows.findIndex(r=>r.opt.value===current))
    mark(curIdx)
    popup.focus({preventScroll:true})
    popup.onkeydown=e=>{
      if(e.isComposing)return
      if(e.key==='ArrowDown')mark((at+1)%rows.length)
      else if(e.key==='ArrowUp')mark((at-1+rows.length)%rows.length)
      else if(e.key==='Home')mark(0)
      else if(e.key==='End')mark(rows.length-1)
      else if(e.key==='Enter'||e.key===' '){if(rows[at])pick(rows[at])}
      else if(e.key==='Escape'){closeMemPopup(true)}
      else if(e.key==='Tab'){closeMemPopup(true);return}
      else return
      e.preventDefault()
      e.stopPropagation()
    }
  }

  btn.onclick=()=>{if(memOpenPopup?.trigger===btn)closeMemPopup(true);else open()}
  btn.addEventListener('keydown',e=>{
    if((e.key==='ArrowDown'||e.key==='ArrowUp'||e.key===' '||e.key==='Enter')&&memOpenPopup?.trigger!==btn){
      e.preventDefault()
      open()
    }
  })

  box.append(lbl,btn)
  return {box,select:btn}
}

function makeMemSwitch(idName,labelText,checked,onToggle){
  const sw=node('button',null,'memSwitch')
  sw.type='button'
  if(idName)sw.id=idName
  sw.setAttribute('role','switch')
  sw.setAttribute('aria-label',labelText)
  sw.setAttribute('aria-checked',String(!!checked))
  sw.append(node('span'))
  sw.onclick=()=>{
    if(sw.disabled)return
    const next=sw.getAttribute('aria-checked')!=='true'
    sw.setAttribute('aria-checked',String(next))
    if(onToggle)onToggle(next,sw)
  }
  return sw
}

function syncMemoryHeader(){
  const memBtn=$('openMemory')
  const badge=$('memoryPendingBadge')
  const incog=$('incognitoBadge')
  const m=state?.memory
  if(memBtn)memBtn.hidden=!!state?.tutorial
  const pendingCount=memoryCache.loaded?memoryCache.candidates.length:(m?.pendingCandidateCount||0)
  if(badge){
    badge.textContent=String(pendingCount)
    badge.hidden=pendingCount<=0||!!state?.tutorial
  }
  if(incog){
    incog.hidden=!m?.incognito
  }
}

async function refreshMemoryCache(silent=true){
  if(aborted)return memoryCache
  try{
    const data=await call('memoryList',{session:session||null,includeArchived:true})
    memoryCache.loaded=true
    memoryCache.sessionId=session||null
    memoryCache.autoSaveEnabled=data.autoSaveEnabled!==false
    memoryCache.sessionIncognito=!!data.sessionIncognito
    memoryCache.crossProjectArchiveSearch=!!data.crossProjectArchiveSearch
    memoryCache.activeScopeKind=data.activeScopeKind||'global'
    memoryCache.activeScopeId=data.activeScopeId||''
    memoryCache.activeProjectName=data.activeProjectName||''
    memoryCache.pinnedBytesUsed=Number(data.pinnedBytesUsed||0)
    memoryCache.pinnedBytesLimit=Number(data.pinnedBytesLimit||2048)
    memoryCache.candidateQueueLimit=Number(data.candidateQueueLimit||50)
    memoryCache.memories=Array.isArray(data.memories)?data.memories:[]
    memoryCache.candidates=Array.isArray(data.candidates)?data.candidates:[]
    memoryCache.archivedBatches=Array.isArray(data.archivedBatches)?data.archivedBatches:[]
    memoryCache.byId=new Map(memoryCache.memories.map(x=>[x.memoryId,x]))
    memoryCache.candById=new Map(memoryCache.candidates.map(x=>[x.candidateId,x]))
    if(memoryCache.activeScopeKind!=='project'&&memFilterScope==='project')memFilterScope='all'
    syncMemoryHeader()
    refreshInlineMemoryCards()
    if($('memoryDialog')?.open)renderMemoryDialog()
  }catch(e){
    if(!silent)setMemStatus(msg(e),true)
  }
  return memoryCache
}

// A failure inside the open dialog is reported there. The page banner sits behind the backdrop.
function memAction(action){return async(...args)=>{
  try{await action(...args)}
  catch(e){
    if(!$('memoryDialog')?.open)throw e
    if(!aborted)setMemStatus(msg(e),true)
  }
}}
const memGuard=action=>guard(memAction(action))
const memButton=(label,action,cls)=>button(label,memAction(action),cls)

function setMemStatus(text,isErr=false){
  memStatusMsg=text||''
  memStatusError=!!isErr
  const wrap=$('memStatusWrap')
  const el=$('memStatusLine')
  if(el){
    el.textContent=memStatusMsg
    el.className='memStatusLine'+(memStatusError?' error':'')
  }
  if(wrap){
    wrap.hidden=!memStatusMsg
    wrap.dataset.tone=memStatusError?'error':'ok'
  }
}

const calRecurrenceLabels={none:'单次',daily:'每天',weekly:'每周',monthly:'每月',yearly:'每年',lunar_yearly:'农历每年'}
const calRemStoreKey='longe:calRemResolved'
const calReminderResolved=(()=>{
  const m=new Map()
  try{
    const raw=JSON.parse(sessionStorage.getItem(calRemStoreKey)||'{}')
    if(raw&&typeof raw==='object')for(const [k,v] of Object.entries(raw))if(v==='accepted'||v==='dismissed')m.set(k,v)
  }catch{}
  return m
})()
function saveCalRemResolved(id,status){
  calReminderResolved.set(id,status)
  try{sessionStorage.setItem(calRemStoreKey,JSON.stringify(Object.fromEntries(calReminderResolved)))}catch{}
}

function renderCalendarReminderInlineEvent(entry,replay=false){
  const e=entry.item,rem=e.calendarReminder
  if(!rem||$('event-'+entry.seq))return
  if(!replay&&typeof Longe.calendarChanged==='function')Longe.calendarChanged()
  const block=node('article',null,'memInline memProposed')
  block.id='event-'+entry.seq
  block.dataset.kind=e.kind
  if(e.task)block.dataset.task=e.task
  block.dataset.reminderId=rem.reminderId||''
  block.tabIndex=-1

  const paint=()=>{
    block.replaceChildren()
    const resolved=calReminderResolved.get(rem.reminderId)
    if(resolved==='accepted'){
      block.className='memInline memSaved'
      block.textContent=`已放进日历：${rem.date}${rem.time?' '+rem.time:''} · ${rem.title}`
      return
    }
    if(resolved==='dismissed'){
      block.className='memInline memQuiet'
      block.textContent=`已忽略日历提醒提议：${rem.title}`
      return
    }
    block.className='memInline memProposed'
    const head=node('div',null,'memInlineHead')
    head.append(symbol('sparkle'),node('span','日历提醒提议 · 待你确认','memInlineTitle'))
    head.append(node('span',rem.date+(rem.time?' '+rem.time:''),'memTag'))
    if(rem.recurrence&&rem.recurrence!=='none')head.append(node('span',calRecurrenceLabels[rem.recurrence]||rem.recurrence,'memTag'))
    block.append(head)
    block.append(node('p',rem.title,'memInlineBody'))
    if(rem.notes)block.append(node('p','备注：'+rem.notes,'memInlineReason'))
    const acts=node('div',null,'memInlineActions')
    const acceptBtn=button('放进日历',async()=>{
      if(spacePaused())throw Error('STORAGE_PAUSED')
      acceptBtn.disabled=ignoreBtn.disabled=true
      try{
        const res=await Longe.calendarResolveReminder(rem.reminderId,'accept')
        if(res?.status==='not_found'){
          saveCalRemResolved(rem.reminderId,'dismissed')
          paint()
          toast('该条提议已在日历中处理')
          return
        }
        if(!res?.ok)throw Error(res?.errorCode||'UNAVAILABLE')
        saveCalRemResolved(rem.reminderId,'accepted')
        paint()
        toast('已将提醒放进日历')
      }catch(err){
        acceptBtn.disabled=ignoreBtn.disabled=false
        toast(msg(err),true)
      }
    },'primary')
    const ignoreBtn=button('忽略',async()=>{
      acceptBtn.disabled=ignoreBtn.disabled=true
      try{
        const res=await Longe.calendarResolveReminder(rem.reminderId,'dismiss')
        if(res?.status==='accepted'){
          saveCalRemResolved(rem.reminderId,'accepted')
          paint()
          toast('该提醒已在日历中收下，保持有效')
          return
        }
        if(!res?.ok&&res?.status!=='not_found')throw Error(res?.errorCode||'UNAVAILABLE')
        saveCalRemResolved(rem.reminderId,'dismissed')
        paint()
        toast('已忽略该日历提醒提议')
      }catch(err){
        acceptBtn.disabled=ignoreBtn.disabled=false
        toast(msg(err),true)
      }
    },'outline')
    acceptBtn.disabled=spacePaused()
    acts.append(acceptBtn,ignoreBtn)
    block.append(acts)
  }
  paint()
  $('record').append(block)
}

function renderMemoryInlineEvent(entry){
  const e=entry.item,notice=e.memoryNotice
  const block=node('article',null,'memInline')
  block.id='event-'+entry.seq
  block.dataset.kind=e.kind
  if(e.task)block.dataset.task=e.task
  block.tabIndex=-1
  if(notice?.memoryId)block.dataset.memoryId=notice.memoryId
  if(notice?.candidateId)block.dataset.candidateId=notice.candidateId
  if(notice?.sourceSeq!=null)block.dataset.sourceSeq=String(notice.sourceSeq)
  if(notice?.category)block.dataset.category=notice.category
  if(notice?.scopeKind)block.dataset.scopeKind=notice.scopeKind
  if(notice?.sensitivityLevel)block.dataset.sensitivityLevel=notice.sensitivityLevel
  if(notice?.sourceOriginKind)block.dataset.sourceOriginKind=notice.sourceOriginKind
  if(e.kind==='memoryNotice')block.dataset.noticeText=e.text||''

  fillInlineMemoryCard(block)
  $('record').append(block)
  if((e.kind==='memorySaved'||e.kind==='memoryProposed')&&!memoryCache.loaded){
    void refreshMemoryCache(true)
  }
}

function refreshInlineMemoryCards(){
  for(const block of document.querySelectorAll('#record > .memInline')){
    fillInlineMemoryCard(block)
  }
}

function fillInlineMemoryCard(block){
  const kind=block.dataset.kind
  block.replaceChildren()
  if(kind==='memoryNotice'){
    block.className='memInline memQuiet'
    block.textContent=block.dataset.noticeText||'本次受当前模型信任级别限制，少带了较高敏感级别的记忆。'
    return
  }

  if(kind==='memorySaved'){
    const memId=block.dataset.memoryId
    const live=memId?memoryCache.byId.get(memId):null
    if(memoryCache.loaded&&!live){
      block.className='memInline memQuiet'
      block.textContent='已记住的个人记忆已撤销并彻底删除。'
      return
    }
    block.className='memInline memSaved'
    const head=node('div',null,'memInlineHead')
    head.append(symbol('book'),node('span','已记住','memInlineTitle'))
    const cat=live?.category||block.dataset.category||'preference'
    const scope=live?.scopeKind||block.dataset.scopeKind||'global'
    const sens=live?.sensitivityLevel||block.dataset.sensitivityLevel||'Public'
    head.append(node('span',memCatLabels[cat]||cat,'memTag'))
    if(scope==='project')head.append(node('span','当前项目','memTag memTagProject'))
    if(sens&&sens!=='Public')head.append(node('span',memSensLabels[sens]||sens,memSensClass(sens)))
    if(block.dataset.sourceSeq)head.append(node('span','第 #'+block.dataset.sourceSeq+' 条发言','memTag'))
    block.append(head)
    block.append(node('p',live?live.content:'正在读取记忆内容…','memInlineBody'))
    const acts=node('div',null,'memInlineActions')
    const editBtn=button('编辑',()=>{
      memDialogTab='active'
      memEditingId=memId
      return openMemoryDialog()
    },'outline')
    const undoBtn=button('一键撤销',async()=>{
      const res=await call('memoryDelete',{action:'undo',session,memoryId:memId})
      if(!res.ok)throw Error(res.errorCode||'STORAGE')
      await refreshMemoryCache(true)
      toast('已撤销并彻底删除这条记忆')
    },'outline')
    acts.append(editBtn,undoBtn)
    block.append(acts)
    return
  }

  if(kind==='memoryProposed'){
    const candId=block.dataset.candidateId
    const live=candId?memoryCache.candById.get(candId):null
    if(memoryCache.loaded&&!live){
      block.className='memInline memQuiet'
      block.textContent='这条「建议记住」已处理。'
      return
    }
    block.className='memInline memProposed'
    const head=node('div',null,'memInlineHead')
    head.append(symbol('sparkle'),node('span','建议记住 · 待你确认','memInlineTitle'))
    const cat=live?.category||block.dataset.category||'lesson'
    const scope=live?.scopeKind||block.dataset.scopeKind||'global'
    const sens=live?.sensitivityLevel||block.dataset.sensitivityLevel||'Public'
    head.append(node('span',memCatLabels[cat]||cat,'memTag'))
    if(scope==='project')head.append(node('span','当前项目','memTag memTagProject'))
    if(sens&&sens!=='Public')head.append(node('span',memSensLabels[sens]||sens,memSensClass(sens)))
    block.append(head)
    const extWarn=live?!!live.requiresExternalOriginWarning:
      (block.dataset.sourceOriginKind==='ToolOrExternal'||block.dataset.sourceOriginKind==='Mixed'||
       block.dataset.sourceOriginKind==='tool_or_external'||block.dataset.sourceOriginKind==='mixed')
    if(extWarn){
      const warn=node('div',null,'memExtWarn')
      warn.append(symbol('alert'),node('span',live?.externalOriginWarningText||'来自外部/工具输出，非你原话'))
      block.append(warn)
    }
    block.append(node('p',live?live.content:'正在读取建议内容…','memInlineBody'))
    if(live?.reason)block.append(node('p','建议理由：'+live.reason,'memInlineReason'))
    const acts=node('div',null,'memInlineActions')
    const acceptBtn=button('确认记住',async()=>{
      if(spacePaused())throw Error('STORAGE_PAUSED')
      const res=await call('memorySave',{action:'promote',session,candidateId:candId})
      if(!res.ok)throw Error(res.errorCode||'STORAGE')
      await refreshMemoryCache(true)
      toast('已确认并转正为正式记忆')
    },'primary')
    const editBtn=button('编辑后记住',()=>{
      memDialogTab='candidates'
      memPromotingCandId=candId
      return openMemoryDialog()
    },'outline')
    const ignoreBtn=button('忽略',async()=>{
      const res=await call('memoryDelete',{action:'ignore',session,candidateId:candId})
      if(!res.ok)throw Error(res.errorCode||'STORAGE')
      await refreshMemoryCache(true)
      toast('已忽略并删除该建议')
    },'outline')
    acceptBtn.disabled=editBtn.disabled=spacePaused()
    acts.append(acceptBtn,editBtn,ignoreBtn)
    block.append(acts)
  }
}

async function openMemoryDialog(initialTab){
  if(initialTab)memDialogTab=initialTab
  memStatusMsg=''
  memStatusError=false
  memDiffConfirmBatchId=null
  memDiffConfirmSummary=''
  memExportState=null
  memAddOpen=false
  const dlg=$('memoryDialog')
  if(!dlg)return
  await refreshMemoryCache(false)
  if(aborted)return
  renderMemoryDialog()
  if(!dlg.open)dlg.showModal()
}

function setMemoryTab(tab){
  closeMemPopup(false)
  memDialogTab=tab
  memExportState=null
  memEditingId=null
  memPromotingCandId=null
  if(tab!=='active')memAddOpen=false
  renderMemoryDialog()
}

function renderMemoryFooter(){
  const foot=$('memDialogFoot')
  if(!foot)return
  foot.replaceChildren()

  const used=memoryCache.pinnedBytesUsed
  const limit=memoryCache.pinnedBytesLimit||2048
  const ratio=Math.min(100,Math.round(used/limit*100))
  const quota=node('div',null,'memQuota')
  quota.dataset.level=used>=limit?'full':ratio>=85?'warn':'ok'
  quota.title='置顶核心记忆预算：'+used+' / '+limit+' B（'+ratio+'%）'
  const track=node('span',null,'memQuotaTrack')
  track.setAttribute('aria-hidden','true')
  const fill=node('span',null,'memQuotaFill')
  fill.style.width=ratio+'%'
  track.append(fill)
  quota.append(
    node('span','置顶核心','memQuotaLabel'),
    track,
    node('span',used+' / '+limit+' B（'+ratio+'%）','memQuotaNums')
  )

  const autoGroup=node('div',null,'memAutoGroup')
  autoGroup.title='开启后，模型可经原话核验直存偏好，或提交「建议记住」待你确认'
  const autoLbl=node('label','自动记住','memAutoLabel')
  autoLbl.htmlFor='memAutoSwitch'
  const autoSw=makeMemSwitch('memAutoSwitch','自动记住',memoryCache.autoSaveEnabled,memGuard(async next=>{
    const focused=document.activeElement===autoSw
    try{
      const res=await call('memorySave',{action:'settings',session,autoSaveEnabled:next})
      if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
      await refreshMemoryCache(false)
    }finally{
      // Repaint from the saved value: a failed write must not leave the switch flipped.
      renderMemoryFooter()
      if(focused&&document.activeElement===document.body)$('memAutoSwitch')?.focus({preventScroll:true})
    }
    setMemStatus(next?'已开启自动记住。':'已关闭自动记住，仍可手动新建记忆。')
  }))
  autoSw.disabled=spacePaused()
  autoGroup.append(autoLbl,autoSw)

  foot.append(quota,autoGroup)
}

function renderMemoryDialog(){
  const dlg=$('memoryDialog')
  if(!dlg)return
  closeMemPopup(false)

  const scopeBadge=$('memScopePill')
  if(scopeBadge){
    if(memoryCache.sessionIncognito){
      scopeBadge.textContent='无痕会话 · 零记忆'
      scopeBadge.className='memScopePill isIncognito'
      scopeBadge.title='当前为无痕会话，不读取也不自动保存任何记忆'
    }else if(memoryCache.activeScopeKind==='project'){
      const pName=memoryCache.activeProjectName||projectTitle(state)
      scopeBadge.textContent='项目 · '+pName
      scopeBadge.className='memScopePill isProject'
      scopeBadge.title='项目记忆按授权目录身份绑定，绝不写入项目文件夹；若移动或重命名目录，重新授权即可挂回原记忆。'
    }else{
      scopeBadge.textContent='全局个人'
      scopeBadge.className='memScopePill'
      scopeBadge.title='当前会话仅使用全局个人记忆'
    }
  }

  const activeCount=memoryCache.memories.length
  const candCount=memoryCache.candidates.length
  const batchCount=memoryCache.archivedBatches.length
  $('memTabCountActive').textContent=String(activeCount)
  const candCountEl=$('memTabCountCandidates')
  candCountEl.textContent=String(candCount)
  candCountEl.className='memTabCount'+(candCount>0?' warn':'')
  $('memTabCountArchived').textContent=String(batchCount)

  for(const tab of ['active','candidates','archived']){
    const btn=$('memTab-'+tab)
    if(!btn)continue
    const sel=!memExportState&&memDialogTab===tab
    btn.setAttribute('aria-selected',String(sel))
    // The export view selects no tab, yet the tab list must stay reachable by keyboard.
    btn.tabIndex=memDialogTab===tab?0:-1
  }

  const consolidateBtn=$('memConsolidateBtn')
  if(consolidateBtn)consolidateBtn.disabled=spacePaused()||memoryCache.sessionIncognito
  const exportBtn=$('memExportBtn')
  if(exportBtn)exportBtn.setAttribute('aria-expanded',String(!!memExportState))

  const addToggle=$('memAddToggle')
  if(addToggle){
    addToggle.disabled=spacePaused()
    addToggle.setAttribute('aria-expanded',String(memAddOpen&&!memExportState&&memDialogTab==='active'))
  }

  setMemStatus(memStatusMsg,memStatusError)
  renderMemoryFooter()

  // The scroller is rebuilt with its rows. Pinning, deleting or editing far down the list stays there.
  const body=$('memDialogBody')
  const view=memExportState?'export':memDialogTab
  const scrollTop=view===memScrollView?body.querySelector('.memScroll')?.scrollTop||0:0
  memScrollView=view
  body.replaceChildren()

  const banners=[]
  if(spacePaused()){
    const b=node('div',null,'memNoticeBanner')
    b.append(symbol('alert'),node('span','本机存储空间不足，已暂停新的写入、转正与整理；你仍可查看、导出与删除已有记忆。'))
    banners.push(b)
  }
  if(memoryCache.sessionIncognito){
    const b=node('div',null,'memNoticeBanner')
    b.append(symbol('alert'),node('span','当前为无痕会话：不会带入任何记忆，也不允许模型自动写入或提交建议。'))
    banners.push(b)
  }
  if(banners.length){
    const stack=node('div',null,'memBannerStack')
    stack.append(...banners)
    body.append(stack)
  }

  if(memExportState){
    renderExportView(body)
    return
  }

  if(memDialogTab==='active')renderActiveMemoriesTab(body)
  else if(memDialogTab==='candidates')renderCandidatesTab(body)
  else renderArchivedTab(body)
  if(scrollTop)body.querySelector('.memScroll').scrollTop=scrollTop
}

function renderExportView(body){
  const panel=node('section',null,'memExportPanel')
  panel.id='memExportPanel'

  const head=node('div',null,'memExportHead')
  const titleGroup=node('div',null,'memExportTitle')
  titleGroup.append(node('strong','导出个人记忆'))

  const fmtSeg=node('div',null,'memSeg')
  for(const [fmt,label] of [['markdown','Markdown'],['json','JSON']]){
    const b=node('button',label,'memSegBtn')
    b.type='button'
    b.setAttribute('aria-pressed',String(memExportState.format===fmt))
    b.onclick=memGuard(()=>exportMemories(fmt))
    fmtSeg.append(b)
  }
  titleGroup.append(fmtSeg)

  const acts=node('div',null,'memRowActions alwaysSolid')
  const copyBtn=memButton('复制全文',()=>copyValue(memExportState.text),'outline')
  const closeBtn=memButton('收起',()=>{memExportState=null;renderMemoryDialog()},'outline')
  acts.append(copyBtn,closeBtn)
  head.append(titleGroup,acts)

  const wrap=node('div',null,'memExportBody')
  wrap.append(node('pre',memExportState.text,'memExportPre'))
  panel.append(head,wrap)
  body.append(panel)
}

function buildAddMemoryPanel(){
  const panel=node('section',null,'memAddPanel')
  panel.id='memAddPanel'

  const head=node('div',null,'memAddPanelHead')
  head.append(node('span','新建个人记忆','memAddPanelTitle'))
  if(memoryCache.activeScopeKind==='project'){
    head.append(node('span','项目记忆按授权目录身份绑定，不写入项目文件夹','memAddPanelHint'))
  }
  panel.append(head)

  const form=node('div',null,'memForm')
  const ta=node('textarea')
  ta.id='memAddContent'
  ta.setAttribute('aria-label','记忆内容')
  ta.maxLength=8000
  ta.placeholder='写下希望 Longe 记住的长期偏好、项目背景、经验或当前状态…'
  ta.value=memAddDraft.content
  ta.disabled=spacePaused()
  ta.oninput=()=>{memAddDraft.content=ta.value}

  const defaultScope=memoryCache.activeScopeKind==='project'?'project':'global'
  if(!memAddDraft.scopeKind||(memAddDraft.scopeKind==='project'&&memoryCache.activeScopeKind!=='project')){
    memAddDraft.scopeKind=defaultScope
  }

  const grid=node('div',null,'memFormGrid')
  const catSel=makeMemSelect('memAddCategory','分类',[
    {value:'preference',label:'偏好',hint:memCatHints.preference},
    {value:'context',label:'背景',hint:memCatHints.context},
    {value:'lesson',label:'经验',hint:memCatHints.lesson},
    {value:'status',label:'状态',hint:memCatHints.status}
  ],memAddDraft.category,v=>{memAddDraft.category=v})

  const scopeOpts=[{value:'global',label:'全局个人',hint:'在所有会话中可用'}]
  if(memoryCache.activeScopeKind==='project'){
    scopeOpts.push({value:'project',label:'当前项目',hint:memoryCache.activeProjectName||'当前工作区'})
  }
  const scopeSel=makeMemSelect('memAddScope','作用域',scopeOpts,memAddDraft.scopeKind,v=>{memAddDraft.scopeKind=v})

  const sensSel=makeMemSelect('memAddSensitivity','敏感级别',
    memSensOrder.map(s=>({value:s,label:memSensLabels[s]})),
    memAddDraft.sensitivityLevel,v=>{memAddDraft.sensitivityLevel=v})

  catSel.select.disabled=scopeSel.select.disabled=sensSel.select.disabled=spacePaused()
  grid.append(catSel.box,scopeSel.box,sensSel.box)

  const foot=node('div',null,'memFormFoot')
  const pinRow=node('label',null,'memSwitchRow'+(spacePaused()?' disabled':''))
  pinRow.htmlFor='memAddPinSwitch'
  const pinSw=makeMemSwitch('memAddPinSwitch','置顶到核心区',memAddDraft.pinned,next=>{memAddDraft.pinned=next})
  pinSw.disabled=spacePaused()
  pinRow.append(pinSw,node('span','置顶到核心区'))

  const footRight=node('div',null,'memFormFootRight')
  const cancelBtn=memButton('取消',()=>{
    closeMemPopup(false)
    memAddOpen=false
    renderMemoryDialog()
    $('memAddToggle')?.focus({preventScroll:true})
  },'outline')
  const submitBtn=node('button','保存记忆','primary')
  submitBtn.type='button'
  submitBtn.id='memAddSubmit'
  submitBtn.disabled=spacePaused()
  submitBtn.onclick=memGuard(async()=>{
    const content=ta.value.trim()
    if(!content){setMemStatus('请先填写记忆内容。',true);ta.focus();return}
    submitBtn.disabled=true
    try{
      const res=await call('memorySave',{
        action:'create',
        session,
        content,
        category:catSel.select.value,
        scopeKind:scopeSel.select.value,
        scopeId:scopeSel.select.value==='project'?memoryCache.activeScopeId:'',
        sensitivityLevel:sensSel.select.value,
        pinned:pinSw.getAttribute('aria-checked')==='true'
      })
      if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
      memAddDraft={content:'',category:'preference',scopeKind:null,sensitivityLevel:'Public',pinned:false}
      memAddOpen=false
      await refreshMemoryCache(false)
      setMemStatus('已保存这条个人记忆。')
    }finally{
      if(submitBtn.isConnected)submitBtn.disabled=spacePaused()
    }
  })

  footRight.append(cancelBtn,submitBtn)
  foot.append(pinRow,footRight)
  form.append(ta,grid,foot)
  panel.append(form)
  return panel
}

function renderActiveMemoriesTab(body){
  // Fixed filter & search toolbar
  const toolbar=node('div',null,'memToolbar')
  const groups=node('div',null,'memFilterGroups')

  if(memoryCache.activeScopeKind==='project'){
    const scopeSeg=node('div',null,'memSeg')
    scopeSeg.setAttribute('role','group')
    scopeSeg.setAttribute('aria-label','按作用域筛选')
    const scopeBtns=[]
    for(const [val,label] of [['all','全部域'],['global','全局'],['project','当前项目']]){
      const b=node('button',label,'memSegBtn')
      b.type='button'
      b.setAttribute('aria-pressed',String(memFilterScope===val))
      b.onclick=()=>{
        memFilterScope=val
        for(const [v,el] of scopeBtns)el.setAttribute('aria-pressed',String(v===memFilterScope))
        renderActiveMemoryRows()
      }
      scopeBtns.push([val,b])
      scopeSeg.append(b)
    }
    groups.append(scopeSeg)
  }

  const catSeg=node('div',null,'memSeg')
  catSeg.setAttribute('role','group')
  catSeg.setAttribute('aria-label','按分类筛选')
  const catBtns=[]
  for(const [val,label] of [['all','全部'],['preference','偏好'],['context','背景'],['lesson','经验'],['status','状态']]){
    const b=node('button',label,'memSegBtn')
    b.type='button'
    b.setAttribute('aria-pressed',String(memFilterCat===val))
    b.onclick=()=>{
      memFilterCat=val
      for(const [v,el] of catBtns)el.setAttribute('aria-pressed',String(v===memFilterCat))
      renderActiveMemoryRows()
    }
    catBtns.push([val,b])
    catSeg.append(b)
  }
  groups.append(catSeg)

  // Self-built search input (plain text + role="searchbox" + custom clear button)
  const searchWrap=node('div',null,'memSearchWrap')
  const search=node('input',null,'memSearchInput')
  search.id='memSearchInput'
  search.type='text'
  search.setAttribute('role','searchbox')
  search.placeholder='筛选记忆…'
  search.setAttribute('aria-label','筛选记忆')
  search.autocomplete='off'
  search.spellcheck=false
  search.value=memSearchTerm

  const clearBtn=node('button',null,'memSearchClear')
  clearBtn.type='button'
  clearBtn.setAttribute('aria-label','清除筛选')
  clearBtn.title='清除筛选'
  clearBtn.append(symbol('close'))
  clearBtn.hidden=!memSearchTerm
  clearBtn.onclick=()=>{
    memSearchTerm=''
    search.value=''
    clearBtn.hidden=true
    renderActiveMemoryRows()
    search.focus({preventScroll:true})
  }
  search.oninput=()=>{
    memSearchTerm=search.value
    clearBtn.hidden=!memSearchTerm
    renderActiveMemoryRows()
  }
  searchWrap.append(symbol('search'),search,clearBtn)
  toolbar.append(groups,searchWrap)
  body.append(toolbar)

  // Scrollable content area
  const scroll=node('div',null,'memScroll')
  scroll.id='memActiveScroll'

  if(memAddOpen){
    scroll.append(buildAddMemoryPanel())
  }

  const list=node('div',null,'memList')
  list.id='memActiveList'
  scroll.append(list)
  body.append(scroll)
  renderActiveMemoryRows()
}

function buildEmptyState(iconName,titleText,descText,actionLabel,onAction){
  const box=node('div',null,'memEmptyState')
  const ico=node('div',null,'memEmptyIcon')
  ico.append(symbol(iconName))
  box.append(ico,node('p',titleText,'memEmptyTitle'),node('p',descText,'memEmptyDesc'))
  if(actionLabel&&onAction){
    const btn=memButton(actionLabel,onAction,'outline memEmptyAction')
    btn.disabled=spacePaused()&&actionLabel==='新建一条记忆'
    box.append(btn)
  }
  return box
}

function appendMetaSep(container){
  if(container.childElementCount>0){
    const dot=node('span','·','memMetaDot')
    dot.setAttribute('aria-hidden','true')
    container.append(dot)
  }
}

function renderActiveMemoryRows(){
  const list=$('memActiveList')
  if(!list)return
  closeMemPopup(false)
  list.replaceChildren()
  const q=memSearchTerm.trim().toLocaleLowerCase()
  const rows=memoryCache.memories.filter(m=>{
    if(memFilterScope==='global'&&m.scopeKind!=='global')return false
    if(memFilterScope==='project'&&(m.scopeKind!=='project'||m.scopeId!==memoryCache.activeScopeId))return false
    if(memFilterCat!=='all'&&m.category!==memFilterCat)return false
    if(q&&!m.content.toLocaleLowerCase().includes(q))return false
    return true
  })

  if(!rows.length){
    if(memoryCache.memories.length){
      list.append(buildEmptyState('search','没有匹配的记忆','调整筛选分类或搜索词后再看。','清除筛选',()=>{
        memFilterScope='all'
        memFilterCat='all'
        memSearchTerm=''
        renderMemoryDialog()
      }))
    }else if(!memAddOpen){
      list.append(buildEmptyState('book','还没有个人记忆','写下长期偏好、项目背景或避坑经验，对话时会自动带入参考。',
        '新建一条记忆',()=>{
          memAddOpen=true
          renderMemoryDialog()
          $('memAddContent')?.focus({preventScroll:true})
        }))
    }
    return
  }

  for(const m of rows){
    const row=node('article',null,'memRow')
    row.dataset.memoryId=m.memoryId

    if(memEditingId===m.memoryId){
      row.append(buildInlineEditForm(m))
      list.append(row)
      continue
    }

    row.append(node('div',m.content,'memRowContent'))

    const anchorText=formatAnchorLine(m)
    if(anchorText){
      const anchorEl=node('div',null,'memRowAnchor')
      anchorEl.append(symbol('clock'),node('span',anchorText))
      row.append(anchorEl)
    }

    const foot=node('div',null,'memRowFoot')
    const meta=node('div',null,'memRowMeta')
    meta.append(node('span',memCatLabels[m.category]||m.category,'memTag'))
    if(m.pinned){
      const pinTag=node('span',null,'memTag memTagPinned')
      pinTag.append(symbol('pin'),node('span','已置顶'))
      meta.append(pinTag)
    }
    if(m.scopeKind==='project'){
      meta.append(node('span','项目','memTag memTagProject'))
    }
    if(m.sensitivityLevel&&m.sensitivityLevel!=='Public'){
      meta.append(node('span',memSensLabels[m.sensitivityLevel]||m.sensitivityLevel,memSensClass(m.sensitivityLevel)))
    }
    if(m.scopeKind!=='project'){
      appendMetaSep(meta)
      meta.append(node('span','全局','memMetaText'))
    }
    if(m.autoSaved){
      appendMetaSep(meta)
      meta.append(node('span','直存原话','memMetaText'))
    }
    if(/^\[日历 20\d{2}-\d{2}-\d{2}\]/.test(m.content||'')){
      appendMetaSep(meta)
      meta.append(node('span','来自日历','memMetaText'))
    }
    const dateStr=formatMemDate(m.updatedAtUtc)
    if(dateStr){
      appendMetaSep(meta)
      meta.append(node('span',dateStr,'memMetaText'))
    }

    const acts=node('div',null,'memRowActions')
    const pinBtn=node('button',null,'memActGhost'+(m.pinned?' memActPinned':''))
    pinBtn.type='button'
    pinBtn.title=m.pinned?'取消置顶':'置顶到核心区'
    pinBtn.append(symbol('pin'),node('span',m.pinned?'取消置顶':'置顶'))
    pinBtn.disabled=spacePaused()
    pinBtn.onclick=memGuard(async()=>{
      const res=await call('memorySave',{action:'update',session,memoryId:m.memoryId,pinned:!m.pinned})
      if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
      await refreshMemoryCache(false)
      setMemStatus(m.pinned?'已取消置顶。':'已置顶到核心记忆区。')
    })

    const editBtn=memButton('编辑',()=>{memEditingId=m.memoryId;renderActiveMemoryRows();focusMemInlineForm()},'memActGhost')
    editBtn.disabled=spacePaused()

    const delBtn=memButton('彻底删除',async()=>{
      const res=await call('memoryDelete',{action:'delete',session,memoryId:m.memoryId})
      if(!res.ok){setMemStatus(msg(res.errorCode),true);return}
      await refreshMemoryCache(false)
      setMemStatus('已彻底删除该记忆及其关联的软归档来源。')
    },'memActGhost memDanger')

    acts.append(pinBtn,editBtn,delBtn)
    foot.append(meta,acts)
    row.append(foot)
    list.append(row)
  }
}

// The pressed button is gone once the form replaces its row, so the keyboard moves into the form.
function focusMemInlineForm(){
  $('memDialogBody').querySelector('.memInlineForm textarea')?.focus()
}

function buildInlineEditForm(m){
  const form=node('div',null,'memForm memInlineForm')
  const ta=node('textarea')
  ta.maxLength=8000
  ta.value=m.content
  ta.setAttribute('aria-label','编辑记忆内容')
  const minRank=memSensRank(m.sensitivityLevel)
  const grid=node('div',null,'memFormGrid cols2')
  const catSel=makeMemSelect('memEditCat-'+m.memoryId,'分类',
    Object.entries(memCatLabels).map(([v,l])=>({value:v,label:l,hint:memCatHints[v]})),
    m.category)
  // D-107 #3: Editing a committed memory cannot lower its sensitivity level.
  const allowedSens=memSensOrder.filter((_,idx)=>idx>=minRank).map(s=>({
    value:s,
    label:memSensLabels[s],
    hint:s===m.sensitivityLevel&&minRank>0?'最低下限（不可降敏）':''
  }))
  const sensSel=makeMemSelect('memEditSens-'+m.memoryId,minRank>0?'敏感级别（不可降敏）':'敏感级别',allowedSens,m.sensitivityLevel)
  grid.append(catSel.box,sensSel.box)

  const foot=node('div',null,'memFormFoot')
  if(minRank>0){
    foot.append(node('span','如需降低敏感级别，请彻底删除后重新创建','memAddPanelHint'))
  }
  const right=node('div',null,'memFormFootRight')
  const cancelBtn=memButton('取消',()=>{closeMemPopup(false);memEditingId=null;renderActiveMemoryRows()},'outline')
  const saveBtn=memButton('保存修改',async()=>{
    const text=ta.value.trim()
    if(!text){setMemStatus('记忆内容不能为空。',true);return}
    const res=await call('memorySave',{
      action:'update',session,memoryId:m.memoryId,content:text,
      category:catSel.select.value,sensitivityLevel:sensSel.select.value
    })
    if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
    memEditingId=null
    await refreshMemoryCache(false)
    setMemStatus('已更新记忆，后续轮次将按新内容召回。')
  },'primary')
  right.append(cancelBtn,saveBtn)
  foot.append(right)
  form.append(ta,grid,foot)
  return form
}

function renderCandidatesTab(body){
  const qLimit=memoryCache.candidateQueueLimit||50
  const intro=node('div',null,'memTabIntro')
  intro.append(
    node('span','尚未确认的建议不会带入对话，队列满额时确定性拒收新提案。'),
    node('span',memoryCache.candidates.length+' / '+qLimit+' 条','memTabIntroCount')
  )
  body.append(intro)

  const scroll=node('div',null,'memScroll')
  const list=node('div',null,'memList')
  if(!memoryCache.candidates.length){
    list.append(buildEmptyState('sparkle','没有待确认的建议','对话中归纳出的长期经验与避坑要点会先收在这里，等你确认后再生效。'))
    scroll.append(list)
    body.append(scroll)
    return
  }

  for(const c of memoryCache.candidates){
    const row=node('article',null,'memRow')
    row.dataset.candidateId=c.candidateId

    if(c.requiresExternalOriginWarning){
      const warn=node('div',null,'memExtWarn')
      warn.append(symbol('alert'),node('span',c.externalOriginWarningText||'来自外部/工具输出，非你原话'))
      row.append(warn)
    }

    if(memPromotingCandId===c.candidateId){
      row.append(buildPromoteForm(c))
      list.append(row)
      continue
    }

    row.append(node('div',c.content,'memRowContent'))
    if(c.reason)row.append(node('div','建议理由：'+c.reason,'memRowSub'))
    const anchorText=formatAnchorLine(c)
    if(anchorText){
      const anchorEl=node('div',null,'memRowAnchor')
      anchorEl.append(symbol('clock'),node('span',anchorText))
      row.append(anchorEl)
    }

    const foot=node('div',null,'memRowFoot')
    const meta=node('div',null,'memRowMeta')
    meta.append(node('span',memCatLabels[c.category]||c.category,'memTag'))
    if(c.scopeKind==='project')meta.append(node('span','项目','memTag memTagProject'))
    if(c.sensitivityLevel&&c.sensitivityLevel!=='Public'){
      meta.append(node('span',memSensLabels[c.sensitivityLevel]||c.sensitivityLevel,memSensClass(c.sensitivityLevel)))
    }
    if(c.scopeKind!=='project'){
      appendMetaSep(meta)
      meta.append(node('span','全局','memMetaText'))
    }
    const dateStr=formatMemDate(c.proposedAtUtc)
    if(dateStr){
      appendMetaSep(meta)
      meta.append(node('span','建议于 '+dateStr,'memMetaText'))
    }

    const acts=node('div',null,'memRowActions alwaysSolid')
    const promoteBtn=memButton('确认记住',async()=>{
      const res=await call('memorySave',{action:'promote',session,candidateId:c.candidateId})
      if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
      await refreshMemoryCache(false)
      setMemStatus('已确认并转正为正式记忆。')
    },'primary')
    const editBtn=memButton('编辑后记住',()=>{memPromotingCandId=c.candidateId;renderMemoryDialog();focusMemInlineForm()},'outline')
    const ignoreBtn=memButton('忽略并删除',async()=>{
      const res=await call('memoryDelete',{action:'ignore',session,candidateId:c.candidateId})
      if(!res.ok){setMemStatus(msg(res.errorCode),true);return}
      await refreshMemoryCache(false)
      setMemStatus('已忽略并物理删除该建议。')
    },'memActGhost memDanger')
    promoteBtn.disabled=editBtn.disabled=spacePaused()
    acts.append(promoteBtn,editBtn,ignoreBtn)
    foot.append(meta,acts)
    row.append(foot)
    list.append(row)
  }
  scroll.append(list)
  body.append(scroll)
}

function buildPromoteForm(c){
  const form=node('div',null,'memForm memInlineForm')
  const ta=node('textarea')
  ta.maxLength=8000
  ta.value=c.content
  ta.setAttribute('aria-label','编辑待确认建议')
  const minRank=memSensRank(c.sensitivityLevel)
  const grid=node('div',null,'memFormGrid cols2')
  const catSel=makeMemSelect('memPromoteCat-'+c.candidateId,'分类',
    Object.entries(memCatLabels).map(([v,l])=>({value:v,label:l,hint:memCatHints[v]})),
    c.category)
  // R-2 §3: Strictly enforce monotonic sensitivity floor (confirmed >= candidate).
  const allowedSens=memSensOrder.filter((_,idx)=>idx>=minRank).map(s=>({
    value:s,
    label:memSensLabels[s],
    hint:s===c.sensitivityLevel?'最低下限（不可降敏）':''
  }))
  const sensSel=makeMemSelect('memPromoteSens-'+c.candidateId,'敏感级别（不可降敏）',allowedSens,c.sensitivityLevel)
  grid.append(catSel.box,sensSel.box)

  const foot=node('div',null,'memFormFoot')
  const right=node('div',null,'memFormFootRight')
  const cancelBtn=memButton('取消',()=>{closeMemPopup(false);memPromotingCandId=null;renderMemoryDialog()},'outline')
  const okBtn=memButton('确认转正为正式记忆',async()=>{
    const text=ta.value.trim()
    if(!text){setMemStatus('转正内容不能为空。',true);return}
    const res=await call('memorySave',{
      action:'promote',session,candidateId:c.candidateId,content:text,
      category:catSel.select.value,sensitivityLevel:sensSel.select.value
    })
    if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
    memPromotingCandId=null
    await refreshMemoryCache(false)
    setMemStatus('已按编辑后的内容转正为正式记忆。')
  },'primary')
  right.append(cancelBtn,okBtn)
  foot.append(right)
  form.append(ta,grid,foot)
  return form
}

function renderArchivedTab(body){
  const intro=node('div',null,'memTabIntro')
  intro.append(
    node('span','整理时被合并的旧记忆在此保留 30 天，不带入对话，可按从新到旧还原。'),
    node('span',memoryCache.archivedBatches.length+' 个批次','memTabIntroCount')
  )
  body.append(intro)

  const scroll=node('div',null,'memScroll')
  const list=node('div',null,'memList')
  if(!memoryCache.archivedBatches.length){
    list.append(buildEmptyState('clock','没有软归档批次','点击右上角「整理记忆」可以对当前域内的非置顶记忆去重与过期提醒。'))
    scroll.append(list)
    body.append(scroll)
    return
  }

  for(const b of memoryCache.archivedBatches){
    const row=node('article',null,'memRow')
    row.dataset.batchId=b.batchId

    const head=node('div',null,'memBatchHead')
    const meta=node('div',null,'memRowMeta')
    const batchTag=node('span',b.batchId,'memTag memTagMono')
    batchTag.title=b.batchId
    meta.append(
      node('span','整理批次','memTag'),
      batchTag,
      node('span',b.count+' 条旧记忆','memMetaText')
    )
    const dateStr=formatMemDate(b.archivedAtUtc)
    if(dateStr){
      appendMetaSep(meta)
      meta.append(node('span','归档于 '+dateStr,'memMetaText'))
    }
    head.append(meta)

    if(memDiffConfirmBatchId!==b.batchId){
      const acts=node('div',null,'memRowActions alwaysSolid')
      const restoreBtn=memButton('一键还原批次',()=>restoreMemoryBatch(b.batchId,false),'outline')
      restoreBtn.disabled=spacePaused()
      acts.append(restoreBtn)
      head.append(acts)
    }
    row.append(head)

    if(b.items?.length){
      const itemsWrap=node('div',null,'memBatchItems')
      for(const item of b.items){
        const line=node('div',null,'memBatchItem')
        line.append(
          node('span',memCatLabels[item.category]||item.category,'memBatchCat'),
          document.createTextNode(item.content)
        )
        itemsWrap.append(line)
      }
      row.append(itemsWrap)
    }

    if(memDiffConfirmBatchId===b.batchId){
      const box=node('div',null,'memDiffBox')
      box.append(
        node('strong','合并产物已被手动修改或删除，请确认差异后再还原'),
        node('span',memDiffConfirmSummary||'还原将恢复该批次全部来源记忆。')
      )
      const acts=node('div',null,'memRowActions alwaysSolid')
      acts.append(
        memButton('取消',()=>{memDiffConfirmBatchId=null;memDiffConfirmSummary='';renderMemoryDialog()},'outline'),
        memButton('确认差异并还原批次',()=>restoreMemoryBatch(b.batchId,true),'primary')
      )
      box.append(acts)
      row.append(box)
    }
    list.append(row)
  }
  scroll.append(list)
  body.append(scroll)
}

async function restoreMemoryBatch(batchId,confirmModifiedDiff){
  const res=await call('memoryMaintain',{action:'restore',session,batchId,confirmModifiedDiff:!!confirmModifiedDiff})
  if(!res.ok){
    if(res.requiresLifoPrecedingBatch){
      setMemStatus('请先还原更晚的整理批次 '+res.blockingLaterBatchId+'（从新到旧依次还原）。',true)
      return
    }
    if(res.requiresManualDiffConfirmation){
      memDiffConfirmBatchId=batchId
      memDiffConfirmSummary=res.modifiedProductSummary||res.error||''
      renderMemoryDialog()
      return
    }
    setMemStatus(res.error||msg(res.errorCode),true)
    return
  }
  memDiffConfirmBatchId=null
  memDiffConfirmSummary=''
  await refreshMemoryCache(false)
  setMemStatus('已原子还原批次 '+batchId+'（恢复 '+res.restoredCount+' 条记忆）。')
}

async function runMemoryConsolidation(){
  const res=await call('memoryMaintain',{
    action:'consolidate',
    session,
    scopeKind:memoryCache.activeScopeKind,
    scopeId:memoryCache.activeScopeId
  })
  if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
  await refreshMemoryCache(false)
  const parts=[]
  if(res.deduplicatedCount>0)parts.push('去重软归档 '+res.deduplicatedCount+' 条')
  if(res.mergedClusterCount>0)parts.push('合并 '+res.mergedClusterCount+' 簇')
  if(res.expiredStatusReminderCount>0)parts.push('发现 '+res.expiredStatusReminderCount+' 条疑似过期状态记忆')
  setMemStatus(parts.length?'整理完成：'+parts.join('，')+'。':'整理完成，当前域内暂无需要合并或去重的重复条目。')
}

async function exportMemories(format){
  const res=await call('memoryMaintain',{action:'export',session,format})
  const text=format==='markdown'?res.content:JSON.stringify(res,null,2)
  memExportState={format,text}
  renderMemoryDialog()
}

function initMemory(){
  const dlg=$('memoryDialog')
  if(!dlg)return
  backdropClose(dlg,()=>{
    // The press that dismissed an open list must not also close the dialog, however long it is held.
    if(memPopupDismissed){memPopupDismissed=false;return}
    dlg.close()
  })
  dlg.addEventListener('cancel',e=>{
    if(closeMemPopup(true))e.preventDefault()
  })
  dlg.addEventListener('close',()=>closeMemPopup(false))

  document.addEventListener('pointerdown',e=>{
    memPopupDismissed=false
    if(!memOpenPopup)return
    if(!memOpenPopup.popup.isConnected||(!memOpenPopup.popup.contains(e.target)&&!memOpenPopup.trigger.contains(e.target))){
      memPopupDismissed=true
      closeMemPopup(false)
    }
  },true)
  addEventListener('resize',()=>closeMemPopup(true))
  document.addEventListener('scroll',()=>{
    if(!memOpenPopup)return
    if(!memOpenPopup.popup.isConnected||!memOpenPopup.trigger.isConnected||Math.abs(memOpenPopup.trigger.getBoundingClientRect().top-memOpenPopup.top)>2){
      closeMemPopup(true)
    }
  },true)

  click('openMemory',()=>openMemoryDialog())
  click('closeMemoryDialog',()=>dlg.close())
  click('memConsolidateBtn',memAction(runMemoryConsolidation))
  click('memExportBtn',memAction(()=>memExportState?(memExportState=null,renderMemoryDialog()):exportMemories('markdown')))
  click('memStatusClose',()=>setMemStatus(''))
  click('memAddToggle',()=>{
    if(spacePaused())return
    const opening=!memAddOpen||memDialogTab!=='active'||!!memExportState
    memExportState=null
    memDialogTab='active'
    memEditingId=null
    memAddOpen=opening
    renderMemoryDialog()
    if(memAddOpen){
      $('memActiveScroll')?.scrollTo({top:0})
      $('memAddContent')?.focus({preventScroll:true})
    }
  })

  const tabBar=$('memDlgTabs')
  if(tabBar){
    tabs(tabBar,el=>{
      const id=el?.id||''
      if(id.startsWith('memTab-'))setMemoryTab(id.slice(7))
    })
  }
  for(const tab of ['active','candidates','archived']){
    const btn=$('memTab-'+tab)
    if(btn)btn.onclick=()=>setMemoryTab(tab)
  }
}
