// D-35. One set of controls for every Host surface. None of them falls back to the browser's own
// select popup, checkbox, slider or search field. Each keeps the matching ARIA role and keyboard use.
export function node(tag,text,cls){
  const e=document.createElement(tag)
  if(text!=null)e.textContent=text
  if(cls)e.className=cls
  return e
}
const paths={
  down:'m6 9 6 6 6-6',right:'m9 6 6 6-6 6',back:'m15 6-6 6 6 6',check:'m5 12.5 4.5 4.5L19 7.5',close:'M6 6l12 12M18 6 6 18',
  plus:'M12 5v14M5 12h14',minus:'M6 12h12',search:'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14ZM20 20l-4-4',more:'M5 12h.01M12 12h.01M19 12h.01',
  refresh:'M20 11a8 8 0 1 0-2.3 6.3M20 5v6h-6',route:'M4 12h4c2.5 0 3.5-6 6.5-6H20m0 0-2.5-2.5M20 6l-2.5 2.5M8 12c2.5 0 3.5 6 6.5 6H20m0 0-2.5-2.5M20 18l-2.5 2.5',
  models:'M12 3 4 7.5v9L12 21l8-4.5v-9zM4 7.5l8 4.5 8-4.5M12 12v9',
  grip:'M9 6h.01M9 12h.01M9 18h.01M15 6h.01M15 12h.01M15 18h.01',sliders:'M4 7h9M17 7h3M4 17h3M11 17h9M15 4.500v5M9 14.500v5',
  standby:'M7 5v7a3 3 0 0 0 3 3h8M15 12l3 3-3 3',
  plan:'M9 5H7a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-2M9 5a2 2 0 0 1 2-2h2a2 2 0 0 1 2 2M9 5h6M9 12h6M9 16h4',
  shield:'M12 3 5 6v6c0 4.6 3 7.7 7 9 4-1.3 7-4.4 7-9V6Z',
  edit:'M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4Z',
  alert:'M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0ZM12 9v4M12 17h.01',
  folder:'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z',
  usage:'M3 3v16a2 2 0 0 0 2 2h16M8 17v-5m5 5V6m5 11v-8',
  link:'M10 13a5 5 0 0 0 7.1 0l2.1-2.1a5 5 0 0 0-7.1-7.1L10.6 5.3M14 11a5 5 0 0 0-7.1 0l-2.1 2.1a5 5 0 0 0 7.1 7.1l1.5-1.5',
  external:'M14 5h5v5M19 5l-9 9M17 13v5a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V8a1 1 0 0 1 1-1h5',
  clock:'M12 7v5l3 2M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18Z'
}
export function icon(name){
  const svg=document.createElementNS('http://www.w3.org/2000/svg','svg')
  svg.setAttribute('viewBox','0 0 24 24')
  svg.setAttribute('aria-hidden','true')
  svg.dataset.icon=name
  const path=document.createElementNS('http://www.w3.org/2000/svg','path')
  path.setAttribute('d',paths[name])
  svg.append(path)
  return svg
}
export function iconButton(name,label,action,cls=''){
  const b=node('button',null,'uiIcon '+cls)
  b.type='button'
  b.title=label
  b.setAttribute('aria-label',label)
  b.append(icon(name))
  b.onclick=e=>{if(e.isTrusted)action(e)}
  return b
}

/** A checkbox or switch. `item` has `checked`, `disabled` and `onchange` like the input it replaces. */
export function binary(role,label,checked,cls,item=node('button',null,cls)){
  item.type='button'
  item.setAttribute('role',role)
  const set=value=>item.setAttribute('aria-checked',String(!!value))
  set(checked)
  Object.defineProperty(item,'checked',{get:()=>item.getAttribute('aria-checked')==='true',set})
  item.addEventListener('click',()=>{
    set(!item.checked)
    item.dispatchEvent(new Event('change',{bubbles:true}))
  })
  if(label)item.setAttribute('aria-label',label)
  return item
}
export function toggle(label,checked=false){
  const item=binary('checkbox',label,checked,'uiCheck')
  const mark=node('span',null,'uiBox')
  mark.append(icon('check'))
  item.append(mark,node('span',label))
  return {box:item,item}
}
export function switcher(label,checked=false,onchange=null){
  const item=binary('switch',label,checked,'uiSwitch')
  item.append(node('span'))
  if(onchange)item.onchange=()=>onchange(item.checked)
  return item
}

