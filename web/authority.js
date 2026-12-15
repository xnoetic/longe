// W03, W06, W07, W09. Trusted controls live in the Host document. The sandbox can
// request a view by name, never supply its wording, checkboxes, credential or decision.
const sessions=new WeakMap()
const accessNames={read:'只读',ask:'逐次批准',full:'完全访问'}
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
  SETTINGS:'设置未保存，请按提示修改。', RATE_LIMIT:'服务限流，请稍后再试。', SERVER:'模型服务暂不可用。',
  TIMEOUT:'连接超时。', TRANSPORT:'无法连接到服务。', REDIRECT:'服务要求跳转到其他地址，已拒绝。', MODEL_ERROR:'服务拒绝了这次请求。',
  REVOKED:'提供方或凭据已变更，原有授权已撤回。请重新核对。', CREDENTIAL_CHANGED:'凭据已变更，请重新核对模型与外发范围。'
}
const explain=e=>errors[e.code||e]||'这次操作未能确认。请关闭后检查会话记录。'
function node(tag,text,cls){
  const e=document.createElement(tag)
  if(text!=null)e.textContent=text
  if(cls)e.className=cls
  return e
}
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
  const item=node(type==='textarea'?'textarea':'input')
  if(type!=='textarea')item.type=type
  item.setAttribute('aria-label',label)
  item.autocomplete=type==='password'?'new-password':'off'
  item.spellcheck=false
  item.placeholder=placeholder
  box.append(item)
  return {box,item}
}
function toggle(label,checked=false) {
  const box=node('label',null,'ownerCheck'),item=node('input')
  item.type='checkbox'
  item.checked=checked
  box.append(item,node('span',label))
  return {box,item}
}
function menu(label,items){
  const box=node('label',label,'ownerField'),item=node('select')
  for(const [value,title] of items)item.add(new Option(title,value))
  item.setAttribute('aria-label',label)
  box.append(item)
  return {box,item}
}
function time(value){return new Date(value).toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit'})}
function facts(sources) {
  return sources.map(source=>info(source.name,source.digest))
}

export function dismissAuthority(owner){ sessions.get(owner)?.() }

export async function present({owner,view,session,task,material,call,snapshot,pageName}) {
  if(sessions.has(owner))return false
  const dialog=node('dialog',null,'ownerSheet')
  dialog.setAttribute('aria-labelledby','authorityHeading')
  const heading=node('h2','正在核对…')
  heading.id='authorityHeading'
  const context=node('small','Longe Host　/　'+pageName)
  const title=node('div')
  title.append(context,heading)
  const exit=node('button','关闭','secondary')
  const bar=group(title,exit)
  bar.classList.add('ownerBar')
  const body=node('div',null,'ownerBody')
  const footer=node('div',null,'ownerActions')
  const problem=node('p',null,'ownerProblem')
  problem.setAttribute('role','alert')
  problem.hidden=true
  dialog.append(bar,body,problem,footer)
  document.body.append(dialog)
  let waiting=false,done,closed=false,timer,viewToken=0
  const openRoutes=new Set()
  const result=new Promise(resolve=>{done=resolve})
  function finish(value=false){
    if(closed)return
    closed=true
    clearTimeout(timer)
    sessions.delete(owner)
    dialog.close()
    dialog.replaceChildren()
    dialog.remove()
    done(value)
  }
  sessions.set(owner,finish)
  exit.onclick=()=>finish()
  dialog.oncancel=e=>{e.preventDefault();finish()}
  dialog.addEventListener('keydown',e=>{
    if(e.key==='Enter' && e.target.matches('[data-confirm]'))e.preventDefault()
  })
  dialog.showModal()
  exit.focus()
  async function run(action){
    if(waiting||closed)return
    waiting=true
    problem.hidden=true
    dialog.setAttribute('aria-busy','true')
    try { await action() }
    catch(e){if(!closed){problem.textContent=explain(e);problem.hidden=false}}
    finally { waiting=false; dialog.removeAttribute('aria-busy') }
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
    viewToken++
    clearTimeout(timer)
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
    const again=state.bound&&!state.folder
    if(state.bound&&!again||state.tutorial)throw {code:'WORKSPACE'}
    const root=field('项目文件夹','填写完整路径')
    const choose=button('选择文件夹',async()=>{
      const {root:path}=await call('picker',{session})
      if(path)root.item.value=path
    })
    // D-36. Choosing the folder is what opens it, so the default is stated here, before the choice.
    page(again?'重新选择项目文件夹':'添加项目',[root.box,choose,again?
      node('p','请选择这个会话原来的文件夹。访问模式沿用'+accessNames[state.access||'full']+'。'):
      node('p','默认完全访问：你发送任务后，执行者可以直接修改文件、运行命令，不逐次询问，读到的内容会发给你选用的模型。需要时在输入框下方改为逐次批准或只读。')],
      [back(),commit(again?'使用这个文件夹':'添加项目','project',()=>({session,expected:state.seq,root:root.item.value.trim()}))])
  }
  // R-22. The only place that changes the mode. The signed page can just ask to open it.
  async function access(){
    const state=await snapshot()
    if(!state.access||state.busy)throw {code:state.busy?'BUSY':'DENIED'}
    const about={read:'只能在项目里查找和读取，不能修改文件或运行命令。',
      ask:'在项目里查找和读取不询问。每次写文件或运行命令都由你核对。',
      full:'直接修改文件、运行命令，不询问，也不限于项目目录。命令以你的身份运行，没有沙箱，Longe 不能撤回已经生效的操作。'}
    const choices=node('div',null,'ownerChoices')
    choices.setAttribute('role','radiogroup')
    choices.setAttribute('aria-label','访问模式')
    for(const mode of ['read','ask','full']){
      const box=node('label'),item=node('input'),text=node('span')
      item.type='radio';item.name='access';item.value=mode;item.checked=mode===state.access
      text.append(node('strong',accessNames[mode]),node('small',about[mode]))
      box.append(item,text)
      choices.append(box)
    }
    page('访问模式',[choices,node('p','只影响这个会话，从下一次发送起生效。读到的内容会发给这个会话选用的模型。')],
      [back(),commit('使用这个模式','access',()=>({session,expected:state.seq,mode:choices.querySelector(':checked').value}))])
  }
  async function showMaterial(){
    const state=await snapshot()
    if(!state.sources.some(source=>source.id===material))throw {code:'STALE'}
    const value=await call('material',{session,id:material,revision:state.revision})
    page('已选材料',[info('文件',value.source.name),node('pre',value.text),info('原文件摘要',value.source.digest)],
      [back(),button('管理材料',materials)])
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
  const size=n=>n>=1000000?(Math.round(n/100000)/10)+'M':Math.round(n/1000)+'K'
  const effortLabels={off:'关闭',minimal:'极低',low:'低',medium:'中',high:'高',xhigh:'极高',max:'最高'}
  const effortName=e=>effortLabels[e]?`${effortLabels[e]}（${e}）`:e
  const apiLabels={'openai-completions':'OpenAI Chat Completions','anthropic-messages':'Anthropic Messages'}
  const regionLabels={cn:'国内',global:'国际'}
  function sortModels(list){
    return list.slice().sort((a,b)=>(b.recommended?1:0)-(a.recommended?1:0))
  }
  function populateModelSelect(select,models,query='',keepId=''){
    const term=query.trim().toLocaleLowerCase()
    const filtered=term?models.filter(m=>[m.modelName,m.modelId,m.id,m.providerLabel,m.provider,m.label]
      .some(v=>v&&v.toLocaleLowerCase().includes(term))):models
    select.replaceChildren()
    if(!filtered.length){
      const empty=new Option('没有匹配的模型','')
      empty.disabled=true
      select.append(empty)
      return filtered
    }
    const groups=new Map()
    for(const m of filtered){
      const name=m.providerLabel||(m.external?m.destination.split(' · ')[0]:'本机练习')
      if(!groups.has(name))groups.set(name,[])
      groups.get(name).push(m)
    }
    for(const [name,items] of groups){
      const g=node('optgroup')
      g.label=name
      for(const m of sortModels(items)){
        const baseName=m.modelName||m.label
        const cap=m.external&&m.capacity>0?'　'+size(m.capacity)+' 上下文':''
        const missing=m.key==='missing'?'（未保存密钥）':''
        const prefix=m.recommended?'★ ':''
        g.append(new Option(prefix+baseName+cap+missing,m.id))
      }
      select.append(g)
    }
    if(keepId&&filtered.some(m=>m.id===keepId))select.value=keepId
    else select.value=select.options[0]?.value||''
    return filtered
  }
  async function model(){
    const data=await call('handoff',{session})
    if(closed)return
    if(!data.models.length) {
      page('模型与交接',[node('p','暂时没有可用模型，可以继续留稿。添加模型提供方并保存密钥后即可选择。'),
        button('管理模型提供方',()=>providers())],[back()])
      return
    }
    // D-30. Grouped by provider, as in the legacy and DSH pickers. The default is only preselected.
    const rows=[]
    if(!data.hasProviders){
      const callout=node('div',null,'ownerNotice warn')
      callout.append(
        node('p','尚未添加模型提供方。添加 DeepSeek、OpenAI、Anthropic、预置或自定义服务并保存密钥后即可用于日常任务。'),
        group(button('添加模型提供方',()=>providers(),'secondary')))
      rows.push(callout)
    }
    const selector=menu('下一次任务使用的模型',[])
    selector.item.dataset.modelPicker='true'
    const preferred=[
      data.model,
      data.default,
      data.models.find(m=>m.source==='provider'&&m.key!=='missing')?.id,
      data.models.find(m=>m.source==='provider')?.id
    ].find(id=>id&&data.models.some(m=>m.id===id))||data.models[0].id
    populateModelSelect(selector.item,data.models,'',preferred)
    if(data.models.length>8){
      const filter=field('筛选模型','按名称、编号或提供方搜索','search')
      const count=node('span','','ownerSub')
      count.hidden=true
      filter.box.append(count)
      filter.item.oninput=()=>{
        const keep=selector.item.value
        const matched=populateModelSelect(selector.item,data.models,filter.item.value,keep)
        const hasQuery=!!filter.item.value.trim()
        count.textContent=hasQuery?`匹配 ${matched.length} / ${data.models.length} 个模型`:''
        count.hidden=!hasQuery
        describe()
      }
      rows.push(filter.box)
    }
    const effort=menu('推理强度',[])
    const effortSlot=node('div')
    effortSlot.hidden=true
    const meta=node('div',null,'ownerMetaCard')
    const choices=data.history.map(item=>({seq:item.seq, ...toggle('#'+item.seq+'　'+item.text)}))
    const send=toggle('允许把勾选的历史和接下来的任务发给所选服务。已发送的内容无法收回。')
    function refreshEffort(next){
      const list=next?.reasoningEfforts||[]
      if(!list.length){
        effort.item.replaceChildren()
        effortSlot.replaceChildren()
        effortSlot.hidden=true
        return
      }
      const def=next.defaultReasoningEffort
      effort.item.replaceChildren(
        new Option('跟随模型默认'+(def?'（'+effortName(def)+'）':''),''),
        ...list.map(e=>new Option(effortName(e),e)))
      if(data.default===next.id&&data.defaultEffort&&list.includes(data.defaultEffort))effort.item.value=data.defaultEffort
      else effort.item.value=''
      if(effort.box.parentNode!==effortSlot)effortSlot.replaceChildren(effort.box)
      effortSlot.hidden=false
    }
    function renderMeta(next){
      meta.replaceChildren()
      if(!next){
        meta.append(node('p','没有匹配的模型，请调整筛选条件。'))
        send.box.hidden=true
        send.item.checked=false
        return
      }
      if(!next.external){
        meta.append(node('p','仅在本机按会议室材料练习，不连接在线模型。'))
        return
      }
      meta.append(node('p','目的地　'+next.destination))
      const specs=[]
      if(next.capacity>0)specs.push('上下文 '+size(next.capacity))
      if(next.reserve>0)specs.push('单次输出最多 '+size(next.reserve))
      const list=next.reasoningEfforts||[]
      if(list.length){
        const activeEffort=effort.item.value||next.defaultReasoningEffort
        if(activeEffort)specs.push('推理强度 '+effortName(activeEffort))
      }
      if(specs.length)meta.append(node('p',specs.join(' · '),'ownerSub'))
      if(next.description)meta.append(node('p',next.description,'ownerSub'))
      if(next.key==='missing'){
        const warn=node('div',null,'ownerNotice warn')
        warn.append(node('p','该提供方尚未保存密钥，确认前请先在本机保存。'),
          group(button('去保存密钥',()=>providers(next.provider),'secondary')))
        meta.append(warn)
      }else if(next.source==='opencode-go'&&!(next.capacity>0)){
        const warn=node('div',null,'ownerNotice warn')
        warn.append(node('p','OpenCode Go 计量验收需先检查账户并批准本次限额。'),
          group(button('打开 OpenCode Go 计量验收',connection,'secondary')))
        meta.append(warn)
      }
    }
    function describe(){
      const next=data.models.find(m=>m.id===selector.item.value)
      refreshEffort(next)
      renderMeta(next)
      send.box.hidden=!next?.external
      send.item.checked=false
    }
    selector.item.onchange=describe
    effort.item.onchange=()=>renderMeta(data.models.find(m=>m.id===selector.item.value))
    describe()
    const history=node('section',null,'ownerHandoff')
    history.append(node('h3','选择要交接的内容'),...choices.map(c=>c.box))
    rows.push(
      selector.box,effortSlot,meta,group(button('管理模型提供方',()=>providers())),
      choices.length?history:node('p','当前没有可交接的历史。'),
      node('p','只带走你选中的原文。模型的内部状态、凭据和文件授权不会交接。切换后请重新选择材料。确认后，此模型也会成为新会话的默认选择。'),
      send.box)
    page('模型与交接',rows,[back(),commit('确认使用','route',()=>{
      const selected=data.models.find(m=>m.id===selector.item.value)
      if(!selected)throw {code:'MODEL'}
      if(selected.external && !send.item.checked)throw {code:'NO_ROUTE'}
      const payload={session,model:selected.id,external:selected.external,expected:data.seq,
        references:choices.filter(c=>c.item.checked).map(c=>c.seq)}
      if(selected.reasoningEfforts?.length){
        payload.setReasoningEffort=true
        payload.reasoningEffort=effort.item.value||null
      }
      return payload
    })])
  }

  // D-30. Providers follow the longe-legacy settings page and DSH Settings → Models: built-in
  // kinds, shipped templates or a custom endpoint; one device-stored key per provider; models from
  // the catalogue, the endpoint's own list, or typed in; and the default for new sessions.
  async function providers(focusRoute=null,flash=''){
    const data=await call('providers')
    if(closed)return
    if(focusRoute)openRoutes.add(focusRoute)
    const update=async(args,keepRoute=args.route||null,okText='')=>{
      let failed=false
      try{await call('provider',args)}
      catch(e){
        failed=true
        if(e.code!=='SETTINGS')throw e
      }finally{
        if(!closed)await providers(keepRoute,failed?'':okText)
      }
    }
    const rows=[]
    if(flash){
      const ok=node('div',null,'ownerNotice ok')
      ok.append(node('p',flash))
      rows.push(ok)
    }
    if(data.issue)rows.push(node('p','设置文件有误，已停用全部提供方：'+data.issue,'ownerProblem'))
    if(!data.available)rows.push(node('p','此设备当前没有可用的系统安全存储，只能使用本机无需密钥的服务。'))
    const all=(data.providers||[]).flatMap(p=>p.models.map(m=>({
      ...m,provider:p.route,providerLabel:p.label,modelName:m.name,modelId:m.model,
      capacity:m.contextWindow,external:true,key:p.key
    })))
    if(all.length){
      const section=node('section',null,'ownerHandoff')
      const currentDefault=data.default?all.find(x=>x.id===data.default.id):null
      const defSummary=currentDefault
        ? `${currentDefault.modelName} · ${currentDefault.providerLabel}`+(data.default.reasoningEffort?`（推理：${effortName(data.default.reasoningEffort)}）`:'')
        : '尚未设置（确认使用模型时会自动记住）'
      section.append(node('h3','新会话默认模型'),info('当前默认',defSummary))
      const pick=menu('选择默认模型',[])
      const initialDefault=currentDefault?.id||all.find(m=>m.key!=='missing')?.id||all[0].id
      populateModelSelect(pick.item,all,'',initialDefault)
      if(all.length>8){
        const defFilter=field('筛选默认模型','按名称、编号或提供方搜索','search')
        defFilter.item.oninput=()=>{
          populateModelSelect(pick.item,all,defFilter.item.value,pick.item.value)
          efforts()
        }
        section.append(defFilter.box)
      }
      const effort=menu('默认推理强度',[])
      const efforts=()=>{
        const m=all.find(x=>x.id===pick.item.value)
        if(!m||!m.reasoningEfforts.length){
          effort.box.hidden=true
          effort.item.replaceChildren()
          return
        }
        effort.box.hidden=false
        effort.item.replaceChildren(
          new Option('跟随模型默认'+(m.defaultReasoningEffort?'（'+effortName(m.defaultReasoningEffort)+'）':''),''),
          ...m.reasoningEfforts.map(e=>new Option(effortName(e),e)))
        if(data.default?.id===m.id && data.default.reasoningEffort)effort.item.value=data.default.reasoningEffort
      }
      pick.item.onchange=efforts
      efforts()
      const defActions=group(button('设为默认',()=>{
        const m=all.find(x=>x.id===pick.item.value)
        if(!m)throw {code:'MODEL'}
        return update({action:'default',provider:m.provider,model:m.model,reasoningEffort:effort.item.value||null},null,'已更新新会话默认模型。')
      },'secondary',true))
      if(data.default)defActions.append(button('清除默认',()=>update({action:'default',provider:null,model:null,reasoningEffort:null},null,'已清除默认模型。'),'secondary',true))
      section.append(pick.box,effort.box,defActions,node('p','新会话打开「模型与交接」时预选这个模型。外发前仍需你确认目的地和交接内容。'))
      rows.push(section)
    }
    const runningRoutes=[]
    for(const p of data.providers||[]){
      const ready=p.key!=='missing'&&p.models.length>0
      const badgeText=p.key==='missing'?'待填密钥':!p.models.length?'无模型':'已就绪'
      const box=node('details',null,'ownerProvider')
      const sum=node('summary')
      const title=node('span',null,'ownerProviderTitle')
      title.append(node('strong',p.label),node('span',badgeText,'ownerBadge '+(ready?'ok':'warn')),
        node('span',p.models.length+' 个模型','ownerProviderMeta'))
      sum.append(title)
      box.append(sum)
      box.open=focusRoute===p.route||openRoutes.has(p.route)||p.key==='missing'||!p.models.length||p.discovery?.state==='done'
      box.ontoggle=()=>{if(box.open)openRoutes.add(p.route);else openRoutes.delete(p.route)}
      const inner=node('div',null,'ownerProviderBody')
      const keyText={saved:'已保存在本机安全存储',missing:'尚未保存',none:'本机服务，无需密钥'}[p.key]
      inner.append(
        info('标识',p.route),
        info('协议',apiLabels[p.api]?`${apiLabels[p.api]}（${p.api}）`:p.api),
        info('地址',p.baseUrl),
        info('凭据',keyText),
        info('自动重试',p.maxRetries===0?'关闭（0 次）':'最多 '+p.maxRetries+' 次（normal）'))
      if(p.key!=='none'||data.available){
        const secret=field(p.label+' 密钥',p.key==='none'?'本机服务通常无需密钥，需要鉴权时可填入':'只存入本机系统的安全存储','password')
        secret.item.setAttribute('autocapitalize','none')
        const keys=group(button(p.key==='saved'?'更换密钥':'保存到设备',async()=>{
          const value=secret.item.value
          secret.item.value=''
          await update({action:'key',route:p.route,secret:value},p.route,`已保存 ${p.label} 密钥。`)
        },'secondary',true))
        if(p.key==='saved')keys.append(button('清除密钥',()=>update({action:'clearKey',route:p.route},p.route,`已清除 ${p.label} 密钥。`),'remove',true))
        inner.append(secret.box,keys)
      }
      const current=p.models.map(m=>m.model)
      const sortedModels=sortModels(p.models)
      inner.append(node('h3',`模型目录（${p.models.length} 个）`))
      if(p.models.length){
        const list=node('ul',null,'ownerModelList')
        const renderModels=(filterText='')=>{
          list.replaceChildren()
          const q=filterText.trim().toLocaleLowerCase()
          const shown=q?sortedModels.filter(m=>m.name.toLocaleLowerCase().includes(q)||m.model.toLocaleLowerCase().includes(q)):sortedModels
          if(!shown.length){
            list.append(node('li','没有匹配的模型。','ownerModelRow ownerSub'))
            return
          }
          for(const m of shown){
            const row=node('li',null,'ownerModelRow')
            const main=node('div',null,'ownerModelMain')
            const nameRow=node('div',null,'ownerModelName')
            nameRow.append(node('span',m.name+(m.name!==m.model?'（'+m.model+'）':'')))
            if(m.recommended)nameRow.append(node('span','推荐','ownerBadge rec'))
            const specParts=[size(m.contextWindow)+' 上下文','输出 '+size(m.maxTokens)]
            if(m.reasoningEfforts.length)specParts.push('推理 '+m.reasoningEfforts.map(e=>effortLabels[e]||e).join('/'))
            main.append(nameRow,node('span',specParts.join(' · '),'ownerModelSpec'))
            const removeBtn=button('移除',()=>update({action:'models',route:p.route,models:current.filter(id=>id!==m.model)},
              p.route,`已移除模型 ${m.model}。`),'mini',true)
            removeBtn.setAttribute('aria-label','移除模型 '+m.model)
            row.append(main,removeBtn)
            list.append(row)
          }
        }
        if(p.models.length>8){
          const modelFilter=field('筛选当前模型','按名称或编号过滤','search')
          modelFilter.item.oninput=()=>renderModels(modelFilter.item.value)
          inner.append(modelFilter.box)
        }
        renderModels()
        inner.append(list)
      }else{
        inner.append(node('p','还没有可选模型。点「获取可用模型」拉取服务端列表，或在下方手动输入模型 ID。'))
      }
      const discovery=p.discovery
      if(discovery?.state==='running'){
        runningRoutes.push(p.route)
        inner.append(node('p','正在向服务获取可用模型…'))
      }
      else if(discovery?.state==='failed')inner.append(node('p','获取失败：'+explain(discovery.issue),'ownerProblem'))
      else if(discovery?.state==='done'){
        const found=node('section',null,'ownerHandoff')
        if(!discovery.models.length){
          found.append(node('h3','服务未返回可用模型'),node('p','可以在下方手动输入模型 ID 添加。'),
            group(button('收起',()=>update({action:'dismissDiscovery',route:p.route},p.route))))
        }else{
          const picks=discovery.models.map(id=>({id,...toggle(id,current.includes(id))}))
          const listWrap=node('div',null,'ownerLines')
          listWrap.append(...picks.map(x=>x.box))
          const summary=node('span','','ownerSub')
          const refreshCount=()=>{
            const checked=picks.filter(x=>x.item.checked).length
            summary.textContent=`已勾选 ${checked} / ${picks.length} 个模型`
          }
          listWrap.onchange=refreshCount
          refreshCount()
          found.append(node('h3',`服务返回 ${picks.length} 个模型`),summary)
          if(picks.length>8){
            const findFound=field('筛选返回的模型','输入编号关键词','search')
            findFound.item.oninput=()=>{
              const q=findFound.item.value.trim().toLocaleLowerCase()
              for(const x of picks)x.box.hidden=!!q&&!x.id.toLocaleLowerCase().includes(q)
            }
            found.append(findFound.box)
          }
          const bulk=group(
            button('全选当前',()=>{for(const x of picks)if(!x.box.hidden)x.item.checked=true;refreshCount()}),
            button('清空当前',()=>{for(const x of picks)if(!x.box.hidden)x.item.checked=false;refreshCount()}))
          found.append(bulk,listWrap,group(
            button('使用勾选的模型',()=>update({action:'models',route:p.route,
              models:[...current.filter(id=>!discovery.models.includes(id)),...picks.filter(x=>x.item.checked).map(x=>x.id)]},
              p.route,`已更新 ${p.label} 模型列表。`),'primary',true),
            button('收起',()=>update({action:'dismissDiscovery',route:p.route},p.route))))
        }
        inner.append(found)
      }
      const typed=field('手动添加模型 ID','例如 deepseek-v4-pro')
      const modelActions=group(
        button('添加模型',()=>{
          const id=typed.item.value.trim()
          if(!id)throw {code:'BAD_INPUT'}
          if(current.includes(id))return providers(p.route,`模型 ${id} 已在 ${p.label} 列表中。`)
          return update({action:'models',route:p.route,models:[...current,id]},p.route,`已添加模型 ${id}。`)
        },'secondary',true),
        button('获取可用模型',()=>update({action:'discover',route:p.route},p.route)))
      if(p.hasCustomModels&&p.hasCatalogDefault)
        modelActions.append(button('恢复预置目录',()=>update({action:'resetModels',route:p.route},p.route,`已恢复 ${p.label} 预置目录。`),'secondary',true))
      modelActions.append(button('移除提供方',()=>{
        openRoutes.delete(p.route)
        return update({action:'remove',route:p.route},null,`已移除提供方 ${p.label}。`)
      },'remove',true))
      inner.append(typed.box,modelActions)

      // Structured connection & retry settings so common edits never need raw JSON.
      const editName=field('显示名称（可选）',p.label)
      editName.item.value=p.displayName||''
      const editUrl=field('服务地址（留空使用默认）',p.defaultBaseUrl||'https://…/v1')
      editUrl.item.value=p.profile?.baseURL||p.profile?.baseUrl||''
      const editApi=menu('协议',[['openai-completions','OpenAI Chat Completions'],['anthropic-messages','Anthropic Messages']])
      editApi.item.value=p.api
      const editRetries=menu('最大自动重试（R-9）',[
        ['0','0 次（不重试）'],['1','1 次'],['2','2 次'],['3','3 次'],['4','4 次'],['5','5 次（默认）']])
      editRetries.item.value=String(p.maxRetries)
      const connStack=node('div',null,'ownerSubStack')
      connStack.append(editName.box,editUrl.box,editApi.box,editRetries.box,
        group(button('保存连接设置',()=>{
          const next=JSON.parse(JSON.stringify(p.profile||{}))
          const name=editName.item.value.trim()
          if(name)next.displayName=name;else delete next.displayName
          delete next.baseUrl
          const urlVal=editUrl.item.value.trim()
          if(urlVal)next.baseURL=urlVal;else delete next.baseURL
          if(editApi.item.value!==p.api||next.api)next.api=editApi.item.value
          const retries=Number(editRetries.item.value)
          if(retries!==5||next.retryPolicy)next.retryPolicy={mode:'normal',maxRetries:retries}
          return update({action:'save',route:p.route,profile:next},p.route,`已保存 ${p.label} 连接设置。`)
        },'secondary',true)))
      const connBox=details('连接与重试设置',connStack)
      connBox.className='ownerSubDetails'
      inner.append(connBox)

      const raw=field('高级设置（JSON）','','textarea')
      raw.item.value=JSON.stringify(p.profile,null,2)
      raw.item.rows=8
      const advStack=node('div',null,'ownerSubStack')
      advStack.append(
        node('p','格式同 longe-legacy 的 providers 与 DSH 的 llm-pi-ai 配置：kind、api、baseURL、headers、models、modelMap、compat、modelCompat、defaultContextWindow、defaultMaxOutputTokens、retryPolicy。密钥不能写在这里。'),
        raw.box,group(button('保存设置',()=>{
          let profile
          try{profile=JSON.parse(raw.item.value)}catch{throw {code:'BAD_INPUT'}}
          return update({action:'save',route:p.route,profile},p.route,`已保存 ${p.label} 高级设置。`)
        },'secondary',true)))
      const advBox=details('高级设置',advStack)
      advBox.className='ownerSubDetails'
      inner.append(advBox)
      box.append(inner)
      rows.push(box)
    }

    // Add a provider: built-in kinds, grouped shipped templates, or a custom endpoint.
    const kinds=data.kinds.filter(k=>!k.added&&k.id!=='openai-compatible')
    const templates=data.templates.filter(t=>!t.added)
    const choice=menu('提供方或预置模板',[])
    const addGroup=(label,items)=>{
      if(!items.length)return
      const g=node('optgroup')
      g.label=label
      for(const [val,title] of items)g.append(new Option(title,val))
      choice.item.append(g)
    }
    addGroup('内置提供方',kinds.map(k=>['kind:'+k.id,k.name]))
    addGroup('本机服务（无需密钥）',templates.filter(t=>!t.requiresApiKey).map(t=>['template:'+t.id,t.name]))
    addGroup('预置服务 · 国内',templates.filter(t=>t.requiresApiKey&&t.regionHint==='cn').map(t=>['template:'+t.id,t.name]))
    addGroup('预置服务 · 国际',templates.filter(t=>t.requiresApiKey&&t.regionHint!=='cn')
      .map(t=>['template:'+t.id,t.name+(t.regionHint&&regionLabels[t.regionHint]?'（'+regionLabels[t.regionHint]+'）':'')]))
    addGroup('自定义服务',[['custom','自定义 OpenAI 兼容或 Anthropic 兼容服务']])

    const route=field('标识','小写字母、数字和短横线，例如 acme')
    const customName=field('显示名称（可选）','例如 公司网关')
    const url=field('服务地址','https://…/v1')
    const protocol=menu('协议',[['openai-completions','OpenAI Chat Completions'],['anthropic-messages','Anthropic Messages']])
    const addSecret=field('API 密钥（可选，直接存入本机安全存储）','留空也可添加后再保存','password')
    addSecret.item.setAttribute('autocapitalize','none')
    const hint=node('p','','ownerSub')
    function shape(){
      const [type,id]=choice.item.value.split(':')
      const template=data.templates.find(t=>t.id===id)
      const isCustom=type==='custom'
      route.box.hidden=customName.box.hidden=protocol.box.hidden=!isCustom
      url.box.hidden=!(isCustom||template?.needsBaseUrl||template?.baseUrlEditable)
      url.item.placeholder=template?.baseUrl||'https://…/v1'
      url.item.value=''
      addSecret.box.hidden=!data.available||(type==='template'&&!template?.requiresApiKey)
      if(type==='template'){
        const parts=[template.baseUrl,template.models+' 个预置模型',template.requiresApiKey?'需保存密钥':'无需密钥']
        if(template.baseUrlEditable&&!template.needsBaseUrl)parts.push('服务地址可留空使用默认值')
        if(template.needsBaseUrl)parts.push('需先替换地址中的占位符')
        if(template.docsUrl)parts.push(template.docsUrl)
        hint.textContent=parts.join(' · ')
      }else if(type==='kind'){
        const k=data.kinds.find(x=>x.id===id)
        hint.textContent=(k.baseUrl||'')+' · '+(apiLabels[k.api]||k.api)+' · 需保存密钥'
      }else{
        hint.textContent='只允许 HTTPS；本机服务（127.0.0.1 / localhost）可以使用 HTTP。'
      }
    }
    choice.item.onchange=shape
    shape()
    const add=node('section',null,'ownerHandoff')
    add.append(node('h3','添加模型提供方'),choice.box,hint,route.box,customName.box,url.box,protocol.box,addSecret.box,
      group(button('添加',async()=>{
        const [type,id]=choice.item.value.split(':')
        const profile={}
        const urlVal=url.item.value.trim()
        if(urlVal)profile.baseURL=urlVal
        let targetRoute=id
        if(type==='custom'){
          targetRoute=route.item.value.trim()
          const displayName=customName.item.value.trim()
          if(displayName)profile.displayName=displayName
          Object.assign(profile,{kind:'openai-compatible',api:protocol.item.value})
        }
        const secretVal=addSecret.item.value
        addSecret.item.value=''
        let saved=false
        try{
          await call('provider',{action:'save',route:targetRoute,profile})
          saved=true
          if(secretVal)await call('provider',{action:'key',route:targetRoute,secret:secretVal})
        }catch(e){
          if(e.code!=='SETTINGS'){
            if(saved&&!closed)await providers(targetRoute)
            throw e
          }
          if(!closed)await providers(saved?targetRoute:null)
          return
        }
        if(!closed)await providers(targetRoute,secretVal?'已添加提供方并保存密钥。':'已添加提供方。')
      },'primary',true)))
    rows.push(add,node('p','请在本机输入密钥，勿粘贴到聊天。更换、清除密钥或修改提供方会撤回正在使用它的任务。'))
    page('模型提供方',rows,[button('返回模型选择',model),button('OpenCode Go 计量验收',connection)])
    if(data.rejected){
      problem.textContent='未保存：'+data.rejected
      problem.hidden=false
    }
    if(runningRoutes.length){
      const token=viewToken
      const poll=async()=>{
        if(closed||viewToken!==token)return
        try{
          const latest=await call('providers')
          if(closed||viewToken!==token)return
          const stillRunning=runningRoutes.every(r=>latest.providers?.find(p=>p.route===r)?.discovery?.state==='running')
          if(!stillRunning){
            const finished=runningRoutes.find(r=>latest.providers?.find(p=>p.route===r)?.discovery?.state!=='running')
            await run(()=>providers(finished||null))
            return
          }
        }catch{return}
        if(!closed&&viewToken===token)timer=setTimeout(poll,700)
      }
      timer=setTimeout(poll,700)
    }
  }

  async function connection(){
    const config=await call('connection')
    if(closed)return
    const backToModel=button('返回模型提供方',()=>providers())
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
      const cap=field('本机累计套餐上限（百分点，最多 1）','1','number')
      cap.item.step='0.01';cap.item.min='0.01';cap.item.max='1';cap.item.value='1'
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
        await model()
        const dropdown=body.querySelector('select[data-model-picker]')||body.querySelector('select')
        dropdown.value=chosen.item.value
        dropdown.dispatchEvent(new Event('change'))
      },'primary',true))
    }
    page('OpenCode Go 计量验收',rows,actions)
  }
  await run(({materials,editor,model,review,publication,project,access,material:showMaterial,export:exportSession})[view])
  return result
}
