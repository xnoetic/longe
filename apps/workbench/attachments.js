// S-54 to S-57, R-25. Pictures and text files that travel with one message, ported from
// longe-legacy 7d9f6a6 (ui-attachment, Longe.Attachment). The page decodes and shrinks a picture,
// the executor checks the bytes again. Only data: addresses are used, so nothing leaves the frame.
const fileLimits={count:10,total:16*1024*1024,picked:20*1024*1024,image:3584*1024,text:256*1024,
  side:8192,source:64e6,pixels:2048*2048,piece:513*1024}
const fileNotes=new Map(),fileThumbs=new Map(),fileFacts=new Map()
let adding=[],fileTurn=0,dragDepth=0,settling=[]
const draftFiles=()=>state?.attachments||[]
const isErased=f=>!!state?.erased?.includes(f.id)
const isImage=f=>f.type!=='text/plain'
const byteLabel=n=>n<1024?n+' B':n<1024*1024?Math.round(n/1024)+' KB':(n/1024/1024).toFixed(1)+' MB'
const canAttach=()=>!!state&&!aborted&&!opening&&!starting&&!sending&&!presenting&&!pending&&!conflict&&!spacePaused()&&!state.readOnly
const canWait=()=>!!state&&!aborted&&!presenting&&!pending&&!conflict&&!spacePaused()&&!state.readOnly&&unsettled()
// A model that has not been chosen yet cannot refuse anything.
const imageRefused=()=>!!state?.model&&!state.images&&draftFiles().some(isImage)
// D-114 (#304). Read pixel dimensions from attachment stamp, session snapshot dimensions map, or local cache.
function imageSize(file){
  if(!isImage(file))return null
  if(file.width>0&&file.height>0)return {width:file.width,height:file.height}
  const fromState=state?.attachmentDimensions?.[file.id]
  if(fromState?.width>0&&fromState?.height>0)return fromState
  const cached=fileFacts.get(file.id)
  return cached?.width>0&&cached?.height>0?cached:null
}
function oversizeImages(){
  const limit=state?.maxImageDimension
  if(!state?.model||!state.images||!(limit>0))return []
  const list=[]
  for(const file of draftFiles()){
    const size=imageSize(file)
    if(size&&Math.max(size.width,size.height)>limit)list.push({file,width:size.width,height:size.height,limit})
  }
  return list
}

