const $=id=>document.getElementById(id)
const input=$('input'),reading=$('reading')
const prompt='找出会议室规则里一处含糊的地方。按生效决议起草说明，注明决议编号。上一场 10:00 结束，时长固定且没有其他冲突。说明 09:59、10:00、10:09、10:10 各自能否开始下一场。'
const effortNames={off:'关闭',minimal:'极低',low:'低',medium:'中',high:'高',xhigh:'极高',max:'最高'}
let preferredModel=null
const phases={accepted:'已受理',running:'运行中',waiting:'等待你的决定',completed:'已完成',failed:'执行中断',
  stopped:'已终止',stopping:'正在停止',interrupted:'上次执行已中断',declined:'未采纳'}
const causes={SKILL_REVIEW_UNAVAILABLE:'请使用支持工具调用的 Longe Agent 模型，确认已授权并连接技能库。',
  SKILL_REVIEW_INCOMPLETE:'模型没有提交审查报告或改进草稿。请重新审查，或换一个支持工具调用的模型再试。',
  NO_TURN:'当前会话还没有已结束的轮次。',WORKSPACE:'项目与当前会话不一致，请在对应项目下新建会话。',BAD_INPUT:'请核对输入。',DRAFT_CHANGED:'另一个窗口已修改草稿，已保留当前输入。',BUSY:'会话正在执行任务。',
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
  IMAGE_DIMENSION_LIMIT:'图片尺寸超出当前模型的单边像素上限。请先裁剪/缩小图片后再添加，或切换至支持更高分辨率上限的模型。',
  ATTACHMENT_LIMIT:'超出上限。图片 20 MB，文本 256 KB，每条消息最多 10 个附件，合计 16 MB。',
  FOLDER:'项目文件夹已移动或改变。请重新选择文件夹后再发送。',
  WORKTREE_CLEANED:'原隔离工作树已清理。为避免误写父项目主目录，请选择重建隔离工作树或确认切换目录。',
  WORKTREE_REBUILD_FAILED:'未能从保留分支重建隔离工作树，请确认父项目和保留分支仍在。',
  TOOL_FAILED:'工具没有完成这次操作。',
  DECISION_FAILED:'本次决定未能完成，请核对原操作。',CANCELLED:'已停止本次请求。',
  MODEL_NOT_STARTED:'请求尚未发送。',MODEL_OUTCOME_UNKNOWN:'请求已发出，结果未知。',INTERRUPTED:'执行已中断。',SOURCE_SWITCH:'自动换来源',
  OVERFLOW_COMPACT_RETRY:'上下文超限，已本地压缩后重发一次。',
  STEP_LIMIT:'连续执行已达步数上限，请核对进展后再发新请求。',CANCELLATION_UNPROVEN:'停止请求已发出，缺少终止证据，状态待核对。',
  UNSUPPORTED:'当前模型暂不支持这项操作。',
  AGENT_AWAY:'这位 Agent 现在不在案头上。请先把它装上或启用，或者换一位。',AGENT_MISSING:'这台电脑上还没有找到它的程序。装好后再发，或者换一位 Agent。',
  AGENT_LOGIN:'它在这台电脑上还没有登录。请在终端里打开它登录一次，再回来发送。',AGENT_VERSION:'这台电脑上的版本不认识 Longe 用来保证它只看不写的参数，所以没有启动它。请先更新它，或者换一位 Agent。',
  AGENT_FAILED:'它这次没有做完，也没有留下答复。可以再发一次，或者换一位 Agent。',
  AGENT_SLOW:'它做了十五分钟还没有结束，已经停下。可以把事情拆小一点再交代。',
  MODEL_ERROR:'模型服务拒绝了这次请求。请另选模型，或在模型提供方里核对设置。',FORBIDDEN:'账户无权使用这个模型。请另选模型，或核对提供方账户。',
  MODEL:'这个模型当前不可用，请在输入框旁重新选择。',TIMEOUT:'等待模型服务超时，请稍后再试。',TRANSPORT:'连不上模型服务，请检查网络后再试。',
  STREAM_IDLE:'等待模型输出超时，已停下。请稍后再试，或在高级设置里调整流式静默阈值。',
  UNREACHABLE:'连不上这个地址，请核对「模型提供方」中的服务地址，或确认本机服务已启动。',
  QUOTA:'额度已用尽。请在「用量与额度」查看配额与恢复时间，或切换其他模型。',
  LOOP_REPEATED_CALL:'模型连续多次用同样的参数调用同一工具并得到同样的结果，已停下。可以换个说法、换模型，或直接点继续。',
  LOOP_REASONING:'模型在思考中反复逐字复读同一段话，已停下。可以重试，或换一个模型。',
  LOOP_TOOL_INPUT:'模型生成的工具参数陷入重复循环，已停下。可以换个说法、换模型，或直接点继续。',
  REDIRECT:'模型服务要求跳转到其他地址，已拒绝。请核对提供方地址。',UNEXPECTED_ROUTE:'返回结果的模型与所选不符，已停止。',
  INVALID_TOOL_ARGUMENTS:'模型给出的工具参数有误，没有执行。请重试或另选模型。',DUPLICATE_CALL:'模型重复提交了同一个工具请求，已停止。',
  LEAKED_TOOL_CALL:'模型将工具调用以正文形式输出，未执行。请重试或另选模型。',
  ANNOUNCED_NOT_DONE:'模型说接下来要继续处理，但这一步没有动手。',
  REVOKED:'原有授权已变更或撤回，请重新确认模型和材料后再发送。',CREDENTIAL_CHANGED:'密钥已变更，原授权已撤回。请重新选择模型。',
  KEYCHAIN:'无法读取设备安全存储里的密钥。请解锁后再试。',NO_KEYCHAIN:'当前设备没有可用的安全存储。',
  BAD_CREDENTIAL:'保存的密钥格式有误，请在模型提供方里重新保存。',
  SAME_ORIGIN:'所选复核模型与作者同源，请先在受信确认页明确勾选确认。',
  CROSS_PROJECT:'不能把不同项目的会话放进同一个会话组。请先移出冲突项目会话，或单独建组。',
  DUPLICATE_NAME:'已存在同名标签（忽略大小写），请换一个名称。',
  CAPTURE_TOO_LARGE:'单条内容超过 64 KiB 上限，已拒绝收进拾页笔记，未做截断。',
  CONFIRM_REQUIRED:'收进笔记需先在受信确认框中确认。',
  WIRING_MISSING:'工作台与拾页笔记尚未接线，请在确认框中点击「接上并收进」。',
  WIRING_RECONFIRM:'收进笔记接线需要重新确认，请在确认框中确认。',
  PROVIDER_STOPPED:'拾页后台程序暂不可用，请到应用管理检查或重试。',
  PROVIDER_FAILED:'拾页笔记未能完成答复，请重试。',
  PAYLOAD_TOO_LARGE:'单条写入内容超过 64 KiB 上限，未提交。',
  PENDING_LIMIT_EXCEEDED:'单轮待决差异卡已达 10 张上限，请先处理已有差异卡。',
  DELETE_FORBIDDEN:'本接口仅支持修改和新增，禁止删除条目。',
  DIGEST_MISMATCH:'原条目已发生变化，原差异卡已作废，请让 Agent 重读后再提议。',
  CONTENT_MISMATCH:'落盘内容与所接受的文本不一致，已按失败处理，请核对最新内容。',
  OUTCOME_UNKNOWN:'写入结果不明（工作进程中断或超时），未自动重试，请核对最新摘要。',
  STEER_QUEUE_FULL:'排队的插话最多 4 条，合计不能超过一份草稿。请等送达后再发。',
  STEER_WAITING_PLAN:'当前正在等待你确认计划，请先在受信确认页处理计划或填写修改意见，不作为插话排队。',
  STEER_WAITING_DECISION:'当前正在等待你的决定，请先完成当前确认后再发送。'}
