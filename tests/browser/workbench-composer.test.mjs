// Composer, paste, todos/ask, attachments, project files & rail concurrency (split from workbench.test.mjs for #146).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, statSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { root } from '../../tools/lg/client.mjs'
import { meetingSeed } from '../../tools/lg/meeting.mjs'
import { liupeiAgentSeed, liupeiSeed } from '../../tools/lg/liupei.mjs'
import {
  output, appName, chrome, app, row, dialog, models, access, centre, sheet,
  clickBackdrop, openHostView, pick, choose, button, fullTexts, shot, hash,
  managed, reinstall, openEmbeddedLesson, startPracticeFromSettings, setTheme,
  openRightTab, openApp, practice, loopbackModel, hold, expectSoon, say,
  management, checkGeometry, select, propose, entry, addFolder
} from './workbench-harness.mjs'

// R-12. The stop button works as soon as the message is accepted, and Escape has to work with it.
// The page is then still finishing the send, so hold its next read of the list to stay in that moment.
test('S-36 / two presses of Escape stop a task from the moment the stop button can be used',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  const input=desk.locator('#input'),stop=desk.locator('#stop:enabled'),phase=desk.locator('#phase')
  const hint=desk.locator('#toast').filter({hasText:'再按一次 Esc'})
  const stops=[]
  await page.route('**/api/service',route=>{
    const sent=route.request().postDataJSON()
    if(sent.operation==='stop')stops.push(sent.input.task)
    return route.fallback()
  })
  const sending=async text=>{
    let submitted=false
    const read=await hold(page,'service',sent=>{
      if(sent.operation==='submit')submitted=true
      return submitted&&sent.operation==='list'
    })
    await say(page,text,false)
    await read.held
    await stop.waitFor()
    // Settings stay locked until the send has finished, so this is the moment under test.
    assert.equal(await desk.locator('#permissions').isDisabled(),true)
    return read
  }
  await say(page,'先记一件事')
  await stop.waitFor({state:'hidden'})
  // Both presses arrive before the send has finished.
  let read=await sending('慢慢写第一份')
  await input.press('Shift+Escape')
  assert.equal(await hint.isVisible(),false)
  await input.press('Escape')
  await hint.waitFor()
  assert.ok(await stop.isVisible())
  assert.deepEqual(stops,[])
  await input.press('Escape')
  await expectSoon(()=>stops.length===1)
  read.release()
  await phase.filter({hasText:'已终止'}).waitFor()
  await stop.waitFor({state:'hidden'})
  // The first press arrives before the send has finished and the second one after it.
  read=await sending('慢慢写第二份')
  await input.press('Escape')
  await hint.waitFor()
  read.release()
  await desk.locator('#permissions:enabled').waitFor()
  assert.ok(await stop.isVisible())
  assert.equal(stops.length,1)
  await input.press('Escape')
  await phase.filter({hasText:'已终止'}).waitFor()
  assert.equal(new Set(stops).size,2)
  // A question waits for an answer. Escape neither answers it nor stops the task.
  read=await sending('分步写一份通知')
  read.release()
  await desk.locator('#ask').getByText('这份通知发给谁？').waitFor()
  await input.press('Escape')
  await input.press('Escape')
  assert.equal(await hint.isVisible(),false)
  assert.ok(await stop.isVisible())
  assert.equal(stops.length,2)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-25. The page refuses nothing it can take a moment later. Each case holds one read, so the paste
// always lands while the page is still settling.
test('S-54 / files pasted while the page is settling wait for it and stay with that conversation',
  {timeout:90000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  const rail=page.locator('#projects'),start=page.locator('#newSession'),input=desk.locator('#input')
  const files=desk.locator('#fileRail .file:not(.adding)'),adding=desk.locator('#fileRail .adding')
  const ready=desk.locator('#add:enabled'),current=()=>desk.locator('body').evaluate(()=>session)
  const stored=[]
  await page.route('**/api/service',route=>{
    const sent=route.request().postDataJSON()
    if(sent.operation==='attach')stored.push([sent.input.session,sent.input.name])
    return route.fallback()
  })
  const paste=name=>input.evaluate((el,name)=>{
    const data=new DataTransfer()
    data.items.add(new File(['周五前交齐'],name,{type:'text/plain'}))
    el.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  },name)
  await input.fill('先放在这里的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  const chat=await current(),folder=join(temp,'周报')
  mkdirSync(folder)
  await button(rail,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await rail.locator('.projectHead.currentProject').waitFor()
  await ready.waitFor()
  const project=await current()
  assert.notEqual(project,chat)
  // The old conversation is still on screen. Its file must not turn up in the one that opens next.
  let read=await hold(page,'service',sent=>sent.operation==='list')
  await start.click()
  await read.held
  await paste('留在原处.txt')
  await adding.filter({hasText:'留在原处.txt'}).waitFor()
  read.release()
  await ready.waitFor()
  await desk.locator('#toast').filter({hasText:'未添加完的附件没有保留'}).waitFor()
  assert.equal(await current(),chat)
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.deepEqual([await files.count(),await adding.count(),stored],[0,0,[]])
  // The new conversation is on screen, and the page is still reading the list behind it.
  await rail.locator('.projectAdd').press('Enter')
  await rail.locator('.projectHead.currentProject').waitFor()
  await ready.waitFor()
  assert.equal(await current(),project)
  let opened=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='snapshot'&&sent.input.session===chat)opened=true
    return opened&&sent.operation==='list'
  })
  await start.click()
  await read.held
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.equal(await desk.locator('#add').isDisabled(),true)
  await paste('提醒.txt')
  await adding.filter({hasText:'提醒.txt'}).waitFor()
  assert.deepEqual(stored,[])
  read.release()
  await files.filter({hasText:'提醒.txt'}).waitFor()
  assert.equal(await input.inputValue(),'先放在这里的草稿')
  assert.deepEqual(stored,[[chat,'提醒.txt']])
  // A file pasted during a send belongs to the next message, not to the one on its way.
  let submitted=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='submit')submitted=true
    return submitted&&sent.operation==='list'
  })
  await say(page,'慢慢整理一下',false)
  await read.held
  await paste('下一条.txt')
  await adding.filter({hasText:'下一条.txt'}).waitFor()
  read.release()
  await files.filter({hasText:'下一条.txt'}).waitFor()
  assert.equal(await files.count(),1)
  assert.deepEqual(stored[1],[chat,'下一条.txt'])
  const sent=desk.locator('#record [data-kind=accepted]')
  assert.deepEqual([await sent.getByText('提醒.txt').count(),await sent.getByText('下一条.txt').count()],[1,0])
  await expectSoon(()=>model.waiting()===1)
  model.release()
  await desk.locator('#record [data-kind=answer]').waitFor()
  // Two rapid pastes while settling must keep FIFO order and share the real room budget
  // (waiting entries from the second paste must not eat the first batch's room).
  let batchSubmitted=false
  read=await hold(page,'service',sent=>{
    if(sent.operation==='submit')batchSubmitted=true
    return batchSubmitted&&sent.operation==='list'
  })
  const pasteMany=names=>input.evaluate((el,names)=>{
    const data=new DataTransfer()
    for(const name of names)data.items.add(new File(['周五前交齐'],name,{type:'text/plain'}))
    el.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
  },names)
  await say(page,'慢慢再整理一轮',false)
  await read.held
  await pasteMany(['批1-1.txt','批1-2.txt','批1-3.txt','批1-4.txt','批1-5.txt','批1-6.txt'])
  await pasteMany(['批2-1.txt','批2-2.txt','批2-3.txt','批2-4.txt','批2-5.txt','批2-6.txt'])
  await adding.filter({hasText:'批2-6.txt'}).waitFor()
  read.release()
  await desk.locator('#banner').filter({hasText:'批2-5.txt'}).waitFor()
  await desk.locator('#banner').filter({hasText:'批2-6.txt'}).waitFor()
  await files.nth(9).waitFor()
  await adding.first().waitFor({state:'detached'})
  assert.equal(await files.count(),10)
  const kept=(await files.locator('.fileFacts b').allTextContents()).sort()
  assert.deepEqual(kept,['批1-1.txt','批1-2.txt','批1-3.txt','批1-4.txt','批1-5.txt','批1-6.txt',
    '批2-1.txt','批2-2.txt','批2-3.txt','批2-4.txt'])
  await expectSoon(()=>model.waiting()===1)
  model.release()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

