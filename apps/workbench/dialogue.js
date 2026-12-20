// S-44, S-38, R-27. Progress and questions inside a running task. An answer only
// continues the conversation. Plans and documents still need the Host's own page.
const todoNames={pending:'待办',in_progress:'进行中',completed:'已完成',cancelled:'已取消'}
let asked=null
function todoLines(items){
  const list=node('ol',null,'todoList')
  for(const item of items){
    const row=node('li')
    row.dataset.status=item.status
    const mark=node('span',null,'todoMark')
    if(item.status==='completed')mark.append(symbol('check'))
    row.append(mark,node('span',item.text),node('span',todoNames[item.status],'visually'))
    list.append(row)
  }
  return list
}
function planContractRef(plan){
  const box=node('div',null,'todoPlanRef')
  const ver=plan.supersedesPlanSeq?`计划契约 #${plan.planSeq}（修订自 #${plan.supersedesPlanSeq}）`:'计划契约 #'+plan.planSeq
  box.append(node('div',ver+' · '+plan.goal,'todoPlanHead'))
  const critItems=plan.structuredCriteria?.length
    ?plan.structuredCriteria
    :(plan.criteria||[]).map(text=>({text,mode:'manual',verifyCommand:null}))
  if(critItems.length){
    const modeNames={command:'实测',cold_review:'冷复核',manual:'人工'}
    const sec=node('div',null,'todoPlanSec')
    sec.append(node('span','验收判据','todoPlanLabel'))
    const ul=node('ul',null,'todoPlanList')
    for(const c of critItems){
      const prefix='['+(modeNames[c.mode]||'人工')+'] '
      const suffix=c.verifyCommand?'（'+c.verifyCommand+'）':''
      ul.append(node('li',prefix+(c.text||'')+suffix))
    }
    sec.append(ul)
    box.append(sec)
  }
  if(plan.outOfScope?.length){
    const sec=node('div',null,'todoPlanSec')
    sec.append(node('span','不碰范围','todoPlanLabel'))
    const ul=node('ul',null,'todoPlanList')
    for(const o of plan.outOfScope)ul.append(node('li',o))
    sec.append(ul)
    box.append(sec)
  }
  if(plan.outOfScopePaths?.length){
    const sec=node('div',null,'todoPlanSec')
    sec.append(node('span','不碰路径','todoPlanLabel'))
    const ul=node('ul',null,'todoPlanList')
    for(const o of plan.outOfScopePaths)ul.append(node('li',o,'tcMono'))
    sec.append(ul)
    box.append(sec)
  }
  return box
}
function renderTodos(){
  const box=$('todos'),latest=events.findLast(e=>e.item.todos)
  const turn=latest&&traceModel.turns.at(-1)
  const items=latest&&turn?.id===latest.item.task?latest.item.todos:[]
  const counted=items.filter(i=>i.status!=='cancelled'),done=counted.filter(i=>i.status==='completed').length
  const plan=state?.activePlan||null
  // A finished list stays in the trajectory. An unfinished one remains in view.
  // When a frozen project plan contract is active, keep the bar available to inspect criteria & outOfScope.
  const showTodos=items.length>0&&(state.busy||done!==counted.length)
  box.hidden=!showTodos&&!plan
  if(box.hidden)return
  const sig=(latest?.seq||0)+'/'+state.busy+'/'+(plan?.decisionId||'')
  if(box.dataset.seq===sig)return
  box.dataset.seq=sig
  const now=items.find(i=>i.status==='in_progress')
  if(showTodos){
    $('todoCount').textContent='待办 '+done+'/'+counted.length+(plan?' · 计划契约':'')
    $('todoNow').textContent=state.busy?now?.text||'':'任务已结束，仍有未完成的项'
  } else {
    $('todoCount').textContent='计划契约 #'+plan.planSeq
    $('todoNow').textContent=plan.goal
  }
  const body=[]
  if(showTodos)body.push(todoLines(items))
  if(plan)body.push(planContractRef(plan))
  $('todoItems').replaceChildren(...body)
}
function renderCompareAsk(ask,box){
  const q=ask.questions[0],options=q.options||[]
  let activeTab=Math.max(0,options.findIndex(o=>o.recommended))
  const fieldset=node('fieldset',null,'compareFieldset')
  fieldset.append(node('legend',q.question))
  const tabs=node('div',null,'compareTabs')
  tabs.setAttribute('role','tablist')
  tabs.setAttribute('aria-label','候选方案')
  const grid=node('div',null,'compareGrid')
  grid.dataset.cols=String(options.length)
  const tabBtns=[],cols=[],choices=[]

  const showTab=idx=>{
    activeTab=(idx+options.length)%options.length
    tabBtns.forEach((b,i)=>{
      b.setAttribute('aria-selected',String(i===activeTab))
      b.tabIndex=i===activeTab?0:-1
    })
    cols.forEach((c,i)=>{c.dataset.active=String(i===activeTab)})
  }
  const syncSelected=()=>{
    cols.forEach((c,i)=>{c.dataset.selected=String(choices[i].checked)})
    tabBtns.forEach((b,i)=>{b.dataset.picked=String(choices[i].checked)})
  }

  for(const [at,option] of options.entries()){
    const tab=node('button',null,'compareTab')
    tab.type='button'
    tab.setAttribute('role','tab')
    tab.setAttribute('aria-selected',String(at===activeTab))
    tab.tabIndex=at===activeTab?0:-1
    const uid='compare-'+ask.decision+'-'+at
    tab.id=uid+'-tab'
    tab.title=option.label
    tab.setAttribute('aria-controls',uid)
    tab.dataset.picked='false'
    tab.append(node('span','已选','compareTabPicked'),node('span',option.label,'compareTabLabel'))
    if(option.recommended)tab.append(node('span','★','compareStar'))
    tab.onclick=()=>showTab(at)
    tab.onkeydown=e=>{
      if(e.key==='ArrowRight'||e.key==='ArrowLeft'){
        e.preventDefault()
        showTab(at+(e.key==='ArrowRight'?1:-1))
        tabBtns[activeTab].focus()
      }
    }
    tabs.append(tab)
    tabBtns.push(tab)

    const col=node('label',null,'compareCol')
    col.id=uid
    col.dataset.index=String(at)
    col.dataset.active=String(at===activeTab)
    col.dataset.selected='false'
    const head=node('div',null,'compareColHead')
    const pick=node('input')
    pick.type='radio'
    pick.name='ask-0'
    pick.value=String(at)
    pick.setAttribute('aria-labelledby',uid+'-title')
    const title=node('span',option.label,'compareTitle')
    title.id=uid+'-title'
    head.append(pick,title)
    if(option.recommended)head.append(node('span','推荐','compareBadge'))
    col.append(head)
    if(option.detail)col.append(node('p',option.detail,'compareDetail'))

    const meta=node('dl',null,'compareMeta')
    const addMeta=(k,v)=>{
      if(!v)return
      const row=node('div',null,'compareMetaRow')
      row.append(node('dt',k),node('dd',v))
      meta.append(row)
    }
    addMeta('代价',option.tradeOff)
    addMeta('淘汰',option.rejectWhen)
    addMeta('范围',option.scopeHint)
    if(option.recommended&&option.recommendReason)addMeta('推荐理由',option.recommendReason)
    col.append(meta)
    grid.append(col)
    cols.push(col)
    choices.push(pick)
  }

  const other=node('textarea')
  other.rows=2
  other.maxLength=4000
  other.spellcheck=false
  other.placeholder='补充条件、组合取舍，或写明淘汰理由要求重出…'
  other.setAttribute('aria-label',q.question+' · 补充意见或淘汰理由')
  fieldset.append(tabs,grid,other)

  const submit=async(mode)=>{
    if(asked!==ask.decision)return
    const answers=mode==='skip'?null:mode==='reject'
      ?[{choices:[],text:other.value,rejectAll:true}]
      :[{choices:choices.filter(c=>c.checked).map(c=>Number(c.value)),text:other.value,rejectAll:false}]
    await call('answer',{session,task:state.task,decision:ask.decision,answers})
    await fresh()
    input.focus({preventScroll:true})
  }
  const skipBtn=button('跳过',()=>submit('skip'),'outline')
  const rejectBtn=button('都不选，重出',()=>submit('reject'),'outline')
  const sendBtn=button('选定并继续',()=>submit('pick'),'primary')
  const ready=()=>{
    syncSelected()
    const hasChoice=choices.some(c=>c.checked)
    const hasText=!!other.value.trim()
    sendBtn.disabled=!hasChoice&&!hasText
    rejectBtn.disabled=!hasText
    rejectBtn.title=hasText?'按淘汰理由重新给出候选方案':'请先写明淘汰理由或新要求'
  }
  box.oninput=ready
  box.onchange=ready
  box.onkeydown=e=>{
    if(e.key!=='Enter'||e.isComposing||!(e.metaKey||e.ctrlKey))return
    e.preventDefault()
    if(!sendBtn.disabled)sendBtn.click()
  }
  const row=node('div',null,'row askActions')
  row.append(node('small','选择方案只用于确定方向，不会批准写入文件。'),skipBtn,rejectBtn,sendBtn)
  box.classList.add('compareAsk')
  box.replaceChildren(fieldset,row)
  ready()
  // Focus the visible entry point: in the compact layout only the active column is shown, so focusing
  // the first radio would land on a hidden element when the recommended option is not the first.
  if(document.activeElement===input||document.activeElement===document.body){
    const compact=getComputedStyle(tabs).display!=='none'
    ;(compact?tabBtns[activeTab]:choices[activeTab])?.focus({preventScroll:true})
  }
}
function renderAsk(){
  const ask=state.ask,box=$('ask')
  box.hidden=!ask
  if(!ask){
    asked=null
    box.classList.remove('compareAsk')
    if(box.childElementCount)box.replaceChildren()
    return
  }
  if(asked===ask.decision)return
  asked=ask.decision
  if(ask.questions?.length===1&&ask.questions[0].layout==='compare'){
    renderCompareAsk(ask,box)
    return
  }
  box.classList.remove('compareAsk')
  box.onchange=null
  const forms=ask.questions.map((q,index)=>{
    const group=node('fieldset'),choices=[]
    group.append(node('legend',q.question))
    for(const [at,option] of (q.options||[]).entries()){
      const line=node('label',null,'askOption'),pick=node('input')
      pick.type=q.multiple?'checkbox':'radio'
      pick.name='ask-'+index
      pick.value=at
      const words=node('span',option.label)
      if(option.detail)words.append(node('small',option.detail))
      line.append(pick,words)
      group.append(line)
      choices.push(pick)
    }
    const other=node('textarea')
    other.rows=1
    other.maxLength=4000
    other.spellcheck=false
    other.placeholder=choices.length?'补充或另外填写':'填写回答'
    other.setAttribute('aria-label',q.question+' · '+other.placeholder)
    group.append(other)
    return {group,read:()=>({choices:choices.filter(c=>c.checked).map(c=>Number(c.value)),text:other.value})}
  })
  const answer=async skip=>{
    if(asked!==ask.decision)return
    const answers=skip?null:forms.map(f=>f.read())
    await call('answer',{session,task:state.task,decision:ask.decision,answers})
    await fresh()
    input.focus({preventScroll:true})
  }
  const send=button('回答并继续',()=>answer(false),'primary')
  const ready=()=>{send.disabled=!forms.every(f=>{const a=f.read();return a.choices.length||a.text.trim()})}
  box.oninput=ready
  box.onkeydown=e=>{
    if(e.key!=='Enter'||e.isComposing||!(e.metaKey||e.ctrlKey))return
    e.preventDefault()
    if(!send.disabled)send.click()
  }
  const row=node('div',null,'row askActions')
  row.append(node('small','回答只用来继续这次任务，不会批准写入。'),button('跳过',()=>answer(true),'outline'),send)
  box.replaceChildren(...forms.map(f=>f.group),row)
  ready()
  if(document.activeElement===input||document.activeElement===document.body)
    box.querySelector('input,textarea')?.focus({preventScroll:true})
}