const noteLabels={accepted:'你',steerAccepted:'补充消息',answer:'Longe Agent',plan:'拟定计划',declined:'未采纳',published:'已发布',
  review:'文档提案',access:'访问模式',approvedPlan:'已接受计划',revisePlan:'修改计划的意见',answered:'访谈已确认',retry:'等待重试',failed:'执行中断',attemptFailed:'已中断的片段',
  interrupt:'上次执行已中断',stopped:'已终止',route:'模型',revoke:'授权',summary:'历史摘录',receipt:'发布回执',
  covenant:'约定卡',covenantAccepted:'已接受约定卡',covenantReturned:'退回约定卡的意见',
  projectPlanReview:'计划契约草案',projectPlanAccepted:'已接受计划契约',reviseProjectPlan:'修改计划的意见',
  projectPlanAmendReview:'计划契约修订草案',projectPlanAmended:'已批准契约修订',reviseProjectPlanAmend:'修改契约修订的意见',
  memorySaved:'个人记忆',memoryProposed:'建议记住',memoryNotice:'记忆提示',
  calendarReminderProposed:'日历提醒提议',workOrder:'宿主打回一次',skillProposed:'技能草稿',skillReviewed:'本机技能审查报告',
  resourceWriteGrant:'外部写入授权',resourceWriteRevoked:'已撤回外部写入授权',resourceWriteProposed:'外部写入差异卡'}
const stepLabels={accepted:'任务与来源',workOrder:'宿主打回一次',steerAccepted:'插话已排队',steerDelivered:'插话已送达',steerNotDelivered:'插话未送达',answer:'答复',plan:'拟定计划',approvedPlan:'接受计划',revisePlan:'继续修改计划',question:'提问',answered:'回答',access:'访问模式',erased:'删除附件内容',actionReview:'等待批准',actionApproved:'已批准操作',actionDenied:'已拒绝操作',declined:'未采纳',published:'已发布',
  route:'切换模型',revoke:'已撤回授权',running:'开始任务',modelIntent:'准备模型请求',dispatch:'发出请求',settled:'用量',
  tool:'工具请求',toolStarted:'开始读取',modelInterrupted:'请求已中断',review:'文档提案',confirmed:'已记录文档决定',toolResult:'材料来源',toolInterrupted:'读取已中断',approved:'已批准',intent:'准备写入',
  issuing:'提交文档',receipt:'发布回执',unknown:'结果待核对',expired:'授权到期',notExecuted:'未执行',grant:'授权范围',
  covenant:'约定卡',covenantAccepted:'接受约定卡',covenantReturned:'退回约定卡',coldRead:'冷读',liupei:'装盘快照',
  projectPlanReview:'拟定计划契约',projectPlanAccepted:'接受计划契约',reviseProjectPlan:'修改计划契约',
  projectPlanAmendReview:'提议修订计划契约',projectPlanAmended:'批准契约修订',reviseProjectPlanAmend:'修改契约修订',
  commandScope:'命令写入范围',commandBackground:'后台命令',commandEnd:'后台命令结果',
  workspaceDiff:'工作区真实改动对账',hostVerifyResult:'宿主独立复验',deviationAttribution:'偏离人工归因',
  coldReviewIntent:'独立冷复核请求',coldReviewRead:'冷复核外发读取',coldReviewResult:'独立冷复核结果',coldReviewFailed:'独立冷复核中断',coldReviewTriage:'冷复核消项',
  normsCheckupIntent:'规范冷体检请求',normsCheckupResult:'规范冷体检结果',normsCheckupFailed:'规范冷体检中断',
  memorySaved:'个人记忆直存',memoryProposed:'提交建议记住',memoryNotice:'记忆水位提示',
  calendarReminderProposed:'提议日历提醒',skillProposed:'提议导入技能',skillReviewed:'本机技能审查报告',
  pinned_memory_snapshot:'置顶记忆快照',memory_recall_snapshot:'动态召回快照',
  resourceWriteGrant:'授予外部写入提议权',resourceWriteRevoked:'撤回外部写入授权',resourceWriteProposed:'提交外部写入差异卡',
  resourceWriteAccepted:'用户接受外部写入',resourceWriteApplied:'外部写入已落盘',resourceWriteRejected:'用户拒绝外部写入',
  resourceWriteVoided:'外部写入差异卡已作废',resourceWriteUnknown:'外部写入结果不明',resourceWriteReconciled:'外部写入核对最新摘要'}