test('S-44 S-38 / a running task shows its to-do list, asks and continues with the answer',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await say(page,'分步写一份通知',false)
  const ask=desk.locator('#ask'),send=button(ask,'回答并继续')
  await ask.getByText('这份通知发给谁？').waitFor()
  await ask.locator('.askCounter').filter({hasText:'反例'}).first().waitFor()
  await desk.locator('#todoCount').filter({hasText:'待办 0/2'}).waitFor()
  await desk.locator('#todoNow').filter({hasText:'核对收件人'}).waitFor()
  await page.locator('#projects .sessionRow').getByText('等你回答').waitFor()
  // No approval is offered for a question, and an incomplete answer cannot be sent.
  assert.equal(await desk.locator('#confirm').isVisible(),false)
  assert.equal(await send.isDisabled(),true)
  // D-87. Single-select in stepper mode picks option 2 and auto-advances to question 2.
  await ask.getByText('各组负责人').click()
  assert.equal(await send.isDisabled(),true)
  await ask.getByText('还有什么必须写上？').waitFor()
  await ask.locator('textarea:visible').fill('写上集合时间')
  assert.equal(await send.isDisabled(),false)
  await button(ask,'全部展开').click()
  await ask.getByText('这份通知发给谁？').waitFor()
  await desk.locator('#todos summary').click()
  await shot(page,'question')
  await button(ask,'分步查看').click()
  await ask.locator('.askStep').first().click()
  await ask.getByText('这份通知发给谁？').waitFor()
  await checkGeometry(page,702,587)
  assert.equal(await send.isVisible(),true)
  // The way to stop the task stays inside the window beside an open question.
  assert.equal(await desk.locator('#stop').evaluate(b=>b.getBoundingClientRect().bottom<=innerHeight),true)
  await shot(page,'question-702')
  // With the list folded, the question takes the room back and the stop button still stays inside.
  await desk.locator('#todos summary').click()
  assert.equal(await desk.locator('#stop').evaluate(b=>b.getBoundingClientRect().bottom<=innerHeight),true)
  assert.equal(await ask.evaluate(el=>el.querySelector('.askRow').getBoundingClientRect().bottom<=
    el.querySelector('.askBody').getBoundingClientRect().bottom+1),true)
  await shot(page,'question-702-folded')
  await desk.locator('#todos summary').click()
  await checkGeometry(page,390,844)
  assert.equal(await desk.locator('body').evaluate(b=>b.scrollWidth<=b.clientWidth),true)
  await shot(page,'question-390')
  await checkGeometry(page,1360,820)
  await send.click()
  await desk.locator('[data-kind=answered].interviewReceipt').filter({hasText:'各组负责人'}).waitFor()
  await desk.locator('#stop').waitFor({state:'hidden'})
  assert.equal(await ask.isVisible(),false)
  assert.equal(await desk.locator('[data-kind=answer]').count(),1)
  // The unfinished list says so instead of pretending the work is complete.
  await desk.locator('#todoNow').filter({hasText:'仍有未完成的项'}).waitFor()
  await shot(page,'question-answered')
  assert.deepEqual([errors,outside],[[],[]])
})

