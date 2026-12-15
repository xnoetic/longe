// S-50 to S-53, R-24. The project's files, for the owner to look at. This page holds names and
// opaque numbers only. Contents open in the Host's own page, and a mention carries just a place.
const noFolder={
  unbound:['这个会话还没有关联项目。添加项目后可以在这里查看文件。','添加项目'],
  moved:['项目目录不在原来的位置，或者权限已改变。放回原处后重新读取，或者重新选择目录。','选择目录'],
  closed:['重新打开 Longe 或撤回授权后，需要再选一次这个项目的目录。','选择目录'],
  readOnly:['这个会话只读，不能查看项目文件。']
}
const levelFailures={missing:'这个目录不在了，可能已被移动或删除。',notFolder:'这里已不是目录。',link:'这里已变成链接，没有跟随。',
  denied:'所有者或权限不符，不能读取。',changed:'读取期间目录发生了变化，请重新读取。',name:'名称含有不支持的字符。'}
const closedRows={private:'受保护的目录，不展开',name:'名称含有不支持的字符，不能打开',special:'不是普通文件，不能打开'}
const natural=new Intl.Collator('zh-CN',{numeric:true,sensitivity:'base'})
const FIRST_ROWS=300
let tree=null,treeView=null,filesStale=true,fileTimer,fileTag=0
const parentOf=path=>path.slice(0,Math.max(0,path.lastIndexOf('/')))
function staleFiles(){filesStale=true}
function newTree(){
  return {session,workspace:state.workspace||'',ignored:false,levels:new Map(),open:new Map(),current:'',
    reason:null,loading:false,query:'',matches:null,partial:false}
}
function projectFiles(){
  if(!treeView){
    treeView=node('section',null,'panelSection projectFiles')
    const head=node('div',null,'row between'),find=node('input')
    head.append(node('h3'),button('重新读取',()=>loadTree(),'textlink'))
    find.type='search';find.id='fileSearch';find.maxLength=160;find.autocomplete='off';find.spellcheck=false
    find.placeholder='按文件名搜索';find.setAttribute('aria-label','按文件名搜索')
    find.oninput=()=>{clearTimeout(fileTimer);fileTimer=setTimeout(guard(findFiles),140)}
    find.onkeydown=e=>{
      if(e.isComposing)return
      if(e.key==='Escape'&&find.value){e.preventDefault();find.value='';guard(findFiles)()}
      if(e.key==='ArrowDown'){e.preventDefault();treeView.querySelector('.fileFound,[role=treeitem][tabindex="0"]')?.focus()}
      if(e.key==='Enter'&&tree?.matches?.length&&tree.query===find.value.trim()){e.preventDefault();treeView.querySelector('.fileFound')?.click()}
    }
    const body=node('div',null,'fileBody')
    treeView.append(head,find,body)
  }
  treeView.querySelector('h3').textContent=state.bound?'项目文件 · '+projectTitle(state):'项目文件'
  const moved=tree?.workspace!==(state.workspace||'')
  if(moved)treeView.querySelector('input').value=''
  if(moved||tree.session!==session||tree.readOnly!==!!state.readOnly||filesStale){
    if(moved)tree=newTree()
    tree.session=session
    tree.readOnly=!!state.readOnly
    guard(loadTree)()
  }else renderFiles()
  return treeView
}
async function loadLevel(target,id){
  const result=await call('files',{session:target.session,...(id?{node:id}:{}),ignored:target.ignored})
  const known=target.levels.get(id)
  if(result.entries)result.entries.sort((a,b)=>(b.kind==='folder')-(a.kind==='folder')||natural.compare(a.name,b.name))
  target.levels.set(id,{...result,shown:known?.shown||FIRST_ROWS})
  return result
}
// Refresh in place. Opened folders stay open and the old rows stay until new ones arrive.
async function loadTree(){
  const target=tree
  filesStale=false
  if(!target)return
  if(!target.session||!state.bound){target.reason='unbound';target.levels.clear();return renderFiles()}
  target.loading=true
  renderFiles()
  try{
    const top=await loadLevel(target,'')
    target.reason=top.reason||null
    if(target.reason){target.levels.clear();target.matches=null}
    else await Promise.all([...target.open.keys()].map(id=>loadLevel(target,id).catch(()=>{
      target.open.delete(id);target.levels.delete(id)
    })))
  }finally{target.loading=false}
  if(tree!==target||aborted)return
  if(!target.reason&&target.query)return findFiles()
  renderFiles()
}
async function toggleFolder(row,open=!tree.open.has(row.id)){
  const target=tree
  if(!open)target.open.delete(row.id)
  else{
    target.open.set(row.id,row.path)
    renderFiles()
    try{await loadLevel(target,row.id)}
    catch(e){
      // A number from before a restart. Read the list again instead of guessing.
      target.open.delete(row.id)
      if(tree===target)await loadTree()
      throw e
    }
  }
  if(tree===target)renderFiles()
}
async function findFiles(){
  const target=tree,query=$('fileSearch').value.trim(),tag=++fileTag
  if(!target)return
  target.query=query
  if(!query||target.reason){target.matches=null;return renderFiles()}
  const result=await call('find',{session:target.session,query,tag})
  if(tree!==target||result.tag!==fileTag||aborted)return
  if(result.reason)return loadTree()
  target.matches=result.matches
  target.partial=result.partial
  renderFiles()
}
async function revealFolder(match){
  const target=tree
  $('fileSearch').value=''
  target.query='';target.matches=null
  const ids=[...match.parents,match.id],parts=match.path.split('/')
  ids.forEach((id,i)=>target.open.set(id,parts.slice(0,i+1).join('/')))
  target.current=match.id
  await loadTree()
  if(tree===target)focusRow(match.id)
}
function focusRow(id){
  const row=treeView.querySelector('[data-node="'+id+'"]')
  row?.focus({preventScroll:true})
  row?.scrollIntoView({block:'nearest'})
}
const mentionOf=(path,folder)=>{
  const place=path+(folder?'/':'')
  return /\s/.test(place)?'@"'+place+'"':'@'+place
}
function quoteFile(row){
  const at=input.selectionStart
  insertText((at&&!/\s/.test(input.value[at-1])?' ':'')+mentionOf(row.path,row.kind==='folder')+' ')
  resize()
  actions()
  toast('已把位置放进输入框，没有附上文件内容。')
}
const openFile=row=>present('file',row.id)
function fileRow(row,level){
  const item=node('div',null,'fileRow'),folder=row.kind==='folder',usable=!!row.id
  item.setAttribute('role','treeitem')
  item.setAttribute('aria-level',level)
  item.style.setProperty('--level',level-1)
  if(usable)item.dataset.node=row.id
  if(folder)item.setAttribute('aria-expanded',String(tree.open.has(row.id)))
  const why=row.kind==='link'?'链接，不跟随':closedRows[row.why]
  if(!usable)item.setAttribute('aria-disabled','true')
  item.classList.toggle('faint',!usable||!!row.ignored)
  item.title=row.path+(why?' · '+why:row.ignored?' · 按忽略规则收起':'')
  const mark=node('span',null,'fileMark')
  if(folder)mark.append(symbol('right'))
  item.append(mark,symbol(folder?'folder':'file'),node('span',row.name,'fileName'))
  if(why||row.ignored)item.append(node('small',row.kind==='link'?'链接':why?'不能打开':'已忽略'))
  item.tabIndex=-1
  if(usable){
    const quote=node('button','引用','fileQuote')
    quote.type='button'
    quote.tabIndex=-1
    quote.setAttribute('aria-label','引用 '+row.path)
    quote.title='把位置放进输入框'
    quote.onclick=guard(async e=>{e.stopPropagation();quoteFile(row)})
    item.append(quote)
    item.onclick=guard(async()=>{
      tree.current=row.id
      if(folder)await toggleFolder(row)
      else{renderFiles();await openFile(row)}
    })
  }
  return item
}
function treeRows(){
  const rows=[]
  const note=(text,level,cls='fileNote')=>{
    const line=node('p',text,cls)
    line.style.setProperty('--level',level-1)
    rows.push(line)
    return line
  }
  const add=(id,level)=>{
    const data=tree.levels.get(id)
    if(!data)return note('正在读取…',level)
    if(data.failure)return note(levelFailures[data.failure]||'无法读取这个目录。',level)
    if(!data.entries)return
    for(const row of data.entries.slice(0,data.shown)){
      rows.push(fileRow(row,level))
      if(row.kind==='folder'&&tree.open.has(row.id))add(row.id,level+1)
    }
    const rest=data.entries.length-data.shown
    if(rest>0){
      const line=note(null,level)
      line.append(button('再显示 '+Math.min(rest,FIRST_ROWS)+' 项（还有 '+rest+' 项）',()=>{data.shown+=FIRST_ROWS;renderFiles()},'textlink'))
    }
    if(data.truncated)note('条目太多，只列出了一部分。可以按文件名搜索。',level)
    if(!data.entries.length)note(data.hidden?'其余内容已按忽略规则收起':'空目录',level)
  }
  add('',1)
  return rows
}
function treeKeys(e){
  const item=e.target.closest('[role=treeitem]')
  if(!item||e.target!==item||e.ctrlKey||e.metaKey||e.altKey)return
  const all=[...e.currentTarget.querySelectorAll('[role=treeitem]')],at=all.indexOf(item)
  const level=el=>+el.getAttribute('aria-level'),open=item.getAttribute('aria-expanded')
  let next
  if(e.key==='ArrowDown')next=all[at+1]
  else if(e.key==='ArrowUp')next=all[at-1]
  else if(e.key==='Home')next=all[0]
  else if(e.key==='End')next=all.at(-1)
  else if(e.key==='ArrowRight'&&open==='true')next=all[at+1]&&level(all[at+1])>level(item)?all[at+1]:null
  else if(e.key==='ArrowLeft'&&open!=='true')next=all.slice(0,at).findLast(el=>level(el)<level(item))
  else if(e.key==='ArrowRight'&&open==='false'||e.key==='ArrowLeft'&&open==='true'||e.key==='Enter'||e.key===' '){e.preventDefault();item.click();return}
  else if(!['ArrowLeft','ArrowRight'].includes(e.key))return
  e.preventDefault()
  if(next){selectRow(e.currentTarget,next);next.focus({preventScroll:true});next.scrollIntoView({block:'nearest'})}
}
// One row takes part in the Tab order. Its mention button follows it.
function selectRow(list,item){
  for(const old of list.querySelectorAll('[role=treeitem][tabindex="0"],.fileQuote[tabindex="0"]'))old.tabIndex=-1
  item.tabIndex=0
  const quote=item.querySelector('.fileQuote')
  if(quote)quote.tabIndex=0
  if(item.dataset.node)tree.current=item.dataset.node
}
function foundRows(){
  if(!tree.matches.length)return [node('p','没有匹配的文件。收起的内容不在搜索范围内。','fileNote')]
  const list=node('ul',null,'fileResults')
  for(const row of tree.matches){
    const line=node('li'),open=button(row.name,()=>row.kind==='folder'?revealFolder(row):openFile(row),'fileFound')
    open.title=row.path
    const words=node('span',null,'fileName')
    words.append(node('span',row.name),node('small',parentOf(row.path)||'项目根目录'))
    open.replaceChildren(symbol(row.kind==='folder'?'folder':'file'),words)
    const quote=button('引用',()=>quoteFile(row),'fileQuote')
    quote.setAttribute('aria-label','引用 '+row.path)
    line.append(open,quote)
    list.append(line)
  }
  list.onkeydown=e=>{
    if(e.key!=='ArrowDown'&&e.key!=='ArrowUp')return
    const all=[...list.querySelectorAll('.fileFound')],at=all.indexOf(e.target.closest('li')?.firstChild)
    e.preventDefault()
    const next=all[at+(e.key==='ArrowDown'?1:-1)]
    if(next)next.focus()
    else if(e.key==='ArrowUp')$('fileSearch').focus()
  }
  return [list,...(tree.partial?[node('p','项目文件很多，只搜索了一部分。输入更完整的名称也可能找不到靠后的文件。','fileNote')]:[])]
}
function renderFiles(){
  if(!treeView||!tree)return
  const body=treeView.querySelector('.fileBody'),panel=$('sideContent'),top=panel.scrollTop
  const held=body.contains(document.activeElement)&&document.activeElement.closest('[data-node]')?.dataset.node
  treeView.setAttribute('aria-busy',String(tree.loading))
  $('fileSearch')?.toggleAttribute('hidden',!!tree.reason)
  treeView.querySelector('.between button').hidden=tree.reason==='unbound'||tree.reason==='readOnly'
  if(tree.reason){
    const [text,label]=noFolder[tree.reason]||noFolder.closed,tutorial=!!state.tutorial
    body.replaceChildren(node('p',text,'secondary'))
    if(label)body.append(button(tutorial?'选择材料':label,async()=>{
      await present(tutorial?'materials':'project')
      staleFiles();sideVersion='';renderPanel()
    },'outline'))
    return
  }
  if(tree.matches){body.replaceChildren(...foundRows());return}
  const list=node('div',null,'fileTree')
  list.setAttribute('role','tree')
  list.setAttribute('aria-label','项目文件')
  list.append(...treeRows())
  list.onkeydown=treeKeys
  list.addEventListener('focusin',e=>{const item=e.target.closest('[role=treeitem]');if(item)selectRow(list,item)})
  const current=tree.current&&list.querySelector('[data-node="'+tree.current+'"]')||list.querySelector('[role=treeitem]')
  if(current)selectRow(list,current)
  const hidden=[...tree.levels.values()].reduce((n,l)=>n+(l.hidden||0),0)
  body.replaceChildren(list)
  if(hidden||tree.ignored)body.append(button(tree.ignored?'收起忽略的内容':'显示忽略的内容（'+hidden+'）',()=>{
    tree.ignored=!tree.ignored
    return loadTree()
  },'textlink'))
  panel.scrollTop=top
  if(held)focusRow(held)
}

