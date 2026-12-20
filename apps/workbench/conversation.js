// S-2, S-9, S-11, S-17. Append messages once. Polls and streaming do not
// replace the transcript, steal a text selection, or reset expanded evidence.
function goMessage(seq){
  const target=$('event-'+seq)
  if(!target)return
  if(view!=='chat')showView('chat',false)
  pinned=false
  const fold=target.closest('.retries')
  if(fold){fold.hidden=false;fold.open=true}
  target.focus({preventScroll:true})
  target.scrollIntoView({block:'start'})
  $('latest').hidden=reading.scrollHeight-reading.scrollTop-reading.clientHeight<36
}
// R-9, S-14. Failed attempts that follow each other in a turn share one closed line. A reply that was cut off
// keeps its own block until another attempt replaces it. The trace still lists every attempt.
// R-21. A change of source sends the conversation elsewhere, so that note always stays in view.
function foldRetry(block,e){
  const host=$('record'),last=host.lastElementChild
  const failed=e.kind==='attemptFailed'
  if(failed?e.text:e.kind!=='retry'||e.code==='SOURCE_SWITCH')return false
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
    const live=state.busy&&!state.orphan&&!state.stream&&!turn?.phase&&!next&&request?.step===step&&request.phase!=='收到回复'
    const nth=retries.filter(x=>x.dataset.step===step).length
    const label=live?cause+(nth?'，正在重试（第 '+nth+' 次）':''):
      count?'已重试 '+count+' 次':cause
    const summary=fold.firstChild
    if(summary.textContent!==label)summary.textContent=label
    // One refused request needs one explanation, not the same sentence twice.
    if(!count&&next?.dataset.kind==='failed'&&!fold.open)fold.hidden=true
  }
}
function renderEvent(entry,replay=false){
  const e=entry.item,doc=e.document
  if(e.kind==='toolResult'&&e.finding)return renderFinding(entry,replay)
  if(!noteLabels[e.kind]||e.kind==='published'||e.kind==='review')return
  const type=e.kind==='accepted'?'user':e.kind==='plan'?'plan':['failed','attemptFailed','interrupt'].includes(e.kind)?'issue':
    e.kind==='receipt'?'done':e.kind==='answer'?'answer':'note'
  const block=node('article',null,type)
  block.dataset.kind=e.kind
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
  } else if(e.kind==='failed')block.append(node('pre',msg(e.code)))
  else if(e.kind==='attemptFailed'){
    if(!e.text&&e.code==='CANCELLED')return
    block.append(node('pre',e.text||msg(e.code)))
  }
  else if(type==='answer'||type==='plan')block.append(markdown(e.text))
  else if(e.text)block.append(node('pre',e.text))
  else if(!e.attachments)return
  if(e.attachments)block.append(fileList(e.attachments,true))
  if(e.kind==='accepted'&&e.skill)block.append(skillNote(e.skill))
  if(e.kind==='accepted'&&(e.method||e.executor==='liupei'))block.append(methodNote(e.method,e.executor,e.methodOptions))
  if(type==='answer'){
    const accepted=events.find(x=>x.item.kind==='accepted'&&x.item.task===e.task)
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
  if(foldRetry(block,e))return
  const host=$('record')
  host.append(block)
  if(type==='user'){
    const actions=node('div',null,'row messageButtons userMeta')
    actions.append(node('time',localTime(entry.time)),button('复制',()=>copyValue(e.text),null,'copy'))
    const group=node('details',null,'turnActions')
    group.id='tools-'+entry.seq
    group.hidden=true
    host.append(actions,group)
  }
  if(['plan','answer','done'].includes(type)){
    const actions=node('div',null,'row messageButtons')
    actions.dataset.seq=entry.seq
    actions.dataset.task=e.task
    if(type!=='done'){
      actions.append(button('复制',()=>copyValue(e.text),null,'copy'))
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
    const cold=button('独立冷复核',()=>present('coldReview',undefined,e.task),'coldReviewBtn')
    cold.hidden=true
    actions.append(fork,usage,cold,node('time',localTime(entry.time)))
    host.append(actions)
  }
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
  return hasEdit||hasPlan
}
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
    if(!anchor)continue
    const existing=host.querySelector(':scope > .coldReviewCard[data-review-id="'+CSS.escape(rev.reviewId)+'"]')
    const sig=JSON.stringify(rev)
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
    sum.append(node('span',title,'coldReviewTitle'),node('span',tag,'coldReviewTag'),node('span',statusText,'coldReviewState'))
    if(rev.degraded)sum.append(node('span','当前文件内容','coldReviewTag'))
    if(rev.usage)sum.append(node('span',(rev.usage.input+rev.usage.output).toLocaleString()+' tok','coldReviewUsage'))
    fold.append(sum)

    const body=node('div',null,'coldReviewBody')
    if(rev.status==='running'){
      body.append(node('p','正在零历史只读核查中…','secondary'))
    }else if(rev.status==='completed'){
      body.append(markdown(rev.text||'（无输出）'))
    }else{
      body.append(node('p','冷复核未完成：'+(causes[rev.code]||rev.code||'执行中断'),'secondary'))
    }
    const foot=node('div',null,'row coldReviewActions')
    if(rev.status==='running'){
      foot.append(button('停止复核',async()=>{await call('coldReviewStop',{session,task:rev.task});await fresh()},'outline'))
    }else if(rev.status==='completed'&&rev.text&&!state?.readOnly){
      // D-85: fills draft ONLY, never auto-submits!
      foot.append(button('带回主会话修复',()=>{
        const snippet='根据独立冷复核（'+rev.modelLabel+'）意见修复以下问题：\n\n'+rev.text.trim()
        input.value=input.value.trim()?input.value.trimEnd()+'\n\n'+snippet:snippet
        resize();queueSave();input.focus({preventScroll:true})
        toast('已将冷复核意见填入草稿，确认后再发送')
      },'outline'))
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
  for(const row of document.querySelectorAll('.messageButtons[data-task]')){
    const turn=byId.get(row.dataset.task)
    if(!turn)continue
    const branch=row.querySelector('.branch')
    branch.hidden=!turn.boundary||state.readOnly
    const usage=row.querySelector('.usageLink')
    usage.hidden=!turn.totals.requests
    usage.querySelector('span').textContent=usageLabel(turn.totals)
    usage.setAttribute('aria-label','本轮用量 '+usageLabel(turn.totals))
    const cold=row.querySelector('.coldReviewBtn')
    if(cold)cold.hidden=!canColdReview(turn)
    for(const b of row.querySelectorAll('[data-rating]')){
      b.setAttribute('aria-pressed',String(ratings.get(Number(row.dataset.seq))===b.dataset.rating))
      b.disabled=state.readOnly
    }
  }
  renderColdReviews()
  const jump=$('jump')
  jump.hidden=view!=='chat'||turns.length<2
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
  updatePosition()
}
function updatePosition(){
  const jump=$('jump')
  if(jump.hidden)return
  const threshold=reading.getBoundingClientRect().top+reading.clientHeight*.3
  let current=jump.firstChild
  for(const b of jump.children){
    if($('event-'+b.dataset.seq)?.getBoundingClientRect().top>threshold)break
    current=b
  }
  if(pinned)current=jump.lastChild
  if(!current||current.hasAttribute('aria-current'))return
  jump.querySelector('[aria-current]')?.removeAttribute('aria-current')
  current.setAttribute('aria-current','step')
}
const CTX_CIRCUMFERENCE=2*Math.PI*7.5
function contextMetrics(){
  const {turns,totals,latest}=traceModel
  const has=!!(state?.hasTurns||turns.length)
  const option=latest?.options
  const used=latest?.local?option?.estimatedInput:latest?.usage?.input
  const cap=option?.capacity||state?.capacity||0
  const unit=latest?(latest.local?'字节':'token'):(state?.external?'token':'字节')
  const pct=cap&&used!=null?Math.min(100,Math.round(100*used/cap)):null
  const level=pct==null?'idle':pct>=90?'danger':pct>=70?'warn':'ok'
  const speed=latest&&!latest.local&&latest.usage?.output&&latest.timing?.firstTextMs!=null&&latest.ms>latest.timing.firstTextMs
    ?Math.round(latest.usage.output*1000/(latest.ms-latest.timing.firstTextMs)):null
  const cacheRate=totals.cached&&totals.input?Math.round(totals.cached/totals.input*100):null
  return {has,turns,totals,latest,used,cap,unit,pct,level,speed,cacheRate}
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
  pctEl.textContent=m.pct!=null?m.pct+'%':''
  pctEl.hidden=m.pct==null
  ring.title=m.pct!=null?'上下文已用 '+m.pct+'%（'+m.used.toLocaleString()+' / '+m.cap.toLocaleString()+' '+m.unit+'），点击查看或整理':'查看上下文与整理'
  ring.setAttribute('aria-label',m.pct!=null?'上下文已用 '+m.pct+'%，查看或整理':'查看上下文与整理')
  if($('contextPanel')?.matches(':popover-open'))renderContextPanel()
}