// After a resize, headless Chrome on macOS keeps a window lower than the page. Clicks below it miss the frame.
async function fitWindow(page){
  if(process.platform!=='darwin')return
  const session=await page.context().newCDPSession(page)
  const {windowId}=await session.send('Browser.getWindowForTarget'),{width,height}=page.viewportSize()
  // The outer height includes about 88 pixels that the page does not get.
  await session.send('Browser.setWindowBounds',{windowId,bounds:{width,height:height+120}})
  await session.detach()
}

// S-54 to S-57, R-25. Real pictures through paste, drop and the file chooser, in the sandboxed page.
test('S-54 S-55 S-56 S-57 / pictures and text files stay with the draft, reach a model that can see, and stay readable',
  {timeout:240000},async t=>{
  const app1=(jpeg,text)=>Buffer.concat([jpeg.subarray(0,2),Buffer.from([0xff,0xe1,0,text.length+2]),Buffer.from(text),jpeg.subarray(2)])
  const {launch,down,errors,outside,temp}=await entry(t)
  const page=await launch(),model=await loopbackModel(t)
  await openApp(page)
  await model.connect(page,[{id:'eyes',name:'看图模型',contextWindow:131072,maxTokens:8192,input:['text','image'],maxImageDimension:4096}])
  const desk=app(page)
  const rail=desk.locator('#fileRail'),cards=rail.locator('.file:not(.adding)'),notice=desk.locator('#message')
  const draw=(width,height,type)=>page.evaluate(([width,height,type])=>{
    const canvas=document.createElement('canvas'),c=canvas.getContext('2d')
    canvas.width=width;canvas.height=height
    c.fillStyle='#f4efe6';c.fillRect(0,0,width,height)
    c.fillStyle='#b5281c';c.fillRect(width*.1,height*.15,width*.35,height*.3)
    c.fillStyle='#286247';c.fillRect(width*.5,height*.55,width*.4,height*.25)
    return canvas.toDataURL(type).split(',')[1]
  },[width,height,type]).then(text=>Buffer.from(text,'base64'))
  const hand=(kind,files,text)=>desk.locator('#input').evaluate((input,[kind,files,text])=>{
    const data=new DataTransfer()
    for(const [name,type,body] of files)data.items.add(new File([Uint8Array.from(atob(body),c=>c.charCodeAt(0))],name,{type}))
    if(text)data.setData('text/plain',text)
    if(kind==='paste')input.dispatchEvent(new ClipboardEvent('paste',{clipboardData:data,bubbles:true,cancelable:true}))
    else for(const name of kind)input.dispatchEvent(new DragEvent(name,{dataTransfer:data,bubbles:true,cancelable:true}))
  },[kind,files.map(([name,type,body])=>[name,type,Buffer.from(body).toString('base64')]),text])
  const route=async(name)=>{
    await desk.locator('#model').click()
    await choose(page,name)
    await models(page).waitFor({state:'hidden'})
  }
  const settled=async count=>{
    await cards.nth(count-1).waitFor()
    await cards.nth(count).waitFor({state:'detached'})
    await desk.locator('#fileRail:not(:has(.adding))').waitFor()
    assert.equal(await cards.count(),count)
  }
  // S-54. Paste a screenshot, choose a log, then drop a photo that still carries its origin.
  const shotFile=await draw(900,600,'image/png')
  await desk.locator('#input').fill('对照截图和日志，哪里不一致？')
  await hand('paste',[['截图.png','image/png',shotFile]])
  await settled(1)
  await rail.locator('img').waitFor()
  const chooser=page.waitForEvent('filechooser')
  await desk.locator('#add').click()
  await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
  writeFileSync(join(temp,'run.log'),'09:59 等待\n10:10 开始\n')
  await (await chooser).setFiles(join(temp,'run.log'))
  await settled(2)
  await hand(['dragenter'],[['x.png','image/png',shotFile]])
  await desk.getByText('松开即可添加').waitFor()
  await shot(page,'attachments-drop')
  const photo=app1(await draw(2600,1900,'image/jpeg'),'Exif\0\0SECRET_PLACE')
  await hand(['drop'],[['照片.jpg','image/jpeg',photo]])
  await settled(3)
  assert.equal(await desk.locator('#dropHint').isVisible(),false)
  assert.match(await cards.nth(2).innerText(),/照片\.jpg[\s\S]*已处理/)
  assert.match(await cards.nth(2).locator('.fileOpen').getAttribute('title'),/已缩小，并去除附加信息/)
  assert.equal(await desk.locator('#input').inputValue(),'对照截图和日志，哪里不一致？')

  // S-57. Each refusal names its reason. Words and earlier attachments stay.
  await hand(['drop'],[['压缩包.png','image/png','PK\u0003\u0004\u0000zip'],['坏图.png','image/png',shotFile.subarray(0,400)],
    ['空.txt','text/plain',''],['长.log','text/plain','x'.repeat(300*1024)]])
  await notice.filter({hasText:'长.log'}).waitFor()
  const reasons=await notice.innerText()
  assert.match(reasons,/「压缩包\.png」只支持/)
  assert.match(reasons,/「坏图\.png」内容为空或不完整/)
  assert.match(reasons,/「空\.txt」内容为空/)
  assert.match(reasons,/「长\.log」超出上限/)
  await settled(3)
  await button(desk,'关闭').first().click()
  // A document program offers words and a picture. The words are what was copied.
  await hand('paste',[['image.png','image/png',shotFile]],'表格里的文字')
  await settled(3)

  // The original opens from the keyboard and Escape returns to it.
  const viewer=desk.locator('#viewer')
  await cards.first().locator('.fileOpen').press('Enter')
  await viewer.locator('img').waitFor()
  assert.deepEqual(await viewer.locator('img').evaluate(i=>[i.naturalWidth,i.naturalHeight]),[900,600])
  await shot(page,'attachments-viewer')
  await page.keyboard.press('Escape')
  await viewer.waitFor({state:'hidden'})
  assert.equal(await cards.first().locator('.fileOpen').evaluate(b=>b===document.activeElement),true)
  await cards.nth(1).locator('.fileOpen').click()
  await viewer.getByText('10:10 开始').waitFor()
  await button(viewer,'关闭预览').click()

  // S-55. A model that cannot see is explained before sending. Nothing is dropped silently.
  await route('回环模型')
  await desk.getByText('当前模型不支持图片，请换用支持图片的模型或移除图片。').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  for(const [width,height] of [[1440,900],[702,587],[390,844]]){
    await checkGeometry(page,width,height)
    const box=await desk.locator('#composer').evaluate(c=>{
      const all=['#fileRail','#fileNote','#input','#buttons'].map(q=>c.querySelector(q).getBoundingClientRect())
      return {order:all.every((b,i)=>!i||b.top>=all[i-1].bottom-1),inside:all.every(b=>b.left>=c.getBoundingClientRect().left-1&&b.right<=c.getBoundingClientRect().right+1),
        visible:c.getBoundingClientRect().bottom<=innerHeight+1}
    })
    assert.deepEqual(box,{order:true,inside:true,visible:true})
    assert.equal(await rail.getByRole('button',{name:/^移除 /}).count(),3)
    await shot(page,'attachments-draft-'+width)
  }
  await page.setViewportSize({width:1024,height:768})
  // S-54. A restart keeps the draft and its attachments, not only the words.
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await page.reload()
  await page.locator('#layout').waitFor()
  await openApp(page)
  await settled(3)
  assert.equal(await desk.locator('#input').inputValue(),'对照截图和日志，哪里不一致？')
  await cards.nth(2).locator('img').waitFor()
  await route('看图模型')
  await desk.locator('#fileNote').waitFor({state:'hidden'})
  assert.equal(model.bodies.length,0)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').waitFor()
  assert.equal(await rail.isVisible(),false)
  const content=model.bodies[0].messages.findLast(m=>m.role==='user').content
  assert.match(content[0].text,/哪里不一致？\n\n附件「run\.log」\n```\n09:59 等待\n10:10 开始\n```$/)
  const pictures=content.filter(p=>p.type==='image_url').map(p=>p.image_url.url.split(',').map((x,i)=>i?Buffer.from(x,'base64'):x))
  assert.deepEqual(pictures.map(p=>p[0]),['data:image/png;base64','data:image/jpeg;base64'])
  assert.deepEqual(pictures[0][1],shotFile)
  assert.equal(pictures[1][1].includes('SECRET_PLACE'),false)
  assert.ok(pictures[1][1].length<3584*1024)

  // S-56. The conversation and the trajectory show the same three attachments.
  const mine=desk.locator('#record [data-kind=accepted] .file')
  assert.equal(await mine.count(),3)
  assert.match(await mine.first().innerText(),/截图\.png\s+\d+ (B|KB)/)
  await mine.first().locator('img').waitFor()
  for(const [width,height] of [[1440,900],[702,587]]){
    await checkGeometry(page,width,height)
    await desk.locator('#record [data-kind=accepted]').evaluate(e=>e.scrollIntoView({block:'start'}))
    await mine.nth(2).locator('img').waitFor()
    assert.equal(await mine.first().locator('.fileFace').evaluate(f=>f.firstElementChild.clientHeight<=f.clientHeight),true)
    await shot(page,'attachments-chat-'+width)
  }
  await openRightTab(page,'trace')
  const trace=page.locator('#tracePane')
  const line=trace.locator('#evidence tr').filter({hasText:'哪里不一致'}).first()
  assert.equal(await line.locator('.file').count(),3)
  await line.locator('img').first().waitFor()
  await shot(page,'attachments-trace-702')
  await line.locator('.fileOpen').first().click()
  await viewer.locator('img').waitFor()
  await button(viewer,'关闭预览').click()
  await page.setViewportSize({width:1440,height:900})
  await line.locator('.tag').click()
  await trace.locator('#detailBody').getByText(/image\/png · /).waitFor()
  await shot(page,'attachments-trace-1440')
  await page.locator('#collapseProjectPanel').click()
  await page.setViewportSize({width:1024,height:768})
  await fitWindow(page)

  // A picture alone is a message too. Removing one deletes only that one.
  await hand('paste',[['一.png','image/png',shotFile],['二.gif','image/gif',Buffer.from('R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7','base64')]])
  await settled(2)
  assert.match(await cards.nth(1).locator('.fileOpen').getAttribute('title'),/动图只取第一帧/)
  await button(cards.first(),'移除 一.png').click()
  await settled(1)
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(JSON.stringify(model.bodies[1].messages).split('"image_url":{').length-1,3)

  // R-10, R-25. Another model gets the words and the names, never the pictures.
  await route('回环模型',true)
  await desk.locator('#input').fill('换个模型总结')
  await desk.locator('#send:enabled').click()
  await desk.locator('#record [data-kind=answer]').nth(2).waitFor()
  const last=JSON.stringify(model.bodies[2].messages)
  assert.equal(last.includes('base64'),false)
  assert.match(last,/附件未转交：截图\.png、run\.log、照片\.jpg/)
  // S-56, D-39. Delete one sent picture from a branch. The original conversation shows it too.
  const sentCard=name=>desk.locator('#record [data-kind=accepted] .file').filter({hasText:name})
  await sentCard('截图.png').locator('.fileOpen').click()
  await viewer.locator('img').waitFor()
  await button(viewer,'删除内容').click()
  assert.equal(await button(viewer,'取消').evaluate(b=>b===document.activeElement),true)
  for(const [width,height] of [[1440,900],[702,587],[390,844]]){
    await checkGeometry(page,width,height)
    assert.equal(await viewer.evaluate(v=>{
      const box=v.getBoundingClientRect(),rows=['.row','#eraseAsk','#viewerBody'].map(q=>v.querySelector(q).getBoundingClientRect())
      return rows.every((r,i)=>r.height>0&&r.left>=box.left&&r.right<=box.right+1&&(!i||r.top>=rows[i-1].bottom-1))&&
        box.top>=0&&box.bottom<=innerHeight&&v.querySelector('#eraseYes').getBoundingClientRect().right<=box.right
    }),true)
    await shot(page,'attachments-erase-'+width)
  }
  await page.setViewportSize({width:1024,height:768})
  await button(viewer,'取消').click()
  assert.equal(await desk.locator('#eraseAsk').isVisible(),false)
  await page.keyboard.press('Escape')
  await viewer.waitFor({state:'hidden'})
  await sentCard('截图.png').locator('.fileOpen').waitFor()
  const origin=await desk.locator('#title').innerText()
  await button(desk.locator('#record'),'在新对话中分支').last().click()
  await desk.locator('#title').filter({hasText:'分支'}).waitFor()
  await sentCard('截图.png').locator('.fileOpen').click()
  await button(viewer,'删除内容').click()
  await button(viewer,'删除').click()
  await viewer.waitFor({state:'hidden'})
  await sentCard('截图.png').getByText('内容已删除').waitFor()
  assert.equal(await sentCard('截图.png').locator('button').count(),0)
  assert.equal(await sentCard('run.log').locator('.fileOpen').count(),1)
  await page.locator('#projects').getByText(origin,{exact:true}).first().click()
  await desk.locator('#title').filter({hasText:/^(?!.*分支)/}).waitFor()
  await sentCard('截图.png').getByText('内容已删除').waitFor()
  await sentCard('照片.jpg').scrollIntoViewIfNeeded()
  await sentCard('照片.jpg').locator('img').waitFor()
  for(const [width,height] of [[1440,900],[702,587]]){
    await checkGeometry(page,width,height)
    await desk.locator('#record [data-kind=accepted]').first().evaluate(e=>e.scrollIntoView({block:'start'}))
    await shot(page,'attachments-erased-'+width)
  }
  await openRightTab(page,'trace')
  await page.locator('#tracePane #evidence tr').filter({hasText:'哪里不一致'}).first().getByText('内容已删除').waitFor()
  await shot(page,'attachments-erased-trace-702')
  await page.locator('#collapseProjectPanel').click()
  await page.setViewportSize({width:1024,height:768})
  // The journal on disk holds references only, and the content is private to the owner.
  const files=readdirSync(join(temp,'home'),{recursive:true}).map(f=>join(temp,'home',f)).filter(f=>statSync(f).isFile())
  const stored=files.filter(f=>f.includes('/attachments/')),journals=files.filter(f=>f.endsWith('.events'))
  assert.equal(stored.length,4)
  assert.equal(stored.filter(f=>statSync(f).size===0).length,1)
  for(const f of stored)assert.equal(statSync(f).mode&0o777,0o600)
  for(const f of journals)assert.ok(statSync(f).size<96*1024)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  down()
})