/** Text entry. Search fields are plain text with our own clear button. */
export function entry(label,{placeholder='',type='text',value='',rows=0,mono=false}={}){
  const item=node(rows?'textarea':'input')
  if(rows)item.rows=rows
  else item.type=type
  item.className='uiInput'+(mono?' mono':'')
  item.setAttribute('aria-label',label)
  item.autocomplete=type==='password'?'new-password':'off'
  if(type==='password')item.setAttribute('autocapitalize','none')
  item.spellcheck=false
  item.placeholder=placeholder
  item.value=value
  return item
}
export function searchBox(label,oninput){
  const box=node('div',null,'uiSearch'),item=entry(label,{placeholder:label})
  item.setAttribute('role','searchbox')
  const clear=iconButton('close','清除搜索',()=>{item.value='';clear.hidden=true;oninput('');item.focus()})
  clear.hidden=true
  item.oninput=()=>{clear.hidden=!item.value;oninput(item.value.trim().toLocaleLowerCase())}
  box.append(icon('search'),item,clear)
  return {box,item}
}

let openPopup=null
export function closePopup(restore=false){
  const last=openPopup
  openPopup=null
  if(!last)return false
  if(last.popup.isConnected){
    try{if(last.popup.matches(':popover-open'))last.popup.hidePopover()}catch{}
    last.popup.remove()
  }
  last.trigger.setAttribute('aria-expanded','false')
  if(restore&&last.trigger.isConnected)last.trigger.focus({preventScroll:true})
  return true
}
// A popover inside the trigger's own dialog (or an embedded panel marked data-popup-host) stays above it and remains operable.
function showPopup(trigger,popup,{align='start',match=false}={}){
  closePopup()
  popup.popover='manual'
  ;(trigger.closest('dialog,[popover],[data-popup-host]')||document.body).append(popup)
  popup.showPopover()
  const r=trigger.getBoundingClientRect(),gap=5,edge=8
  if(match)popup.style.minWidth=r.width+'px'
  const below=innerHeight-r.bottom-gap-edge,above=r.top-gap-edge
  const up=popup.offsetHeight>below&&above>below
  popup.style.maxHeight=Math.max(120,Math.min(360,up?above:below))+'px'
  const w=popup.offsetWidth,h=popup.offsetHeight
  popup.style.left=Math.max(edge,Math.min(innerWidth-w-edge,align==='end'?r.right-w:r.left))+'px'
  popup.style.top=(up?r.top-gap-h:r.bottom+gap)+'px'
  trigger.setAttribute('aria-expanded','true')
  openPopup={trigger,popup,top:r.top}
}
if(typeof document!=='undefined'){
  document.addEventListener('pointerdown',e=>{
    if(!openPopup)return
    if(!openPopup.popup.isConnected||(!openPopup.popup.contains(e.target)&&!openPopup.trigger.contains(e.target)))closePopup()
  },true)
  addEventListener('resize',()=>closePopup())
  // Only a scroll that really moved the control closes it. One that was already under way does not.
  document.addEventListener('scroll',()=>{
    if(!openPopup)return
    if(!openPopup.popup.isConnected||!openPopup.trigger.isConnected||Math.abs(openPopup.trigger.getBoundingClientRect().top-openPopup.top)>2)closePopup()
  },true)
}

/**
 * A single choice. Options are {value,label,hint,meta,group,disabled}. `item` has `value`,
 * `disabled` and `onchange`, and `options` can be replaced.
 */
