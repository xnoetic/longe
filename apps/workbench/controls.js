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
  const version=(sideView==='files'?[sideView,session,s.workspace,s.revision,s.canWrite,s.target,s.readOnly,projectTitle(s)]:
    [sideView,session,through,s.phase,s.revision,s.canWrite,s.authorized,s.editor]).join('|')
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
    section('配置',pair('执行者',executorLabel()),pair('项目',projectTitle(s)),
      s.origin&&pair('分支来源',s.origin.parent.slice(0,8)+' · #'+s.origin.through),
      button('选择模型',()=>present('model'),'textlink'),pair('模型',s.label),
      s.destination&&pair('提供方',s.destination),
      s.capacity&&pair('上下文窗口',s.capacity.toLocaleString()+(s.external?' token':' 字节')),
      s.reserve&&pair('输出预留',s.reserve.toLocaleString()),
      pair('权限模式',s.canWrite&&$('write').checked?'逐次批准一份文档':modeText()),
      pair('在线发送',s.external&&s.authorized?'已确认目的地':'未授权'),
      button('编辑能力',()=>present('editor'),'textlink'))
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
    section('已授权的材料',node('p',s.sources.length?'执行者可以读取这些材料。':'还没有选择材料。下方的项目文件供你查看和引用。','secondary'),
      ...s.sources.map(m=>{
        const row=button(m.name,()=>present('material',m.id),'fileLink')
        row.replaceChildren(symbol('file'),node('span',m.name),symbol('right'))
        row.title=m.name+' · '+m.digest
        return row
      }),button('选择材料',()=>present('materials'),'outline'))
    if(s.target)section('目标文档',pair('文件',s.target),pair('审批',s.canWrite?'每次须批准':'不可写入'))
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
function permissions(){
  const readOnly=()=>{$('write').checked=false;writeMode()}
  // R-22. A bound project has its own three modes. Documents stay a separate path.
  const bound=state?.access?[state.folder?['访问模式：'+modeNames[state.access]+'…',()=>present('access'),!$('write').checked,state.busy]:
    ['重新选择项目文件夹…',()=>present('project'),false,state.busy]]:[]
  pop($('permissions'),[
    ...bound,
    ...(state?.access?($('write').checked?[['不起草文档',readOnly]]:[]):[['仅可查看',readOnly,!$('write').checked]]),
    ['逐次批准文档',async()=>{
      if(!state.canWrite){
        if(state.editor!=='enabled')await present('editor')
        if(state.editor==='enabled')await present('materials')
      }else $('write').checked=true
      writeMode()
    },$('write').checked,state.busy],
    ['选择或撤回材料',()=>present('materials')],
    ['管理编辑能力',()=>present('editor')]
  ])
}
function writeMode(){
  renderMode()
  renderSkill()
  renderMethod()
  sideVersion=''
  renderPanel()
}
function commandMenu(){
  pop($('add'),commands().map(([name,subtitle,action])=>['/'+name+' · '+subtitle,action]))
}
function addOptions(){
  pop($('add'),[
    ['添加图片或文件…',()=>$('pickFiles').click()],
    ['选择材料…',()=>present('materials')],
    ['引用文件或对话',()=>beginTrigger('@')],
    ['指令',commandMenu],
    ['会话详情',()=>openPanel()],
    ['查看文件',()=>openPanel('files')],
    ['查看交付物',()=>openPanel('results')]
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
    ['model','选择这段会话使用的模型',()=>present('model')],
    ['models','管理模型提供方和智能路由',()=>present('models')],
    ['permission','访问模式和审批',permissions],
    ['plan','检查起草文档所需权限',permissions],
    ['file','查看项目文件和已选材料',()=>openPanel('files')],
    ['compact','整理上下文，保留原始记录',compact],
    ['trace','查看轨迹',()=>state.hasTurns?showView('trace'):toast('尚无执行记录')],
    ['export','下载本次会话的记录',()=>present('export')],
    ['feedback','记录本机会话反馈',feedback]
  ]
}
let pickIndex=0,choices=[]
function closeSuggestions(){
  $('suggestions').hidden=true
  $('suggestions').replaceChildren()
  input.removeAttribute('aria-activedescendant')
  choices=[]
}
function highlightChoice(){
  const menu=$('suggestions')
  for(const [i,item] of [...menu.children].entries())item.setAttribute('aria-selected',String(i===pickIndex))
  input.setAttribute('aria-activedescendant','choice-'+pickIndex)
  menu.children[pickIndex]?.scrollIntoView({block:'nearest'})
}
function suggestions(update){
  const menu=$('suggestions'),held=update===true&&pickIndex?menu.children[pickIndex]?.textContent:null
  closeSuggestions()
  if(composing||aborted||input.readOnly||pending||input.selectionStart!==input.selectionEnd)return
  const end=input.selectionStart,prior=input.value.slice(0,end)
  const command=prior.match(/^\s*\/([^\s@]{0,120})$/u)
  const trigger=command?{sign:'/',term:command[1],lead:1}:atTrigger(prior)
  if(!trigger)return
  const term=trigger.term.toLocaleLowerCase(),start=end-trigger.term.length-trigger.lead
  const list=trigger.sign==='/'?commands():[
    ...state.sources.map(m=>[m.name,'已授权的文件',()=>insertText('@'+m.name+' ')]),
    ...directory.filter(r=>!r.broken&&!r.archived&&!r.readOnly&&r.session!==session&&
      r.workspace===(state.workspace||'')&&r.tutorial===!!state.tutorial&&r.boundary)
      .map(r=>[r.title,'对话摘录',()=>chooseExcerpt(r)]),
    ['选择材料…','文件',()=>present('materials')]
  ]
  const query=trigger.sign==='/'&&term==='files'?'file':term
  const match=list.filter(([a,b])=>(a+' '+b).toLocaleLowerCase().includes(query)).slice(0,30)
  // Authorized materials first, then project files, then conversations.
  if(trigger.sign==='@')match.splice(match.findLastIndex(r=>r[1]==='已授权的文件')+1,0,...fileChoices(trigger.term))
  if(!match.length)return
  const revision=input.value
  choices=match.map(([title,subtitle,action],i)=>{
    const run=guard(async drill=>{
      closeSuggestions()
      if(input.value!==revision||composing||input.readOnly)return
      insertText('',start,end)
      await action(drill)
    })
    const choice=button(title,run)
    choice.id='choice-'+i;choice.setAttribute('role','option');choice.tabIndex=-1
    choice.replaceChildren(node('span',(trigger.sign==='/'?'/':'')+title),node('small',subtitle))
    choice.onpointerdown=e=>e.preventDefault()
    menu.append(choice)
    return run
  })
  pickIndex=Math.max(0,held?[...menu.children].findIndex(c=>c.textContent===held):0)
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
  click('chooseProject',projectMenu);click('agent',methodPicker)
  click('permissions',permissions);click('more',sessionOptions);click('add',addOptions)
  click('roundStats',()=>showView('trace'))
  click('usageStats',()=>openPanel());click('contextStats',()=>openPanel())
  checkbox($('write'))
  $('write').onchange=writeMode
  input.addEventListener('input',()=>suggestions())
  input.addEventListener('compositionend',()=>suggestions())
  input.addEventListener('blur',closeSuggestions)
  input.addEventListener('click',closeSuggestions)
  document.addEventListener('keydown',e=>{
    if(e.isComposing||e.defaultPrevented)return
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