// D-33, R-24. A project with folded content, links, a large folder and awkward files.
function fileProject(temp){
  const folder=join(temp,'样例项目'),outside=join(temp,'outside')
  const put=(name,body)=>{mkdirSync(join(folder,name,'..'),{recursive:true});writeFileSync(join(folder,name),body)}
  mkdirSync(outside,{recursive:true})
  writeFileSync(join(outside,'outside-secret.md'),'OUTSIDE_TEXT')
  put('src/app/main.ts','// 入口\nexport const limit = 42\nconst name = "会议室"\n')
  put('src/app/page 2.ts','export {}\n')
  put('src/app/page 10.ts','export {}\n')
  put('docs/会议室 说明.md','# 会议室说明\n\n先看 **规则** 和 [链接](https://example.com/away)。\n\n![远程图](https://example.com/pixel.png)\n\n'+
    '<script>window.hacked=1</script>\n\n- 第一项\n  - 内层\n- [x] 完成\n\n| 时间 | 可否 |\n| --- | --- |\n| 10:00 | 否 |\n\n```js\nconst a = 1\n```\n')
  put('docs/pixel.png',Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==','base64'))
  put('docs/archive.zip',Buffer.from([80,75,3,4,0,0,0,0]))
  put('docs/long.log','a'.repeat(2*1024*1024+1))
  put('node_modules/lib/main.ts','x')
  put('.gitignore','*.tmp\n')
  put('scratch.tmp','x')
  for(let i=0;i<420;i++)put('many/file-'+i+'.txt','')
  symlinkSync(outside,join(folder,'away'))
  return {folder,put}
}

test('S-50 S-51 / the file list opens one level at a time, refreshes, searches and previews without running anything',
  {timeout:110000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const {folder,put}=fileProject(temp)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1360,820)
  const panel=await openRightTab(page,'files')
  const filesPane=panel.locator('#filesPane')
  await filesPane.getByText('还没有关联项目').waitFor()
  await button(filesPane,'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  const inTree=name=>filesPane.locator('.rpFileTree [role=treeitem]').filter({hasText:name})
  const names=()=>filesPane.locator('.rpFileTree .rpFileName').allTextContents()
  await inTree('docs').waitFor()
  assert.deepEqual(await names(),['docs','many','src','.gitignore','away'])
  await inTree('src').click()
  await inTree('app').waitFor()
  await inTree('app').click()
  await inTree('main.ts').waitFor()
  assert.deepEqual(await names(),['docs','many','src','app','main.ts','page 2.ts','page 10.ts','.gitignore','away'])
  await shot(page,'files-tree')

  // A refresh keeps what is open and shows what is new.
  put('src/app/new.ts','x')
  await button(filesPane,'重新读取').click()
  await inTree('new.ts').waitFor()
  assert.equal(await inTree('app').first().getAttribute('aria-expanded'),'true')
  await filesPane.getByRole('button',{name:/^显示忽略的内容/}).click()
  await inTree('node_modules').waitFor()
  await inTree('scratch.tmp').waitFor()
  assert.equal(await inTree('.git').filter({hasNotText:'.gitignore'}).count(),0)
  await button(filesPane,'收起忽略的内容').click()
  await inTree('node_modules').waitFor({state:'detached'})

  // Links are named, never opened. The keyboard walks the same rows.
  assert.equal(await inTree('away').getAttribute('aria-disabled'),'true')
  await inTree('away').click({force:true})
  assert.equal(await owner.count(),0)
  assert.ok(!(await filesPane.innerText()).includes('outside-secret'))
  await inTree('src').focus()
  await page.keyboard.press('ArrowLeft')
  await inTree('main.ts').waitFor({state:'detached'})
  await page.keyboard.press('ArrowUp')
  await page.keyboard.press('ArrowRight')
  await inTree('file-0.txt').waitFor()
  assert.equal(await inTree('file-').count(),300)
  await filesPane.getByRole('button',{name:/^再显示 120 项/}).click()
  await inTree('file-419.txt').waitFor()
  assert.equal(await inTree('file-').count(),420)
  await inTree('many').click()
  await inTree('file-0.txt').waitFor({state:'detached'})

  const search=filesPane.locator('#rpFileSearch'),found=filesPane.locator('.rpFileFound')
  await search.fill('main')
  await found.first().waitFor()
  assert.deepEqual(await found.locator('.rpFileName>span').allInnerTexts(),['main.ts'])
  await shot(page,'files-search')
  await search.press('Enter')
  await owner.getByRole('heading',{name:'main.ts'}).waitFor()
  assert.equal(await owner.locator('.fileCode pre').last().textContent(),'// 入口\nexport const limit = 42\nconst name = "会议室"\n')
  assert.equal(await owner.locator('.code-comment').innerText(),'// 入口')
  assert.deepEqual(await owner.locator('.code-word').allInnerTexts(),['export','const','const'])
  await shot(page,'files-code')
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await search.fill('app')
  await found.filter({hasText:/^app/}).click()
  await inTree('main.ts').waitFor()
  assert.equal(await search.inputValue(),'')
  await search.fill('没有这个')
  await filesPane.getByText(/^没有匹配的文件/).waitFor()
  await search.press('Escape')
  await inTree('docs').waitFor()
  assert.equal(await panel.isVisible(),true)

  await inTree('docs').click()
  await inTree('说明.md').click()
  await owner.locator('.fileProse h3').filter({hasText:'会议室说明'}).waitFor()
  const prose=owner.locator('.fileProse')
  assert.match(await prose.innerText(),/<script>window\.hacked=1<\/script>/)
  assert.equal(await prose.locator('a,script,img,iframe').count(),0)
  assert.equal(await prose.locator('td').first().innerText(),'10:00')
  assert.equal(await prose.locator('li li').innerText(),'内层')
  assert.equal(await page.evaluate(()=>window.hacked),undefined)
  await shot(page,'files-markdown')
  await button(owner,'查看原文').click()
  assert.match(await owner.locator('.fileCode').innerText(),/!\[远程图\]/)
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await inTree('pixel.png').click()
  const picture=owner.locator('.fileImage img')
  await picture.waitFor()
  assert.equal(await picture.evaluate(async img=>{await img.decode();return img.naturalWidth}),1)
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  for(const [name,why] of [['archive.zip',/二进制文件/],['long.log',/文件过大.*2\.0 MB/]]){
    await inTree(name).click()
    await owner.getByText(why).waitFor()
    assert.equal(await owner.locator('.fileCode').count(),0)
    await page.keyboard.press('Escape')
    await owner.waitFor({state:'hidden'})
  }

  // The owner's usual small pane.
  await checkGeometry(page,702,587)
  await shot(page,'files-tree-702')
  await inTree('说明.md').click()
  await prose.waitFor()
  await checkGeometry(page,702,587,true)
  await shot(page,'files-markdown-702')
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-51 S-52 S-53 / a mention carries only a place, and a missing folder explains itself',
  {timeout:110000},async t=>{
  const {launch,down,errors,outside,temp}=await entry(t)
  const {folder}=fileProject(temp)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await addFolder(page,folder)
  await model.connect(page)
  await say(page,'先记下交接安排')
  await button(page.locator('#projects'),'在「样例项目」新建会话').press('Enter')
  await desk.locator('#intro').waitFor()
  await desk.locator('#projectLabel').filter({hasText:'样例项目'}).waitFor()
  const input=desk.locator('#input'),option=desk.locator('#suggestions [role=option]')
  await input.fill('看看 @mai')
  await option.filter({hasText:'main.ts'}).waitFor()
  await shot(page,'files-mention')
  await input.press('Enter')
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts ')
  // Tab walks into folders, Enter takes the place. A name with a space is quoted.
  await input.pressSequentially('@doc')
  await option.filter({hasText:'docs/'}).first().waitFor()
  await input.press('Tab')
  await option.filter({hasText:'会议室 说明.md'}).waitFor()
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts @docs/')
  await input.pressSequentially('会议')
  await desk.locator('#suggestions [aria-selected=true]').filter({hasText:'会议室 说明.md'}).waitFor()
  await input.press('Enter')
  assert.equal(await input.inputValue(),'看看 @src/app/main.ts @"docs/会议室 说明.md" ')
  // The same menu still quotes another conversation.
  await input.pressSequentially('@')
  await option.filter({hasText:'src/'}).first().waitFor()
  await option.filter({hasText:'对话摘录'}).first().waitFor()
  assert.equal(await option.filter({hasText:'选择材料'}).count(),0)
  await input.press('Escape')
  await input.press('Backspace')
  const rpanel=await openRightTab(page,'files')
  const tree=rpanel.locator('#filesPane .rpFileTree [role=treeitem]')
  await tree.filter({hasText:'src'}).hover()
  await rpanel.getByRole('button',{name:'引用 src',exact:true}).click()
  const text='看看 @src/app/main.ts @"docs/会议室 说明.md" @src/ '
  await page.waitForFunction(()=>true)
  assert.equal(await input.inputValue(),text)
  await page.locator('#collapseProjectPanel').click()
  await say(page,text)
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'下载会话日志'}).click()
  const download=page.waitForEvent('download')
  await button(owner,'下载 JSON').click()
  const log=readFileSync(await (await download).path(),'utf8')
  assert.ok(log.includes('@src/app/main.ts'))
  assert.doesNotMatch(log,/入口|limit = 42|window\.hacked/)
  // Contents are only for the owner's page. The sandboxed page cannot ask for them.
  const signed=desk.locator('body')
  assert.equal(await signed.evaluate(()=>Longe.service('preview',{session,node:'0'.repeat(32)}).catch(e=>e.message)),'DENIED')
  assert.equal(await signed.evaluate(()=>Longe.service('files',{session,node:'src/app'}).catch(e=>e.message)),'BAD_INPUT')

  await page.close()
  down()
  const fresh=await launch(),next=await openApp(fresh),sheet=dialog(fresh),files=fresh.locator('#filesPane')
  await fresh.locator('#projects .session').first().click()
  await next.locator('#record [data-kind=accepted]').first().waitFor()
  await openRightTab(fresh,'files')
  // D-87. Bound project folders survive restarts without re-prompting.
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  // Moving the folder away on disk immediately explains itself and allows re-selecting the real folder.
  renameSync(folder,folder+'-搬走')
  await button(files,'重新读取').click()
  await files.getByText(/不在原来的位置/).waitFor()
  assert.equal(await files.locator('[role=treeitem]').count(),0)
  await shot(fresh,'files-closed')
  await button(files,'选择目录').click()
  await sheet.getByLabel('项目文件夹',{exact:true}).fill(join(temp,'outside'))
  await button(sheet,'使用这个文件夹').click()
  await sheet.getByText(/一个会话只关联一个项目/).waitFor()
  await shot(fresh,'files-choose')
  renameSync(folder+'-搬走',folder)
  await sheet.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(sheet,'使用这个文件夹').click()
  await sheet.waitFor({state:'hidden'})
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  renameSync(folder,folder+'-搬走')
  await button(files,'重新读取').click()
  await files.getByText(/不在原来的位置/).waitFor()
  renameSync(folder+'-搬走',folder)
  await button(files,'重新读取').click()
  await files.locator('[role=treeitem]').filter({hasText:'src'}).waitFor()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-35. A new provider without models has its list read by itself. Saving must not be lost to that.
test('S-37 / saving a connection waits for the model list that is being read',
  {timeout:60000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  const list=await hold(page,'authority',call=>call.operation==='provider'&&call.input?.action==='discover')
  await Promise.all([model.connect(page),(async()=>{
    await list.held
    await sheet(page).locator('button:disabled').filter({hasText:'保存'}).waitFor()
    list.release()
  })()])
  assert.deepEqual([errors,outside],[[],[]])
})

// R-12. The rail is in the Host's document, so it can be clicked while the page is still busy.
test('S-40 / 「添加项目」 waits for a page that is still settling, and opens once',
  {timeout:90000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t),rail=page.locator('#projects')
  const folders=['甲项目','乙项目'].map(name=>join(temp,name))
  for(const folder of folders)mkdirSync(folder)
  await checkGeometry(page,1360,820)
  const add=button(rail,'添加项目')
  // The Host posts the click at once. A round trip through the frame shows that the page has it.
  const during=async(busy,then)=>{
    const read=await hold(page,'service',call=>call.operation==='snapshot')
    await busy()
    await read.held
    await then()
    await desk.locator('html').evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r))))
    assert.equal(await owner.count(),0)
    read.release()
  }
  const opens=async()=>{
    await owner.getByRole('heading',{name:'添加项目',exact:true}).waitFor()
    await owner.getByText('默认权限').waitFor()
  }
  const once=async()=>{
    await button(owner,'取消').click()
    await desk.locator('#model:enabled').waitFor()
    await page.waitForTimeout(300)
    assert.equal(await owner.count(),0)
  }
  await model.connect(page)
  // The view has closed, but its result is still being read.
  await desk.locator('#model').click()
  await during(()=>choose(page,'回环模型'),()=>add.click())
  await opens()
  await once()
  // A double click asks for one view. At a person's pace its second half lands on the open view's backdrop.
  await add.dblclick()
  await opens()
  await once()
  const spot=await add.boundingBox(),at=[spot.x+spot.width/2,spot.y+spot.height/2]
  await page.mouse.click(...at)
  await opens()
  await page.mouse.down({clickCount:2})
  await page.mouse.up({clickCount:2})
  await page.waitForTimeout(300)
  assert.equal(await owner.count(),1)
  await once()
  await say(page,'先记一句')
  await add.dblclick()
  await opens()
  // The same holds right after a project was added. The second one gets its own conversation.
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folders[0])
  await during(()=>button(owner,'添加项目').click(),()=>add.click())
  await opens()
  await once()
  // Switching conversations is the other busy moment.
  const spoken=rail.locator('.sessionRow').filter({hasText:'先记一句'}).locator('.session')
  await during(()=>spoken.click(),()=>add.click())
  await opens()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folders[1])
  // The newest request wins. Wait first, or the rail takes this and the last click for a double click.
  await page.waitForTimeout(450)
  await during(()=>button(owner,'添加项目').click(),async()=>{await add.click();await spoken.click()})
  await desk.locator('#title').filter({hasText:'先记一句'}).waitFor()
  await page.waitForTimeout(300)
  assert.equal(await owner.count(),0)
  for(const name of ['甲项目','乙项目'])await rail.locator('.projectName').filter({hasText:name}).waitFor()
  // A view closed during its first read does not hold back the next request.
  const read=await hold(page,'authority',call=>call.operation==='editor')
  await openHostView(desk,'editor')
  await read.held
  await button(owner,'关闭').click()
  await owner.waitFor({state:'detached'})
  await openHostView(desk,'editor')
  await owner.waitFor()
  read.release()
  await button(owner,'关闭').click()
  await owner.waitFor({state:'detached'})
  // D-33. Another window saved the rail first. Its view wins once, then this window saves again.
  let revision=0,refused=0,saved=0
  await page.route('**/api/rail',async route=>{
    const sent=route.request().postDataJSON()
    if(!sent){
      const response=await route.fetch(),view=await response.json()
      return route.fulfill({response,json:{...view,revision:revision=Math.max(revision,view.revision+5)}})
    }
    if(!refused||sent.revision!==revision){refused++;revision=Math.max(revision,sent.revision+5);return route.fulfill({status:409,json:{code:'STALE'}})}
    saved++
    return route.fulfill({json:{...sent,revision:++revision}})
  })
  const grouping=async name=>{
    await button(rail,'视图选项').click()
    await page.getByRole('menuitemradio',{name,exact:true}).click()
  }
  await grouping('单列表')
  await expectSoon(()=>refused===1)
  await page.waitForTimeout(300)
  await grouping('按项目树')
  await expectSoon(()=>saved===1)
  assert.equal(refused,1)
  await page.unroute('**/api/rail')
  assert.deepEqual([errors,outside],[[],[]])
})
