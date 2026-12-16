// S-40 to S-43, R-22, D-40. Cindy-style 4-tier permissions.
// The page only shows the current mode and tool results; the Host picker commits changes.
const modeNames={plan:'计划模式',read:'计划模式',ask:'默认权限',acceptEdits:'允许编辑',full:'完全访问'}
const modeIcons={plan:'plan',read:'plan',ask:'shield',acceptEdits:'edit',full:'alert'}
const openedCalls=new Set(),callOutputs=new Map()
const projectIcons={find_files:'search',search_text:'search',read_file:'file',write_file:'edit',edit_file:'edit',run_command:'terminal'}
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
  b.title=mode==='full'?'执行者可直接修改文件和运行命令':stale?'重启后需要重新选择项目文件夹':'访问权限'
}
// Outputs live only in this run of the agent. A missing one is said to be missing.
async function loadOutput(row,box){
  const key=session+'|'+row.call
  if(!callOutputs.has(key)){
    const {text}=await call('output',{session,step:row.call})
    if(text==null){box.replaceChildren(node('p','内容不在会话记录里，重启或撤回后不再保留。','secondary'));return}
    callOutputs.set(key,text)
    if(callOutputs.size>60)callOutputs.delete(callOutputs.keys().next().value)
  }
  const text=callOutputs.get(key)
  const pre=node('pre')
  pre.tabIndex=0
  pre.setAttribute('aria-label',row.text+' 的内容')
  if(['write_file','edit_file'].includes(row.name))for(const line of text.trimEnd().split('\n')){
    pre.append(node('span',line+'\n',line[0]==='+'?'added':line[0]==='-'?'removed':line.startsWith('@@')?'place':''))
  }else pre.textContent=text
  box.replaceChildren(pre)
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
