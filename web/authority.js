import { showFile } from './files.js'

// W03, W06, W07, W09, D-40. Trusted controls live in the Host document. The sandbox can
// request a view by name, never supply its wording, checkboxes, credential or decision.
import { backdropClose, closePopup, entry, icon, node, picker, toggle } from './controls.js'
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
  NO_ROUTE:'请核对目的地并明确确认外发范围。',
  DENIED:'当前应用或材料没有这项授权。', BAD_PATH:'请选择本人拥有的普通目录和文件，不能包含链接或上级路径。',
  BAD_INPUT:'请核对选项和填写的内容。', STORAGE:'无法安全读取或保存。请检查路径、文件与可用空间。',
  CHANGED:'文件已经改变。请重新选择并审阅。', NOT_TEXT:'只支持有效的 UTF-8 文本文件。',
  LIMIT:'材料过大。请减少文件或缩短内容。', WORKSPACE:'一个会话只关联一个项目。请新建会话后选择其他项目。',
  RESULT_UNKNOWN:'写入结果待核对。请按原操作号检查，切勿重新写入。', NO_EDITOR:'请先安装并启用文档编辑。',
  CAPACITY:'所选内容超出模型的可用容量。请减少交接内容，或核对模型连接。',
  MODEL:'请先选择可用模型。', KEYCHAIN:'无法使用设备的安全存储。', BALANCE:'请先核实 Use balance 已关闭。',
  NO_KEYCHAIN:'当前设备没有可用的安全存储。', NO_CREDENTIAL:'请在设备上保存凭据。',
  CHECK_ACCOUNT:'请先检查账户并确认本次任务限额。', BAD_CREDENTIAL:'请核对输入，不能含空格或换行。',
  USAGE_LIMIT:'套餐窗口的可用额度不足。请稍后再检查。', UNSETTLED:'仍有用量待核对，已暂停新请求。',
  EXPIRED:'本次预览已过期。请重新提议。', OFFLINE:'与宿主失去连接。请先核对已保存的结果。',
  FOLDER:'项目文件夹已移动或改变，请重新选择。',
  UNSUPPORTED:'当前服务暂不支持所选模型或操作。', UNAVAILABLE:'此设备暂不支持系统选择器。可以手动填写路径。',
  AUTH:'凭据验证失败。', FORBIDDEN:'账户无权使用此服务或模型。', BUDGET:'请求超出已确认的额度。',
  STAGE:'请核对阶段、模型和会话，并明确复核上一阶段结果。', INSTRUCTIONS_LIMIT:'说明文件总量超过授权范围。',
  SUSPENDED:'这个提供方已停用。请先启用，或另选模型。', NO_SOURCE:'这条智能路由现在没有可用的来源。请核对来源，或另选模型。',
  SETTINGS:'设置未保存，请按提示修改。', RATE_LIMIT:'服务限流，请稍后再试。', SERVER:'模型服务暂不可用。',
  TIMEOUT:'连接超时。', TRANSPORT:'无法连接到服务。', REDIRECT:'服务要求跳转到其他地址，已拒绝。', MODEL_ERROR:'服务拒绝了这次请求。',
  REVOKED:'提供方或凭据已变更，原有授权已撤回。请重新核对。', CREDENTIAL_CHANGED:'凭据已变更，请重新核对模型与外发范围。',
  POPUP_BLOCKED:'系统阻止了打开新窗口。你可以继续在当前窗口审阅。'
}
const explain=e=>errors[e.code||e]||'这次操作未能确认。请关闭后检查会话记录。'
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
function menu(label,items){
  const box=node('div',null,'ownerField'),item=picker(label,items.map(([value,title])=>({value,label:title})))
  box.append(node('span',label),item)
  return {box,item}
}
function time(value){return new Date(value).toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit'})}
function facts(sources) {
  return sources.map(source=>info(source.name,source.digest))
}

export function dismissAuthority(owner){ sessions.get(owner)?.() }

/** One trusted view at a time. A view can name the next one, such as the picker opening the centre. */
export async function present(request) {
  const {owner,session,call,anchor}=request
  if(sessions.has(owner))return false
  const register=stop=>{if(stop)sessions.set(owner,stop);else sessions.delete(owner)}
  let next={view:request.view}
  for(;;){
    const {view,focus}=next
    next=null
    const result=view==='model'?await choose({call,explain,register,session,anchor,focus}):
      view==='models'?await centre({call,explain,register,focus,metered:session?()=>{next={view:'connection'}}:null}):
      view==='access'?await chooseAccess({call,explain,register,session,anchor,snapshot:request.snapshot}):
      await show({...request,view})
    next??=result?.view?result:null
    if(!next)return result
  }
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
    const foot=node('div',null,'apFoot')
    foot.hidden=true
    dialog.append(problem,list,foot)
    let closed=false,waiting=false,state=null,rows=[],at=0
    function close(value=false){
      if(closed)return
      closed=true
      removeEventListener('resize',place)
      closePopup()
      register(null)
      dialog.close()
      dialog.remove()
      resolve(value)
    }
    register(()=>close())
    dialog.oncancel=e=>{e.preventDefault();if(!closePopup(true))close()}
    backdropClose(dialog,()=>close())
    document.body.append(dialog)
    dialog.showModal()
    function place(){
      if(closed||!anchor)return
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
    function mark(i){
      if(!rows.length)return
      rows[at]?.el.classList.remove('active')
      at=(i+rows.length)%rows.length
      rows[at].el.classList.add('active')
      rows[at].el.focus({preventScroll:true})
    }
    async function select(mode){
      if(waiting||closed||!state)return
      const current=state.access==='read'?'plan':(state.access||'ask')
      if(mode===current){close(true);return}
      waiting=true
      problem.hidden=true
      dialog.setAttribute('aria-busy','true')
      try{
        await call('access',{session,expected:state.seq,mode})
        close(true)
      }catch(e){
        if(!closed){problem.textContent=explain(e);problem.hidden=false}
      }finally{waiting=false;dialog.removeAttribute('aria-busy')}
    }
    function render(){
      rows=[]
      list.replaceChildren()
      foot.replaceChildren()
      const current=state.access==='read'?'plan':(state.access||'ask')
      const locked=!state.access||state.busy
      if(locked){
        problem.textContent=explain(state.busy?'BUSY':'DENIED')
        problem.hidden=false
      }
      for(const opt of accessOptions){
        const el=node('button',null,'apRow'+(opt.danger?' caution':''))
        el.type='button'
        el.setAttribute('role','option')
        el.dataset.mode=opt.id
        el.setAttribute('aria-selected',String(opt.id===current))
        el.disabled=locked
        const text=node('span',null,'apText')
        text.append(node('strong',opt.label),node('small',opt.description))
        el.append(icon(opt.icon),text,icon('check'))
        const item={el,opt}
        el.onpointermove=()=>{const i=rows.indexOf(item);if(i>=0&&i!==at&&!el.disabled){rows[at]?.el.classList.remove('active');at=i;el.classList.add('active')}}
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
      if(!locked)mark(currentIndex>=0?currentIndex:0)
      else list.focus({preventScroll:true})
    }
    dialog.addEventListener('keydown',e=>{
      if(!e.isTrusted||!rows.length)return
      if(e.key==='ArrowDown'){e.preventDefault();mark(at+1)}
      else if(e.key==='ArrowUp'){e.preventDefault();mark(at-1)}
      else if(e.key==='Home'){e.preventDefault();mark(0)}
      else if(e.key==='End'){e.preventDefault();mark(rows.length-1)}
    })
    addEventListener('resize',place)
    list.append(node('p','正在读取…','uiEmpty'))
    place()
    snapshot().then(result=>{
      if(closed)return
      state=result
      render()
    }).catch(e=>{
      if(!closed){list.replaceChildren();problem.textContent=explain(e);problem.hidden=false}
    })
  })
}

async function show({owner,view,session,task,material,call,snapshot,pageName,onDetach}) {
  const dialog=node('dialog',null,'ownerSheet')
  dialog.setAttribute('aria-labelledby','authorityHeading')
  const heading=node('h2','正在核对…')
  heading.id='authorityHeading'
  const context=node('small','Longe Host　/　'+pageName)
  const title=node('div')
  title.append(context,heading)
  const exit=node('button','关闭','secondary')
  const barActions=node('div',null,'ownerBarActions')
  if(view==='review'&&typeof onDetach==='function'){
    const detachBtn=node('button','独立窗口审阅','secondary')
    detachBtn.type='button'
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
  let waiting=false,reading=false,done,closed=false,timer
  const result=new Promise(resolve=>{done=resolve})
  function finish(value=false){
    if(closed)return
    closed=true
    clearTimeout(timer)
    closePopup()
    sessions.delete(owner)
    dialog.close()
    dialog.replaceChildren()
    dialog.remove()
    done(value)
  }
  sessions.set(owner,finish)
  exit.onclick=()=>finish()
  dialog.oncancel=e=>{e.preventDefault();if(e.target===dialog&&!closePopup(true))finish()}
  backdropClose(dialog,()=>finish())
  dialog.addEventListener('keydown',e=>{
    if(e.key==='Enter' && e.target.matches('[data-confirm]'))e.preventDefault()
  })
  dialog.showModal()
  exit.focus()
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
    clearTimeout(timer)
    closePopup()
    heading.textContent=label
    body.replaceChildren(...rows.filter(Boolean))
    footer.replaceChildren(...actions.filter(Boolean))
    footer.hidden=!footer.childElementCount
    body.scrollTop=0
    exit.focus({preventScroll:true})
  }
  const back=()=>button('取消',()=>finish())
  const commit=(title,method,args,cls='primary')=>button(title,async()=>{
    await call(method,typeof args==='function'?args():args)
    finish(true)
  },cls,true)
  async function editor(){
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
      node('p','请选择这个会话原来的文件夹。选定后可以查看和读取文件，访问权限沿用「'+accessNames[state.access||'ask']+'」。目录已搬到别处时，请放回原处，或把它添加为新项目。'):
      node('p','默认使用「默认权限」：项目内查找与读取直接放行，写文件和运行命令由你逐次批准。可随时在输入框左下角切换为计划模式、允许编辑或完全访问。')],
      [back(),commit(again?'使用这个文件夹':'添加项目','project',()=>({session,expected:state.seq,root:root.item.value.trim()}))])
  }
  async function showMaterial(){
    const state=await snapshot()
    if(!state.sources.some(source=>source.id===material))throw {code:'STALE'}
    const value=await call('material',{session,id:material,revision:state.revision})
    page('已选材料',[info('文件',value.source.name),node('pre',value.text),info('原文件摘要',value.source.digest)],
      [back(),button('管理材料',materials)])
  }
  async function projectFile(){
    dialog.classList.add('ownerFile')
    showFile(await call('preview',{session,node:material}),{page,button})
  }
  async function exportSession(){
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
          all.item.checked=count===items.length
          all.item.indeterminate=count>0 && count<items.length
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

  // S-41. One change, shown as it will be applied. Refusing it lets the task go on.
  function action(data,decide){
    const rows=[info('项目',data.folder)]
    if(data.command)rows.push(info('限时',data.seconds+' 秒'),node('pre',data.command),
      node('p','命令以你的身份运行，没有沙箱，可能影响项目以外的内容。'))
    else{
      const panes=node('div',null,'ownerDiff')
      for(const [title,text,cls] of [!data.create&&['原文',data.before,'before'],
        [data.create?'拟新建的全文':'修改后的全文',data.after,'after']].filter(Boolean)){
        const box=node('section',null,cls)
        box.append(node('h3',title),node('pre',text))
        panes.append(box)
      }
      rows.push(info('文件',data.target),panes)
    }
    rows.push(node('p','仅限这一次。拒绝后任务继续，执行者会得知结果。关闭窗口保留待决定状态。'))
    page(data.command?'核对命令':data.create?'核对新文件':'核对文件修改',rows,[
      commit('拒绝','decide',decide(false),'secondary'),
      commit(data.command?'批准运行':'批准写入','decide',decide(true))
    ])
  }
  async function review(){
    const data=await call('review',{session,task})
    const decide=approve=>({session,task,decision:data.decision,approve})
    if(data.kind==='action')return action(data,decide)
    const plan=data.kind==='plan'
    const rows=[info('目标',data.target),info('模型',data.model)]
    if(plan)rows.push(node('pre',data.text),node('p','接受后继续起草，写入前还会请你核对完整内容。'))
    else {
      const comparison=node('div',null,'ownerDiff')
      function pane(title,text,cls){
        const box=node('section',null,cls)
        box.append(node('h3',title),node('pre',text))
        return box
      }
      if(!data.create)comparison.append(pane('原文',data.original,'before'))
      comparison.append(pane(data.create?'拟新建的全文':'拟替换的全文',data.proposed,'after'))
      rows.push(info('写入格式',data.fact.format+' · '+data.bytes+' 字节'),comparison,
        details('内容摘要和操作号',info('原版本',data.create?'不存在':data.fact.before),
          info('候选 SHA-256',data.fact.after),info('操作号',data.fact.id),info('审批指纹',data.decision)))
    }
    rows.push(details('材料来源',...facts(data.sources)),node('p','仅限本次，'+time(data.until)+' 到期。关闭窗口保留待决定状态。'))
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
    const {fact,text}=await call('publication',{session})
    page('已写入的文档',[info('文件',fact.target),node('pre',text),info('格式',fact.format),
      info('核对后的 SHA-256',fact.after),info('操作号',fact.id)])
  }
  async function connection(){
    const config=await call('connection')
    if(closed)return
    const backToModel=button('返回模型提供方',()=>finish({view:'models'}))
    if(!config.available){
      page('OpenCode Go 计量验收',[node('p','此设备当前没有可用的系统安全存储。可以继续留稿或查看已有会话。')],[backToModel])
      return
    }
    const labels={unconfigured:'未配置',unverified:'已保存在设备上，尚未核对',checking:'正在检查目录和额度…',
      verified:'已核对',stopped:'已停止',failed:'检查未通过'}
    const secret=field('OpenCode Go 密钥','只存入本机系统的安全存储','password')
    secret.item.setAttribute('autocapitalize','none')
    const update=async args=>{await call('credential',args);if(!closed)await connection()}
    const save=button(config.status==='unconfigured'?'保存到设备':'更换凭据',async()=>{
      const value=secret.item.value
      secret.item.value=''
      await update({action:'save',secret:value})
    },'secondary',true)
    const controls=group(save)
    if(config.status!=='unconfigured')controls.append(button('清除凭据',()=>update({action:'clear'}),'remove',true))
    const rows=[info('服务地址',config.destination),info('状态',labels[config.status]),
      config.issue && node('p',explain(config.issue),'ownerProblem'),secret.box,controls,
      node('p','请在本机输入，勿粘贴到聊天。更换或清除会撤回对应模型的授权。')]
    const plan=menu('账户套餐',[['go','Go'],['go-plus','Go Plus'],['go-teams','Go Teams']])
    plan.item.value=config.plan||'go'
    const balance=toggle('我已在 OpenCode 控制台核实 Use balance 已关闭。')
    const stop=button('停止在线调用',()=>update({action:'stop'}),'remove')
    const actions=[stop,backToModel]
    if(config.status==='checking'){
      timer=setTimeout(()=>{if(!closed)run(connection)},550)
    } else if(config.status!=='unconfigured') {
      rows.push(plan.box,balance.box,
        button('检查模型和额度',()=>update({action:'check',session,plan:plan.item.value,balanceOff:balance.item.checked})),
        node('p','只查询当前账户可用模型和额度，不发送会话内容。'))
    }
    if(config.meter?.requests){
      const meter=config.meter
      rows.push(info('本机计量',meter.requests+' 次 · 输入 '+meter.input+
        ' · 输出 '+meter.output+' · 套餐占额 '+meter.points.toFixed(5)+' 个百分点（含预留）'))
      const exportUsage=button('导出用量记录',()=>{
        const bytes=JSON.stringify({version:1,provider:'OpenCode Go',meter},null,2)
        const url=URL.createObjectURL(new Blob([bytes],{type:'application/json'}))
        const link=node('a')
        link.href=url
        link.download='Longe-模型用量.json'
        link.click()
        setTimeout(()=>URL.revokeObjectURL(url),2000)
      })
      rows.push(details('逐次用量',node('p','仅包含本机编号、时间、模型和计量等信息，不含密钥、原文、文件路径或请求头。'),
        exportUsage,...meter.attempts.slice().reverse().map(item=>{
          const actual=item.actual
          const reading=actual?'输入 '+actual.input+'（缓存 '+actual.cacheRead+'） · 输出 '+actual.output+
            '（含推理 '+actual.reasoning+'） · 套餐占用 '+actual.allowance+' 美元':
            (item.state==='assumed'?'按预留额计入 · ':'用量待核对 · 已预留 ')+item.reservedPoints.toFixed(5)+' 个百分点'
          return info('#'+item.number+' · '+item.model,reading)
        })))
    }
    if(config.meter?.blocked){
      rows.push(node('p',errors.UNSETTLED,'ownerProblem'))
      if(!config.inFlight){
        rows.push(node('p','没有收到最终用量的请求可以逐条按预留额计入。请先在 OpenCode 控制台核对。实际没有扣费的请求也会占用这部分额度，计入后无法改回，并需要重新检查模型和额度。'))
        for(const item of config.meter.attempts.filter(item=>item.state==='pending')){
          const sure=toggle('我已核对 #'+item.number+' · '+item.model+'，同意按预留的 '+item.reservedPoints.toFixed(5)+' 个百分点计入。')
          const section=node('section')
          section.append(sure.box,button('按预留额计入',()=>{
            if(!sure.item.checked)throw {code:'BAD_INPUT'}
            return update({action:'settle',number:item.number,confirmed:true})
          },'secondary',true))
          rows.push(section)
        }
      }
    }
    else if(config.status==='verified' && config.windows){
      const w=config.windows
      const chosen=menu('允许使用的模型',config.models.map(id=>[id,id]))
      const stage=menu('本次限额',[
        ['smokeA','首次校准 A · 1 次 · 2,048 入 / 512 出'],
        ['smokeB','校准 B · 1 次 · 2,048 入 / 512 出'],
        ['task','任务验收 · 最多 4 次 · 每次 4,096 入 / 1,024 出'],
        ['regression','回归验收 · 最多 6 次 · 每次 8,192 入 / 2,048 出'],
        ['resume','回归换模 · 用 B 接续上次 A，共用 6 次限额'],
        ['normal','日常任务 · 含重试最多 6 次 · 每次 8,192 入 / 2,048 出']
      ])
      const cap=field('本机累计套餐上限（百分点，最多 1）','1')
      cap.item.inputMode='decimal';cap.item.value='1'
      const ok=toggle('我已确认模型、计量和本次限额，允许下一项任务使用套餐。验收只使用合成项目。')
      const checked=toggle('已复核剩余用量和上一阶段结果，批准继续。')
      rows.push(info('当前已用', '5 小时 '+w.rolling+'% · 本周 '+w.weekly+'% · 本月 '+w.monthly+'%'),
        info('验收模型','A　'+config.calibration.first+' · B　'+config.calibration.second),
        chosen.box,stage.box,cap.box,node('p','批准后仍需确认模型并发送。验收任务不自动重试，用量缺失时暂停。从校准 B 开始，每项验收都要先复核上一阶段。'),
        checked.box,ok.box)
      actions.push(button('批准一次任务',async()=>{
        await call('credential',{action:'arm',session,model:chosen.item.value,
          stage:stage.item.value==='resume'?'regression':stage.item.value,resume:stage.item.value==='resume',
          cap:Number(cap.item.value),balanceOff:balance.item.checked,plan:plan.item.value,
          confirmed:ok.item.checked,rechecked:checked.item.checked})
        finish({view:'model',focus:chosen.item.value})
      },'primary',true))
    }
    page('OpenCode Go 计量验收',rows,actions)
  }
  await run(({materials,editor,connection,review,publication,project,material:showMaterial,file:projectFile,export:exportSession})[view],true)
  return result
}
