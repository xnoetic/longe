// S-1, S-2, S-11, S-12. Secondary inspector and composer commands share
// the same trusted operations as the corresponding visible buttons.
let sideView='info',sideVersion='',sideReturn,stopPress
function openPanel(which='info'){
  if($('sidebar').hidden)sideReturn=document.activeElement
  sideView=which
  $('sidebar').hidden=false
  $('sessionDetails').setAttribute('aria-expanded','true')
  selectTab($('panelTabs'),$(which+'Tab'))
  $('sideContent').setAttribute('aria-labelledby',which+'Tab')
  $('sideContent').scrollTop=0
  sideVersion=''
  if(which==='files')staleFiles()
  renderPanel()
  $(which+'Tab').focus({preventScroll:true})
}
function closePanel(){
  $('sidebar').hidden=true
  $('sidebar').classList.remove('wide')
  $('sessionDetails').setAttribute('aria-expanded','false')
  $('sideContent').replaceChildren()
  $('maximize').setAttribute('aria-label','全屏')
  sideReturn?.focus({preventScroll:true})
  sideReturn=null
}
function renderPanel(){
  if($('sidebar').hidden||!state)return
  const s=state
  // S-50. A running task must not redraw the file list under the owner's hands.
  const version=(sideView==='files'?[sideView,session,s.workspace,s.revision,s.readOnly,projectTitle(s)]:
    [sideView,session,through,s.phase,s.revision,s.authorized,s.access,s.executor||s.agent]).join('|')
  if(version===sideVersion)return
  sideVersion=version
  const panel=$('sideContent'),top=panel.scrollTop
  const fragment=document.createDocumentFragment()
  function section(title,...lines){
    const group=node('section',null,'panelSection')
    group.append(node('h3',title),...lines.filter(Boolean))
    fragment.append(group)
  }
  const {turns,requests,tools,totals,latest,stats}=traceModel
  if(sideView==='info'){
    section('配置',pair('执行者',activeAgent().label),pair('项目',projectTitle(s)),
      s.origin&&pair('分支来源',s.origin.parent.slice(0,8)+' · #'+s.origin.through),
      button('选择模型',()=>present('model'),'textlink'),pair('模型',s.label),
      s.destination&&pair('提供方',s.destination),
      s.capacity&&pair('上下文窗口',s.capacity.toLocaleString()+(s.external?' token':' 字节')),
      s.reserve&&pair('输出预留',s.reserve.toLocaleString()),
      pair('访问权限',modeText()),
      pair('在线发送',s.external&&s.authorized?'已确认目的地':'未授权'))
    const available=node('p',s.available.length?'当前模型可用的历史　'+s.available.map(n=>'#'+n).join('、'):'尚未交接历史','secondary')
    available.id='available'
    section('运行情况',pair('任务',s.orphan?'上次执行已中断':phases[s.phase]||'尚无任务'),
      pair('本会话统计',turns.length+' 轮 · '+stats.steps+' 步 · '+tools.length+' 次工具调用'),
      pair('模型请求',requests.length),pair('审批请求',stats.approvals),
      pair('上下文压缩',stats.summaries),pair('有文件改动的轮次',stats.changedTurns),
      pair('用量',usageLabel(totals)),
      totals.provider&&pair('已报告的输入',totals.input.toLocaleString()+' tok'),
      totals.provider&&pair('已报告的输出',totals.output.toLocaleString()+' tok'),
      totals.input&&pair('缓存命中率',Math.round(totals.cached/totals.input*100)+'%'),
      totals.cached&&pair('缓存读取',totals.cached.toLocaleString()+' tok'),
      latest&&pair('最近请求',elapsed(latest.ms)),latest&&pair('首段文本延迟',elapsed(latest.timing?.firstTextMs)),
      latest?.options&&pair('上次输入上界',latest.options.estimatedInput+(latest.local?' 字节':' token')),
      available,s.hasTurns&&button('查看轨迹',()=>{closePanel();showView('trace')},'textlink'))
    const failed=traceModel.rows.filter(r=>r.kind==='error'||['结果未知','中断','结果待核对'].includes(r.phase)).slice(-5)
    if(failed.length)section('最近的异常',...failed.map(row=>button(row.preview.slice(0,96),()=>{closePanel();locateTrace(row)},'textlink')))
    const feedback=events.filter(e=>e.item.kind==='feedback')
    if(feedback.length)section('本机反馈',...feedback.map(e=>node('pre',e.item.text)))
  }else if(sideView==='files'){
    fragment.append(projectFiles())
  }else{
    const plans=events.filter(e=>e.item.kind==='plan'),receipts=events.filter(e=>e.item.kind==='receipt')
    if(plans.length)section('计划',...plans.map(e=>button('#'+e.seq+'　'+e.item.text.slice(0,70),()=>{
      closePanel();goMessage(e.seq)
    },'fileLink')))
    section('交付物',!receipts.length&&node('p','尚无已发布的文档。','secondary'),...receipts.map(e=>{
      const doc=e.item.document
      const row=node('div',null,'receiptPanel')
      row.append(pair('文档',doc.target),pair('写入后',doc.after),
        button('查看回执',()=>{closePanel();goMessage(e.seq);$('event-'+e.seq).querySelector('details').open=true},'textlink'))
      if(doc.id===s.document?.id&&s.target===doc.target)row.append(button('打开文档',()=>present('publication'),'outline'))
      return row
    }))
  }
  panel.replaceChildren(fragment)
  panel.scrollTop=top
}
function initPanel(){
  const panel=$('sidebar'),grip=$('sideResize')
  click('sessionDetails',()=>panel.hidden?openPanel():closePanel())
  for(const key of ['info','files','results'])click(key+'Tab',()=>openPanel(key))
  tabs($('panelTabs'),b=>openPanel(b.id.slice(0,-3)))
  click('maximize',()=>{
    const label=panel.classList.toggle('wide')?'退出全屏':'全屏'
    $('maximize').title=label;$('maximize').setAttribute('aria-label',label)
  })
  click('closeSide',closePanel)
  const resizeSide=w=>{
    const width=Math.round(Math.max(290,Math.min(w,innerWidth-365)))
    panel.style.setProperty('--panel',width+'px');grip.setAttribute('aria-valuenow',width)
  }
  grip.onpointerdown=e=>{grip.setPointerCapture(e.pointerId);e.preventDefault()}
  grip.onpointermove=e=>{if(grip.hasPointerCapture(e.pointerId))resizeSide(innerWidth-e.clientX)}
  grip.ondblclick=()=>resizeSide(innerWidth*.38)
  grip.onkeydown=e=>{
    if(e.key==='ArrowLeft'||e.key==='ArrowRight'){e.preventDefault();resizeSide(panel.clientWidth+(e.key==='ArrowLeft'?18:-18))}
  }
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
  const current=session,position=input.selectionStart,draft=input.value
  const data=await call('reference',{session,source:row.session})
  if(session!==current||input.value!==draft)throw Error('STALE')
  const choices=data.items.map(item=>{
    const label=item.kind==='accepted'?'你':item.kind==='plan'?'计划':'Longe Agent'
    const choice=node('details',null,'excerpt')
    const insert=button('插入这段原文',()=>{
      if(current!==session||input.value!==draft)throw Error('STALE')
      $('organizer').close()
      insertText('引用《'+data.title+'》 · #'+item.seq+'\n> '+item.text.split('\n').join('\n> ')+'\n',position,position)
    },'outline')
    choice.append(node('summary','#'+item.seq+' '+label+' · '+item.text.slice(0,42)),node('pre',item.text),insert)
    return choice
  })
  modal('从对话引用',[node('p',choices.length?'选择原文插入草稿，发送时会随任务交给所选模型。':'这段对话没有可供交接的内容。'),...choices],null)
}
function commands(){
  return [
    ['plan','切换到计划模式或调整访问权限',()=>present('access')],
    ['permission','切换访问权限（计划 / 默认 / 允许编辑 / 完全访问）',()=>present('access')],
    ['agent','切换执行者（Longe Agent / 六辔 Agent）',agentMenu],
    ['model','选择这段会话使用的模型',()=>present('model')],
    ['models','管理模型提供方和智能路由',()=>present('models')],
    ['compact','整理上下文，保留原始记录',compact],
    ['file','查看项目文件',()=>openPanel('files')],
    ['trace','查看轨迹',()=>state.hasTurns?showView('trace'):toast('尚无执行记录')],
    ['export','下载本次会话的记录',()=>present('export')],
    ['feedback','记录本机会话反馈',feedback]
  ]
}
let pickIndex=0,choices=[],optionNodes=[]
function closeSuggestions(){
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
  const term=trigger.term.toLocaleLowerCase(),start=end-trigger.term.length-trigger.lead
  const revision=input.value
  const addOption=({display,badge,subtitle,action})=>{
    const i=choices.length
    const run=guard(async drill=>{
      closeSuggestions()
      if(input.value!==revision||composing||input.readOnly)return
      insertText('',start,end)
      await action(drill)
    })
    const choice=button(display,run)
    choice.id='choice-'+i;choice.setAttribute('role','option');choice.tabIndex=-1
    const main=node('span',null,'suggestMain')
    main.append(node('span',display))
    if(badge)main.append(node('span',badge,'suggestBadge'))
    choice.replaceChildren(main,node('small',subtitle))
    choice.onpointerdown=e=>e.preventDefault()
    menu.append(choice)
    optionNodes.push(choice)
    choices.push(run)
  }
  if(trigger.sign==='/'){
    if(!catalog)loadSkills().then(()=>{if(!aborted&&document.activeElement===input)suggestions(true)}).catch(()=>{})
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
    // D-40. Grouped slash palette: Skills first, Commands second (future App scopes slot cleanly between them).
    const groups=[
      {heading:'技能',items:(catalog?.skills||[]).map(item=>({
        display:'/'+item.id,badge:item.label,subtitle:skillSummary(item),
        score:rank(item.id,item.label,item.description),
        action:()=>{pick(item);input.focus({preventScroll:true})}
      }))},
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
    const list=[
      ...directory.filter(r=>!r.broken&&!r.archived&&!r.readOnly&&r.session!==session&&
        r.workspace===(state.workspace||'')&&r.tutorial===!!state.tutorial&&r.boundary)
        .map(r=>[r.title,'对话摘录',()=>chooseExcerpt(r)]),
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
  if(e.key==='Escape')closeSuggestions()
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
  backdropClose($('switcher'),()=>$('switcher').close())
  document.addEventListener('pointerdown',e=>{
    const panel=$('contextPanel')
    if(panel?.matches(':popover-open')&&!panel.contains(e.target)&&!$('contextRing').contains(e.target))closeContextPanel()
  })
  addEventListener('resize',placeContextPanel)
  input.addEventListener('input',()=>suggestions())
  input.addEventListener('compositionend',()=>suggestions())
  input.addEventListener('blur',closeSuggestions)
  input.addEventListener('click',closeSuggestions)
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
    if(e.key==='Escape'&&!$('sidebar').hidden){e.preventDefault();closePanel();return}
    if((e.ctrlKey||e.metaKey)&&!e.shiftKey&&!e.altKey&&e.key.toLowerCase()==='f'&&view==='trace'&&e.target!==input){
      e.preventDefault();$('searchTrace').focus();$('searchTrace').select();return
    }
    if(command){e.preventDefault();guard(runCommand)(command);return}
    // S-9. Two separate presses of Escape, for the same task, ask it to stop.
    const now=performance.now()
    if(e.key!=='Escape'||e.repeat||e.ctrlKey||e.metaKey||e.altKey||e.shiftKey||
      !state?.busy||state.pending||state.phase==='stopping'||opening){stopPress=null;return}
    e.preventDefault()
    if(stopPress?.task===state.task&&now-stopPress.at<1800){stopPress=null;guard(stopTask)()}
    else{stopPress={task:state.task,at:now};toast('再按一次 Esc 停止当前任务',null,null,1800)}
  })
}