export function picker(label,options=[],{value,width,align,placeholder='请选择',search=10,onchange=null}={}){
  const item=node('button',null,'uiSelect')
  item.type='button'
  item.setAttribute('role','combobox')
  item.setAttribute('aria-haspopup','listbox')
  item.setAttribute('aria-expanded','false')
  if(width)item.style.width=width
  const shown=node('span',null,'uiSelectText')
  item.append(shown,icon('down'))
  let list=options,current=value??options.find(o=>!o.disabled)?.value??''
  function paint(){
    const now=list.find(o=>o.value===current)
    shown.textContent=now?.label??placeholder
    shown.classList.toggle('empty',!now)
    item.setAttribute('aria-label',label+'：'+shown.textContent)
    item.dataset.value=current
  }
  Object.defineProperty(item,'value',{get:()=>current,set:v=>{current=v;paint()}})
  Object.defineProperty(item,'options',{get:()=>list,set:v=>{list=v;paint()}})
  paint()
  if(onchange)item.onchange=()=>onchange(current)
  function open(){
    const popup=node('div',null,'uiPopup')
    const box=node('div',null,'uiOptions')
    box.setAttribute('role','listbox')
    box.setAttribute('aria-label',label)
    box.tabIndex=-1
    let rows=[],at=-1,typed='',timer
    function mark(i){
      rows[at]?.el.classList.remove('active')
      at=i
      const row=rows[i]
      if(!row)return
      row.el.classList.add('active')
      row.el.scrollIntoView({block:'nearest'})
      ;(filter?.item||box).setAttribute('aria-activedescendant',row.el.id)
    }
    function pick(row){
      closePopup(true)
      if(row.o.value===current)return
      item.value=row.o.value
      item.dispatchEvent(new Event('change',{bubbles:true}))
    }
    function fill(term=''){
      box.replaceChildren()
      rows=[]
      let group
      for(const o of list){
        if(term&&![o.label,o.hint,o.meta,o.group].some(t=>t?.toLocaleLowerCase().includes(term)))continue
        if(o.group!==group&&(group=o.group))box.append(node('div',group,'uiGroup'))
        const el=node('div',null,'uiOption')
        el.id='uiOption-'+rows.length
        el.setAttribute('role','option')
        el.setAttribute('aria-selected',String(o.value===current))
        const text=node('span',null,'uiOptionText')
        text.append(node('span',o.label))
        if(o.hint)text.append(node('small',o.hint))
        el.append(text)
        if(o.meta)el.append(node('small',o.meta,'uiOptionMeta'))
        el.append(icon('check'))
        if(o.disabled)el.setAttribute('aria-disabled','true')
        const row={el,o}
        el.onpointermove=()=>{if(rows[at]!==row&&!o.disabled)mark(rows.indexOf(row))}
        el.onclick=e=>{if(e.isTrusted&&!o.disabled)pick(row)}
        rows.push(row)
        box.append(el)
      }
      if(!rows.length)box.append(node('p','没有匹配的选项。','uiEmpty'))
      const first=rows.findIndex(r=>r.o.value===current&&!r.o.disabled)
      mark(first>=0&&!term?first:rows.findIndex(r=>!r.o.disabled))
    }
    const filter=list.length>search?searchBox('搜索',fill):null
    if(filter)popup.append(filter.box)
    popup.append(box)
    fill()
    showPopup(item,popup,{align,match:true})
    ;(filter?.item||box).focus({preventScroll:true})
    rows[at]?.el.scrollIntoView({block:'nearest'})
    popup.onkeydown=e=>{
      if(e.isComposing)return
      const move=(from,step)=>{
        for(let i=from;i>=0&&i<rows.length;i+=step)if(!rows[i].o.disabled){mark(i);return}
      }
      if(e.key==='ArrowDown')move(at+1,1)
      else if(e.key==='ArrowUp')move(at-1,-1)
      else if(e.key==='Home'&&!filter)move(0,1)
      else if(e.key==='End'&&!filter)move(rows.length-1,-1)
      else if(e.key==='Enter'||e.key===' '&&!filter){if(rows[at])pick(rows[at])}
      else if(e.key==='Escape')closePopup(true)
      else if(e.key==='Tab'){closePopup(true);return}
      else if(!filter&&e.key.length===1&&!e.ctrlKey&&!e.metaKey){
        clearTimeout(timer)
        typed+=e.key.toLocaleLowerCase()
        timer=setTimeout(()=>{typed=''},600)
        const i=rows.findIndex(r=>!r.o.disabled&&r.o.label.toLocaleLowerCase().startsWith(typed))
        if(i>=0)mark(i)
        return
      }else return
      e.preventDefault()
      e.stopPropagation()
    }
  }
  item.onclick=()=>openPopup?.trigger===item?closePopup():open()
  item.addEventListener('keydown',e=>{
    if((e.key==='ArrowDown'||e.key==='ArrowUp')&&openPopup?.trigger!==item){e.preventDefault();open()}
  })
  return item
}

