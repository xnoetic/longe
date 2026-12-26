const $=id=>document.getElementById(id)
const input=$('input'),reading=$('reading')
const prompt='找出会议室规则里一处含糊的地方。按生效决议起草说明，注明决议编号。上一场 10:00 结束，时长固定且没有其他冲突。说明 09:59、10:00、10:09、10:10 各自能否开始下一场。'
const effortNames={off:'关闭',minimal:'极低',low:'低',medium:'中',high:'高',xhigh:'极高',max:'最高'}
let preferredModel=null
const phases={accepted:'已受理',running:'运行中',waiting:'等待你的决定',completed:'已完成',failed:'执行中断',
  stopped:'已终止',stopping:'正在停止',interrupted:'上次执行已中断',declined:'未采纳'}
const causes={NO_TURN:'当前会话还没有已结束的轮次。',WORKSPACE:'项目与当前会话不一致，请在对应项目下新建会话。',BAD_INPUT:'请核对输入。',DRAFT_CHANGED:'另一个窗口已修改草稿，已保留当前输入。',BUSY:'会话正在执行任务。',
  CHANGED:'材料或目标文件已变化。请重新选择并核对版本。',CAPACITY:'可用容量不足。请缩小材料范围或选择可用的模型。',
  LIMIT:'内容超出可用范围。',NO_EDITOR:'当前无法写入目标文档。',DENIED:'当前操作未获授权或会话状态已变化，请核对项目目录与权限后再试。',
  OFFLINE:'暂时连不上 Longe，已保留输入。',NO_ROUTE:'请在输入框旁重新选择模型，确认发送范围。',NO_SOURCE:'这条智能路由现在没有可用的来源。请核对来源或另选模型。',SUSPENDED:'这个模型提供方已停用。请另选模型，或在模型提供方里启用。',
  NO_SAVING:'目前没有可进一步压缩的内容。原记录已保留。',TOOL_OPEN:'还有工具结果待核对。',
  NO_PROPOSAL:'模型没有提交可供审阅的文档，未写入文件。请核对要求后重试。',
  NO_EVIDENCE:'模型没有读取所需材料或运行六辔编排，已停止。',NO_TABLE:'六辔需要编排表或依赖表，请点击「+」附上文本文件或粘贴到消息里。',
  ROLLBACK_UNVERIFIED:'撤回未验，已停在只读建议，未进入提案或写入。',
  SCOPE_VIOLATED:'循名验实发现超出允许范围的动作，已拒收，未写入文件。',
  RESEARCH_ONLY:'所选传统术式仅作研究，程序默认拒绝执行。',
  UNWIRED_KERNEL:'所选候选内核尚未接入运行态，按规停手。',
  NO_CREDENTIAL:'请先在模型提供方里保存密钥。',
  UNSETTLED:'还有用量待核对，在线请求已暂停。',UNKNOWN_USAGE:'未收到最终用量，已暂停在线请求并保留额度预留。',
  SERVER:'模型服务暂不可用。未确认用量前不会再次调用。',AUTH:'请在模型连接中核对凭据。',
  BAD_STREAM:'收到不完整或乱序的数据，未继续执行。',TRUNCATED:'回复不完整，已停止。请先核对用量。',
  REFUSAL:'模型未接受这项任务。',EMPTY_RESPONSE:'模型未返回可用内容。',BILLING:'计量与已确认的套餐不符，已暂停。',
  BUDGET:'已达到本次限额。',RATE_LIMIT:'服务限制了本次调用。',USAGE_LIMIT:'套餐可用额度不足。',
  CHECK_ACCOUNT:'请先在「模型提供方 → OpenCode Go 计量验收」里检查并批准这项任务。',NO_SESSION:'会话不存在。',READ_ONLY:'历史只读，无法保存新内容。',
  RESULT_UNKNOWN:'写入结果待核对。请按原操作号查看，切勿重新写入。',EXPIRED:'本次决定已过期，文件未写入。',
  STORAGE_PAUSED:'本机存储空间不足，已暂停新的写入。这次操作没有执行，输入仍保留在这里。',
  STORAGE:'无法确认本机保存结果，已保留输入。',STALE:'会话或授权已更新，请核对后再试。',CONFLICT:'请求号与原内容不一致。',
  ATTACHMENT:'附件内容已损坏或丢失，请移除后重新添加。',ATTACHMENT_TYPE:'只支持 PNG、JPEG、WebP、GIF 图片和 UTF-8 文本文件。',
  ERASED:'附件内容已由用户删除。',
  ATTACHMENT_BROKEN:'内容为空或不完整，无法读取。',NO_IMAGES:'当前模型不支持图片，请换用支持图片的模型或移除图片。',
  ATTACHMENT_LIMIT:'超出上限。图片 20 MB，文本 256 KB，每条消息最多 10 个附件，合计 16 MB。',
  FOLDER:'项目文件夹已移动或改变。请重新选择文件夹后再发送。',TOOL_FAILED:'工具没有完成这次操作。',
  DECISION_FAILED:'本次决定未能完成，请核对原操作。',CANCELLED:'已停止本次请求。',
  MODEL_NOT_STARTED:'请求尚未发送。',MODEL_OUTCOME_UNKNOWN:'请求已发出，结果未知。',INTERRUPTED:'执行已中断。',SOURCE_SWITCH:'自动换来源',
  STEP_LIMIT:'连续执行已达步数上限，请核对进展后再发新请求。',CANCELLATION_UNPROVEN:'停止请求已发出，缺少终止证据，状态待核对。',
  UNSUPPORTED:'当前模型暂不支持这项操作。',
  AGENT_AWAY:'这位 Agent 现在不在案头上。请先把它装上或启用，或者换一位。',AGENT_MISSING:'这台电脑上还没有找到它的程序。装好后再发，或者换一位 Agent。',
  AGENT_LOGIN:'它在这台电脑上还没有登录。请在终端里打开它登录一次，再回来发送。',AGENT_VERSION:'这台电脑上的版本不认识 Longe 用来保证它只看不写的参数，所以没有启动它。请先更新它，或者换一位 Agent。',
  AGENT_FAILED:'它这次没有做完，也没有留下答复。可以再发一次，或者换一位 Agent。',
  AGENT_SLOW:'它做了十五分钟还没有结束，已经停下。可以把事情拆小一点再交代。',
  MODEL_ERROR:'模型服务拒绝了这次请求。请另选模型，或在模型提供方里核对设置。',FORBIDDEN:'账户无权使用这个模型。请另选模型，或核对提供方账户。',
  MODEL:'这个模型当前不可用，请在输入框旁重新选择。',TIMEOUT:'等待模型服务超时，请稍后再试。',TRANSPORT:'连不上模型服务，请检查网络后再试。',
  REDIRECT:'模型服务要求跳转到其他地址，已拒绝。请核对提供方地址。',UNEXPECTED_ROUTE:'返回结果的模型与所选不符，已停止。',
  INVALID_TOOL_ARGUMENTS:'模型给出的工具参数有误，没有执行。请重试或另选模型。',DUPLICATE_CALL:'模型重复提交了同一个工具请求，已停止。',
  REVOKED:'原有授权已变更或撤回，请重新确认模型和材料后再发送。',CREDENTIAL_CHANGED:'密钥已变更，原授权已撤回。请重新选择模型。',
  KEYCHAIN:'无法读取设备安全存储里的密钥。请解锁后再试。',NO_KEYCHAIN:'当前设备没有可用的安全存储。',
  BAD_CREDENTIAL:'保存的密钥格式有误，请在模型提供方里重新保存。',
  SAME_ORIGIN:'所选复核模型与作者同源，请先在受信确认页明确勾选确认。',
  STEER_QUEUE_FULL:'插话排队已满（单回合最多 4 条），请等当前步骤送达后再补发。',
  STEER_WAITING_PLAN:'当前正在等待你确认计划，请先在受信确认页处理计划或填写修改意见，不作为插话排队。',
  STEER_WAITING_DECISION:'当前正在等待你的决定，请先完成当前确认后再发送。'}
