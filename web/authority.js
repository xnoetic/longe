// W03, W06, W07, W09. Trusted controls live in the Host document. The sandbox can
// request a view by name, never supply its wording, checkboxes, credential or decision.
const sessions=new WeakMap()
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
  UNSUPPORTED:'当前服务暂不支持所选模型或操作。', UNAVAILABLE:'此设备暂不支持系统选择器。可以手动填写路径。',
  AUTH:'凭据验证失败。', FORBIDDEN:'账户无权使用此服务或模型。', BUDGET:'请求超出已确认的额度。',
  STAGE:'请核对阶段、模型和会话，并明确复核上一阶段结果。', INSTRUCTIONS_LIMIT:'说明文件总量超过授权范围。',
  SETTINGS:'设置未保存，请按提示修改。', RATE_LIMIT:'服务限流，请稍后再试。', SERVER:'模型服务暂不可用。',
  TIMEOUT:'连接超时。', TRANSPORT:'无法连接到服务。', REDIRECT:'服务要求跳转到其他地址，已拒绝。', MODEL_ERROR:'服务拒绝了这次请求。'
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
  let waiting=false,done,closed=false,timer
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
    if(state.bound||state.tutorial)throw {code:'WORKSPACE'}
    const root=field('项目文件夹','填写完整路径')
    const choose=button('选择文件夹',async()=>{
      const {root:path}=await call('picker',{session})
      if(path)root.item.value=path
    })
    page('添加项目',[root.box,choose,node('p','只关联目录，不读取文件、不授予写入或发送权限。')],
      [back(),commit('添加项目','project',()=>({session,expected:state.seq,root:root.item.value.trim()}))])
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

  async function review(){
    const data=await call('review',{session,task})
    const decide=approve=>({session,task,decision:data.decision,approve})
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
    page(plan?'核对计划':data.create?'核对新文档':'核对文档修改',rows,[
      commit(plan?'拒绝计划':'拒绝修改','decide',decide(false),'secondary'),
      commit(plan?'接受计划':'批准写入','decide',decide(true))
    ])
  }
  async function publication(){
    const {fact,text}=await call('publication',{session})
    page('已写入的文档',[info('文件',fact.target),node('pre',text),info('格式',fact.format),
      info('核对后的 SHA-256',fact.after),info('操作号',fact.id)])
  }
  const size=n=>n>=1000000?(Math.round(n/100000)/10)+'M':Math.round(n/1000)+'K'
  async function model(){
    const data=await call('handoff',{session})
    if(!data.models.length) {
      page('模型与交接',[node('p','暂时没有可用模型，可以继续留稿。添加模型提供方并保存密钥后即可选择。'),
        button('管理模型提供方',providers)],[back()])
      return
    }
    // D-30. Grouped by provider, as in the legacy and DSH pickers. The default is only preselected.
    const selector=menu('下一次任务使用的模型',[])
    const groups=new Map()
    for(const m of data.models){
      const name=m.external?m.destination.split(' · ')[0]:'本机练习'
      if(!groups.has(name)){const g=node('optgroup');g.label=name;groups.set(name,g);selector.item.append(g)}
      groups.get(name).append(new Option(m.label+(m.external&&m.capacity>0?'　'+size(m.capacity)+' 上下文':''),m.id))
    }
    const preferred=[data.model,data.default].find(id=>data.models.some(m=>m.id===id))
    if(preferred)selector.item.value=preferred
    const choices=data.history.map(item=>({seq:item.seq, ...toggle('#'+item.seq+'　'+item.text)}))
    const dest=node('p')
    const send=toggle('允许把勾选的历史和接下来的任务发给所选服务。已发送的内容无法收回。')
    function describe(){
      const next=data.models.find(m=>m.id===selector.item.value)
      dest.textContent=next.external?'目的地　'+next.destination+(next.capacity>0?'　·　上下文 '+size(next.capacity)+'，单次输出最多 '+size(next.reserve):''):
        '仅在本机按会议室材料练习，不连接在线模型。'
      send.box.hidden=!next.external
      send.item.checked=false
    }
    selector.item.onchange=describe
    describe()
    const history=node('section',null,'ownerHandoff')
    history.append(node('h3','选择要交接的内容'),...choices.map(c=>c.box))
    page('模型与交接',[
      selector.box,dest,button('管理模型提供方',providers),
      choices.length?history:node('p','当前没有可交接的历史。'),
      node('p','只带走你选中的原文。模型的内部状态、凭据和文件授权不会交接。切换后请重新选择材料。确认后，此模型也会成为新会话的默认选择。'),
      send.box
    ],[back(),commit('确认使用','route',()=>{
      const model=selector.item.value
      const external=data.models.find(m=>m.id===model).external
      if(external && !send.item.checked)throw {code:'NO_ROUTE'}
      return {session,model,external,expected:data.seq,references:choices.filter(c=>c.item.checked).map(c=>c.seq)}
    })])
  }

  // D-30. Providers follow the longe-legacy settings page and DSH Settings → Models: built-in
  // kinds, shipped templates or a custom endpoint; one device-stored key per provider; models from
  // the catalogue, the endpoint's own list, or typed in; and the default for new sessions.
  async function providers(){
    const data=await call('providers')
    if(closed)return
    const update=async args=>{try{await call('provider',args)}finally{if(!closed)await providers()}}
    const rows=[]
    if(data.issue)rows.push(node('p','设置文件有误，已停用全部提供方：'+data.issue,'ownerProblem'))
    if(data.rejected)rows.push(node('p','未保存：'+data.rejected,'ownerProblem'))
    if(!data.available)rows.push(node('p','此设备当前没有可用的系统安全存储，只能使用本机无需密钥的服务。'))
    const all=(data.providers||[]).flatMap(p=>p.models.map(m=>({...m,provider:p.route,label:p.label})))
    if(all.length){
      const pick=menu('新会话默认模型',all.map(m=>[m.id,m.name+' · '+m.label]))
      const effort=menu('推理强度',[])
      if(data.default && all.some(m=>m.id===data.default.id))pick.item.value=data.default.id
      const efforts=()=>{
        const m=all.find(x=>x.id===pick.item.value)
        effort.item.replaceChildren(new Option('模型默认'+(m.defaultReasoningEffort?'（'+m.defaultReasoningEffort+'）':''),''),
          ...m.reasoningEfforts.map(e=>new Option(e,e)))
        if(data.default?.id===m.id && data.default.reasoningEffort)effort.item.value=data.default.reasoningEffort
        effort.box.hidden=!m.reasoningEfforts.length
      }
      pick.item.onchange=efforts
      efforts()
      const section=node('section',null,'ownerHandoff')
      section.append(pick.box,effort.box,group(button('设为默认',()=>{
        const m=all.find(x=>x.id===pick.item.value)
        return update({action:'default',provider:m.provider,model:m.model,reasoningEffort:effort.item.value||null})
      },'secondary',true)),node('p','新会话打开「模型与交接」时预选这个模型。外发前仍需你确认目的地和交接内容。'))
      rows.push(section)
    }
    let polling=false
    for(const p of data.providers||[]){
      const keyText={saved:'已保存在设备上',missing:'尚未保存',none:'不需要'}[p.key]
      const box=details(p.label+'　·　'+p.models.length+' 个模型　·　密钥'+keyText)
      box.open=p.key==='missing'||!p.models.length||p.discovery?.state==='done'
      box.append(info('标识',p.route),info('地址',p.baseUrl),info('协议',p.api))
      if(p.key!=='none'||data.available){
        const secret=field(p.label+' 密钥','只存入本机系统的安全存储','password')
        secret.item.setAttribute('autocapitalize','none')
        const keys=group(button(p.key==='saved'?'更换密钥':'保存到设备',async()=>{
          const value=secret.item.value
          secret.item.value=''
          await update({action:'key',route:p.route,secret:value})
        },'secondary',true))
        if(p.key==='saved')keys.append(button('清除密钥',()=>update({action:'clearKey',route:p.route}),'remove',true))
        box.append(secret.box,keys)
      }
      const list=node('ul')
      for(const m of p.models)list.append(node('li',m.name+(m.name!==m.model?'（'+m.model+'）':'')+'　'+size(m.contextWindow)+
        ' 上下文 · 输出 '+size(m.maxTokens)+(m.reasoningEfforts.length?' · 推理 '+m.reasoningEfforts.join('/'):'')))
      box.append(p.models.length?list:node('p','还没有可选模型。获取可用模型或手动添加。'))
      const current=p.models.map(m=>m.model)
      const discovery=p.discovery
      if(discovery?.state==='running'){polling=true;box.append(node('p','正在获取可用模型…'))}
      else if(discovery?.state==='failed')box.append(node('p','获取失败：'+explain(discovery.issue),'ownerProblem'))
      else if(discovery?.state==='done'){
        const picks=discovery.models.map(id=>({id,...toggle(id,current.includes(id))}))
        const found=node('section',null,'ownerHandoff')
        found.append(node('h3','服务返回 '+picks.length+' 个模型'),...picks.map(x=>x.box),
          group(button('使用勾选的模型',()=>update({action:'models',route:p.route,
            models:[...current.filter(id=>!discovery.models.includes(id)),...picks.filter(x=>x.item.checked).map(x=>x.id)]}),'secondary',true)))
        box.append(found)
      }
      const typed=field('添加模型 ID','例如 deepseek-v4-pro')
      box.append(typed.box,group(
        button('添加',()=>{
          const id=typed.item.value.trim()
          if(!id)throw {code:'BAD_INPUT'}
          return update({action:'models',route:p.route,models:[...current,id]})
        },'secondary',true),
        button('获取可用模型',()=>update({action:'discover',route:p.route})),
        button('移除提供方',()=>update({action:'remove',route:p.route}),'remove',true)))
      const raw=field('高级设置（JSON）','','textarea')
      raw.item.value=JSON.stringify(p.profile,null,2)
      raw.item.rows=8
      box.append(details('高级设置',node('p','格式同 longe-legacy 的 providers 与 DSH 的 llm-pi-ai 配置：kind、api、baseURL、headers、models、modelMap、compat、modelCompat、defaultContextWindow、defaultMaxOutputTokens、retryPolicy。密钥不能写在这里。'),
        raw.box,group(button('保存设置',()=>{
          let profile
          try{profile=JSON.parse(raw.item.value)}catch{throw {code:'BAD_INPUT'}}
          return update({action:'save',route:p.route,profile})
        },'secondary',true))))
      rows.push(box)
    }
    // Add a provider: a built-in kind, a shipped template, or a custom endpoint.
    const kinds=data.kinds.filter(k=>!k.added&&k.id!=='openai-compatible')
    const templates=data.templates.filter(t=>!t.added)
    const choice=menu('添加模型提供方',[
      ...kinds.map(k=>['kind:'+k.id,k.name]),
      ...templates.map(t=>['template:'+t.id,t.name+(t.regionHint?'（'+t.regionHint+'）':'')]),
      ['custom','自定义 OpenAI 兼容或 Anthropic 兼容服务']])
    const route=field('标识','小写字母、数字和短横线，例如 acme')
    const url=field('服务地址','https://…/v1')
    const protocol=menu('协议',[['openai-completions','OpenAI Chat Completions'],['anthropic-messages','Anthropic Messages']])
    const hint=node('p')
    function shape(){
      const [type,id]=choice.item.value.split(':')
      const template=data.templates.find(t=>t.id===id)
      route.box.hidden=protocol.box.hidden=type!=='custom'
      url.box.hidden=!(type==='custom'||template?.needsBaseUrl)
      url.item.placeholder=template?.baseUrl||'https://…/v1'
      hint.textContent=type==='template'?template.baseUrl+' · '+template.models+' 个预置模型'+(template.docsUrl?' · '+template.docsUrl:''):
        type==='kind'?(data.kinds.find(k=>k.id===id).baseUrl||''):'只允许 HTTPS，本机服务可以用 HTTP。'
    }
    choice.item.onchange=shape
    shape()
    const add=node('section',null,'ownerHandoff')
    add.append(choice.box,hint,route.box,url.box,protocol.box,group(button('添加',()=>{
      const [type,id]=choice.item.value.split(':')
      const profile={}
      if(url.item.value.trim())profile.baseURL=url.item.value.trim()
      if(type==='custom'){
        Object.assign(profile,{kind:'openai-compatible',api:protocol.item.value})
        return update({action:'save',route:route.item.value.trim(),profile})
      }
      return update({action:'save',route:id,profile})
    },'primary',true)))
    rows.push(add,node('p','请在本机输入密钥，勿粘贴到聊天。更换、清除密钥或修改提供方会撤回正在使用它的任务。'))
    if(polling)timer=setTimeout(()=>{if(!closed)run(providers)},700)
    page('模型提供方',rows,[button('返回模型选择',model),button('OpenCode Go 计量验收',connection)])
  }

  async function connection(){
    const config=await call('connection')
    if(closed)return
    const backToModel=button('返回模型提供方',providers)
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
        const dropdown=body.querySelector('select')
        dropdown.value=chosen.item.value
        dropdown.dispatchEvent(new Event('change'))
      },'primary',true))
    }
    page('OpenCode Go 计量验收',rows,actions)
  }
  await run(({materials,editor,model,review,publication,project,material:showMaterial,export:exportSession})[view])
  return result
}