// ---- Reading what the user handed over
function u32(d,i,little){return new DataView(d.buffer,d.byteOffset).getUint32(i,little)}
function imageType(d){
  const text=(from,to)=>String.fromCharCode(...d.subarray(from,to))
  if(text(0,8)==='\x89PNG\r\n\x1a\n')return 'image/png'
  if(d[0]===255&&d[1]===216&&d[2]===255)return 'image/jpeg'
  if(text(0,4)==='RIFF'&&text(8,12)==='WEBP')return 'image/webp'
  return /^GIF8[79]a$/.test(text(0,6))?'image/gif':null
}
// Pixel size, and whether the container holds the picture and nothing about where it came from.
function imageFacts(d,type){
  let width=0,height=0,clean=true
  if(type==='image/gif')return {width:d[6]|d[7]<<8,height:d[8]|d[9]<<8,clean:false}
  if(type==='image/png'){
    const plain=['IHDR','PLTE','IDAT','IEND','tRNS','gAMA','cHRM','sRGB','sBIT','pHYs','bKGD']
    width=u32(d,16);height=u32(d,20)
    let at=8,name=''
    while(name!=='IEND'&&at+8<=d.length){
      name=String.fromCharCode(...d.subarray(at+4,at+8))
      clean&&=plain.includes(name)
      at+=12+u32(d,at)
    }
    return {width,height,clean:clean&&name==='IEND'&&at===d.length}
  }
  if(type==='image/jpeg'){
    let at=2
    while(at+9<d.length&&d[at]===255&&d[at+1]!==0xda){
      const kind=d[at+1]
      if(kind===255){at++;continue}
      if(kind>=0xc0&&kind<=0xcf&&![0xc4,0xc8,0xcc].includes(kind)){height=d[at+5]<<8|d[at+6];width=d[at+7]<<8|d[at+8]}
      if(kind>=0xe1&&kind<=0xed||kind===0xef||kind===0xfe)clean=false
      at+=2+(d[at+2]<<8|d[at+3])
    }
    return {width,height,clean:clean&&d.at(-2)===255&&d.at(-1)===0xd9}
  }
  const first=String.fromCharCode(...d.subarray(12,16)),b=d.subarray(20)
  if(first==='VP8X'){width=1+(b[4]|b[5]<<8|b[6]<<16);height=1+(b[7]|b[8]<<8|b[9]<<16);clean=!(b[0]&0x2e)}
  else if(first==='VP8L'){const n=u32(b,1,true);width=(n&0x3fff)+1;height=(n>>>14&0x3fff)+1}
  else{width=(b[6]|b[7]<<8)&0x3fff;height=(b[8]|b[9]<<8)&0x3fff}
  return {width,height,clean:clean&&u32(d,4,true)+8===d.length}
}
function encode(canvas,type,quality){
  return new Promise((done,fail)=>canvas.toBlob(b=>b?done(b):fail(Error('ATTACHMENT_BROKEN')),type,quality))
}
async function preparePicture(data,type){
  let facts
  try{facts=imageFacts(data,type)}catch{throw Error('ATTACHMENT_BROKEN')}
  if(!facts.width||!facts.height)throw Error('ATTACHMENT_BROKEN')
  if(Math.max(facts.width,facts.height)>fileLimits.side||facts.width*facts.height>fileLimits.source)throw Error('ATTACHMENT_LIMIT')
  let bitmap
  // Turns the picture upright. A broken file fails here, before anything is stored.
  try{bitmap=await createImageBitmap(new Blob([data],{type}))}catch{throw Error('ATTACHMENT_BROKEN')}
  try{
    const {width,height}=bitmap,small=width*height<=fileLimits.pixels
    if(facts.clean&&small&&data.length<=fileLimits.image)return {type,data,width,height,thumb:thumbOf(bitmap)}
    let scale=Math.min(1,Math.sqrt(fileLimits.pixels/(width*height))),result
    const canvas=document.createElement('canvas')
    for(let round=0;round<6&&!result;round++,scale*=.75){
      canvas.width=Math.max(1,Math.floor(width*scale));canvas.height=Math.max(1,Math.floor(height*scale))
      const draw=canvas.getContext('2d',{willReadFrequently:true})
      draw.imageSmoothingQuality='high'
      draw.drawImage(bitmap,0,0,canvas.width,canvas.height)
      // Screenshots stay sharp when they fit. Otherwise the ladder of longe-legacy applies.
      const tries=type==='image/jpeg'?[]:[['image/png']]
      let clear=false
      if(type!=='image/jpeg'){
        const pixels=draw.getImageData(0,0,canvas.width,canvas.height).data
        for(let i=3;i<pixels.length&&!clear;i+=4)clear=pixels[i]<255
      }
      tries.push(...[.92,.85,.75,.6].map(q=>[clear?'image/webp':'image/jpeg',q]))
      for(const [format,quality] of tries){
        const blob=await encode(canvas,format,quality)
        if(blob.size<=fileLimits.image){result={type:blob.type,data:new Uint8Array(await blob.arrayBuffer()),width:canvas.width,height:canvas.height,shrunk:canvas.width<width};break}
      }
    }
    if(!result)throw Error('ATTACHMENT_LIMIT')
    return {...result,thumb:thumbOf(bitmap),note:type==='image/gif'?'动图只取第一帧':
      result.shrunk||data.length>fileLimits.image?'已缩小，并去除附加信息':'已去除附加信息'}
  }finally{bitmap.close()}
}
async function prepareFile(file){
  if(!file.size)throw Error('ATTACHMENT_BROKEN')
  if(file.size>fileLimits.picked)throw Error('ATTACHMENT_LIMIT')
  let data
  // A folder that looks like a file, or a file removed in the meantime.
  try{data=new Uint8Array(await file.arrayBuffer())}catch{throw Error('ATTACHMENT_BROKEN')}
  const type=imageType(data)
  if(type)return preparePicture(data,type)
  try{new TextDecoder('utf-8',{fatal:true}).decode(data)}catch{throw Error('ATTACHMENT_TYPE')}
  if(data.includes(0))throw Error('ATTACHMENT_TYPE')
  if(data.length>fileLimits.text)throw Error('ATTACHMENT_LIMIT')
  return {type:'text/plain',data}
}
function thumbOf(source){
  const w=source.width||source.naturalWidth,h=source.height||source.naturalHeight,canvas=document.createElement('canvas')
  const scale=Math.min(1,440/Math.max(w,h))
  canvas.width=Math.max(1,Math.round(w*scale));canvas.height=Math.max(1,Math.round(h*scale))
  canvas.getContext('2d').drawImage(source,0,0,canvas.width,canvas.height)
  return canvas.toDataURL('image/webp',.8)
}
function base64(data){
  let text=''
  for(let i=0;i<data.length;i+=0x8000)text+=String.fromCharCode(...data.subarray(i,i+0x8000))
  return btoa(text)
}