const noteLabels={accepted:'你',steerAccepted:'补充消息',answer:'Longe Agent',plan:'拟定计划',declined:'未采纳',published:'已发布',
  review:'文档提案',access:'访问模式',approvedPlan:'已接受计划',revisePlan:'修改计划的意见',answered:'访谈已确认',retry:'等待重试',failed:'执行中断',attemptFailed:'已中断的片段',
  interrupt:'上次执行已中断',stopped:'已终止',route:'模型',revoke:'授权',summary:'历史摘录',receipt:'发布回执',
  covenant:'约定卡',covenantAccepted:'已接受约定卡',covenantReturned:'退回约定卡的意见',
  projectPlanReview:'计划契约草案',projectPlanAccepted:'已接受计划契约',reviseProjectPlan:'修改计划的意见',
  projectPlanAmendReview:'计划契约修订草案',projectPlanAmended:'已批准契约修订',reviseProjectPlanAmend:'修改契约修订的意见',
  memorySaved:'个人记忆',memoryProposed:'建议记住',memoryNotice:'记忆提示'}
const stepLabels={accepted:'任务与来源',steerAccepted:'插话已排队',steerDelivered:'插话已送达',steerNotDelivered:'插话未送达',answer:'答复',plan:'拟定计划',approvedPlan:'接受计划',revisePlan:'继续修改计划',question:'提问',answered:'回答',access:'访问模式',erased:'删除附件内容',actionReview:'等待批准',actionApproved:'已批准操作',actionDenied:'已拒绝操作',declined:'未采纳',published:'已发布',
  route:'切换模型',revoke:'已撤回授权',running:'开始任务',modelIntent:'准备模型请求',dispatch:'发出请求',settled:'用量',
  tool:'工具请求',toolStarted:'开始读取',modelInterrupted:'请求已中断',review:'文档提案',confirmed:'已记录文档决定',toolResult:'材料来源',toolInterrupted:'读取已中断',approved:'已批准',intent:'准备写入',
  issuing:'提交文档',receipt:'发布回执',unknown:'结果待核对',expired:'授权到期',notExecuted:'未执行',grant:'授权范围',
  covenant:'约定卡',covenantAccepted:'接受约定卡',covenantReturned:'退回约定卡',coldRead:'冷读',liupei:'装盘快照',
  projectPlanReview:'拟定计划契约',projectPlanAccepted:'接受计划契约',reviseProjectPlan:'修改计划契约',
  projectPlanAmendReview:'提议修订计划契约',projectPlanAmended:'批准契约修订',reviseProjectPlanAmend:'修改契约修订',
  workspaceDiff:'工作区真实改动对账',hostVerifyResult:'宿主独立复验',deviationAttribution:'偏离人工归因',
  coldReviewIntent:'独立冷复核请求',coldReviewRead:'冷复核外发读取',coldReviewResult:'独立冷复核结果',coldReviewFailed:'独立冷复核中断',coldReviewTriage:'冷复核消项',
  normsCheckupIntent:'规范冷体检请求',normsCheckupResult:'规范冷体检结果',normsCheckupFailed:'规范冷体检中断',
  memorySaved:'个人记忆直存',memoryProposed:'提交建议记住',memoryNotice:'记忆水位提示',
  pinned_memory_snapshot:'置顶记忆快照',memory_recall_snapshot:'动态召回快照'}
