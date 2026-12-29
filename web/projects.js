import { agentMark } from './deskart.js'
const byId=id=>document.getElementById(id)
const clamp=(n,min,max)=>Math.max(min,Math.min(max,n))

// D-33. The rail has the focus, so the signed page cannot hear these keys. Match by
// position, because Option changes the typed character on macOS.
const apple=/Mac|iPhone|iPad/.test(navigator.platform)
const commandKeys={KeyN:['alt','new'],KeyK:['alt','search'],KeyO:['alt','add'],KeyG:['alt','rename'],
  KeyF:['shift','fork'],KeyA:['alt','archive'],Slash:['','help']}
export function sessionCommand(e) {
  if (!(apple ? e.metaKey&&!e.ctrlKey : e.ctrlKey&&!e.metaKey) || e.repeat || e.isComposing) return
  const [extra,name]=commandKeys[e.code]||[]
  return name && extra===(e.altKey&&e.shiftKey?'both':e.altKey?'alt':e.shiftKey?'shift':'') ? name : undefined
}
const visibleRows=5
// D-27/D-28/D-106. Only opaque identities select a session, group or project. This view
// owns layout and navigation, never a draft, an authorization or a clipboard.
export function sessionNavigation({button,node,icon,mark,select,keep,keepGroups,onViewChange}) {
  const projects=byId('projects'),start=byId('newSession')
  const collapsed=new Set(),collapsedGroups=new Set(),chosen=new Set()
  // Explicit rail interaction mode: 'normal' | 'searching' | 'multiSelect'
  // Explicit search lifecycle: 'idle' | 'debouncing' | 'awaiting' | 'matched'
  let railMode='normal',searchPhase='idle'
  let owner,previous,previousRows,current,rows=[],tag=0,query='',waiting=0,pressed=null,dragging=null,pendingOpen=null
  let order=[],projectOrder=[],shownProjects=[]
  let tagFilter=''
  const limits=new Map(),finished=new Set()
  let running=new Set(),shown=false
  const isMulti=()=>railMode==='multiSelect'
  const hint=k=>apple?'⌘⌥'+k:'Ctrl+Alt+'+k
  const choices={
    grouping:['分组方式',['project','按项目'],['tree','按项目树'],['single','单列表']],
    sorting:['排序方式',['manual','手动排序'],['updated','最近更新'],['created','最近创建']],
    archive:['筛选会话',['hide','隐藏已归档'],['all','全部对话（显示已归档）'],['only','仅显示已归档']]
  }
  const view={grouping:'project',sorting:'updated',archive:'hide'}
  const orgOf=()=>owner?.org||{orgRevision:0,organizationBroken:false,tags:[],groups:[]}
  // The Host keeps this view in the owner's profile, because the port changes at restart.
  const opaque=(list,max)=>list.filter(v=>/^[a-f0-9]{16,128}$/.test(v)).slice(0,max)
  const save=()=>keep({...view,sessions:opaque(order,4000),projects:opaque(projectOrder,1000)})
  const saveGroups=()=>keepGroups?.(opaque([...collapsedGroups],1000))

  function action(label,glyph,invoke,cls='icon') {
    const b=button(null,invoke,cls)
    b.append(icon(glyph))
    b.setAttribute('aria-label',label)
    b.title=label
    return b
  }
  const heading=node('div',null,'navHeading')
  const orgNotice=node('div',null,'navOrgNotice')
  orgNotice.setAttribute('role','status')
  orgNotice.hidden=true
  const tagFilterBar=node('div',null,'navTagFilter')
  tagFilterBar.hidden=true
  const searchBox=node('div',null,'navSearch')
  const search=node('input')
  search.id='findSessions'
  search.type='text'
  search.autocomplete='off'
  search.spellcheck=false
  search.setAttribute('role','searchbox')
  search.placeholder='搜索会话内容'
  search.maxLength=160
  search.setAttribute('aria-label',search.placeholder)
  searchBox.append(icon('search'),search,action('关闭搜索','close',()=>toggleSearch(false)))
  searchBox.hidden=true
  const finder=action('搜索会话','search',()=>toggleSearch(railMode!=='searching'))
  finder.title='搜索会话 ('+hint('K')+')'
  const selector=action('多选会话','select',()=>toggleSelect(!isMulti()))
  const settings=action('视图选项','adjust',()=>viewMenu())
  const add=action('添加项目','add-folder',()=>select({action:'addProject'}))
  add.title='添加项目 ('+hint('O')+')'
  start.title='新会话 ('+hint('N')+')'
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
  projects.append(heading,orgNotice,tagFilterBar,searchBox,batch,items,status,menu)
  let anchor=null
  menu.addEventListener('toggle',()=>{
    if(!menu.matches(':popover-open'))anchor=null
  })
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
    const org=orgOf()
    const opts=Object.entries(choices).flatMap(([k,[title,...options]])=>
      [title,...options.map(([v,label])=>[label,()=>{
        choose(k,v)
        toggleSelect(false)
      },view[k]===v])])
    if(org.tags.length||tagFilter){
      opts.push('按标签筛选',['全部',()=>{tagFilter='';render()},!tagFilter])
      for(const t of org.tags){
        opts.push([t.name,()=>{tagFilter=t.id;toggleSelect(false);render()},tagFilter===t.id])
      }
    }
    if(projectOrder.length){
      opts.push('项目顺序',['恢复默认顺序',()=>{
        projectOrder=[]
        save()
        render()
      }])
    }
    showMenu(settings,opts)
  }
  // The classic rule. Entering manual order freezes what is on screen. Leaving it forgets
  // the manual layout, so the next time starts from the order shown then.
  function choose(k,v){
    if(k==='sorting'&&v!==view.sorting)order=v==='manual'?sorted(rows).map(r=>r.session):[]
    view[k]=v
    save()
    render()
    onViewChange?.({...view})
  }
  function sorted(list){
    const ranks=new Map(order.map((s,i)=>[s,i]))
    const time=r=>Date.parse(r[view.sorting==='created'?'created':'updated'])||0
    return [...list].sort((a,b)=>Number(!!b.pinned)-Number(!!a.pinned)||
      (view.sorting==='manual'?(ranks.get(a.session)??-1)-(ranks.get(b.session)??-1):0)||time(b)-time(a))
  }
  function syncOrder(){
    if(view.sorting!=='manual'||!owner?.sessions)return
    const ids=new Set(rows.map(r=>r.session)),known=new Set(order)
    order=[...sorted(rows.filter(r=>!known.has(r.session))).map(r=>r.session),...order.filter(s=>ids.has(s))]
  }
  function matches(){
    clearTimeout(waiting)
    waiting=0
    query=search.value.trim()
    const request=++tag
    if (query) {
      searchPhase='debouncing'
      waiting=setTimeout(()=>{
        waiting=0
        if (tag!==request || !query) return
        searchPhase='awaiting'
        select({action:'search',query,tag:request})
      },130)
    } else {
      searchPhase='idle'
    }
    render()
  }
  function toggleSearch(show,refocus=true){
    if(show){
      if(isMulti()){
        chosen.clear()
        selector.setAttribute('aria-pressed','false')
      }
      railMode='searching'
      searchBox.hidden=false
      finder.setAttribute('aria-expanded','true')
      render()
      search.focus()
    }else{
      if(railMode==='searching')railMode='normal'
      searchBox.hidden=true
      finder.setAttribute('aria-expanded','false')
      search.value=''
      matches()
      if(refocus)finder.focus()
    }
  }
  search.oninput=e=>{if(!e.isComposing)matches()}
  search.oncompositionend=matches
  search.onkeydown=e=>{
    if(e.isComposing)return
    if(e.key==='Escape'){e.preventDefault();toggleSearch(false)}
    if(e.key==='Enter'){
      e.preventDefault()
      // R-23, D-96. Opening closes the search box. The keyboard stays in the rail, on the row it opened.
      const hit=items.querySelector('.session:enabled')
      hit?.focus({preventScroll:true})
      hit?.click()
    }
  }
  function toggleSelect(on){
    if(on){
      if(railMode==='searching'||query||!searchBox.hidden){
        clearTimeout(waiting)
        waiting=0
        search.value=''
        query=''
        tag++
        searchPhase='idle'
        searchBox.hidden=true
        finder.setAttribute('aria-expanded','false')
      }
      railMode='multiSelect'
    }else if(railMode==='multiSelect'){
      railMode='normal'
    }
    selector.setAttribute('aria-pressed',String(isMulti()))
    chosen.clear()
    render()
  }
  function actions(){
    const multi=isMulti()
    batch.hidden=!multi
    if (!multi) return
    const org=orgOf()
    const selected=rows.filter(row=>chosen.has(row.session))
    const canOrg=selected.length>0&&!org.organizationBroken&&!selected.some(s=>s.archived||s.broken||s.readOnly||s.blank)
    const options=[['置顶','pin'],['取消置顶','unpin'],['归档','archive'],['恢复','restore']]
    const more=button('操作',()=>showMenu(more,[
      ...options.map(([name,verb])=>[name,()=>{
        select({action:'batch',verb,sessions:selected.map(s=>s.session)})
        toggleSelect(false)
      },null,selected.some(s=>!!s.archived !== (verb==='restore') || s.busy || s.orphan)]),
      '会话组与标签',
      ['聚成一组…',()=>{
        select({action:'org',op:'createGroup',sessions:selected.map(s=>s.session)})
        toggleSelect(false)
      },null,!canOrg],
      ['打标签…',()=>{
        select({action:'org',op:'batchTag',sessions:selected.map(s=>s.session)})
        toggleSelect(false)
      },null,!canOrg]
    ]))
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
    if(query||railMode==='searching'||!searchBox.hidden)toggleSearch(false,false)
    if(tagFilter){tagFilter='';render()}
    if(view.archive==='only'){choose('archive','hide');render()}
    if(isMulti())toggleSelect(false)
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
    return row.broken?'损坏':row.archived?'已归档':row.readOnly?'只读':
      row.pending?(row.pending==='plan'?'计划待审':row.pending==='question'?'等你回答':row.pending==='action'?'等你批准':row.pending==='covenant'?'约定卡待确认':'待批准'):row.busy?'执行中':
      row.orphan?'中断':row.hasDraft?'草稿':ago(row.updated)
  }
  function shift(list,id,target,after) {
    const next=list.filter(v=>v!==id),at=next.indexOf(target)
    if(at<0||next.length===list.length)return list
    next.splice(at+(after?1:0),0,id)
    return next
  }
  function shiftBlock(list,ids,target,after) {
    const set=new Set(ids)
    const block=list.filter(v=>set.has(v))
    if(!block.length||set.has(target))return list
    const next=list.filter(v=>!set.has(v)),at=next.indexOf(target)
    if(at<0)return list
    next.splice(at+(after?1:0),0,...block)
    return next
  }
  function reorder(row,target,after) {
    if(view.sorting!=='manual')choose('sorting','manual')
    else syncOrder()
    order=shift(order,row.session,target.session,after)
    save()
    render()
  }
  function reorderBlock(memberIds,targetSessionId,after) {
    if(view.sorting!=='manual')choose('sorting','manual')
    else syncOrder()
    order=shiftBlock(order,memberIds,targetSessionId,after)
    save()
    render()
  }
  function moveProject(id,target,after) {
    const base=[...shownProjects,...projectOrder.filter(p=>!shownProjects.includes(p))]
    projectOrder=shift(base,id,target,after)
    save()
    render()
  }
  // R-57 / D-106. Deterministic preferred target resolution matching Lean/C# SessionOrganizationRules.
  function compareUrgent(a,b){
    const au=(a.busy||a.pending)?1:0,bu=(b.busy||b.pending)?1:0
    if(au!==bu)return bu-au
    const ta=Date.parse(a.updated)||0,tb=Date.parse(b.updated)||0
    if(ta!==tb)return tb-ta
    return a.session<b.session?-1:a.session>b.session?1:0
  }
  function resolvePreferred(group,visibleMembers,allMembers){
    const active=allMembers.filter(r=>!r.archived&&!r.broken&&!r.blank)
    if(group.preferredTagId){
      const pref=active.filter(r=>Array.isArray(r.tagIds)&&r.tagIds.includes(group.preferredTagId))
      if(pref.length)return [...pref].sort(compareUrgent)[0]
    }
    if(active.length)return [...active].sort(compareUrgent)[0]
    const archived=visibleMembers.filter(r=>!r.broken&&!r.blank)
    if(archived.length)return [...archived].sort(compareUrgent)[0]
    return null
  }
  // Only a sibling accepts the drop. The marker shows on which side it will land.
  function sortable(handle,box,type,id,accepts,drop) {
    const kind='application/x-longe-'+type
    const half=e=>{const r=box.getBoundingClientRect();return e.clientY>r.top+r.height/2}
    const clear=()=>delete box.dataset.drop
    handle.draggable=true
    handle.ondragstart=e=>{
      dragging={type,id}
      box.classList.add('dragging')
      e.dataTransfer.setData(kind,id)
      e.dataTransfer.effectAllowed='move'
    }
    handle.ondragend=()=>{
      dragging=null
      box.classList.remove('dragging')
      for(const el of items.querySelectorAll('[data-drop]'))delete el.dataset.drop
    }
    box.ondragover=e=>{
      if(!e.dataTransfer.types.includes(kind))return
      if(dragging&&(dragging.type!==type||dragging.id===id||!accepts(dragging.id)))return
      e.preventDefault()
      e.dataTransfer.dropEffect='move'
      box.dataset.drop=half(e)?'after':'before'
    }
    box.ondragleave=e=>{if(!box.contains(e.relatedTarget))clear()}
    box.ondrop=e=>{
      clear()
      dragging=null
      const from=e.dataTransfer.getData(kind)
      if(!from||from===id||!accepts(from))return
      e.preventDefault()
      drop(from,half(e))
    }
  }
  function manage(row,verb) {
    if(verb==='restore')resetFilter()
    select({action:'manage',session:row.session,verb})
  }
  // R-55/D-106. A cleaned worktree's archived messages are shown under the parent.
  // This is a display key only. Creation, grouping and authorization use the original id.
  function displayWorkspace(row,group){
    const bound=group?.anchoredWorkspace||row.workspace
    if(!group)return row.archived&&row.parentWorkspace||bound
    if(!bound)return ''
    return rows.find(r=>r.groupId===group.id&&r.workspace===bound&&r.archived&&r.parentWorkspace)?.parentWorkspace||bound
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
  function tagPills(row,tagMap,preferredTagId){
    const ids=Array.isArray(row.tagIds)?row.tagIds.filter(id=>tagMap.has(id)):[]
    if(!ids.length)return []
    const primaryId=(preferredTagId&&ids.includes(preferredTagId))?preferredTagId:ids[0]
    const primary=tagMap.get(primaryId)
    const out=[]
    const pill=node('span',primary.name,'sessionTag'+(preferredTagId&&primaryId===preferredTagId?' pref':''))
    out.push(pill)
    if(ids.length>1)out.push(node('span','+'+(ids.length-1),'sessionTagMore'))
    return out
  }
  function entry(row,peers,at,removed,projectName,tagMap,groupCtx=null,topPeers=null) {
    const org=orgOf()
    const multi=isMulti()
    const box=node('div',null,'sessionRow'+(groupCtx?' inSessionGroup':''))
    const b=button(null,e=>{
      if(!isMulti()){
        if(query){pendingOpen=row.session;reveal(displayWorkspace(row,groupCtx?.group))}
        if(query||railMode==='searching'||!searchBox.hidden)toggleSearch(false,false)
        // Opening can redraw the row between the two clicks of a double click.
        const now=performance.now(),twice=e?.detail>0&&pressed?.session===row.session&&now-pressed.at<420
        pressed=twice||!(e?.detail>0)?null:{session:row.session,at:now}
        if(twice&&!row.archived&&!row.readOnly)return manage(row,'rename')
        if(finished.delete(row.session))render()
        return select({action:'open',session:row.session,at,unread:row.unread&&!row.archived})
      }
      if(chosen.has(row.session))chosen.delete(row.session)
      else chosen.add(row.session)
      render()
    },'session')
    b.dataset.ref=b.dataset.session=row.session
    const name=row.title || '新会话'
    b.title=name
    if(multi){
      b.setAttribute('aria-pressed',String(chosen.has(row.session)))
      b.append(icon(chosen.has(row.session)?'done':'select'))
    }
    const badge=row.unread?'未读':finished.has(row.session)?'已完成，未查看':''
    if(badge)b.append(node('span',badge,'unread'))
    if(row.pinned&&!row.archived)b.append(icon('pin'))
    b.append(node('span',name,'truncate'))
    const pills=tagPills(row,tagMap,groupCtx?.group.preferredTagId)
    for(const pill of pills)b.append(pill)
    // Workbench R-50. A conversation of another agent carries its mark.
    if(row.agent&&!['longe','liupei'].includes(row.agent))b.append(agentMark(row.agent))
    const state=node('small',labelOf(row),row.pending?'waiting':row.busy?'active':null)
    const rowTagNames=(row.tagIds||[]).map(tid=>tagMap.get(tid)?.name).filter(Boolean)
    const placeLine=row.workspace?(projectName||row.project):'未绑定项目'
    if(row.updated)b.title=[name,placeLine,row.modelLabel,rowTagNames.length?'标签：'+rowTagNames.join('、'):'',badge,labelOf(row),'更新于 '+new Date(row.updated).toLocaleString()]
      .filter(Boolean).join('\n')
    b.append(state)
    b.disabled=!!row.broken || multi && !!row.readOnly
    mark(b,row.session===current)
    box.append(b)
    if(!row.readOnly&&!multi){
      // D-33. Only the open menu needs the adjacent rows. Keep hidden peers
      // eligible without retaining a copy of the list for every visible row.
      function moveOptions(){
        if(view.sorting!=='manual'||query)return []
        const samePin=peers.filter(x=>x.pinned===row.pinned)
        const i=samePin.indexOf(row)
        return [
          i>0&&['上移',()=>reorder(row,samePin[i-1],false)],
          i<samePin.length-1&&['下移',()=>reorder(row,samePin[i+1],true)]
        ]
      }
      const canOrg=!row.archived&&!row.broken&&!org.organizationBroken
      const more=action('管理会话「'+name+'」','more',()=>showMenu(more,[
        !row.archived && ['在新窗口打开会话',()=>select({action:'detach',kind:'session',session:row.session,workspace:row.workspace||''})],
        !row.archived && ['在新窗口查看工具与轨迹',()=>select({action:'detach',kind:'tools',session:row.session,workspace:row.workspace||''})],
        canOrg && ['管理标签…',()=>select({action:'org',op:'manageTags',session:row.session})],
        canOrg && !row.groupId && org.groups.length>0 && ['加入会话组…',()=>select({action:'org',op:'joinGroup',session:row.session})],
        canOrg && !row.groupId && ['新建会话组…',()=>select({action:'org',op:'createGroup',sessions:[row.session]})],
        canOrg && !!row.groupId && ['移出会话组',()=>select({action:'org',op:'removeFromGroup',session:row.session})],
        !row.archived && [row.pinned?'取消置顶':'置顶',()=>manage(row,row.pinned?'unpin':'pin')],
        !row.archived&&[row.unread?'标记为已读':'标记为未读',()=>manage(row,row.unread?'read':'unread')],
        !row.archived&&['重命名',()=>manage(row,'rename')],
        !row.archived&&row.boundary&&['分叉会话',()=>manage(row,'fork')],
        !row.archived&&removed&&['恢复项目分组',()=>manage(row,'group')],
        ['选择多个会话',()=>{toggleSelect(true);chosen.add(row.session);render()}],
        ...moveOptions(),
        [row.archived?'恢复会话':'归档',()=>manage(row,row.archived?'restore':'archive')]
      ]),'icon rowMenu')
      more.dataset.ref='more-'+row.session
      more.dataset.version=[row.archived,row.pinned,row.unread,row.boundary,removed,row.groupId||'',(row.tagIds||[]).join(',')].join('/')
      more.setAttribute('aria-haspopup','menu')
      box.oncontextmenu=e=>{e.preventDefault();more.click()}
      box.append(more)
      if(!query&&!tagFilter){
        const kind='application/x-longe-session'
        const gkind='application/x-longe-group'
        const half=e=>{const r=box.getBoundingClientRect();return e.clientY>r.top+r.height/2}
        const clear=()=>delete box.dataset.drop
        b.draggable=true
        b.ondragstart=e=>{
          dragging={type:'session',id:row.session,groupId:row.groupId||null,pinned:!!row.pinned}
          box.classList.add('dragging')
          e.dataTransfer.setData(kind,row.session)
          e.dataTransfer.effectAllowed='move'
        }
        b.ondragend=()=>{
          dragging=null
          box.classList.remove('dragging')
          for(const el of items.querySelectorAll('[data-drop]'))delete el.dataset.drop
        }
        const peer=id=>peers.find(r=>r.session===id&&r.pinned===row.pinned)
        const groupAccepts=gid=>!groupCtx&&topPeers?.some(p=>p.kind==='group'&&p.group.id===gid&&p.isPinned===!!row.pinned)
        box.ondragover=e=>{
          if(e.dataTransfer.types.includes(kind)){
            if(dragging&&(dragging.type!=='session'||dragging.id===row.session||!peer(dragging.id)))return
            e.preventDefault()
            e.dataTransfer.dropEffect='move'
            box.dataset.drop=half(e)?'after':'before'
          }else if(e.dataTransfer.types.includes(gkind)&&dragging?.type==='group'&&groupAccepts(dragging.id)){
            e.preventDefault()
            e.dataTransfer.dropEffect='move'
            box.dataset.drop=half(e)?'after':'before'
          }
        }
        box.ondragleave=e=>{if(!box.contains(e.relatedTarget))clear()}
        box.ondrop=e=>{
          clear()
          const d=dragging
          dragging=null
          if(e.dataTransfer.types.includes(gkind)&&d?.type==='group'&&groupAccepts(d.id)){
            e.preventDefault()
            reorderBlock(d.members,row.session,half(e))
            return
          }
          const from=e.dataTransfer.getData(kind)
          const source=from&&from!==row.session&&peer(from)
          if(!source)return
          e.preventDefault()
          reorder(source,row,half(e))
        }
      }
    }
    return box
  }
  function sessionGroupNode(item,topPeers,matches,meta,tagMap,indent){
    const org=orgOf()
    const multi=isMulti()
    const {group,members,allMembers,isPinned}=item
    const forceExpand=!!query||!!tagFilter||(!!pendingOpen&&allMembers.some(r=>r.session===pendingOpen))
    const isCollapsed=!forceExpand&&collapsedGroups.has(group.id)
    const wrap=node('div',null,'sessionGroup'+(isCollapsed?' collapsed':''))
    wrap.dataset.group=group.id
    const head=node('div',null,'sessionGroupHead')
    if(indent)head.style.paddingInlineStart=indent
    const hasCurrent=allMembers.some(r=>r.session===current)
    if(hasCurrent&&isCollapsed)head.classList.add('currentGroup')

    const toggle=button(null,()=>{
      if(collapsedGroups.has(group.id))collapsedGroups.delete(group.id)
      else collapsedGroups.add(group.id)
      saveGroups()
      render()
    },'icon sgToggle')
    toggle.append(icon(isCollapsed?'chevron-right':'chevron-down'))
    toggle.setAttribute('aria-label',(isCollapsed?'展开':'收起')+'会话组「'+group.name+'」')
    toggle.setAttribute('aria-expanded',String(!isCollapsed))
    toggle.dataset.ref='sgtoggle-'+group.id

    const prefTag=group.preferredTagId?tagMap.get(group.preferredTagId):null
    const hasPending=members.some(r=>r.pending)
    const hasBusy=members.some(r=>r.busy)
    const hasFinished=members.some(r=>finished.has(r.session))
    const hasUnread=members.some(r=>r.unread)
    const main=button(null,()=>{
      if(query||railMode==='searching'||!searchBox.hidden)toggleSearch(false,false)
      const target=resolvePreferred(group,members,allMembers)
      if(!target){
        if(collapsedGroups.has(group.id)){
          collapsedGroups.delete(group.id);saveGroups();render()
        }
        return
      }
      if(finished.delete(target.session))render()
      select({action:'open',session:target.session,at:matches.get(target.session),unread:target.unread&&!target.archived})
    },'sgMain')
    main.dataset.ref='sgroup-'+group.id
    if(hasCurrent&&isCollapsed)mark(main,true)
    if(hasUnread||hasFinished)main.append(node('span',hasUnread?'未读':'已完成，未查看','unread'))
    if(group.pinned)main.append(icon('pin'))
    main.append(node('span',group.name,'truncate sgName'))
    if(prefTag)main.append(node('span',prefTag.name,'sgPrefTag'))
    const statusText=hasPending?'待决定':hasBusy?'执行中':String(members.length)
    const metaEl=node('small',isCollapsed&&statusText!==String(members.length)?statusText+' · '+members.length:String(members.length),
      'sgMeta'+(hasPending?' waiting':hasBusy?' active':''))
    main.append(metaEl)
    const anchorProject=group.anchoredWorkspace?(meta.get(group.anchoredWorkspace)?.name||'项目'):'对话'
    main.title=[group.name,view.grouping==='single'?'归属：'+anchorProject:'',prefTag?'首选标签：'+prefTag.name:'','共 '+members.length+' 条可见会话']
      .filter(Boolean).join('\n')
    head.append(toggle,main)

    if(!multi){
      const canOrg=!org.organizationBroken
      const addBtn=action('在「'+group.name+'」新建会话','plus',()=>{
        resetFilter()
        select({action:'org',op:'newInGroup',groupId:group.id})
      },'icon sgAdd')
      addBtn.disabled=!canOrg
      addBtn.dataset.ref='sgadd-'+group.id
      const more=action('管理会话组「'+group.name+'」','more',()=>showMenu(more,[
        ['新建会话到此组',()=>{resetFilter();select({action:'org',op:'newInGroup',groupId:group.id})},null,!canOrg],
        ['设为首选标签…',()=>select({action:'org',op:'setPreferredTag',groupId:group.id}),null,!canOrg],
        ['重命名组',()=>select({action:'org',op:'renameGroup',groupId:group.id}),null,!canOrg],
        [group.pinned?'取消置顶':'置顶分组',()=>select({action:'org',op:'pinGroup',groupId:group.id,pinned:!group.pinned}),null,!canOrg],
        ['拆散分组',()=>select({action:'org',op:'disbandGroup',groupId:group.id}),null,!canOrg],
        ['归档整组',()=>select({action:'org',op:'archiveGroup',groupId:group.id}),null,!canOrg||!allMembers.some(r=>!r.archived&&!r.broken)]
      ]),'icon sgMore')
      more.setAttribute('aria-haspopup','menu')
      more.dataset.ref='sgmore-'+group.id
      more.dataset.version=[group.name,group.pinned,group.preferredTagId||'',members.length,org.organizationBroken].join('/')
      head.oncontextmenu=e=>{e.preventDefault();more.click()}
      head.append(more,addBtn)

      if(!query&&!tagFilter){
        const skind='application/x-longe-session'
        const gkind='application/x-longe-group'
        const clear=()=>delete head.dataset.drop
        const memberIds=members.map(m=>m.session)
        main.draggable=true
        main.ondragstart=e=>{
          dragging={type:'group',id:group.id,members:memberIds,isPinned}
          wrap.classList.add('dragging')
          e.dataTransfer.setData(gkind,group.id)
          e.dataTransfer.effectAllowed='move'
        }
        main.ondragend=()=>{
          dragging=null
          wrap.classList.remove('dragging')
          for(const el of items.querySelectorAll('[data-drop]'))delete el.dataset.drop
        }
        const canReorderPeer=()=>dragging&&(
          (dragging.type==='group'&&dragging.id!==group.id&&dragging.isPinned===isPinned&&topPeers.some(p=>p.kind==='group'&&p.group.id===dragging.id))||
          (dragging.type==='session'&&!dragging.groupId&&dragging.pinned===isPinned&&topPeers.some(p=>p.kind==='session'&&p.row.session===dragging.id))
        )
        head.ondragover=e=>{
          const r=head.getBoundingClientRect()
          const relY=(e.clientY-r.top)/Math.max(1,r.height)
          if(e.dataTransfer.types.includes(skind)&&dragging?.type==='session'){
            if(relY>=0.2&&relY<=0.8&&!org.organizationBroken&&dragging.groupId!==group.id){
              e.preventDefault()
              e.dataTransfer.dropEffect='move'
              head.dataset.drop='into'
              return
            }
            if(canReorderPeer()){
              e.preventDefault()
              e.dataTransfer.dropEffect='move'
              head.dataset.drop=relY<0.2?'before':'after'
            }
          }else if(e.dataTransfer.types.includes(gkind)&&canReorderPeer()){
            e.preventDefault()
            e.dataTransfer.dropEffect='move'
            head.dataset.drop=relY>=0.5?'after':'before'
          }
        }
        head.ondragleave=e=>{if(!head.contains(e.relatedTarget))clear()}
        head.ondrop=e=>{
          const mode=head.dataset.drop
          clear()
          const d=dragging
          dragging=null
          if(!d||!mode)return
          e.preventDefault()
          if(mode==='into'&&d.type==='session'){
            select({action:'org',op:'addToGroup',groupId:group.id,sessions:[d.id]})
            return
          }
          const targetId=mode==='after'?memberIds[memberIds.length-1]:memberIds[0]
          if(!targetId)return
          if(d.type==='group')reorderBlock(d.members,targetId,mode==='after')
          else if(d.type==='session'){
            const fromRow=rows.find(r=>r.session===d.id)
            const targetRow=members.find(m=>m.session===targetId)
            if(fromRow&&targetRow)reorder(fromRow,targetRow,mode==='after')
          }
        }
      }
    }
    wrap.append(head)
    if(!isCollapsed){
      const list=node('div',null,'sgMembers')
      list.setAttribute('role','group')
      list.setAttribute('aria-label',group.name)
      for(const row of members){
        const box=entry(row,members,matches.get(row.session),meta.get(row.workspace)?.removed,meta.get(row.workspace)?.name,tagMap,{group,members})
        if(indent)box.style.paddingInlineStart=indent
        list.append(box)
      }
      wrap.append(list)
    }
    return wrap
  }
  function groupHeading(id,source,name,distinguish,siblings,at){
    const folder=!!id
    const heading=node('div',null,folder?'projectHead':'chatHead')
    const entries=node('div',null,'nested')
    const open=button(null,()=>{
      entries.hidden=!entries.hidden
      if(entries.hidden)collapsed.add(id)
      else collapsed.delete(id)
      limits.delete(id)
      render()
    },folder?'projectName':'chatName')
    open.append(icon(folder?'folder':'new'),node('span',name,'truncate'))
    if(distinguish)open.append(node('small',id.slice(0,6)))
    open.title=name+(distinguish?' · '+id.slice(0,6):'')
    open.dataset.ref='folder-'+id
    entries.id='group-'+(id||'local')
    entries.hidden=!query&&!tagFilter&&collapsed.has(id)
    open.setAttribute('aria-controls',entries.id)
    open.setAttribute('aria-expanded',String(!entries.hidden))
    heading.append(open)
    if(folder&&source&&!isMulti()){
      const add=action('在「'+open.title+'」新建会话','plus',()=>{
        resetFilter();collapsed.delete(id)
        select({action:'new',projectSession:source.session})
      },'icon projectAdd')
      add.dataset.ref='add-'+id
      const more=action('管理项目「'+open.title+'」','more',()=>showMenu(more,[
        ['重命名项目',()=>manage(source,'projectName')],
        !query&&at>0&&['上移',()=>moveProject(id,siblings[at-1],false)],
        !query&&at<siblings.length-1&&['下移',()=>moveProject(id,siblings[at+1],true)],
        ['从项目列表移除',()=>manage(source,'ungroup')]
      ]),'icon projectMore')
      more.setAttribute('aria-haspopup','menu')
      more.dataset.ref='project-'+id
      heading.oncontextmenu=e=>{e.preventDefault();more.click()}
      heading.append(more,add)
      if(!query)sortable(open,heading,'project',id,other=>siblings.includes(other),(other,after)=>moveProject(other,id,after))
    }
    return {heading,entries}
  }
  function render(){
    if(!owner?.sessions)return
    const org=orgOf()
    const tagMap=new Map(org.tags.map(t=>[t.id,t]))
    const groupMap=new Map(org.groups.map(g=>[g.id,g]))
    if(tagFilter&&!tagMap.has(tagFilter))tagFilter=''

    orgNotice.hidden=!org.organizationBroken
    if(org.organizationBroken)orgNotice.textContent='会话组与标签元数据损坏，已切为只读展示；所有会话仍可正常使用。'
    tagFilterBar.hidden=!tagFilter
    if(tagFilter){
      tagFilterBar.replaceChildren(
        node('span','标签：'+tagMap.get(tagFilter).name,'navTagFilterLabel'),
        action('清除标签筛选','close',()=>{tagFilter='';render()})
      )
    }

    const multi=isMulti()
    dragging=null
    const focus=items.contains(document.activeElement)?document.activeElement.dataset.ref:null
    const restoreMenu=menu.matches(':popover-open')&&anchor&&items.contains(anchor)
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
    // R-12, D-33. A conversation without a sent message is not history. Only the one open
    // right now has a row, always first. The others wait behind 「新会话」 with their drafts.
    const here=owner.selected,unsent=rows.find(r=>r.blank&&r.session===here)
    if(pendingOpen&&(here===pendingOpen||(focus!==pendingOpen&&focus!=='more-'+pendingOpen&&!(restoreMenu&&anchor?.dataset.ref==='more-'+pendingOpen))))pendingOpen=null
    const placeholder=!query&&!tagFilter&&!multi&&view.archive!=='only'&&(here===null||!!unsent)
    const placed=new Set()
    // R-55. Only the archive's display group changes. No parent id is used as a task's binding.
    const groupKey=row=>displayWorkspace(row,null)
    for(const row of rows)if(row.archived&&row.parentWorkspace&&!meta.has(row.parentWorkspace))
      meta.set(row.parentWorkspace,{name:row.parentProject||'父项目'})
    const wsBucket=ws=>view.grouping==='single'||!ws||meta.get(ws)?.removed?'':ws
    const groupOf=row=>wsBucket(groupKey(row))
    const listed=sorted(rows)
    const qLower=query.toLowerCase()
    const filtered=listed.filter(row=>{
      if(row.blank)return false
      if(view.archive==='only'&&!row.archived || view.archive==='hide'&&row.archived)return false
      if(tagFilter&&!(Array.isArray(row.tagIds)&&row.tagIds.includes(tagFilter)))return false
      if(!query)return true
      if(matches.has(row.session))return true
      if(meta.get(groupKey(row))?.name.toLowerCase().includes(qLower))return true
      if(row.groupId&&groupMap.get(row.groupId)?.name.toLowerCase().includes(qLower))return true
      if((row.tagIds||[]).some(tid=>tagMap.get(tid)?.name.toLowerCase().includes(qLower)))return true
      return false
    })

    const allByGroup=new Map()
    for(const row of listed){
      if(row.blank||!row.groupId||!groupMap.has(row.groupId))continue
      if(!allByGroup.has(row.groupId))allByGroup.set(row.groupId,[])
      allByGroup.get(row.groupId).push(row)
    }
    const visByGroup=new Map()
    for(const row of filtered){
      if(!row.groupId||!groupMap.has(row.groupId))continue
      if(!visByGroup.has(row.groupId))visByGroup.set(row.groupId,[])
      visByGroup.get(row.groupId).push(row)
    }

    const groups=new Map(),sources=new Map(),hereIn=unsent?wsBucket(unsent.workspace):''
    // A project stays in place even when nothing has been sent in it yet.
    if(!query&&!tagFilter&&view.archive!=='only')for(const row of listed){
      const id=wsBucket(row.workspace)
      if(id&&!row.archived&&!groups.has(id))groups.set(id,[])
    }
    // Projects first, so the group does not move when an unsent conversation opens.
    if(placeholder&&!hereIn)groups.set('',[])
    for(const row of listed){
      const wsId=wsBucket(row.workspace)
      if(!sources.has(wsId)&&!row.broken&&!row.readOnly&&!row.archived)sources.set(wsId,row)
    }

    const ranks=new Map(order.map((s,i)=>[s,i]))
    const timeOf=r=>Date.parse(r[view.sorting==='created'?'created':'updated'])||0
    const placedGroupIds=new Set()
    for(const row of filtered){
      if(row.groupId&&groupMap.has(row.groupId)){
        if(placedGroupIds.has(row.groupId))continue
        placedGroupIds.add(row.groupId)
        const sg=groupMap.get(row.groupId)
        const bucketId=wsBucket(displayWorkspace(row,sg))
        if(!groups.has(bucketId))groups.set(bucketId,[])
        const rawMembers=visByGroup.get(sg.id)||[]
        const members=[...rawMembers].sort((a,b)=>{
          const ap=Number(!!a.pinned&&!a.archived),bp=Number(!!b.pinned&&!b.archived)
          if(ap!==bp)return bp-ap
          if(view.sorting==='manual')return (ranks.get(a.session)??-1)-(ranks.get(b.session)??-1)
          const apr=sg.preferredTagId&&a.tagIds?.includes(sg.preferredTagId)?1:0
          const bpr=sg.preferredTagId&&b.tagIds?.includes(sg.preferredTagId)?1:0
          if(apr!==bpr)return bpr-apr
          const dt=timeOf(b)-timeOf(a)
          if(dt!==0)return dt
          return a.session<b.session?-1:a.session>b.session?1:0
        })
        const isPinned=!!sg.pinned||members.some(r=>r.pinned&&!r.archived)
        const timeVal=members.reduce((acc,r)=>Math.max(acc,timeOf(r)),0)
        const rankVal=members.reduce((acc,r)=>Math.min(acc,ranks.get(r.session)??-1),Infinity)
        groups.get(bucketId).push({kind:'group',group:sg,members,allMembers:allByGroup.get(sg.id)||members,isPinned,timeVal,rankVal})
      }else{
        const bucketId=groupOf(row)
        if(!groups.has(bucketId))groups.set(bucketId,[])
        groups.get(bucketId).push({kind:'session',row,isPinned:!!row.pinned&&!row.archived,timeVal:timeOf(row),rankVal:ranks.get(row.session)??-1})
      }
    }
    for(const list of groups.values()){
      list.sort((a,b)=>Number(b.isPinned)-Number(a.isPinned)||
        (view.sorting==='manual'?a.rankVal-b.rankVal:0)||b.timeVal-a.timeVal)
    }

    if(projectOrder.length){
      const pRanks=new Map(projectOrder.map((id,i)=>[id,i]))
      const rank=id=>id?pRanks.get(id)??-1:Infinity
      const keys=[...groups.keys()].sort((a,b)=>rank(a)===rank(b)?0:rank(a)-rank(b))
      for(const id of keys){const group=groups.get(id);groups.delete(id);groups.set(id,group)}
    }
    shownProjects=[...groups.keys()].filter(Boolean)
    const nameCounts=new Map()
    for(const {name,removed} of meta.values()){
      if(!removed)nameCounts.set(name,(nameCounts.get(name)||0)+1)
    }
    const parents=new Map(),children=new Map()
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
    // D-33. The local conversation bucket participates in layout only.
    const projectPositions=new Map()
    for(const ids of children.values()){
      const siblings=ids.filter(Boolean)
      siblings.forEach((id,at)=>projectPositions.set(id,{siblings,at}))
    }
    function place(id,container,level){
      if(placed.has(id))return
      placed.add(id)
      const bucket=groups.get(id),name=meta.get(id)?.name||'对话'
      const position=projectPositions.get(id)
      const {heading,entries}=groupHeading(id,sources.get(id),name,!!id&&nameCounts.get(name)>1,
        position?.siblings,position?.at)
      const indent=Math.min(level,5)*13+'px'
      if(view.grouping!=='single'){
        heading.dataset.level=level
        heading.style.paddingInlineStart=indent
        entries.setAttribute('role','group')
        entries.setAttribute('aria-label',name)
        container.append(heading)
      }else entries.hidden=false
      if(placeholder&&id===hereIn){
        const row=button('新会话',()=>select({action:'compose'}),'blankSession')
        row.dataset.ref='blank'
        if(level)row.style.setProperty('--indent',indent)
        if(unsent?.hasDraft)row.append(node('small','草稿'))
        mark(row,shown)
        entries.append(row)
      }
      for(const child of children.get(id)||[])place(child,entries,level+1)
      // The classic quota. Five idle items (a session group counts as 1 unit), while running work,
      // pending decisions, finished unread work and the open row always stay.
      const limit=query||tagFilter||multi||view.grouping==='single'?Infinity:limits.get(id)||visibleRows
      let idle=0
      const pinnedRow=row=>row.busy||row.pending||finished.has(row.session)||row.session===here||row.session===pendingOpen
      const pinnedItem=it=>it.kind==='group'?it.allMembers.some(pinnedRow):pinnedRow(it.row)
      const standaloneRows=bucket.filter(it=>it.kind==='session').map(it=>it.row)
      const surplus=bucket.filter(it=>!pinnedItem(it)).length
      for(const it of bucket){
        if(!pinnedItem(it)&&++idle>limit)continue
        if(it.kind==='group'){
          entries.append(sessionGroupNode(it,bucket,matches,meta,tagMap,level?indent:''))
        }else{
          const row=it.row
          const box=entry(row,standaloneRows,matches.get(row.session),meta.get(groupKey(row))?.removed,meta.get(groupKey(row))?.name,tagMap,null,bucket)
          box.style.paddingInlineStart=indent
          entries.append(box)
        }
      }
      if(limit!==Infinity&&surplus>visibleRows){
        const left=surplus-limit
        const more=button(left>0?'展开其余 '+left+' 个会话':'收起',()=>{
          left>0?limits.set(id,limit+visibleRows):limits.delete(id)
          render()
        },'moreSessions')
        more.dataset.ref='rest-'+id
        if(level)more.style.setProperty('--indent',indent)
        entries.append(more)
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
      const menuFocused=menu.contains(document.activeElement)
      const replacement=[...items.querySelectorAll('button')].find(b=>b.dataset.ref===anchor.dataset.ref)
      if(!replacement||replacement.dataset.version!==anchor.dataset.version){
        menu.hidePopover()
        if(menuFocused)replacement?.focus({preventScroll:true})
      }else anchor=replacement
    }
    status.hidden=!!groups.size
    status.textContent=query?(searchPhase!=='matched'?'正在查找…':'未找到会话'):
      tagFilter?'该标签下暂无会话':
      view.archive==='only'?'暂无归档会话':'暂无会话'
    if(!groups.size&&!query&&(view.archive==='only'||tagFilter)){
      status.append(button(tagFilter?'清除标签筛选':'查看其他会话',()=>{
        if(tagFilter)tagFilter=''
        else choose('archive','hide')
        render()
      },'textlink'))
    }
    actions()
    if(focus)[...items.querySelectorAll('button')].find(b=>b.dataset.ref===focus)?.focus({preventScroll:true})
  }
  const update=(page,available,selected)=>{
    const next=page?.sessions?.filter(row=>!row.tutorial)||[]
    current=selected?page?.selected:null
    shown=selected
    const org=page?.org||null
    const signature=JSON.stringify([available,!!page?.sessions,!!selected,current,page?.selected===undefined,page?.selected,next,page?.searchTag,page?.matches,page?.projectTree,org])
    if(owner===page&&previous===signature)return
    if(owner!==page){
      collapsed.clear();chosen.clear();limits.clear();finished.clear();running.clear()
      railMode='normal';searchPhase='idle';pressed=null;dragging=null;anchor=null;previousRows=null;pendingOpen=null;tagFilter=''
      selector.setAttribute('aria-pressed','false')
      clearTimeout(waiting);waiting=0;search.value=query='';searchBox.hidden=batch.hidden=true
      finder.setAttribute('aria-expanded','false')
      if(menu.matches(':popover-open'))menu.hidePopover()
    }
    previous=signature
    const changed=current!==owner?.railSession
    const refreshSearch=query && previousRows!==next.map(s=>s.session+'-'+s.seq).join('|')
    previousRows=next.map(s=>s.session+'-'+s.seq).join('|')
    owner=page
    if(query && !refreshSearch && owner.searchTag===tag && Array.isArray(owner.matches))searchPhase='matched'
    start.hidden=!available
    start.disabled=!!page&&!page.sessions
    projects.hidden=!page
    if(!page?.sessions){
      items.replaceChildren()
      heading.hidden=status.hidden=orgNotice.hidden=tagFilterBar.hidden=true
      rows=[]
      return
    }
    heading.hidden=false
    rows=next
    if(changed){
      const target=rows.find(r=>r.session===current)
      if(target){
        const sg=target.groupId?(org?.groups||[]).find(g=>g.id===target.groupId):null
        reveal(displayWorkspace(target,sg))
      }
      owner.railSession=current
    }
    const ids=new Set(rows.map(r=>r.session))
    syncOrder()
    // Work that ended while another conversation was open stays marked until it is read.
    const now=new Set(rows.filter(r=>r.busy).map(r=>r.session))
    for(const id of running)if(!now.has(id)&&id!==current&&ids.has(id))finished.add(id)
    for(const id of finished)if(now.has(id)||id===current||!ids.has(id))finished.delete(id)
    running=now
    for(const id of chosen)if(!ids.has(id))chosen.delete(id)
    if(refreshSearch)matches()
    else render()
  }
  update.view=saved=>{
    for(const k of Object.keys(choices))view[k]=saved[k]
    order=saved.sessions
    projectOrder=saved.projects
    syncOrder()
    render()
    onViewChange?.({...view})
  }
  update.groupsView=saved=>{
    collapsedGroups.clear()
    for(const id of saved?.collapsedGroups||[])collapsedGroups.add(id)
    render()
  }
  update.getView=()=>({...view})
  update.setView=(k,v)=>{
    if(!choices[k])return
    choose(k,v)
    toggleSelect(false)
  }
  // D-33. Open the search field from the keyboard, also from inside the signed page.
  update.find=()=>{if(!projects.hidden&&!heading.hidden){toggleSearch(true);search.select()}}
  return update
}
