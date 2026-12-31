// M11 (#215), D-102, Memory R-1..R-8, A-1, A-3..A-12.
// Desktop workbench memory UI:
// - Live cache resolved from SQLite (`memoryList`), ensuring zero prose in session journal (.events)
// - Inline `memorySaved` bar (source + edit + one-click undo) & non-blocking `memoryProposed` card (external warning + promote/ignore)
// - `<dialog id="memoryDialog">` with Active memories, Pending Candidates (monotonic floor), and 30-day Soft Archive restore (LIFO / diff confirm)

const memCatLabels={preference:'偏好',context:'背景',lesson:'经验',status:'状态'}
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
let memEditingId=null
let memPromotingCandId=null
let memStatusMsg=''
let memStatusError=false
let memDiffConfirmBatchId=null
let memDiffConfirmSummary=''
let memExportState=null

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
  if(!a||!a.baseDate)return ''
  const parts=['记于 '+a.baseDate+(a.timeZoneId?' ('+a.timeZoneId+')':'')]
  if(a.anchors?.length){
    parts.push('锚定：'+a.anchors.map(x=>x.phrase+' → '+x.resolvedDate).join('，'))
  }
  return parts.join(' · ')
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
    syncMemoryHeader()
    refreshInlineMemoryCards()
    if($('memoryDialog')?.open)renderMemoryDialog()
  }catch(e){
    if(!silent)setMemStatus(msg(e),true)
  }
  return memoryCache
}

