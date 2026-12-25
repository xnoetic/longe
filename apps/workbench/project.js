// S-40 to S-43, R-22, D-40. Cindy-style 4-tier permissions.
// The page only shows the current mode and tool results; the Host picker commits changes.
const modeNames={plan:'计划模式',read:'计划模式',ask:'默认权限',acceptEdits:'允许编辑',full:'完全访问'}
const modeIcons={plan:'plan',read:'plan',ask:'shield',acceptEdits:'edit',full:'alert'}
const openedCalls=new Set(),callOutputs=new Map(),loadingOutputs=new WeakMap()
let outputReqSeq=0
const projectIcons={find_files:'search',search_text:'search',read_file:'file',read_tool_output:'file',write_file:'edit',edit_file:'edit',run_command:'terminal'}
const isProjectTool=name=>Object.hasOwn(projectIcons,name)
function currentMode(){
  const raw=state?.access
  if(!raw)return 'ask'
  return raw==='read'?'plan':raw
}
function modeText(){return modeNames[currentMode()]||'默认权限'}
function renderMode(){
  const mode=currentMode(),text=modeText(),b=$('permissions')
  $('mode').textContent=text
  b.dataset.access=mode
  const stale=!!(state?.bound&&!state?.folder)
  b.dataset.staleFolder=stale?'true':''
  const first=b.firstElementChild,want=modeIcons[mode]||'shield'
  if(first?.dataset?.glyph!==want)first.replaceWith(symbol(want))
  b.setAttribute('aria-label','访问权限，当前'+text)
  if(isLocalAgent(activeAgentId())){
    $('mode').textContent='只看不写'
    b.title=activeAgent().label+' 还没有接上 Longe 的审批，所以只让它看，不让它改'
    b.setAttribute('aria-label','访问权限，只看不写')
    return
  }
  b.title=mode==='full'?'执行者可直接修改文件和运行命令':stale?'项目文件夹已移动或需要重新选择':'访问权限'
}
const missingOutputReasons={
  CLEANED:'完整输出已通过存储清理释放，不再保留原始内容。',
  REVOKED:'会话授权已撤回，完整输出不再可读。',
  STORAGE_PAUSED:'本机存储已暂停保护，完整输出未落盘，仅保留内联片段。',
  NOT_FOUND:'完整输出文件已不存在或已被移走。',
  DENIED:'当前会话无权读取这份完整输出。'
}
// Outputs stay in memory during this run; oversized command outputs also persist to ArtifactStore (D-84, #152).
async function loadOutput(row,box){
  if(loadingOutputs.has(box))return
  const from=session
  const key=from+'|'+row.call
  const req=++outputReqSeq
  loadingOutputs.set(box,req)
  try{
    if(!callOutputs.has(key)){
      const res=await call('output',{session:from,step:row.call})
      if(aborted||session!==from||!box.isConnected||loadingOutputs.get(box)!==req)return
      if(res.text==null){
        const reason=missingOutputReasons[res.status]||'内容不在会话记录里，重启或撤回后不再保留。'
        box.replaceChildren(node('p',reason,'secondary'))
        return
      }
      callOutputs.set(key,{text:res.text,status:res.status||null})
      if(callOutputs.size>60)callOutputs.delete(callOutputs.keys().next().value)
    }
    if(aborted||session!==from||!box.isConnected||loadingOutputs.get(box)!==req)return
    const {text,status}=callOutputs.get(key)
    // The full output could not be read back: what is shown is only the inline head and tail kept in memory.
    const partial=status?node('p','只显示内联片段：'+(missingOutputReasons[status]||'完整输出暂时无法读取。'),'secondary'):null
    const show=(...nodes)=>box.replaceChildren(...(partial?[partial]:[]),...nodes)
    const pre=node('pre')
    pre.tabIndex=0
    pre.setAttribute('aria-label',row.text+' 的内容')
    if(['write_file','edit_file'].includes(row.name)){
      for(const line of text.trimEnd().split('\n')){
        pre.append(node('span',line+'\n',line[0]==='+'?'added':line[0]==='-'?'removed':line.startsWith('@@')?'place':''))
      }
      show(pre)
      return
    }
    const lines=text.split('\n')
    pre.textContent=text
    if(row.name==='run_command'&&(lines.length>12||text.length>1024)){
      const bar=node('div',null,'outputFilter')
      const query=node('input')
      query.type='search'
      query.placeholder='在完整输出中查找…'
      query.setAttribute('aria-label','在完整输出中查找')
      const count=node('span','共 '+lines.length+' 行','outputCount')
      query.oninput=()=>{
        const needle=query.value.trim().toLocaleLowerCase()
        if(!needle){
          pre.textContent=text
          count.textContent='共 '+lines.length+' 行'
          return
        }
        const matched=[]
        for(let i=0;i<lines.length;i++){
          if(lines[i].toLocaleLowerCase().includes(needle))matched.push((i+1)+': '+lines[i])
        }
        pre.textContent=matched.length?matched.join('\n'):'（没有匹配的行）'
        count.textContent='命中 '+matched.length+' / '+lines.length+' 行'
      }
      bar.append(query,count)
      show(bar,pre)
      return
    }
    show(pre)
  }finally{
    if(loadingOutputs.get(box)===req)loadingOutputs.delete(box)
  }
}
function projectCall(row){
  const item=node('details',null,'callItem'),summary=node('summary'),box=node('div',null,'callOutput')
  const key=session+'|'+row.call
  summary.append(symbol(projectIcons[row.name]),node('span',row.text),node('small',row.phase),symbol('right'))
  if(row.failed)item.dataset.failed='true'
  item.append(summary,box,button('在轨迹中查看',()=>locateTrace(row),'textlink'))
  const load=()=>{if(item.open&&row.result&&!box.childElementCount)guard(()=>loadOutput(row,box))()}
  item.ontoggle=()=>{
    if(item.open)openedCalls.add(key);else openedCalls.delete(key)
    load()
  }
  item.open=openedCalls.has(key)
  return item
}