// ---- Keeping it with the draft
async function attachFiles(files,folders=new Set()){
  if(!files.length)return
  const turn=fileTurn,failed=[],fail=(name,e)=>failed.push('「'+name+'」'+msg(e))
  const rows=files.map(file=>({id:id(),name:file.name||'附件',size:file.size,file,waiting:false}))
  // Opening a conversation and sending end by themselves, so these files wait instead of being refused.
  // They stay with the conversation they were given to. Waiting entries do not consume another batch's room.
  if(canWait()){
    for(const row of rows)row.waiting=true
    adding.push(...rows)
    actions()
    while((unsettled()||presenting)&&!aborted)await new Promise(done=>settling.push(done))
    if(aborted)return
    if(turn!==fileTurn)return toast('未添加完的附件没有保留')
    adding=adding.filter(a=>!rows.includes(a))
    for(const row of rows)row.waiting=false
    actions()
  }
  if(!canAttach())return toast('现在不能添加附件')
  const room=fileLimits.count-draftFiles().length-adding.filter(a=>!a.waiting).length
  const accepted=[]
  for(const row of rows){
    if(folders.has(row.file))failed.push('「'+row.name+'」是文件夹，请选择其中的文件。')
    else if(accepted.length>=room)fail(row.name,Error('ATTACHMENT_LIMIT'))
    else accepted.push(row)
  }
  adding.push(...accepted)
  hide();actions()
  for(const row of accepted){
    try{
      const ready=await prepareFile(row.file)
      if(turn!==fileTurn||aborted)return
      await storeFile({...row,...ready})
    }catch(e){
      if(turn!==fileTurn||aborted)return
      if(conflict)break
      fail(row.name,e)
    }finally{
      adding=adding.filter(a=>a!==row)
      if(turn===fileTurn){actions()}
    }
  }
  if(conflict){adding=adding.filter(a=>!accepted.includes(a));actions();return}
  if(failed.length)alertBox(failed.join('\n'))
  takeFocus()
}
// Runs in the same slot as autosave: leaving, sending and switching already wait for that slot.
async function storeFile(row){
  const turn=fileTurn
  do await flush();while(saving)
  if(turn!==fileTurn||conflict||pending||aborted)throw Error('STALE')
  if(spacePaused())throw Error('STORAGE_PAUSED')
  await ensureSession()
  if(turn!==fileTurn||aborted)throw Error('STALE')
  const target=session
  while(saving)await saving
  if(turn!==fileTurn||session!==target||conflict||pending||aborted)throw Error('STALE')
  if(spacePaused())throw Error('STORAGE_PAUSED')
  let error
  saving=(async()=>{
    for(let at=0;at<row.data.length;at+=fileLimits.piece)
      apply(await call('attach',{session:target,id:row.id,version,name:row.name,type:row.type,size:row.data.length,
        offset:at,data:base64(row.data.subarray(at,at+fileLimits.piece))}),turn)
    if(row.thumb)fileThumbs.set(row.id,Promise.resolve(row.thumb))
    if(row.note)fileNotes.set(row.id,row.note)
    if(row.width>0&&row.height>0)fileFacts.set(row.id,{width:row.width,height:row.height})
  })().catch(e=>{
    if(e?.message==='STORAGE_PAUSED'){spaceRefused();error=e}
    else if(!draftConflict(e))error=e
  }).finally(()=>{saving=null})
  await saving
  if(dirty&&!conflict)queueSave()
  if(error)throw error
  if(conflict)throw Error('DRAFT_CHANGED')
}
function apply(data,turn){
  if(turn!==fileTurn||!data.attachments)return
  version=state.draftVersion=data.draftVersion
  state.attachments=data.attachments
  if(data.attachmentDimensions)state.attachmentDimensions=data.attachmentDimensions
  else delete state.attachmentDimensions
}
async function removeFile(file){
  if(!canAttach())return
  const turn=fileTurn
  do await flush();while(saving)
  if(turn!==fileTurn||conflict||pending||aborted||spacePaused())return
  const target=session
  let error
  saving=call('detach',{session:target,version,id:file.id}).then(data=>apply(data,turn))
    .catch(e=>{
      if(e?.message==='STORAGE_PAUSED'){spaceRefused()}
      else if(!draftConflict(e))error=e
    }).finally(()=>{saving=null})
  await saving
  actions()
  takeFocus()
  if(error)throw error
}
// The draft moves to another project. The content is stored there before it is removed here.
async function moveFiles(from){
  for(const file of from.files){
    const whole=await readFile(file,from.session),data=Uint8Array.from(atob(whole),c=>c.charCodeAt(0)),size=imageSize(file)
    await storeFile({...file,id:id(),data,width:size?.width,height:size?.height,thumb:await fileThumbs.get(file.id)?.catch(()=>null),note:fileNotes.get(file.id)})
  }
  let at=from.version
  for(const file of from.files)at=(await call('detach',{session:from.session,version:at,id:file.id})).draftVersion
  renderAttachments()
  return at
}
function resetFiles(){if(adding.length)toast('未添加完的附件没有保留');fileTurn++;adding=[];renderAttachments.stamp=null}
// A snapshot requested before the last change must not bring an older list back.
function keepFiles(next,prior){
  if(next.session===prior?.session&&next.draftVersion<prior.draftVersion){
    next.attachments=prior.attachments;next.draftVersion=prior.draftVersion
    next.attachmentDimensions=prior.attachmentDimensions
  }
  return next
}