function setMemStatus(text,isErr=false){
  memStatusMsg=text||''
  memStatusError=!!isErr
  const el=$('memStatusLine')
  if(el){
    el.textContent=memStatusMsg
    el.className='memStatusLine'+(memStatusError?' error':'')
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
    head.append(
      node('span',memCatLabels[cat]||cat,'memTag'),
      node('span',scope==='project'?'当前项目':'全局','memTag'+(scope==='project'?' memTagProject':'')),
      node('span',memSensLabels[sens]||sens,memSensClass(sens))
    )
    if(block.dataset.sourceSeq)head.append(node('span','来自第 #'+block.dataset.sourceSeq+' 条发言','memTag'))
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
    head.append(
      node('span',memCatLabels[cat]||cat,'memTag'),
      node('span',scope==='project'?'当前项目':'全局','memTag'+(scope==='project'?' memTagProject':'')),
      node('span',memSensLabels[sens]||sens,memSensClass(sens))
    )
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
  const dlg=$('memoryDialog')
  if(!dlg)return
  await refreshMemoryCache(false)
  if(aborted)return
  renderMemoryDialog()
  if(!dlg.open)dlg.showModal()
}

function renderMemoryDialog(){
  const dlg=$('memoryDialog')
  if(!dlg)return
  const scopeBadge=$('memScopePill')
  if(scopeBadge){
    if(memoryCache.sessionIncognito){
      scopeBadge.textContent='无痕会话 · 零记忆'
      scopeBadge.className='memTag memTagSensHigh'
    }else if(memoryCache.activeScopeKind==='project'){
      scopeBadge.textContent='项目 · '+(memoryCache.activeProjectName||projectTitle(state))
      scopeBadge.className='memTag memTagProject'
    }else{
      scopeBadge.textContent='全局个人'
      scopeBadge.className='memTag'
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
    const sel=memDialogTab===tab
    btn.setAttribute('aria-selected',String(sel))
    btn.tabIndex=sel?0:-1
  }

  $('memConsolidateBtn').disabled=spacePaused()||memoryCache.sessionIncognito
  const body=$('memDialogBody')
  body.replaceChildren()

  if(spacePaused()){
    body.append(node('div','本机存储空间不足，已暂停新的写入、转正与整理；你仍可以查看、导出以及删除或撤销已有记忆。','memNoticeBanner'))
  }
  if(memoryCache.sessionIncognito){
    body.append(node('div','当前处于无痕会话：不会向模型注入任何记忆，也不允许模型自动写入或提交建议。','memNoticeBanner'))
  }

  const statusLine=node('p',memStatusMsg,'memStatusLine'+(memStatusError?' error':''))
  statusLine.id='memStatusLine'
  statusLine.setAttribute('role','status')
  body.append(statusLine)

  if(memExportState){
    const panel=node('section',null,'memExportPanel')
    panel.id='memExportPanel'
    const head=node('div',null,'memExportHead')
    head.append(node('strong','导出个人记忆'))
    const acts=node('div',null,'memRowActions')
    const mdBtn=button('Markdown',()=>exportMemories('markdown'),memExportState.format==='markdown'?'primary':'outline')
    const jsonBtn=button('JSON',()=>exportMemories('json'),memExportState.format==='json'?'primary':'outline')
    const copyBtn=button('复制全文',()=>copyValue(memExportState.text),'outline')
    const closeBtn=button('收起',()=>{memExportState=null;renderMemoryDialog()},'outline')
    acts.append(mdBtn,jsonBtn,copyBtn,closeBtn)
    head.append(acts)
    panel.append(head,node('pre',memExportState.text,'memExportPre'))
    body.append(panel)
  }

  if(memDialogTab==='active')renderActiveMemoriesTab(body)
  else if(memDialogTab==='candidates')renderCandidatesTab(body)
  else renderArchivedTab(body)
}

function renderActiveMemoriesTab(body){
  // 2 KiB Pinned Core Quota Bar + Auto-save toggle
  const used=memoryCache.pinnedBytesUsed
  const limit=memoryCache.pinnedBytesLimit||2048
  const ratio=Math.min(100,Math.round(used/limit*100))
  const quota=node('section',null,'memQuota')
  quota.dataset.level=used>=limit?'full':ratio>=85?'warn':'ok'
  const qTop=node('div',null,'memQuotaTop')
  qTop.append(
    node('span','置顶核心记忆预算','memQuotaLabel'),
    node('span',used+' / '+limit+' B（'+ratio+'%）','memQuotaNums')
  )
  const track=node('div',null,'memQuotaTrack')
  const fill=node('span',null,'memQuotaFill')
  fill.style.width=ratio+'%'
  track.append(fill)

  const settingsRow=node('div',null,'memSettingsRow')
  const autoBtn=node('button',memoryCache.autoSaveEnabled?'自动记住：已开启':'自动记住：已关闭','memToggleBtn')
  autoBtn.type='button'
  autoBtn.setAttribute('role','switch')
  autoBtn.setAttribute('aria-checked',String(memoryCache.autoSaveEnabled))
  autoBtn.disabled=spacePaused()
  autoBtn.onclick=guard(async()=>{
    const next=!memoryCache.autoSaveEnabled
    await call('memorySave',{action:'settings',session,autoSaveEnabled:next})
    await refreshMemoryCache(false)
    setMemStatus(next?'已开启模型自动记忆（直存与建议记住）。':'已关闭模型自动记忆，手动添加仍可使用。')
  })
  settingsRow.append(node('span','允许模型经逐字核验直存或提交「建议记住」'),autoBtn)
  quota.append(qTop,track,settingsRow)
  if(memoryCache.activeScopeKind==='project'){
    quota.append(node('p','项目记忆按授权目录身份绑定（绝不写入项目文件夹）；若移动或重命名项目目录，请重新授权该目录以挂回原项目记忆。','memRowSub'))
  }
  body.append(quota)

  // Manual add form (collapsible; uses div + button onclick because workbench iframe runs under sandbox="allow-scripts" without allow-forms)
  const addFold=node('details',null,'memFold')
  addFold.id='memAddFold'
  const addSum=node('summary')
  addSum.append(symbol('plus'),node('span','手动添加记忆'))
  const form=node('div',null,'memForm')
  const ta=node('textarea')
  ta.id='memAddContent'
  ta.maxLength=8000
  ta.placeholder='写下希望 Longe 记住的长期偏好、项目背景、经验或当前状态…'
  ta.disabled=spacePaused()

  const row=node('div',null,'memFormRow')
  const catSel=makeSelect('memAddCategory','分类',[
    ['preference','偏好（无衰减）'],
    ['context','背景（低衰减）'],
    ['lesson','经验（低衰减）'],
    ['status','状态（快衰减）']
  ],'preference')
  const scopeOpts=[['global','全局个人']]
  if(memoryCache.activeScopeKind==='project')scopeOpts.push(['project','当前项目（'+(memoryCache.activeProjectName||'当前工作区')+'）'])
  const scopeSel=makeSelect('memAddScope','作用域',scopeOpts,memoryCache.activeScopeKind==='project'?'project':'global')
  const sensSel=makeSelect('memAddSensitivity','敏感级别',memSensOrder.map(s=>[s,memSensLabels[s]]),'Public')
  catSel.select.disabled=scopeSel.select.disabled=sensSel.select.disabled=spacePaused()
  row.append(catSel.box,scopeSel.box,sensSel.box)

  const foot=node('div',null,'memFormFoot')
  const pinToggle=node('button','置顶到核心区','memToggleBtn')
  pinToggle.type='button'
  pinToggle.setAttribute('role','switch')
  pinToggle.setAttribute('aria-checked','false')
  pinToggle.disabled=spacePaused()
  pinToggle.onclick=()=>{pinToggle.setAttribute('aria-checked',String(pinToggle.getAttribute('aria-checked')!=='true'))}
  const submitBtn=node('button','保存记忆','primary')
  submitBtn.type='button'
  submitBtn.id='memAddSubmit'
  submitBtn.disabled=spacePaused()
  submitBtn.onclick=guard(async()=>{
    const content=ta.value.trim()
    if(!content){setMemStatus('请先填写记忆内容。',true);return}
    const res=await call('memorySave',{
      action:'create',
      session,
      content,
      category:catSel.select.value,
      scopeKind:scopeSel.select.value,
      scopeId:scopeSel.select.value==='project'?memoryCache.activeScopeId:'',
      sensitivityLevel:sensSel.select.value,
      pinned:pinToggle.getAttribute('aria-checked')==='true'
    })
    if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
    ta.value=''
    pinToggle.setAttribute('aria-checked','false')
    addFold.open=false
    await refreshMemoryCache(false)
    setMemStatus('已保存这条个人记忆。')
  })
  foot.append(pinToggle,submitBtn)

  form.append(ta,row,foot)
  addFold.append(addSum,form)
  body.append(addFold)

  // Scope + Category Filter toolbar
  const toolbar=node('div',null,'memToolbar')
  const filters=node('div',null,'memFilters')
  for(const [val,label] of [['all','全部域'],['global','全局'],...(memoryCache.activeScopeKind==='project'?[['project','当前项目']]:[])]){
    const b=node('button',label,'memFilterBtn')
    b.type='button'
    b.setAttribute('aria-pressed',String(memFilterScope===val))
    b.onclick=()=>{memFilterScope=val;renderMemoryDialog()}
    filters.append(b)
  }
  for(const [val,label] of [['all','全部分类'],['preference','偏好'],['context','背景'],['lesson','经验'],['status','状态']]){
    const b=node('button',label,'memFilterBtn')
    b.type='button'
    b.setAttribute('aria-pressed',String(memFilterCat===val))
    b.onclick=()=>{memFilterCat=val;renderMemoryDialog()}
    filters.append(b)
  }
  const search=node('input',null,'memSearch')
  search.type='search'
  search.placeholder='筛选记忆…'
  search.setAttribute('aria-label','筛选记忆')
  search.value=memSearchTerm
  search.oninput=()=>{memSearchTerm=search.value;renderActiveMemoryRows()}
  toolbar.append(filters,search)
  body.append(toolbar)

  const list=node('div',null,'memList')
  list.id='memActiveList'
  body.append(list)
  renderActiveMemoryRows()
}

function renderActiveMemoryRows(){
  const list=$('memActiveList')
  if(!list)return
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
    list.append(node('p',memoryCache.memories.length?'当前筛选条件下没有匹配的记忆。':'还没有个人记忆。你可以手动添加，或在对话中由 Longe 核验原话后记住。','memEmpty'))
    return
  }

  for(const m of rows){
    const row=node('article',null,'memRow')
    row.dataset.memoryId=m.memoryId
    const top=node('div',null,'memRowTop')
    const meta=node('div',null,'memRowMeta')
    meta.append(
      node('span',memCatLabels[m.category]||m.category,'memTag'),
      node('span',m.scopeKind==='project'?'项目':'全局','memTag'+(m.scopeKind==='project'?' memTagProject':'')),
      node('span',memSensLabels[m.sensitivityLevel]||m.sensitivityLevel,memSensClass(m.sensitivityLevel))
    )
    if(m.pinned)meta.append(node('span','已置顶','memTag memTagPinned'))
    if(m.autoSaved)meta.append(node('span','直存原话','memTag'))
    if(/^\[日历 20\d{2}-\d{2}-\d{2}\]/.test(m.content||''))meta.append(node('span','来自日历','memTag'))
    top.append(meta,node('small',formatMemDate(m.updatedAtUtc),'secondary'))
    row.append(top)

    if(memEditingId===m.memoryId){
      row.append(buildInlineEditForm(m))
    }else{
      row.append(node('div',m.content,'memRowContent'))
      const anchorText=formatAnchorLine(m)
      if(anchorText)row.append(node('div',anchorText,'memRowSub'))
      const acts=node('div',null,'memRowActions')
      const pinBtn=button(m.pinned?'取消置顶':'置顶到核心区',async()=>{
        const res=await call('memorySave',{action:'update',session,memoryId:m.memoryId,pinned:!m.pinned})
        if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
        await refreshMemoryCache(false)
        setMemStatus(m.pinned?'已取消置顶。':'已置顶到核心记忆区。')
      },'outline')
      const editBtn=button('编辑',()=>{memEditingId=m.memoryId;renderActiveMemoryRows()},'outline')
      const delBtn=button('彻底删除',async()=>{
        const res=await call('memoryDelete',{action:'delete',session,memoryId:m.memoryId})
        if(!res.ok){setMemStatus(msg(res.errorCode),true);return}
        await refreshMemoryCache(false)
        setMemStatus('已彻底删除该记忆及其所取代的软归档来源（正文与向量不残留）。')
      },'outline memDanger')
      pinBtn.disabled=editBtn.disabled=spacePaused()
      acts.append(pinBtn,editBtn,delBtn)
      row.append(acts)
    }
    list.append(row)
  }
}

function buildInlineEditForm(m){
  const form=node('div',null,'memForm')
  const ta=node('textarea')
  ta.maxLength=8000
  ta.value=m.content
  const minRank=memSensRank(m.sensitivityLevel)
  const row=node('div',null,'memFormRow')
  const catSel=makeSelect('memEditCat-'+m.memoryId,'分类',Object.entries(memCatLabels),m.category)
  // D-107 #3: Editing a committed memory cannot lower its sensitivity level.
  const allowedSens=memSensOrder.filter((_,idx)=>idx>=minRank).map(s=>[s,memSensLabels[s]+(s===m.sensitivityLevel&&minRank>0?'（最低下限）':'')])
  const sensSel=makeSelect('memEditSens-'+m.memoryId,minRank>0?'敏感级别（不可降敏；如需降敏请删除后重建）':'敏感级别',allowedSens,m.sensitivityLevel)
  row.append(catSel.box,sensSel.box)
  const foot=node('div',null,'memRowActions')
  const cancelBtn=button('取消',()=>{memEditingId=null;renderActiveMemoryRows()},'outline')
  const saveBtn=button('保存修改',async()=>{
    const text=ta.value.trim()
    if(!text){setMemStatus('记忆内容不能为空。',true);return}
    const res=await call('memorySave',{
      action:'update',session,memoryId:m.memoryId,content:text,
      category:catSel.select.value,sensitivityLevel:sensSel.select.value
    })
    if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
    memEditingId=null
    await refreshMemoryCache(false)
    setMemStatus('已更新记忆，本轮及后续将按新正文重新召回。')
  },'primary')
  foot.append(cancelBtn,saveBtn)
  form.append(ta,row,foot)
  return form
}

function renderCandidatesTab(body){
  const qLimit=memoryCache.candidateQueueLimit||50
  body.append(node('p','待确认建议：'+memoryCache.candidates.length+' / '+qLimit+' 条（队列满额时确定性拒收新提案，绝不静默淘汰旧项；未确认前绝不注入模型）。','memRowSub'))

  const list=node('div',null,'memList')
  if(!memoryCache.candidates.length){
    list.append(node('p','当前没有待确认的记忆建议。','memEmpty'))
    body.append(list)
    return
  }

  for(const c of memoryCache.candidates){
    const row=node('article',null,'memRow')
    row.dataset.candidateId=c.candidateId
    const top=node('div',null,'memRowTop')
    const meta=node('div',null,'memRowMeta')
    meta.append(
      node('span',memCatLabels[c.category]||c.category,'memTag'),
      node('span',c.scopeKind==='project'?'项目':'全局','memTag'+(c.scopeKind==='project'?' memTagProject':'')),
      node('span',memSensLabels[c.sensitivityLevel]||c.sensitivityLevel,memSensClass(c.sensitivityLevel))
    )
    top.append(meta,node('small','建议于 '+formatMemDate(c.proposedAtUtc),'secondary'))
    row.append(top)

    if(c.requiresExternalOriginWarning){
      const warn=node('div',null,'memExtWarn')
      warn.append(symbol('alert'),node('span',c.externalOriginWarningText||'来自外部/工具输出，非你原话'))
      row.append(warn)
    }

    if(memPromotingCandId===c.candidateId){
      row.append(buildPromoteForm(c))
    }else{
      row.append(node('div',c.content,'memRowContent'))
      if(c.reason)row.append(node('div','建议理由：'+c.reason,'memRowSub'))
      const anchorText=formatAnchorLine(c)
      if(anchorText)row.append(node('div',anchorText,'memRowSub'))
      const acts=node('div',null,'memRowActions')
      const promoteBtn=button('确认记住',async()=>{
        const res=await call('memorySave',{action:'promote',session,candidateId:c.candidateId})
        if(!res.ok){setMemStatus(res.error||msg(res.errorCode),true);return}
        await refreshMemoryCache(false)
        setMemStatus('已确认并转正为正式记忆。')
      },'primary')
      const editBtn=button('编辑后记住',()=>{memPromotingCandId=c.candidateId;renderMemoryDialog()},'outline')
      const ignoreBtn=button('忽略并删除',async()=>{
        const res=await call('memoryDelete',{action:'ignore',session,candidateId:c.candidateId})
        if(!res.ok){setMemStatus(msg(res.errorCode),true);return}
        await refreshMemoryCache(false)
        setMemStatus('已忽略并物理删除该建议。')
      },'outline memDanger')
      promoteBtn.disabled=editBtn.disabled=spacePaused()
      acts.append(promoteBtn,editBtn,ignoreBtn)
      row.append(acts)
    }
    list.append(row)
  }
  body.append(list)
}

function buildPromoteForm(c){
  const form=node('div',null,'memForm')
  const ta=node('textarea')
  ta.maxLength=8000
  ta.value=c.content
  const minRank=memSensRank(c.sensitivityLevel)
  const row=node('div',null,'memFormRow')
  const catSel=makeSelect('memPromoteCat-'+c.candidateId,'分类',Object.entries(memCatLabels),c.category)
  // R-2 §3: Strictly enforce monotonic sensitivity floor (confirmed >= candidate).
  const allowedSens=memSensOrder.filter((_,idx)=>idx>=minRank).map(s=>[s,memSensLabels[s]+(s===c.sensitivityLevel?'（最低下限）':'')])
  const sensSel=makeSelect('memPromoteSens-'+c.candidateId,'敏感级别（不可降敏）',allowedSens,c.sensitivityLevel)
  row.append(catSel.box,sensSel.box)
  const foot=node('div',null,'memRowActions')
  const cancelBtn=button('取消',()=>{memPromotingCandId=null;renderMemoryDialog()},'outline')
  const okBtn=button('确认转正为正式记忆',async()=>{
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
  foot.append(cancelBtn,okBtn)
  form.append(ta,row,foot)
  return form
}

function renderArchivedTab(body){
  body.append(node('p','保守整理被取代的旧条目进入 30 天软归档，不参与模型注入；可按时间逆序（LIFO）一键原子还原。','memRowSub'))

  const list=node('div',null,'memList')
  if(!memoryCache.archivedBatches.length){
    list.append(node('p','当前没有 30 天软归档批次。点击右上角「整理记忆」可对当前域内的非置顶正式记忆去重与过期提醒。','memEmpty'))
    body.append(list)
    return
  }

  for(const b of memoryCache.archivedBatches){
    const row=node('article',null,'memRow')
    row.dataset.batchId=b.batchId
    const top=node('div',null,'memRowTop')
    const meta=node('div',null,'memRowMeta')
    meta.append(node('span','整理批次','memTag'),node('span',b.batchId,'memTag'),node('span',b.count+' 条旧记忆','memTag'))
    top.append(meta,node('small','归档于 '+formatMemDate(b.archivedAtUtc),'secondary'))
    row.append(top)

    for(const item of b.items||[]){
      row.append(node('div','· ['+(memCatLabels[item.category]||item.category)+'] '+item.content,'memRowSub'))
    }

    if(memDiffConfirmBatchId===b.batchId){
      const box=node('div',null,'memDiffBox')
      box.append(
        node('strong','合并产物已被手动修改或删除，请确认差异后再还原'),
        node('span',memDiffConfirmSummary||'还原将恢复该批次全部来源记忆。')
      )
      const acts=node('div',null,'memRowActions')
      acts.append(
        button('取消',()=>{memDiffConfirmBatchId=null;memDiffConfirmSummary='';renderMemoryDialog()},'outline'),
        button('确认差异并还原批次',()=>restoreMemoryBatch(b.batchId,true),'primary')
      )
      box.append(acts)
      row.append(box)
    }else{
      const acts=node('div',null,'memRowActions')
      const restoreBtn=button('一键还原批次',()=>restoreMemoryBatch(b.batchId,false),'outline')
      restoreBtn.disabled=spacePaused()
      acts.append(restoreBtn)
      row.append(acts)
    }
    list.append(row)
  }
  body.append(list)
}

async function restoreMemoryBatch(batchId,confirmModifiedDiff){
  const res=await call('memoryMaintain',{action:'restore',session,batchId,confirmModifiedDiff:!!confirmModifiedDiff})
  if(!res.ok){
    if(res.requiresLifoPrecedingBatch){
      setMemStatus('请先还原更晚的整理批次 '+res.blockingLaterBatchId+'（LIFO 逆序还原）。',true)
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

function makeSelect(idName,labelText,options,selectedValue){
  const box=node('div',null,'memFormField')
  const lbl=node('label',labelText)
  lbl.htmlFor=idName
  const select=document.createElement('select')
  select.id=idName
  for(const [val,txt] of options){
    const opt=document.createElement('option')
    opt.value=val
    opt.textContent=txt
    if(val===selectedValue)opt.selected=true
    select.append(opt)
  }
  box.append(lbl,select)
  return {box,select}
}

function initMemory(){
  const dlg=$('memoryDialog')
  if(!dlg)return
  backdropClose(dlg,()=>dlg.close())
  click('openMemory',()=>openMemoryDialog())
  click('closeMemoryDialog',()=>dlg.close())
  click('memConsolidateBtn',runMemoryConsolidation)
  click('memExportBtn',()=>memExportState?(memExportState=null,renderMemoryDialog()):exportMemories('markdown'))
  for(const tab of ['active','candidates','archived']){
    const btn=$('memTab-'+tab)
    if(btn)btn.onclick=()=>{memDialogTab=tab;memEditingId=null;memPromotingCandId=null;renderMemoryDialog()}
  }
}
