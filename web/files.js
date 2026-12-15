import { tokens } from './highlight.js'

// S-51, R-24. The owner's read-only view of one project file. File contents reach this page only.
// Everything below is built from text nodes. Nothing here loads a resource or opens an address.
const MAX_COLOUR=200_000
// The inline patterns are quadratic in the worst case. Nobody reads a paragraph this long.
const MAX_LINE=6000
const reasons={
  binary:'这是二进制文件，或者不是 UTF-8 文本，不能预览。',
  link:'这是链接，或者所在目录是链接。不跟随链接。',
  alias:'这份文件有多个硬链接，无法确认它只属于这个项目。',
  special:'这不是普通文件。',
  missing:'文件不在了，可能已被移动或删除。请重新读取文件列表。',
  notFolder:'所在目录已变成别的内容。请重新读取文件列表。',
  denied:'所有者或权限不符，无法安全读取。',
  changed:'读取期间文件发生了变化。请关闭后重新打开。',
  name:'文件名含有不支持的字符，不能打开。',
  unbound:'这个会话还没有关联项目。',
  moved:'项目目录不在原来的位置，或者权限已改变。',
  closed:'需要重新选择这个项目的目录。',
  readOnly:'这个会话只读，不能查看项目文件。'
}
function node(tag,text,cls){
  const e=document.createElement(tag)
  if(text!=null)e.textContent=text
  if(cls)e.className=cls
  return e
}
export const bytes=n=>n<1024?n+' 字节':n<1048576?(n/1024).toFixed(1)+' KB':(n/1048576).toFixed(1)+' MB'
function coloured(target,text,name){
  if(text.length>MAX_COLOUR){target.append(text);return target}
  for(const [kind,part] of tokens(text,name))target.append(kind?node('span',part,'code-'+kind):part)
  return target
}
function source(text,name){
  const box=node('div',null,'fileCode'),lines=text.split('\n').length-(text.endsWith('\n')?1:0)
  const numbers=node('pre',Array.from({length:Math.max(lines,1)},(_,i)=>i+1).join('\n'),'fileLines')
  numbers.setAttribute('aria-hidden','true')
  box.tabIndex=0
  box.setAttribute('role','region')
  box.setAttribute('aria-label','文件内容')
  box.append(numbers,coloured(node('pre'),text,name))
  return box
}