// ---- Showing it
async function readFile(file,from=session){
  let text=''
  for(let offset=0;offset!=null;){
    const part=await call('attachment',{session:from,id:file.id,offset})
    text+=part.data
    offset=part.next
  }
  return text
}
function thumbnail(file,from=session){
  if(!fileThumbs.has(file.id)){
    const load=(async()=>{
      const picture=new Image()
      picture.src='data:'+file.type+';base64,'+await readFile(file,from)
      await picture.decode()
      return thumbOf(picture)
    })()
    load.catch(()=>fileThumbs.delete(file.id))
    fileThumbs.set(file.id,load)
  }
  return fileThumbs.get(file.id)
}
// Long conversations load a picture only when it comes near the window.
const nearby=new IntersectionObserver(rows=>{
  for(const row of rows)if(row.isIntersecting){nearby.unobserve(row.target);row.target.load()}
},{rootMargin:'300px'})
// D-39. What is left of an attachment after its content was deleted. Nothing to open.
function erasedCard(file){
  const card=node('div',null,'file erased'),face=node('span',null,'fileFace'),facts=node('span',null,'fileFacts')
  face.append(symbol(isImage(file)?'image':'file'))
  facts.append(node('b',file.name),node('small','内容已删除 · '+byteLabel(file.size)))
  facts.firstChild.title=file.name
  card.append(face,facts)
  return card
}
// The conversation is appended once, so cards already on the page are exchanged in place. The
// deletion may have happened in another window or in a branch that shares the content.
function renderErased(){
  for(const id of state?.erased||[]){
    fileThumbs.delete(id)
    for(const card of document.querySelectorAll('.file[data-file="'+CSS.escape(id)+'"]'))card.replaceWith(erasedCard(card.file))
  }
  const box=$('viewer')
  if(box.open)viewerActions()
}
function fileCard(file,{large=false,remove=false,oversize=null}={}){
  if(isErased(file))return erasedCard(file)
  const from=session,note=fileNotes.get(file.id),size=remove||oversize?imageSize(file):null
  const card=node('div',null,'file'+(large&&isImage(file)?' large':'')+(oversize?' oversize':''))
  card.dataset.file=file.id;card.file=file
  const open=button('',()=>openAttachment(file,from),'fileOpen')
  const face=node('span',null,'fileFace')
  const dimText=size?`${size.width}×${size.height} px`:''
  const overText=oversize?`超出当前模型单边上限 ${oversize.limit} px`:''
  open.title=[(isImage(file)?'查看原图 · ':'查看内容 · ')+file.name,dimText,overText,note].filter(Boolean).join(' · ')
  open.setAttribute('aria-label',[(isImage(file)?'查看原图 ':'查看内容 ')+file.name,byteLabel(file.size),dimText,overText].filter(Boolean).join('，'))
  const facts=node('span',null,'fileFacts')
  const sub=oversize
    ? `${size.width}×${size.height} · 超出上限 ${oversize.limit} px`
    : byteLabel(file.size)+(size?' · '+size.width+'×'+size.height:'')+(remove&&note?' · 已处理':'')
  facts.append(node('b',file.name),node('small',sub))
  open.append(face,facts)
  open.onclick=e=>{e.stopPropagation();guard(()=>openAttachment(file,from))()}
  card.append(open)
  if(isImage(file)){
    face.append(symbol('image'))
    card.load=()=>thumbnail(file,from).then(address=>{
      if(!card.isConnected||aborted)return
      const picture=node('img')
      picture.alt='';picture.src=address;picture.draggable=false
      face.replaceChildren(picture)
    }).catch(()=>{if(!aborted&&card.isConnected){card.classList.add('lost');facts.lastChild.textContent='附件无法读取 · '+byteLabel(file.size)}})
    nearby.observe(card)
  }else face.append(symbol('file'))
  if(remove)card.append(button('移除 '+file.name,()=>removeFile(file),'fileRemove','close'))
  return card
}
function fileList(files,large){
  const list=node('div',null,'files')
  list.setAttribute('role','group');list.setAttribute('aria-label','附件')
  list.append(...files.map(f=>fileCard(f,{large})))
  return list
}
function renderAttachments(){
  const rail=$('fileRail'),files=draftFiles(),warn=$('fileNote')
  const refused=imageRefused(),oversized=refused?[]:oversizeImages()
  const overMap=new Map(oversized.map(x=>[x.file.id,x]))
  const limit=state?.maxImageDimension||0
  if(refused){
    warn.textContent='当前模型不支持图片，请换用支持图片的模型或移除图片。'
    warn.hidden=false
  }else if(oversized.length){
    const items=oversized.map(x=>`「${x.file.name}」（${x.width}×${x.height} px）`).join('、')
    warn.textContent=`${items} 超出当前模型单边上限 ${limit} px，请裁剪或缩小后重新添加，或切换至支持更高分辨率上限的模型。`
    warn.hidden=false
  }else{
    warn.hidden=true
  }
  const stamp=[session,canAttach(),state?.model||'',state?.images?'1':'0',limit,
    ...files.map(f=>{const s=imageSize(f);return `${f.id}:${fileNotes.has(f.id)?1:0}:${s?s.width+'x'+s.height:''}:${overMap.has(f.id)?1:0}`}),
    '+',...adding.map(a=>a.id)].join('|')
  if(stamp===renderAttachments.stamp)return
  renderAttachments.stamp=stamp
  const grew=files.length+adding.length>rail.childElementCount,left=rail.scrollLeft
  rail.hidden=!files.length&&!adding.length
  rail.replaceChildren(...files.map(f=>fileCard(f,{remove:canAttach(),oversize:overMap.get(f.id)})),...adding.filter(a=>!files.some(f=>f.id===a.id)).map(a=>{
    const card=node('div',null,'file adding'),facts=node('span',null,'fileFacts'),face=node('span',null,'fileFace')
    face.append(symbol('clock'));facts.append(node('b',a.name),node('small','正在添加'))
    card.append(face,facts)
    return card
  }))
  rail.scrollLeft=grew?rail.scrollWidth:left
}
async function openAttachment(file,from=session){
  if(viewerPhase==='erasing')return
  const body=$('viewerBody'),box=$('viewer')
  const gen=++viewerGen
  viewerPhase='loading'
  $('viewerName').textContent=file.name
  $('viewerSize').textContent=byteLabel(file.size)
  body.replaceChildren(node('p','正在读取…'))
  body.classList.remove('actual')
  $('viewerScale').hidden=true
  viewed={file,from}
  askErase(false);viewerActions()
  box.dataset.file=file.id
  if(!box.open)box.showModal()
  let shown
  try{
    const text=await readFile(file,from)
    if(!box.open||gen!==viewerGen||aborted)return
    if(isImage(file)){
      shown=node('img')
      shown.alt=file.name
      shown.src='data:'+file.type+';base64,'+text
      await shown.decode()
    }else shown=node('pre',new TextDecoder().decode(Uint8Array.from(atob(text),c=>c.charCodeAt(0))))
  }catch(e){shown=node('p',e.message==='ERASED'?msg(e):'附件无法读取。名称和大小仍在记录里。')}
  if(!box.open||gen!==viewerGen||viewerPhase==='closed'||aborted)return
  if(viewerPhase==='loading')viewerPhase='ready'
  body.replaceChildren(shown)
  // Offer the real size only when the window has shrunk the picture.
  $('viewerScale').hidden=shown.tagName!=='IMG'||shown.naturalWidth<=shown.clientWidth&&shown.naturalHeight<=shown.clientHeight
  $('viewerScale').textContent='实际大小'
}