// S-52. The @ menu. Search runs in the executor, so rows arrive a moment after the key.
let fileHits={key:'',rows:[]},fileAsk=''
function atTrigger(prior){
  const quoted=prior.match(/(?:^|\s)@"([^"\n]{0,160})$/u),plain=prior.match(/(?:^|\s)@([^\s"]{0,160})$/u)
  return quoted?{sign:'@',term:quoted[1],lead:2}:plain?{sign:'@',term:plain[1],lead:1}:null
}
function fileChoices(term){
  if(!state.bound||!session)return []
  const key=session+'\n'+state.workspace+'\n'+term,fresh=fileHits.key===key
  if(!fresh&&fileAsk!==key){
    fileAsk=key
    call('find',{session,query:term}).then(result=>{
      if(fileAsk!==key||aborted)return
      fileHits={key,rows:result.matches||[],reason:result.reason}
      const now=atTrigger(input.value.slice(0,input.selectionStart))
      if(now?.term===term&&document.activeElement===input)suggestions(true)
    }).catch(()=>{}).finally(()=>{if(fileAsk===key)fileAsk=''})
  }
  if(fresh&&fileHits.reason&&fileHits.reason!=='readOnly')
    return [['选择项目目录…','重新选择后才能引用文件',()=>present(state.tutorial?'materials':'project')]]
  const word=term.toLocaleLowerCase(),granted=new Set(state.sources.map(m=>m.name))
  // Until the answer is in, keep the earlier rows that still fit.
  return (fresh?fileHits.rows:fileHits.rows.filter(r=>fileHits.key.startsWith(session+'\n'+state.workspace+'\n')&&
    r.path.toLocaleLowerCase().includes(word)&&word)).filter(r=>!granted.has(r.path)).slice(0,20).map(row=>{
    const folder=row.kind==='folder'
    return [row.name+(folder?'/':''),(parentOf(row.path)||'项目根目录')+(folder?' · 目录':' · 项目文件'),drill=>{
      if(folder&&drill===true){
        insertText((/\s/.test(row.path)?'@"':'@')+row.path+'/')
        suggestions()
      }else insertText(mentionOf(row.path,folder)+' ')
    }]
  })
}
