// S-44, S-38, R-27, D-87. Progress and structured multiple-choice interviews inside a running task.
// An answer only continues the conversation. Plans and documents still need the Host's own page.
const todoNames={pending:'待办',in_progress:'进行中',completed:'已完成',cancelled:'已取消'}
let asked=null,activeAdvanceTimer=null
function cancelAskTimer(){
  if(activeAdvanceTimer){clearTimeout(activeAdvanceTimer);activeAdvanceTimer=null}
}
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
function askKeycap(index,checked,multiple){
  const cap=node('span',checked?'✓':String(index+1),'askKey'+(multiple?' askKeyMulti':''))
  cap.setAttribute('aria-hidden','true')
  return cap
}
function renderCompareAsk(ask,box){
  const q=ask.questions[0],options=q.options||[]
  let activeTab=Math.max(0,options.findIndex(o=>o.recommended))
  let picked=-1
  const sheet=node('div',null,'askSheet')
  const headBar=node('div',null,'askHead')
  const headLeft=node('div',null,'askHeadTitle')
  headLeft.append(node('span',null,'askDot'),node('span','方案取舍','askEyebrow'))
  headBar.append(headLeft,node('span','单选 · '+options.length+' 个方向','askCounterMeta'))
  sheet.append(headBar)
  if(ask.lead)sheet.append(node('p',ask.lead,'askLead'))

  const fieldset=node('div',null,'compareFieldset')
  fieldset.setAttribute('role','radiogroup')
  fieldset.setAttribute('aria-label',q.question)
  fieldset.append(node('p',q.question,'askQuestion'))
  const tabs=node('div',null,'compareTabs')
  tabs.setAttribute('role','tablist')
  tabs.setAttribute('aria-label','候选方案')
  const grid=node('div',null,'compareGrid')
  grid.dataset.cols=String(options.length)
  const tabBtns=[],cols=[],keycaps=[]

  const showTab=idx=>{
    activeTab=(idx+options.length)%options.length
    tabBtns.forEach((b,i)=>{
      b.setAttribute('aria-selected',String(i===activeTab))
      b.tabIndex=i===activeTab?0:-1
    })
    cols.forEach((c,i)=>{c.dataset.active=String(i===activeTab)})
  }
  const selectCol=idx=>{
    picked=idx
    cols.forEach((c,i)=>{
      const on=i===picked
      c.dataset.selected=String(on)
      c.setAttribute('aria-checked',String(on))
      keycaps[i].textContent=on?'✓':String(i+1)
    })
    tabBtns.forEach((b,i)=>{b.dataset.picked=String(i===picked)})
    ready()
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
    if(option.recommended)tab.append(node('span','推荐','askRecInline'))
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

    const col=node('div',null,'compareCol')
    col.id=uid
    col.setAttribute('role','radio')
    col.setAttribute('aria-checked','false')
    col.tabIndex=at===activeTab?0:-1
    col.dataset.index=String(at)
    col.dataset.active=String(at===activeTab)
    col.dataset.selected='false'
    const head=node('div',null,'compareColHead')
    const cap=askKeycap(at,false,false)
    const title=node('span',option.label,'compareTitle')
    title.id=uid+'-title'
    col.setAttribute('aria-labelledby',uid+'-title')
    head.append(cap,title)
    if(option.recommended)head.append(node('span','推荐','askRecTag'))
    col.append(head)
    if(option.detail)col.append(node('p',option.detail,'compareDetail'))

    const meta=node('dl',null,'compareMeta')
    const addMeta=(k,v,cls='')=>{
      if(!v)return
      const row=node('div',null,'compareMetaRow'+(cls?' '+cls:''))
      row.append(node('dt',k),node('dd',v))
      meta.append(row)
    }
    addMeta('反例',option.counterexample,'isCounter')
    addMeta('代价',option.tradeOff)
    addMeta('淘汰',option.rejectWhen)
    addMeta('范围',option.scopeHint)
    if(option.recommended&&option.recommendReason)addMeta('推荐理由',option.recommendReason)
    col.append(meta)
    col.onclick=()=>selectCol(at)
    col.onkeydown=e=>{
      if(e.key===' '||e.key==='Enter'){e.preventDefault();selectCol(at)}
      else if(e.key==='ArrowRight'||e.key==='ArrowLeft'){
        e.preventDefault()
        const next=(at+(e.key==='ArrowRight'?1:-1)+options.length)%options.length
        showTab(next)
        cols[next].focus()
      }
    }
    grid.append(col)
    cols.push(col)
    keycaps.push(cap)
  }

  const otherWrap=node('div',null,'askNoteWrap')
  const other=node('textarea',null,'askInput')
  other.rows=2
  other.maxLength=4000
  other.spellcheck=false
  other.placeholder='补充条件、组合取舍，或写明淘汰理由要求重出…'
  other.setAttribute('aria-label',q.question+' · 补充意见或淘汰理由')
  otherWrap.append(other)
  fieldset.append(tabs,grid,otherWrap)

  let interviewPhase='idle'
  const syncControls=()=>{
    const busy=interviewPhase!=='idle'
    const hasChoice=picked>=0
    const hasText=!!other.value.trim()
    // While an answer is on its way submit() refuses a second one. Disabling would drop the focus.
    for(const b of [sendBtn,rejectBtn,skipBtn])b.ariaDisabled=busy?'true':null
    sendBtn.disabled=!hasChoice&&!hasText
    rejectBtn.disabled=!hasText
    other.readOnly=busy
    rejectBtn.title=hasText?'按淘汰理由重新给出候选方案':'请先写明淘汰理由或新要求'
  }
  const submit=async(mode)=>{
    if(aborted||asked!==ask.decision||interviewPhase!=='idle')return
    interviewPhase='submitting'
    syncControls()
    const answers=mode==='skip'?null:mode==='reject'
      ?[{choices:[],text:other.value,rejectAll:true}]
      :[{choices:picked>=0?[picked]:[],text:other.value,rejectAll:false}]
    try{
      await call('answer',{session,task:state.task,decision:ask.decision,answers})
      await fresh()
      if(!aborted)takeFocus()
    }catch(e){
      if(asked===ask.decision){interviewPhase='idle';syncControls()}
      throw e
    }
  }
  const skipBtn=button('跳过',()=>submit('skip'),'outline')
  const rejectBtn=button('都不选，重出',()=>submit('reject'),'outline')
  const sendBtn=button('选定并继续',()=>submit('pick'),'primary')
  const ready=syncControls
  other.oninput=ready
  box.oninput=null
  box.onchange=null
  box.onkeydown=e=>{
    if(aborted||interviewPhase!=='idle'||e.isComposing)return
    if(e.key==='Enter'&&(e.metaKey||e.ctrlKey)){
      e.preventDefault()
      if(!sendBtn.disabled)sendBtn.click()
      return
    }
    if(e.target?.tagName!=='TEXTAREA'&&!e.metaKey&&!e.ctrlKey&&!e.altKey&&e.key>='1'&&e.key<='9'){
      const idx=Number(e.key)-1
      if(idx<options.length){e.preventDefault();showTab(idx);selectCol(idx)}
    }
  }
  const row=node('div',null,'row askActions')
  row.append(node('small','选择方案只用于确定方向，不会批准写入文件。'),skipBtn,rejectBtn,sendBtn)
  sheet.append(fieldset,row)
  box.classList.add('compareAsk')
  box.replaceChildren(sheet)
  ready()
  if(hasKeyboard()&&(document.activeElement===input||document.activeElement===document.body)){
    const compact=getComputedStyle(tabs).display!=='none'
    ;(compact?tabBtns[activeTab]:cols[activeTab])?.focus({preventScroll:true})
  }
}
function renderAsk(){
  const ask=state.ask,box=$('ask')
  box.hidden=!ask
  if(!ask){
    cancelAskTimer()
    asked=null
    box.classList.remove('compareAsk')
    if(box.childElementCount)box.replaceChildren()
    return
  }
  if(asked===ask.decision)return
  cancelAskTimer()
  asked=ask.decision
  if(ask.questions?.length===1&&ask.questions[0].layout==='compare'){
    renderCompareAsk(ask,box)
    return
  }
  box.classList.remove('compareAsk')
  box.oninput=null
  box.onchange=null

  const questions=ask.questions||[]
  const multiQ=questions.length>1
  let activeIdx=0
  let viewAll=false
  let interviewPhase='idle'
  const picks=questions.map(()=>new Set())
  const texts=questions.map(()=>'')
  const customOpen=questions.map(q=>!(q.options?.length))

  const hasAnswer=i=>picks[i].size>0||texts[i].trim().length>0
  const given=i=>({choices:[...picks[i]].sort((a,b)=>a-b),text:texts[i]})
  const allAnswered=()=>questions.every((_,i)=>hasAnswer(i))
  const canAcceptRecommended=questions.length>0&&questions.every(q=>q.options?.length&&q.options.some(o=>o.recommended))

  const answer=async(mode)=>{
    if(aborted||asked!==ask.decision||interviewPhase!=='idle')return
    cancelAskTimer()
    interviewPhase='submitting'
    syncState()
    let answers=null
    if(mode==='recommended'){
      // Fills in only what is still open. An answer the user already gave is never replaced.
      answers=questions.map((q,i)=>hasAnswer(i)?given(i):{choices:[q.options.findIndex(o=>o.recommended)],text:''})
    }else if(mode==='submit')answers=questions.map((_,i)=>given(i))
    try{
      await call('answer',{session,task:state.task,decision:ask.decision,answers})
      await fresh()
      if(!aborted)takeFocus()
    }catch(e){
      if(asked===ask.decision){interviewPhase='idle';syncState()}
      throw e
    }
  }

  const sheet=node('div',null,'askSheet')
  const head=node('div',null,'askHead')
  const headLeft=node('div',null,'askHeadTitle')
  headLeft.append(node('span',null,'askDot'),node('span',multiQ?'确认几处细节':'请确认一项细节','askEyebrow'))
  const headRight=node('div',null,'askHeadMeta')
  const counterEl=node('span','','askCounterMeta')
  const modeToggle=multiQ?button('全部展开',()=>{cancelAskTimer();viewAll=!viewAll;syncLayout()},'askGhostBtn'):null
  headRight.append(counterEl)
  if(modeToggle)headRight.append(modeToggle)
  head.append(headLeft,headRight)
  sheet.append(head)

  // Multi-question stepper rail (quiet numbered hairline strip).
  let rail=null
  const stepBtns=[]
  if(multiQ){
    rail=node('div',null,'askRail')
    rail.setAttribute('role','tablist')
    rail.setAttribute('aria-label','访谈问题')
    questions.forEach((q,i)=>{
      const shortText=(q.shortLabel||q.question.replace(/[？?：:].*$/,'').trim())
      const tab=node('button',null,'askStep')
      tab.type='button'
      tab.setAttribute('role','tab')
      tab.append(node('span',String(i+1).padStart(2,'0'),'askStepNum'),node('span',[...shortText].slice(0,16).join(''),'askStepLabel'),node('span','✓','askStepDone'))
      tab.onclick=()=>{cancelAskTimer();activeIdx=i;syncLayout()}
      rail.append(tab)
      stepBtns.push(tab)
    })
    sheet.append(rail)
  }

  const body=node('div',null,'askBody')
  const panels=[]
  const rowRefs=questions.map(()=>[])
  const customRefs=questions.map(()=>null)

  questions.forEach((q,qi)=>{
    const panel=node('section',null,'askPanel')
    panel.dataset.index=String(qi)
    // The remark scrolls with the first question, so a short window keeps its room for the options.
    if(!qi&&ask.lead)panel.append(node('p',ask.lead,'askRemark'))
    const qHead=node('div',null,'askQuestionRow')
    const qTitle=node('p',q.question,'askQuestion')
    if(multiQ){
      const idxBadge=node('span',String(qi+1).padStart(2,'0'),'askAllNum')
      qTitle.prepend(idxBadge)
    }
    qHead.append(qTitle)
    if(q.multiple&&multiQ)qHead.append(node('span','可多选','askMultiHint'))
    panel.append(qHead)

    const options=q.options||[]
    if(options.length){
      const list=node('div',null,'askOptions')
      list.setAttribute('role',q.multiple?'group':'radiogroup')
      list.setAttribute('aria-label',q.question)
      options.forEach((opt,oi)=>{
        const rowBtn=node('button',null,'askRow')
        rowBtn.type='button'
        rowBtn.setAttribute('role',q.multiple?'checkbox':'radio')
        rowBtn.setAttribute('aria-checked','false')
        const cap=askKeycap(oi,false,q.multiple)
        const main=node('span',null,'askRowMain')
        const line1=node('span',null,'askRowTop')
        line1.append(node('span',opt.label,'askLabel'))
        if(opt.recommended){
          line1.append(node('span','推荐','askRecTag'))
          if(opt.recommendReason)line1.append(node('span','· '+opt.recommendReason,'askRecWhy'))
        }
        main.append(line1)
        if(opt.detail)main.append(node('span',opt.detail,'askDetail'))
        // Each remark keeps its own name. A cost is not a counterexample.
        for(const [name,text] of [['反例',opt.counterexample],['代价',opt.tradeOff],['淘汰',opt.rejectWhen],['范围',opt.scopeHint]]){
          if(!text)continue
          const remark=node('span',null,'askCounter')
          remark.append(node('span',name,name==='反例'?'askCounterTag isCounter':'askCounterTag'),node('span',text,'askCounterText'))
          main.append(remark)
        }
        rowBtn.append(cap,main)
        rowBtn.onclick=()=>toggleOption(qi,oi)
        list.append(rowBtn)
        rowRefs[qi].push({btn:rowBtn,cap})
      })
      panel.append(list)
    }

    // Quiet on-demand custom note row (always open when open-ended question has no options).
    const customWrap=node('div',null,'askCustom')
    const toggleRow=options.length?node('button',null,'askCustomTrigger'):null
    const ta=node('textarea',null,'askInput')
    ta.rows=options.length?2:3
    ta.maxLength=4000
    ta.spellcheck=false
    ta.placeholder=options.length?'补充限定条件，或写下你自己的做法…':'填写你的回答…'
    ta.setAttribute('aria-label',q.question+' · '+(options.length?'补充或另外填写':'填写回答'))
    ta.oninput=()=>{texts[qi]=ta.value;syncState()}
    if(toggleRow){
      toggleRow.type='button'
      toggleRow.append(node('span','写','askKey askKeyWrite'),node('span','另外填写或补充说明…','askCustomHint'))
      toggleRow.onclick=()=>{
        if(texts[qi].trim().length>0){
          customOpen[qi]=true
          syncCustom(qi)
          ta.focus({preventScroll:true})
          return
        }
        customOpen[qi]=!customOpen[qi]
        syncCustom(qi)
        if(customOpen[qi])ta.focus({preventScroll:true})
      }
      customWrap.append(toggleRow)
    }
    customWrap.append(ta)
    panel.append(customWrap)
    customRefs[qi]={wrap:customWrap,trigger:toggleRow,ta}
    body.append(panel)
    panels.push(panel)
  })
  sheet.append(body)

  const prevBtn=multiQ?button('上一题',()=>{if(activeIdx>0){cancelAskTimer();activeIdx--;syncLayout()}},'outline'):null
  const nextBtn=multiQ?button('下一题',()=>{if(activeIdx<questions.length-1){cancelAskTimer();activeIdx++;syncLayout()}},'outline'):null
  const recBtn=canAcceptRecommended?button('按推荐默认继续',()=>answer('recommended'),'outline'):null
  const skipBtn=button('跳过',()=>answer('skip'),'outline')
  const sendBtn=button('回答并继续',()=>answer('submit'),'primary')

  const actions=node('div',null,'row askActions')
  actions.append(node('small','回答只用来继续这次任务，不会批准写入。'))
  const btnGroup=node('div',null,'row askBtnGroup')
  if(prevBtn)btnGroup.append(prevBtn)
  if(nextBtn)btnGroup.append(nextBtn)
  if(recBtn)btnGroup.append(recBtn)
  btnGroup.append(skipBtn,sendBtn)
  actions.append(btnGroup)
  sheet.append(actions)

  function syncCustom(qi){
    const ref=customRefs[qi]
    if(!ref)return
    const open=customOpen[qi]||texts[qi].trim().length>0
    ref.ta.hidden=!open
    if(ref.trigger)ref.trigger.dataset.open=String(open)
  }

  function syncState(){
    let doneCount=0
    questions.forEach((q,qi)=>{
      const answered=hasAnswer(qi)
      if(answered)doneCount++
      rowRefs[qi].forEach((r,oi)=>{
        const on=picks[qi].has(oi)
        r.btn.setAttribute('aria-checked',String(on))
        r.btn.dataset.selected=String(on)
        r.cap.textContent=on?'✓':String(oi+1)
      })
      if(stepBtns[qi])stepBtns[qi].dataset.done=String(answered)
      syncCustom(qi)
    })
    counterEl.textContent=multiQ
      ?(viewAll?'已答 '+doneCount+' / '+questions.length:(activeIdx+1)+' / '+questions.length)
      :!questions[0]?.options?.length?'':questions[0].multiple?'可多选':'单选'
    const busy=interviewPhase!=='idle'
    if(prevBtn){prevBtn.hidden=viewAll;prevBtn.disabled=activeIdx===0}
    if(nextBtn){nextBtn.hidden=viewAll||activeIdx>=questions.length-1}
    for(const b of [recBtn,skipBtn,sendBtn])if(b)b.ariaDisabled=busy?'true':null
    sendBtn.disabled=!allAnswered()
    for(const ref of customRefs)if(ref?.ta)ref.ta.readOnly=busy
  }

  function syncLayout(){
    sheet.dataset.view=viewAll?'all':'step'
    if(rail)rail.hidden=viewAll
    if(modeToggle)modeToggle.textContent=viewAll?'分步查看':'全部展开'
    panels.forEach((p,i)=>{p.hidden=!viewAll&&i!==activeIdx})
    stepBtns.forEach((b,i)=>{
      b.setAttribute('aria-selected',String(i===activeIdx))
      b.tabIndex=i===activeIdx?0:-1
    })
    syncState()
    if(!viewAll){
      const cur=panels[activeIdx]
      const focusTarget=cur?.querySelector('.askRow,textarea:not([hidden])')
      if(document.hasFocus()&&focusTarget&&box.contains(document.activeElement))focusTarget.focus({preventScroll:true})
    }
  }

  function toggleOption(qi,oi){
    if(interviewPhase!=='idle')return
    const q=questions[qi]
    if(q.multiple){
      if(picks[qi].has(oi))picks[qi].delete(oi)
      else picks[qi].add(oi)
      syncState()
      return
    }
    picks[qi].clear()
    picks[qi].add(oi)
    syncState()
    if(multiQ&&!viewAll&&qi===activeIdx){
      const nextUnanswered=questions.findIndex((_,idx)=>idx>activeIdx&&!hasAnswer(idx))
      const target=nextUnanswered>=0?nextUnanswered:(activeIdx<questions.length-1?activeIdx+1:-1)
      if(target>=0&&!allAnswered()){
        cancelAskTimer()
        activeAdvanceTimer=setTimeout(()=>{
          activeAdvanceTimer=null
          if(!aborted&&asked===ask.decision&&interviewPhase==='idle'&&!viewAll&&activeIdx===qi){
            activeIdx=target
            syncLayout()
          }
        },160)
      }
    }
  }

  box.onkeydown=e=>{
    if(aborted||interviewPhase!=='idle'||e.isComposing)return
    if(e.key==='Enter'&&(e.metaKey||e.ctrlKey)){
      e.preventDefault()
      if(!sendBtn.disabled)sendBtn.click()
      return
    }
    if(e.target?.tagName==='TEXTAREA'||e.target?.tagName==='INPUT'||e.metaKey||e.ctrlKey||e.altKey)return
    if(e.key>='1'&&e.key<='8'&&(!viewAll||!multiQ)){
      const oi=Number(e.key)-1
      const q=questions[activeIdx]
      if(q?.options&&oi<q.options.length){
        e.preventDefault()
        toggleOption(activeIdx,oi)
      }
    }else if(multiQ&&!viewAll&&(e.key==='ArrowRight'||e.key==='ArrowLeft')){
      e.preventDefault()
      const next=activeIdx+(e.key==='ArrowRight'?1:-1)
      if(next>=0&&next<questions.length){cancelAskTimer();activeIdx=next;syncLayout()}
    }
  }

  box.replaceChildren(sheet)
  syncLayout()
  if(hasKeyboard()&&(document.activeElement===input||document.activeElement===document.body))
    box.querySelector('.askRow,textarea:not([hidden])')?.focus({preventScroll:true})
}