// ---- Deleting what was sent (D-39). The draft has its own remove button.
// Explicit viewer phase: 'closed' | 'loading' | 'ready' | 'erasing'
let viewed=null,viewerPhase='closed',viewerGen=0
function viewerActions(){
  const {file,from}=viewed||{},button=$('viewerErase')
  const busyErase=viewerPhase==='erasing'
  button.hidden=!file||from!==session||!!state?.readOnly||isErased(file)||draftFiles().some(f=>f.id===file.id)
  button.disabled=$('eraseYes').disabled=!!state?.busy||busyErase
  $('closeViewer').disabled=busyErase
  button.title=state?.busy?'任务结束后才能删除':''
  if(button.hidden)askErase(false)
}
function askErase(on){
  $('eraseAsk').hidden=!on
  $('viewerErase').setAttribute('aria-expanded',on)
  if(!on)return
  $('eraseText').textContent='从本机删除这个附件的内容，分支会话里的也会一并删除。删除后不能恢复，已发给模型的内容收不回。'
  $('eraseNo').focus()
}
async function eraseFile(){
  if(!viewed||viewerPhase==='erasing'||viewerPhase==='closed')return
  const {file,from}=viewed
  viewerPhase='erasing';viewerActions()
  try{
    const data=await call('erase',{session:from,id:file.id})
    if(session===from)state.erased=data.erased
  }catch(e){
    viewerPhase=$('viewer').open?'ready':'closed'
    // The page behind the dialog is covered, so the reason belongs here.
    if(!aborted)$('eraseText').textContent=e.message==='BUSY'?'有任务正在使用这个附件，结束后再删除。':msg(e)
    viewerActions()
    return
  }
  viewerPhase='ready'
  $('closeViewer').disabled=false
  $('viewer').close()
  renderErased()
  reading.focus({preventScroll:true})
  toast('已删除「'+file.name+'」的内容')
  await fresh()
}

