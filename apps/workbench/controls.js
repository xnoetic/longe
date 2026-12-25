// S-1, S-2, S-11, S-12. Secondary inspector and composer commands share
// the same trusted operations as the corresponding visible buttons.
// D-42. The project right sidebar (Terminal, Files, Session Details, Deliverables) lives in the
// trusted Host shell. This page forwards panel open requests ('files' | 'info' | 'results') and
// pushes a read-only summary snapshot for the active session.
let sideVersion='',stopPress
function openPanel(which='info'){
  if(!['files','info','results'].includes(which))which='info'
  sideVersion=''
  renderPanel()
  Longe.panel?.(which)
}
function closePanel(){}
function initPanel(){}
function renderPanel(){
  if(!state)return
  const s=state
  const checkSig=(s.turnChecks||[]).map(c=>[c.task,c.boundarySeq,c.changeLabel,c.statusLabel,c.outOfScopeHitCount||0,c.unregisteredWriteCount||0,c.failedTools?.length||0,c.deniedActions?.length||0,c.incompleteTodoCount||0].join(':')).join(',')
  const instrSig=s.instructions?JSON.stringify(s.instructions):''
  const extraSig=JSON.stringify([s.deliveryMetrics||null,s.normsCheckups||null])
  const version=[session||'',through,s.phase||'',s.orphan?1:0,s.hostVerifying?1:0,s.revision||0,s.authorized?1:0,s.access||'',
    s.executor||s.agent||'',s.workspace||'',s.bound?1:0,s.folder?1:0,s.readOnly?1:0,s.tutorial?1:0,
    projectTitle(s),s.model||'',s.label||'',s.destination||'',s.capacity||0,s.reserve||0,
    s.document?.id||'',s.document?.state||'',s.target||'',s.hasTurns?1:0,events.length,checkSig,instrSig,extraSig].join('|')
  if(version===sideVersion)return
  sideVersion=version
  const {turns,requests,tools,totals,latest,stats}=traceModel
  const config=[
    ['执行者',activeAgent().label],
    ['项目',projectTitle(s)],
    ...(s.origin?[['分支来源',s.origin.parent.slice(0,8)+' · #'+s.origin.through]]:[]),
    ['__modelAction__',''],
    ['模型',s.label],
    ...(s.destination?[['提供方',s.destination]]:[]),
    ...(s.capacity?[['上下文窗口',s.capacity.toLocaleString()+(s.external?' token':' 字节')]]:[]),
    ...(s.reserve?[['输出预留',s.reserve.toLocaleString()]]:[]),
    ['访问权限',isLocalAgent(activeAgentId())?'只看不写':modeText()],
    ...(!s.readOnly&&!isLocalAgent(activeAgentId())?[['__accessAction__','']]:[]),
    ['在线发送',s.external&&s.authorized?'已确认目的地':'未授权']
  ]
  const run=[
    ['任务',s.orphan?'上次执行已中断':phases[s.phase]||'尚无任务'],
    ['本会话统计',turns.length+' 轮 · '+stats.steps+' 步 · '+tools.length+' 次工具调用'],
    ['模型请求',String(requests.length)],
    ['审批请求',String(stats.approvals)],
    ['上下文压缩',String(stats.summaries)],
    ['有文件改动的轮次',String(stats.changedTurns)],
    ['用量',usageLabel(totals)],
    ...(totals.provider?[['已报告的输入',totals.input.toLocaleString()+' tok'],['已报告的输出',totals.output.toLocaleString()+' tok']]:[]),
    ...(totals.input?[['缓存命中率',Math.round(totals.cached/totals.input*100)+'%']]:[]),
    ...(totals.cached?[['缓存读取',totals.cached.toLocaleString()+' tok']]:[]),
    ...(latest?[['最近请求',elapsed(latest.ms)]]:[]),
    ...(latest&&latest.timing?.firstTextMs!=null?[['首段文本延迟',elapsed(latest.timing.firstTextMs)]]:[]),
    ...(latest?.options?[['上次输入上界',latest.options.estimatedInput+(latest.local?' 字节':' token')]]:[])
  ]
  const availableHistory=s.available.length?'当前模型可用的历史　'+s.available.map(n=>'#'+n).join('、'):'尚未交接历史'
  const failed=traceModel.rows
    .filter(r=>r.kind==='error'||['MODEL_OUTCOME_UNKNOWN','INTERRUPTED','PENDING_CHECK'].includes(r.phaseCode))
    .slice(-5)
    .map(row=>({key:row.key,seq:row.seq,preview:row.preview.slice(0,96)}))
  const feedback=events.filter(e=>e.item.kind==='feedback').map(e=>e.item.text)
  const plans=events.filter(e=>e.item.kind==='plan').map(e=>({seq:e.seq,preview:e.item.text.slice(0,70)}))
  const receipts=events.filter(e=>e.item.kind==='receipt').map(e=>{
    const doc=e.item.document
    return {seq:e.seq,target:doc.target,after:doc.after,canOpen:doc.id===s.document?.id&&s.target===doc.target}
  })
  const turnChecks=(s.turnChecks||[]).map(c=>({
    turnNumber:c.turnNumber,
    seq:c.acceptedSeq,
    changeLabel:c.changeLabel,
    statusTone:c.statusTone,
    statusLabel:c.statusLabel,
    outOfScopeHitCount:c.outOfScopeHitCount||0,
    unregisteredWriteCount:c.unregisteredWriteCount||0,
    failedCount:c.failedTools?.length||0,
    deniedCount:c.deniedActions?.length||0,
    incompleteTodoCount:c.incompleteTodoCount||0,
    hasCommandWarning:!!c.hasCommandWarning,
    files:(c.files||[]).map(f=>({path:f.path,created:!!f.created,added:f.added,removed:f.removed}))
  }))
  Longe.panelSummary?.({
    session:session||'',
    workspace:s.workspace||'',
    bound:!!s.bound,
    folderKnown:!!s.folder,
    readOnly:!!s.readOnly,
    tutorial:!!s.tutorial,
    projectName:projectTitle(s),
    info:{config,run,availableHistory,hasTurns:!!s.hasTurns,readOnly:!!s.readOnly,failed,feedback,turnChecks,
      instructions:s.instructions||null,deliveryMetrics:s.deliveryMetrics||null,normsCheckups:s.normsCheckups||null},
    results:{plans,receipts,turnChecks}
  })
}
// D-40, R-22. Clicking the permission trigger opens the Host's 4-tier picker directly.
function permissions(){return present('access')}
function closeContextPanel(){
  const panel=$('contextPanel')
  if(!panel)return
  if(panel.matches(':popover-open'))panel.hidePopover()
  $('contextRing')?.setAttribute('aria-expanded','false')
}
function placeContextPanel(){
  const panel=$('contextPanel'),ring=$('contextRing')
  if(!panel||!ring||!panel.matches(':popover-open'))return
  const r=ring.getBoundingClientRect(),edge=10,gap=6
  const w=panel.offsetWidth||280,h=panel.offsetHeight||160
  panel.style.left=Math.max(edge,Math.min(innerWidth-w-edge,r.right-w))+'px'
  const above=r.top-h-gap
  panel.style.top=(above>=edge?above:Math.min(innerHeight-h-edge,r.bottom+gap))+'px'
}
function formatKiB(bytes){
  if(!bytes)return '0 B'
  return bytes<1024?bytes+' B':(bytes/1024).toFixed(1)+' KiB'
}
function instrSummaryText(ins){
  if(!ins.loadedCount)return '0 份'
  const base='已载入 '+ins.loadedCount+' 份 · '+formatKiB(ins.includedBytes)
  if(!ins.capacityKnown)return base+'（窗口容量未知）'
  return ins.isExternal?base+'（约 '+ins.ratioPercent+'% 估算）':base+'（'+ins.ratioPercent+'%）'
}
let ctxInstrOpen=false
function renderContextInstructions(ins){
  const wrap=node('div',null,'ctxInstr')
  const fold=node('details',null,'ctxInstrFold')
  fold.open=ctxInstrOpen
  const sum=node('summary',null,'ctxInstrHead')
  sum.setAttribute('aria-expanded',String(fold.open))
  const left=node('span',null,'ctxInstrMain')
  left.append(node('span','指令与规范','ctxInstrLabel'),node('span',instrSummaryText(ins),'ctxInstrStat'))
  const badges=node('span',null,'ctxInstrBadges')
  if(!ins.loadedCount&&!ins.skippedLinkCount)badges.append(node('span','未发现','ctxBadge ctxMuted'))
  if(ins.truncated)badges.append(node('span','已截断','ctxBadge ctxWarn'))
  if(ins.skippedLinkCount>0)badges.append(node('span','跳过链接 '+ins.skippedLinkCount,'ctxBadge ctxWarn'))
  if(ins.highShare)badges.append(node('span','占比偏高','ctxBadge ctxWarn'))
  if(ins.hardRules?.conflicts?.length>0)badges.append(node('span','冲突 '+ins.hardRules.conflicts.length,'ctxBadge ctxWarn'))
  if(ins.stalePaths?.length>0)badges.append(node('span','疑似失效路径 '+ins.stalePaths.length,'ctxBadge ctxWarn'))
  if(badges.childElementCount)left.append(badges)
  const toggle=node('span',fold.open?'收起 ▴':'明细 ▾','ctxInstrToggle')
  sum.append(left,toggle)
  fold.append(sum)

  const list=node('div',null,'ctxInstrList')
  if(ins.entries?.length){
    for(const item of ins.entries){
      const status=item.skippedLink?'跳过·链接':[item.truncated&&'已截断',item.diskChanged&&'磁盘已更新（下一轮生效）'].filter(Boolean).join(' · ')||'已钉固'
      const clickable=!item.skippedLink&&item.scope==='project'&&state?.bound&&state?.folder
      const row=clickable?button(null,()=>{closeContextPanel();openPanel('files')},'ctxInstrRow ctxInstrBtn'):node('div',null,'ctxInstrRow')
      row.append(
        node('span',item.scope==='project'?'项目':'用户','ctxScopeTag'),
        node('span',item.relativePath,'ctxInstrPath'),
        node('span',item.skippedLink?'—':formatKiB(item.includedBytes),'ctxInstrSize'),
        node('span',status,'ctxInstrState'+(item.skippedLink||item.truncated||item.diskChanged?' warn':''))
      )
      list.append(row)
    }
  }else{
    list.append(node('p','当前项目与已授权用户目录未发现 AGENTS.md 或 CLAUDE.md。','ctxInstrEmpty'))
  }
  if(!ins.userDirConfigured){
    list.append(node('p','未配置用户级指令目录（可在设置 → 通用中配置）。','ctxInstrEmpty'))
  }
  fold.append(list)
  fold.ontoggle=()=>{
    ctxInstrOpen=fold.open
    sum.setAttribute('aria-expanded',String(fold.open))
    toggle.textContent=fold.open?'收起 ▴':'明细 ▾'
    requestAnimationFrame(placeContextPanel)
  }
  wrap.append(fold)
  return wrap
}
function renderContextPanel(){
  const panel=$('contextPanel')
  if(!panel||!state)return
  const m=contextMetrics()
  const head=node('div',null,'ctxHead')
  head.append(node('b','上下文'),node('span',m.pct!=null?m.pct+'%':'待统计','ctxValue'))
  const rows=[head]
  if(m.pct!=null){
    const bar=node('div',null,'ctxBar'),fill=node('span',null,'ctxFill')
    bar.dataset.level=m.level
    fill.style.width=m.pct+'%'
    bar.append(fill)
    rows.push(bar)
  }
  const pairs=node('div',null,'ctxPairs')
  if(m.used!=null&&m.cap)pairs.append(pair('已用容量',m.used.toLocaleString()+' / '+m.cap.toLocaleString()+' '+m.unit))
  pairs.append(pair('对话进度',m.turns.length+' 轮 · '+traceModel.stats.steps+' 步'+(m.speed?' · '+m.speed+' tok/s':'')))
  if(m.totals.requests)pairs.append(pair('累计用量',usageLabel(m.totals)+(m.cacheRate!=null?' · 缓存 '+m.cacheRate+'%':'')))
  rows.push(pairs)
  if(state.instructions&&(state.bound||state.instructions.userDirConfigured)){
    rows.push(renderContextInstructions(state.instructions))
  }
  const foot=node('div',null,'row between ctxFoot')
  const compactBtn=button('整理上下文',async()=>{closeContextPanel();await compact()},'outline')
  compactBtn.id='compactAction'
  compactBtn.disabled=aborted||opening||starting||sending||!!presenting||state.readOnly||state.busy||!!pending
  foot.append(button('查看轨迹',()=>{closeContextPanel();showView('trace')},'textlink'),compactBtn)
  rows.push(foot)
  panel.replaceChildren(...rows)
  requestAnimationFrame(placeContextPanel)
}
function toggleContextPanel(){
  const panel=$('contextPanel'),ring=$('contextRing')
  if(!panel||!ring||ring.hidden)return
  if(panel.matches(':popover-open')){closeContextPanel();return}
  renderContextPanel()
  panel.showPopover()
  ring.setAttribute('aria-expanded','true')
  placeContextPanel()
  panel.querySelector('#compactAction:not(:disabled),button')?.focus({preventScroll:true})
}
function addOptions(){
  pop($('add'),[
    {label:'添加图片或文件…',icon:'paperclip',action:()=>$('pickFiles').click()},
    {label:'引用文件或对话 (@)',icon:'file',action:()=>beginTrigger('@')},
    {label:'使用技能或指令 (/)',icon:'sparkle',action:()=>beginTrigger('/')},
    null,
    {label:'会话详情',icon:'panel',action:()=>openPanel()},
    {label:'查看文件',icon:'folder',action:()=>openPanel('files')},
    {label:'查看交付物',icon:'check',action:()=>openPanel('results')}
  ])
}
function insertText(text,start=input.selectionStart,end=input.selectionEnd){
  if(input.readOnly)return
  if(input.value.length+text.length-(end-start)>input.maxLength)throw Error('LIMIT')
  input.setRangeText(text,start,end,'end')
  input.focus({preventScroll:true})
  queueSave()
}
function beginTrigger(value){
  insertText((input.selectionStart&&!/\s/.test(input.value[input.selectionStart-1])?' ':'')+value)
  suggestions()
}
async function chooseExcerpt(row){
  await ensureSession()
  if(aborted)return
  const current=session,position=input.selectionStart,draft=input.value
  const data=await call('reference',{session,source:row.session})
  if(aborted||session!==current||input.value!==draft)throw Error('STALE')
  const dest=state.external?(state.destination||state.label||'所选在线模型'):
    (isLocalAgent(activeAgentId())?activeAgent().label:(state.label||'当前模型'))
  const crossWs=(row.workspace||'')!==(state.workspace||'')
  const scopeNote=crossWs?node('p','来源：同组 · '+(row.workspace?projectTitle(row):'未绑定项目')+'（仅插入你手选的原文片段，不共享项目目录权限）。','secondary'):null
  const choices=data.items.map(item=>{
    const label=item.kind==='accepted'?'你':item.kind==='plan'?'计划':'Agent'
    const choice=node('details',null,'excerpt')
    const insert=button('插入这段原文',()=>{
      if(aborted||current!==session||input.value!==draft)throw Error('STALE')
      $('organizer').close()
      insertText('引用《'+data.title+'》 · #'+item.seq+'\n> '+item.text.split('\n').join('\n> ')+'\n',position,position)
    },'outline')
    choice.append(node('summary','#'+item.seq+' '+label+' · '+item.text.slice(0,42)),node('pre',item.text),insert)
    return choice
  })
  modal('从对话引用',[
    node('p',choices.length?'选择原文插入草稿；发送时将随当前会话发往「'+dest+'」，发送前可随时修改或删除。':'这段对话没有可供交接的内容。'),
    ...(scopeNote?[scopeNote]:[]),
    ...choices
  ],null)
}
function commands(){
  const local=isLocalAgent(activeAgentId())
  return [
    ...(!local?[
      ['plan','切换到计划模式或调整访问权限',()=>present('access')],
      ['permission','切换访问权限（计划 / 默认 / 允许编辑 / 完全访问）',()=>present('access')]
    ]:[]),
    ['agent','换一位 Agent',agentMenu],
    ['model','选择这段会话使用的模型',()=>present('model')],
    ['models','管理模型提供方和智能路由',()=>present('models')],
    ['compact','整理上下文，保留原始记录',compact],
    ['file','查看项目文件',()=>openPanel('files')],
    ['trace','查看轨迹',()=>state.hasTurns?showView('trace'):toast('尚无执行记录')],
    ['export','下载本次会话的记录',()=>present('export')],
    ['feedback','记录本机会话反馈',feedback]
  ]
}
let pickIndex=0,choices=[],optionNodes=[],suggestDismissedValue=null
function closeSuggestions(dismiss=false){
  if(dismiss)suggestDismissedValue=input.value
  $('suggestions').hidden=true
  $('suggestions').replaceChildren()
  input.removeAttribute('aria-activedescendant')
  choices=[]
  optionNodes=[]
}
function highlightChoice(){
  for(const [i,item] of optionNodes.entries())item.setAttribute('aria-selected',String(i===pickIndex))
  input.setAttribute('aria-activedescendant',optionNodes[pickIndex]?.id||'')
  optionNodes[pickIndex]?.scrollIntoView({block:'nearest'})
}
function suggestions(update){
  const menu=$('suggestions'),held=update===true&&pickIndex?optionNodes[pickIndex]?.textContent:null
  closeSuggestions()
  if(composing||aborted||input.readOnly||pending||input.selectionStart!==input.selectionEnd)return
  const end=input.selectionStart,prior=input.value.slice(0,end)
  const command=prior.match(/^\s*\/([^\s@]{0,120})$/u)
  const trigger=command?{sign:'/',term:command[1],lead:1}:atTrigger(prior)
  if(!trigger)return
  menu.classList.toggle('slash',trigger.sign==='/')
  const term=trigger.term.toLocaleLowerCase(),start=end-trigger.term.length-trigger.lead
  const revision=input.value
  const addOption=({display,subtitle,action})=>{
    const i=choices.length
    const run=guard(async drill=>{
      closeSuggestions()
      if(input.value!==revision||composing||input.readOnly)return
      insertText('',start,end)
      await action(drill)
    })
    const choice=button(display,run)
    choice.id='choice-'+i;choice.setAttribute('role','option');choice.tabIndex=-1
    choice.replaceChildren(node('span',display),node('small',subtitle))
    choice.onpointerdown=e=>e.preventDefault()
    menu.append(choice)
    optionNodes.push(choice)
    choices.push(run)
  }
  if(trigger.sign==='/'){
    if(!catalog)loadSkills().then(()=>{if(!aborted&&document.activeElement===input&&suggestDismissedValue!==input.value)suggestions(true)}).catch(()=>{})
    const query=term==='files'?'file':term
    const rank=(key,label,desc)=>{
      if(!query)return 1
      const k=key.toLocaleLowerCase(),l=(label||'').toLocaleLowerCase(),d=(desc||'').toLocaleLowerCase()
      if(k===query||l===query)return 1
      if(k.startsWith(query)||l.startsWith(query))return 2
      if(k.includes(query)||l.includes(query))return 3
      if(d.includes(query))return 4
      return 0
    }
    // D-40, R-50. Grouped slash palette: Skills first (omitted for local agents), Commands second.
    const groups=[
      ...(!isLocalAgent(activeAgentId())?[{heading:'技能',items:(catalog?.skills||[]).map(item=>({
        display:'/'+item.label,subtitle:skillSummary(item),
        score:rank(item.id,item.label,item.description),
        action:()=>{pick(item);input.focus({preventScroll:true})}
      }))}]:[]),
      {heading:'指令',items:commands().map(([name,subtitle,action])=>({
        display:'/'+name,subtitle,
        score:rank(name,name==='file'?'files':'',subtitle),
        action
      }))}
    ]
    let total=0
    for(const group of groups){
      const matched=group.items.filter(it=>it.score>0).sort((a,b)=>a.score-b.score)
      if(!matched.length)continue
      const head=node('div',group.heading,'suggestHead')
      head.setAttribute('role','presentation')
      menu.append(head)
      for(const item of matched){
        if(++total>30)break
        addOption(item)
      }
      if(total>=30)break
    }
    if(!choices.length)return
  }else{
    // D-106 / R-56. Mirror SessionOrganizationRules.CanReference: same workspace OR
    // same live group (when healthy) across unbound <-> bound project; pin same-group siblings first.
    const curRow=session?directory.find(r=>r.session===session):null
    const curGroupId=curRow?.groupId||null
    const curWs=state.workspace||''
    const tagMap=new Map(orgState.tags.map(t=>[t.id,t.name]))
    const canQuote=r=>{
      if(r.broken||r.archived||r.readOnly||r.session===session||r.tutorial!==!!state.tutorial||!r.boundary)return false
      if(r.workspace===curWs)return true
      return !orgState.organizationBroken&&!!curGroupId&&r.groupId===curGroupId&&((r.workspace==='')!==(curWs===''))
    }
    const candidates=directory.filter(canQuote).sort((a,b)=>
      Number(!!curGroupId&&b.groupId===curGroupId)-Number(!!curGroupId&&a.groupId===curGroupId))
    const list=[
      ...candidates.map(r=>{
        const sameGroup=!!curGroupId&&r.groupId===curGroupId
        const crossWs=r.workspace!==curWs
        const tNames=(r.tagIds||[]).map(tid=>tagMap.get(tid)).filter(Boolean).slice(0,2).join('、')
        const aName=r.agent&&localNames[r.agent]?localNames[r.agent]:''
        const subtitle=sameGroup
          ?['同组',crossWs?(r.workspace?projectTitle(r):'未绑定项目'):'',tNames,aName].filter(Boolean).join(' · ')
          :'对话摘录'
        return [r.title,subtitle,()=>chooseExcerpt(r)]
      }),
      ...(!state.bound&&!state.tutorial?[['添加项目…','关联项目目录后可引用文件',()=>addProject(true)]]:[])
    ]
    const match=[...fileChoices(trigger.term),...list.filter(([a,b])=>(a+' '+b).toLocaleLowerCase().includes(term))].slice(0,30)
    if(!match.length)return
    for(const [title,subtitle,action] of match)addOption({display:title,subtitle,action})
  }
  pickIndex=Math.max(0,held?optionNodes.findIndex(c=>c.textContent===held):0)
  menu.hidden=false;highlightChoice()
}
function suggestionKeys(e){
  if(!choices.length||e.isComposing||composing||e.keyCode===229)return false
  if(!['ArrowDown','ArrowUp','Escape','Tab','Enter'].includes(e.key))return false
  if(e.key==='Enter'&&e.shiftKey){closeSuggestions();return false}
  e.preventDefault()
  if(e.key==='Escape')closeSuggestions(true)
  else if(e.key==='ArrowDown'||e.key==='ArrowUp'){
    pickIndex=(pickIndex+(e.key==='ArrowDown'?1:-1)+choices.length)%choices.length
    highlightChoice()
  }else if(!e.repeat)choices[pickIndex](e.key==='Tab')
  return true
}
function initControls(){
  document.querySelectorAll('i[data-icon]').forEach(i=>i.replaceWith(symbol(i.dataset.icon)))
  initTrace();initPanel();initFiles()
  click('chooseProject',projectMenu);click('agent',agentMenu)
  click('permissions',permissions);click('more',sessionOptions);click('add',addOptions)
  click('contextRing',toggleContextPanel)
  backdropClose($('organizer'),()=>$('organizer').close())
  backdropClose($('termCard'),()=>$('termCard').close())
  document.addEventListener('pointerdown',e=>{
    const panel=$('contextPanel')
    if(panel?.matches(':popover-open')&&!panel.contains(e.target)&&!$('contextRing').contains(e.target))closeContextPanel()
  })
  addEventListener('resize',placeContextPanel)
  input.addEventListener('input',()=>{suggestDismissedValue=null;suggestions()})
  input.addEventListener('compositionend',()=>{suggestDismissedValue=null;suggestions()})
  input.addEventListener('blur',()=>closeSuggestions(true))
  input.addEventListener('click',()=>closeSuggestions(true))
  document.addEventListener('keydown',e=>{
    if(e.isComposing||e.defaultPrevented)return
    if(e.key==='Escape'&&$('contextPanel')?.matches(':popover-open')){
      e.preventDefault();closeContextPanel();$('contextRing').focus({preventScroll:true});return
    }
    const command=commandFor(e)
    if(command==='help'&&$('organizer').open&&$('organizer').dataset.kind==='help'){
      e.preventDefault();$('organizer').close();return
    }
    if(document.querySelector('dialog[open],:popover-open'))return
    if(e.key==='Escape'&&!$('inspect').hidden&&view==='trace'){e.preventDefault();collapseDetail();return}
    if((e.ctrlKey||e.metaKey)&&!e.shiftKey&&!e.altKey&&e.key.toLowerCase()==='f'&&view==='trace'&&e.target!==input){
      e.preventDefault();$('searchTrace').focus();$('searchTrace').select();return
    }
    if(command){e.preventDefault();guard(runCommand)(command);return}
    // S-9. Two separate presses of Escape, for the same task, ask it to stop.
    const now=performance.now()
    if(e.key!=='Escape'||e.repeat||e.ctrlKey||e.metaKey||e.altKey||e.shiftKey||
      !stoppable()||!!presenting||state.pending){stopPress=null;return}
    e.preventDefault()
    if(stopPress?.task===state.task&&now-stopPress.at<1800){stopPress=null;guard(stopTask)()}
    else{stopPress={task:state.task,at:now};toast('再按一次 Esc 停止当前任务',null,null,1800)}
  })
}