function inline(target,text,depth=0){
  if(depth>6||text.length>MAX_LINE){target.append(text);return target}
  let at=0
  const pattern=/(`+)([\s\S]+?)\1(?!`)|!\[([^\]\n]*)\]\(([^()\s]*)(?:\s+"[^"\n]*")?\)|\[([^\]\n]+)\]\(([^()\s]*)(?:\s+"[^"\n]*")?\)|\*\*([^*\n]+(?:\*[^*\n]+\*[^*\n]*)*)\*\*|(?<![\w*])\*([^*\s][^*\n]*)\*|(?<!\w)_([^_\s][^_\n]*)_(?!\w)|~~([^~\n]+)~~|\\([\\`*_{}[\]()#+\-.!|~>])/g
  for(const m of text.matchAll(pattern)){
    target.append(text.slice(at,m.index))
    at=m.index+m[0].length
    if(m[1])target.append(node('code',m[2].trim()||m[2]))
    else if(m[3]!=null)target.append(node('span','［图片 '+(m[3]||m[4])+'］','fileImageName'))
    else if(m[5]!=null){
      // An address is shown, never followed.
      const link=inline(node('span',null,'fileLinkText'),m[5],depth+1)
      link.title=m[6]
      target.append(link)
    }
    else if(m[7]!=null)target.append(inline(node('strong'),m[7],depth+1))
    else if(m[8]!=null||m[9]!=null)target.append(inline(node('em'),m[8]??m[9],depth+1))
    else if(m[10]!=null)target.append(node('s',m[10]))
    else target.append(m[11])
  }
  target.append(text.slice(at))
  return target
}
const cells=row=>row.trim().replace(/^\||\|$/g,'').split(/(?<!\\)\|/).map(c=>c.trim().replaceAll('\\|','|'))
const item=/^(\s*)([-*+]|\d{1,9}[.)])(?:\s+(.*))?$/
const rule=/^\s{0,3}([-*_])(?:\s*\1){2,}\s*$/
function blocks(target,lines,depth=0){
  let i=0
  while(i<lines.length){
    const text=lines[i]
    if(!text.trim()){i++;continue}
    if(text.length>MAX_LINE){target.append(node('p',text));i++;continue}
    const fence=text.match(/^\s{0,3}(`{3,}|~{3,})\s*([^\s`]*)/)
    if(fence){
      const body=[]
      for(i++;i<lines.length&&!(lines[i].trim().startsWith(fence[1])&&!lines[i].trim().replaceAll(fence[1][0],''));i++)body.push(lines[i])
      i++
      target.append(coloured(node('pre',null,'fileBlock'),body.join('\n'),'x.'+(fence[2]||'').toLowerCase()))
      continue
    }
    const title=text.match(/^\s{0,3}(#{1,6})\s+(.*?)(?:\s+#+)?\s*$/)
    if(title){target.append(inline(node('h'+Math.min(6,title[1].length+2)),title[2]));i++;continue}
    if(rule.test(text)){target.append(node('hr'));i++;continue}
    if(/^\s{0,3}>/.test(text)&&depth<8){
      const body=[]
      for(;i<lines.length&&/^\s{0,3}>/.test(lines[i]);i++)body.push(lines[i].replace(/^\s{0,3}> ?/,''))
      target.append(blocks(node('blockquote'),body,depth+1))
      continue
    }
    if(text.includes('|')&&/^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$/.test(lines[i+1]||'')&&cells(lines[i+1]).length===cells(text).length){
      const frame=node('div',null,'fileTable'),table=node('table'),head=node('tr')
      const width=cells(text).length
      head.append(...cells(text).map(c=>inline(node('th'),c)))
      table.append(head)
      for(i+=2;i<lines.length&&lines[i].includes('|')&&lines[i].trim();i++){
        const row=node('tr')
        row.append(...cells(lines[i]).slice(0,width).map(c=>inline(node('td'),c)))
        table.append(row)
      }
      frame.append(table)
      target.append(frame)
      continue
    }
    const start=text.match(item)
    if(start&&depth<8){
      const ordered=/\d/.test(start[2]),indent=start[1].length,list=node(ordered?'ol':'ul')
      if(ordered)list.start=parseInt(start[2])
      while(i<lines.length){
        const next=lines[i].match(item)
        if(!next||next[1].length>indent+3||next[1].length<indent||/\d/.test(next[2])!==ordered||rule.test(lines[i]))break
        const inner=next[1].length+next[2].length+1,body=[next[3]||'']
        for(i++;i<lines.length;i++){
          const line=lines[i],space=line.length-line.trimStart().length
          if(!line.trim()){
            const after=lines[i+1]||''
            if(after.trim()&&after.length-after.trimStart().length>=inner)body.push('')
            else break
          }else if(space>=inner||space>indent)body.push(line.slice(Math.min(space,inner)))
          else break
        }
        while(i<lines.length&&!lines[i].trim()&&(lines[i+1]||'').match(item)?.[1].length===indent)i++
        const row=node('li'),task=body[0].match(/^\[([ xX])\]\s+(.*)$/)
        if(task){row.className='fileTask';row.append(task[1]===' '?'☐ ':'☑ ');body[0]=task[2]}
        // One plain line needs no paragraph of its own.
        if(body.length===1)inline(row,body[0])
        else{inline(row,body[0]);blocks(row,body.slice(1),depth+1)}
        list.append(row)
      }
      target.append(list)
      continue
    }
    const body=[text]
    for(i++;i<lines.length&&lines[i].trim()&&!/^\s{0,3}(?:#{1,6}\s|>|`{3}|~{3})/.test(lines[i])&&!item.test(lines[i])&&!rule.test(lines[i]);i++)body.push(lines[i])
    target.append(inline(node('p'),body.map(s=>s.trimStart()).join('\n')))
  }
  return target
}
export function markdown(text){
  const lines=text.replaceAll('\r\n','\n').split('\n'),page=node('article',null,'fileProse')
  if(lines[0]==='---'){
    const end=lines.indexOf('---',1)
    if(end>0&&end<200)page.append(coloured(node('pre',null,'fileBlock'),lines.splice(0,end+1).slice(1,-1).join('\n'),'x.yaml'))
  }
  return blocks(page,lines)
}

// page(title, rows, actions) and button(label, action) belong to the trusted sheet.
export function showFile(value,{page,button}){
  const name=value.path.split('/').at(-1)||'项目文件'
  const place=node('p',null,'filePlace')
  place.append(node('span',value.path||'没有可用的项目目录'))
  if(value.size)place.append(node('small',bytes(value.size)))
  if(value.kind==='unavailable'){
    const why=value.reason==='large'?'文件过大，不能预览。这类文件最多显示 '+bytes(value.limit)+'。':reasons[value.reason]||'无法预览这份文件。'
    return page(name,[place,node('p',why,'fileNotice')])
  }
  const picture=()=>{
    const frame=node('div',null,'fileImage'),image=node('img')
    image.alt=name
    image.onerror=()=>frame.replaceChildren(node('p','图片内容已损坏，无法显示。','fileNotice'))
    image.src='data:'+value.mime+';base64,'+value.data
    frame.append(image)
    return frame
  }
  const plain=()=>value.text===''?node('p','空文件。','fileNotice'):source(value.text,value.path)
  const rich=value.kind==='image'?picture:
    /\.(md|markdown|mdown)$/i.test(name)&&value.text.length<=MAX_COLOUR&&value.text?()=>markdown(value.text):null
  const render=original=>page(name,[place,
    value.text?.length>MAX_COLOUR&&node('p','内容较长，不着色。','fileNotice'),
    rich&&!original?rich():plain()],
    rich&&value.text?[button(original?(value.kind==='image'?'查看图片':'查看排版'):'查看原文',()=>render(!original))]:[])
  render(false)
}
