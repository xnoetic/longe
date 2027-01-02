// D-28, D-142 (#459) / S-10, S-17. Drilling into a result never contacts the agent.
// In the main window, trajectory lives in Host #projectPanel (`longe.panel.trace`) side-by-side with chat;
// in detached session windows without #projectPanel, #trace acts as a collapsible companion drawer inside #surface.
const traceUI={duration:false,wrap:true,folded:new Set(),foldedCalls:new Set(),limit:180,hits:[],index:0}
let events=[],traceModel=buildTrace([],{}),schemas=[],traceKey='',view='chat'
let hostTraceKey='',hostTraceSession=null,hostTraceEventCount=0,hostTraceSchemaCount=0
// The workbench can also sit in the side pane, where the Host sidebar is out of reach. The drawer covers that case.
let hostSidebar=true,drawerOpener=null
const hasHostTrace=()=>typeof window!=='undefined'&&!!window.Longe?.hasRightPanel
const useHostTrace=()=>hasHostTrace()&&hostSidebar
function setHostSidebar(next){
  hostSidebar=!!next
  if(typeof syncLiupeiSidebarHandoff==='function')syncLiupeiSidebarHandoff()
  if(!useHostTrace()||view!=='trace')return
  // Whoever was reading the drawer keeps reading the same record in the sidebar.
  const row=traceModel.rows.find(r=>r.key===traceUI.selected),section=traceUI.detail||'概述'
  showView('chat',false)
  if(row)locateTrace(row,section,false)
  else showView('trace',false)
}
function syncHostTrace(force=false){
  if(!hasHostTrace()||typeof window.Longe?.panelTrace!=='function')return
  const curSession=typeof session==='string'?session:''
  if(!curSession||!state){
    if(force||hostTraceSession!==''){
      hostTraceSession='';hostTraceEventCount=0;hostTraceSchemaCount=0;hostTraceKey=''
      window.Longe.panelTrace(null)
    }
    return
  }
  const erasedSig=(state.erased||[]).join(',')
  const sourcesSig=(state.sources||[]).map(m=>m.id).join(',')
  const nextKey=[curSession,events.length,events.at(-1)?.seq||0,state.busy?1:0,state.orphan?1:0,
    state.stream?.length||0,state.attempt||'',state.revision||0,erasedSig,sourcesSig,schemas.length].join('|')
  if(!force&&nextKey===hostTraceKey)return
  const full=force||curSession!==hostTraceSession||events.length<hostTraceEventCount
  const meta={
    busy:!!state.busy,
    orphan:!!state.orphan,
    stream:state.stream||'',
    attempt:state.attempt||'',
    revision:state.revision||0,
    erased:state.erased||[],
    sources:(state.sources||[]).map(m=>({id:m.id,name:m.name,digest:m.digest}))
  }
  if(full){
    window.Longe.panelTrace({full:true,session:curSession,hasTurns:!!state.hasTurns,events,schemas,meta})
  }else{
    const appendedEvents=events.slice(hostTraceEventCount)
    window.Longe.panelTrace({
      full:false,session:curSession,hasTurns:!!state.hasTurns,
      ...(appendedEvents.length?{appendedEvents}:{}),
      ...(schemas.length!==hostTraceSchemaCount?{schemas}:{}),
      meta
    })
  }
  hostTraceSession=curSession
  hostTraceEventCount=events.length
  hostTraceSchemaCount=schemas.length
  hostTraceKey=nextKey
}
function clearTrace(){
  events=[];schemas=[];traceKey=''
  hostTraceKey='';hostTraceSession=null;hostTraceEventCount=0;hostTraceSchemaCount=0
  traceModel=buildTrace([],{})
  traceUI.folded.clear();traceUI.foldedCalls.clear()
  Object.assign(traceUI,{selected:null,detail:null,limit:180,hits:[],index:0})
  $('searchTrace').value=''
  $('inspect').hidden=true
  for(const key of ['blocks','evidence','detailBody','detailTabs','detailKind','detailName'])$(key).replaceChildren()
  showView('chat',false)
  syncHostTrace(true)
  if(typeof syncHostLiupei==='function')syncHostLiupei(true)
}
function showView(next,focus=true){
  if(next==='trace'&&useHostTrace()){
    syncHostTrace()
    window.Longe.panel?.('trace',{focus})
    return
  }
  const open=next==='trace'&&!!state?.hasTurns,was=view
  if(open&&was!=='trace')drawerOpener=document.activeElement
  view=open?'trace':'chat'
  $('trace').hidden=!open
  if(open){
    if(typeof closeLiupeiDrawer==='function')closeLiupeiDrawer(false,false)
    renderTrace()
    if(focus)$('rows').focus({preventScroll:true})
  }else if(was==='trace'){
    if(focus)(drawerOpener?.isConnected?drawerOpener:input).focus({preventScroll:true})
    drawerOpener=null
  }
}
function pickTrace(row,section='概述'){
  if(!row)return
  traceUI.selected=row.key
  traceUI.detail=section
  if(row.turn)traceUI.folded.delete(row.turn.id)
  if(row.parent)traceUI.foldedCalls.delete(row.parent.key)
}
function locateTrace(row,section='概述',focus=true,syncChat=false){
  if(!row)return
  if(useHostTrace()){
    syncHostTrace()
    window.Longe.panel?.('trace',{key:row.key,seq:row.seq,section,focus})
    return
  }
  pickTrace(row,section)
  if($('searchTrace').value&&!traceUI.hits.includes(row))$('searchTrace').value=''
  if(view!=='trace')showView('trace',false)
  else renderTrace()
  const target=$('rows').querySelector('[aria-selected=true]')
  target?.scrollIntoView({block:'nearest',inline:'nearest'})
  if(syncChat&&typeof scrollMessageTo==='function')scrollMessageTo(linkedSeqs(row))
  if(focus){
    if(getComputedStyle($('inspect')).position==='absolute')$('closeInspect').focus({preventScroll:true})
    else target?.focus({preventScroll:true})
  }
}
// Several records (a tool call, a request without an answer) have no message of their own. Offer the closest
// candidates in order and let the transcript take the first one it actually shows.
function linkedSeqs(row){
  return [row.response?.seq,...row.events.map(e=>e.seq),row.turn?.seq].filter(Boolean)
}
function collapseDetail(){
  const last=$('rows').querySelector('[aria-selected=true]')
  traceUI.selected=traceUI.detail=null
  $('inspect').hidden=true
  last?.focus({preventScroll:true})
  $('detailBody').replaceChildren()
  for(const item of document.querySelectorAll('#ledger [aria-selected=true],#blocks [aria-pressed=true]')){
    item.setAttribute(item.matches('button')?'aria-pressed':'aria-selected','false')
  }
}
function updateTrace(){
  const seq=events.at(-1)?.seq||0
  const key=[seq,state.busy,state.orphan,state.stream?.length,state.attempt,state.revision].join('|')
  const changed=traceKey!==key
  if(changed){
    traceKey=key
    traceModel=buildTrace(events,state)
    if(view==='trace')renderTrace()
  }
  syncHostTrace()
  if(typeof syncHostLiupei==='function')syncHostLiupei()
  return changed
}
function barRow(row){
  const b=button(row.title,()=>locateTrace(row,'概述',true,true),'block '+row.kind)
  b.dataset.key=row.key
  b.title=(row.turn?'第 '+row.turn.number+' 轮 · ':'')+row.title+(row.ms!=null?' · '+elapsed(row.ms):'')
  b.setAttribute('aria-label',b.title);b.setAttribute('aria-pressed',String(traceUI.selected===row.key))
  b.textContent=''
  if(row.timing?.firstTextMs!=null&&row.ms>0){
    const indicator=node('span')
    indicator.style.width=Math.max(0,Math.min(100,100*row.timing.firstTextMs/row.ms))+'%'
    b.append(indicator)
  }
  return b
}
function renderTimeline(rows,hits,query){
  const box=$('blocks'),frag=document.createDocumentFragment()
  const timed=traceUI.duration
  const sample=rows.map(row=>Math.max(1,row.ms||0))
  const total=sample.reduce((sum,t)=>sum+t,0)
  // Equal-width and proportional views both retain a small, reachable hit area.
  const width=$('timelineScroll').clientWidth
  const space=Math.max(width,rows.length*(width<450?12:timed?17:13))
  box.style.width=space+'px'
  const marked=new Set(hits)
  let x=0,prior
  for(const [i,row] of rows.entries()){
    const width=timed?7+(space-7*rows.length)*sample[i]/total:space/rows.length
    const b=barRow(row)
    b.style.left=x+'px';b.style.width=Math.max(4,width-2)+'px'
    b.style.top=(5+18*row.lane)+'px'
    if(prior&&prior!==row.turn&&row.turn)b.classList.add('newTurn')
    prior=row.turn
    b.classList.toggle('faint',!!query&&!marked.has(row))
    frag.append(b);x+=width
  }
  const old=document.hasFocus()?box.querySelector(':focus')?.dataset.key:null
  box.replaceChildren(frag)
  if(old)box.querySelector('[data-key="'+old+'"]')?.focus({preventScroll:true})
  const selected=box.querySelector('[aria-pressed=true]')
  if(selected)selected.scrollIntoView({block:'nearest',inline:'nearest'})
}
function markMatch(dst,text,term){
  const value=String(text||'')
  const at=term?value.toLocaleLowerCase().indexOf(term):-1
  if(at===-1){dst.textContent=value.slice(0,600);return}
  dst.append((at>60?'…':'')+value.slice(Math.max(0,at-60),at),node('mark',value.slice(at,at+term.length)),value.slice(at+term.length,at+term.length+280))
}
function foldButton(key,set,label,onChange){
  const b=button(label,()=>{
    if(set.has(key))set.delete(key);else set.add(key)
    onChange()
  },'fold')
  b.setAttribute('aria-label',label)
  b.setAttribute('aria-expanded',String(!set.has(key)))
  return b
}
function traceLine(row,term){
  const tr=node('tr'),rail=node('td',null,'rail'),kind=node('td'),content=node('td')
  const selected=traceUI.selected===row.key
  tr.tabIndex=0;tr.dataset.key=row.key;tr.dataset.seq=row.seq
  tr.setAttribute('aria-selected',String(selected))
  tr.setAttribute('aria-label',(row.index?'请求 '+row.index+'，':'')+row.title)
  const focusAfter=()=>{
    renderTrace()
    $('evidence').querySelector('[data-key="'+row.key+'"] .fold')?.focus({preventScroll:true})
  }
  if(row.kind==='user'){
    const t=row.turn
    const b=foldButton(t.id,traceUI.folded,'第 '+t.number+' 轮',focusAfter)
    b.disabled=!!term;rail.append(b)
    tr.classList.add('turnStart')
  }else if(row.index){
    const b=foldButton(row.key,traceUI.foldedCalls,'请求 #'+row.index,focusAfter)
    b.classList.add('stepDot')
    b.disabled=!!term||!row.tools.length
    if(b.disabled){
      b.disabled=false;b.removeAttribute('aria-expanded')
      b.onclick=()=>locateTrace(row,'选项')
    }
    rail.append(b)
  }
  kind.append(node('span',kindNames[row.kind],'tag '+row.kind))
  const collapsed=!term&&row.turn&&traceUI.folded.has(row.turn.id)
  if(collapsed){
    content.append(node('small',row.turn.requests.length+' 步 · '+row.turn.tools.length+' 次工具调用　'))
  }
  if(row.kind==='tool'){
    tr.classList.add('toolRow')
    const summary=node('div',null,'toolSummary')
    const params=node('span'),result=node('span')
    markMatch(params,row.name+' '+JSON.stringify(row.params),term)
    markMatch(result,row.phase+' '+(row.document?.target||row.sources?.[0]?.name||'')+' '+(row.result?JSON.stringify(row.result):''),term)
    summary.append(params,node('small','→'),result)
    content.append(summary)
  }else{
    const span=node('span')
    markMatch(span,row.preview,term);content.append(span)
    if(row.files)content.append(fileList(row.files))
    if(!term&&row.tools?.length&&traceUI.foldedCalls.has(row.key))
      content.append(node('small',' · '+row.tools.length+' 次工具调用'))
  }
  if(term&&!content.querySelector('mark')){
    const match=node('span',null,'hitText')
    const domain=searchable(row)
    markMatch(match,domain.slice(Math.max(0,domain.indexOf(term)-20)),term)
    content.prepend(match)
  }
  tr.append(rail,kind,content)
  tr.title=row.title
  tr.onclick=e=>{
    if(e.target.closest('button'))return
    if(traceUI.selected===row.key)collapseDetail()
    else locateTrace(row,'概述',true,true)
  }
  tr.onkeydown=e=>{
    if(e.target!==tr)return
    if(e.key==='Enter'||e.key===' '){e.preventDefault();locateTrace(row,'概述',true,true)}
    if(e.key==='ArrowDown'||e.key==='ArrowUp'){
      e.preventDefault()
      const next=e.key==='ArrowDown'?tr.nextElementSibling:tr.previousElementSibling
      next?.focus()
    }
  }
  return tr
}
function renderTrace(){
  const {rows,turns,requests}=traceModel
  const term=$('searchTrace').value.trim().toLocaleLowerCase()
  const matching=term?rows.filter(r=>searchable(r).includes(term)):rows
  traceUI.hits=matching
  const shown=term?matching:rows.filter(r=>(!r.turn||r.kind==='user'||!traceUI.folded.has(r.turn.id))&&
    (!r.parent||!traceUI.foldedCalls.has(r.parent.key)))
  const index=shown.findIndex(r=>r.key===traceUI.selected)
  if(index>=0)traceUI.limit=Math.max(traceUI.limit,index+1)
  const selected=shown[index]
  for(const key of ['prevHit','nextHit','found'])$(key).hidden=!term
  $('prevHit').disabled=$('nextHit').disabled=!shown.length
  $('found').textContent=(index<0?'':index+1+'/')+shown.length
  $('noHits').hidden=!!shown.length
  $('loadRows').hidden=traceUI.limit>=shown.length
  const focusRow=document.hasFocus()?$('evidence').querySelector(':focus')?.closest('tr')?.dataset.key:null
  $('evidence').replaceChildren(...shown.slice(0,traceUI.limit).map(r=>traceLine(r,term)))
  if(focusRow)$('evidence').querySelector('[data-key="'+focusRow+'"]')?.focus({preventScroll:true})
  renderTimeline(rows,matching,term)
  const actions=[
    ['duration',traceUI.duration,'使用等宽操作','使用实际时长',false],
    ['turns',turns.every(t=>traceUI.folded.has(t.id)),'展开所有轮次','收起所有轮次',!!term||!turns.length],
    ['calls',requests.every(r=>!r.tools.length||traceUI.foldedCalls.has(r.key)),'展开所有调用','收起所有调用',!!term||!traceModel.tools.length]
  ]
  for(const [key,pressed,on,off,disabled] of actions){
    const b=$(key);b.title=pressed?on:off
    b.setAttribute('aria-label',b.title);b.setAttribute('aria-pressed',String(pressed))
    b.disabled=disabled
  }
  $('inspect').hidden=!selected
  // A running task re-renders on every poll. Rebuild the detail only when this record changed, so opened
  // output, expanded fields and a text selection survive.
  if(selected&&(inspectSignature(selected)!==inspected||
    $('detailTabs').querySelector('[aria-selected=true]')?.textContent!==traceUI.detail))inspectRow(selected)
}
let inspected=''
function inspectSignature(row){
  return JSON.stringify([row.key,row.phase,row.text,row.code,row.retry,row.end,row.events.length,
    row.tools?.map(t=>t.phase),row.index?traceModel.totals:'',schemas.length,state?.erased,state?.sources])
}
// D-28. Only present the serialized public object. Omitted optional fields
// must appear in neither view. Bound the DOM even if an old log contains long arrays.
function inspectValue(value,label){
  const raw=pretty(value),box=codeBlock(raw,label)
  if(!value||typeof value!=='object'||raw.length>48000)return box
  const bar=box.firstChild,wrap=bar.children[1],pre=box.lastChild
  const fields=node('div',null,'jsonFields')
  fields.setAttribute('role','group')
  fields.setAttribute('aria-label',label+' 字段')
  let budget=400
  function fill(container,object,level){
    if(level>12)return false
    for(const [key,entry] of Object.entries(object)){
      if(--budget<0)return false
      const name=node('span',Array.isArray(object)?'['+key+']':key,'fieldName')
      if(entry!==null&&typeof entry==='object'){
        const group=node('details'),header=node('summary')
        header.append(name,node('small',Object.keys(entry).length+' 项'))
        group.open=level<2
        group.append(header)
        if(!fill(group,entry,level+1))return false
        container.append(group)
      }else{
        const line=node('div',null,'fieldPair')
        line.append(name,node('span',JSON.stringify(entry),'fieldValue'))
        container.append(line)
      }
    }
    return true
  }
  if(!fill(fields,JSON.parse(raw),0)||!fields.childElementCount)return box
  const source=button('原文',()=>{
    const useRaw=fields.isConnected
    source.setAttribute('aria-pressed',String(useRaw))
    wrap.hidden=!useRaw
    if(useRaw)fields.replaceWith(pre)
    else pre.replaceWith(fields)
  },'fieldSwitch')
  source.title='切换 JSON 原文'
  source.setAttribute('aria-pressed','false')
  bar.insertBefore(source,wrap)
  wrap.hidden=true
  pre.replaceWith(fields)
  return box
}
function inspectRow(row){
  inspected=inspectSignature(row)
  const parent=row.parent||row,options=parent.options
  const at=row.turn?'第 '+row.turn.number+' 轮':'会话'
  const tabsBox=$('detailTabs'),content=$('detailBody')
  $('detailKind').className='tag '+row.kind
  $('detailKind').textContent=row.index?'请求 #'+row.index:kindNames[row.kind]
  $('detailName').textContent=at+(parent.step?' · 第 '+parent.step+' 步':'')+(Number(parent.attempt)>1?' · 尝试 '+parent.attempt:'')
  const sections=new Map()
  const summary=[]
  sections.set('概述',()=>summary)
  const display=(key,value,label=key)=>sections.set(key,()=>[inspectValue(value,label)])
  if(row.phase)summary.push(pair('状态',row.phase))
  if(row.parent)summary.push(button('查看请求 #'+parent.index,()=>locateTrace(parent),'textlink'))
  if(row.kind==='tool'){
    const schema=schemas.find(t=>t.function?.name===row.name)
    summary.push(pair('工具',row.name),pair('调用号',row.call||row.document?.id))
    for(const [title,item] of [['参数',row.params],['结果',row.result||{status:row.phase}]]){
      summary.push(codeBlock(pretty(item),title))
      display(title,item,title+' JSON')
    }
    display('Schema',schema||'未记录工具定义','Schema')
    if(isProjectTool(row.name)){
      const box=node('div',null,'callOutput')
      summary.push(row.result?button('查看内容',()=>loadOutput(row,box),'outline'):node('p','尚无结果','secondary'),box)
    }
    if(row.name==='read_material'){
      const id=row.sources?.[0]?.id
      if(state.sources.some(m=>m.id===id))summary.push(button('查看已授权的原文',()=>present('material',id),'outline'))
      else summary.push(node('p','仅保留材料来源和版本。原文需要重新选择。','secondary'))
    }
    if(row.name==='update_todos')summary.unshift(todoLines(row.params.items))
    if(row.typeset){
      const ts=row.typeset
      summary.unshift(
        pair('书稿编号',ts.manuscriptId),
        ...(ts.formatVersion?[pair('灯下格式版本',ts.formatVersion)]:[]),
        ...(ts.manuscriptDigest?[pair('书稿摘要',ts.manuscriptDigest)]:[]),
        pair('试排结论',ts.blockingCode?(ts.blockingMessage||ts.blockingCode):ts.stale?'试排期间书稿又改过，结果不是这一稿的':(ts.ok?'通过（0 处问题）':`发现 ${ts.issueCount||0} 处问题`))
      )
      if((ts.blockingAction==='login'||ts.blockingAction==='consent')&&typeof window.Longe?.openTypesetSetup==='function'){
        summary.unshift(button(
          ts.blockingAction==='login'?'登录并连接灯下账户…':'同意把这份书稿发到灯下试排…',
          ()=>{ void window.Longe.openTypesetSetup(ts.manuscriptId,ts.blockingAction) },'primary'))
      }
    }
    if(row.document)summary.push(pair('操作号',row.document.id),pair('字节格式',row.document.format))
  }else if(row.kind==='system'){
    summary.push(node('pre',row.instruction))
  }else{
    if(row.kind==='assistant')summary.push(pair('模型',options?.label||row.model))
    if(row.providerRequestId)summary.push(copyablePair('提供方请求号',row.providerRequestId))
    if(row.providerTraceId)summary.push(copyablePair('提供方追踪号',row.providerTraceId))
    if(row.kind==='assistant'&&options?.effectiveMaxTokens!=null)
      summary.push(pair('实发输出上限',options.maxTokensClamped
        ? options.effectiveMaxTokens.toLocaleString()+'（按余量调低，配置上限 '+options.reserve.toLocaleString()+'）'
        : options.effectiveMaxTokens.toLocaleString()))
    if(row.code&&!['LOCAL_BYTES','PROVIDER'].includes(row.code))summary.push(pair('原因',causes[row.code]||row.code))
    if(row.detail)summary.push(pair('说明',row.detail))
    if(row.retry)summary.push(pair(row.retryCode==='OVERFLOW_COMPACT_RETRY'?'溢出恢复':'重试',row.retry))
    summary.push(markdown(row.body||row.text||'无内容'))
    if(row.files)summary.push(fileList(row.files,true),...row.files.map(f=>pair(f.name,f.type+' · '+f.size.toLocaleString()+' 字节 · '+f.digest)))
    if(row.sources)for(const source of row.sources)summary.push(pair(source.name,source.digest))
    display('原始内容',row.body||row.text)
  }
  if(options&&row.kind!=='tool'){
    const {instruction,tools,...settings}=options
    display('系统提示词',instruction)
    display('工具',schemas.filter(t=>tools.includes(t.function.name)))
    display('选项',{model:parent.model,...settings})
  }
  if(row.index){
    sections.set('用量',()=>{
      const u=row.usage,unit=row.local?' 字节':' tok'
      if(!u)return [node('p','未报告用量')]
      const list=[pair('输入',u.input+unit),pair('输出',u.output+unit)]
      if(row.options?.context)list.push(pair('发送前占用',row.options.context.input+unit))
      if(row.timing?.inputOverrun)list.push(pair('实报超出估算',row.timing.inputOverrun+unit))
      if(!row.local)list.push(pair('推理',u.reasoning+unit),pair('缓存读取',u.cacheRead+unit),
        pair('缓存写入',(u.write5m+u.write1h)+unit))
      list.push(pair('会话累计',usageLabel(traceModel.totals)))
      return list
    })
    if(row.usage)summary.push(pair('本次请求',row.usage.input+' 输入 · '+row.usage.output+(row.local?' 输出（字节）':' 输出（token）')))
    for(const t of row.tools)summary.push(button(t.text+' · '+t.phase,()=>locateTrace(t),'textlink'))
  }
  if(row.kind==='tool'||row.index){
    summary.push(pair('开始时间',localTime(row.start,true)),pair('时长',elapsed(row.ms)))
    sections.set('计时',()=>{
      const stamp=node('button',localTime(row.start,true),'textlink')
      stamp.title='切换本地时间与 Unix 毫秒'
      stamp.onclick=()=>stamp.textContent=stamp.textContent.includes(':')?String(+new Date(row.start)):localTime(row.start,true)
      const list=[stamp,pair('总时长',elapsed(row.ms)),pair('计时来源',row.timing?'请求计时':'会话时间戳')]
      if(row.index){
        const first=row.timing?.firstTextMs
        list.push(pair('首段文本延迟',elapsed(first)))
        if(first!=null&&row.ms>=first)list.push(pair('生成',elapsed(row.ms-first)))
        if(row.timing?.localStallMs>0)list.push(pair('本机阻塞',elapsed(row.timing.localStallMs)))
        if(!row.local&&row.usage?.output&&first!=null&&row.ms>first)
          list.push(pair('吞吐量',Math.round(1000*row.usage.output/(row.ms-first))+' tok/s'))
      }
      if(row.document)list.push(node('p','包含审阅与等待决定的时间。','secondary'))
      return list
    })
  }
  sections.set('记录',()=>row.events.flatMap(e=>[
    pair('#'+e.seq+' · '+(stepLabels[e.item.kind]||noteLabels[e.item.kind]||e.item.kind),localTime(e.time,true)),
    codeBlock(pretty(e.item),'本机记录')
  ]))
  if(row.turn)summary.push(button('在对话中查看',()=>{
    if(matchMedia('(max-width:760px)').matches)showView('chat',false)
    goMessage(linkedSeqs(row))
  },'outline'))
  if(!sections.has(traceUI.detail))traceUI.detail='概述'
  const open=label=>{
    traceUI.detail=label
    const tab=[...tabsBox.children].find(t=>t.textContent===label)
    selectTab(tabsBox,tab)
    tab.scrollIntoView({block:'nearest',inline:'nearest'})
    content.setAttribute('aria-label',label)
    content.replaceChildren(...sections.get(label)())
    content.scrollTop=0
  }
  const oldFocus=document.hasFocus()&&tabsBox.contains(document.activeElement)
  const oldScroll=content.dataset.key===row.key?content.scrollTop:0
  tabsBox.replaceChildren(...[...sections.keys()].map(label=>{
    const tab=button(label,()=>open(label))
    tab.setAttribute('role','tab');tab.setAttribute('aria-controls','detailBody')
    return tab
  }))
  tabs(tabsBox,b=>open(b.textContent))
  open(traceUI.detail)
  content.dataset.key=row.key;content.scrollTop=oldScroll
  if(oldFocus)tabsBox.querySelector('[aria-selected=true]').focus({preventScroll:true})
}
function initTrace(){
  if($('closeTraceDrawer'))click('closeTraceDrawer',()=>showView('chat'))
  click('closeInspect',collapseDetail)
  click('duration',()=>{traceUI.duration=!traceUI.duration;renderTrace()})
  for(const [id,group,collection,key] of [['turns','folded','turns','id'],['calls','foldedCalls','requests','key']]){
    click(id,()=>{
      const closed=group==='folded'
        ?traceModel.turns.length>0&&traceModel.turns.every(t=>traceUI.folded.has(t.id))
        :traceModel.requests.some(r=>r.tools.length)&&traceModel.requests.every(r=>!r.tools.length||traceUI.foldedCalls.has(r.key))
      traceUI[group]=new Set(closed?[]:traceModel[collection].map(t=>t[key]))
      renderTrace()
    })
  }
  function navigate(dir){
    const hits=traceUI.hits
    if(!hits.length)return
    const i=hits.findIndex(r=>r.key===traceUI.selected)
    locateTrace(hits[i<0?(dir<0?hits.length-1:0):(i+dir+hits.length)%hits.length],'概述',false,true)
  }
  click('nextHit',()=>navigate(1));click('prevHit',()=>navigate(-1))
  const find=$('searchTrace')
  find.oninput=()=>{traceUI.selected=null;traceUI.limit=180;renderTrace();$('rows').scrollTop=0}
  find.onkeydown=e=>{
    if(e.key==='Enter'&&!e.isComposing){e.preventDefault();navigate(e.shiftKey?-1:1)}
    if(e.key==='Escape'){find.value='';find.oninput();e.stopPropagation()}
  }
  click('loadRows',()=>{traceUI.limit+=180;renderTrace()})
  const chart=$('blocks')
  let dragging
  chart.addEventListener('pointerdown',e=>{if(e.button===0)dragging=e.clientX})
  chart.addEventListener('pointermove',e=>{
    if(!(e.buttons&1)||dragging==null||Math.abs(dragging-e.clientX)<4)return
    const target=e.target.closest('button')
    if(!target||target.dataset.key===traceUI.selected)return
    const row=traceModel.rows.find(r=>r.key===target.dataset.key)
    if(row)locateTrace(row,'概述',false,true)
  })
  window.addEventListener('pointerup',()=>{dragging=null})
  window.addEventListener('pointercancel',()=>{dragging=null})
  window.addEventListener('blur',()=>{dragging=null})
  new ResizeObserver(()=>{if(view==='trace')renderTimeline(traceModel.rows,traceUI.hits,$('searchTrace').value.trim())}).observe($('timelineScroll'))
}
