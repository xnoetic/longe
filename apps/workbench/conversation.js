// S-2, S-9, S-11, S-17, D-142 (#459). Append messages once. Polls and streaming do not
// replace the transcript, steal a text selection, or reset expanded evidence.
let linkedPulseTimer=0,linkedPulseTarget=null
function pulseLinkedMessage(target){
  if(linkedPulseTimer){clearTimeout(linkedPulseTimer);linkedPulseTimer=0}
  if(linkedPulseTarget&&linkedPulseTarget!==target)linkedPulseTarget.classList.remove('traceLinked')
  linkedPulseTarget=target
  target.classList.add('traceLinked')
  linkedPulseTimer=setTimeout(()=>{
    target.classList.remove('traceLinked')
    if(linkedPulseTarget===target)linkedPulseTarget=null
    linkedPulseTimer=0
  },1600)
}
// `seq` is one record, or several in order of preference. The first one the transcript shows wins.
const shownMessage=seq=>[seq].flat().map(n=>$('event-'+n)).find(Boolean)
function scrollMessageTo(seq){
  const target=shownMessage(seq)
  if(!target)return
  pinned=false
  const fold=target.closest('.retries')
  if(fold){fold.hidden=false;fold.open=true}
  target.scrollIntoView({block:'center',behavior:matchMedia('(prefers-reduced-motion:reduce)').matches?'auto':'smooth'})
  pulseLinkedMessage(target)
  $('latest').hidden=reading.scrollHeight-reading.scrollTop-reading.clientHeight<36
}
function goMessage(seq,focus=true){
  const target=shownMessage(seq)
  if(!target)return
  pinned=false
  const fold=target.closest('.retries')
  if(fold){fold.hidden=false;fold.open=true}
  if(focus)target.focus({preventScroll:true})
  target.scrollIntoView({block:'start'})
  pulseLinkedMessage(target)
  $('latest').hidden=reading.scrollHeight-reading.scrollTop-reading.clientHeight<36
}
// R-9, S-14. Failed attempts that follow each other in a turn share one closed line. A reply that was cut off
// keeps its own block until another attempt replaces it. The trace still lists every attempt.
// R-21. A change of source sends the conversation elsewhere, so that note always stays in view.
function foldRetry(block,e){
  const host=$('record'),last=host.lastElementChild
  const failed=e.kind==='attemptFailed'
  if(failed?(e.text&&e.code!=='LEAKED_TOOL_CALL'):e.kind!=='retry'||e.code==='SOURCE_SWITCH')return false
  let fold=last?.dataset.retries===e.task?last:null
  const cut=!failed&&last?.dataset.kind==='attemptFailed'?last:null
  if(!fold){
    const before=cut?.previousElementSibling
    fold=before?.dataset.retries===e.task?before:node('details',null,'retries')
    if(fold!==before){
      fold.dataset.retries=e.task
      fold.append(node('summary'))
      host.append(fold)
    }
  }
  if(cut)fold.append(cut)
  fold.append(block)
  fold.dataset.code=e.code
  if(e.step)fold.dataset.step=block.dataset.step=e.step.split('/')[0]
  return true
}
function renderRetries(byId){
  for(const fold of document.querySelectorAll('#record > .retries')){
    const turn=byId.get(fold.dataset.retries),next=fold.nextElementSibling
    const retries=[...fold.querySelectorAll('[data-kind=retry]')],count=retries.length
    const cause=msg(fold.dataset.code).split(/[，。]/)[0]
    // A tool call leaves no block here, so ask the trace whether this step has had its reply.
    const request=turn?.requests.at(-1),step=fold.dataset.step
    const live=state.busy&&!state.orphan&&!state.stream&&!turn?.phase&&!next&&request?.step===step&&request.phaseCode!=='SETTLED'
    const nth=retries.filter(x=>x.dataset.step===step).length
    const label=live?cause+(nth?'，正在重试（第 '+nth+' 次）':''):
      count?'已重试 '+count+' 次':cause
    const summary=fold.firstChild
    if(summary.textContent!==label)summary.textContent=label
    // One refused request needs one explanation, not the same sentence twice.
    if(!count&&next?.dataset.kind==='failed'&&!fold.open)fold.hidden=true
  }
}
function receiptRows(questions,text){
  const rows=[]
  for(const [at,{question}] of questions.entries()){
    const opening=question+'\n→ '
    if(!text.startsWith(opening))return null
    text=text.slice(opening.length)
    const next=questions[at+1],end=next?text.indexOf('\n'+next.question+'\n→ '):text.length
    if(end<0)return null
    rows.push([question,text.slice(0,end)])
    text=text.slice(end+1)
  }
  return rows.length?rows:null
}
// D-109, #278. Update an accepted steering message's inline status badge in-place.
function updateSteerStatus(e){
  let target=e.references?.[0]?$('event-'+e.references[0]):null
  if(!target&&e.request)target=document.querySelector('#record article[data-steer-request="'+CSS.escape(e.request)+'"]')
  const badge=target?.querySelector('.steerStatus')
  if(!badge)return
  if(e.kind==='steerDelivered'){
    const round=e.step?e.step.split('/')[0]:''
    badge.dataset.steerState='delivered'
    badge.textContent=round?'已送达 · 第 '+round+' 步':'已送达'
  }else if(e.kind==='steerNotDelivered'){
    badge.dataset.steerState='returned'
    badge.textContent='未送达，已退回草稿'
  }
}
function renderPendingSend(sendKey,text,files){
  const host=$('record')
  if(!host||!sendKey)return null
  ledger.upsertPending(sendKey,{kind:'accepted',request:sendKey,text,attachments:files})
  let block=host.querySelector(':scope > [data-send-key="'+CSS.escape(sendKey)+'"]')
  if(!block){
    block=node('article',null,'user')
    block.dataset.kind='accepted'
    block.dataset.sendKey=sendKey
    block.tabIndex=-1
    if(text)block.append(node('pre',text))
    if(files?.length)block.append(fileList(files,true))
    block.append(node('small','待确认发送','deliveryTag'))
    host.append(block)
  }
  block.dataset.deliveryState='pending'
  const tag=block.querySelector(':scope > .deliveryTag')
  if(tag)tag.textContent='待确认发送'
  return block
}
function markPendingSendState(sendKey,deliveryState){
  if(!sendKey)return
  const block=$('record')?.querySelector(':scope > [data-send-key="'+CSS.escape(sendKey)+'"]')
  if(!block)return
  block.dataset.deliveryState=deliveryState
  const tag=block.querySelector(':scope > .deliveryTag')
  if(tag)tag.textContent=deliveryState==='unsure'?'发送结果待核对':'待确认发送'
}
function removePendingSend(sendKey){
  if(!sendKey)return
  const block=$('record')?.querySelector(':scope > [data-send-key="'+CSS.escape(sendKey)+'"][data-delivery-state]')
  block?.remove()
}
function fillResourceWriteCard(block,card){
  const statusLabels={
    pending:'待确认（未写入）',
    accepted:'写入核对中',
    applied:'已写入',
    rejected:'已拒绝（原文未变）',
    voided:'已作废（未写入）',
    outcome_unknown:'结果不明（未自动重试）'
  }
  const isApplied=card.status==='applied'&&card.applied===true
  const isCreate=card.mode==='create'
  const deltaSign=card.charDelta>0?'+':''
  const mergedTag=(card.mergedEdits||1)>1?` · 已合并 ${card.mergedEdits} 次提议`:''
  const charLine=isCreate
    ?`新增条目 · ${card.afterChars} 字（+${card.afterChars} 字）`
    :`${card.beforeChars} 字 → ${card.afterChars} 字（${deltaSign}${card.charDelta} 字${card.majorChange?' · 改动超一半':''}${mergedTag}）`
  const titleLine=isCreate
    ?`新增：${card.afterTitle}`
    :(card.beforeTitle&&card.beforeTitle!==card.afterTitle?`${card.beforeTitle} → ${card.afterTitle}`:card.afterTitle)
  block.dataset.cardId=card.cardId
  block.dataset.status=card.status
  block.dataset.applied=String(isApplied)
  const head=node('div',null,'rwHead')
  head.append(
    node('strong',titleLine,'rwTitle'),
    node('span',statusLabels[card.status]||card.status,'rwBadge rwState-'+(card.status||'pending'))
  )
  const meta=node('div',null,'rwMeta')
  meta.append(
    node('span',`${card.appName}（代次 ${card.appGeneration}） · 容器「${card.containerName}」(${card.containerId}) · 条目 ${card.itemId}`),
    node('span',`${charLine} · 提议者 ${card.proposer}`)
  )
  const nodes=[head,meta]
  if(card.message)nodes.push(node('p',card.message,'rwMsg'))
  const actRow=node('div',null,'row rwActions')
  const digestText=isApplied&&card.newDigest
    ?`写入后摘要 ${card.newDigest.slice(0,12)}`
    :`提议摘要 ${(card.proposedDigest||'').slice(0,12)}`
  actRow.append(node('small',digestText,'secondary'))
  const btnText=card.status==='pending'?'核对差异并决定…'
    :card.status==='outcome_unknown'?'核对最新摘要…'
    :'查看差异记录'
  const btnCls=card.status==='pending'||card.status==='outcome_unknown'?'primary':'outline'
  const openBtn=button(btnText,()=>present('resourceWriteReview',card.cardId),btnCls+' rwOpenBtn')
  openBtn.disabled=aborted||opening||starting||sending||!!presenting||!!state?.readOnly||!!pending
  actRow.append(openBtn)
  nodes.push(actRow)
  block.replaceChildren(...nodes)
}
function renderResourceWriteCards(){
  const cards=state?.resourceWrite?.cards
  if(!cards?.length)return
  const byId=new Map(cards.map(c=>[c.cardId,c]))
  for(const el of document.querySelectorAll('#record > .rwCard[data-card-id]')){
    const latest=byId.get(el.dataset.cardId)
    if(!latest)continue
    const sig=JSON.stringify(latest)+'|'+(state?.readOnly?1:0)
    if(el.dataset.sig===sig)continue
    el.dataset.sig=sig
    fillResourceWriteCard(el,latest)
  }
}
function renderTypesetEvent(entry){
  const e=entry.item,ts=e.typeset
  if(!ts||$('event-'+entry.seq))return
  const block=node('article',null,'rwCard typesetCard')
  block.id='event-'+entry.seq
  block.dataset.kind=e.kind
  block.dataset.manuscriptId=ts.manuscriptId||''
  if(e.task)block.dataset.task=e.task
  block.tabIndex=-1
  const head=node('div',null,'row rwHead')
  const title=ts.blockingCode
    ?(ts.blockingAction?'书稿试排需要确认':'书稿试排未完成')
    :`书稿试排（第 ${ts.attemptNumber||1} 次）`
  const badge=node('span',ts.blockingCode?(ts.blockingAction?'待补齐':'未完成'):ts.stale?'不是这一稿的':(ts.ok?'试排通过':`发现 ${ts.issueCount||0} 处问题`),
    'rwBadge '+(ts.blockingCode?'rwPending':ts.ok?'rwApplied':'rwPending'))
  head.append(node('strong',title),badge)
  if(ts.formatVersion)head.append(node('span',`格式版本 ${ts.formatVersion}`,'secondary'))
  block.append(head)
  block.append(node('p',e.text||ts.blockingMessage||'','rwMsg'))
  if(ts.blockingAction==='login'||ts.blockingAction==='consent'){
    const actRow=node('div',null,'row rwActions')
    const statusHint=node('span','','secondary')
    const label=ts.blockingAction==='login'?'登录并连接灯下账户…':'同意把这份书稿发到灯下试排…'
    const btn=button(label,async()=>{
      if(typeof window.Longe?.openTypesetSetup!=='function')return
      btn.disabled=true
      try{
        const res=await window.Longe.openTypesetSetup(ts.manuscriptId,ts.blockingAction)
        if(res?.ok){
          statusHint.textContent='已补齐，可继续让 Agent 试排。'
          badge.textContent='已就绪'
          badge.className='rwBadge rwApplied'
        }else{
          btn.disabled=false
          if(res?.cancelled)statusHint.textContent='已取消。'
        }
      }catch{
        btn.disabled=false
        statusHint.textContent='操作未完成，请重试。'
      }
    },'primary typesetSetupBtn')
    actRow.append(btn,statusHint)
    block.append(actRow)
  }
  $('record').append(block)
}
// Skills S-8 / R-10. Only a journalled proposal gets an action. Model prose, links and
// fenced code are never treated as a request to install a skill. Preview is read-only.
function renderSkillProposal(entry){
  const {item,seq}=entry,owner=session,source=item.skillProposal?.markdown
  if(typeof source!=='string'||!source||$('event-'+seq))return
  const block=node('article',null,'rwCard skillProposal')
  block.id='event-'+seq
  block.dataset.kind=item.kind
  if(item.task)block.dataset.task=item.task
  block.tabIndex=-1
  const heading=node('h3','把这个技能导入 Longe 工作台？')
  const draft=node('details')
  draft.append(node('summary','技能草稿 · SKILL.md'),node('pre',source))
  const status=node('p',null,'secondary')
  status.setAttribute('role','status')
  const actions=node('div',null,'row')
  const preview=button('查看并导入',async()=>{
    if(owner!==session||aborted||preview.disabled)return
    preview.disabled=skip.disabled=true
    status.textContent='正在打开技能库…'
    try{
      await Longe.previewSkill(owner,seq)
      status.textContent=''
    }catch(error){
      status.textContent=error.message==='DETACHED_WINDOW'?'请回到主窗口查看并导入技能。':
        error.message==='REVOKED'?'请先在应用管理中连接工作台和技能库。':
        error.message==='UNAVAILABLE'?'请先在应用管理中启用技能库。':'无法打开这份草稿。请回到原会话再试一次。'
    }finally{if(!aborted)preview.disabled=skip.disabled=false}
  },'primary')
  const skip=button('暂不导入',()=>{
    heading.hidden=actions.hidden=true
    draft.open=false
    status.textContent='暂不导入，草稿保留在这段对话里。'
    draft.querySelector('summary').focus({preventScroll:true})
  })
  draft.ontoggle=()=>{
    if(draft.open&&actions.hidden){heading.hidden=actions.hidden=false;status.textContent=''}
  }
  actions.append(preview,skip)
  block.append(heading,draft,status,actions)
  $('record').append(block)
}
function renderEvent(entry,replay=false){
  const e=entry.item,doc=e.document
  if(e.kind==='skillReviewed')return renderSkillReview(entry)
  if(e.kind==='skillProposed')return renderSkillProposal(entry)
  if(e.kind==='steerDelivered'||e.kind==='steerNotDelivered')return updateSteerStatus(e)
  if(e.kind==='toolResult'&&e.finding)return renderFinding(entry,replay)
  if(e.kind==='toolResult'&&e.typeset)return renderTypesetEvent(entry)
  if(e.kind==='memorySaved'||e.kind==='memoryProposed'||e.kind==='memoryNotice')return renderMemoryInlineEvent(entry)
  if(e.kind==='calendarReminderProposed'&&e.calendarReminder)return renderCalendarReminderInlineEvent(entry,replay)
  if(e.kind==='resourceWriteProposed'&&e.resourceWriteCard){
    if($('event-'+entry.seq))return
    const live=(state?.resourceWrite?.cards||[]).find(c=>c.cardId===e.resourceWriteCard.cardId)
    const model=live||e.resourceWriteCard
    const sig=JSON.stringify(model)+'|'+(state?.readOnly?1:0)
    const existingCard=[...document.querySelectorAll('#record > .rwCard[data-card-id]')].find(el=>el.dataset.cardId===e.resourceWriteCard.cardId)
    if(existingCard){
      if(existingCard.dataset.sig!==sig){
        existingCard.dataset.sig=sig
        fillResourceWriteCard(existingCard,model)
      }
      return
    }
    const block=node('article',null,'rwCard')
    block.id='event-'+entry.seq
    block.dataset.kind=e.kind
    if(e.task)block.dataset.task=e.task
    block.tabIndex=-1
    block.dataset.sig=sig
    fillResourceWriteCard(block,model)
    $('record').append(block)
    return
  }
  if(e.kind==='liupeiDelivery'&&e.liupeiJob)return renderDelivery(entry)
  if(!noteLabels[e.kind]||e.kind==='published'||e.kind==='review')return
  const type=e.kind==='accepted'||e.kind==='steerAccepted'?'user':e.kind==='plan'||e.kind==='projectPlanReview'||e.kind==='projectPlanAmendReview'?'plan':['failed','attemptFailed','interrupt'].includes(e.kind)?'issue':
    e.kind==='receipt'?'done':e.kind==='answer'?'answer':'note'
  const block=node('article',null,type)
  block.dataset.kind=e.kind
  if(e.task)block.dataset.task=e.task
  if(e.kind==='steerAccepted'){
    block.classList.add('steerMessage')
    if(e.request)block.dataset.steerRequest=e.request
  }
  block.id='event-'+entry.seq
  block.tabIndex=-1
  if(['plan','issue','done'].includes(type)&&(e.kind!=='attemptFailed'||e.text))block.append(node('h3',noteLabels[e.kind]))
  if(e.kind==='summary'){
    const details=node('details')
    details.append(node('summary','已整理上下文 · 原记录仍可查阅'),node('pre',e.text))
    if(e.references?.length){
      const row=node('div',null,'row original')
      const open=button('查看整理前的 '+e.references.length+' 条记录',()=>pop(open,e.references.map(seq=>$('event-'+seq)).filter(Boolean)
        .map(target=>['#'+target.id.slice(6)+' · '+(noteLabels[target.dataset.kind]||'原文'),()=>goMessage(target.id.slice(6))])),'outline')
      open.setAttribute('aria-haspopup','menu')
      row.append(open)
      details.append(row)
    }
    block.append(details)
  } else if(e.kind==='receipt'&&doc){
    block.append(node('pre',doc.target+'　·　'+doc.format))
    const more=node('details')
    more.append(node('summary','查看回执'),node('pre','操作号 '+doc.id+'\n原版本 '+doc.before+'\n写入后 '+doc.after+
      '\n记录时间 '+new Date(entry.time).toLocaleString('zh-CN')))
    const open=node('button','打开文档','openResult')
    open.hidden=true
    open.dataset.record=doc.id
    open.onclick=guard(()=>present('publication'))
    block.append(more,open)
  } else if((e.kind==='projectPlanReview'||e.kind==='projectPlanAmendReview')&&e.projectPlanDraft){
    // T-98, R-27, D-89 (#156, #175, #176, #178). Read-only preview on the signed page; confirmation & mode switch happen ONLY on Host sheet.
    const isAmend=e.kind==='projectPlanAmendReview'
    const d=e.projectPlanDraft,wrap=node('div',null,'projectPlanPreview')
    const section=(label,items,mono=false)=>{
      const box=node('div',null,'ppSec')
      box.append(node('strong',label))
      if(!items?.length){box.append(node('p','（无）','tcNote'));return box}
      const ul=node('ul',null,'ppList')
      for(const it of items)ul.append(node('li',it,mono?'tcMono':null))
      box.append(ul)
      return box
    }
    const critBox=node('div',null,'ppSec')
    critBox.append(node('strong','验收判据'))
    const critItems=d.structuredCriteria?.length
      ?d.structuredCriteria
      :(d.criteria||[]).map(text=>({text,mode:'manual',verifyCommand:null}))
    if(!critItems.length){critBox.append(node('p','（无）','tcNote'))}
    else{
      const modeNames={command:'实测',cold_review:'冷复核',manual:'人工'}
      const ul=node('ul',null,'ppList')
      for(const it of critItems){
        const li=node('li')
        li.append(node('span',modeNames[it.mode]||'人工','tcTag'),' ',it.text||'')
        if(it.verifyCommand)li.append(' ',node('span',it.verifyCommand,'tcMono tcMuted'))
        ul.append(li)
      }
      critBox.append(ul)
    }
    if(isAmend&&d.amendReason)wrap.append(node('p','偏离理由：'+d.amendReason,'tcNote'))
    wrap.append(node('p',d.goal||'','ppGoal'),
      critBox,
      section('不碰范围',d.outOfScope),
      ...(d.outOfScopePaths?.length?[section('不碰路径',d.outOfScopePaths,true)]:[]),
      section('拟动文件',d.plannedFiles,true),
      section('拟跑验证命令',d.verifyCommands,true),
      node('p',isAmend?'只读预览：计划修订确认仅在宿主受信确认页完成，且绝不扩大访问权限。':'只读预览：计划确认与权限切换仅在宿主受信确认页完成。','tcNote'))
    const actRow=node('div',null,'row ppActions')
    const openBtn=button(isAmend?'核对契约修订…':'打开受信确认…',()=>present('review'),'primary ppOpen')
    openBtn.dataset.planSeq=String(entry.seq)
    openBtn.dataset.planKind=isAmend?'projectPlanAmend':'projectPlan'
    openBtn.hidden=isAmend
      ?(state?.pending!=='projectPlanAmend'||state?.pendingProjectPlanAmend?.planSeq!==entry.seq)
      :(state?.pending!=='projectPlan'||state?.pendingProjectPlan?.planSeq!==entry.seq)
    actRow.append(openBtn)
    if(!isAmend){
      const coldBtn=button('批准前冷复核草案',()=>present('coldReview',undefined,e.task),'outline ppColdBtn')
      coldBtn.dataset.planSeq=String(entry.seq)
      coldBtn.dataset.task=e.task||''
      coldBtn.hidden=state?.pending!=='projectPlan'||state?.pendingProjectPlan?.planSeq!==entry.seq
      actRow.append(coldBtn)
    }
    wrap.append(actRow)
    block.append(wrap)
  } else if(e.kind==='answered'){
    // D-87. The question event holds the exact wording, so a line break in it or in an answer cannot shift a row.
    const skipped=e.text.startsWith('未回答：')
    const asked=events.findLast(x=>x.item.kind==='question'&&x.item.task===e.task&&x.seq<entry.seq)?.item
    const rows=skipped?null:receiptRows(asked?.questions||[],e.text)
    block.classList.add('interviewReceipt')
    if(asked?.lead)block.append(node('p',asked.lead,'receiptLead'))
    const head=node('div',null,'receiptHead')
    head.append(node('span',null,'askDot'),node('span',skipped?'已跳过访谈':'访谈已确认','receiptTitle'))
    block.append(head)
    if(rows){
      const list=node('dl',null,'receiptList')
      for(const [question,answer] of rows){
        const row=node('div',null,'receiptRow')
        row.append(node('dt',question),node('dd',answer))
        list.append(row)
      }
      block.append(list)
    } else block.append(node('p',e.text,'receiptSkip'))
  } else if(e.kind==='failed'){
    const text=e.code==='SKILL_REVIEW_INCOMPLETE'?e.detail||msg(e.code):
      e.text&&e.text!=='执行中断。'?e.text:(e.detail||msg(e.code))
    block.append(node('pre',text))
    if(e.code==='UNREACHABLE'){
      const act=node('div',null,'row original')
      act.append(button('打开模型提供方',()=>present('models'),'outline'))
      block.append(act)
    }else if(e.code==='QUOTA'){
      const act=node('div',null,'row original')
      act.append(button('查看用量与额度',()=>present('usage'),'outline'))
      block.append(act)
    }
  }
  else if(e.kind==='attemptFailed'){
    if(!e.text&&e.code==='CANCELLED')return
    block.append(node('pre',e.text||e.detail||msg(e.code)))
  }
  else if(type==='answer'||type==='plan')block.append(markdown(e.text))
  else if(e.kind==='accepted'&&e.text&&e.text.includes('\n\n[Board context]\n')){
    const splitAt=e.text.indexOf('\n\n[Board context]\n')
    const mainText=e.text.slice(0,splitAt)
    const metaText=e.text.slice(splitAt+2)
    if(mainText)block.append(node('pre',mainText))
    const fold=node('details',null,'boardCtxFold')
    fold.append(node('summary','看板上下文'),node('pre',metaText))
    block.append(fold)
  }
  else if(e.kind==='workOrder'){
    // R-27, S-108 (#419). The one work order before a planned turn may end: facts only, folded.
    const fold=node('details',null,'workOrder')
    fold.append(node('summary','宿主打回一次：计划里的验证还没跑通'),node('pre',e.text))
    block.append(fold)
  }
  else if(e.text)block.append(node('pre',e.text))
  else if(!e.attachments)return
  if(e.attachments)block.append(fileList(e.attachments,true))
  if(e.kind==='steerAccepted'){
    const statusRow=node('div',null,'steerStatusRow')
    const badge=node('span','已排队，下一步生效','steerStatus')
    badge.dataset.steerState='queued'
    statusRow.append(badge)
    block.append(statusRow)
  }
  if(e.kind==='accepted'&&e.skill)block.append(skillNote(e.skill))
  if(e.kind==='accepted'&&(e.method||e.executor==='liupei'))block.append(methodNote(e.method,e.executor,e.methodOptions))
  if(type==='answer'){
    const accepted=events.find(x=>x.item.kind==='accepted'&&x.item.task===e.task)
    for(const stamp of accepted?.item.segments||[]){
      const source=accepted.item.materialSources?.find(s=>s.pointer===stamp.pointer)
      const materialSession=session
      async function checkSource(open){
        const ok=await Longe.replayMaterial(materialSession,stamp.pointer,accepted.seq,open).catch(()=>false)
        if(!ok){
          link.disabled=true
          link.textContent='出处不可用 (MISSING)'
        }
      }
      const link=button('出处 · '+(source?.bookTitle||stamp.pointer),()=>checkSource(true),'refLink')
      link.title=stamp.pointer
      link.dataset.refUri=stamp.pointer
      block.append(link)
      if(replay)checkSource(false)
    }
    const seat=events.find(x=>x.item.kind==='modelIntent'&&x.item.task===e.task)?.item.model?.replace(/^agent:/,'')
    if(isLocalAgent(seat)){
      const head=node('div',null,'row deliveryHead')
      head.append(symbol(localIcons[seat]),node('small',localNames[seat],'methodNote'))
      block.dataset.executor=seat
      block.prepend(head)
    }
    if(accepted?.item.executor==='liupei'){
      block.dataset.executor='liupei'
      const head=node('div',null,'row deliveryHead')
      head.append(node('small','六辔 Agent','methodNote'))
      const prose=block.querySelector('.prose')
      if(prose){
        const labels=new Set(['结果','依据','还不确定','下一步'])
        for(const p of [...prose.querySelectorAll(':scope > p')]){
          const nodes=[...p.childNodes].filter(n=>n.nodeType!==3||n.textContent.trim()!=='')
          if(nodes[0]?.localName!=='strong'||!labels.has(nodes[0].textContent.trim()))continue
          if(nodes.length===1){p.classList.add('deliveryLabel');continue}
          if(nodes[1]?.localName==='br'){
            const headP=node('p',null,'deliveryLabel')
            headP.append(nodes[0])
            nodes[1].remove()
            p.before(headP)
          }
        }
        const tail=prose.lastElementChild
        const m=tail?.localName==='p'&&tail.textContent.trim().match(/^状态：(已发布|按要求停手|副本已核对|草稿|仍待核实)$/)
        if(m){
          tail.className='deliveryState'
          tail.dataset.state=m[1]==='已发布'||m[1]==='副本已核对'?'verified':m[1]==='仍待核实'?'pending':'muted'
          head.append(tail)
        }
      }
      block.prepend(head)
    }
  }
  if(e.kind==='accepted'&&e.request){
    const existing=$('record').querySelector(':scope > [data-send-key="'+CSS.escape(e.request)+'"]')
    if(existing){
      if(!existing.hasAttribute('data-delivery-state'))return
      existing.id='event-'+entry.seq
      existing.dataset.kind=e.kind
      if(e.task)existing.dataset.task=e.task
      existing.removeAttribute('data-delivery-state')
      existing.replaceChildren(...block.childNodes)
      ledger.acceptPending(e.request,entry.seq,entry)
      const actions=node('div',null,'row messageButtons userMeta')
      actions.append(node('time',localTime(entry.time)),button('复制',()=>copyValue(e.text),null,'copy'))
      const group=node('details',null,'turnActions')
      group.id='tools-'+entry.seq
      group.hidden=true
      existing.after(actions,group)
      return
    }
  }
  if($('event-'+entry.seq))return
  if(foldRetry(block,e))return
  const host=$('record')
  if(e.kind==='accepted'&&e.request)block.dataset.sendKey=e.request
  host.append(block)
  if(type==='answer'&&e.ui)attachGeneratedUi(block,entry)
  if(type==='user'){
    const actions=node('div',null,'row messageButtons userMeta')
    actions.append(node('time',localTime(entry.time)),button('复制',()=>copyValue(e.text),null,'copy'))
    if(e.kind==='accepted'){
      const group=node('details',null,'turnActions')
      group.id='tools-'+entry.seq
      group.hidden=true
      host.append(actions,group)
    }else{
      host.append(actions)
    }
  }
  if(['plan','answer','done'].includes(type)){
    const actions=node('div',null,'row messageButtons')
    actions.dataset.seq=entry.seq
    actions.dataset.task=e.task
    if(type!=='done'){
      actions.append(button('复制',()=>copyValue(e.text),null,'copy'))
      if(type==='answer'){
        let openNoteBtn=null
        const captureBtn=button('收进笔记',async()=>{
          if(!session||captureBtn.disabled)return
          captureBtn.disabled=true
          try{
            const res=await window.Longe.captureNote(session,entry.seq)
            if(res?.cancelled)return
            const openShiye=()=>{if(res?.shiyeKey&&window.Longe.openProvider)window.Longe.openProvider(res.shiyeKey)}
            if(!openNoteBtn&&res?.shiyeKey){
              openNoteBtn=button('去看看',openShiye,'noteOpenLink')
              captureBtn.after(openNoteBtn)
            }
            captureBtn.dataset.captured='true'
            if(res?.status==='existing')toast('已收，去看看','去看看',openShiye)
            else toast('已收进拾页笔记','去看看',openShiye)
          }catch(err){
            toast(msg(err))
          }finally{
            captureBtn.disabled=false
          }
        },'noteCaptureBtn')
        captureBtn.prepend(symbol('book'))
        captureBtn.dataset.answerSeq=String(entry.seq)
        actions.append(captureBtn)
      }
      for(const [value,label] of [['up','好的回答'],['down','有问题的回答']]){
        const rate=button(label,()=>editSession('rating',{at:entry.seq,text:traceModel.ratings.get(entry.seq)===value?'clear':value}),null,'like')
        rate.dataset.rating=value
        rate.setAttribute('aria-pressed','false')
        actions.append(rate)
      }
    }
    const fork=button('在新对话中分支',()=>{
      const turn=traceModel.turns.find(t=>t.id===e.task)
      if(turn?.boundary)return forkSession(session,turn.boundary)
    },'branch','fork')
    const usage=button('查看本轮用量',()=>turnUsage(e.task),'usageLink','usage')
    usage.append(node('span'))
    const criteria=button('带入验收清单',()=>applySkillCriteria(entry.seq),'criteriaBtn')
    criteria.hidden=true
    const criteriaHint=node('small','尚有待你决定的项','criteriaHint')
    criteriaHint.hidden=true
    const cold=button('独立冷复核',()=>present('coldReview',undefined,e.task),'coldReviewBtn')
    cold.hidden=true
    actions.append(fork,usage,criteria,criteriaHint,cold,node('time',localTime(entry.time)))
    host.append(actions)
  }
}
function applySkillCriteria(answerSeq){
  const link=(state?.skillCriteria||[]).find(c=>c.answerSeq===answerSeq)
  if(!link||!link.rows?.length||state?.readOnly)return
  const lines=link.rows.map((r,i)=>`${i+1}. ${r.scenario} → ${r.expected}`).join('\n')
  const forPlan=state?.bound&&state?.access==='plan'
  const header=forPlan
    ?'请按以下验收判据（criteria）调用 propose_plan 拟定计划契约：'
    :'请按以下验收判据清单实现并核对：'
  const snippet=header+'\n'+lines
  input.value=input.value.trim()?input.value.trimEnd()+'\n\n'+snippet:snippet
  resize();queueSave();input.focus({preventScroll:true})
  const clipped=link.truncated?'（表格较长，只取前 '+link.rows.length+' 条）':''
  toast(forPlan
    ?'已将 '+link.rows.length+' 条验收判据带入计划草案'+clipped+'，确认后再发送'
    :'已将 '+link.rows.length+' 条验收判据填入草稿'+clipped+'，确认后再发送')
}
function turnUsage(task){
  const turn=traceModel.turns.find(t=>t.id===task)
  if(!turn)return
  const t=turn.totals,requests=turn.requests.filter(r=>r.end||!state.busy)
  const rows=[pair('第 '+turn.number+' 轮',usageLabel(t))]
  const providers=new Set(requests.map(r=>[r.options?.destination,r.options?.label||r.model].filter(Boolean).join(' / ')))
  if(providers.size)rows.push(pair('提供方 / 模型',[...providers].join('、')))
  if(t.provider){
    rows.push(pair('未缓存输入',Math.max(0,t.input-t.cached)+' tok'),
      pair('缓存读取',t.cached+' tok'),pair('输出',t.output+' tok'))
    const reasoning=requests.reduce((n,r)=>n+(r.usage?.reasoning||0),0)
    if(reasoning)rows.push(pair('其中推理',reasoning+' tok'))
  }
  if(t.local){
    for(const [name,field] of [['本机输入','input'],['本机输出','output']]){
      const n=requests.reduce((total,r)=>total+(r.local?r.usage?.[field]||0:0),0)
      rows.push(pair(name,n.toLocaleString()+' 字节'))
    }
  }
  rows.push(node('h3','请求明细'))
  for(const r of requests){
    const label='请求 #'+r.index+' · '+(stageNames[r.options?.stage]||r.phase)
    const b=button(label,()=>{
      $('organizer').close()
      locateTrace(r,'用量')
    },'usageDetail')
    b.append(node('span',r.usage?(r.usage.input+r.usage.output).toLocaleString()+(r.local?' 字节':' tok'):'未报告用量'))
    rows.push(b)
  }
  modal('本轮用量',rows,null)
}
const openedColdReviews=new Set()
function canColdReview(turn){
  if(!turn?.boundary||state?.readOnly||state?.busy)return false
  const accepted=events.find(e=>e.item.kind==='accepted'&&e.item.task===turn.id)
  if(accepted?.item.executor==='liupei')return false
  const hasEdit=turn.tools.some(t=>(t.name==='write_file'||t.name==='edit_file')&&!t.failed&&t.result)
  const hasPlan=events.some(e=>e.item.kind==='plan'&&e.item.task===turn.id)
  const hasUnreg=(state?.turnChecks||[]).some(c=>c.task===turn.id&&(c.files?.length>0||c.unregisteredWriteCount>0))
  return hasEdit||hasPlan||hasUnreg
}
const triageLabels={open:'待处理',brought_to_draft:'已带回修复',dismissed:'已人工驳回'}
function renderColdReviews(){
  const host=$('record')
  if(!host)return
  const list=state?.coldReviews||[]
  const wanted=new Set(list.map(r=>r.reviewId))
  for(const old of host.querySelectorAll(':scope > .coldReviewCard')){
    if(!wanted.has(old.dataset.reviewId))old.remove()
  }
  for(const rev of list){
    const anchor=[...host.querySelectorAll('.messageButtons[data-task]')]
      .filter(el=>el.dataset.task===rev.task).at(-1)
      ||[...host.querySelectorAll(':scope > article[data-kind="projectPlanReview"]')]
        .filter(el=>el.dataset.task===rev.task).at(-1)
    if(!anchor)continue
    const existing=host.querySelector(':scope > .coldReviewCard[data-review-id="'+CSS.escape(rev.reviewId)+'"]')
    const sig=JSON.stringify(rev)+'|'+(state?.readOnly?1:0)
    if(existing&&existing.dataset.sig===sig)continue

    const card=node('section',null,'coldReviewCard')
    card.dataset.reviewId=rev.reviewId
    card.dataset.task=rev.task
    card.dataset.sig=sig
    const key=(session||'')+'|'+rev.reviewId
    const fold=node('details',null,'coldReviewFold')
    fold.open=openedColdReviews.has(key)||rev.status==='running'||rev.status==='completed'

    const sum=node('summary',null,'coldReviewHead')
    const title='独立冷复核 · 零历史 · '+(rev.modelLabel||rev.modelId)
    const statusText=rev.status==='running'?'复核中…':rev.status==='completed'?'已完成':rev.status==='stopped'?'已停止':'复核失败'
    const tag=rev.perspective==='verify'?'做验收':'挑漏洞'
    sum.append(node('span',title,'coldReviewTitle'),node('span',tag,'coldReviewTag'))
    if(rev.originLabel){
      sum.append(node('span',rev.originLabel,'coldReviewTag'+(rev.sameOrigin?' coldReviewWarn':'')))
    }
    if(rev.degraded)sum.append(node('span','当前文件内容','coldReviewTag'))
    if(rev.triageStatus&&rev.triageStatus!=='open'){
      sum.append(node('span',triageLabels[rev.triageStatus]||rev.triageStatus,'coldReviewTag'))
    }
    sum.append(node('span',statusText,'coldReviewState'))
    if(rev.usage)sum.append(node('span',(rev.usage.input+rev.usage.output).toLocaleString()+' tok','coldReviewUsage'))
    fold.append(sum)

    const body=node('div',null,'coldReviewBody')
    if(rev.truncatedFiles?.length){
      body.append(node('p','发送包截断：'+rev.truncatedFiles.join('、')+'（超出 256 KiB 已头尾截断）','tcNote'))
    }
    if(rev.status==='running'){
      body.append(node('p','正在零历史只读核查中…','secondary'))
    }else if(rev.status==='completed'){
      body.append(markdown(rev.text||'（无输出）'))
      if(rev.citations?.length){
        const verifiedCount=rev.citations.filter(c=>c.verified).length
        const unverifiedCount=rev.citations.length-verifiedCount
        const citFold=node('details',null,'crSubFold')
        citFold.append(node('summary',`引用核验：已核实 ${verifiedCount} / 共 ${rev.citations.length} 条`+(unverifiedCount?` · 未核实 ${unverifiedCount} 条`:''),'crSubSummary'))
        const ul=node('ul',null,'crSubList')
        for(const c of rev.citations){
          const li=node('li',null,'crCitItem')
          li.append(node('span',c.verified?'已核实':'未核实','tcTag'+(c.verified?'':' tcOutOfPlan')),' ',
            node('span',c.path,'tcMono'),' · ',node('span',c.reason,'tcMuted'))
          if(c.quote)li.append(' ',node('span','「'+c.quote.slice(0,80)+'」','tcMono tcMuted'))
          ul.append(li)
        }
        citFold.append(ul)
        body.append(citFold)
      }
      if(rev.readAudit?.length){
        const audFold=node('details',null,'crSubFold')
        audFold.append(node('summary',`外发审计：冷复核额外读取了 ${rev.readAudit.length} 项`,'crSubSummary'))
        const ul=node('ul',null,'crSubList')
        for(const item of rev.readAudit)ul.append(node('li',item,'tcMono'))
        audFold.append(ul)
        body.append(audFold)
      }
      if(rev.triageStatus==='dismissed'&&rev.triageReason){
        body.append(node('p','已人工驳回：'+rev.triageReason,'tcNote'))
      }
    }else{
      body.append(node('p','冷复核未完成：'+(causes[rev.code]||rev.code||'执行中断'),'secondary'))
    }
    const foot=node('div',null,'row coldReviewActions')
    if(rev.status==='running'){
      const stopBtn=button('停止复核',()=>once(stopBtn,async()=>{
        await call('coldReviewStop',{session,task:rev.task});await fresh()
      }),'outline')
      foot.append(stopBtn)
    }else if(rev.status==='completed'&&rev.text&&!state?.readOnly){
      // D-85, #178: fills draft ONLY, never auto-submits! Optional plan carry-forward via chip.
      const bringBtn=button('带回主会话修复',()=>once(bringBtn,async()=>{
        const snippet='根据独立冷复核（'+rev.modelLabel+'）意见修复以下问题：\n\n'+rev.text.trim()
        input.value=input.value.trim()?input.value.trimEnd()+'\n\n'+snippet:snippet
        if(rev.planSeq&&state?.bound)setContinuePlan(rev.planSeq)
        resize();queueSave();input.focus({preventScroll:true})
        try{await call('triageColdReview',{session,reviewId:rev.reviewId,task:rev.task,status:'brought_to_draft'});await fresh()}catch{}
        toast(rev.planSeq?'已将冷复核意见填入草稿并勾选沿用计划 #'+rev.planSeq+'，确认后再发送':'已将冷复核意见填入草稿，确认后再发送')
      }),'outline')
      foot.append(bringBtn)
      if(rev.triageStatus!=='dismissed'){
        const dismissBox=node('div',null,'crDismissBox')
        dismissBox.hidden=true
        const reasonInput=node('input')
        reasonInput.type='text';reasonInput.maxLength=500
        reasonInput.placeholder='填写驳回理由（如：误报，已有测试覆盖）'
        reasonInput.setAttribute('aria-label','人工驳回理由')
        const confirmDismiss=button('确认驳回',()=>once(confirmDismiss,async()=>{
          const reason=reasonInput.value.trim()
          if(!reason){reasonInput.focus();toast('请先填写驳回理由');return}
          await call('triageColdReview',{session,reviewId:rev.reviewId,task:rev.task,status:'dismissed',reason})
          await fresh()
        }),'outline')
        dismissBox.append(reasonInput,confirmDismiss)
        foot.append(button('人工驳回',()=>{
          dismissBox.hidden=!dismissBox.hidden
          if(!dismissBox.hidden)reasonInput.focus()
        },'textlink'))
        body.append(dismissBox)
      }else{
        const resetBtn=button('重置待处理',()=>once(resetBtn,async()=>{
          await call('triageColdReview',{session,reviewId:rev.reviewId,task:rev.task,status:'open'})
          await fresh()
        }),'textlink')
        foot.append(resetBtn)
      }
    }
    foot.append(button('收起',()=>{fold.open=false;openedColdReviews.delete(key)},'textlink'))
    body.append(foot)
    fold.append(body)
    fold.ontoggle=()=>{if(fold.open)openedColdReviews.add(key);else openedColdReviews.delete(key)}
    card.append(fold)
    if(existing)existing.replaceWith(card)
    else anchor.after(card)
  }
}
const openedTurnChecks=new Set()
function turnCheckAnchor(check){
  const host=$('record')
  if(!host)return null
  const buttons=[...host.querySelectorAll('.messageButtons[data-task]')]
    .filter(el=>el.dataset.task===check.task).at(-1)
  if(buttons)return {parent:host,before:buttons}
  const boundary=$('event-'+check.boundarySeq)
  if(boundary&&boundary.parentNode===host)return {parent:host,before:boundary.nextSibling}
  const tools=$('tools-'+check.acceptedSeq)
  if(tools&&tools.parentNode===host)return {parent:host,before:tools.nextSibling}
  return null
}
function locateCheckItem(seq,turn){
  const row=traceModel.bySeq.get(seq)
  if(row){locateTrace(row);return}
  if(turn?.requests.length){locateTrace(turn.requests[0]);return}
  goMessage(seq)
}
const attrLabels={justified:'正当补充',plan_omission:'计划写漏',unintended:'不应改动'}
function announcedNotDoneText(action){
  const clean=(action||'').trim()
  return clean?'模型说接下来要做「'+clean+'」，但这一步没有动手。':'模型说接下来要继续处理，但这一步没有动手。'
}
function buildTurnCheckCard(check,turn){
  const card=node('section',null,'turnCheck')
  card.dataset.task=check.task
  card.dataset.status=check.statusKind
  if(check.announcedNotDone)card.dataset.announcedNotDone='true'
  card.setAttribute('aria-label','第 '+check.turnNumber+' 轮回合核对')
  const key=(session||'')+'|'+check.task
  const fold=node('details',null,'turnCheckFold')
  fold.open=openedTurnChecks.has(key)

  const summary=node('summary',null,'turnCheckBar')
  const head=node('span',null,'turnCheckMain')
  head.append(node('span','回合核对','turnCheckTitle'))
  const pills=node('span',null,'turnCheckPills')
  pills.append(node('span',check.changeLabel,'tcPill tcNeutral'))
  if(check.statusLabel){
    const tone=check.statusTone==='danger'?'tcDanger':check.statusTone==='warning'?'tcWarning':'tcNeutral'
    pills.append(node('span',check.statusLabel,'tcPill '+tone))
  }
  if(check.outOfScopeHitCount>0)pills.append(node('span','碰不碰范围 '+check.outOfScopeHitCount,'tcPill tcDanger'))
  if(check.unregisteredWriteCount>0)pills.append(node('span','未登记改 '+check.unregisteredWriteCount,'tcPill tcWarning'))
  if(check.failedTools?.length)pills.append(node('span','失败 '+check.failedTools.length,'tcPill tcAnomaly'))
  if(check.deniedActions?.length)pills.append(node('span','已拒 '+check.deniedActions.length,'tcPill tcAnomaly'))
  if(check.incompleteTodoCount>0)pills.append(node('span','待办未完 '+check.incompleteTodoCount,'tcPill tcAnomaly'))
  if(check.outOfPlanCount>0)pills.append(node('span','计划外 '+check.outOfPlanCount,'tcPill tcAnomaly'))
  if(check.missingVerifyCommands?.length)pills.append(node('span','计划验证未完成 '+check.missingVerifyCommands.length,'tcPill tcWarning'))
  if(check.failedVerifyCommands?.length)pills.append(node('span','计划验证失败 '+check.failedVerifyCommands.length,'tcPill tcDanger'))
  if(check.variantVerifyCommands?.length)pills.append(node('span','命令变体 '+check.variantVerifyCommands.length,'tcPill tcWarning'))
  if(check.announcedNotDone)pills.append(node('span','宣告未动手','tcPill tcWarning'))
  head.append(pills)

  const controls=node('span',null,'turnCheckControls')
  if(check.planVerifyCommands?.length&&!state?.readOnly&&!state?.busy){
    const hvBtn=button(state?.hostVerifying?'复验中…':'宿主独立复验',()=>present('hostVerify',undefined,check.task),'tcLink tcVerifyBtn')
    hvBtn.disabled=!!state?.hostVerifying
    hvBtn.addEventListener('click',e=>e.stopPropagation())
    controls.append(hvBtn)
  }
  const traceBtn=button('查看轨迹',()=>{
    const target=turn?.requests[0]||turn?.tools[0]||traceModel.bySeq.get(check.acceptedSeq)
    if(target)locateTrace(target);else showView('trace')
  },'tcLink')
  traceBtn.addEventListener('click',e=>e.stopPropagation())
  const toggleLabel=node('span',fold.open?'收起 ▴':'展开 ▾','tcToggle')
  controls.append(traceBtn,toggleLabel)
  summary.append(head,controls)
  fold.append(summary)

  const body=node('div',null,'turnCheckBody')
  if(check.files?.length||check.commands?.length){
    const sec=node('div',null,'tcSection')
    sec.append(node('h4','改动文件'))
    if(check.files?.length){
      const list=node('div',null,'tcList')
      for(const file of check.files){
        const item=node('details',null,'tcRow')
        const rowHead=node('summary',null,'tcRowHead')
        const left=node('span',null,'tcRowLeft')
        left.append(node('span',file.path,'tcMono tcPath'))
        if(file.created)left.append(node('span','新建','tcTag'))
        if(file.outOfScopeHit)left.append(node('span','碰不碰范围','tcTag tcOutOfScope'))
        if(file.unregistered)left.append(node('span','未登记改动','tcTag tcOutOfPlan'))
        if(file.outsideProject)left.append(node('span','项目外','tcTag tcOutOfPlan'))
        if(file.outOfPlan)left.append(node('span','计划外','tcTag tcOutOfPlan'))
        if(file.attribution)left.append(node('span',attrLabels[file.attribution]||file.attribution,'tcTag'))
        const right=node('span',null,'tcRowRight')
        if(!file.unregistered)right.append(node('span','+'+file.added+' −'+file.removed,'tcNums'))
        else right.append(node('span','工作区变动','tcNums tcMuted'))
        if(state?.bound&&state?.folder){
          const openFiles=button('文件树',()=>openPanel('files'),'tcLink')
          openFiles.addEventListener('click',e=>e.stopPropagation())
          right.append(openFiles)
        }
        rowHead.append(left,right)
        const box=node('div',null,'callOutput tcDetail')
        item.append(rowHead,box)
        if((file.outOfPlan||file.unregistered||file.outOfScopeHit)&&!state?.readOnly){
          const attrRow=node('div',null,'row tcAttrRow')
          attrRow.append(node('small','偏离归因：','tcMuted'))
          for(const [kind,lbl] of Object.entries(attrLabels)){
            const b=button(lbl,()=>once(attrRow,async()=>{
              await call('attributeDeviation',{session,task:check.task,path:file.path,kind})
              await fresh()
            }),'tcLink'+(file.attribution===kind?' tcAttrActive':''))
            attrRow.append(b)
          }
          item.append(attrRow)
        }
        item.ontoggle=()=>{
          if(item.open&&!box.childElementCount&&!file.unregistered){
            guard(()=>loadOutput({call:file.lastCall,name:'edit_file',text:file.path,result:true},box))()
          }
        }
        list.append(item)
      }
      sec.append(list)
    }else{
      sec.append(node('p','本轮未通过文件工具修改文件。','tcNote'))
    }
    if(check.hasCommandWarning){
      sec.append(node('p',check.workspaceGitAvailable===false
        ?'含命令执行，工作区其余变动以实际为准（非 Git 目录，无法自动对账未登记改动）。'
        :'含命令执行，工作区其余变动以实际为准。','tcNote'))
    }
    body.append(sec)
  }

  if(check.criteriaChecks?.length){
    const sec=node('div',null,'tcSection')
    sec.append(node('h4','判据核对'+(check.planSeq?`（计划 #${check.planSeq}）`:'')))
    const list=node('div',null,'tcList')
    const modeNames={command:'实测',cold_review:'冷复核',manual:'人工'}
    for(const cr of check.criteriaChecks){
      const row=node('div',null,'tcCritRow')
      const left=node('span',null,'tcRowLeft')
      left.append(node('span',modeNames[cr.mode]||'人工','tcTag'),node('span',cr.text||''))
      if(cr.verifyCommand)left.append(node('span',cr.verifyCommand,'tcMono tcMuted'))
      const evCls=cr.evidenceKind==='command_failed'||cr.evidenceKind==='cold_failed'?'tcTag tcOutOfScope':
        cr.evidenceKind==='command_missing'||cr.evidenceKind==='command_variant'||cr.evidenceKind==='command_unbound'?'tcTag tcOutOfPlan':'tcTag'
      row.append(left,node('span',cr.evidenceLabel,evCls))
      list.append(row)
    }
    sec.append(list)
    body.append(sec)
  }

  if(check.commands?.length||check.statusKind==='unverified_after_write'||check.missingVerifyCommands?.length||check.failedVerifyCommands?.length||check.variantVerifyCommands?.length){
    const sec=node('div',null,'tcSection')
    sec.append(node('h4','命令执行记录'))
    if(check.statusKind==='unverified_after_write'&&check.lastWritePath){
      const stepText=check.lastWriteStep?'第 '+check.lastWriteStep+' 步':'本轮'
      sec.append(node('p',stepText+'修改 '+check.lastWritePath+' 后未再运行命令','tcAlert'))
    }
    if(check.commands?.length){
      const list=node('div',null,'tcList')
      for(const cmd of check.commands){
        const item=node('details',null,'tcRow')
        if(cmd.failed)item.dataset.failed='true'
        const rowHead=node('summary',null,'tcRowHead')
        const left=node('span',null,'tcRowLeft')
        left.append(node('span',cmd.command,'tcMono tcCmdText'))
        if(cmd.hostVerified)left.append(node('span','宿主复验','tcTag'))
        const right=node('span',null,'tcRowRight')
        if(cmd.afterLastWrite)right.append(node('span','改后','tcTag'))
        const exitLabel=cmd.timedOut?'超时':cmd.interrupted?'中断':cmd.exitCode===0?'退出 0':'退出 '+(cmd.exitCode??'非 0')
        right.append(node('span',exitLabel,'tcNums'+(cmd.failed?' tcFailText':'')))
        if(cmd.duration)right.append(node('span',cmd.duration,'tcNums tcMuted'))
        rowHead.append(left,right)
        const box=node('div',null,'callOutput tcDetail')
        const locate=button('在轨迹中查看',()=>locateCheckItem(cmd.seq,turn),'tcLink')
        item.append(rowHead,box,locate)
        item.ontoggle=()=>{
          if(item.open&&!box.childElementCount){
            guard(()=>loadOutput({call:cmd.stepKey,name:'run_command',text:cmd.command,result:true},box))()
          }
        }
        list.append(item)
      }
      sec.append(list)
    }
    if(check.missingVerifyCommands?.length){
      const miss=node('div',null,'tcMissingPlan')
      miss.append(node('p','计划内尚未成功运行：','tcNote'))
      const ul=node('ul',null,'tcMissingList')
      for(const cmd of check.missingVerifyCommands)ul.append(node('li',cmd,'tcMono'))
      miss.append(ul)
      sec.append(miss)
    }
    if(check.failedVerifyCommands?.length){
      const failPlan=node('div',null,'tcMissingPlan')
      failPlan.append(node('p','计划验证命令复验失败：','tcNote'))
      const ul=node('ul',null,'tcMissingList')
      for(const cmd of check.failedVerifyCommands)ul.append(node('li',cmd,'tcMono tcFailText'))
      failPlan.append(ul)
      sec.append(failPlan)
    }
    if(check.variantVerifyCommands?.length){
      const varPlan=node('div',null,'tcMissingPlan')
      varPlan.append(node('p','计划验证命令以变体或包装方式运行（不计入计划实测）：','tcNote'))
      const ul=node('ul',null,'tcMissingList')
      for(const v of check.variantVerifyCommands)ul.append(node('li',`${v.planned} → 实际：${v.executed}（${v.reason}）`,'tcMono'))
      varPlan.append(ul)
      sec.append(varPlan)
    }
    body.append(sec)
  }

  const hasAnomalies=(check.failedTools?.length||0)+(check.deniedActions?.length||0)+(check.incompleteTodoCount||0)>0
  if(hasAnomalies){
    const sec=node('div',null,'tcSection')
    sec.append(node('h4','异常与未完记录'))
    const list=node('div',null,'tcAnomalies')
    for(const fail of check.failedTools||[]){
      const row=node('div',null,'tcAnomalyRow')
      const text=node('span',null,'tcAnomalyText')
      text.append(node('span',fail.text,'tcMono'),node('small',fail.detail,'tcMuted'))
      row.append(text,button('定位',()=>locateCheckItem(fail.seq,turn),'tcLink'))
      list.append(row)
    }
    for(const denied of check.deniedActions||[]){
      const row=node('div',null,'tcAnomalyRow')
      row.append(node('span',denied.text,'tcAnomalyText'),button('定位',()=>locateCheckItem(denied.seq,turn),'tcLink'))
      list.append(row)
    }
    if(check.incompleteTodoCount>0){
      const extra=check.incompleteTodos?.length?'：'+check.incompleteTodos.join('；'):''
      list.append(node('p','尚有 '+check.incompleteTodoCount+' 条待办未完成'+extra,'tcNote'))
    }
    sec.append(list)
    body.append(sec)
  }

  if(!body.childElementCount){
    const sec=node('div',null,'tcSection')
    const emptyNote=check.skillFactNote||(check.announcedNotDone&&!check.readCount
      ?'本轮未调用工具，未修改文件，未运行命令。'
      :'本轮仅执行了只读查找或阅读（共 '+check.readCount+' 次），未修改文件，未运行命令。')
    sec.append(node('p',emptyNote,'tcNote'))
    body.append(sec)
  }else if(check.skillFactNote){
    const sec=node('div',null,'tcSection')
    sec.append(node('p',check.skillFactNote,'tcNote tcSkillFactNote'))
    body.append(sec)
  }

  fold.append(body)
  fold.ontoggle=()=>{
    if(fold.open)openedTurnChecks.add(key);else openedTurnChecks.delete(key)
    toggleLabel.textContent=fold.open?'收起 ▴':'展开 ▾'
  }
  card.append(fold)
  if(check.announcedNotDone)card.append(node('p',announcedNotDoneText(check.announcedAction),'tcAnnouncedLine'))
  return card
}
function renderTurnChecks(byId){
  const host=$('record')
  if(!host)return
  const checks=state?.turnChecks||[]
  const wanted=new Set(checks.map(c=>c.task))
  for(const old of host.querySelectorAll(':scope > .turnCheck')){
    if(!wanted.has(old.dataset.task))old.remove()
  }
  for(const check of checks){
    // R-49 (#418). A 六辔 Agent turn with a delivery card shows the same checklist inside the card, not beside it.
    const delivery=host.querySelector(':scope > .liupeiCard[data-task="'+CSS.escape(check.task)+'"] .gateCard')
    if(delivery){
      const sig=JSON.stringify(check)+'|'+(state?.readOnly?1:0)
      const inner=delivery.querySelector(':scope > .turnCheck')
      if(inner?.dataset.sig===sig)continue
      host.querySelector(':scope > .turnCheck[data-task="'+CSS.escape(check.task)+'"]')?.remove()
      const card=buildTurnCheckCard(check,byId.get(check.task))
      card.dataset.sig=sig
      if(inner)inner.replaceWith(card);else delivery.append(card)
      continue
    }
    const anchor=turnCheckAnchor(check)
    if(!anchor)continue
    const existing=host.querySelector(':scope > .turnCheck[data-task="'+CSS.escape(check.task)+'"]')
    const sig=JSON.stringify(check)+'|'+(state?.bound&&state?.folder?1:0)+'|'+(state?.busy?1:0)+'|'+(state?.hostVerifying?1:0)+'|'+(state?.readOnly?1:0)
    if(existing&&existing.dataset.sig===sig){
      if(existing.nextSibling!==anchor.before)anchor.parent.insertBefore(existing,anchor.before)
      continue
    }
    const card=buildTurnCheckCard(check,byId.get(check.task))
    card.dataset.sig=sig
    // The anchor may be the old card itself (turns without an answer anchor on the next sibling):
    // remove it first, then insert, so insertBefore never gets a detached reference node.
    const before=anchor.before===existing?existing.nextSibling:anchor.before
    if(existing)existing.remove()
    anchor.parent.insertBefore(card,before)
  }
}
function renderTurns(){
  const {turns,ratings}=traceModel
  const byId=new Map()
  for(const turn of turns){
    byId.set(turn.id,turn)
    const group=$('tools-'+turn.seq)
    if(!group)continue
    const total=turn.tools.length
    const status=turn.phase?phases[turn.phase]:state.orphan?'已中断':phases[state.phase]||'运行中'
    const duration=interval(turn.start,turn.end)
    const labels=[duration!=null?'用时 '+elapsed(duration):status]
    if(total)labels.push(total+' 次工具调用')
    const current=turn.tools.at(-1)
    if(!turn.phase&&!state.orphan&&current&&isProjectTool(current.name))labels.push(current.text.split('\n')[0].slice(0,80))
    const fingerprint=labels.join(' · ')+turn.tools.map(t=>t.phase).join()
    if(group.dataset.version===fingerprint)continue
    group.hidden=false
    group.dataset.version=fingerprint
    const summary=node('summary',labels.join(' · '))
    group.replaceChildren(summary)
    for(const row of turn.tools){
      if(isProjectTool(row.name)){group.append(projectCall(row));continue}
      const b=button(row.text+' · '+row.phase,()=>locateTrace(row),'toolLink')
      b.replaceChildren(symbol('file'),node('span',row.text),node('small',row.phase),symbol('right'))
      group.append(b)
    }
    if(turn.requests.length)group.append(button('在轨迹中查看',()=>locateTrace(turn.requests[0]),'textlink'))
  }
  renderRetries(byId)
  renderTurnChecks(byId)
  for(const btn of document.querySelectorAll('.ppOpen[data-plan-seq]')){
    const isAmend=btn.dataset.planKind==='projectPlanAmend'
    btn.hidden=isAmend
      ?(state?.pending!=='projectPlanAmend'||String(state?.pendingProjectPlanAmend?.planSeq)!==btn.dataset.planSeq)
      :(state?.pending!=='projectPlan'||String(state?.pendingProjectPlan?.planSeq)!==btn.dataset.planSeq)
  }
  for(const btn of document.querySelectorAll('.ppColdBtn[data-plan-seq]')){
    const running=(state?.coldReviews||[]).some(r=>r.task===btn.dataset.task&&r.status==='running')
    btn.hidden=state?.pending!=='projectPlan'||String(state?.pendingProjectPlan?.planSeq)!==btn.dataset.planSeq||running
  }
  const criteriaBySeq=new Map((state?.skillCriteria||[]).map(c=>[String(c.answerSeq),c]))
  for(const row of document.querySelectorAll('.messageButtons[data-task]')){
    const turn=byId.get(row.dataset.task)
    if(!turn)continue
    const branch=row.querySelector('.branch')
    branch.hidden=!turn.boundary||state.readOnly
    const usage=row.querySelector('.usageLink')
    usage.hidden=!turn.totals.requests
    usage.querySelector('span').textContent=usageLabel(turn.totals)
    usage.setAttribute('aria-label','本轮用量 '+usageLabel(turn.totals))
    const criteriaBtn=row.querySelector('.criteriaBtn')
    const criteriaHint=row.querySelector('.criteriaHint')
    if(criteriaBtn&&criteriaHint){
      const link=turn.boundary&&!state.readOnly?criteriaBySeq.get(row.dataset.seq):null
      criteriaBtn.hidden=!link
      const hintParts=[]
      if(link?.hasOpenQuestions)hintParts.push('尚有待你决定的项')
      if(link?.hasVagueExpected)hintParts.push(`含 ${link.vagueCount} 条空泛期望`)
      criteriaHint.hidden=!hintParts.length
      criteriaHint.textContent=hintParts.join(' · ')
      if(link){
        criteriaBtn.title=hintParts.length?`将提取的验收判据填入草稿（${hintParts.join('，')}）`:'将提取的验收判据填入草稿，不自动发送'
      }
    }
    const cold=row.querySelector('.coldReviewBtn')
    if(cold)cold.hidden=!canColdReview(turn)
    for(const b of row.querySelectorAll('[data-rating]')){
      b.setAttribute('aria-pressed',String(ratings.get(Number(row.dataset.seq))===b.dataset.rating))
      b.disabled=state.readOnly
    }
  }
  renderColdReviews()
  const jump=$('jump')
  jump.hidden=turns.length<2
  if(jump.childElementCount!==turns.length){
    jump.replaceChildren(...turns.map(t=>{
      const b=button('跳转到第 '+t.number+' 轮',()=>goMessage(t.seq))
      b.title=b.textContent+' · '+t.user.text.slice(0,60)
      b.setAttribute('aria-label',b.textContent)
      b.textContent=''
      b.dataset.seq=t.seq
      return b
    }))
  }
  // Background refreshes should let readers browse the rail independently.
  updatePosition(false)
}
// S-17. Accepted messages appear in turn order. Read live positions because
// expanding evidence or reflowing a long answer changes subsequent offsets.
function readingTurn(buttons){
  if(pinned)return buttons[buttons.length-1]
  const threshold=reading.getBoundingClientRect().top+reading.clientHeight*.3
  let low=0,high=buttons.length
  while(low+1<high){
    const mid=Math.floor((low+high)/2)
    const message=$('event-'+buttons[mid].dataset.seq)
    if(message?.getBoundingClientRect().top>threshold)high=mid
    else low=mid
  }
  return buttons[low]
}
let currentJump
function updatePosition(reveal=true){
  const jump=$('jump')
  if(jump.hidden||!jump.childElementCount)return
  const current=readingTurn(jump.children)
  if(current===currentJump&&!reveal)return
  if(current!==currentJump){
    currentJump?.removeAttribute('aria-current')
    current.setAttribute('aria-current','step')
    currentJump=current
  }
  // Scroll only the positioned nav, never its ancestors or the transcript.
  if(jump.contains(document.activeElement))return
  const top=current.offsetTop
  const bottom=top+current.offsetHeight
  if(top<jump.scrollTop)jump.scrollTop=top
  else if(bottom>jump.scrollTop+jump.clientHeight)jump.scrollTop=bottom-jump.clientHeight
}
const CTX_CIRCUMFERENCE=2*Math.PI*7.5
function contextMetrics(){
  const {turns,totals,latest,contextRequest}=traceModel
  const has=!!(state?.hasTurns||turns.length)
  // S-11. Use the same admission snapshot as the task driver, even while the request is in flight.
  const option=contextRequest?.options,reading=option?.context
  const used=reading?.input??option?.estimatedInput
  // D-111. Dynamic providers reserve a floor and a safety margin. The configured output ceiling
  // is not a fixed deduction. Older snapshots predate per-attempt budget fields.
  const cap=option?.effectiveMaxInput??(option?.effectiveMaxTokens!=null?option.maxInput:
    option?Math.max(0,Math.min(option.maxInput,option.capacity-option.reserve)):0)
  const outputLimit=option?.external?option.effectiveMaxTokens:null
  const unit=contextRequest?(contextRequest.local?'字节':'token'):(state?.external?'token':'字节')
  const pct=cap&&used!=null?Math.min(100,Math.round(100*used/cap)):null
  const approximate=!contextRequest?.local&&!reading?.anchored
  const percent=pct!=null?(approximate?'约 ':'')+pct+'%':null
  const level=pct==null?'idle':pct>=90?'danger':pct>=70?'warn':'ok'
  const speed=latest&&!latest.local&&latest.usage?.output&&latest.timing?.firstTextMs!=null&&latest.ms>latest.timing.firstTextMs
    ?Math.round(latest.usage.output*1000/(latest.ms-latest.timing.firstTextMs)):null
  const cacheRate=totals.cached&&totals.input?Math.round(totals.cached/totals.input*100):null
  return {has,turns,totals,latest,used,cap,unit,pct,percent,level,speed,cacheRate,reading,approximate,
    outputLimit,clamped:option?.maxTokensClamped===true}
}
function renderContextRing(){
  const ring=$('contextRing')
  if(!ring)return
  const m=contextMetrics()
  ring.hidden=!m.has
  if(!m.has){closeContextPanel();return}
  ring.dataset.level=m.level
  const arc=ring.querySelector('.ctxArc')
  if(arc){
    arc.style.strokeDasharray=CTX_CIRCUMFERENCE.toFixed(2)
    const shown=m.pct==null?0:m.pct===0?0:Math.max(4,m.pct)
    arc.style.strokeDashoffset=(CTX_CIRCUMFERENCE*(1-shown/100)).toFixed(2)
  }
  const pctEl=$('contextPct')
  pctEl.textContent=m.percent||''
  pctEl.hidden=m.pct==null
  ring.title=m.percent?'上下文已用 '+m.percent+'（'+m.used.toLocaleString()+' / '+m.cap.toLocaleString()+' '+m.unit+'），点击查看或整理':'查看上下文与整理'
  ring.setAttribute('aria-label',m.percent?'上下文已用 '+m.percent+'，查看或整理':'查看上下文与整理')
  if($('contextPanel')?.matches(':popover-open'))renderContextPanel()
}
