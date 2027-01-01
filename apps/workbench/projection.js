// S-3, S-9, S-10, S-17. Conversation and trajectory are two projections of
// the same ordered journal. Never match an asynchronous result by display name.
const endedPhases=new Set(['completed','declined','failed','interrupted','stopped'])
const kindNames={system:'系统',user:'用户',context:'上下文',assistant:'助手',tool:'工具',decision:'决定',summary:'已压缩',error:'中断'}
const stageNames={answer:'只读回答',plan:'拟定计划',propose:'文档提案'}
const effectStates={review:'等待审批',approved:'已批准',prepared:'准备写入',issuing:'提交中',published:'已发布',
  rejected:'已拒绝',expired:'已过期',notExecuted:'未执行',unknown:'结果未知'}
function interval(a,b){
  const ms=new Date(b)-new Date(a)
  return Number.isFinite(ms)&&ms>=0?ms:null
}
function emptyTotals(){return {requests:0,tokens:0,bytes:0,cached:0,input:0,output:0,unknown:0,local:0,provider:0}}
function account(totals,row){
  totals.requests++
  const u=row.usage
  if(!u){totals.unknown++;return}
  if(row.local){
    totals.local++;totals.bytes+=u.input+u.output
  }else{
    totals.provider++;totals.tokens+=u.input+u.output
    totals.input+=u.input;totals.output+=u.output;totals.cached+=u.cacheRead||0
  }
}
function usageLabel(totals){
  const parts=[]
  if(totals.provider)parts.push(totals.tokens.toLocaleString()+' tok')
  if(totals.local)parts.push(totals.bytes.toLocaleString()+' 字节（本机）')
  if(totals.unknown)parts.push(totals.unknown+' 次用量未报告')
  return parts.join(' · ')||'未报告用量'
}
function stepKey(e){return e.task+'|'+e.step}
function buildTrace(events,s){
  const rows=[],turns=[],requests=[],tools=[],bySeq=new Map(),ratings=new Map()
  const turnOf=new Map(),byStep=new Map(),toolsByStep=new Map(),byOperation=new Map()
  const steersBySeq=new Map(),steersByReq=new Map()
  const totals=emptyTotals(),steps=new Set(),published=new Set()
  let approvals=0,summaries=0
  let instruction,previous,latest,contextRequest
  function clock(entry,turn){
    const stamp=entry.item.runtimeContext
    if(!stamp)return
    // S-12. Preserve the recorded offset rather than interpreting the date in the viewer's time zone.
    const at=stamp.at.replace('T',' ').replace(/\.\d+/,'')
    const text=['运行时上下文 · 宿主提供',at+' · '+(stamp.zone||'时区名未知'),stamp.platform,
      stamp.gapMinutes!=null?'距上一条消息 '+stamp.gapMinutes+' 分钟':null].filter(Boolean).join('\n')
    add(entry,'context',text,turn,{key:'clock-'+entry.seq})
  }
  function add(entry,kind,text,turn,extra={}){
    const row={key:kind+'-'+entry.seq,seq:entry.seq,kind,text,turn,start:entry.time,events:[entry],...extra}
    rows.push(row)
    bySeq.set(entry.seq,row)
    return row
  }
  function attach(row,entry){
    row.events.push(entry)
    bySeq.set(entry.seq,row)
  }
  for(const entry of events){
    const e=entry.item,k=e.kind,doc=e.document
    if(['route','summary','turnCheckpoint','erased','revoke'].includes(k))contextRequest=null
    if(k==='review'||k==='plan'||k==='actionReview'||k==='projectPlanReview'||k==='resourceWriteProposed')approvals++
    if(k==='summary')summaries++
    if(k==='receipt'&&e.task&&doc?.state==='published')published.add(e.task)
    if(k==='rating'){ratings.set(e.references[0],e.text);continue}
    if(k==='accepted'){
      const turn={id:e.task,number:turns.length+1,seq:entry.seq,start:entry.time,requests:[],tools:[],totals:emptyTotals()}
      turns.push(turn);turnOf.set(e.task,turn)
      clock(entry,turn)
      turn.user=add(entry,'user',e.text||'（仅附件）',turn,{files:e.attachments})
      if(e.sources?.length)turn.materials=add(entry,'context',e.sources.map(m=>m.name).join('、'),turn,{sources:e.sources})
      continue
    }
    const turn=turnOf.get(e.task)
    if(k==='steerAccepted'){
      const row=add(entry,'user',e.text||'（仅附件）',turn,{files:e.attachments,phase:'已排队，下一步生效',
        phaseCode:'STEER_QUEUED',request:e.request})
      steersBySeq.set(entry.seq,row)
      if(e.request)steersByReq.set(e.request,row)
      continue
    }
    if(k==='steerDelivered'||k==='steerNotDelivered'){
      const row=(e.references?.[0]&&steersBySeq.get(e.references[0]))||(e.request&&steersByReq.get(e.request))
      const round=e.step?e.step.split('/')[0]:''
      const phase=k==='steerDelivered'?(round?'已送达 · 第 '+round+' 步':'已送达'):'未送达，已退回草稿'
      const phaseCode=k==='steerDelivered'?'STEER_DELIVERED':'STEER_NOT_DELIVERED'
      if(row){
        attach(row,entry)
        row.phase=phase;row.phaseCode=phaseCode;row.end=entry.time
        if(e.step)row.deliveredStep=e.step
        if(e.code)row.code=e.code
      }else{
        add(entry,'user',e.text||phase,turn,{files:e.attachments,phase,phaseCode,code:e.code})
      }
      continue
    }
    if(k==='runtimeContext'){clock(entry,turn);continue}
    if(k==='modelIntent'){
      if(e.options?.instruction && e.options.instruction!==instruction){
        const first=!instruction
        instruction=e.options.instruction
        const row=add(entry,'system',first?'初始系统提示词':'系统提示词已更新',first?null:turn,
          {instruction,options:e.options,key:'system-'+entry.seq})
        if(first){rows.pop();rows.unshift(row)}
      }
      const index=requests.length+1
      const [step,attempt]=e.step.split('/')
      steps.add(e.task+'|'+step)
      const r=add(entry,'assistant','准备请求',turn,{step,attempt,model:e.model,options:e.options,index,
        tools:[],phase:'准备请求',phaseCode:'PREPARING',source:e.step,local:e.options?.external===false})
      requests.push(r);turn?.requests.push(r);byStep.set(stepKey(e),r)
      contextRequest=r
      continue
    }
    const request=byStep.get(stepKey(e))
    if(request && ['dispatch','settled','attemptFailed','modelInterrupted','retry'].includes(k)){
      attach(request,entry)
      if(k==='dispatch'){
        request.start=entry.time;request.phase='请求中';request.phaseCode='DISPATCHED';request.text='请求中…'
      }else if(k==='retry'){
        request.retry=e.text
        if(e.code==='OVERFLOW_COMPACT_RETRY')request.retryCode=e.code
      }else{
        request.end=entry.time;request.usage=e.usage;request.timing=e.timing
        if(e.providerRequestId)request.providerRequestId=e.providerRequestId
        if(e.providerTraceId)request.providerTraceId=e.providerTraceId
        request.phaseCode=k==='settled'?'SETTLED':e.code==='MODEL_NOT_STARTED'?'MODEL_NOT_STARTED':
          e.code==='MODEL_OUTCOME_UNKNOWN'?'MODEL_OUTCOME_UNKNOWN':e.code==='CANCELLED'?'CANCELLED':'INTERRUPTED'
        request.phase=k==='settled'?'收到回复':e.code==='MODEL_NOT_STARTED'?'尚未发送':
          e.code==='MODEL_OUTCOME_UNKNOWN'?'结果未知':e.code==='CANCELLED'?'已停止':'中断'
        request.code=e.code
        request.detail=e.detail||null
        request.resetAt=e.resetAt||null
        request.local=e.code==='LOCAL_BYTES'||request.local
        request.text=e.text||e.detail||request.phase
        if(request.usage)latest=request
      }
      continue
    }
    if(k==='tool'){
      // The request identity precedes the call index and id. A nested or similar
      // call name does not grant it membership in an unrelated turn.
      const owner=byStep.get(e.task+'|'+e.step.split('/').slice(0,3).join('/'))
      const source=e.sources?.[0]
      const toolName=e.code||(e.todos?'update_todos':e.method?.kernel==='liupei_harness'||e.executor==='liupei'?'run_liupei_harness':
        e.method?'analyze_dependencies':'read_material')
      const row=add(entry,'tool',e.text,turn,{name:toolName,parent:owner,phase:'已登记',phaseCode:'REGISTERED',
        sources:e.sources,params:e.code?{call:e.text}:e.todos?{items:e.todos}:{materialId:source?.id},call:e.step})
      toolsByStep.set(stepKey(e),row)
      tools.push(row);turn?.tools.push(row)
      if(owner){owner.tools.push(row);owner.text='（仅工具调用）'}
      continue
    }
    if(['toolStarted','toolResult','toolInterrupted'].includes(k)){
      const row=toolsByStep.get(stepKey(e))
      if(!row){add(entry,'error','调用归属待核对',turn);continue}
      attach(row,entry)
      if(k==='toolStarted'){row.start=entry.time;row.phaseCode='RUNNING';row.phase=row.name==='run_liupei_harness'?'运行六辔编排':
        row.name==='analyze_dependencies'?'运行内核':row.name==='typeset_manuscript'?'正在试排':isProjectTool(row.name)?'进行中':'正在读取'}
      else{
        row.failed=e.code==='TOOL_FAILED'||Boolean(e.typeset?.blockingCode)
        row.phaseCode=k==='toolResult'?(row.failed?'TOOL_FAILED':'COMPLETED'):e.code==='TOOL_NOT_STARTED'?'TOOL_NOT_STARTED':'MODEL_OUTCOME_UNKNOWN'
        row.phase=k==='toolResult'?(isProjectTool(row.name)||row.name==='typeset_manuscript'?e.text:'已完成'):e.code==='TOOL_NOT_STARTED'?'尚未执行':'结果未知'
        row.end=entry.time
        if(e.typeset)row.typeset=e.typeset
        row.result={status:row.phase,message:e.text||e.code,source:e.sources?.[0],...(e.finding?{finding:e.finding}:{}),...(e.typeset?{typeset:e.typeset}:{})}
      }
      continue
    }
    if(doc){
      const id=e.task+'|'+doc.id
      let row=byOperation.get(id)
      if(!row){
        row=add(entry,'tool','提议修改 '+doc.target,turn,{name:'propose_document',parent:request,
          params:{targetId:request?.options?.targetId,target:doc.target,proposedDigest:doc.after}})
        byOperation.set(id,row);tools.push(row);turn?.tools.push(row)
        if(request){request.tools.push(row);request.text='（仅工具调用）'}
      }else attach(row,entry)
      row.document=doc
      row.phaseCode=doc.state==='unknown'?'MODEL_OUTCOME_UNKNOWN':doc.state
      row.phase=effectStates[doc.state]||doc.state
      if(['unknown','published','expired','notExecuted','rejected'].includes(doc.state)){
        row.result={status:row.phase,operation:doc.id,target:doc.target,before:doc.before,after:doc.after,format:doc.format}
        row.end=entry.time
      }
      if(!endedPhases.has(e.phase))continue
    }
    if(['answer','plan'].includes(k)&&request){
      request.text=e.text;request.response=entry;request.phase=k==='plan'?'计划':'已完成';request.phaseCode=k==='plan'?'PLAN':'COMPLETED'
      attach(request,entry)
    }else if(k==='summary'){
      add(entry,'summary','整理了 '+(e.references?.length||0)+' 条记录 · '+e.usage.input+' → '+e.usage.output+' 字节（本机）',null,{body:e.text})
    }else if(k==='coldReviewIntent'||k==='coldReviewResult'||k==='coldReviewFailed'||k==='coldReviewRead'||k==='coldReviewTriage'||
      k==='normsCheckupIntent'||k==='normsCheckupResult'||k==='normsCheckupFailed'){
      const label=k==='coldReviewIntent'?'独立冷复核 · '+(e.options?.label||e.model||'')+' · '+e.text:
        k==='coldReviewResult'?'独立冷复核完成 · '+(e.model||''):
        k==='coldReviewFailed'?'独立冷复核未完成 · '+(e.text||''):
        k==='coldReviewRead'?'冷复核外发读取 · '+(e.text||''):
        k==='coldReviewTriage'?'冷复核消项 · '+(e.text||''):
        k==='normsCheckupIntent'?'规范冷体检 · '+(e.options?.label||e.model||''):
        k==='normsCheckupResult'?'规范冷体检完成 · '+(e.model||''):
        '规范冷体检未完成 · '+(e.text||'')
      add(entry,k==='coldReviewFailed'||k==='normsCheckupFailed'?'error':'context',label,turn,{model:e.model,options:e.options,usage:e.usage,code:e.code})
    }else if(k==='commandScope'||k==='commandBackground'||k==='commandEnd'){
      const label=k==='commandScope'?'命令写入范围':k==='commandBackground'?'后台命令':'后台命令结果'
      add(entry,['FAILED','UNKNOWN'].includes(e.code)?'error':'context',label+' · '+(e.text||''),turn,{code:e.code})
    }else if(k==='hostVerifyResult'||k==='workspaceDiff'||k==='deviationAttribution'){
      const label=k==='hostVerifyResult'?'宿主独立复验 · '+(e.hostVerify?.command||'')+' · '+(e.text||''):
        k==='workspaceDiff'?'工作区对账 · '+(e.workspaceDiff?.gitAvailable?(e.workspaceDiff.changedPaths?.length||0)+' 处变动':'非 Git 目录'):
        '偏离归因 · '+(e.text||'')
      add(entry,k==='hostVerifyResult'&&e.code==='TOOL_FAILED'?'error':'context',label,turn,{code:e.code})
    }else if(['grant','revoke','route','project','access','erased','resourceWriteGrant','resourceWriteRevoked'].includes(k) || k==='retry' && e.code==='SOURCE_SWITCH'){
      add(entry,'context',e.text||e.project||'项目',k==='retry'?turn:null,{sources:e.sources,code:e.code})
    }else if(['resourceWriteProposed','resourceWriteAccepted','resourceWriteApplied','resourceWriteRejected','resourceWriteVoided','resourceWriteUnknown','resourceWriteReconciled'].includes(k)){
      const card=e.resourceWriteCard
      const summary=card
        ?`${stepLabels[k]||k} · ${card.appName}/${card.containerName}/${card.afterTitle} (${card.itemId}) · 提议者 ${card.proposer} · 决定 ${card.decision}`
        :(e.text||stepLabels[k]||k)
      add(entry,k==='resourceWriteUnknown'?'error':'decision',summary,turn,{code:e.code,params:card?{cardId:card.cardId,containerId:card.containerId,itemId:card.itemId,proposer:card.proposer,beforeDigest:card.beforeDigest,proposedDigest:card.proposedDigest,newDigest:card.newDigest,decision:card.decision}:undefined})
    }else if(k==='skillProposed'){
      const draft=e.skillProposal
      const text=draft?.markdown?'待确认的技能草稿 · '+draft.markdown.slice(0,120):(e.text||noteLabels[k]||stepLabels[k]||k)
      add(entry,'decision',text,turn,{code:e.code})
    }else if(k==='skillReviewed'){
      const report=e.skillReview
      const text=report
        ?`本机技能审查报告 · 已看 ${report.examined}/${report.total} 份 · 已读完 ${report.readCount} 份 · ${(report.findings||[]).length} 条建议`+(report.summary?' · '+report.summary:'')
        :(e.text||noteLabels[k]||stepLabels[k]||k)
      add(entry,'context',text,turn,{code:e.code})
    }else if(['approvedPlan','revisePlan','projectPlanReview','projectPlanAccepted','reviseProjectPlan','projectPlanAmendReview','projectPlanAmended','reviseProjectPlanAmend','actionReview','actionApproved','actionDenied','question','answered','declined','published','confirmed','stopping','stopped','failed','interrupt','attemptFailed','answer','plan'].includes(k)){
      const issue=['failed','interrupt','attemptFailed'].includes(k)
      add(entry,issue?'error':k==='answer'||k==='plan'?'assistant':'decision',
        e.text||e.detail||noteLabels[k]||stepLabels[k]||e.code,turn,{code:e.code,detail:e.detail||null,resetAt:e.resetAt||null,
          providerRequestId:e.providerRequestId,providerTraceId:e.providerTraceId})
    }
    if(turn && endedPhases.has(e.phase)){
      turn.end=entry.time;turn.boundary=entry.seq;turn.phase=e.phase
    }
  }
  for(const request of requests){
    if(!request.end){
      if(s.orphan||request.turn?.end){request.phase='结果待核对';request.phaseCode='PENDING_CHECK';request.text=request.phase}
      else if(s.attempt===request.source&&s.stream)request.text=s.stream
    }
    if(!request.end&&!request.turn?.end&&s.busy)continue
    account(totals,request)
    if(request.turn)account(request.turn.totals,request)
  }
  for(const row of tools)if(!row.end&&(s.orphan||row.turn?.end)){row.phase='结果待核对';row.phaseCode='PENDING_CHECK'}
  for(const row of rows){
    row.ms=row.timing?.elapsedMs??interval(row.start,row.end)
    row.lane=row.kind==='assistant'?1:row.kind==='tool'?2:0
    row.preview=row.kind==='tool'?[row.name,row.text,'→',row.phase].join(' '):row.text
    row.title=kindNames[row.kind]+' · '+row.preview.slice(0,190)
    if(row.turn!==previous){row.head=true;previous=row.turn}
  }
  return {rows,turns,requests,tools,bySeq,ratings,totals,latest,contextRequest,
    stats:{steps:steps.size,approvals,summaries,changedTurns:published.size}}
}
function searchable(row){
  // No wire payload or private model thoughts are in the snapshot.
  return [row.text,row.preview,row.phase,row.code,row.instruction,row.body,
    row.providerRequestId,row.providerTraceId,
    row.index&&'请求 #'+row.index,row.turn&&'第 '+row.turn.number+' 轮',
    ...row.events.map(e=>[e.item.text,e.item.kind,stepLabels[e.item.kind],noteLabels[e.item.kind],e.item.model,
      e.item.code,e.item.providerRequestId,e.item.providerTraceId,JSON.stringify(e.item.sources),...(e.item.attachments||[]).map(f=>f.name),JSON.stringify(e.item.document),JSON.stringify(e.item.resourceWriteCard),JSON.stringify(e.item.typeset),JSON.stringify(e.item.usage)].join(' ')),
    JSON.stringify(row.options),JSON.stringify(row.params),JSON.stringify(row.result)].join('\n').toLocaleLowerCase()
}
