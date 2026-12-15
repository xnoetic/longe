const byId=id=>document.getElementById(id)
const clamp=(n,min,max)=>Math.max(min,Math.min(max,n))

// D-27/D-28. Only opaque identities select a session or a project. This view
// owns layout and navigation, never a draft, an authorization or a clipboard.
export function sessionNavigation({button,node,icon,mark,select}) {
  const projects=byId('projects'),start=byId('newSession')
  const collapsed=new Set(),chosen=new Set()
  let owner,previous,previousRows,current,rows=[],tag=0,query='',multi=false,order=[],waiting
  const key='longe:session-view'
  const choices={
    grouping:['分组方式',['project','按项目'],['tree','按项目树'],['single','单列表']],
    sorting:['排序方式',['manual','手动排序（此窗口）'],['updated','最近更新'],['created','最近创建']],
    archive:['筛选会话',['hide','隐藏已归档'],['all','全部对话（显示已归档）'],['only','仅显示已归档']]
  }
  const view={grouping:'project',sorting:'updated',archive:'hide'}
  try {
    const saved=JSON.parse(localStorage.getItem(key))
    for (const [k,[,...options]] of Object.entries(choices))
      if (options.some(([v])=>v===saved?.[k])) view[k]=saved[k]
  } catch { /* Unavailable storage cannot block a user from opening a session. */ }

  function action(label,glyph,invoke,cls='icon') {
    const b=button(null,invoke,cls)
    b.append(icon(glyph))
    b.setAttribute('aria-label',label)
    b.title=label
    return b
  }
  const heading=node('div',null,'navHeading')
  const searchBox=node('div',null,'navSearch')
  const search=node('input')
  search.id='findSessions'
  search.type='search'
  search.placeholder='搜索会话内容'
  search.maxLength=160
  search.setAttribute('aria-label',search.placeholder)
  searchBox.append(icon('search'),search,action('关闭搜索','close',()=>toggleSearch(false)))
  searchBox.hidden=true
  const finder=action('搜索会话','search',()=>toggleSearch(searchBox.hidden))
  const selector=action('多选会话','select',()=>toggleSelect(!multi))
  const settings=action('视图选项','adjust',()=>viewMenu())
  const add=action('添加项目','add-folder',()=>select({action:'addProject'}))
  finder.setAttribute('aria-controls',search.id)
  finder.setAttribute('aria-expanded','false')
  selector.setAttribute('aria-pressed','false')
  settings.setAttribute('aria-haspopup','menu')
  heading.append(node('h2','项目'),finder,selector,settings,add)
  const batch=node('div',null,'navBatch')
  batch.hidden=true
  const items=node('div',null,'navItems')
  const status=node('p',null,'emptyNav')
  status.setAttribute('role','status')
  const menu=node('div')
  menu.id='projectMenu'
  menu.popover='auto'
  menu.setAttribute('role','menu')
  projects.append(heading,searchBox,batch,items,status,menu)
  let anchor
  function showMenu(trigger,options) {
    if (menu.matches(':popover-open')) menu.hidePopover()
    anchor=trigger
    menu.setAttribute('aria-label',trigger.title)
    menu.replaceChildren()
    for(const item of options.filter(Boolean)){
      if(typeof item==='string'){menu.append(node('h3',item));continue}
      const [label,invoke,checked,disabled]=item
      const b=button(label,()=>{
        menu.hidePopover()
        anchor?.focus({preventScroll:true})
        return invoke()
      })
      b.setAttribute('role',checked==null?'menuitem':'menuitemradio')
      if(checked!=null)b.setAttribute('aria-checked',String(checked))
      if(checked)b.append(icon('done'))
      b.disabled=!!disabled
      menu.append(b)
    }
    menu.showPopover()
    const r=trigger.getBoundingClientRect(),w=menu.offsetWidth,h=menu.offsetHeight
    menu.style.left=clamp(r.right-w,8,innerWidth-w-8)+'px'
    menu.style.top=clamp(r.bottom+h+6>innerHeight?r.top-h-4:r.bottom+4,8,innerHeight-h-8)+'px'
    menu.querySelector('button:enabled')?.focus({preventScroll:true})
  }
  menu.onkeydown=e=>{
    const buttons=[...menu.querySelectorAll('button:enabled')],i=buttons.indexOf(e.target)
    if(e.key==='Escape'){
      e.preventDefault();menu.hidePopover();anchor?.focus({preventScroll:true})
    }
    if(!['ArrowUp','ArrowDown','Home','End'].includes(e.key))return
    e.preventDefault()
    buttons[e.key==='Home'?0:e.key==='End'?buttons.length-1:(i+buttons.length+(e.key==='ArrowDown'?1:-1))%buttons.length]?.focus()
  }
  function viewMenu(){
    showMenu(settings,Object.entries(choices).flatMap(([k,[title,...options]])=>
      [title,...options.map(([v,label])=>[label,()=>{
        view[k]=v
        try { localStorage.setItem(key,JSON.stringify(view)) } catch { /* Window only. */ }
        toggleSelect(false)
      },view[k]===v])]))
  }
  function matches(){
    clearTimeout(waiting)
    query=search.value.trim()
    const request=++tag
    if (query) waiting=setTimeout(()=>select({action:'search',query,tag:request}),130)
    render()
  }
  function toggleSearch(show){
    searchBox.hidden=!show
    finder.setAttribute('aria-expanded',String(show))
    if(show)search.focus()
    else {search.value='';matches();finder.focus()}
  }
  search.oninput=e=>{if(!e.isComposing)matches()}
  search.oncompositionend=matches
  search.onkeydown=e=>{
    if(e.isComposing)return
    if(e.key==='Escape'){e.preventDefault();toggleSearch(false)}
    if(e.key==='Enter'){e.preventDefault();items.querySelector('.session:enabled')?.click()}
  }
  function toggleSelect(on){
    multi=on
    selector.setAttribute('aria-pressed',String(multi))
    chosen.clear()
    render()
  }
  function actions(){
    batch.hidden=!multi
    if (!multi) return
    const selected=rows.filter(row=>chosen.has(row.session))
    const options=[['置顶','pin'],['取消置顶','unpin'],['归档','archive'],['恢复','restore']]
    const more=button('操作',()=>showMenu(more,options.map(([name,verb])=>[name,()=>{
      select({action:'batch',verb,sessions:selected.map(s=>s.session)})
      toggleSelect(false)
    },null,selected.some(s=>!!s.archived !== (verb==='restore') || s.busy || s.orphan)])))
    more.title='批量操作'
    more.disabled=!selected.length
    more.setAttribute('aria-haspopup','menu')
    const all=button('全选',()=>{
      for(const b of items.querySelectorAll('.session:enabled'))if(b.getClientRects().length)chosen.add(b.dataset.session)
      render()
    })
    batch.replaceChildren(node('span','已选 '+selected.length),all,more,action('退出多选','close',()=>toggleSelect(false)))
  }
  function resetFilter(){
    if(query){search.value='';matches()}
    if(view.archive==='only')view.archive='hide'
    if(multi)toggleSelect(false)
  }
  start.onclick=()=>{resetFilter();select({action:'new'})}
  function ago(timestamp){
    const mins=Math.floor((Date.now()-Date.parse(timestamp))/60000)
    if(!Number.isFinite(mins))return ''
    if(mins<1)return '刚刚'
    if(mins<60)return mins+' 分'
    if(mins<1440)return Math.floor(mins/60)+' 时'
    return Math.floor(mins/1440)+' 天'
  }
  function labelOf(row){
    return row.broken?'损坏':row.archived?'已归档':row.readOnly?'只读':row.busy?'执行中':
      row.orphan?'中断':row.hasDraft?'草稿':ago(row.updated)
  }
  function reorder(row,swap) {
    const i=order.indexOf(row.session),j=order.indexOf(swap.session)
    if(i<0||j<0)return
    order[i]=swap.session
    order[j]=row.session
    render()
  }
  function manage(row,verb) {
    if(verb==='restore')resetFilter()
    select({action:'manage',session:row.session,verb})
  }
  function reveal(workspace){
    const ancestors=new Set(),pending=[workspace||'']
    while(pending.length){
      const id=pending.pop()
      if(ancestors.has(id))continue
      ancestors.add(id)
      collapsed.delete(id)
      if(view.grouping==='tree')
        for(const edge of owner.projectTree||[])if(edge.child===id)pending.push(edge.parent)
    }
  }
  function entry(row,group,at,removed) {
    const box=node('div',null,'sessionRow')
    const b=button(null,()=>{
      if(!multi){
        if(query){reveal(row.workspace);toggleSearch(false)}
        return select({action:'open',session:row.session,at,unread:row.unread&&!row.archived})
      }
      if(chosen.has(row.session))chosen.delete(row.session)
      else chosen.add(row.session)
      render()
    },'session')
    b.dataset.ref=b.dataset.session=row.session
    b.title=row.title || '新会话'
    if(multi){
      b.setAttribute('aria-pressed',String(chosen.has(row.session)))
      b.append(icon(chosen.has(row.session)?'done':'select'))
    }
    if(row.unread)b.append(node('span','未读','unread'))
    if(row.pinned&&!row.archived)b.append(icon('pin'))
    b.append(node('span',b.title,'truncate'))
    const state=node('small',labelOf(row))
    if(row.updated)state.title=new Date(row.updated).toLocaleString()
    b.append(state)
    b.disabled=!!row.broken || multi && !!row.readOnly
    mark(b,row.session===current)
    box.append(b)
    if(!row.readOnly&&!multi){
      const peers=group.filter(x=>x.pinned===row.pinned)
      const i=peers.indexOf(row),manual=view.sorting==='manual' && !query
      const more=action('管理会话「'+b.title+'」','more',()=>showMenu(more,[
        !row.archived && ['在新窗口打开会话',()=>select({action:'detach',kind:'session',session:row.session,workspace:row.workspace||''})],
        !row.archived && ['在新窗口查看工具与轨迹',()=>select({action:'detach',kind:'tools',session:row.session,workspace:row.workspace||''})],
        !row.archived && [row.pinned?'取消置顶':'置顶',()=>manage(row,row.pinned?'unpin':'pin')],
        !row.archived&&[row.unread?'标记为已读':'标记为未读',()=>manage(row,row.unread?'read':'unread')],
        !row.archived&&['重命名',()=>manage(row,'rename')],
        !row.archived&&row.boundary&&['分叉会话',()=>manage(row,'fork')],
        !row.archived&&removed&&['恢复项目分组',()=>manage(row,'group')],
        ['选择多个会话',()=>{toggleSelect(true);chosen.add(row.session);render()}],
        manual&&i>0&&['上移',()=>reorder(row,peers[i-1])],
        manual&&i<peers.length-1&&['下移',()=>reorder(row,peers[i+1])],
        [row.archived?'恢复会话':'归档',()=>manage(row,row.archived?'restore':'archive')]
      ]),'icon rowMenu')
      more.dataset.ref='more-'+row.session
      more.dataset.version=[row.archived,row.pinned,row.unread,row.boundary,removed].join('/')
      more.setAttribute('aria-haspopup','menu')
      box.oncontextmenu=e=>{e.preventDefault();more.click()}
      box.append(more)
      if(manual){
        b.draggable=true
        b.ondragstart=e=>{e.dataTransfer.setData('application/x-longe-session',row.session)}
        box.ondragover=e=>{if(e.dataTransfer.types.includes('application/x-longe-session'))e.preventDefault()}
        box.ondrop=e=>{
          const other=peers.find(r=>r.session===e.dataTransfer.getData('application/x-longe-session'))
          if(other){e.preventDefault();reorder(row,other)}
        }
      }
    }
    return box
  }
  function groupHeading(id,group,name,distinguish){
    const folder=!!id
    const heading=node('div',null,folder?'projectHead':'chatHead')
    const entries=node('div',null,'nested')
    const open=button(null,()=>{
      entries.hidden=!entries.hidden
      if(entries.hidden)collapsed.add(id)
      else collapsed.delete(id)
      open.setAttribute('aria-expanded',String(!entries.hidden))
    },folder?'projectName':'chatName')
    open.append(icon(folder?'folder':'new'),node('span',name,'truncate'))
    if(distinguish)open.append(node('small',id.slice(0,6)))
    open.title=name+(distinguish?' · '+id.slice(0,6):'')
    open.dataset.ref='folder-'+id
    entries.id='group-'+(id||'local')
    entries.hidden=!query&&collapsed.has(id)
    open.setAttribute('aria-controls',entries.id)
    open.setAttribute('aria-expanded',String(!entries.hidden))
    heading.append(open)
    const source=group.find(s=>!s.broken&&!s.readOnly&&!s.archived)
    if(folder&&source&&!multi){
      const add=action('在「'+open.title+'」新建会话','plus',()=>{
        resetFilter();collapsed.delete(id)
        select({action:'new',projectSession:source.session})
      },'icon projectAdd')
      add.dataset.ref='add-'+id
      const more=action('管理项目「'+open.title+'」','more',()=>showMenu(more,[
        ['重命名项目',()=>manage(source,'projectName')],
        ['从项目列表移除',()=>manage(source,'ungroup')]
      ]),'icon projectMore')
      more.setAttribute('aria-haspopup','menu')
      more.dataset.ref='project-'+id
      heading.oncontextmenu=e=>{e.preventDefault();more.click()}
      heading.append(more,add)
    }
    return {heading,entries}
  }
  function render(){
    if(!owner?.sessions)return
    const focus=items.contains(document.activeElement)?document.activeElement.dataset.ref:null
    const restoreMenu=menu.matches(':popover-open')&&items.contains(anchor)
    const content=document.createDocumentFragment()
    const matches=new Map((owner.searchTag===tag ? owner.matches : [])?.map(m=>[m.session,m.at]))
    const stamp=t=>{
      if(!t)return null
      const ms=Date.parse(t),frac=(t.match(/\.(\d+)/)?.[1]||'').padEnd(7,'0').slice(0,7)
      return Number.isFinite(ms)?[ms,frac]:null
    }
    const newer=(a,b)=>!!a&&(!b||(a[0]!==b[0]?a[0]>b[0]:a[1]>b[1]))
    const meta=new Map()
    for(const row of rows){
      if(!row.workspace)continue
      const p=meta.get(row.workspace)||{name:row.project||'项目'}
      const at=stamp(row.aliasTime),gt=stamp(row.groupTime)
      if(newer(at,p.aliasStamp)){p.aliasStamp=at;p.name=row.alias}
      if(newer(gt,p.groupStamp)){p.groupStamp=gt;p.removed=row.grouped==='ungroup'}
      meta.set(row.workspace,p)
    }
    const filtered=rows.filter(row=>{
      if(view.archive==='only'&&!row.archived || view.archive==='hide'&&row.archived)return false
      return !query||matches.has(row.session)||meta.get(row.workspace)?.name.toLowerCase().includes(query.toLowerCase())
    })
    const ranks=new Map(order.map((s,i)=>[s,i]))
    filtered.sort((a,b)=>Number(!!b.pinned)-Number(!!a.pinned)||
      (view.sorting==='manual'?ranks.get(a.session)-ranks.get(b.session):
        Date.parse(b[view.sorting])-Date.parse(a[view.sorting])))
    const virtual=!query&&view.archive!=='only'&&!multi&&!rows.some(s=>!s.archived)
    const groups=new Map()
    if(virtual)groups.set('',[])
    for(const row of filtered){
      const id=view.grouping==='single'||!row.workspace||meta.get(row.workspace)?.removed?'':row.workspace
      if(!groups.has(id))groups.set(id,[])
      groups.get(id).push(row)
    }
    const names=[...meta.values()].filter(p=>!p.removed).map(p=>p.name)
    const parents=new Map(),children=new Map(),placed=new Set()
    // Edges are ordered by distance, nearest registered ancestor first. Filtering
    // or removing a group must never hide its remaining descendants.
    if(view.grouping==='tree')for(const {parent,child} of owner.projectTree||[]){
      if(groups.has(parent)&&groups.has(child)&&parent!==child&&!parents.has(child))parents.set(child,parent)
    }
    for(const id of groups.keys()){
      const parent=parents.get(id)
      if(!children.has(parent))children.set(parent,[])
      children.get(parent).push(id)
    }
    function place(id,container,level){
      if(placed.has(id))return
      placed.add(id)
      const group=groups.get(id),name=meta.get(id)?.name||'对话'
      const {heading,entries}=groupHeading(id,group,name,!!id&&names.filter(n=>n===name).length>1)
      const indent=Math.min(level,5)*13+'px'
      if(view.grouping!=='single'){
        heading.dataset.level=level
        heading.style.paddingInlineStart=indent
        entries.setAttribute('role','group')
        entries.setAttribute('aria-label',name)
        container.append(heading)
      }else entries.hidden=false
      if(virtual&&!id){
        const row=button('新会话',()=>select({action:'compose'}),'blankSession')
        mark(row,true)
        entries.append(row)
      }
      for(const child of children.get(id)||[])place(child,entries,level+1)
      for(const row of group){
        const box=entry(row,group,matches.get(row.session),meta.get(row.workspace)?.removed)
        box.style.paddingInlineStart=indent
        entries.append(box)
      }
      if(entries.querySelector('[aria-current=page]'))heading.classList.add('currentProject')
      container.append(entries)
    }
    for(const id of children.get(undefined)||[])place(id,content,0)
    // Damaged or inconsistent edges still leave the affected conversations reachable.
    for(const id of groups.keys())if(!placed.has(id))place(id,content,0)
    items.classList.toggle('single',view.grouping==='single')
    items.replaceChildren(content)
    if(restoreMenu){
      // Selection and draft updates can arrive while the keyboard menu is open.
      const replacement=[...items.querySelectorAll('button')].find(b=>b.dataset.ref===anchor.dataset.ref)
      if(!replacement||replacement.dataset.version!==anchor.dataset.version)menu.hidePopover()
      else anchor=replacement
    }
    status.hidden=!!groups.size
    status.textContent=query?(owner.searchTag!==tag||!owner.matches?'正在查找…':'未找到会话'):
      view.archive==='only'?'暂无归档会话':'暂无会话'
    actions()
    if(focus)[...items.querySelectorAll('button')].find(b=>b.dataset.ref===focus)?.focus({preventScroll:true})
  }
  return (page,available,selected)=>{
    const next=page?.sessions?.filter(row=>!row.tutorial)||[]
    current=selected?page?.selected:null
    const signature=JSON.stringify([available,!!page?.sessions,current,next,page?.searchTag,page?.matches,page?.projectTree])
    if(owner===page&&previous===signature)return
    if(owner!==page){
      collapsed.clear();chosen.clear();order=[];multi=false
      selector.setAttribute('aria-pressed','false')
      clearTimeout(waiting);search.value=query='';searchBox.hidden=batch.hidden=true
      finder.setAttribute('aria-expanded','false')
      if(menu.matches(':popover-open'))menu.hidePopover()
    }
    previous=signature
    const changed=current!==owner?.railSession
    const refreshSearch=query && previousRows!==next.map(s=>s.session+'-'+s.seq).join('|')
    previousRows=next.map(s=>s.session+'-'+s.seq).join('|')
    owner=page
    start.hidden=!available
    start.disabled=!!page&&!page.sessions
    projects.hidden=!page
    if(!page?.sessions){
      items.replaceChildren()
      heading.hidden=status.hidden=true
      rows=[]
      return
    }
    heading.hidden=false
    rows=next
    if(changed){
      const target=rows.find(r=>r.session===current)
      if(target)reveal(target.workspace)
      owner.railSession=current
    }
    const ids=new Set(rows.map(r=>r.session))
    order=order.filter(s=>ids.has(s))
    order=[...new Set([...order,...ids])]
    for(const id of chosen)if(!ids.has(id))chosen.delete(id)
    if(refreshSearch)matches()
    else render()
  }
}
