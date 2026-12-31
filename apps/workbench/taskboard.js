// Collaboration CR-24..CR-29 · #234. TaskBoard four-column backend-driven task board UI.
// Client never advances column state optimistically: every mutation goes through the single writer
// with expectedBoardRevision / expectedCardRevision and re-renders solely from server response.

const tbColumns=[
  {id:'todo',label:'待办'},
  {id:'doing',label:'进行中'},
  {id:'review',label:'待验收'},
  {id:'done',label:'完成'}
]
const tbAccessLabels={plan:'计划模式',ask:'默认权限',acceptEdits:'允许编辑',full:'完全访问'}

let tbSnapshot=null
let tbStatusMsg=''
let tbStatusError=false
let tbPollTimer=null
let tbDragCardId=null
let tbDragCardRev=null

function tbSetStatus(text,isError=false){
  tbStatusMsg=text||''
  tbStatusError=!!isError
  const el=$('tbStatus')
  if(!el)return
  el.textContent=tbStatusMsg
  el.classList.toggle('error',tbStatusError)
}

function syncTaskBoardHeader(){
  const btn=$('openTaskBoard')
  const badge=$('tbHeaderBadge')
  if(!btn)return
  btn.hidden=!!state?.tutorial
  if(!badge)return
  const attention=(tbSnapshot?.cards||[]).filter(c=>c.column==='doing'&&(c.needsYou||c.anomaly)).length
  badge.textContent=String(attention)
  badge.hidden=attention<=0||!!state?.tutorial
}

async function tbRefresh(quiet=false){
  try{
    const next=await call('taskBoard',{action:'snapshot'})
    if(aborted||next.boardRevision<tbSnapshot?.boardRevision)return
    if(quiet&&next.boardRevision===tbSnapshot?.boardRevision&&next.broken===tbSnapshot.broken&&
       next.cards.every((card,i)=>card.anomaly===tbSnapshot.cards[i]?.anomaly))return
    tbSnapshot=next
    syncTaskBoardHeader()
    renderTaskBoard()
  }catch(e){
    if(!quiet)tbSetStatus(tbErrorMessage(e),true)
  }
}

function tbErrorMessage(e){
  const code=e?.message||e
  if(code==='STALE')return '卡片已在其他窗口更新，请核对后重试。'
  if(code==='ROLE_DENIED')return 'Agent 无权自行迁移任务卡片（todo / done 由人工独占）。'
  if(code==='ALREADY_DISPATCHED')return '该卡片已在派发或已关联活跃会话，未重复启动。'
  if(code==='PREAUTH_REQUIRED')return '请先在「设置授权」中选择模型和权限。'
  if(code==='SILENT_FULL_ACCESS_DENIED')return '禁止静默赋予完全访问权限，请在「设置授权」中显式确认。'
  if(code==='QUOTA_FULL')return '已达当前并发上限，卡片留在待办等待空位。'
  if(code==='READ_ONLY')return '看板数据文件异常，已切为只读保护。'
  return msg(e)
}

async function tbMutate(payload,successText='',retried=false){
  try{
    const next=await call('taskBoard',payload)
    tbSnapshot=next
    syncTaskBoardHeader()
    const failed=payload.action==='startCard'&&next.cards.find(c=>c.id===payload.cardId&&c.errorReceipt)
    tbSetStatus(failed?(failed.lastErrorMessage||'启动失败，卡片已退回待办。'):successText,!!failed)
    renderTaskBoard()
    if(typeof list==='function')list().catch(()=>{})
  }catch(e){
    if(e?.message==='STALE'&&!retried){
      await tbRefresh(true)
      // Agents keep moving other cards. That alone must not refuse a decision about a card which has not
      // changed since the user saw it, nor a new card.
      const unchanged=payload.action==='createCard'||
        tbSnapshot.cards.some(c=>c.id===payload.cardId&&c.revision===payload.expectedCardRevision)
      if(unchanged&&tbSnapshot.boardRevision!==payload.expectedBoardRevision)
        return tbMutate({...payload,expectedBoardRevision:tbSnapshot.boardRevision},successText,true)
    }
    tbSetStatus(tbErrorMessage(e),true)
    await tbRefresh(true)
  }
}

function tbOpenSession(sessionId,openReview=false){
  if(!sessionId)return
  const dlg=$('taskBoardDialog')
  if(dlg?.open)dlg.close()
  if(typeof choose==='function'){
    choose(sessionId).then(()=>{
      if(openReview&&state?.unresolved?.length){
        const first=$('ask')||$('wait')
        first?.scrollIntoView({block:'center'})
      }
    }).catch(()=>{})
  }
}