/** A command menu. Rows are [label,action,{danger,disabled}]; null draws a divider. */
export function commandMenu(trigger,rows,align='end'){
  if(openPopup?.trigger===trigger){closePopup();return}
  const popup=node('div',null,'uiPopup uiMenu')
  popup.setAttribute('role','menu')
  for(const row of rows){
    if(!row){popup.append(node('hr'));continue}
    const b=node('button',row[0],row[2]?.danger?'danger':'')
    b.type='button'
    b.setAttribute('role','menuitem')
    b.disabled=!!row[2]?.disabled
    b.onclick=e=>{if(e.isTrusted){closePopup(true);row[1]()}}
    popup.append(b)
  }
  popup.onkeydown=e=>{
    const items=[...popup.querySelectorAll('button:not(:disabled)')],at=items.indexOf(document.activeElement)
    if(e.key==='ArrowDown')items[(at+1)%items.length]?.focus()
    else if(e.key==='ArrowUp')items[(at-1+items.length)%items.length]?.focus()
    else if(e.key==='Escape')closePopup(true)
    else if(e.key==='Tab'){closePopup(true);return}
    else return
    e.preventDefault()
    e.stopPropagation()
  }
  showPopup(trigger,popup,{align})
  popup.querySelector('button:not(:disabled)')?.focus({preventScroll:true})
}

/** Replaces a range input. The element keeps `min`, `max`, `step`, `value` and the input event. */
export function slider(item){
  let min=0,max=100,step=1,value=0
  const fill=node('span')
  item.classList.add('uiSlider')
  item.setAttribute('role','slider')
  item.tabIndex=0
  item.append(fill)
  function paint(){
    const part=max>min?(value-min)/(max-min):0
    item.style.setProperty('--at',Math.max(0,Math.min(1,part)))
    for(const [name,v] of [['min',min],['max',max],['now',value]])item.setAttribute('aria-value'+name,String(v))
  }
  const define=(name,get,set)=>Object.defineProperty(item,name,{get:()=>String(get()),set:v=>{set(Number(v));paint()}})
  define('min',()=>min,v=>{min=v})
  define('max',()=>max,v=>{max=v})
  define('step',()=>step,v=>{step=v||1})
  define('value',()=>value,v=>{value=Math.max(min,Math.min(max,v))})
  Object.defineProperty(item,'disabled',{get:()=>item.getAttribute('aria-disabled')==='true',
    set:v=>{item.setAttribute('aria-disabled',String(!!v));item.tabIndex=v?-1:0}})
  function change(next){
    if(item.disabled)return
    const before=value
    value=Math.max(min,Math.min(max,min+Math.round((next-min)/step)*step))
    paint()
    if(value!==before)item.dispatchEvent(new Event('input',{bubbles:true}))
  }
  const point=e=>{
    const r=item.getBoundingClientRect()
    change(min+(e.clientX-r.left-8)/Math.max(1,r.width-16)*(max-min))
  }
  let draggingPointerId=null
  const endDrag=(e,commit)=>{
    if(draggingPointerId===null||e.pointerId!==draggingPointerId)return
    draggingPointerId=null
    if(item.hasPointerCapture(e.pointerId))item.releasePointerCapture(e.pointerId)
    if(commit&&!item.disabled)item.dispatchEvent(new Event('change',{bubbles:true}))
  }
  item.onpointerdown=e=>{
    if(item.disabled||draggingPointerId!==null||!e.isPrimary||e.button!==0)return
    draggingPointerId=e.pointerId
    item.setPointerCapture(e.pointerId)
    point(e)
  }
  item.onpointermove=e=>{if(draggingPointerId===e.pointerId)point(e)}
  item.onpointerup=e=>endDrag(e,true)
  item.onpointercancel=e=>endDrag(e,false)
  item.onlostpointercapture=e=>endDrag(e,false)
  item.addEventListener('keydown',e=>{
    const big=Math.max(step,(max-min)/10)
    const to={ArrowRight:value+step,ArrowUp:value+step,ArrowLeft:value-step,ArrowDown:value-step,
      PageUp:value+big,PageDown:value-big,Home:min,End:max}[e.key]
    if(to===undefined)return
    e.preventDefault()
    change(to)
    item.dispatchEvent(new Event('change',{bubbles:true}))
  })
  paint()
  return item
}