const id=()=>Array.from(crypto.getRandomValues(new Uint8Array(16)),x=>x.toString(16).padStart(2,'0')).join('')
const msg=e=>causes[e?.message||e]||'无法确认结果。请保留当前输入，在应用管理中核对。'
function node(name,text,cls){
  const n=document.createElement(name)
  if(text!=null)n.textContent=text
  if(cls)n.className=cls
  return n
}
const call=(operation,value)=>Longe.service(operation,value)
let session,state,through=0,version=0,edits=0,dirty=false,conflict=false,composing=false,aborted=false
// #226: Single monotonic ledger unifying #record rows, #live stream, and SendKey (pending.request).
const ledger=createThreadStateLedger()
let pending,presenting,applying=false,sending=false,opening=false,saving,refreshing,saveTimer,timer,pinned=true
let continuePlanSeq=null
// D-109, R-16 (#278). Track steering request IDs originated in this window so draft return
// never overwrites another window's unsent draft.
const localSteers=new Set()
const canSteerNow=()=>!!state?.busy&&!!state?.canSteer&&!state.orphan&&!state.readOnly
const steerQueueFull=()=>canSteerNow()&&(state.steerQueuedCount||0)>=(state.steerQueueLimit||4)
function setContinuePlan(seq){
  continuePlanSeq=seq!=null?Number(seq):null
  const chip=$('planCarryChip')
  if(chip){
    chip.hidden=continuePlanSeq==null
    if(continuePlanSeq!=null){
      $('planCarryName').textContent='沿用计划 #'+continuePlanSeq
      chip.title='本次发送将沿用已冻结的计划契约 #'+continuePlanSeq+' 作为核对基线，点击 × 取消'
    }
  }
  syncActiveTags()
}
// Host S-26, S-27. The Host sends its one snapshot. This page only shows it and never measures anything.
// Typed text stays here while saving is paused. It is saved after recovery and never sent by itself.
let space=null,spaceDismissed=null,checkingSpace=false,spaceEpoch=0
const unsaved=new Map()
const spacePaused=()=>!!space?.paused
let creating,listed,watching,listEpoch=0,listShown=0,posRaf=0,resolveEpoch=0
let sendShortcut=Longe.sendShortcut==='mod-enter'?'mod-enter':'enter'
if(Longe.chatWidth==='wide')document.documentElement.dataset.chatWidth='wide'
function syncSendHint(){
  const shortcut=sendShortcut==='mod-enter'?(apple?'⌘ Enter':'Ctrl+Enter'):'Enter'
  if(canSteerNow()){
    const limit=state.steerQueueLimit||4
    $('send').title=steerQueueFull()
      ?'插话排队已满（'+(state.steerQueuedCount||0)+'/'+limit+'），等待下一步送达'
      :'补发插话，下一步安全边界生效 ('+shortcut+')'
    $('send').setAttribute('aria-label','补发插话')
  }else{
    $('send').title='发送消息 ('+shortcut+')'
    $('send').setAttribute('aria-label','发送消息')
  }
}
function guard(action){return async(...args)=>{try{await action(...args)}catch(e){if(!aborted)alertBox(msg(e))}}}
function click(name,action){$(name).onclick=guard(action)}
// One run at a time. Disabling the pressed button for real would drop the keyboard focus.
async function once(btn,work,current=()=>true){
  if(btn.disabled||btn.ariaDisabled==='true'||aborted)return
  btn.ariaDisabled='true'
  try{await work()}
  finally{if(!aborted&&current())btn.ariaDisabled=null}
}
function alertBox(text,label,action){
  const epoch=++resolveEpoch
  const btn=$('resolve')
  $('message').textContent=text
  $('banner').hidden=false
  btn.hidden=!label
  btn.textContent=label||''
  btn.ariaDisabled=null
  btn.onclick=action?guard(async()=>{
    if(epoch===resolveEpoch)await once(btn,action,()=>epoch===resolveEpoch)
  }):null
  $('hideError').hidden=!!pending||conflict
}
function hide(){if(!pending&&!conflict)$('banner').hidden=true}
function resize(){
  input.style.height='auto'
  input.style.height=Math.max(48,input.scrollHeight)+'px'
}
function latest(){
  if(view!=='chat'){pinned=true;return}
  reading.scrollTop=reading.scrollHeight
  pinned=true
  $('latest').hidden=true
}
reading.addEventListener('scroll',()=>{
  if(view!=='chat')return
  if(!posRaf)posRaf=requestAnimationFrame(()=>{posRaf=0;updatePosition()})
  pinned=reading.scrollHeight-reading.scrollTop-reading.clientHeight<36
  $('latest').hidden=pinned
},{passive:true})
function renderSpace(){
  const shown=!!space&&['notice','severe','paused'].includes(space.status)&&spaceDismissed!==space.status
  // The element stays active here while the user types in the Host, so ask where the keyboard really is.
  const focused=!shown&&document.hasFocus()&&$('storageNotice').contains(document.activeElement)
  $('storageNotice').hidden=!shown
  if(focused)input.focus({preventScroll:true})
  if(!shown)return
  $('storageNotice').dataset.status=space.status
  if($('storageText').textContent!==space.text)$('storageText').textContent=space.text
  // Disabling it for real while it checks would drop the keyboard focus.
  $('storageCheck').disabled=aborted
  $('storageCheck').ariaDisabled=checkingSpace?'true':null
  $('storageCheck').textContent=checkingSpace?'正在检查…':'重新检查'
  $('storageCleanup').hidden=!space.details
  $('storageDetails').hidden=!space.details
  // A warning about the future may be put away. A refusal that is happening now may not.
  $('storageHide').hidden=space.status!=='notice'
}
async function applySpace(next){
  if(!next||aborted)return
  const resumed=spacePaused()&&!next.paused
  // Only pausing or resuming ends a save that is under way. A plain new reading must not.
  if(spacePaused()!==!!next.paused)spaceEpoch++
  const epoch=spaceEpoch
  if(space?.status!==next.status)spaceDismissed=null
  space=next
  renderSpace();actions()
  if(!resumed)return
  toast('存储已恢复，可以继续新工作',null,null,4200)
  for(const [target,kept] of [...unsaved]){
    if(aborted||epoch!==spaceEpoch||spacePaused())return
    if(!target||target===session)continue
    try{
      await call('draft',{session:target,version:kept.version,text:kept.text})
      if(unsaved.get(target)===kept)unsaved.delete(target)
    }
    catch{/* Another window changed that draft. The text comes back when its conversation opens. */}
  }
  if(!aborted&&epoch===spaceEpoch&&!spacePaused())await flush()
}
// The Host refused first. Its full snapshot follows in a moment.
function spaceRefused(){
  spaceEpoch++
  space={details:false,...space,status:'paused',paused:true,text:causes.STORAGE_PAUSED}
  renderSpace();actions()
}
async function checkSpace(){
  if(checkingSpace||aborted)return
  checkingSpace=true
  renderSpace()
  try{
    const next=await Longe.storage('recheck')
    if(aborted)return
    if(next.paused)next.text='检查没有通过，仍保持暂停。'+next.text
    await applySpace(next)
  }finally{checkingSpace=false;renderSpace()}
}
function restoreUnsaved(){
  const kept=unsaved.get(session||'')
  if(!kept)return
  unsaved.delete(session||'')
  input.value=kept.text
  version=kept.version
  dirty=true
  edits++
  resize();actions()
  if(!spacePaused())guard(flush)()
}
// R-12. The stop button and Escape answer to this one test. A send that is still finishing does not
// matter here: the task has been accepted and can be stopped.
const stoppable=()=>!!state?.busy&&state.phase!=='stopping'&&!aborted&&!opening
function actions(){
  if(!unsettled()&&!presenting)for(const go of settling.splice(0))go()
  renderAttachments();renderErased()
  // Starting a conversation ends by closing what was opened meanwhile, so nothing may open.
  const locked=aborted||opening||starting||sending||!!presenting
  $('backToWork').disabled=locked
  $('backToWork').hidden=!state?.tutorial
  if(!state)return
  input.readOnly=aborted||opening||state.readOnly
  const steering=canSteerNow()
  $('send').hidden=!!state.busy&&!steering
  $('stop').hidden=!state.busy
  $('stop').disabled=!stoppable()
  $('send').disabled=locked||spacePaused()||!!pending||conflict||(!input.value.trim()&&!draftFiles().length)||!!adding.length||imageRefused()||state.orphan||state.readOnly||steerQueueFull()
  syncSendHint()
  $('model').disabled=locked||spacePaused()||state.readOnly||state.busy||!!pending
  $('clearSkill').disabled=locked||state.readOnly||state.busy||!!pending
  if($('clearPlanCarry'))$('clearPlanCarry').disabled=locked||state.readOnly||state.busy||!!pending
  $('confirm').disabled=locked||!!pending
  $('agent').disabled=locked||state.readOnly||state.busy||!!pending
  $('permissions').disabled=isLocalAgent(activeAgentId())||locked||spacePaused()||state.readOnly||!!pending
  $('add').disabled=$('chooseProject').disabled=locked||spacePaused()||state.readOnly||!!pending
  $('contextRing').disabled=locked||!!pending
  const queued=steering?(state.steerQueuedCount||0):0
  $('draft').textContent=state.readOnly?'只读':conflict?'草稿有冲突':dirty?'草稿待保存':
    queued>0&&!input.value&&!draftFiles().length?'已排队 '+queued+'/'+(state.steerQueueLimit||4)+' 条插话':
    input.value||draftFiles().length?'草稿已保存':''
}
function updatePlaceholder(){
  if(!state)return
  const first=!state.hasTurns
  if(canSteerNow()){
    const limit=state.steerQueueLimit||4
    input.placeholder=steerQueueFull()
      ?'插话排队已满（'+(state.steerQueuedCount||0)+'/'+limit+'），等待下一步送达'
      :'任务进行中，可补发一句话（将在下一步安全边界生效）'
  }
  else if(skill)input.placeholder=skillHints[skill.id]||'使用「'+skill.label+'」描述你的需求，/ 切换技能，@ 文件或对话'
  else if(activeAgentId()==='liupei')input.placeholder='用白话交代一件事，六辔 Agent 先请你确认约定卡，再只读取证'
  else if(isLocalAgent(activeAgentId()))input.placeholder='交代一件事，'+activeAgent().label+' 只看不写，改法会写给你'
  else input.placeholder=first?'描述你想要完成的任务，/ 调用技能或指令，@ 文件或对话':'发消息，/ 调用技能或指令，@ 文件或对话'
}
function render(){
  const s=state
  const has=!!s.hasTurns
  const first=!has
  $('title').textContent=s.title
  $('title').title=s.title
  $('project').textContent=s.archived?'已归档':s.bound?projectTitle(s):activeAgent().label
  $('projectLabel').textContent=projectTitle(s)
  $('entry').hidden=false
  $('phase').textContent=s.hostVerifying?'宿主独立复验中…':s.orphan?'上次执行已中断':phases[s.phase]||(s.tutorial?'离线练习':'')
  nameModel(s)
  const agentBtn=$('agent'),targetHost=has?$('agentSlot'):$('scope')
  if(agentBtn.parentNode!==targetHost){
    const focused=document.hasFocus()&&document.activeElement===agentBtn
    targetHost.append(agentBtn)
    if(focused)agentBtn.focus({preventScroll:true})
  }
  $('agentSlot').hidden=!has
  renderAgent()
  renderSkill()
  if(first&&!s.tutorial&&!s.readOnly&&!catalog)loadSkills().then(()=>{if(!aborted)renderSkillSuggestions()}).catch(()=>{})
  $('intro').hidden=$('scope').hidden=has||!!pending
  $('tabs').hidden=first
  $('thread').hidden=first&&!pending
  document.body.classList.toggle('newSession',first&&!pending)
  updatePlaceholder()
  $('explanation').hidden=!s.tutorial
  $('explanation').textContent=s.tutorial?'练习核对会议室决议，已自动准备好本机练习材料。':''
  $('hint').hidden=!s.tutorial||!!s.external
  $('hint').textContent=s.tutorial&&!s.external?'本机脚本练习，不调用在线模型。':''
  if(updateTrace()){
    renderTurns()
    renderContextRing()
  }else{
    if(first)renderContextRing()
    if(s.turnChecks?.length)renderTurnChecks(new Map(traceModel.turns.map(t=>[t.id,t])))
    if(s.coldReviews?.length)renderColdReviews()
  }
  renderPanel()
  $('streamTitle').textContent=activeAgent().label
  $('live').hidden=!s.busy||!s.stream
  $('stream').textContent=s.stream
  if(s.busy&&s.stream)ledger.writeLiveDelta(s.stream,{mode:'replace',key:s.attempt||'live',afterSeq:through})
  else if(!s.busy&&ledger.getLiveState().active)ledger.clearLive()
  let label,reason,taskAction
  if(s.orphan||!s.busy&&s.unresolved.length){
    reason=s.orphan?'上次任务已中断，核对不会继续执行。':'原操作的结果待核对，不会重写。'
    label='核对原操作'
    taskAction=async()=>{
      await call('reconcile',{session,expected:state.seq});await fresh()
      if(state.unresolved.length)alertBox('仍缺少发布凭证，保留待核对。操作号 '+state.unresolved[0].id)
    }
  } else if(s.pending&&s.pending!=='question'){
    reason=s.pending==='plan'?'先确认计划，尚未修改文件。':s.pending==='projectPlan'?'先核对计划契约。接受只确定目标与范围，后续仍按所选访问模式处理。':
      s.pending==='projectPlanAmend'?'执行中提议修订计划契约。批准仅更新本轮契约，不扩大访问权限。':
      s.pending==='action'?'等你批准：'+s.action:
      s.pending==='covenant'?'先确认约定卡。接受只允许往下准备，不批准任何写入。':'请核对文档全文，决定是否写入。'
    label=s.pending==='plan'?'查看计划':s.pending==='projectPlan'?'打开受信确认…':s.pending==='projectPlanAmend'?'核对契约修订…':s.pending==='action'?'核对操作':s.pending==='covenant'?'核对约定卡':'审阅文档'
    taskAction=()=>present('review')
  }
  for(const button of document.querySelectorAll('.openResult')){
    button.hidden=s.document?.state!=='published'||s.document.id!==button.dataset.record||s.target!==s.document.target
  }
  renderTodos()
  renderAsk()
  $('wait').hidden=!label
  $('reason').textContent=reason||''
  $('confirm').textContent=label||''
  $('confirm').onclick=taskAction?guard(taskAction):null
  actions()
  renderMode()
  syncMemoryHeader()
  if(pinned&&view==='chat')latest()
}
// The choice belongs to this conversation. After a restart or a changed provider it must be confirmed again.
function nameModel(s){
  const n=s.naming,again=!!s.external&&!s.authorized&&!s.readOnly
  $('label').textContent=n?.name||s.label
  $('effort').textContent=again?'待确认':n?.effort?effortNames[n.effort]||n.effort:''
  $('effort').hidden=!$('effort').textContent
  $('model').classList.toggle('again',again)
  $('model').hidden=isLocalAgent(activeAgentId())
  const full=n?.id?[n.name,n.provider,again?'需重新选择后才能发送':n.effort&&'推理强度 '+$('effort').textContent].filter(Boolean).join(' · '):'选择这段会话使用的模型'
  $('model').title=full
  $('model').setAttribute('aria-label','选择模型'+(n?.id?'，当前 '+full:''))
}
// D-27, D-40. The initial composer is local. Viewing Longe alone creates no journal.
function blank() {
  state={title:'新会话',model:'',label:'选择模型',naming:preferredModel,access:'ask',agent:preferredAgent,executor:preferredAgent,sources:[],unresolved:[],available:[]}
  session=null
  skill=null
  localSteers.clear()
  setContinuePlan(null)
  sideVersion=''
  ledger.applySnapshot([],{reason:'reset'})
  Longe.clear?.()
  render()
  resize()
}
async function list() {
  const epoch=++listEpoch
  const {sessions,model,locals,steward:keeper}=await call('list',{})
  if(aborted)return directory
  // The caller acts on the answer it asked for. The page only ever moves on to a newer one.
  if(epoch<listShown)return sessions
  listShown=epoch
  directory=sessions
  preferredModel=model||null
  localAgents=locals||[]
  if(steward!==(keeper||'longe')){
    if(!session&&preferredAgent===steward){
      preferredAgent=keeper||'longe'
      if(isLocalAgent(preferredAgent)){
        if(skill)pick(null)
        if(continuePlanSeq!=null)setContinuePlan(null)
      }
      if(state){state.agent=state.executor=preferredAgent;render()}
    }
    steward=keeper||'longe'
  }
  if(!session&&state){state.naming=preferredModel;nameModel(state)}
  if(state?.bound){
    $('projectLabel').textContent=projectTitle(state)
    if(!state.archived)$('project').textContent=projectTitle(state)
  }
  // A task left running in another conversation still reports its progress to the rail.
  clearTimeout(watching)
  if(!aborted&&sessions.some(r=>r.busy&&r.session!==session))watching=setTimeout(()=>list().catch(()=>{}),2000)
  return sessions
}
async function ensureSession() {
  if(session)return
  if(!creating)creating=(async()=>{
    const target=id()
    await call('create',{session:target,agent:preferredAgent})
    session=target
    await fresh()
  })().finally(()=>{creating=null})
  await creating
}
function schedule(){
  clearTimeout(timer)
  if(!session||aborted)return
  const fast=state?.busy||state?.hostVerifying||state?.coldReviews?.some(r=>r.status==='running')||state?.normsCheckups?.some(r=>r.status==='running')
  timer=setTimeout(guard(sync),fast?280:2300)
}
function sync(initial){
  if(!session||aborted)return
  if(refreshing)return refreshing
  const selected=session
  const readVersion=version
  refreshing=(async()=>{
    let data=initial
    const replay=through===0
    const returnedMine=[]
    while(true){
      const fetchMeta=ledger.beginSnapshotFetch()
      data=data||await call('snapshot',{session:selected,after:through})
      if(session!==selected||aborted)return
      // S-20, R-14. Ordinary chat needs no catalogue, even when replaying a long conversation.
      if(!catalog&&data.history.some(entry=>entry.item.skill)){
        await loadSkills().catch(()=>{})
        if(session!==selected||aborted)return
      }
      // R-16. Keep the stream and draft revision paired with the server cursor.
      if(data.seq < ledger.getCursor().headSeq || data.through < through)return
      state=keepFiles(data,state)
      if(state.executor||state.agent)preferredAgent=state.executor||state.agent
      if(data.toolSchemas)schemas=data.toolSchemas
      if(data.history.length){
        const ordered=ledger.applySnapshot(data.history.map(entry=>({
          seq:entry.seq,sendKey:entry.item?.kind==='accepted'?entry.item.request:null,item:entry.item,raw:entry
        })),{startedAt:fetchMeta.startedAt,authoritative:false,headEventSeq:data.seq})
        const known=new Set(ordered.filter(r=>r.status==='accepted'&&r.seq!=null).map(r=>r.seq))
        for(const entry of data.history){
          if(entry.seq<=through||!known.has(entry.seq))continue
          events.push(entry)
          renderEvent(entry,replay)
          const item=entry.item
          if(item.kind==='steerDelivered'&&item.request)localSteers.delete(item.request)
          else if(item.kind==='steerNotDelivered'&&item.request&&localSteers.delete(item.request)&&!replay){
            returnedMine.push(item)
          }
        }
      }
      through=Math.max(through,data.through)
      if(data.history.some(entry=>entry.item.kind==='memorySaved'||entry.item.kind==='memoryProposed')){
        void refreshMemoryCache(true)
      }
      if(through>=data.seq)break
      data=null
    }
    if(!dirty&&!sending&&!conflict&&!saving&&readVersion===version){
      if(returnedMine.length>0&&!input.value){
        const returnedText=returnedMine.map(x=>x.text).filter(Boolean).join('\n\n')
        if(state.draft===returnedText){
          input.value=state.draft
          version=state.draftVersion
          resize()
        }else if(returnedText){
          // R-16: Another window already owns state.draft; restore locally without overwriting it.
          input.value=returnedText
          dirty=true
          edits++
          resize()
        }
      }else{
        if(input.value!==state.draft){ input.value=state.draft;resize() }
        version=state.draftVersion
      }
    }
    if(returnedMine.length>0)toast('未送达的插话已退回草稿')
    render()
    const change=[session,state.title,state.busy,state.pending,state.draftVersion,state.project,state.readOnly,state.archived,state.pinned].join('/')
    if(listed!==change){
      await list()
      listed=change
    }
  })().finally(()=>{refreshing=null;schedule()})
  return refreshing
}
async function fresh(initial){await refreshing;await sync(initial)}
async function flush(){
  clearTimeout(saveTimer)
  if(saving)await saving
  if(!dirty||conflict||pending||aborted||spacePaused())return
  const initialSession=session,turn=fileTurn
  await ensureSession()
  if(aborted||turn!==fileTurn||(initialSession&&session!==initialSession))return
  if(saving)return saving
  const saveTarget=session,before=edits,copy=input.value
  saving=call('draft',{session:saveTarget,version,text:copy}).then(data=>{
    if(aborted||session!==saveTarget)return
    version=data.draftVersion
    if(edits===before)dirty=false
    actions()
    guard(list)()
  }).catch(e=>{
    if(e.message==='STORAGE_PAUSED')spaceRefused()
    else if(!draftConflict(e))throw e
  }).finally(()=>{saving=null})
  await saving
}
function draftConflict(e){
  if(e.message!=='DRAFT_CHANGED')return false
  conflict=true
  alertBox(msg(e),'用当前输入更新草稿',async()=>{
    await fresh();version=state.draftVersion;conflict=false;await flush();hide()
  })
  actions()
  return true
}
function queueSave(){
  dirty=true
  edits++
  resize();actions()
  clearTimeout(saveTimer)
  if(!sending&&!pending&&!composing)saveTimer=setTimeout(guard(flush),280)
}
input.addEventListener('input',queueSave)
input.addEventListener('compositionstart',()=>{composing=true})
input.addEventListener('compositionend',()=>{composing=false;queueSave()})
input.addEventListener('compositioncancel',()=>{composing=false})
input.addEventListener('blur',()=>{composing=false})
input.addEventListener('keydown',event=>{
  if(suggestionKeys(event))return
  if(event.key!=='Enter'||event.isComposing||composing||event.keyCode===229||event.repeat)return
  const mod=apple?event.metaKey&&!event.ctrlKey:event.ctrlKey&&!event.metaKey
  if(sendShortcut==='mod-enter'){
    if(!mod||event.altKey)return
  }else if(event.shiftKey||event.altKey||((event.ctrlKey||event.metaKey)&&!mod)){
    return
  }
  event.preventDefault()
  if(!$('send').disabled&&(!state.busy||canSteerNow()))guard(send)()
})
function unsure(){
  if(pending?.request){
    ledger.reconcilePendingFailure(pending.request,'unsure')
    markPendingSendState(pending.request,'unsure')
  }
  alertBox('发送结果待核对。请先查询原请求。','核对原请求',lookup)
  actions()
}
async function lookup(){
  if(!pending)return
  const response=await call('lookup',{session,request:pending.request})
  if(response.state==='missing'){
    alertBox('原请求尚未受理。作废此编号后才可重新发送。','作废原请求',async()=>{
      if(!pending)return
      await fresh()
      await call('void',{...pending,text:pending.text??state.draft})
      await lookup()
    })
    return
  }
  await settled(response)
}
async function settled(result){
  if(!pending||pending.request!==result.request)return
  const matched=pending
  pending=null
  // R-13. A direct receipt and a lookup of this exact request consume the same choice.
  if(result.state==='accepted'&&matched.skill)pick(null)
  if(result.state==='accepted'&&matched.continuePlanSeq!=null)setContinuePlan(null)
  if(result.state==='voided'){
    ledger.reconcilePendingFailure(matched.request,'voided')
    removePendingSend(matched.request)
  }
  hide()
  await fresh()
  if(result.state==='accepted' && !dirty && input.value===matched.text){
    input.value=state.draft
    resize()
  }
  version=state.draftVersion
  if(dirty)await flush()
  actions()
}
async function send(){
  const steeringMode=canSteerNow()
  if(sending||presenting||opening||starting||pending||conflict||spacePaused()||!state||(state.busy&&!steeringMode)||steerQueueFull()||adding.length||!input.value.trim()&&!draftFiles().length||imageRefused()||aborted||composing)return
  sending=true
  hide();actions()
  let delegatedToModelPicker=false
  let steerReqId=null
  try{
    if(steeringMode){
      await flush()
      await fresh()
      if(dirty||conflict||version!==state.draftVersion||input.value!==state.draft){
        if(!conflict)alertBox('草稿已变化，请核对后再发。')
        return
      }
      if(!canSteerNow()){
        alertBox('任务状态已变化，草稿已保留，请核对后再发。')
        return
      }
      pinned=true
      steerReqId=id()
      const steerPayload={session,task:state.task,request:steerReqId,draftVersion:version,
        revision:state.revision,text:input.value,
        attachments:draftFiles().length?draftFiles().map(f=>f.id):null}
      localSteers.add(steerReqId)
      await call('steer',steerPayload)
      await fresh()
      if(!dirty&&input.value===steerPayload.text){
        input.value=state.draft
        resize()
      }
      version=state.draftVersion
      if(dirty)await flush()
      return
    }
    // A new conversation starts on the saved default, so it has to exist before asking for a model.
    if(!session)await ensureSession()
    if(aborted)return
    if(!state.model||state.external&&!state.authorized){
      delegatedToModelPicker=true
      sending=false
      actions()
      await present('model')
      return
    }
    await flush()
    await fresh()
    if(dirty||conflict||state.busy||version!==state.draftVersion||input.value!==state.draft){
      if(!conflict)alertBox('草稿已变化，请核对后再发。')
      return
    }
    pinned=true
    const exec=activeAgentId()
    const writeMode=exec!=='liupei'&&!isLocalAgent(exec)&&!!state.canWrite&&!skill
    const carry=continuePlanSeq!=null&&exec==='longe'&&!writeMode&&!skill&&state.bound?continuePlanSeq:null
    pending={session,request:id(),expected:state.seq,draftVersion:version,revision:state.revision,
      model:state.model,text:input.value,write:writeMode,
      skill:skill?{id:skill.id,digest:skill.digest,catalog:catalog.catalog}:null,method:null,
      attachments:draftFiles().length?draftFiles().map(f=>f.id):null,
      executor:exec,methodOptions:methodOptionsPayload(),
      ...(carry!=null?{continuePlanSeq:carry}:{})}
    const sendKey=pending.request
    renderPendingSend(sendKey,pending.text,draftFiles())
    await settled(await call('submit',pending))
  } catch(e){
    if(steerReqId)localSteers.delete(steerReqId)
    const attemptedKey=pending?.request
    if(pending){
      try{ if(!await call('pending',{session}))pending=null }catch{}
    }
    if(pending)unsure()
    else{
      if(attemptedKey){
        ledger.reconcilePendingFailure(attemptedKey,e?.message||'refused')
        removePendingSend(attemptedKey)
      }
      if(e?.message==='STORAGE_PAUSED')spaceRefused()
      else if(e?.message==='STALE'&&skill){
        await loadSkills(true)
        alertBox(skill?msg(e):'技能目录已更新，请重新选择技能。草稿已保留。')
      }
      else if(e?.message==='FOLDER'){
        alertBox(msg(e),'重新选择项目文件夹',()=>present('project'))
      }
      else alertBox(msg(e))
    }
  } finally{
    sending=false
    actions()
    if(!delegatedToModelPicker){
      if(dirty&&!pending&&!conflict&&!aborted)await flush()
      if(queuedOpen&&!opening&&!starting&&!presenting&&!pending&&!conflict&&!dirty&&!aborted){
        const replay=queuedOpen
        queuedOpen=null
        await workspaceAction(replay)
      }else if(!aborted)takeFocus()
    }
  }
}
// R-23. These run when a read or a send has finished. By then someone may be typing in the Host's
// terminal, so this page takes the keyboard only if it has it already or the Host agrees.
const hasKeyboard=()=>document.hasFocus()||!Longe.focus
function takeFocus(){
  if(hasKeyboard())input.focus({preventScroll:true})
  else Longe.focus()
}
async function present(view,material,targetTask){
  if(sending||aborted||presenting)return
  presenting=view
  actions()
  try{
    await flush()
    if(conflict||pending||aborted)return
    await ensureSession()
    const selected=session
    const anchorEl=view==='model'?$('model'):view==='access'?$('permissions'):null
    const answer=await Longe.present(view,selected,targetTask??state?.task,material,
      anchorEl?anchorEl.getBoundingClientRect().toJSON():undefined)
    // The host's view has closed. Reading its result takes a moment, and the rail is live again.
    applying=true
    if(!session||session!==selected||aborted)return
    if((view==='project'||view==='materials')&&answer){staleFiles();sideVersion=''}
    await fresh()
    if(session!==selected||aborted)return
    if(view==='review'&&answer)pinned=true
  }finally{
    presenting=null
    applying=false
    actions()
    if(queuedOpen&&!opening&&!starting&&!aborted){
      const replay=queuedOpen
      queuedOpen=null
      await workspaceAction(replay)
    }
  }
}
function closeTransientOverlays(force=false){
  composing=false
  stopPress=null
  ctxInstrOpen=false
  cancelAskTimer()
  clearBurstEffects()
  resetDragDrop()
  closeSuggestions()
  closeContextPanel()
  const menu=$('menu')
  if(menu?.matches(':popover-open'))menu.hidePopover()
  if($('organizer')?.open)$('organizer').close()
  if($('termCard')?.open)$('termCard').close()
  if($('memoryDialog')?.open)$('memoryDialog').close()
  if($('viewer')?.open&&(force||viewerPhase!=='erasing'))$('viewer').close()
}
async function choose(next,{tutorial=false,exercise=false,projectSession,empty=false,incognito=false}={}){
  if(sending||opening||aborted||composing||(presenting&&!applying))return
  opening=true
  actions()
  try{
    await flush()
    if(dirty&&!spacePaused()||conflict||pending){
      if(pending)unsure()
      return
    }
    await creating
    await refreshing
    const target=next||id()
    let preview
    // R-53. Whoever the owner has just named, or the one who keeps the desk. The agent of the conversation that was
    // open here is not a choice for the next one. Longe's own two still carry over while Longe Agent keeps the desk.
    const seat=nextSeat||(steward==='longe'&&preferredAgent==='liupei'?preferredAgent:null)
    if(!next&&!empty)await call('create',{session:target,tutorial,exercise,projectSession,incognito,...(!tutorial&&seat?{agent:seat}:{})})
    if(next&&!empty){
      preview=await call('snapshot',{session:target,after:0})
    }
    clearTimeout(timer)
    // Reading other conversations stays possible. The unsaved text waits under its own conversation.
    if(dirty){
      if(input.value||session)unsaved.set(session||'',{text:input.value,version})
      dirty=false
    }
    session=empty?null:target
    if(empty)preferredAgent=steward
    nextSeat=null
    through=version=0
    listed=null
    input.value=''
    resetFiles()
    skill=null
    localSteers.clear()
    setContinuePlan(null)
    if(preview?.executor||preview?.agent)preferredAgent=preview.executor||preview.agent
    resetLiupeiOptions()
    closeTransientOverlays()
    sideVersion=''
    ledger.applySnapshot([],{reason:'reset'})
    $('record').replaceChildren()
    $('jump').replaceChildren()
    clearTrace()
    hide()
    pinned=true
    if(empty){
      blank()
      // Nothing polls an unsent page. Keep watching what still runs elsewhere.
      guard(list)()
    }else{
      await fresh(preview)
      pending=await call('pending',{session})
      if(pending)unsure()
      else if(exercise)await fill()
    }
    if(!pending)restoreUnsaved()
    takeFocus()
  } finally {
    opening=false
    actions()
    if(queuedOpen&&!starting&&!sending&&!presenting&&!pending&&!conflict&&!dirty&&!aborted){
      const replay=queuedOpen
      queuedOpen=null
      await workspaceAction(replay)
    }
  }
}
async function resumeWork() {
  const sessions=await list()
  const recent=sessions.find(s=>!s.broken&&!s.tutorial&&!s.archived)
  await choose(recent?.session,{empty:!recent})
}
async function fill(){
  if(input.value.trim()&&input.value!==prompt){
    alertBox('请先保留这份草稿。可以在新会话中开始练习。')
    return
  }
  input.value=prompt
  queueSave()
  await flush()
  await fresh()
}
click('backToWork',resumeWork)
// Only the host's bound port delivers navigation. It never authorizes a model, a file or a write.
window.addEventListener('longe:workspace',({detail:{selection,preferences,storage}})=>guard(async()=>{
  if(aborted)return
  if(storage)return applySpace(storage)
  if(preferences){
    if(preferences.theme)document.documentElement.dataset.theme=preferences.theme
    if(preferences.chrome!=null)document.documentElement.style.setProperty('--host-space',preferences.chrome+'px')
    if(preferences.chatWidth)document.documentElement.dataset.chatWidth=preferences.chatWidth==='wide'?'wide':'standard'
    if(preferences.sendShortcut){sendShortcut=preferences.sendShortcut==='mod-enter'?'mod-enter':'enter';syncSendHint()}
    if(preferences.steward&&preferences.steward!==steward)await list()
    return
  }
  await workspaceAction(selection)
})())
click('model',()=>present('model'))
click('clearSkill',()=>{pick(null);input.focus({preventScroll:true})})
click('clearPlanCarry',()=>{setContinuePlan(null);input.focus({preventScroll:true})})
click('closeTerm',()=>$('termCard').close())
click('latest',latest)
click('hideError',hide)
click('storageCheck',checkSpace)
click('storageCleanup',()=>Longe.storage('cleanup'))
click('storageDetails',()=>Longe.storage('details'))
click('storageHide',()=>{spaceDismissed=space?.status;renderSpace();input.focus({preventScroll:true})})
click('send',send)
async function stopTask(){hideToast();await call('stop',{session,task:state.task});await fresh()}
click('stop',stopTask)
async function compact(){
  if(!session||!state.hasTurns)throw Error('NO_SAVING')
  if(!await currentVersion())return
  const answer=await call('compress',{session,expected:state.seq})
  await fresh()
  toast('已整理上下文（'+answer.before+' → '+answer.after+' 字节），原记录已保留')
}
Longe.signal.addEventListener('abort',()=>{
  aborted=true
  for(const go of settling.splice(0))go()
  queuedOpen=null
  queuedStart=null
  listEpoch++
  spaceEpoch++
  resolveEpoch++
  clearTimeout(timer)
  clearTimeout(watching)
  clearTimeout(saveTimer)
  if(posRaf){cancelAnimationFrame(posRaf);posRaf=0}
  hideToast()
  closeTransientOverlays(true)
  openedColdReviews.clear()
  openedTurnChecks.clear()
  openedCalls.clear()
  localSteers.clear()
  catalog=skill=null
  setContinuePlan(null)
  preferredAgent='longe'
  resetLiupeiOptions()
  renderSkill()
  input.readOnly=true
  for(const b of document.querySelectorAll('button'))b.disabled=true
  if(state)$('phase').textContent='已停止 · 未保存的内容可以复制'
},{once:true})
async function boot(){
  opening=true
  actions()
  let recent
  try{
    recent=(await list()).find(s=>!s.broken&&!s.tutorial&&!s.archived)
  }finally{opening=false;actions()}
  if(queuedOpen){
    const replay=queuedOpen
    queuedOpen=null
    await workspaceAction(replay)
  }else if(Longe.startNew)await startSession()
  else if(recent)await choose(recent.session)
  else {blank();takeFocus()}
}
syncSendHint()
initControls()
Longe.ready()
if(!Longe.checking)guard(boot)()