function renderTaskBoard(){
  const dlg=$('taskBoardDialog')
  if(!dlg)return
  const snap=tbSnapshot
  const meta=$('tbMetaPill')
  const banner=$('tbBanner')
  const cols=$('tbColumns')
  if(!snap){
    if(meta)meta.textContent='加载中…'
    return
  }
  const auth=snap.auth||{}
  const modeText=tbAccessLabels[auth.accessMode]||'默认权限'
  const modelText=auth.configuredByOwner&&auth.modelId?(snap.availableModels.find(m=>m.id===auth.modelId)?.label||auth.modelId):'未预授权'
  if(meta){
    meta.textContent=`${modelText} · ${modeText} · 并发 ${snap.doingCount}/${snap.effectiveParallel}`
  }
  if(banner){
    const notices=[]
    if(snap.broken)notices.push('任务看板数据文件损坏，已切为只读展示，不会覆盖原文件。')
    if(!auth.configuredByOwner)notices.push('请先在「设置授权」中选择模型和权限。')
    if(snap.serialDegradeReason)notices.push(snap.serialDegradeReason)
    banner.textContent=notices.join(' ')
    banner.hidden=notices.length===0
  }
  if(!cols)return
  cols.innerHTML=''
  for(const col of tbColumns){
    const cards=(snap.cards||[]).filter(c=>c.column===col.id)
    const section=node('section',null,'tbCol')
    section.dataset.column=col.id
    section.setAttribute('aria-label',col.label)

    const head=node('div',null,'tbColHead')
    head.append(node('span',col.label,'tbColTitle'),node('span',String(cards.length),'tbColCount'))
    section.append(head)

    const box=node('div',null,'tbCards')
    section.addEventListener('dragover',e=>{
      if(!tbDragCardId)return
      e.preventDefault()
      section.classList.add('dragOver')
    })
    section.addEventListener('dragleave',()=>section.classList.remove('dragOver'))
    section.addEventListener('drop',async e=>{
      e.preventDefault()
      section.classList.remove('dragOver')
      const cid=tbDragCardId,crev=tbDragCardRev
      tbDragCardId=null;tbDragCardRev=null
      if(!cid)return
      const target=col.id
      if(target==='doing'){
        const src=(tbSnapshot?.cards||[]).find(c=>c.id===cid)
        if(src?.column==='todo'){
          await tbMutate({action:'startCard',expectedBoardRevision:tbSnapshot.boardRevision,cardId:cid,expectedCardRevision:crev},'已发起派发。')
          return
        }
      }
      await tbMutate({action:'moveCard',expectedBoardRevision:tbSnapshot.boardRevision,cardId:cid,expectedCardRevision:crev,targetColumn:target})
    })

    if(cards.length===0){
      box.append(node('p','暂无卡片','tbEmpty'))
    } else {
      for(const c of cards){
        box.append(renderTaskBoardCard(c,snap))
      }
    }
    section.append(box)
    cols.append(section)
  }
}