/** Reorder rows by dragging the handle, or with Alt+arrow keys on it. Calls back with the new id order. */
export function sortable(list,done){
  const rows=()=>[...list.querySelectorAll(':scope > [data-sort]')]
  const ids=()=>rows().map(r=>r.dataset.sort)
  let drag=null
  list.addEventListener('pointerdown',e=>{
    if(drag)return
    const grip=e.target.closest('[data-grip]')
    if(!grip||!e.isTrusted||!e.isPrimary||e.button)return
    const moving=grip.closest('[data-sort]')
    if(!moving)return
    e.preventDefault()
    drag={moving,pointerId:e.pointerId,before:ids().join('\n')}
    moving.classList.add('dragging')
    list.setPointerCapture(e.pointerId)
  })
  list.addEventListener('pointermove',e=>{
    if(!drag||e.pointerId!==drag.pointerId)return
    const moving=drag.moving
    const next=rows().find(r=>r!==moving&&e.clientY<r.getBoundingClientRect().top+r.offsetHeight/2)
    const last=rows().at(-1)
    if(next){if(moving.nextElementSibling!==next)next.before(moving)}
    else if(last!==moving)last.after(moving)
  })
  const drop=e=>{
    if(!drag||e.pointerId!==drag.pointerId)return
    const current=drag
    drag=null
    if(list.hasPointerCapture(current.pointerId))list.releasePointerCapture(current.pointerId)
    current.moving.classList.remove('dragging')
    if(ids().join('\n')!==current.before)done(ids())
  }
  list.addEventListener('pointerup',drop)
  list.addEventListener('pointercancel',drop)
  list.addEventListener('lostpointercapture',drop)
  list.addEventListener('keydown',e=>{
    const row=e.target.closest('[data-sort]')
    if(!row||!e.altKey||!['ArrowUp','ArrowDown'].includes(e.key))return
    const held=document.activeElement,all=rows(),to=all.indexOf(row)+(e.key==='ArrowUp'?-1:1)
    if(to<0||to>=all.length)return
    e.preventDefault()
    if(e.key==='ArrowUp')all[to].before(row);else all[to].after(row)
    held.focus({preventScroll:true})
    done(ids())
  })
}

/** Close a modal dialog when the user clicks its backdrop (drag-safe, respects nested popups). */
export function backdropClose(dialog,onClose){
  let armed=false
  const outside=e=>{
    if(e.target!==dialog)return false
    const r=dialog.getBoundingClientRect()
    return e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom
  }
  dialog.addEventListener('pointerdown',e=>{armed=e.button===0&&outside(e)})
  dialog.addEventListener('pointerup',e=>{if(armed&&!outside(e))armed=false})
  dialog.addEventListener('pointercancel',()=>{armed=false})
  dialog.addEventListener('close',()=>{armed=false})
  dialog.addEventListener('click',e=>{
    if(!armed)return
    armed=false
    // The second half of the double click that opened this dialog is not a wish to close it.
    if(!outside(e)||e.detail>1)return
    if(closePopup(true))return
    onClose()
  })
}

/** A nested dialog. Resolves when closed; `fill` receives the body, the footer and a close function. */
export function sheet(title,cls,fill){
  return new Promise(resolve=>{
    const dialog=node('dialog',null,'uiDialog '+cls)
    const head=node('header'),heading=node('h2',title)
    heading.id='uiDialogTitle-'+Math.random().toString(36).slice(2)
    dialog.setAttribute('aria-labelledby',heading.id)
    const body=node('div',null,'uiDialogBody'),footer=node('footer')
    let ended=false
    const close=value=>{
      if(ended)return
      ended=true
      closePopup()
      if(dialog.open)dialog.close()
      dialog.remove()
      resolve(value)
    }
    head.append(heading,iconButton('close','关闭',()=>close()))
    dialog.append(head,body,footer)
    dialog.oncancel=e=>{e.preventDefault();if(e.target===dialog&&!closePopup(true))close()}
    dialog.addEventListener('close',()=>{
      if(ended)return
      ended=true
      closePopup()
      dialog.remove()
      resolve(undefined)
    })
    backdropClose(dialog,()=>close())
    document.body.append(dialog)
    fill({dialog,head,heading,body,footer,close})
    dialog.showModal()
    ;(body.querySelector('input:not(:disabled),textarea')||footer.querySelector('button:last-child'))?.focus()
  })
}
export function confirmSheet(title,text,action,danger=true){
  return sheet(title,'uiConfirm',({body,footer,close})=>{
    body.append(node('p',text))
    const no=node('button','取消','secondary'),yes=node('button',action,danger?'danger':'primary')
    no.type=yes.type='button'
    no.onclick=()=>close(false)
    // D-106. A held key that opened the sheet is not a second, deliberate confirmation.
    yes.onkeydown=e=>{if(e.key==='Enter'&&e.repeat)e.preventDefault()}
    yes.onclick=e=>{if(e.isTrusted)close(true)}
    footer.append(no,yes)
  })
}
