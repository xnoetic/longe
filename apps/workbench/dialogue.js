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
  box.append(node('div','计划契约 #'+plan.planSeq+' · '+plan.goal,'todoPlanHead'))
  if(plan.criteria?.length){
    const sec=node('div',null,'todoPlanSec')
    sec.append(node('span','验收判据','todoPlanLabel'))
    const ul=node('ul',null,'todoPlanList')
    for(const c of plan.criteria)ul.append(node('li',c))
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
function renderAsk(){
  const ask=state.ask,box=$('ask')
  box.hidden=!ask
  if(!ask){
    asked=null
    if(box.childElementCount)box.replaceChildren()
    return
  }
  if(asked===ask.decision)return
  asked=ask.decision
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