// ---- Three ways in
function dropped(event){return event.dataTransfer?.types.includes('Files')}
function showDrop(on){
  const hint=$('dropHint'),can=canAttach()||canWait()
  hint.hidden=!on
  hint.classList.toggle('refused',!can)
  hint.firstElementChild.textContent=can?'松开即可添加':'现在不能添加附件'
  hint.lastElementChild.hidden=!can
}
function resetDragDrop(){
  dragDepth=0
  showDrop(false)
}
function initFiles(){
  click('closeViewer',()=>{if(viewerPhase!=='erasing')$('viewer').close()})
  $('viewer').oncancel=e=>{if(viewerPhase==='erasing')e.preventDefault()}
  $('viewer').onclose=()=>{viewerGen++;viewerPhase='closed';$('closeViewer').disabled=false;$('viewerBody').replaceChildren();viewed=null}
  click('viewerErase',()=>askErase($('eraseAsk').hidden))
  click('eraseNo',()=>{askErase(false);$('viewerErase').focus()})
  click('eraseYes',eraseFile)
  backdropClose($('viewer'),()=>{if(viewerPhase!=='erasing')$('viewer').close()})
  click('viewerScale',()=>{$('viewerScale').textContent=$('viewerBody').classList.toggle('actual')?'适合窗口':'实际大小'})
  $('pickFiles').onchange=e=>{
    const files=[...e.target.files]
    e.target.value=''
    guard(attachFiles)(files)
  }
  document.addEventListener('paste',e=>{
    const files=[...e.clipboardData?.files||[]]
    if(!files.length||document.querySelector('dialog[open]')||e.target!==input&&e.target.closest?.('input,textarea'))return
    // A document program offers a picture beside the words. The words win, unless they only name the file.
    const text=e.clipboardData.getData('text/plain').trim()
    if(text&&!files.some(f=>text.split(/[\r\n]+/).some(line=>line.endsWith(f.name))))return
    e.preventDefault()
    guard(attachFiles)(files)
  })
  window.addEventListener('blur',resetDragDrop)
  document.addEventListener('dragenter',e=>{if(dropped(e)){e.preventDefault();dragDepth++;showDrop(true)}})
  document.addEventListener('dragover',e=>{if(dropped(e)){e.preventDefault();e.dataTransfer.dropEffect=canAttach()||canWait()?'copy':'none'}})
  document.addEventListener('dragleave',e=>{if(dropped(e)&&--dragDepth<=0)resetDragDrop()})
  document.addEventListener('drop',e=>{
    if(!dropped(e))return
    e.preventDefault();resetDragDrop()
    if(document.querySelector('dialog[open]'))return
    const files=[...e.dataTransfer.files],folders=new Set(),items=[...e.dataTransfer.items].filter(i=>i.kind==='file')
    items.forEach((item,i)=>{if(item.webkitGetAsEntry?.()?.isDirectory&&files[i])folders.add(files[i])})
    guard(attachFiles)(files,folders)
  })
}