const id=()=>Array.from(crypto.getRandomValues(new Uint8Array(16)),x=>x.toString(16).padStart(2,'0')).join('')
const msg=e=>['IMAGE_DIMENSION_LIMIT','SKILL_REVIEW_INCOMPLETE'].includes(e?.message)&&typeof e.detail==='string'&&e.detail?e.detail:
  causes[e?.message||e]||'无法确认结果。请保留当前输入，在应用管理中核对。'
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
let pending,presenting,applying=false,sending=false,opening=false,saving,refreshing,saveTimer,timer,pinned=true,pinForced=false,snapshotChangedLayout=false
let continuePlanSeq=null
// D-109, R-16 (#278). Track steering request IDs originated in this window so draft return
// never overwrites another window's unsent draft.
const localSteers=new Set()
// S-97 cards require the normal submission receipts and cannot travel in a D-109 steer.
const materialCards=[]
const canSteerNow=()=>!!state?.busy&&!materialCards.length&&!!state?.canSteer&&!state.orphan&&!state.readOnly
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
  // S-97. A stopped provider owns this button until the cards are sent or removed.
  const reopen=$('send').classList.contains('reopen')
  const shortcut=sendShortcut==='mod-enter'?(apple?'⌘ Enter':'Ctrl+Enter'):'Enter'
  if(canSteerNow()){
    const limit=state.steerQueueLimit||4
    $('send').title=materialCards.length?'材料要等这次任务结束后再发送，也可以先移除材料卡':steerQueueFull()
      ?'插话排队已满（'+(state.steerQueuedCount||0)+'/'+limit+'），等待下一步送达'
      :'补发插话，下一步生效 ('+shortcut+')'
    $('send').setAttribute('aria-label',reopen?'打开灯下并发送':'补发插话')
  }else{
    $('send').title='发送消息 ('+shortcut+')'
    $('send').setAttribute('aria-label',reopen?'打开灯下并发送':'发送消息')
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
const nearBottom=()=>reading.scrollHeight-reading.scrollTop-reading.clientHeight<36
function syncScrollPin(){
  if(pinForced||!reading.clientHeight)return
  // #147: scroll events fire asynchronously after scrollTop changes; sync before mutating or auto-scrolling.
  if(pinned&&!nearBottom()){
    pinned=false
    $('latest').hidden=false
  }
}
function pinToBottom(){pinned=true;pinForced=true}
function latest(){
  pinForced=false
  reading.scrollTop=reading.scrollHeight
  pinned=true
  $('latest').hidden=true
}
reading.addEventListener('scroll',()=>{
  if(!posRaf)posRaf=requestAnimationFrame(()=>{posRaf=0;updatePosition()})
  pinned=nearBottom()
  if(!pinned)pinForced=false
  $('latest').hidden=pinned
},{passive:true})
// S-91..94. The group bar and composer can shrink the reading area without
// appending a new message. Preserve a reader's position unless already at the end.
new ResizeObserver(()=>{
  if(!reading.clientHeight)return
  if(pinned)latest()
  else $('latest').hidden=reading.scrollHeight-reading.clientHeight-reading.scrollTop<36
}).observe(reading)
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
      if(unsaved.get(target)===kept){unsaved.delete(target);reportDraftState()}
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
// R-103. A page may have unsaved inputs in more than one conversation after storage paused.
// A later incognito session must neither expose its own text nor hide those earlier edits.
let reportedUnsaved=false
function reportDraftState(){
  const unsavedInput=unsaved.size>0||(dirty&&!state?.memory?.incognito&&!!input.value)
  if(unsavedInput!==reportedUnsaved){
    reportedUnsaved=unsavedInput
    Longe.draft?.setDirty?.(unsavedInput)
  }
  return unsavedInput
}
function actions(){
  reportDraftState()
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
  $('send').disabled=locked||selectingAgent||materialCards.some(c=>c.invalid||c.changed)||spacePaused()||!!pending||conflict||(!input.value.trim()&&!draftFiles().length)||!!adding.length||imageRefused()||oversizeImages().length>0||state.orphan||state.readOnly||steerQueueFull()||steering&&materialCards.length>0
  syncSendHint()
  $('model').disabled=locked||spacePaused()||state.readOnly||state.busy||!!pending
  $('clearSkill').disabled=locked||state.readOnly||state.busy||!!pending
  for(const b of document.querySelectorAll('.reviewStart,.reviewImprove'))b.disabled=!reviewAllowed()||!!reviewLocked()
  if($('clearPlanCarry'))$('clearPlanCarry').disabled=locked||state.readOnly||state.busy||!!pending
  if($('clearPendingOrg'))$('clearPendingOrg').disabled=locked||spacePaused()||state.readOnly||state.busy||!!pending
  if($('pendingOrgEdit'))$('pendingOrgEdit').disabled=locked||spacePaused()||state.readOnly||state.busy||!!pending
  if($('clearResource'))$('clearResource').disabled=locked||state.readOnly||!!pending
  if($('clearResourceWrite'))$('clearResourceWrite').disabled=locked||state.readOnly||!!pending
  if($('rwOpenPending'))$('rwOpenPending').disabled=locked||state.readOnly||!!pending
  for(const b of document.querySelectorAll('.rwOpenBtn'))b.disabled=locked||state.readOnly||!!pending
  $('confirm').disabled=locked||!!pending
  $('agent').disabled=locked||state.readOnly||state.busy||!!pending
  $('permissions').disabled=isLocalAgent(activeAgentId())||locked||spacePaused()||state.readOnly||!!pending
  $('add').disabled=$('chooseProject').disabled=locked||spacePaused()||state.readOnly||!!pending
  $('contextRing').disabled=locked||!!pending
  if($('continueBtn'))$('continueBtn').disabled=locked||spacePaused()||!!pending||conflict||!!adding.length||imageRefused()||state.orphan||state.readOnly||!!state.busy
  renderAnnouncedContinue()
  const queued=steering?(state.steerQueuedCount||0):0
  $('draft').textContent=state.readOnly?'只读':conflict?'草稿有冲突':state.memory?.incognito?'':dirty?'草稿待保存':
    queued>0&&!input.value&&!draftFiles().length?'已排队 '+queued+'/'+(state.steerQueueLimit||4)+' 条插话':
    input.value||draftFiles().length?'草稿已保存':''
}
function updatePlaceholder(){
  if(!state)return
  const first=!state.hasTurns
  if(canSteerNow()){
    const limit=state.steerQueueLimit||4
    input.placeholder=materialCards.length?'材料要等这次任务结束后再发送，也可以先移除材料卡':steerQueueFull()
      ?'插话排队已满（'+(state.steerQueuedCount||0)+'/'+limit+'），等待下一步送达'
      :'任务进行中，可补发一句话，下一步生效'
  }
  else if(skill)input.placeholder=skillHints[skill.id]||'使用「'+skill.label+'」描述你的需求，/ 切换技能，@ 文件或对话'
  else if(activeAgentId()==='liupei')input.placeholder=state?.bound?'用白话交代一件事，做完会先自己量、再换人挑错':'用白话交代一件事，六辔 Agent 先请你确认约定卡，再只读取证'
  else if(isLocalAgent(activeAgentId()))input.placeholder='交代一件事，'+activeAgent().label+' 只看不写，改法会写给你'
  else input.placeholder=first?'描述你想要完成的任务，/ 调用技能或指令，@ 文件或对话':'发消息，/ 调用技能或指令，@ 文件或对话'
}
function render(){
  if(!snapshotChangedLayout)syncScrollPin()
  snapshotChangedLayout=false
  const s=state
  const has=!!s.hasTurns
  const first=!has
  $('title').textContent=s.title
  $('title').title=s.title
  $('project').textContent=s.archived?'已归档':s.bound?projectTitle(s):activeAgent().label
  $('projectLabel').textContent=projectTitle(s)
  $('entry').hidden=false
  const jobs=$('backgroundJobs')
  jobs.hidden=!s.hasBackground||!s.busy
  jobs.textContent=s.backgroundCount?'后台命令 · '+s.backgroundCount+' 条运行中':'查看后台命令'
  jobs.onclick=()=>present('background')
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
  renderGroupBar()
  renderPendingOrgChip()
  if(typeof syncTaskBoardHeader==='function'){
    syncTaskBoardHeader()
    if($('taskBoardDialog')?.open)tbRefresh(true)
  }
  renderResourceChip()
  renderResourceWriteChip()
  if(first&&!s.tutorial&&!s.readOnly&&!catalog)loadSkills().then(()=>{if(!aborted)renderSkillSuggestions()}).catch(()=>{})
  $('intro').hidden=$('scope').hidden=has||!!pending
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
  renderAnnouncedContinue()
  renderResourceWriteCards()
  const rwCards=s.resourceWrite?.cards||[]
  const rwPending=rwCards.filter(c=>c.status==='pending')
  const rwUnknown=rwCards.filter(c=>c.status==='outcome_unknown')
  const rwBar=$('rwPendingBar'),rwText=$('rwPendingText'),rwBtn=$('rwOpenPending')
  if(rwBar&&rwText&&rwBtn){
    if(rwPending.length){
      rwBar.hidden=false
      rwBar.dataset.state='pending'
      rwText.textContent=`有 ${rwPending.length} 张外部写入差异卡待你确认（仅你点击接受后才落盘）`
      rwBtn.textContent='核对差异卡'
      rwBtn.onclick=guard(()=>present('resourceWriteReview',rwPending[0].cardId))
    }else if(rwUnknown.length){
      rwBar.hidden=false
      rwBar.dataset.state='outcome_unknown'
      rwText.textContent=`有 ${rwUnknown.length} 张外部写入结果不明（系统未自动重试，请核对最新摘要）`
      rwBtn.textContent='核对最新摘要'
      rwBtn.onclick=guard(()=>present('resourceWriteReview',rwUnknown[0].cardId))
    }else{
      rwBar.hidden=true
      rwBtn.onclick=null
    }
  }
  $('wait').hidden=!label
  $('reason').textContent=reason||''
  $('confirm').textContent=label||''
  $('confirm').onclick=taskAction?guard(taskAction):null
  actions()
  renderMode()
  syncMemoryHeader()
  if(typeof syncCollabHeader==='function')syncCollabHeader()
  if(pinned)latest()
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
  const {sessions,model,locals,steward:keeper,orgRevision,organizationBroken,tags,groups,reconciledDetachments}=await call('list',{})
  if(aborted)return directory
  // The caller acts on the answer it asked for. The page only ever moves on to a newer one.
  if(epoch<listShown)return sessions
  listShown=epoch
  directory=sessions
  orgState={orgRevision:orgRevision??0,organizationBroken:!!organizationBroken,tags:tags||[],groups:groups||[]}
  if(Array.isArray(reconciledDetachments)&&reconciledDetachments.length){
    toast(reconciledDetachments.map(d=>'已将跨项目会话移出「'+(d.groupName||'会话组')+'」，原有标签已保留').join('；'),null,null,4800)
  }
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
  renderGroupBar()
  renderPendingOrgChip()
  if(typeof syncTaskBoardHeader==='function'){
    syncTaskBoardHeader()
    tbRefresh(true) // The header badge must also move while the board is closed.
  }
  // A task left running in another conversation still reports its progress to the rail.
  clearTimeout(watching)
  if(!aborted&&sessions.some(r=>r.busy&&r.session!==session))watching=setTimeout(()=>list().catch(()=>{}),2000)
  return sessions
}
let closingFlush=false
async function ensureSession(closing=false) {
  if(closing)closingFlush=true
  if(creating)return creating
  if(session)return
  creating=(async()=>{
    const target=id(),before=edits
    const initialDraft=dirty&&!state?.memory?.incognito&&!spacePaused()?input.value:undefined
    const receipt=await call('create',{session:target,agent:preferredAgent,initialDraft})
    session=target
    if(initialDraft!==undefined&&Number.isSafeInteger(receipt.draftVersion)){
      version=receipt.draftVersion
      if(edits===before)dirty=false
      actions()
    }
    // A-192. Share the creation slot on rapid close (even when debounce started create first),
    // without waiting for an extra snapshot round-trip.
    if(closing||closingFlush)schedule()
    else await fresh()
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
      if(data.history.some(entry=>entry.item.skill?.provider)){
        const rows=await libraryRows(true).catch(()=>null)
        if(session!==selected||aborted)return
        libraryHistory=rows
      }
      // R-16. Keep the stream and draft revision paired with the server cursor.
      if(data.seq < ledger.getCursor().headSeq || data.through < through)return
      state=keepFiles(data,state)
      if(state.executor||state.agent)preferredAgent=state.executor||state.agent
      if(data.toolSchemas)schemas=data.toolSchemas
      if(data.history.length){
        syncScrollPin()
        const ordered=ledger.applySnapshot(data.history.map(entry=>({
          seq:entry.seq,sendKey:entry.item?.kind==='accepted'?entry.item.request:null,item:entry.item,raw:entry
        })),{startedAt:fetchMeta.startedAt,authoritative:false,headEventSeq:data.seq})
        const known=new Set(ordered.filter(r=>r.status==='accepted'&&r.seq!=null).map(r=>r.seq))
        for(const entry of data.history){
          if(entry.seq<=through||!known.has(entry.seq))continue
          snapshotChangedLayout=true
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
      // S-17. A draft that arrives without typing can resize the transcript; measure before it does.
      const place=text=>{
        if(!snapshotChangedLayout)syncScrollPin()
        input.value=text
        resize()
        snapshotChangedLayout=true
      }
      const returnedText=input.value?'':returnedMine.map(x=>x.text).filter(Boolean).join('\n\n')
      if(returnedText&&state.draft!==returnedText){
        // R-16: Another window already owns state.draft; restore locally without overwriting it.
        place(returnedText)
        dirty=true
        edits++
      }else{
        if(input.value!==state.draft)place(state.draft)
        version=state.draftVersion
      }
    }
    if(returnedMine.length>0)toast('未送达的插话已退回草稿')
    render()
    if(materialCards.length&&!sending)await refreshMaterials()
    const change=[session,state.title,state.busy,state.pending,state.draftVersion,state.project,state.readOnly,state.archived,state.pinned].join('/')
    if(listed!==change){
      await list()
      listed=change
    }
  })().finally(()=>{refreshing=null;schedule()})
  return refreshing
}
async function fresh(initial){await refreshing;await sync(initial)}
async function flush(forSend=false,closing=false){
  clearTimeout(saveTimer)
  if(saving)await saving
  // D-127: incognito sessions never persist unsent drafts to disk unless explicitly sending.
  if(!forSend&&state?.memory?.incognito)return
  if(!dirty||conflict||pending||aborted||spacePaused())return
  const initialSession=session,turn=fileTurn
  await ensureSession(closing)
  if(aborted||turn!==fileTurn||(initialSession&&session!==initialSession)||!dirty||conflict||pending||spacePaused())return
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
  scheduleSave()
}
function scheduleSave(){
  clearTimeout(saveTimer)
  if(!sending&&!pending&&!composing&&!selectingAgent)saveTimer=setTimeout(guard(flush),280)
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
  if(result.state==='accepted'){
    clearGeneratedUiStatus()
  }
  if(result.state==='accepted'&&matched.cards){
    materialCards.length=0
    drawMaterials()
  }
  if(result.state==='accepted'&&matched.skill)pick(null)
  if(result.state==='accepted'&&matched.continuePlanSeq!=null)setContinuePlan(null)
  if(result.state==='accepted'&&(result.promotedGroupId||result.groupAttachSkipped))listed=null
  if(result.state==='accepted'&&result.groupAttachSkipped){
    const reason={
      GROUP_GONE:'原会话组已拆散，未自动加入分组',
      LIMIT:'原会话组已满 50 条上限，未自动加入分组',
      CROSS_PROJECT:'当前项目与原会话组不一致，未自动加入分组',
      READ_ONLY:'组织目录当前只读，未自动加入分组',
      STORAGE_PAUSED:'存储暂停期间未同步分组'
    }[result.groupAttachSkipped]||'组织目录暂未同步，可稍后手动加入分组'
    toast('消息已发送；'+reason,null,null,4800)
  }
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
// S-97. Only Host-delivered wiring requests reach this handler. Keep previews in
// this document, outside draft autosave, sessionStorage and the message ledger.
const materialStatus=card=>call('materialCard',{session,caller:card.caller,pointer:card.pointer})
function drawMaterials(){
  const rail=$('materialCards')
  rail.replaceChildren()
  for(const card of materialCards){
    const row=node('section',null,'materialCard')
    const remove=button('移除',()=>{
      if(sending||pending)return
      materialCards.splice(materialCards.indexOf(card),1)
      drawMaterials()
    })
    const {name,publisher}=card.status
    const level=card.sensitivity==='public'?'公开':card.sensitivity==='confidential'?'受限':'最高密级'
    const title=node('strong',card.label)
    title.title=card.pointer
    row.append(remove,title,node('small',name+' · 发布者 '+publisher+' · '+[...card.text].length+' 字 · '+level))
    if(card.invalid)row.append(node('p','应用或接线已变更，请移除后重新交来。','warning'))
    else if(level!=='公开')row.append(node('p','发送后，这段会话将无法使用信任级别较低的模型。','warning'))
    row.append(node('blockquote',card.text))
    if(card.guide)row.append(node('p','读书指引 · '+card.guide))
    if(card.changed){
      const before=row.querySelector('blockquote')
      before.before(node('strong','交来的原文'))
      row.append(node('strong','灯下当前原文'),node('blockquote',card.changed),button('使用当前原文',()=>{
        if(sending||pending)return
        card.text=card.changed
        delete card.changed
        drawMaterials()
      },'outline'))
    }
    rail.append(row)
  }
  updatePlaceholder()
  const reopen=materialCards.some(c=>!c.invalid&&c.status.stopped)
  $('send').classList.toggle('reopen',reopen)
  $('send').setAttribute('aria-label',reopen?'打开灯下并发送':'发送消息')
  $('reopenLabel').hidden=!reopen
  actions()
}
async function refreshMaterials(){
  let dirtyCards=false
  for(const card of [...materialCards]){
    if(card.invalid)continue
    try{
      const status=await materialStatus(card)
      card.invalid=status.binding!==card.status.binding
      dirtyCards||=card.invalid||status.stopped!==card.status.stopped
      card.status=status
    }catch(e){
      if(!['REVOKED','BAD_INPUT'].includes(e.message))throw e
      card.invalid=true
      dirtyCards=true
    }
  }
  if(dirtyCards)drawMaterials()
}
async function offerMaterial(offer,meta){
  const refuse=reason=>({accepted:false,reason})
  if(!offer||typeof offer.pointer!=='string'||typeof offer.label!=='string'||!offer.label.trim()||
     typeof offer.text!=='string'||!offer.text.trim()||[...offer.text].length>1500||
     (offer.guide!=null&&(typeof offer.guide!=='string'||[...offer.guide].length>500))||
     (offer.question!=null&&(typeof offer.question!=='string'||offer.question.length>32000)))return refuse('BAD_INPUT')
  // S-97. The first offer often opens this page itself, so it arrives while a conversation is still loading.
  // Wait for that to settle, but answer well before the Host stops listening.
  const until=Date.now()+5000
  try{
    for(;;){
      while(unsettled()&&!aborted&&Date.now()<until)await new Promise(go=>setTimeout(go,50))
      if(materialCards.length>=5||unsettled()||pending||aborted)return refuse('BUSY')
      await ensureSession()
      const card={caller:meta.callerIdentity,pointer:offer.pointer,label:offer.label,text:offer.text,
        sensitivity:typeof offer.sensitivity==='string'?offer.sensitivity:'secret',guide:offer.guide}
      const selected=session
      card.status=await materialStatus(card)
      if(selected!==session||unsettled()){
        if(aborted||Date.now()>=until)return refuse('BUSY')
        continue
      }
      if(pending||materialCards.length>=5)return refuse('BUSY')
      materialCards.push(card)
      if(!input.value&&!dirty&&!conflict&&!pending&&!state.readOnly&&offer.question){
        input.value=offer.question
        queueSave()
      }
      drawMaterials()
      return {accepted:true}
    }
  }catch(e){return refuse(e.message==='BAD_INPUT'?'BAD_INPUT':'UNAVAILABLE')}
}
async function readyMaterials(){
  await refreshMaterials()
  if(materialCards.some(c=>c.invalid||c.changed))throw new Error('REVOKED')
  const stopped=materialCards.find(c=>c.status.stopped)
  if(stopped){
    Longe.openProvider(stopped.status.key)
    const until=Date.now()+30000
    while(!aborted&&Date.now()<until){
      await new Promise(resolve=>setTimeout(resolve,250))
      await refreshMaterials()
      if(materialCards.some(c=>c.invalid))throw new Error('REVOKED')
      if(materialCards.every(c=>!c.status.stopped))return
    }
    throw new Error('PROVIDER_STOPPED')
  }
}
function latestAnnouncedTurn(){
  if(!state||!session||state.readOnly||state.archived||state.busy||state.orphan||state.pending||pending||sending)return null
  const last=traceModel.turns.at(-1)
  if(!last||last.phase!=='completed')return null
  const check=(state.turnChecks||[]).find(c=>c.task===last.id&&c.announcedNotDone)
  if(check)return check
  const ans=events.findLast(e=>e.item.kind==='answer'&&e.item.task===last.id)
  if(ans?.item.code==='ANNOUNCED_NOT_DONE')return {task:last.id,announcedAction:ans.item.announcedAction||null}
  return null
}
function renderAnnouncedContinue(){
  const bar=$('announcedContinue')
  if(!bar)return
  const hit=latestAnnouncedTurn()
  const focused=!hit&&document.hasFocus()&&bar.contains(document.activeElement)
  bar.hidden=!hit
  if(focused)input.focus({preventScroll:true})
  if(!hit)return
  const text=announcedNotDoneText(hit.announcedAction)
  if($('announcedContinueText').textContent!==text)$('announcedContinueText').textContent=text
}
async function continueAnnounced(){
  // R-2, #277 Tier A. Clicking "继续" submits an ordinary user request; never auto-sends.
  if(!latestAnnouncedTurn()||sending||presenting||opening||starting||pending||conflict||spacePaused()||aborted||composing)return
  if(draftFiles().length||materialCards.length||(input.value.trim()&&input.value.trim()!=='继续')){
    alertBox('输入框里已有草稿或材料，请先发送或清空后再点「继续」。')
    return
  }
  if(input.value!=='继续'){
    input.value='继续'
    dirty=true
    edits++
    resize()
    actions()
  }
  await send()
}
async function send({skillReview=null,expectedText,owner}={}){
  const steeringMode=canSteerNow()
  if(selectingAgent||sending||presenting||opening||starting||pending||conflict||spacePaused()||!state||(state.busy&&!steeringMode)||steerQueueFull()||steeringMode&&materialCards.length||adding.length||!input.value.trim()&&!draftFiles().length||imageRefused()||oversizeImages().length>0||aborted||composing)return
  sending=true
  hide();actions()
  let delegatedToModelPicker=false
  let steerReqId=null
  try{
    if(steeringMode){
      await flush(true)
      await fresh()
      if(dirty||conflict||version!==state.draftVersion||input.value!==state.draft){
        if(!conflict)alertBox('草稿已变化，请核对后再发。')
        return
      }
      if(!canSteerNow()){
        alertBox('任务状态已变化，草稿已保留，请核对后再发。')
        return
      }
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
    // A new conversation starts on the saved default, so wait for creation and its first snapshot before checking model.
    if(!session||creating)await ensureSession()
    if(aborted)return
    if(state.worktreeCleaned){
      await flush()
      if(!aborted&&!dirty&&!conflict)alertBox(msg('WORKTREE_CLEANED'),'选择继续方式',()=>present('worktree'))
      return
    }
    if(!state.model||state.external&&!state.authorized){
      delegatedToModelPicker=true
      sending=false
      actions()
      await present('model')
      return
    }
    await flush(true)
    await fresh()
    if(dirty||conflict||state.busy||version!==state.draftVersion||input.value!==state.draft){
      if(!conflict)alertBox('草稿已变化，请核对后再发。')
      return
    }
    if(materialCards.length)await readyMaterials()
    pinToBottom()
    const exec=activeAgentId()
    if(skillReview&&(owner!==session||expectedText!==input.value||!reviewAllowed()||skill||continuePlanSeq!=null||materialCards.length||draftFiles().length)){
      alertBox('会话或草稿已变化，没有发起审查。请核对输入后再试。')
      return
    }
    const writeMode=!skillReview&&exec!=='liupei'&&!isLocalAgent(exec)&&!!state.canWrite&&(!skill||!!skill.library)
    const carry=continuePlanSeq!=null&&exec==='longe'&&!writeMode&&!skill&&state.bound?continuePlanSeq:null
    pending={session,cards:materialCards.length?materialCards.map(({caller,pointer,status,text,guide,sensitivity})=>
      ({caller,pointer,binding:status.binding,text,guide,sensitivity})):undefined,request:id(),expected:state.seq,draftVersion:version,revision:state.revision,
      model:state.model,text:input.value,write:writeMode,...(skillReview?{skillReview}:{}),
      skill:skill?{id:skill.id,digest:skill.digest,catalog:skill.catalog||catalog.catalog,
        ...(skill.library?{library:skill.library}:{})}:null,method:null,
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
        // Skills A-32. Never leave a refused one-click request as an ordinary send. Do
        // not clear a user's later edit or a request whose receipt is still outstanding.
        if(skillReview&&owner===session&&!aborted&&!dirty&&!conflict&&input.value===expectedText){
          input.value=''
          queueSave()
        }
      }
      if(e?.message==='MATERIAL_CHANGED'&&typeof e.detail==='string'){
        const split=e.detail.indexOf(':')
        const card=materialCards[Number(e.detail.slice(0,split))]
        if(card)card.changed=e.detail.slice(split+1)
        drawMaterials()
        alertBox('原文有变化，请核对两份内容后再发送。')
      }
      else if(e?.message==='PROVIDER_STOPPED')alertBox('灯下未能打开。草稿和材料卡已保留，请重试。')
      else if(e?.message==='WATERMARK_EXCEEDED')alertBox('当前模型不能接收这个密级的材料，请换用信任级别更高的模型。')
      else if(e?.message==='STORAGE_PAUSED')spaceRefused()
      else if(e?.message==='STALE'&&skill){
        if(skill.library){pick(null);forgetLibrary()}
        else await loadSkills(true)
        alertBox(skill?msg(e):'技能目录已更新，请重新选择技能。草稿已保留。')
      }
      else if(e?.message==='WORKTREE_CLEANED'){
        alertBox(msg(e),'选择继续方式',()=>present('worktree'))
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
    if(view==='project'&&answer&&typeof answer==='object'){
      if(answer.detached)toast('已绑定新项目；会话已自动移出「'+(answer.detachedFromGroupName||'会话组')+'」，原有标签已保留',null,null,4800)
      else if(answer.organizationSyncPending)toast('已绑定新项目；会话组将在下次刷新时同步',null,null,4200)
    }
    if(view==='review'&&answer)pinToBottom()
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
  if($('collabDialog')?.open)$('collabDialog').close()
  if($('viewer')?.open&&(force||viewerPhase!=='erasing'))$('viewer').close()
}
async function choose(next,{tutorial=false,exercise=false,projectSession,empty=false,incognito=false}={}){
  if(sending||opening||aborted||composing||(presenting&&!applying))return
  opening=true
  actions()
  try{
    await flush()
    if(dirty&&!spacePaused()&&!state?.memory?.incognito||conflict||pending){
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
    // R-16. A poll that started while the preview was on its way may be for this same conversation. Its late answer
    // would move the cursor past history the cleared view has yet to draw, and the conversation would stay blank.
    clearTimeout(timer)
    await refreshing
    clearTimeout(timer)
    // Reading other conversations stays possible. The unsaved text waits under its own conversation.
    if(dirty){
      if(!state?.memory?.incognito&&(input.value||session))unsaved.set(session||'',{text:input.value,version})
      dirty=false
    }
    if(state?.memory?.incognito&&session!==target){
      materialCards.length=0
      drawMaterials()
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
    clearGeneratedUi()
    $('record').replaceChildren()
    $('jump').replaceChildren()
    clearTrace()
    hide()
    pinToBottom()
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
// D-27. The rail shows what was archived as soon as the list is read, and the next click may already be on its way.
// Whoever has just read the list passes it on. Reading it once more would leave a moment in which that click is taken
// and then overruled by the conversation chosen here.
async function resumeWork(rows) {
  const sessions=rows||await list()
  // A new conversation was asked for meanwhile and is about to open.
  if(starting)return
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
click('backToWork',()=>resumeWork())
let cancelPendingFocus=null
function cancelFocusWait(){cancelPendingFocus?.();cancelPendingFocus=null}
window.addEventListener('pointerdown',cancelFocusWait,true)
window.addEventListener('keydown',cancelFocusWait,true)
window.addEventListener('blur',cancelFocusWait)
function focusComposerIfOwned(){
  cancelFocusWait()
  if(aborted||document.querySelector('dialog[open],:popover-open'))return
  if(document.hasFocus()){input.focus({preventScroll:true});return}
  const onFocus=()=>{
    cancelFocusWait()
    if(!aborted&&document.hasFocus()&&!document.querySelector('dialog[open],:popover-open'))input.focus({preventScroll:true})
  }
  const stop=setTimeout(cancelFocusWait,1000)
  cancelPendingFocus=()=>{
    clearTimeout(stop)
    window.removeEventListener('focus',onFocus)
  }
  window.addEventListener('focus',onFocus,{once:true})
}
// Only the host's bound port delivers navigation. It never authorizes a model, a file or a write.
window.addEventListener('longe:workspace',({detail:{selection,preferences,storage}})=>guard(async()=>{
  if(aborted)return
  if(storage)return applySpace(storage)
  if(preferences){
    if(preferences.theme)document.documentElement.dataset.theme=preferences.theme
    if(preferences.chrome!=null)document.documentElement.style.setProperty('--host-space',preferences.chrome+'px')
    if(preferences.sidebar!=null)setHostSidebar(preferences.sidebar)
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
click('clearPendingOrg',clearPendingOrg)
click('pendingOrgEdit',()=>{if(session)return openTagDialog([session],{pending:true})})
click('closeTerm',()=>$('termCard').close())
click('latest',latest)
// S-17. Recheck the rail when it reappears after inspecting a trace.
new ResizeObserver(()=>updatePosition(true)).observe($('jump'))
$('jump').addEventListener('focusout',event=>{
  if(!event.currentTarget.contains(event.relatedTarget))updatePosition(true)
})
click('hideError',hide)
click('storageCheck',checkSpace)
click('storageCleanup',()=>Longe.storage('cleanup'))
click('storageDetails',()=>Longe.storage('details'))
click('storageHide',()=>{spaceDismissed=space?.status;renderSpace();input.focus({preventScroll:true})})
click('send',send)
click('continueBtn',continueAnnounced)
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
  if(typeof tbPollTimer!=='undefined')clearInterval(tbPollTimer)
  if(posRaf){cancelAnimationFrame(posRaf);posRaf=0}
  if(linkedPulseTimer){clearTimeout(linkedPulseTimer);linkedPulseTimer=0}
  hideToast()
  cancelFocusWait()
  closeTransientOverlays(true)
  openedColdReviews.clear()
  openedTurnChecks.clear()
  openedCalls.clear()
  localSteers.clear()
  catalog=skill=libraryHistory=null
  forgetLibrary()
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
bindTaskBoard()
if(!Longe.checking)Longe.provide({'ai.longe.workbench.ask@1':{offer:offerMaterial}})
// D-127, R-103. Flush any pending composer draft before page close (bounded by shell).
Longe.draft?.onFlush(async()=>{
  closingFlush=true
  try{
    if(dirty&&!state?.memory?.incognito&&!conflict&&!pending&&!aborted&&!spacePaused()){
      try{
        const before=edits
        await flush(false,true)
        // One more write if the user typed again while the previous revision was in flight.
        if(dirty&&before!==edits)await flush(false,true)
      }catch(e){if(e?.message==='STORAGE_PAUSED')spaceRefused()}
    }
    // A-190. A pending send or a conflict prevents autosaving, not editing the next message.
    if(reportDraftState())return {saved:false,hasUnsaved:true,reason:spacePaused()?'STORAGE_PAUSED':aborted?'OFFLINE':'UNAVAILABLE'}
    return {saved:true,hasUnsaved:false,reason:null}
  }finally{closingFlush=false}
})
Longe.ready()
if(!Longe.checking)guard(boot)()