function renderTaskBoardCard(c,snap){
  const el=node('article',null,'tbCard')
  el.dataset.cardId=c.id
  el.draggable=!snap.broken&&!c.dispatching
  if(c.needsYou)el.classList.add('needsYou')
  if(c.anomaly)el.classList.add('anomaly')
  el.addEventListener('dragstart',e=>{
    tbDragCardId=c.id
    tbDragCardRev=c.revision
    e.dataTransfer?.setData('text/plain',c.id)
  })
  el.addEventListener('dragend',()=>{
    tbDragCardId=null;tbDragCardRev=null
    for(const n of document.querySelectorAll('.tbCol.dragOver'))n.classList.remove('dragOver')
  })

  el.append(node('h3',c.title,'tbCardTitle'))
  if(c.body)el.append(node('p',c.body,'tbCardBody'))

  const chips=node('div',null,'tbChips')
  if(c.dispatching)chips.append(node('span','派发中','tbChip'))
  if(c.needsYou)chips.append(node('span','需要你确认','tbChip needsYou'))
  if(c.anomaly)chips.append(node('span',c.anomalyCode==='interrupted'?'执行已中断，请核对会话。':'异常：'+(c.anomalyCode||'未正常结束'),'tbChip anomaly'))
  if(c.pendingReviewSeq!=null)chips.append(node('span','即将转入待验收','tbChip'))
  if(c.errorReceipt)chips.append(node('span','上次派发失败','tbChip anomaly'))
  if(c.worktreeBranch)chips.append(node('span',c.worktreeBranch,'tbChip branch'))
  if(chips.childElementCount>0)el.append(chips)

  if(c.lastErrorMessage&&c.column==='todo')el.append(node('p',c.lastErrorMessage,'tbErrText'))
  if(c.lastReply&&(c.column==='review'||c.column==='done'))el.append(node('p',c.lastReply,'tbCardReply'))

  const actions=node('div',null,'tbCardActions')
  const actBtn=(label,cls,fn)=>{
    const b=node('button',label,cls||'outline')
    b.type='button'
    b.disabled=!!snap.broken
    b.onclick=guard(fn)
    actions.append(b)
  }

  if(c.column==='todo'){
    actBtn('开始执行','primary',()=>tbMutate({action:'startCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision},'已发起派发。'))
    actBtn('标记完成','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'done'}))
    actBtn('删除','outline tbDanger',()=>tbMutate({action:'deleteCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision},'已删除卡片。'))
  } else if(c.column==='doing'){
    if(c.sessionId)actBtn(c.needsYou?'去审批':'打开会话',c.needsYou?'primary':'outline',()=>tbOpenSession(c.sessionId,!!c.needsYou))
    actBtn('退回待办','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'todo'}))
    if(!c.dispatching)actBtn('标记完成','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'done'}))
  } else if(c.column==='review'){
    if(c.sessionId)actBtn('打开会话','outline',()=>tbOpenSession(c.sessionId,false))
    if(c.sessionId)actBtn('打回返工','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'doing'},'已移回进行中。'))
    actBtn('验收完成','primary',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'done'},'已标记完成。'))
    actBtn('退回待办','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'todo'}))
  } else {
    if(c.sessionId)actBtn('打开会话','outline',()=>tbOpenSession(c.sessionId,false))
    actBtn('重新打开','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'review'}))
    actBtn('退回待办','outline',()=>tbMutate({action:'moveCard',expectedBoardRevision:snap.boardRevision,cardId:c.id,expectedCardRevision:c.revision,targetColumn:'todo'}))
  }
  el.append(actions)
  return el
}

async function openTaskBoardDialog(){
  const dlg=$('taskBoardDialog')
  if(!dlg)return
  tbSetStatus('')
  if(!dlg.open)dlg.showModal()
  await tbRefresh()
  clearInterval(tbPollTimer)
  tbPollTimer=setInterval(()=>{
    if(!dlg.open||aborted){clearInterval(tbPollTimer);return}
    tbRefresh(true)
  },2000)
}

function bindTaskBoard(){
  const openBtn=$('openTaskBoard')
  const dlg=$('taskBoardDialog')
  const closeBtn=$('closeTaskBoard')
  const refreshBtn=$('tbRefreshBtn')
  const authBtn=$('tbAuthBtn')
  const addSubmit=$('tbAddSubmit')
  const titleInput=$('tbNewTitle')
  if(openBtn)openBtn.onclick=guard(openTaskBoardDialog)
  if(closeBtn)closeBtn.onclick=()=>{dlg?.close()}
  if(dlg){
    backdropClose(dlg,()=>dlg.close())
    dlg.addEventListener('close',()=>{clearInterval(tbPollTimer)})
  }
  if(refreshBtn)refreshBtn.onclick=guard(()=>tbRefresh())
  if(authBtn)authBtn.onclick=guard(async()=>{
    if(!tbSnapshot)await tbRefresh()
    const ans=await Longe.present('taskBoardAuth',session||'',undefined,undefined,authBtn.getBoundingClientRect().toJSON())
    if(ans)await tbRefresh()
  })
  const submitNewCard=guard(async()=>{
    if(!tbSnapshot)await tbRefresh()
    const title=$('tbNewTitle')?.value?.trim()||''
    const body=$('tbNewBody')?.value?.trim()||''
    if(!title){tbSetStatus('请填写卡片标题。',true);return}
    await tbMutate({action:'createCard',expectedBoardRevision:tbSnapshot.boardRevision,title,body},'已创建卡片。')
    if(!tbStatusError){
      $('tbNewTitle').value=''
      $('tbNewBody').value=''
      const fold=$('tbAddFold')
      if(fold)fold.open=false
    }
  })
  if(addSubmit)addSubmit.onclick=submitNewCard
  if(titleInput)titleInput.onkeydown=e=>{if(e.key==='Enter'){e.preventDefault();submitNewCard()}}
}
