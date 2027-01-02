import { showFile } from './files.js'

// W03, W06, W07, W09, D-40. Trusted controls live in the Host document. The sandbox can
// request a view by name, never supply its wording, checkboxes, credential or decision.
import { backdropClose, closePopup, entry, icon, iconButton, node, picker, toggle } from './controls.js'
import { centre, choose } from './models.js'
const sessions=new WeakMap()
const accessOptions=[
  {id:'plan',label:'计划模式',icon:'plan',description:'只读分析和制定计划，不修改文件、不运行命令。'},
  {id:'ask',label:'默认权限',icon:'shield',description:'查找和读取直接放行，写文件和运行命令由你批准。'},
  {id:'acceptEdits',label:'允许编辑',icon:'edit',description:'项目内读写文件直接放行，运行命令由你批准。'},
  {id:'full',label:'完全访问',icon:'alert',danger:true,description:'常规操作直接放行，可访问项目外文件并运行命令。'}
]
const accessNames=Object.fromEntries(accessOptions.map(o=>[o.id,o.label]))
const errors={
  STALE:'内容或权限已变化。请关闭后重新核对。', BUSY:'当前任务尚未结束。请先停止任务。',
  READ_ONLY:'当前会话只读，无法更改访问权限。',
  NO_ROUTE:'请核对目的地并明确确认外发范围。',
  DENIED:'当前应用或材料没有这项授权。', BAD_PATH:'请选择本人拥有的普通目录和文件，不能包含链接或上级路径。',
  BAD_INPUT:'请核对选项和填写的内容。', STORAGE:'无法安全读取或保存。请检查路径、文件与可用空间。',
  CHANGED:'文件已经改变。请重新选择并审阅。', NOT_TEXT:'只支持有效的 UTF-8 文本文件。',
  LIMIT:'材料过大。请减少文件或缩短内容。', WORKSPACE:'一个会话只关联一个项目。请新建会话后选择其他项目。',
  RESULT_UNKNOWN:'写入结果待核对。请按原操作号检查，切勿重新写入。', NO_EDITOR:'请先安装并启用文档编辑。',
  CAPACITY:'所选内容超出模型的可用容量。请减少交接内容，或核对模型连接。',
  MODEL:'请先选择可用模型。', KEYCHAIN:'无法使用设备的安全存储。',
  NO_KEYCHAIN:'当前设备没有可用的安全存储。', NO_CREDENTIAL:'请在设备上保存凭据。',
  BAD_CREDENTIAL:'请核对输入，不能含空格或换行。',
  EXPIRED:'本次预览已过期。请重新提议。', OFFLINE:'与宿主失去连接。请先核对已保存的结果。',
  FOLDER:'项目文件夹已移动或改变，请重新选择。',
  WORKTREE_CLEANED:'原隔离工作树已清理。请从保留分支重建隔离工作树，或确认切换到父项目当前目录。',
  WORKTREE_REBUILD_FAILED:'未能从保留分支重建隔离工作树，请确认父项目和保留分支仍在。',
  STORAGE_PAUSED:'本机存储空间不足，已暂停新的写入。请释放空间后重新检查。',
  UNSUPPORTED:'当前服务暂不支持所选模型或操作。', UNAVAILABLE:'此设备暂不支持系统选择器。可以手动填写路径。',
  AUTH:'凭据验证失败。', FORBIDDEN:'账户无权使用此服务或模型。',
  INSTRUCTIONS_LIMIT:'说明文件总量超过授权范围。',
  SUSPENDED:'这个提供方已停用。请先启用，或另选模型。', NO_SOURCE:'这条智能路由现在没有可用的来源。请核对来源，或另选模型。',
  SETTINGS:'设置未保存，请按提示修改。', RATE_LIMIT:'服务限流，请稍后再试。', SERVER:'模型服务暂不可用。',
  TIMEOUT:'连接超时。', TRANSPORT:'无法连接到服务。', REDIRECT:'服务要求跳转到其他地址，已拒绝。', MODEL_ERROR:'服务拒绝了这次请求。',
  STREAM_IDLE:'等待模型输出超时，已停下。', UNREACHABLE:'连不上这个地址，请核对提供方设置或本机服务。',
  QUOTA:'额度已用尽，请在「用量与额度」查看恢复时间。',
  LOOP_REPEATED_CALL:'模型连续多次用相同参数调用同一工具并得到相同结果，已停下。',
  LOOP_REASONING:'模型在思考中反复逐字复读同一段话，已停下。',
  LOOP_TOOL_INPUT:'模型生成的工具参数陷入重复循环，已停下。',
  REVOKED:'提供方或凭据已变更，原有授权已撤回。请重新核对。', CREDENTIAL_CHANGED:'凭据已变更，请重新核对模型与外发范围。',
  POPUP_BLOCKED:'系统阻止了打开新窗口。你可以继续在当前窗口审阅。',
  SAME_ORIGIN:'所选复核模型与作者同源（同模型或同家族），请先明确勾选确认同源复核。',
  NO_TURN:'没有可供核对的轮次或规范文件。',
  AGENT_AWAY:'这位 Agent 现在不在案头上，请先把它装上或启用。',
  PROVIDER_STOPPED:'提供该资料的应用页面尚未打开。请先在案头或应用管理中打开它的页面，再重试。',
  WIRING_MISSING:'尚未接线或接线已作废。请先在应用管理中确认与该应用的接线。',
  WIRING_RECONFIRM:'这条接线需要重新确认。请先在应用管理中处理。',
  SILENT_FULL_ACCESS_DENIED:'禁止静默赋予完全访问权限，请明确勾选确认后再保存。',
  PREAUTH_REQUIRED:'请先在受信看板设置中预授权模型目的地与访问权限。',
  WIRING_ENDED:'授权或应用版本在读取期间已变化，结果未交付。',
  PAYLOAD_TOO_LARGE:'单条写入内容超过 64 KiB 上限，未提交。',
  PENDING_LIMIT_EXCEEDED:'单轮待决差异卡已达 10 张上限，请先处理已有差异卡。',
  DELETE_FORBIDDEN:'本接口仅支持修改和新增，禁止删除条目。',
  DIGEST_MISMATCH:'原条目在提出差异后已被修改，本次差异卡已作废。请让 Agent 重新读取后再提议。',
  CONTENT_MISMATCH:'落盘内容与你接受的文本不一致，已按失败处理，请核对最新内容。',
  OUTCOME_UNKNOWN:'写入结果不明（工作进程中断或超时）。系统不会自动重试，请点击「核对最新摘要」查看实际状态。',
  NO_CHANGE:'改后标题与正文与原文完全一致，无需写入。',
  RECEIPT_SPENT:'本次写入回执已使用，不能重复落盘。',
  NOT_FOUND:'未找到对应的条目或差异卡。',
  LEAD_EXECUTOR_UNSUPPORTED:'协调模式只能使用 Longe 对话模型，不能直接使用本机 Agent 或其他执行者。请切换模型后再发送。',
  LEGION_RUN_TARGET_CONFLICT:'此行动已有其他工作树或目标不明的验收回执。请换一个行动标识。',
  UNSAFE_ENDPOINT_URL:'请填写本机的回环地址，不要附带凭据、查询参数或片段。',
  CONFLICT:'目标状态冲突，请刷新后重试。'
}
export const explain=e=>errors[e?.code||e]||'这次操作未能确认。请关闭后检查会话记录。'
function group(...children){
  const row=node('div',null,'ownerRow')
  row.append(...children)
  return row
}
function info(label,text) {
  const box=node('div',null,'ownerItem')
  box.append(node('span',label),node('strong',text))
  return box
}
function details(title,...content) {
  const box=node('details')
  box.append(node('summary',title),...content)
  return box
}
function field(label,placeholder='',type='text'){
  const box=node('label',label,'ownerField')
  const item=entry(label,{placeholder,type:type==='textarea'?'text':type,rows:type==='textarea'?4:0})
  box.append(item)
  return {box,item}
}
function time(value){return new Date(value).toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit'})}
function facts(sources) {
  return sources.map(source=>info(source.name,source.digest))
}

// S-41. What changes comes first, the two full texts stay one click away. This only helps the owner
// read. The decision is bound to the exact content, so nothing shown here is ever sent back.
const sides={'-':['删','gone','del'],'+':['加','came','ins']}
const unseen=/^[\s\p{Cc}\p{Cf}]*$/u
// Enough of a sentence on either side of a change. Never cut a character in half, nor a number: D-36 is not D-3.
const LEAD=20
function start(text,n=LEAD){
  const cut=text.slice(0,n).replace(/[\ud800-\udbff]$/,'')
  return /^[\w.-]/.test(text.slice(cut.length))&&cut.replace(/[\w.-]+$/,'')||cut
}
function end(text){
  const cut=text.slice(-LEAD).replace(/^[\udc00-\udfff]/,'')
  return /[\w.-]$/.test(text.slice(0,-cut.length))&&cut.replace(/^[\w.-]+/,'')||cut
}
/** Parts take turns: text that stays, text that changes. A line that changes as a whole starts with ''. */
function changeLine({mark,parts},lineNumber=''){
  const [name,cls,tag]=sides[mark]||[]
  const line=node('div',null,'changeLine '+(cls||'')),text=node('span')
  line.dataset.line=lineNumber
  function stays(part,more){
    if(!name)return [part.length>LEAD*5?start(part,LEAD*5)+'…':part.trimEnd()]
    if(part.length<=LEAD*(more?3:2))return [part]
    const head=start(part),tail=more?end(part):'',rest=part.slice(head.length,part.length-tail.length)
    const fold=node('button','…没改的 '+[...rest].length+' 字…','changeFold')
    fold.type='button'
    fold.setAttribute('aria-expanded','false')
    fold.onclick=()=>{
      fold.replaceWith(rest)
      text.tabIndex=-1
      text.focus({preventScroll:true})
    }
    return [head,fold,tail]
  }
  function changes(part){
    const whole=parts.length===2&&!parts[0],hidden=unseen.test(part)
    const label=!hidden?part:whole&&/^\r?$/.test(part)?'空行':/^ +$/.test(part)?'空格':'看不见的字符'
    return whole?[hidden?node('small',label):label]:part?[node(tag,label,hidden?'unseen':'')]:[]
  }
  text.append(...parts.flatMap((part,i)=>i%2?changes(part):stays(part,i+1<parts.length)))
  line.append(...name?[node('b',name)]:[],text)
  return line
}
function changeStat(change){
  if(!change)return null
  if(!change.spots.length)return node('span','没有变化，写入后与原文相同','changeStat same')
  const badge=node('span',null,'changeStat')
  badge.append(
    node('span','加 '+change.added+' 行',change.added?'statAdd':'statZero'),
    '，',
    node('span','删 '+change.removed+' 行',change.removed?'statDel':'statZero')
  )
  return badge
}
function fileHeader({target,folder,detail,change}){
  const box=node('div',null,'changeMeta')
  const top=node('div',null,'changeMetaTop')
  const cleanFolder=folder?folder.replace(/[\\/]+$/,''):''
  const nested=cleanFolder&&(target.startsWith(cleanFolder+'/')||target.startsWith(cleanFolder+'\\'))
  top.append(node('strong',nested?target.slice(cleanFolder.length+1):target,'changeFileName'))
  const stat=changeStat(change)
  if(stat)top.append(stat)
  box.append(top)
  const sub=cleanFolder||(detail||'')
  if(sub){
    const base=node('span',sub,'changeFileBase')
    if(cleanFolder)base.title=cleanFolder
    box.append(base)
  }
  return box
}
function comparison({create,change},before,after,title){
  const panes=node('div',null,'ownerDiff')
  for(const [label,text,cls] of [!create&&['原文',before,'before'],
    [create?'拟新建的全文':title,after,'after']].filter(Boolean)){
    const box=node('section',null,cls)
    box.append(node('h3',label),node('pre',text))
    panes.append(box)
  }
  if(create)return [panes]
  const whole=details('完整的原文和新文',panes)
  if(!change.spots.length)return [whole]
  const partial=()=>{
    if(!change.hidden)return []
    const box=node('div',null,'changePartial'),open=node('button','打开完整的原文和新文','secondary')
    open.type='button'
    open.onclick=()=>{
      whole.open=true
      whole.scrollIntoView({block:'start'})
      whole.firstElementChild.focus({preventScroll:true})
    }
    box.append(icon('alert'),node('p','改动太长，这里没有列全，还有 '+change.hidden+' 行改动没有列出。'),open)
    return [box]
  }
  return [...partial(),...change.spots.map(({line,rows})=>{
    const box=node('section',null,'ownerChange')
    let n=line
    box.append(node('h3','原文第 '+line+' 行起'),...rows.map(row=>changeLine(row,row.mark==='+'?'':String(n++))))
    return box
  }),...partial(),whole]
}

export function dismissAuthority(owner){ sessions.get(owner)?.stop() }

/** One trusted view at a time. A view can name the next one, such as the picker opening the centre. */
export async function present(request) {
  const {owner,session,call,anchor,openModelsCentre}=request
  if(sessions.get(owner)?.open)return false
  // One controller across chained views (model -> models, access -> project), so a dismissal between two
  // of them still counts. It is open only while a view is on screen: a view closed during its first read
  // must not hold back the next request, even if that read never answers.
  let cancelled=false,activeStop=null
  const controller={open:true,stop(){
    if(cancelled)return
    cancelled=true
    const stop=activeStop
    activeStop=null
    stop?.()
  }}
  sessions.set(owner,controller)
  const current=()=>!cancelled&&sessions.get(owner)===controller
  const register=stop=>{
    if(stop&&!current())return stop()
    activeStop=stop||null
    controller.open=!!stop
  }
  try{
    let next={view:request.view}
    for(;;){
      const {view,focus}=next
      const result=view==='model'?await choose({call,explain,register,session,anchor,focus}):
        view==='models'?(openModelsCentre
          ? await openModelsCentre({call,explain,register,focus})
          : await centre({call,explain,register,focus})):
        view==='access'?await chooseAccess({call,explain,register,session,anchor,snapshot:request.snapshot}):
        view==='worktree'?await chooseWorktree({call,explain,register,session}):
        await show({...request,view,register})
      next=result?.view?result:null
      if(!next)return result
      if(!current())return false
    }
  }finally{
    if(sessions.get(owner)===controller)sessions.delete(owner)
  }
}

const githubActions={
  comment:'发表评论',reviewComment:'发表行内评审意见',submitReview:'提交评审',
  createIssue:'新建 Issue',setIssueState:'更改打开状态',addLabels:'添加标签',removeLabel:'移除标签'
}
const githubReviews={APPROVE:'批准',REQUEST_CHANGES:'要求修改',COMMENT:'只评论'}
// Host R-115. Shown outside the application's frame, in either kind of window, with everything that will be sent:
// a shortened body would have the owner approve words they never saw. Any way of leaving it counts as a refusal.
export function confirmGitHubWrite(ticket,signal=null){
  return new Promise(resolve=>{
    if(signal?.aborted){resolve(false);return}
    const input=ticket.input||{}
    const dialog=node('dialog',null,'spConfirmDialog ghConfirm')
    dialog.setAttribute('aria-label','确认发送到 GitHub')
    const list=node('dl')
    const row=(name,value,cls)=>{if(value!=null&&value!=='')list.append(node('dt',name),node('dd',String(value),cls))}
    row('执行账户',`${ticket.accountDisplayName}（ID ${ticket.accountSubject}）`)
    row('目标',ticket.targetLabel,'mono')
    row('动作',githubActions[ticket.action]||ticket.action)
    row('评审结论',input.reviewEvent&&(githubReviews[input.reviewEvent]||input.reviewEvent))
    row('改为',input.state&&({open:'打开',closed:'关闭'}[input.state]||input.state))
    row('标签',Array.isArray(input.labels)?input.labels.join('、'):input.label)
    row('标题',input.title)
    row('位置',input.path&&`${input.path}${input.line?` 第 ${input.line} 行`:''}${input.side?`（${input.side}）`:''}`,'mono')
    row('提交（headSha）',ticket.headSha,'mono')
    dialog.append(node('h3','确认发送到 GitHub'),node('p',ticket.summaryText||'请核对即将发往 GitHub 的操作。'),list)
    if(input.body){
      const body=node('pre',input.body,'ghConfirmBody')
      body.tabIndex=0
      body.setAttribute('role','region')
      body.setAttribute('aria-label','将要发送的全文')
      dialog.append(node('h4','正文全文'),body)
    }
    const foot=node('div',null,'spConfirmFoot')
    const cancel=node('button','取消','secondary'),send=node('button','确认发送','primary')
    cancel.type=send.type='button'
    foot.append(cancel,send)
    dialog.append(foot)
    let settled=false
    const finish=accepted=>{
      if(settled)return
      settled=true
      signal?.removeEventListener('abort',refuse)
      if(dialog.open)dialog.close()
      dialog.remove()
      resolve(accepted)
    }
    const refuse=()=>finish(false)
    cancel.onclick=refuse
    send.onclick=e=>{if(e.isTrusted)finish(true)}
    dialog.addEventListener('close',refuse)
    signal?.addEventListener('abort',refuse,{once:true})
    document.body.append(dialog)
    dialog.showModal()
    cancel.focus({preventScroll:true})
  })
}

// R-55 (#230). Explicit two-choice prompt before unarchived writes may run on a cleaned managed worktree.
// Never silently falls back to the parent repository directory (main).
function chooseWorktree({call,explain,register,session}){
  return new Promise(resolve=>{
    const dlg=node('dialog',null,'spConfirmDialog')
    const title='原隔离工作树已清理'
    dlg.setAttribute('aria-label',title)
    const h=node('h3',title)
    const status=node('p','正在核对保留的分支…','spCleanupStatus')
    status.setAttribute('role','status')
    const problem=node('p',null,'spCleanupStatus bad')
    problem.setAttribute('role','alert')
    problem.hidden=true
    const foot=node('div',null,'spConfirmFoot')
    const cancel=node('button','暂不决定','secondary')
    const switchBtn=node('button','确认切换到父项目当前目录','secondary')
    const rebuildBtn=node('button','从保留分支重建隔离工作树','primary')
    for(const b of [cancel,switchBtn,rebuildBtn])b.type='button'
    let settled=false,waiting=false
    const finish=val=>{
      if(settled)return
      settled=true
      register(null)
      if(dlg.open)dlg.close()
      dlg.remove()
      resolve(val)
    }
    const report=err=>{
      if(settled)return
      problem.textContent=explain(err)
      problem.hidden=false
    }
    const load=async()=>{
      const info=await call('worktreePreview',{session})
      if(settled)return
      status.textContent='重建后可以在分支「'+info.branch+'」继续。切换到父项目后，本会话可以直接修改 '+info.parentRoot+' 下的文件。'
      const run=async choice=>{
        if(waiting||settled)return
        waiting=true
        problem.hidden=true
        cancel.disabled=switchBtn.disabled=rebuildBtn.disabled=true
        dlg.setAttribute('aria-busy','true')
        const selected=choice==='parent'?switchBtn:rebuildBtn
        const label=selected.textContent
        selected.textContent=choice==='parent'?'正在切换…':'正在重建…'
        try{
          await call('worktreeChoice',{session,expected:info.seq,choice})
          finish(true)
        }catch(err){
          waiting=false
          selected.textContent=label
          dlg.removeAttribute('aria-busy')
          cancel.disabled=switchBtn.disabled=rebuildBtn.disabled=false
          report(err)
          selected.focus({preventScroll:true})
        }
      }
      rebuildBtn.onclick=()=>run('rebuild')
      switchBtn.onclick=()=>run('parent')
      foot.append(switchBtn,rebuildBtn)
      rebuildBtn.focus({preventScroll:true})
    }
    cancel.onclick=()=>{if(!waiting)finish(false)}
    foot.append(cancel)
    dlg.append(h,status,problem,foot)
    dlg.addEventListener('cancel',e=>{e.preventDefault();if(!waiting)finish(false)})
    dlg.addEventListener('click',e=>{if(e.target===dlg&&!waiting)finish(false)})
    document.body.append(dlg)
    dlg.showModal()
    register(()=>finish(false))
    load().catch(err=>{
      status.textContent='无法核对原工作树，已保留草稿。'
      report(err)
    })
  })
}

// D-40, R-22. Cindy-style 4-tier permission popover anchored to the composer trigger.
// The sandboxed workbench can only ask the Host to open this picker; every choice commits here.
function chooseAccess({call,explain,register,session,anchor,snapshot}){
  return new Promise(resolve=>{
    const dialog=node('dialog',null,'accessPicker')
    dialog.setAttribute('aria-label','访问权限')
    const problem=node('p',null,'apProblem')
    problem.setAttribute('role','alert')
    problem.hidden=true
    const list=node('div',null,'apList')
    list.setAttribute('role','listbox')
    list.setAttribute('aria-label','访问权限')
    list.tabIndex=-1
    const note=node('p',null,'apNote')
    note.hidden=true
    const foot=node('div',null,'apFoot')
    foot.hidden=true
    dialog.append(problem,list,note,foot)
    let phase='loading',state=null,rows=[],at=0 // 'loading' | 'ready' | 'saving' | 'closed'
    function close(value=false){
      if(phase==='closed')return
      phase='closed'
      removeEventListener('resize',place)
      closePopup()
      register(null)
      if(dialog.open)dialog.close()
      dialog.remove()
      resolve(value)
    }
    register(()=>close())
    dialog.oncancel=e=>{e.preventDefault();if(!closePopup(true))close()}
    dialog.addEventListener('close',()=>close(false))
    backdropClose(dialog,()=>close())
    document.body.append(dialog)
    dialog.showModal()
    function place(){
      if(phase==='closed'||!anchor)return
      const edge=10,gap=6,w=dialog.offsetWidth||320
      dialog.style.left=Math.max(edge,Math.min(innerWidth-w-edge,anchor.left))+'px'
      const above=anchor.top-gap-edge,below=innerHeight-anchor.bottom-gap-edge
      if(above>=220||above>=below){
        dialog.style.maxHeight=Math.min(420,Math.max(200,above))+'px'
        dialog.style.top='auto'
        dialog.style.bottom=Math.max(edge,innerHeight-anchor.top+gap)+'px'
      }else{
        dialog.style.maxHeight=Math.min(420,Math.max(200,below))+'px'
        dialog.style.top=Math.min(innerHeight-210,anchor.bottom+gap)+'px'
        dialog.style.bottom='auto'
      }
    }
    function mark(i,moveFocus=true){
      if(!rows.length)return
      rows[at]?.el.classList.remove('active')
      at=(i+rows.length)%rows.length
      rows[at].el.classList.add('active')
      list.setAttribute('aria-activedescendant',rows[at].el.id)
      if(moveFocus)rows[at].el.focus({preventScroll:true})
    }
    async function select(mode){
      if(phase!=='ready'||!state)return
      const current=state.access==='read'?'plan':(state.access||'ask')
      if(mode===current){close(true);return}
      phase='saving'
      problem.hidden=true
      dialog.setAttribute('aria-busy','true')
      try{
        await call('access',{session,expected:state.seq,mode})
        close(true)
      }catch(e){
        if(phase==='closed')return
        if(e.code==='STALE'){
          try{
            const refreshed=await snapshot()
            if(phase==='closed')return
            state=refreshed
            render()
          }catch{}
        }
        if(phase!=='closed'){
          problem.textContent=explain(e)
          problem.hidden=false
        }
      }finally{
        if(phase==='saving')phase='ready'
        dialog.removeAttribute('aria-busy')
      }
    }
    function render(){
      rows=[]
      list.replaceChildren()
      foot.replaceChildren()
      const current=state.access==='read'?'plan':(state.access||'ask')
      const locked=!state.access||!!state.readOnly
      if(locked){
        problem.textContent=explain(state.readOnly?'READ_ONLY':'DENIED')
        problem.hidden=false
      }
      if(!locked&&state.busy){
        note.textContent=state.pending==='action'
          ?'切换后立即生效，当前待审操作随之放行或拒绝。'
          :'切换后立即生效，后续操作按新权限执行。'
        note.hidden=false
      }else note.hidden=true
      for(const opt of accessOptions){
        const el=node('button',null,'apRow'+(opt.danger?' caution':''))
        el.type='button'
        el.id='ap-opt-'+opt.id
        el.setAttribute('role','option')
        el.dataset.mode=opt.id
        el.setAttribute('aria-selected',String(opt.id===current))
        el.disabled=locked
        const text=node('span',null,'apText')
        text.append(node('strong',opt.label),node('small',opt.description))
        el.append(icon(opt.icon),text,icon('check'))
        const item={el,opt}
        el.onpointermove=()=>{const i=rows.indexOf(item);if(i>=0&&i!==at&&!el.disabled){rows[at]?.el.classList.remove('active');at=i;el.classList.add('active');list.setAttribute('aria-activedescendant',el.id)}}
        el.onclick=e=>{if(e.isTrusted&&!el.disabled)select(opt.id)}
        rows.push(item)
        list.append(el)
      }
      if(state.bound&&!state.folder){
        const fix=node('button',null)
        fix.type='button'
        fix.append(icon('folder'),node('span','重新选择项目文件夹…'))
        fix.onclick=e=>{if(e.isTrusted)close({view:'project'})}
        foot.append(fix)
        foot.hidden=false
      }else foot.hidden=true
      place()
      const currentIndex=rows.findIndex(r=>r.opt.id===current)
      if(!locked)mark(currentIndex>=0?currentIndex:0,false)
      list.focus({preventScroll:true})
    }
    dialog.addEventListener('keydown',e=>{
      if(!e.isTrusted||!rows.length||rows.every(r=>r.el.disabled))return
      if(e.key==='ArrowDown'){e.preventDefault();mark(at+1,true)}
      else if(e.key==='ArrowUp'){e.preventDefault();mark(at-1,true)}
      else if(e.key==='Home'){e.preventDefault();mark(0,true)}
      else if(e.key==='End'){e.preventDefault();mark(rows.length-1,true)}
      else if((e.key==='Enter'||e.key===' ')&&document.activeElement===list){
        e.preventDefault()
        if(!rows[at].el.disabled)select(rows[at].opt.id)
      }
    })
    addEventListener('resize',place)
    list.append(node('p','正在读取…','uiEmpty'))
    place()
    snapshot().then(result=>{
      if(phase==='closed')return
      phase='ready'
      state=result
      render()
    }).catch(e=>{
      if(phase!=='closed'){phase='ready';list.replaceChildren();problem.textContent=explain(e);problem.hidden=false}
    })
  })
}

async function show({view,session,task,material,call,snapshot,service,pageName,onDetach,register}) {
  const dialog=node('dialog',null,'ownerSheet')
  dialog.setAttribute('aria-labelledby','authorityHeading')
  const heading=node('h2','正在核对…')
  heading.id='authorityHeading'
  heading.tabIndex=-1
  const context=node('small','Longe Host · '+pageName)
  const title=node('div',null,'ownerTitle')
  title.append(context,heading)
  const exit=iconButton('close','关闭',()=>finish(),'ownerClose')
  const barActions=node('div',null,'ownerBarActions')
  if(view==='review'&&typeof onDetach==='function'){
    const detachBtn=node('button',null,'secondary ownerDetach')
    detachBtn.type='button'
    detachBtn.append(icon('external'),node('span','独立窗口审阅'))
    detachBtn.onclick=e=>{
      if(!e.isTrusted)return
      run(async()=>{
        const ok=await onDetach()
        if(ok)finish(false)
        else throw {code:'POPUP_BLOCKED'}
      })
    }
    barActions.append(detachBtn)
  }
  barActions.append(exit)
  const bar=group(title,barActions)
  bar.classList.add('ownerBar')
  const body=node('div',null,'ownerBody')
  const footer=node('div',null,'ownerActions')
  const problem=node('p',null,'ownerProblem')
  problem.setAttribute('role','alert')
  problem.hidden=true
  dialog.append(bar,body,problem,footer)
  document.body.append(dialog)
  const syncScroll=()=>{
    dialog.dataset.scrollTop=body.scrollTop>2?'true':''
    dialog.dataset.scrollBottom=body.scrollTop+body.clientHeight<body.scrollHeight-2?'true':''
  }
  body.addEventListener('scroll',syncScroll,{passive:true})
  const resizeObserver=typeof ResizeObserver==='function'?new ResizeObserver(syncScroll):null
  resizeObserver?.observe(body)
  let waiting=false,reading=false,done,closed=false,stopExternal
  const result=new Promise(resolve=>{done=resolve})
  function finish(value=false){
    if(closed)return
    closed=true
    stopExternal?.()
    resizeObserver?.disconnect()
    closePopup()
    register?.(null)
    if(dialog.open)dialog.close()
    dialog.replaceChildren()
    dialog.remove()
    done(value)
  }
  register?.(()=>finish())
  exit.onclick=()=>finish()
  dialog.oncancel=e=>{e.preventDefault();if(e.target===dialog&&!closePopup(true))finish()}
  dialog.addEventListener('close',()=>finish(false))
  backdropClose(dialog,()=>finish())
  dialog.addEventListener('keydown',e=>{
    if(e.key==='Enter' && e.target.matches('[data-confirm]'))e.preventDefault()
  })
  dialog.showModal()
  // D-45. Approval dialogs keep initial focus on the close button; read-only previews focus the heading
  // so pointer clicks do not paint a stray ring on ×.
  const initialFocus=()=>(((view==='review'||view==='resourceWriteReview')?exit:heading).focus({preventScroll:true}))
  initialFocus()
  // S-10. The first read changes nothing and its page has no buttons yet. Only 「独立窗口审阅」 can be
  // clicked meanwhile. It must not wait: the new window reads for itself, and the browser lets a page
  // open a window only shortly after the click.
  async function run(action,first=false){
    if(waiting||closed)return
    if(first)reading=true
    else waiting=true
    problem.hidden=true
    dialog.setAttribute('aria-busy','true')
    try { await action() }
    catch(e){if(!closed){problem.textContent=explain(e);problem.hidden=false}}
    finally {
      if(first)reading=false
      else waiting=false
      if(!reading&&!waiting)dialog.removeAttribute('aria-busy')
    }
  }
  function button(text,action,cls='secondary',confirm=false){
    const b=node('button',text,cls)
    b.type='button'
    if(confirm)b.dataset.confirm='true'
    b.onclick=e=>{if(e.isTrusted)run(action)}
    return b
  }
  function page(label,rows,actions=[]){
    if(closed)return
    closePopup()
    heading.textContent=label
    body.replaceChildren(...rows.filter(Boolean))
    footer.replaceChildren(...actions.filter(Boolean))
    footer.hidden=!footer.childElementCount
    body.scrollTop=0
    syncScroll()
    requestAnimationFrame(syncScroll)
    initialFocus()
  }
  const resetViewClass=()=>dialog.classList.remove('ownerFile','ownerReview')
  const back=()=>{
    const b=node('button','取消','secondary')
    b.type='button'
    b.onclick=e=>{if(e.isTrusted)finish()}
    return b
  }
  const commit=(title,method,args,cls='primary')=>button(title,async()=>{
    const request = typeof args==='function' ? args() : args
    try {
      await call(method,request)
      finish(true)
    } catch (err) {
      // S-31 / R-7 / D-25: once a write reply is lost, forbid accidental re-submission in this sheet.
      const lostApproval = method === 'decide' && request?.approve === true && err?.code === 'OFFLINE' && err.status == null
      if (err?.code === 'RESULT_UNKNOWN' || lostApproval) {
        for (const b of footer.querySelectorAll('[data-confirm]')) b.disabled = true
        const hint = node('p', lostApproval
          ? '尚未收到批准回信。请关闭后核对原操作的状态，不要重复批准。'
          : '写入结果未知，请关闭后按原操作号核对，切勿换号或重试写入。', 'ownerWarning')
        body.prepend(hint)
      }
      throw err
    }
  },cls,true)
  // Workbench R-51, S-85. Content leaves its present destination here, so only the owner does this.
  async function agent(){
    resetViewClass()
    const id='agent:'+material
    const state=await snapshot()
    const data=await call('handoff',{session})
    const seat=data.seats?.find(s=>s.id===id)
    if(!seat)throw {code:'AGENT_AWAY'}
    page('交给 '+seat.label,[
      node('p','接下来这段会话由 '+seat.label+' 来做。它只看不写，改法会写给你。','ownerNote'),
      info('内容交给',seat.destination),
      info('一起交过去',data.history.length?'这段会话里你说过的话和已有的答复':'没有，这段会话还没开始'),
      info('它在哪里做',state.bound?'这个项目的文件夹里':'还没选项目，它在一个空文件夹里做'),
      // T-107. Longe keeps it from writing. It does not keep it from reading elsewhere.
      node('p','Longe 拦得住它改文件，拦不住它读这个文件夹以外的文件。它读到的也会交过去。','ownerNote'),
      !seat.ready&&node('p','这台电脑上还没有找到 '+seat.label+'。可以先交给它，装好之后才能发送。','ownerWarning')
    ],[back(),commit('交给 '+seat.label,'route',{session,expected:data.seq,model:id,external:true,references:[],all:data.history.length>0})])
  }
  // R-69 / S-103. The app may suggest a text selection. Only the Host owns the recipient,
  // immutable review step and per-run send. Response text never enters the conversation log.
  async function externalAgUi(){
    const state=await snapshot()
    if(state.tutorial||state.readOnly||state.archived)throw {code:'DENIED'}
    const text=field('本次交出的文字','输入或粘贴要交给外部 Agent 的文字','textarea')
    text.item.maxLength=32768
    text.item.value=typeof material==='string'?material:''
    const note=node('p','只交出下面的文字。会话记录、附件和项目文件留在本机。','ownerNote')
    const id=()=>crypto.randomUUID().replaceAll('-','')
    const recipient=ep=>[info('接收方',ep.name),info('服务地址',ep.endpointUrl)]
    const status=r=>r.remoteStopConfirmed?'远端已确认停止':({
      completed:'回答已完成',interrupt:'外部服务等待补充信息',denied:'未发送，请重新核对',
      stopped_local:'已停止本机接收，远端结果未知',timeout:'接收超时，远端结果未知',
      disconnected:'连接中断，远端结果未知',error:'未能核实完成结果'
    }[r.outcome]||'远端结果未知')
    async function choose(){
      const {endpoints,transcripts}=await call('externalAgUiList',{session})
      const available=endpoints.filter(ep=>ep.enabled&&!ep.revoked)
      if(!available.length)return registerEndpoint()
      const previous=transcripts.at(-1)
      page('交给外部 Agent',[
        note,text.box,
        ...available.map(ep=>group(button(ep.name,()=>review(ep)),button('撤回登记',async()=>{
          await call('externalAgUiRegister',{action:'revoke',id:ep.id})
          await choose()
        },'remove',true))),
        previous&&details('上一次回答 · '+previous.sourceName,info('状态',status(previous)),node('pre',previous.textContent))
      ],[back(),button('登记新服务',registerEndpoint)])
    }
    function registerEndpoint(){
      const name=field('服务名称','如：合同复核')
      const url=field('服务地址','本机 AG-UI 服务地址','url')
      page('登记外部 Agent',[
        node('p','只支持本机回环服务。登记在工作台关闭后失效。','ownerNote'),name.box,url.box,
        info('可用操作','接收 AG-UI 1.0 文字回答、停止本机接收'),
        node('p','不开放本机工具、文件或审批。暂不支持续答、断线恢复和远端停止。','ownerNote')
      ],[back(),button('登记服务',async()=>{
        const endpointUrl=url.item.value.trim()
        if(!name.item.value.trim()||!endpointUrl)throw {code:'BAD_INPUT'}
        await call('externalAgUiRegister',{action:'register',id:id(),name:name.item.value.trim(),endpointUrl,protocolVersion:'1.0',streaming:true})
        await choose()
      },'primary',true)])
    }
    function review(ep){
      const selectedText=text.item.value
      if(!selectedText.trim()){text.item.focus();throw {code:'BAD_INPUT'}}
      page('核对外发内容',[
        ...recipient(ep),info('可用操作','接收文字回答、停止本机接收'),note,node('pre',selectedText,'ownerCmd')
      ],[button('返回修改',choose),button('确认发送',async()=>{
        const digest=await crypto.subtle.digest('SHA-256',new TextEncoder().encode(selectedText))
        if(closed)return
        const runId=id()
        const confirmedTextSha256=Array.from(new Uint8Array(digest),n=>n.toString(16).padStart(2,'0')).join('')
        let stopping=false
        const stop=button('停止接收',async()=>{
          stopping=true
          stop.disabled=true
          const result=await call('externalAgUiStop',{session,runId})
          page('外部 Agent', [...recipient(ep),node('p',result.message)], [button('关闭',()=>finish())])
        })
        stopExternal=async()=>{
          if(stopping)return
          try{await call('externalAgUiStop',{session,runId})}catch{/* The page may already have lost its lease. */}
        }
        page('等待外部回答',[...recipient(ep),node('p','已发出请求。停止接收后，外部服务可能仍在运行。','ownerNote')],[stop])
        // Keep the stop button responsive while this request awaits SSE completion.
        void call('externalAgUiSend',{session,endpointId:ep.id,runId,selectedText,ownerConfirmed:true,
          confirmedEndpointId:ep.id,confirmedEndpointUrl:ep.endpointUrl,confirmedTextSha256}).then(r=>{
          if(!stopping)page('外部 Agent 的回答',[...recipient(ep),info('状态',status(r)),node('pre',r.textContent)],
            [button('关闭',()=>finish()),button('再问一次',choose)])
        }).catch(()=>{
          if(!stopping)page('外部 Agent',[...recipient(ep),node('p','未能核实结果，未自动重发。','ownerWarning')],[back()])
        }).finally(()=>{stopExternal=null})
      },'primary',true)])
    }
    await choose()
  }
  async function editor(){
    resetViewClass()
    const value=await call('editor',{action:'inspect'})
    const descriptors={absent:'未安装',disabled:'已安装，尚未启用',enabled:'已启用',unavailable:'版本无法核验'}
    const change=(label,action,cls)=>button(label,async()=>{
      await call('editor',{action,revision:value.revision})
      if(action==='install')await editor()
      else finish(true)
    },cls,true)
    const state=value.state
    page('文档编辑',[
      info('当前状态',descriptors[state]),
      node('p','允许 Agent 提议修改一份选定的 UTF-8 文档。每次都由你核对目标与全文，再决定是否写入。'),
      state==='absent' && node('p','来自 Longe 随附的签名组件。安装后需要另行启用。'),
      state==='enabled' && node('p','停用或移除会停止正在起草的任务，撤回当前的修改授权。对话和材料读取仍可继续。'),
      info('组件版本',value.version||'不可用')
    ],[
      state==='absent' && change('安装文档编辑','install','primary'),
      ['disabled','enabled'].includes(state) && change('移除','remove','remove'),
      state==='disabled' && change('启用文档编辑','enable','primary'),
      state==='enabled' && change('停用文档编辑','disable','secondary')
    ])
  }
  // D-28. Paths and raw excerpts stay in this owner-controlled document.
  async function project(){
    resetViewClass()
    const state=await snapshot()
    if(state.tutorial)throw {code:'WORKSPACE'}
    const again=!!state.bound
    const root=field('项目文件夹','填写完整路径')
    const choose=button('选择文件夹',async()=>{
      const {root:path}=await call('picker',{session})
      if(path)root.item.value=path
    })
    // D-40, S-53, R-12. Re-selecting only accepts the original folder; a new project states the default mode upfront.
    page(again?'重新选择项目文件夹':'添加项目',[again&&state.project&&info('项目',state.project),root.box,choose,again?
      node('p','项目文件夹已移动、不可用或已撤回授权，请重新选择原文件夹。选定后跨重启自动保持有效，访问权限沿用「'+accessNames[state.access||'ask']+'」。目录已搬到别处时，请放回原处，或把它添加为新项目。'):
      node('p','默认使用「默认权限」：项目内查找与读取直接放行，写文件和运行命令由你逐次批准。可随时在输入框左下角切换为计划模式、允许编辑或完全访问。')],
      [back(),button(again?'使用这个文件夹':'添加项目',async()=>{
        const res=await call('project',{session,expected:state.seq,root:root.item.value.trim()})
        finish(res?.detached||res?.organizationSyncPending?{
          ok:true,
          detached:!!res.detached,
          detachedFromGroupName:res.detachedFromGroupName||null,
          organizationSyncPending:!!res.organizationSyncPending
        }:true)
      },'primary',true)])
  }
  async function showMaterial(){
    resetViewClass()
    const state=await snapshot()
    if(!state.sources.some(source=>source.id===material))throw {code:'STALE'}
    const value=await call('material',{session,id:material,revision:state.revision})
    page('已选材料',[info('文件',value.source.name),node('pre',value.text),info('原文件摘要',value.source.digest)],
      [back(),button('管理材料',materials)])
  }
  async function projectFile(){
    resetViewClass()
    dialog.classList.add('ownerFile')
    showFile(await call('preview',{session,node:material}),{page,button})
  }
  async function exportSession(){
    resetViewClass()
    const first=await snapshot()
    page('下载会话日志',[info('会话',first.title),node('p','仅导出这个会话已保存的消息、过程、用量与回执。可能含私人内容，请妥善保存。')],
      [back(),button('下载 JSON',async()=>{
        let data=first
        const events=[]
        for(;;){
          if(data.seq!==first.seq||data.session!==session)throw {code:'STALE'}
          events.push(...data.history)
          if(data.through>=first.seq)break
          data=await snapshot(data.through)
        }
        if(closed)return
        const content=JSON.stringify({format:1,session,title:first.title,seq:first.seq,events},null,2)
        const a=node('a')
        a.href=URL.createObjectURL(new Blob([content],{type:'application/json;charset=utf-8'}))
        a.download='Longe-'+session.slice(0,8)+'.json'
        a.click()
        setTimeout(()=>URL.revokeObjectURL(a.href),3000)
        finish(true)
      },'primary',true)])
  }
  async function materials(){
    resetViewClass()
    const state=await snapshot()
    const revoke=commit('撤回授权','revoke',{session},'remove')
    if(state.busy){
      page('当前材料',[node('p','撤回会停止正在进行的任务，后续请求无法再使用这些材料。已发送的内容无法收回。'),...facts(state.sources)],[back(),revoke])
      return
    }
    const root=field('项目文件夹','请填写完整路径')
    if(state.bound)root.item.value=(await call('folder',{session})).root||''
    const files=field('材料路径（每行一个）','例如 selected/rules.md','textarea')
    const target=field('允许提议修改的文档','例如 docs/turnaround.md')
    const automatic=toggle('在项目范围内查找 AGENTS.md 等说明文件')
    const current=field('当前目录','相对项目的目录，留空从项目根查找')
    const personal=field('用户说明文件夹','仅在这里查找用户级说明')
    const selectFolder=button('选择文件夹',async()=>{
      const {root:path}=await call('picker',{session})
      if(path)root.item.value=path
    })
    const enabled=state.editor==='enabled'
    const practice=button('创建练习项目',async()=>{
      const sample=await call('practice',{session})
      root.item.value=sample.root
      files.item.value=sample.files.join('\n')
      if(enabled)target.item.value=sample.target
      root.box.scrollIntoView({block:'nearest'})
    })
    const inspect=button('预览材料',async()=>{
      const values=files.item.value.split('\n').map(v=>v.trim()).filter(Boolean)
      const reference=target.item.value.trim()
      if(!root.item.value || !values.length && !reference && !automatic.item.checked && !personal.item.value)
        throw {code:'BAD_INPUT'}
      const value=await call('select',{session,root:root.item.value,files:values,
        target:reference||null,current:current.item.value.trim()||null,
        userInstructions:personal.item.value.trim()||null,discover:automatic.item.checked})
      if(closed)return
      const rows=[info('项目',value.root),info('使用范围',state.destination?state.destination+' · '+state.label:'仅本机，尚未选择模型'),
        node('p','只交付勾选的段落。未选文件和取消勾选的内容不交付给模型。项目说明不能替你授权。')]
      for(const name of value.skipped||[])rows.push(info('未读取',name+'（是链接）'))
      const chosen=value.sources.map(({source,parts})=>{
        const all=toggle(source.name+(source.truncated?'（已截断）':''),true)
        const items=parts.map((line,i)=>toggle((i+1)+'　'+(line||'空行'),true))
        const lines=node('div',null,'ownerLines')
        lines.append(...items.map(p=>p.box))
        all.item.onchange=()=>items.forEach(p=>p.item.checked=all.item.checked)
        lines.onchange=()=>{
          const count=items.filter(p=>p.item.checked).length
          all.item.setAttribute('aria-checked',count===items.length?'true':count>0?'mixed':'false')
        }
        const section=node('section')
        section.append(all.box,node('code',source.digest),lines)
        rows.push(section)
        return ()=>({id:source.id,parts:items.flatMap((p,i)=>p.item.checked?[i]:[])})
      })
      const modify=toggle((value.exists?'提议替换 ':'提议新建 ')+(value.target||''))
      if(value.target)rows.push(modify.box)
      const send=toggle('允许本会话将上述选中内容和任务发给 '+state.label+'。发送后无法收回。')
      if(state.external)rows.push(send.box)
      rows.push(node('p','本次选择会替代之前的材料授权。预览有效至 '+time(value.until)+'。'))
      page('核对可用内容',rows,[button('重新选择',materials),commit('确认授权','grant',()=>{
        const values=chosen.map(get=>get()).filter(item=>item.parts.length)
        if(!values.length && !modify.item.checked)throw {code:'BAD_INPUT'}
        return {session,selection:value.selection,materials:values,write:modify.item.checked,external:send.item.checked}
      })])
    })
    page('选择材料',[
      state.sources.length>0 && details('当前已选 '+state.sources.length+' 份材料',...facts(state.sources)),
      state.tutorial && !state.bound && !state.external && group(practice,node('p','在本机新建两份会议室材料。')),
      root.box,selectFolder,files.box,enabled ? target.box : node('p','如需起草并写入文档，请先在「编辑能力」中安装和启用文档编辑。'),
      node('p','填写相对于项目的 .md 或 .txt 路径。目标必须在已有目录内。'),
      details('附加项目或用户说明',automatic.box,current.box,personal.box)
    ],[state.bound && revoke,back(),inspect])
  }

  // S-41, D-45. One change, shown as it will be applied. Refusing it lets the task go on.
  function action(data,decide){
    resetViewClass()
    const rows=[]
    if(data.command){
      rows.push(info('工作目录',data.workdir||data.folder),info('命令解释器',data.shell||'不可用'),
        info('写入范围',data.writeScope||'未确认'),info('运行方式',data.background?'本轮后台，最长 30 分钟':'前台，限时 '+data.seconds+' 秒'),
        node('pre',data.command,'ownerCmd'))
      if(data.continueInBackground)rows.push(node('p','命令已暂停。继续后沿用原写入范围，本轮结束时自动停止。','ownerNote'))
      else if(data.escalationReason)rows.push(info('放宽理由',data.escalationReason),
        node('p','这一次可以改动项目外的文件。下一条命令仍按当前权限执行。','ownerWarning'))
      else rows.push(node('p','命令以你的身份运行。写入范围不限制读取文件或联网。','ownerNote'))
    } else {
      dialog.classList.add('ownerReview')
      rows.push(
        fileHeader({target:data.target,folder:data.folder,change:data.create?null:data.change}),
        ...comparison(data,data.before,data.after,'修改后的全文')
      )
    }
    rows.push(node('p',data.continueInBackground?'结束命令后，执行者会收到超时结果。关闭窗口保留暂停状态。':
      '拒绝后任务继续，执行者会得知结果。关闭窗口保留待决定状态。','ownerNote'))
    const mode=data.access==='read'?'plan':(data.access||'ask')
    const quick=data.command
      ?(!data.continueInBackground&&!data.escalationReason&&mode!=='full'&&commit('完全访问并批准','decide',()=>({...decide(true),mode:'full'}),'caution'))
      :(mode==='ask'&&commit('允许编辑并批准','decide',()=>({...decide(true),mode:'acceptEdits'}),'secondary'))
    if(quick)quick.title=data.command
      ?'批准本次运行，并将本会话切换为「完全访问」（后续读写和命令直接放行，不限目录）'
      :'批准本次写入，并将本会话切换为「允许编辑」（后续项目内文件修改不再询问）'
    const approve=data.continueInBackground?'继续在后台跑':data.escalationReason?'仅这一次放宽并运行':data.command?'批准运行':'批准写入'
    page(data.continueInBackground?'命令已超时':data.escalationReason?'申请放宽写入范围':data.command?'核对命令':data.create?'核对新文件':'核对文件修改',rows,[
      commit(data.continueInBackground?'结束命令':'拒绝','decide',decide(false),'secondary'),
      quick,
      commit(approve,'decide',decide(true),data.escalationReason&&!data.continueInBackground?'caution':'primary')
    ])
  }
  // R-41 §1, T-93. The covenant card: accept it, or return it with advice. There is no bare refusal.
  // Accepting only lets 六辔 Agent go on preparing; it approves no write.
  function covenant(data,decide){
    resetViewClass()
    const card=data.card
    const lead=node('section',null,'covenantLead')
    lead.append(info('做成什么',card.goal),info('动哪一份',card.target||'不改文件'),info('最多查几次',card.budget+' 次'))
    const promise=node('div',null,'covenantPromise')
    promise.append(icon('shield'),node('p','接受只允许往下准备，不批准任何写入。'))
    const rows=[lead,promise]
    const gridItems=[]
    for(const [title,items] of [['只读范围',card.scope],['怎么算成',card.acceptance]]){
      if(!items?.length)continue
      const box=node('section')
      const list=node('ul',null,'covenantList')
      for(const text of items){const li=node('li');li.append(node('p',text));list.append(li)}
      box.append(node('h3',title),list)
      gridItems.push(box)
    }
    if(gridItems.length){
      const grid=node('div',null,'covenantGrid')
      grid.append(...gridItems)
      rows.push(grid)
    }
    if(card.protect?.length){
      const box=node('section',null,'covenantProtect')
      const list=node('ul',null,'covenantList')
      for(const text of card.protect){const li=node('li');li.append(node('p',text));list.append(li)}
      box.append(node('h3','不碰什么'),list)
      rows.push(box)
    }
    if(card.readings?.length){
      const box=node('section',null,'covenantReadings')
      box.append(node('h3','关键读法'))
      const stack=node('div',null,'covenantReadingList')
      for(const r of card.readings){
        const item=node('div',null,'covenantReading')
        item.append(node('p',r.text||r.claim))
        stack.append(item)
      }
      box.append(stack,node('p','接受约定卡，就是确认这几条读法成立。','ownerNote'))
      rows.push(box)
    }
    rows.push(node('p','仅限本次，'+time(data.until)+' 到期。关闭窗口保留待决定状态。','ownerNote'))
    const advice=field('退回的意见','例如 第二条读法不对，规则只是没写清','textarea')
    advice.item.maxLength=4000
    rows.push(advice.box)
    page('核对约定卡',rows,[
      commit('附意见退回','decide',()=>{
        const revise=advice.item.value.trim()
        if(!revise){advice.item.focus();throw {code:'BAD_INPUT'}}
        return {...decide(false),revise}
      },'secondary'),
      commit('接受','decide',decide(true))
    ])
  }
  function renderStructuredCriteria(draft,counts){
    const sec=node('section')
    const c=counts||{total:0,command:0,coldReview:0,manual:0}
    sec.append(node('h3','验收判据（怎么算做对）'))
    const summaryText=c.total
      ?`共 ${c.total} 条：${c.command} 条机器实测 · ${c.coldReview} 条独立冷复核 · ${c.manual} 条人工核对`
      :'（无）'
    sec.append(node('p',summaryText,'ownerNote'))
    if(c.total>0&&c.command===0){
      sec.append(node('p','提醒：当前没有任何绑定命令的机器实测判据，完成后将依赖独立冷复核或人工核对。','ownerWarning'))
    }
    const items=draft.structuredCriteria?.length
      ?draft.structuredCriteria
      :(draft.criteria||[]).map(text=>({text,mode:'manual',verifyCommand:null}))
    if(items.length){
      const modeNames={command:'实测',cold_review:'冷复核',manual:'人工'}
      const ul=node('ul',null,'ownerLines ownerCritList')
      for(const it of items){
        const li=node('li',null,'ownerCritItem')
        li.append(node('span',modeNames[it.mode]||'人工','ownerModeTag'),node('span',it.text||''))
        if(it.verifyCommand)li.append(node('code',it.verifyCommand,'ownerInlineCode'))
        ul.append(li)
      }
      sec.append(ul)
    }
    return sec
  }
  function projectPlan(data){
    resetViewClass()
    const d=data.draft||{}
    const base=(approve,extra={})=>({
      session,task,decision:data.decision,approve,
      expectedKind:'projectPlan',planDigest:data.digest,expectedSeq:data.expectedSeq,
      permissionRevision:data.permissionRevision,generation:data.generation,
      ...extra
    })
    const bullet=(title,items,mono=false)=>{
      const sec=node('section')
      sec.append(node('h3',title))
      if(!items?.length){sec.append(node('p','（无）','ownerNote'));return sec}
      const ul=node('ul',null,'ownerLines')
      for(const item of items)ul.append(node('li',item,mono?'ownerCode':null))
      sec.append(ul)
      return sec
    }
    const rows=[
      info('目标',d.goal||''),
      renderStructuredCriteria(d,data.criteriaCounts),
      bullet('明确不碰的范围（文字）',d.outOfScope),
      d.outOfScopePaths?.length?bullet('明确不碰的路径（文件或目录前缀）',d.outOfScopePaths,true):null,
      bullet('预计新增或修改的文件',d.plannedFiles,true),
      bullet('拟运行的验证命令',d.verifyCommands,true)
    ]
    const ins=data.instructions
    if(ins&&(ins.truncated||ins.skippedLinkCount>0||ins.hardRules?.conflicts?.length>0)){
      const warnParts=[]
      if(ins.truncated)warnParts.push('部分规范文件已截断')
      if(ins.skippedLinkCount>0)warnParts.push(`跳过 ${ins.skippedLinkCount} 个链接规范`)
      if(ins.hardRules?.conflicts?.length>0)warnParts.push(`发现 ${ins.hardRules.conflicts.length} 条跨文件硬规则冲突（已留空待你裁定）`)
      const warnSec=node('section',null,'ownerWarnSec')
      warnSec.append(node('h3','钉固规范状态提醒'),node('p',warnParts.join('；')+'。','ownerWarning'))
      for(const cf of ins.hardRules?.conflicts||[]){
        warnSec.append(node('p',`冲突键 ${cf.key}：${cf.sourceA} (${cf.valueA}) vs ${cf.sourceB} (${cf.valueB})`,'ownerNote'))
      }
      rows.push(warnSec)
    }
    rows.push(
      details('计划摘要与编号',info('模型',data.model),info('计划序号','#'+data.planSeq),
        info('内容摘要',data.digest),info('决定编号',data.decision)),
      node('p','接受计划只确定目标与范围，后续写文件或运行命令仍按所选访问模式处理。','ownerNote'),
      node('p','仅限本次，'+time(data.until)+' 到期。关闭窗口保留待决定状态。','ownerNote')
    )
    const advice=field('修改意见','例如 补充边界反例，或把某文件移入不碰范围','textarea')
    advice.item.maxLength=4000
    rows.push(advice.box)
    page('核对计划契约',rows,[
      button('批准前冷复核草案',()=>finish({view:'coldReview'}),'secondary'),
      commit('拒绝计划','decide',base(false),'secondary'),
      commit('按意见修改','decide',()=>{
        const revise=advice.item.value.trim()
        if(!revise){advice.item.focus();throw {code:'BAD_INPUT'}}
        return base(false,{revise})
      },'secondary'),
      commit('接受计划并执行（默认权限）','decide',base(true,{mode:'ask'}),'secondary'),
      commit('接受计划并执行（允许编辑）','decide',base(true,{mode:'acceptEdits'}))
    ])
  }
  function projectPlanAmend(data){
    resetViewClass()
    const d=data.draft||{},prev=data.previousPlan||{},diff=data.diff||{}
    const base=(approve,extra={})=>({
      session,task,decision:data.decision,approve,
      expectedKind:'projectPlanAmend',planDigest:data.digest,expectedSeq:data.expectedSeq,
      permissionRevision:data.permissionRevision,generation:data.generation,
      ...extra
    })
    const diffList=(title,added,removed,mono=false)=>{
      if(!added?.length&&!removed?.length)return null
      const sec=node('section')
      sec.append(node('h3',title))
      const ul=node('ul',null,'ownerLines')
      for(const a of added||[])ul.append(node('li','+ '+a,mono?'ownerCode ownerAdd':'ownerAdd'))
      for(const r of removed||[])ul.append(node('li','− '+r,mono?'ownerCode ownerDel':'ownerDel'))
      sec.append(ul)
      return sec
    }
    const rows=[
      info('偏离理由',data.reason||'（未填写）'),
      info('契约版本',`#${data.supersedesPlanSeq} → #${data.planSeq}`),
      diff.goalChanged?info('原目标',prev.goal||''):null,
      info(diff.goalChanged?'修订后目标':'目标（未变）',d.goal||''),
      diffList('验收判据变更',diff.addedCriteria,diff.removedCriteria),
      diffList('不碰范围（文字）变更',diff.addedOutOfScope,diff.removedOutOfScope),
      diffList('不碰路径变更',diff.addedOutOfScopePaths,diff.removedOutOfScopePaths,true),
      diffList('拟动文件变更',diff.addedPlannedFiles,diff.removedPlannedFiles,true),
      diffList('验证命令变更',diff.addedVerifyCommands,diff.removedVerifyCommands,true),
      details('查看修订后完整契约',renderStructuredCriteria(d,data.criteriaCounts),
        info('拟动文件',(d.plannedFiles||[]).join('、')||'（无）'),
        info('验证命令',(d.verifyCommands||[]).join('；')||'（无）')),
      node('p',`批准修订仅更新本轮冻结契约与核对基线，绝不扩大当前访问权限（仍为「${accessNames[data.access||'ask']||'默认权限'}」）。`,'ownerNote'),
      node('p','仅限本次，'+time(data.until)+' 到期。关闭窗口保留待决定状态。','ownerNote')
    ]
    const advice=field('修订意见','例如 保留原验证命令，或只放开指定路径','textarea')
    advice.item.maxLength=4000
    rows.push(advice.box)
    page('核对计划契约修订',rows,[
      commit('拒绝修订','decide',base(false),'secondary'),
      commit('按意见修改','decide',()=>{
        const revise=advice.item.value.trim()
        if(!revise){advice.item.focus();throw {code:'BAD_INPUT'}}
        return base(false,{revise})
      },'secondary'),
      commit('批准修订（保持当前权限）','decide',base(true))
    ])
  }
  async function review(){
    resetViewClass()
    const data=await call('review',{session,task})
    const decide=approve=>({session,task,decision:data.decision,approve})
    // S-13 / R-5. A web request cannot use a file or command approval shortcut, even under full access.
    if(data.kind==='action' && data.web){
      const search=data.tool==='web_search'
      return page('核对联网请求',[
        search && info('搜索服务',data.service),
        node('p',search?'要发出的查询词':'要访问的网址'),node('pre',data.value,'ownerCmd'),
        node('p',data.once?'本会话已读过项目内容。请核对是否含有私密信息，每次联网都要单独批准。':
          '批准后，本会话可以发送搜索词和访问公开网页。读过项目文件后会逐次询问。可在设置的「搜索与取页」里撤回。','ownerNote')
      ],[commit('拒绝','decide',decide(false),'secondary'),
        commit(data.once?'仅允许这一次':'允许本会话联网','decide',decide(true))])
    }
    if(data.kind==='action')return action(data,decide)
    if(data.kind==='covenant')return covenant(data,decide)
    if(data.kind==='projectPlan')return projectPlan(data)
    if(data.kind==='projectPlanAmend')return projectPlanAmend(data)
    const plan=data.kind==='plan'
    const usageText=data.usageHint?`已结算 ${data.usageHint.count} 次 · 输入 ${data.usageHint.input} / 输出 ${data.usageHint.output}`:'暂无用量记录'
    const contextRow=details('受信审阅上下文（来源、工作区与用量）',
      info('来源',pageName+' · '+data.model),
      info('工作区',data.project||(data.workspace?'工作区 '+data.workspace.slice(0,6):'未关联项目')),
      info('任务编号',task),
      info('操作编号',data.fact?.id||data.decision),
      info('工具状态',plan?'等待确认计划':'等待批准写入'),
      info('用量提示',usageText))
    const rows=[]
    if(plan){
      rows.push(contextRow,info('目标',data.target),info('模型',data.model),node('pre',data.text),
        node('p','接受后继续起草，写入前还会请你核对完整内容。','ownerNote'))
    } else {
      dialog.classList.add('ownerReview')
      rows.push(
        contextRow,
        fileHeader({target:data.target,detail:data.model+' · '+data.fact.format+' · '+data.bytes+' 字节',
          change:data.create?null:data.change}),
        ...comparison(data,data.original,data.proposed,'拟替换的全文'),
        details('内容摘要和操作号',info('原版本',data.create?'不存在':data.fact.before),
          info('候选 SHA-256',data.fact.after),info('操作号',data.fact.id),info('审批指纹',data.decision))
      )
    }
    rows.push(details('材料来源',...facts(data.sources)),node('p','仅限本次，'+time(data.until)+' 到期。关闭窗口保留待决定状态。','ownerNote'))
    // S-39. Advice keeps the task planning. It accepts nothing.
    const advice=plan&&field('修改意见','例如 先补上例子，再写规则','textarea')
    if(advice){
      advice.item.maxLength=4000
      rows.push(advice.box)
    }
    page(plan?'核对计划':data.create?'核对新文档':'核对文档修改',rows,[
      commit(plan?'拒绝计划':'拒绝修改','decide',decide(false),'secondary'),
      plan&&commit('按意见修改','decide',()=>{
        const revise=advice.item.value.trim()
        if(!revise){advice.item.focus();throw {code:'BAD_INPUT'}}
        return {...decide(false),revise}
      },'secondary'),
      commit(plan?'接受计划':'批准写入','decide',decide(true))
    ])
  }
  async function publication(){
    resetViewClass()
    const {fact,text}=await call('publication',{session})
    page('已写入的文档',[info('文件',fact.target),node('pre',text),info('格式',fact.format),
      info('核对后的 SHA-256',fact.after),info('操作号',fact.id)])
  }
  function syncModelConsent(model,consent,sameOriginConsent=null,readsNote=null){
    consent.box.hidden=!model.requiresOutboundConsent
    consent.item.checked=false
    if(sameOriginConsent){
      sameOriginConsent.box.hidden=!model.requiresSameOriginConsent
      sameOriginConsent.item.checked=false
    }
    if(readsNote)readsNote.hidden=!model.readsProject
  }
  // D-85, D-89, R-8, R-10, R-21, R-22 (#159, #176). Single-use cross-vendor outbound confirmation for zero-history cold review.
  async function coldReview(){
    resetViewClass()
    const data=await call('coldReviewPreview',{session,task})
    const scopeText=data.files?.length
      ? data.files.join('、')+(data.unregisteredFiles?.length?`（含 ${data.unregisteredFiles.length} 份未登记工作区改动）`:'')
      : data.isPlanDraft?'计划契约草案（批准前冷复核）':'计划草案'
    const rows=[
      info('复核目标',data.goal||'（无文字目标）'),
      data.planGoal?info('计划契约',`#${data.planSeq||''} · ${data.planGoal}`):null,
      info('改动范围',scopeText),
      info('命令记录',data.commands?.length ? data.commands.map(c=>`${c.command}（${c.brief}）`).join('；') : '本轮未运行命令'),
      node('p','独立冷复核采用零历史只读模式：不传入主会话聊天历史、私有思考与作者答复；即使主会话处于完全访问，冷复核也禁止写文件与运行命令，且不修改主会话模型或外发授权。','ownerNote')
    ]
    if(data.truncatedFiles?.length){
      rows.push(node('p','以下文件超出 256 KiB 冷复核发送上限，将按头尾截断并在正文显式标注：'+data.truncatedFiles.join('、'),'ownerWarning'))
    }
    if(data.blocked){
      rows.push(node('p',data.blockReason||'无法发起冷复核。','ownerWarning'))
      const acts=[back()]
      if(data.blocked==='FOLDER')acts.push(button('重新选择项目文件夹',project,'primary'))
      page('独立冷复核',rows,acts)
      return
    }
    const list=data.models||[]
    if(!list.length){
      rows.push(node('p','当前没有可用的单一模型（独立冷复核不使用智能路由）。请在模型提供方里启用或配置至少一个可用模型。','ownerWarning'))
      page('独立冷复核',rows,[back()])
      return
    }
    let chosenModel=list[0],perspective='find_holes'
    const modelWrap=node('section')
    modelWrap.append(node('h3','选择复核模型（仅单一模型，跨厂商跨家族优先）'))
    const modelList=node('div',null,'ownerLines')
    const consent=toggle('仅授权本次独立冷复核将上述内容发往所选模型，不改变主会话模型与外发授权。',false)
    const sameOriginConsent=toggle('我已知晓所选模型与作者同源（同模型或同家族，可能存在共同盲区），仍继续发起独立冷复核。',false)
    const readsNote=node('p','所选模型可在复核中自行查找、读取本项目内的其他文件，读到的内容同样会发往该模型（额外读取路径会记入外发审计）。','ownerWarning')
    const updateConsent=()=>syncModelConsent(chosenModel,consent,sameOriginConsent,readsNote)
    for(const [idx,m] of list.entries()){
      const label=node('label',null,'ownerItem')
      const radio=node('input')
      radio.type='radio';radio.name='coldModel';radio.value=m.id;radio.checked=idx===0
      radio.onchange=()=>{chosenModel=m;updateConsent()}
      const badge=m.originLabel||(m.differentVendor?'跨厂商跨家族':'同源')
      const desc=`${m.label}（${badge}） · ${m.destination}`
      label.append(radio,node('span',desc))
      modelList.append(label)
    }
    modelWrap.append(modelList)
    rows.push(modelWrap)

    const perspWrap=node('section')
    perspWrap.append(node('h3','复核视角'))
    for(const [val,txt] of [['find_holes','挑漏洞（默认）'],['verify','做验收']]){
      const label=node('label',null,'ownerItem')
      const radio=node('input')
      radio.type='radio';radio.name='coldPerspective';radio.value=val;radio.checked=val==='find_holes'
      radio.onchange=()=>{perspective=val}
      label.append(radio,node('span',txt))
      perspWrap.append(label)
    }
    rows.push(perspWrap)

    const confirmDegraded=toggle('我已知晓原始 diff 不在内存或含未登记改动，同意改发上述受影响文件的当前工作区内容。',false)
    if(data.degraded){
      rows.push(node('p',data.degradedWarning,'ownerWarning'),confirmDegraded.box)
    }
    updateConsent()
    rows.push(readsNote,sameOriginConsent.box,consent.box)

    page(data.isPlanDraft?'批准前冷复核计划草案':'发起独立冷复核',rows,[
      back(),
      commit('发起独立冷复核','coldReviewStart',()=>{
        if(data.degraded && !confirmDegraded.item.checked)throw {code:'CHANGED'}
        if(chosenModel.requiresSameOriginConsent && !sameOriginConsent.item.checked)throw {code:'SAME_ORIGIN'}
        if(chosenModel.requiresOutboundConsent && !consent.item.checked)throw {code:'NO_ROUTE'}
        return {
          session,task,model:chosenModel.id,perspective,
          confirmCrossDestination:!!consent.item.checked,
          confirmDegraded:!!confirmDegraded.item.checked,
          confirmSameOrigin:!!sameOriginConsent.item.checked
        }
      })
    ])
  }
  // S-9. A workbench can request that this trusted view open, never choose a process to stop.
  async function background(){
    resetViewClass()
    const paint=data=>{
      const rows=[]
      for(const entry of data.commands){
        const box=node('section',null,'ownerBackground')
        const summary=group(node('strong',entry.status),node('span',new Date(entry.started).toLocaleString(),'ownerNote'))
        if(entry.running&&entry.status!=='正在停止')summary.append(button('停止命令',async()=>{
          let data=await call('stopBackground',{session,task,resourceId:entry.resourceId})
          if(closed)return
          paint(data)
          // A stop request is not an exit receipt. Keep the pending state until the host confirms.
          for(let i=0;i<12&&data.commands.some(c=>c.resourceId===entry.resourceId&&c.running);i++){
            await new Promise(resolve=>setTimeout(resolve,150))
            if(closed)return
            data=await call('background',{session,task})
          }
          if(!closed)paint(data)
        },'secondary',true))
        box.append(summary,node('pre',entry.command,'ownerCmd'),node('p',entry.scope,'ownerNote'))
        rows.push(box)
      }
      if(!rows.length)rows.push(node('p','本轮没有后台命令。'))
      page('后台命令',rows,[button('刷新',background),button('关闭',()=>finish(),'primary')])
    }
    try {paint(await call('background',{session,task}))}
    catch(e){if(e.code!=='STALE')throw e;page('后台命令',[node('p','本轮已结束，结果可在轨迹中查看。')],[button('关闭',()=>finish(),'primary')])}
  }
  // D-89 (#177). Trusted Host-only independent re-execution of frozen plan verifyCommands.
  async function hostVerify(){
    resetViewClass()
    const data=await call('hostVerifyPreview',{session,task})
    const checks=(data.commands||[]).map(cmd=>({cmd,box:toggle(cmd,true)}))
    const cmdSec=node('section')
    cmdSec.append(node('h3','冻结计划内的验证命令（仅限勾选以下原样命令）'))
    const list=node('div',null,'ownerLines')
    for(const item of checks){
      item.box.box.classList.add('ownerCode')
      list.append(item.box.box)
    }
    cmdSec.append(list)
    page('宿主一键独立复验',[
      info('项目',data.folder||''),
      info('计划契约',`#${data.planSeq} · ${data.goal||''}`),
      cmdSec,
      node('p','命令将由宿主在项目根目录按原样逐条独立执行（启用 bash set -o pipefail 防止管道吞错），不经过模型；结果写入本轮回合核对卡。','ownerNote')
    ],[
      back(),
      commit('运行宿主独立复验','hostVerify',()=>{
        const selected=checks.filter(c=>c.box.item.checked).map(c=>c.cmd)
        if(!selected.length)throw {code:'BAD_INPUT'}
        return {session,task,commands:selected}
      })
    ])
  }
  // D-89 (#179). On-demand manual zero-history cold checkup of pinned instruction files.
  async function normsCheckup(){
    resetViewClass()
    const data=await call('normsCheckupPreview',{session})
    const rows=[
      node('p','按需规范冷体检采用零历史只读模式：仅读取下述钉固规范文件，检查过时路径、规则冲突与冗余，不传入主会话历史，也不修改任何文件。','ownerNote')
    ]
    const fileSec=node('section')
    fileSec.append(node('h3','待体检的钉固规范文件'))
    const fl=node('ul',null,'ownerLines')
    for(const f of data.files||[]){
      const scope=f.scope==='project'?'项目':'用户'
      const age=f.lastModifiedDays!=null?` · ${f.lastModifiedDays} 天前修改`:''
      const st=f.skippedLink?'（跳过链接）':`（${f.rawBytes} B${age}）`
      fl.append(node('li',`[${scope}] ${f.relativePath} ${st}`,'ownerCode'))
    }
    fileSec.append(fl)
    rows.push(fileSec)
    if(data.conflicts?.length){
      const cs=node('section',null,'ownerWarnSec')
      cs.append(node('h3','宿主已发现的硬规则冲突'))
      for(const c of data.conflicts)cs.append(node('p',`${c.key}：${c.sourceA} (${c.valueA}) vs ${c.sourceB} (${c.valueB})`,'ownerWarning'))
      rows.push(cs)
    }
    if(data.stalePaths?.length){
      const ss=node('section')
      ss.append(node('h3','宿主已发现的疑似失效路径'))
      const ul=node('ul',null,'ownerLines')
      for(const p of data.stalePaths)ul.append(node('li',p,'ownerCode'))
      ss.append(ul)
      rows.push(ss)
    }
    const list=data.models||[]
    if(!list.length){
      rows.push(node('p','当前没有可用的单一模型（规范冷体检不使用智能路由）。','ownerWarning'))
      page('按需规范冷体检',rows,[back()])
      return
    }
    let chosenModel=list[0]
    const modelWrap=node('section')
    modelWrap.append(node('h3','选择体检模型（仅单一模型）'))
    const modelList=node('div',null,'ownerLines')
    const consent=toggle('仅授权本次规范冷体检将上述规范文件发往所选模型，不改变主会话模型与外发授权。',false)
    const updateConsent=()=>syncModelConsent(chosenModel,consent)
    for(const [idx,m] of list.entries()){
      const label=node('label',null,'ownerItem')
      const radio=node('input')
      radio.type='radio';radio.name='normsModel';radio.value=m.id;radio.checked=idx===0
      radio.onchange=()=>{chosenModel=m;updateConsent()}
      label.append(radio,node('span',`${m.label} · ${m.destination}`))
      modelList.append(label)
    }
    modelWrap.append(modelList)
    updateConsent()
    rows.push(modelWrap,consent.box)
    page('按需规范冷体检',rows,[
      back(),
      commit('发起规范冷体检','normsCheckupStart',()=>{
        if(chosenModel.requiresOutboundConsent && !consent.item.checked)throw {code:'NO_ROUTE'}
        return {session,model:chosenModel.id,confirmCrossDestination:!!consent.item.checked}
      })
    ])
  }
  // M6 #136, D-68, D-71 §7, D-105. App-agnostic trusted approval view for any provider of longe.resource.read@1.
  async function resourceGrant(){
    resetViewClass()
    const infoData=await call('resourceProviders',{session})
    const providers=infoData.providers||[]
    const hasModel=!!infoData.modelLabel
    const modelNote=!hasModel
      ? '当前会话尚未选择模型，请先选择模型后再授权。已交给外部模型的内容无法追回。'
      : infoData.externalModel
        ? `当前模型「${infoData.modelLabel}」为外部模型。已交给外部模型的内容无法追回。`
        : `当前模型「${infoData.modelLabel}」为本机模型；若后续发往外部模型，已交给外部模型的内容无法追回。`
    if(!providers.length){
      page('授权外部只读资料',[
        node('p','当前没有已接线的只读资源应用（longe.resource.read@1）。请先在应用管理中安装并确认接线。','ownerNote'),
        node('p','打开外部应用或浏览条目绝不会自动授权给 Agent。','ownerNote')
      ],[back()])
      return
    }
    let chosenProvider=providers[0]
    let chosenContainer=null, choice=null, listRequest=0
    const publisher=info('发布者指纹',chosenProvider.publisher)
    let containers=[]
    let loadError=''
    const containerArea=node('section')
    containerArea.setAttribute('aria-live','polite')
    const confirmBtn=commit('授权只读一次','resourceGrant',()=>{
      if(!chosenProvider||!chosenContainer||!choice||!hasModel)throw {code:'BAD_INPUT'}
      return {
        session,
        providerKey:chosenProvider.appKey,choice,
        resourceId:chosenContainer.id,
        resourceLabel:chosenContainer.name,
        executor:infoData.executor||'longe'
      }
    })
    confirmBtn.disabled=true
    function renderContainers(){
      containerArea.textContent=''
      containerArea.append(node('h3','选择一份资料，只读一次'))
      if(loadError){
        containerArea.append(node('p',loadError,'ownerWarning'))
        confirmBtn.disabled=true
        return
      }
      if(!containers.length){
        containerArea.append(node('p','该应用中目前没有已保存的容器、白板或笔记本。未保存草稿不会出现在此处。','ownerNote'))
        confirmBtn.disabled=true
        return
      }
      const counts=new Map()
      for(const c of containers)counts.set(c.name,(counts.get(c.name)||0)+1)
      const list=node('div',null,'ownerLines')
      for(const c of containers){
        const label=node('label',null,'ownerItem')
        const radio=node('input')
        radio.type='radio';radio.name='resourceContainer';radio.value=c.id
        radio.checked=chosenContainer?.id===c.id
        radio.onchange=()=>{chosenContainer=c;confirmBtn.disabled=!hasModel||!choice}
        const dup=counts.get(c.name)>1?' · 同名区分':''
        label.classList.add('resourceChoice')
        const text=node('span')
        text.append(node('strong',c.name+' · '+c.itemCount+' 条'+dup),node('small','编号 '+c.id))
        label.append(radio,text)
        list.append(label)
      }
      containerArea.append(list)
      confirmBtn.disabled=!hasModel||!chosenContainer||!choice
    }
    async function loadContainers(){
      const request=++listRequest, provider=chosenProvider
      publisher.lastElementChild.textContent=provider.publisher
      chosenContainer=null
      choice=null
      containers=[]
      loadError=''
      confirmBtn.disabled=true
      containerArea.textContent=''
      containerArea.append(node('p','正在读取已保存的容器清单…','ownerNote'))
      try{
        const res=await call('resourceContainers',{session,providerKey:provider.appKey,stamp:provider.stamp})
        if(closed||request!==listRequest)return
        if(res.provider?.appKey!==provider.appKey||res.provider?.appIdentity!==provider.appIdentity||
            res.provider?.appGeneration!==provider.appGeneration||!res.choice)throw {code:'STALE'}
        choice=res.choice
        containers=res.containers||[]
      }catch(e){
        if(closed||request!==listRequest)return
        loadError=explain(e)
      }
      renderContainers()
    }
    const provArea=node('section')
    provArea.append(node('h3','选择提供资料的应用'))
    const provList=node('div',null,'ownerLines')
    for(const [idx,p] of providers.entries()){
      const label=node('label',null,'ownerItem')
      label.classList.add('resourceChoice')
      const radio=node('input')
      radio.type='radio';radio.name='resourceProvider';radio.value=p.appKey;radio.checked=idx===0
      radio.onchange=()=>{chosenProvider=p;loadContainers()}
      const st=p.usable
        ? (p.hasWorker?'后台程序已就绪':'页面已就绪')
        : p.statusCode==='PROVIDER_STOPPED'
          ? (p.hasWorker?'后台程序暂不可用':'页面未打开')
          : p.statusCode
      const tag=p.isBundled?'随附 · ':''
      label.append(radio,node('span',`${p.appName}（${tag}${p.appIdentity.split('@')[0]} · 代次 ${p.appGeneration} · ${st}）`))
      provList.append(label)
    }
    provArea.append(provList)
    const rows=[
      provArea,
      publisher,
      info('授权范围','仅当前会话的 Longe Agent 可读取所选资料一次，30 分钟内有效。'),
      node('p',modelNote+' 撤回授权会立刻阻止新的读取并丢弃尚未交付的旧结果。','ownerWarning'),
      containerArea
    ]
    page('授权外部只读资料',rows,[back(),confirmBtn])
    await loadContainers()
  }
  async function resourceRevoke(){
    resetViewClass()
    const st=await call('resourceStatus',{session})
    if(!st.hasGrant){
      page('外部只读资料授权',[node('p','当前会话没有外部只读资源授权。','ownerNote')],[back()])
      return
    }
    const statusText={approved:'可用（未消费）',consumed:'已消费（一次性回执已用尽）',revoked:'已撤回',stale:'已失效（应用代次已变化）',void:'已失效（接线已断开）',stopped:'提供方未打开',expired:'已过期'}[st.status]||st.status
    page('撤回外部只读资料授权',[
      info('提供方',`${st.appName}（代次 ${st.appGeneration}）`),
      info('已授权容器',`${st.resourceLabel}（${st.resourceId}）`),
      info('当前状态',statusText),
      node('p','撤回后，新的读取立即被拒，在途读取返回的迟到结果也不会交付。已交给外部模型的内容无法追回。','ownerWarning')
    ],[
      back(),
      commit('撤回授权','resourceRevoke',()=>({session,grantId:st.grantId}))
    ])
  }
  async function taskBoardAuth(){
    resetViewClass()
    const snap=await snapshot()
    const auth=snap.auth||{}
    const available=Array.isArray(snap.availableModels)?snap.availableModels:[]
    let modelId=auth.modelId||(available.find(m=>m.id!=='practice')?.id||available[0]?.id||'')
    let accessMode=auth.accessMode||'ask'
    let externalConfirmed=!!auth.externalConfirmed
    let allowFullAccess=!!auth.allowFullAccess
    let parallel=String(auth.requestedParallel||1)
    let projectRoot=auth.projectRoot||''

    const modelSel=picker('预授权模型',available.length===0
      ? [{value:'',label:'暂无可用模型',disabled:true}]
      : available.map(m=>({value:m.id,label:m.label+(m.external?'（外部）':'（本机）')})),{
      value:modelId,
      placeholder:'请选择模型',
      onchange:v=>{if(v!==modelId)extBox.item.checked=false;modelId=v;syncExt()}
    })
    const modelWrap=node('label','预授权模型目的地','ownerField')
    modelWrap.append(modelSel)

    const extBox=toggle('我已确认向所选外部模型发送卡片任务内容',externalConfirmed)
    const syncExt=()=>{
      const cur=available.find(m=>m.id===modelId)
      extBox.box.hidden=!cur?.external
    }
    syncExt()

    const modeSel=picker('默认访问权限',accessOptions.map(o=>({value:o.id,label:o.label+' — '+o.description})),{
      value:accessMode,
      placeholder:'请选择访问权限',
      onchange:v=>{if(v!==accessMode)fullBox.item.checked=false;accessMode=v;syncFull()}
    })
    const modeWrap=node('label','默认访问权限','ownerField')
    modeWrap.append(modeSel)

    const fullBox=toggle('我已知晓「完全访问」会直接放行常规修改与命令，明确授权本看板使用完全访问',allowFullAccess)
    const syncFull=()=>{fullBox.box.hidden=accessMode!=='full'}
    syncFull()

    const projField=field('关联项目目录（可选，非 Git 写任务将自动退化串行）','/absolute/path/to/repo')
    projField.item.value=projectRoot

    const parField=field('并发上限（1–8）','1')
    parField.item.value=parallel

    page('任务看板预授权设置',[
      node('p','任务转入待验收后，看板会按以下授权自动开始下一张待办卡片。','ownerNote'),
      modelWrap,
      extBox.box,
      modeWrap,
      fullBox.box,
      projField.box,
      parField.box
    ],[
      back(),
      commit('保存预授权','taskBoardAuth',()=>{
        const parsed=Number(parField.item.value.trim())
        return {
          expectedBoardRevision:snap.boardRevision,
          modelId,
          externalConfirmed:!extBox.box.hidden&&extBox.item.checked,
          accessMode,
          allowFullAccess:fullBox.item.checked,
          projectRoot:projField.item.value.trim()||null,
          parallel:Number.isInteger(parsed)?parsed:0
        }
      })
    ])
  }
  function presetField(label,initialValue='',placeholder='',type='text',opts={}){
    const box=node('label',label,'ownerField')
    const item=entry(label,{placeholder,type:type==='textarea'?'text':type,rows:type==='textarea'?(opts.rows||4):0,mono:!!opts.mono})
    item.value=initialValue
    box.append(item)
    return {box,item}
  }
  const executorLabel=id=>{
    if(id==='longe')return 'Longe 默认模型 (longe)'
    if(id?.startsWith('agent:')){
      const raw=id.slice(6)
      const cap=raw.charAt(0).toUpperCase()+raw.slice(1)
      return `${cap} (${id})`
    }
    return id||''
  }
  async function leadConfig(){
    resetViewClass()
    // A failed read is shown. Falling back to defaults would overwrite the saved limits on confirm.
    const current=await service('leadState',{session})
    const saved=current?.preGrant||null
    let selectedMode=saved?.maxChildAccessMode||'plan'
    const modeField=node('div',null,'ownerField')
    modeField.append(node('span','子线程最高权限上限'))
    const modeGroup=node('div',null,'ownerChoices ownerChoicesGrid')
    modeGroup.setAttribute('role','radiogroup')
    modeGroup.setAttribute('aria-label','子线程最高权限上限')
    const fullWarn=node('p','「完全访问」允许子线程直接执行常规修改与命令，请确认所派任务与预算范围可控。','ownerWarning')
    const syncFullWarn=()=>{ fullWarn.hidden=selectedMode!=='full' }
    for(const opt of accessOptions){
      const label=node('label')
      const radio=node('input')
      radio.type='radio'
      radio.name='leadMaxAccessMode'
      radio.value=opt.id
      radio.checked=selectedMode===opt.id
      radio.setAttribute('aria-label',opt.label)
      radio.onchange=()=>{ if(radio.checked){ selectedMode=opt.id; syncFullWarn() } }
      const text=node('span',null,'ownerChoiceBody')
      text.append(node('strong',opt.label),node('small',opt.description))
      label.append(radio,text)
      modeGroup.append(label)
    }
    syncFullWarn()
    modeField.append(modeGroup)

    const knownDests=Array.from(new Set([...(current?.availableDestinations||['longe'])]))
    const savedDests=saved?.allowedDestinations?.length?saved.allowedDestinations:['longe']
    const destField=node('div',null,'ownerField')
    destField.append(node('span','允许派发的目的地'))
    const destList=node('div',null,'ownerDestList')
    const destToggles=knownDests.map(dest=>{
      const t=toggle(executorLabel(dest),savedDests.includes(dest))
      destList.append(t.box)
      return {dest,item:t.item}
    })
    destField.append(destList)
    const extraSaved=savedDests.filter(d=>!knownDests.includes(d))
    const extraDestBox=presetField('其他自定义目的地（选填，逗号分隔）',extraSaved.join(', '),'例如 agent:codex, agent:claude','text',{mono:true})

    const budgetRow=node('div',null,'ownerGrid2')
    const reqBox=presetField('总请求预算上限',String(saved?.maxBudgetRequests??20),'20')
    const tokBox=presetField('总 Token 预算上限',String(saved?.maxBudgetTokens??200000),'200000')
    budgetRow.append(reqBox.box,tokBox.box)

    const confirm=toggle('确认保存：本会话只负责协调子线程，不再直接改文件或运行命令',false)
    page('配置 Lead 协调者预授权限',[
      node('p','子线程可在以下权限上限和总预算内独立工作；越权或发往未勾选目的地的派发会被宿主拒绝。','ownerNote'),
      modeField,fullWarn,destField,extraDestBox.box,budgetRow,confirm.box
    ],[
      back(),
      commit('保存预授上限','leadConfigure',()=>{
        const picked=destToggles.filter(t=>t.item.checked).map(t=>t.dest)
        const extra=extraDestBox.item.value.split(',').map(x=>x.trim()).filter(Boolean)
        const dests=Array.from(new Set([...picked,...extra]))
        if(!confirm.item.checked||!dests.length)throw {code:'DENIED'}
        const requests=Number(reqBox.item.value.trim())
        const tokens=Number(tokBox.item.value.trim())
        if(!Number.isSafeInteger(requests)||requests<1||requests>2147483647||
           !Number.isSafeInteger(tokens)||tokens<1)throw {code:'BAD_INPUT'}
        return {
          session,
          maxChildAccessMode:selectedMode,
          allowedDestinations:dests,
          maxBudgetRequests:requests,
          maxBudgetTokens:tokens,
          confirmedByOwner:true
        }
      })
    ])
  }
  async function leadStop(){
    resetViewClass()
    page('停止全部子线程',[
      node('p','将立即停止所有进行中的子线程，并撤回等待你批准的请求；已完成并有回执的子线程会保留结果。如需再次派发，重新保存预授上限即可。','ownerWarning')
    ],[
      back(),
      commit('停止全部子线程','leadStop',()=>({session,trigger:'lead_stop',reason:'USER_STOP'}),'caution')
    ])
  }
  async function legionConfig(){
    resetViewClass()
    const scan=await call('legionScan',{session})
    const p=scan.preview
    const saved=scan.currentConfig||null
    const initialRoster=saved?.roster||p.suggestedRoster
    const initialCmds=saved?.orders?.frozenVerifyCommands?.length?saved.orders.frozenVerifyCommands:(p.detectedVerifyCommands||[])
    const pool=Array.from(new Set([
      ...(scan.availableExecutors||['longe']),
      initialRoster.cmdExecutor,initialRoster.engExecutor,initialRoster.revExecutor,initialRoster.scoExecutor
    ].filter(Boolean)))
    const options=pool.map(v=>({value:v,label:executorLabel(v)}))

    const squadBox=presetField('小队标识',saved?.squadId||'default','default','text',{mono:true})
    const roleGrid=node('div',null,'ownerGrid2')
    const roleHint=node('p','','ownerFieldHint')
    const makeRolePicker=(title,val,onchange)=>{
      const wrap=node('label',title,'ownerField')
      const sel=picker(title,options,{value:val,onchange})
      wrap.append(sel)
      return {wrap,sel}
    }
    const syncRevHint=()=>{
      const hetero=engPick.sel.value.toLowerCase()!==revPick.sel.value.toLowerCase()
      roleHint.textContent=hetero
        ?'审查官与工兵使用不同执行者（异构评审），只读差异与验收标准。'
        :pool.length<2
          ?'当前仅检测到 1 个可用执行者；启用其他本机 Agent 后可为审查官分配异构执行者。'
          :'当前审查官与工兵相同（同构评审）；建议为审查官选择不同的执行者。'
    }
    const cmdPick=makeRolePicker('指挥官（cmd · 拆解协调）',initialRoster.cmdExecutor,null)
    const engPick=makeRolePicker('工兵（eng · 隔离修改）',initialRoster.engExecutor,syncRevHint)
    const revPick=makeRolePicker('审查官（rev · 零历史评审）',initialRoster.revExecutor,syncRevHint)
    const scoPick=makeRolePicker('斥候（sco · 只读调研）',initialRoster.scoExecutor,null)
    syncRevHint()
    roleGrid.append(cmdPick.wrap,engPick.wrap,revPick.wrap,scoPick.wrap)

    const verifyBox=presetField('冻结验收命令（每行一条）',initialCmds.join('\n'),'bash build/verify.sh','textarea',{rows:3,mono:true})
    const confirm=toggle('确认以上小队编制与验收命令（验收运行时自动拦截远端 git push）',false)
    page('配置 Legion 常备小队',[
      node('p',scan.roleBoundaryNote,'ownerNote'),
      info('识别目录',(p.detectedDirectories||[]).join('、')||'无'),
      squadBox.box,roleGrid,roleHint,verifyBox.box,confirm.box
    ],[
      back(),
      commit('确认并启用小队','legionConfirm',()=>{
        const cmds=verifyBox.item.value.split('\n').map(x=>x.trim()).filter(Boolean)
        if(!confirm.item.checked||!cmds.length)throw {code:'DENIED'}
        return {
          session,
          squadId:squadBox.item.value.trim()||'default',
          roster:{
            cmdExecutor:cmdPick.sel.value||'longe',
            engExecutor:engPick.sel.value||'longe',
            revExecutor:revPick.sel.value||'longe',
            scoExecutor:scoPick.sel.value||'longe'
          },
          orders:{
            ...(saved?.orders||p.suggestedOrders),
            frozenVerifyCommands:cmds,
            blockAllRemotePush:true
          },
          confirmedByOwner:true
        }
      })
    ])
  }
  async function legionVerify(){
    resetViewClass()
    if((await snapshot())?.hostVerifying){
      page('Legion 宿主客观验收',[node('p','宿主验收正在后台运行。停止后不会记录本次结果。','ownerNote')],
        [back(),commit('停止验收','legionVerify',()=>({session,stop:true}),'caution')])
      return
    }
    const [scan,legion]=await Promise.all([
      call('legionScan',{session}),
      service('legionState',{session})
    ])
    const targets=scan.targets||[]
    if(!targets.length){
      page('Legion 宿主客观验收',[
        node('p','当前项目没有可用的托管工作树。请先准备隔离工作树后再运行宿主验收。','ownerNote')
      ],[back()])
      return
    }
    const defaultSquad=scan.currentConfig?.squadId||legion?.config?.squadId||'default'
    const usedRuns=new Set((legion?.reports||[]).filter(r=>r.squadId===defaultSquad).map(r=>r.runId))
    let nextNum=1
    while(usedRuns.has('run-'+nextNum))nextNum++
    const defaultRun='run-'+nextNum

    const targetField=node('div',null,'ownerField')
    targetField.append(node('span','选择验收工作树'))
    const choices=node('div',null,'ownerChoices')
    choices.setAttribute('role','radiogroup')
    choices.setAttribute('aria-label','选择验收工作树')
    for(let i=0;i<targets.length;i++){
      const target=targets[i]
      const label=node('label')
      const radio=node('input')
      radio.type='radio'
      radio.name='legionTarget'
      radio.value=target.workspace
      // With several worktrees the owner names the one the commands run in.
      radio.checked=targets.length===1
      radio.setAttribute('aria-label',target.branch)
      const bodyWrap=node('span',null,'ownerChoiceBody')
      bodyWrap.append(node('strong',target.branch),node('small',target.path,'mono'))
      label.append(radio,bodyWrap)
      choices.append(label)
    }
    targetField.append(choices)

    const idRow=node('div',null,'ownerGrid2')
    const squadBox=presetField('小队标识',defaultSquad,'default','text',{mono:true})
    const runBox=presetField('行动标识',defaultRun,defaultRun,'text',{mono:true})
    idRow.append(squadBox.box,runBox.box)
    const baseBox=presetField('基线提交（选填，留空自动取工作树分叉点）','','例如 main 或提交号','text',{mono:true})
    page('Legion 宿主客观验收',[
      node('p','宿主将在所选隔离工作树中独立运行冻结验收命令，并核对相对基线的改动；凡触碰受保护的门禁脚本、测试预期或小队配置文件，将标为「门禁被修改，需人工单审」。','ownerNote'),
      targetField,idRow,baseBox.box
    ],[
      back(),
      commit('运行宿主客观验收','legionVerify',()=>{
        const selected=choices.querySelector('input:checked')
        if(!selected)throw {code:'BAD_INPUT'}
        return {
          session,targetWorkspace:selected.value,
          squadId:squadBox.item.value.trim()||defaultSquad,
          runId:runBox.item.value.trim()||defaultRun,
          baseCommit:baseBox.item.value.trim()
        }
      })
    ])
  }
  async function legionAdopt(){
    resetViewClass()
    const legion=await service('legionState',{session})
    const reports=legion?.reports||[]
    if(!reports.length){
      page('记录交付采纳状态',[
        node('p','当前会话还没有可记录采纳状态的验收行动。请先在隔离工作树运行宿主客观验收。','ownerNote')
      ],[back()])
      return
    }
    const adoptText={pending:'待采纳',adopted:'已采纳',rejected:'已退回'}
    const keyOf=r=>`${r.squadId}\n${r.runId}`
    const requestedKey=typeof material==='string'&&reports.some(r=>keyOf(r)===material)?material:keyOf(reports[reports.length-1])
    let selectedKey=requestedKey
    const summaryBox=node('div',null,'ownerItem')
    const syncSummary=()=>{
      const cur=reports.find(r=>keyOf(r)===selectedKey)||reports[reports.length-1]
      summaryBox.replaceChildren(
        node('span','验收结论'),
        node('strong',`${cur.hostVerifyLabel||'未验收'} · 当前${adoptText[cur.adoptionState]||cur.adoptionState}`)
      )
    }
    const runPicker=picker('选择要更新的行动',reports.map(r=>({
      value:keyOf(r),
      label:`${r.squadId} / ${r.runId}`,
      hint:`${r.hostVerifyLabel||'未验收'} · ${adoptText[r.adoptionState]||r.adoptionState}`
    })),{value:selectedKey,onchange:v=>{ selectedKey=v; syncSummary() }})
    syncSummary()
    const runWrap=node('label','选择行动','ownerField')
    runWrap.append(runPicker)
    const resolveTarget=()=>{
      const cur=reports.find(r=>keyOf(r)===selectedKey)
      if(!cur)throw {code:'NOT_FOUND'}
      return {squadId:cur.squadId,runId:cur.runId}
    }
    page('记录交付采纳状态',[
      node('p','仅经宿主客观验收通过并由你标记为「已采纳」的行动，才计入有效交付。','ownerNote'),
      runWrap,summaryBox
    ],[
      back(),
      commit('标记已退回','legionAdopt',()=>({session,...resolveTarget(),adoptionState:'rejected'}),'secondary'),
      commit('标记已采纳','legionAdopt',()=>({session,...resolveTarget(),adoptionState:'adopted'}),'primary')
    ])
  }
  // M15 #338, Shiye R-14 / R-15, Workbench R-60. Independent write-side grant (longe.resource.write@1).
  async function resourceWriteGrant(){
    resetViewClass()
    const infoData=await call('resourceWriteProviders',{session})
    const providers=infoData.providers||[]
    const hasModel=!!infoData.modelLabel
    if(!providers.length){
      page('授权外部资料写入提议',[
        node('p','当前没有已接线的写入资源应用（longe.resource.write@1）。请先在应用管理中安装并确认接线。','ownerNote'),
        node('p','只读授权不会自动升级为写入授权。','ownerNote')
      ],[back()])
      return
    }
    let chosenProvider=providers[0]
    let chosenContainer=null, choice=null, listRequest=0
    const publisher=info('发布者指纹',chosenProvider.publisher)
    let containers=[]
    let loadError=''
    const containerArea=node('section')
    containerArea.setAttribute('aria-live','polite')
    const confirmBtn=commit('授权单本写入提议','resourceWriteGrant',()=>{
      if(!chosenProvider||!chosenContainer||!choice||!hasModel)throw {code:'BAD_INPUT'}
      return {
        session,
        providerKey:chosenProvider.appKey,
        choice,
        resourceId:chosenContainer.id,
        resourceLabel:chosenContainer.name,
        executor:infoData.executor||'longe'
      }
    })
    confirmBtn.disabled=true
    function renderContainers(){
      containerArea.textContent=''
      containerArea.append(node('h3','选择允许提议写入的单个容器'))
      if(loadError){
        containerArea.append(node('p',loadError,'ownerWarning'))
        confirmBtn.disabled=true
        return
      }
      if(!containers.length){
        containerArea.append(node('p','该应用中目前没有可写入的容器或笔记本。','ownerNote'))
        confirmBtn.disabled=true
        return
      }
      const counts=new Map()
      for(const c of containers)counts.set(c.name,(counts.get(c.name)||0)+1)
      const list=node('div',null,'ownerLines')
      for(const c of containers){
        const label=node('label',null,'ownerItem')
        const radio=node('input')
        radio.type='radio';radio.name='resourceWriteContainer';radio.value=c.id
        radio.checked=chosenContainer?.id===c.id
        radio.onchange=()=>{chosenContainer=c;confirmBtn.disabled=!hasModel||!choice}
        const dup=counts.get(c.name)>1?' · 同名区分':''
        label.classList.add('resourceChoice')
        const text=node('span')
        text.append(node('strong',c.name+' · '+c.itemCount+' 条'+dup),node('small','稳定编号 '+c.id))
        label.append(radio,text)
        list.append(label)
      }
      containerArea.append(list)
      confirmBtn.disabled=!hasModel||!chosenContainer||!choice
    }
    async function loadContainers(){
      const request=++listRequest, provider=chosenProvider
      publisher.lastElementChild.textContent=provider.publisher
      chosenContainer=null
      choice=null
      containers=[]
      loadError=''
      confirmBtn.disabled=true
      containerArea.textContent=''
      containerArea.append(node('p','正在读取可写入容器清单…','ownerNote'))
      try{
        const res=await call('resourceWriteContainers',{session,providerKey:provider.appKey,stamp:provider.stamp})
        if(closed||request!==listRequest)return
        if(res.provider?.appKey!==provider.appKey||res.provider?.appIdentity!==provider.appIdentity||
            res.provider?.appGeneration!==provider.appGeneration||!res.choice)throw {code:'STALE'}
        choice=res.choice
        containers=res.containers||[]
      }catch(e){
        if(closed||request!==listRequest)return
        loadError=explain(e)
      }
      renderContainers()
    }
    const provArea=node('section')
    provArea.append(node('h3','选择提供写入接口的应用'))
    const provList=node('div',null,'ownerLines')
    for(const [idx,p] of providers.entries()){
      const label=node('label',null,'ownerItem')
      label.classList.add('resourceChoice')
      const radio=node('input')
      radio.type='radio';radio.name='resourceWriteProvider';radio.value=p.appKey;radio.checked=idx===0
      radio.onchange=()=>{chosenProvider=p;loadContainers()}
      const st=p.usable
        ? (p.hasWorker?'后台程序已就绪':'页面已就绪')
        : p.statusCode==='PROVIDER_STOPPED'
          ? (p.hasWorker?'后台程序暂不可用':'页面未打开')
          : p.statusCode
      const tag=p.isBundled?'随附 · ':''
      label.append(radio,node('span',`${p.appName}（${tag}${p.appIdentity.split('@')[0]} · 代次 ${p.appGeneration} · ${st}）`))
      provList.append(label)
    }
    provArea.append(provList)
    const rows=[
      provArea,
      publisher,
      info('写入范围','仅限所选单个容器内的「修改已有条目」与「新增条目」，禁止删除；单条不超过 64 KiB，每轮最多挂 10 张待决差异卡。'),
      info('确认纪律','与只读授权完全独立。无论会话处于哪一档访问模式（含完全访问），每条写入都须由你在宿主受信差异卡上逐次点击接受后才落盘。'),
      !hasModel&&node('p','当前会话尚未选择模型，请先选择模型后再授权。','ownerWarning'),
      node('p','撤回授权或停用/更新提供方应用后，所有在途及待决写入提议立即作废，须重新申请。','ownerNote'),
      containerArea
    ]
    page('授权外部资料写入提议',rows,[back(),confirmBtn])
    await loadContainers()
  }
  async function resourceWriteRevoke(){
    resetViewClass()
    const st=await call('resourceWriteStatus',{session})
    if(!st.hasGrant){
      page('外部资料写入授权',[node('p','当前会话没有外部资源写入授权。','ownerNote')],[back()])
      return
    }
    const statusText={approved:'可用（仅允许提议，须逐次确认）',revoked:'已撤回',stale:'已失效（应用代次已变化）',void:'已失效（接线已断开）',stopped:'提供方暂不可用',expired:'已过期'}[st.status]||st.status
    page('撤回外部资料写入授权',[
      info('提供方',`${st.appName}（代次 ${st.appGeneration}）`),
      info('已授权容器',`${st.resourceLabel}（${st.resourceId}）`),
      info('当前状态',statusText),
      info('待决差异卡',`${st.pendingCount||0} 张`),
      node('p','撤回立即生效（即使本机处于存储暂停期间），新的写入提议立刻被拒，所有在途和待决差异卡立即作废，不会再落盘。','ownerWarning')
    ],[
      back(),
      commit('撤回写入授权','resourceWriteRevoke',()=>({session,grantId:st.grantId}),'remove')
    ])
  }
  // M15 #338, Shiye R-14 / R-15, Workbench R-60. Trusted Host diff card for longe.resource.write@1.
  // Before-text is fetched directly by Host from provider; acceptance happens strictly here on trusted click.
  async function resourceWriteReview(){
    resetViewClass()
    dialog.classList.add('ownerReview')
    const cardId=material
    if(!cardId)throw {code:'NOT_FOUND'}
    const statusLabels={
      pending:'待你确认（尚未写入）',
      accepted:'写入核对中',
      applied:'已写入提供方',
      rejected:'已拒绝（原文逐字未变）',
      voided:'已作废（未写入）',
      outcome_unknown:'结果不明（未自动重试）'
    }
    function renderCard(data,extraNotice=null){
      const isCreate=data.mode==='create'
      const pct=Math.round((data.changeRatio||0)*100)
      const deltaSign=data.charDelta>0?'+':''
      const mergedNote=(data.mergedEdits||1)>1?` · 已合并本卷 ${data.mergedEdits} 次提议`:''
      const spotCount=data.change?.spots?.length||0
      const spotNote=!isCreate&&spotCount>1?` · 共 ${spotCount} 处改动`:''
      const charText=isCreate
        ?`新增条目 · 共 ${data.afterChars} 字（+${data.afterChars} 字）`
        :`原文 ${data.beforeChars} 字 → 改后 ${data.afterChars} 字（${deltaSign}${data.charDelta} 字 · 约改动 ${pct}%${spotNote}${mergedNote}）`
      const statusText=statusLabels[data.status]||data.status
      const headMeta=node('div',null,'changeMeta')
      const headTop=node('div',null,'changeMetaTop')
      const titleLine=isCreate
        ?`新增：${data.afterTitle}`
        :(data.beforeTitle!==data.afterTitle?`${data.beforeTitle} → ${data.afterTitle}`:data.afterTitle)
      headTop.append(
        node('strong',titleLine,'changeFileName'),
        node('span',statusText,'changeStat'+(data.status==='applied'?' rwStatApplied':data.status==='outcome_unknown'||data.status==='voided'?' rwStatWarn':''))
      )
      headMeta.append(
        headTop,
        node('span',`${data.appName}（${data.appIdentity.split('@')[0]} · 代次 ${data.appGeneration}） · 容器「${data.containerName}」(${data.containerId}) · 条目 ${data.itemId}`,'changeFileBase'),
        node('span',charText,'changeFileBase')
      )
      const rows=[
        headMeta,
        info('发布者指纹',data.appPublisher),
        info('提议者',data.proposer),
        !isCreate&&data.beforeTitle!==data.afterTitle?info('标题变化',`原：${data.beforeTitle} → 改后：${data.afterTitle}`):null
      ]
      const noticeText=extraNotice||(data.status==='pending'?null:data.message)
      if(noticeText){
        const cls=data.status==='applied'||data.status==='rejected'?'ownerNote':'ownerWarning'
        rows.push(node('p',noticeText,cls))
      }
      if(!data.beforeBody&&!data.afterBody&&data.status!=='pending'){
        rows.push(node('p','正文仅在当次核对期间暂存于宿主内存；已结束的差异卡在会话轨迹中仅保留目标编号、字数变化、摘要与决定记录。','ownerNote'))
      }else if(isCreate){
        rows.push(...comparison({create:true,change:null},'',data.afterBody,'拟新增的全文'))
      }else if(data.majorChange){
        rows.push(
          node('p','改动超过原文一半，先展示字数变化与改后全文；需要逐行比对时可展开下方改前原文与逐行差异。','ownerNote'),
          (()=>{
            const sec=node('section',null,'after')
            sec.append(node('h3','改后全文（'+data.afterChars+' 字）'),node('pre',data.afterBody))
            return sec
          })(),
          details('展开查看改前原文与逐行差异',...comparison({create:false,change:data.change},data.beforeBody,data.afterBody,'改后全文'))
        )
      }else{
        rows.push(...comparison({create:false,change:data.change},data.beforeBody,data.afterBody,'改后全文'))
      }
      rows.push(details('摘要、回执与轨迹编号',
        info('差异卡编号',data.cardId),
        info('目标容器编号',data.containerId),
        info('目标条目编号',data.itemId),
        info('改前摘要',data.beforeDigest||'（新增无原摘要）'),
        info('提议内容摘要',data.proposedDigest),
        data.newDigest?info('写入后新摘要',data.newDigest):null,
        data.receiptId?info('一次性写入回执',data.receiptId):null,
        data.reconciledState?info('核对结论',data.reconciledState):null
      ))
      if(data.status==='pending'){
        rows.push(node('p','原文由宿主直接向提供方读取核验。仅在你点击「接受并写入」后才会携带一次性回执落盘；点击「拒绝」不会向提供方写入任何正文。','ownerNote'))
      }
      const actions=[]
      const closeBtn=node('button',data.status==='pending'?'稍后决定':'关闭','secondary')
      closeBtn.type='button'
      closeBtn.onclick=e=>{if(e.isTrusted)finish(data.status!=='pending')}
      if(data.status==='pending'){
        actions.push(
          closeBtn,
          button('拒绝',async()=>{
            const res=await call('resourceWriteDecide',{session,cardId:data.cardId,accept:false})
            if(res?.ok){finish(true);return}
            const refreshed=await call('resourceWriteCard',{session,cardId:data.cardId})
            renderCard(refreshed,res?.message||null)
          },'secondary',true),
          button('接受并写入',async()=>{
            const res=await call('resourceWriteDecide',{session,cardId:data.cardId,accept:true,proposedDigest:data.proposedDigest})
            if(res?.ok&&res.status==='applied'){finish(true);return}
            const refreshed=await call('resourceWriteCard',{session,cardId:data.cardId})
            renderCard(refreshed,res?.message||null)
          },'primary',true)
        )
      }else if(data.status==='outcome_unknown'){
        actions.push(
          closeBtn,
          button('核对最新摘要',async()=>{
            const res=await call('resourceWriteReconcile',{session,cardId:data.cardId})
            const refreshed=await call('resourceWriteCard',{session,cardId:data.cardId})
            renderCard(refreshed,res?.message||null)
          },'primary',true)
        )
      }else{
        actions.push(closeBtn)
      }
      page(isCreate?'核对外部资源新增差异':'核对外部资源写入差异',rows,actions)
    }
    const data=await call('resourceWriteCard',{session,cardId})
    renderCard(data)
  }
  // Not awaited: a view closed during its first read is over at once, however long that read takes.
  run(({agent,externalAgUi,materials,editor,review,publication,project,material:showMaterial,file:projectFile,export:exportSession,coldReview,hostVerify,background,normsCheckup,resourceGrant,resourceRevoke,resourceWriteGrant,resourceWriteRevoke,resourceWriteReview,taskBoardAuth,leadConfig,leadStop,legionConfig,legionVerify,legionAdopt})[view],true)
  return result
}
