// D-27 & M2 core lifecycle scenarios (split from workbench.test.mjs for #146).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { press, until } from './apps-harness.mjs'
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
  openRightTab, openApp, practice, loopbackModel, hold, expectSoon, drafted, say,
  management, checkGeometry, select, propose, entry, addFolder
} from './workbench-harness.mjs'

// D-27. Launch from the actual Longe command, type without a model, and check that
// the same UI never makes a hidden practice selection for an ordinary job.
test('D-27 / preinstalled home, projects, drafts and opt-in training survive a port change',
  {timeout:140000},async t=>{
  const {launch,down,run,temp,outside,errors}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  const state=()=>run('./lg','api','state').applications.filter(item=>item.name===appName)
  assert.equal(state().length,1)
  assert.equal(state()[0].installation.receiptCount,1)
  assert.equal(state()[0].installation.state,'active')
  assert.equal(await page.locator('#rail .appLink').count(),0)
  assert.equal(await page.locator('#projects .session').count(),0)
  assert.equal(await page.locator('#newSession').isEnabled(),true)
  assert.doesNotMatch(await page.locator('#projects').innerText(),/正在读取/)
  assert.doesNotMatch(await desk.locator('body').innerText(),/会议室|离线练习|练习项目/)
  assert.equal(await desk.locator('#label').innerText(),'选择模型')
  assert.equal(await desk.locator('#mode').innerText(),'默认权限')
  // D-67. Tutorial button never appears in the main/workbench top-right header.
  assert.equal(await desk.locator('#tutorial').count(),0)
  assert.equal(await page.locator('#workbar #openHelp, #workbar #tutorial').count(),0)
  const input=desk.locator('#input'),owner=dialog(page)
  const submits=[]
  page.on('request',r=>{
    if(new URL(r.url()).pathname==='/api/service' && r.postDataJSON().operation==='submit')submits.push(true)
  })
  await checkGeometry(page,1440,900)
  await shot(page,'home-1440')
  // The top entry goes straight to 应用管理. Applications open from the band, which steps aside there.
  await page.locator('#barBrand').press('Enter')
  await page.locator('#library').waitFor()
  assert.equal(await page.locator('#deskband').isVisible(),false)
  // S-46. The second application is installed without a prompt even if management opens immediately.
  await page.locator('#list article').getByRole('heading',{name:'技能',exact:true}).waitFor({timeout:30000})
  await shot(page,'apps-menu')
  await openApp(page)
  assert.equal(await page.locator('#deskband').isVisible(),true)
  const first='整理发布清单，先核对变更范围'
  await input.fill(first)
  await input.press('Enter')
  await models(page).getByText('还没有可用模型',{exact:true}).waitFor()
  assert.doesNotMatch(await models(page).innerText(),/会议室|练习/)
  await clickBackdrop(page,models(page))
  assert.equal(await input.inputValue(),first)
  assert.deepEqual(submits,[])
  async function bind(name){
    const root=join(temp,name,'相同目录')
    mkdirSync(root,{recursive:true})
    writeFileSync(join(root,'rules.md'),'只读的合成项目说明。')
    await desk.locator('#chooseProject').click()
    await desk.locator('#menu [role=menuitem]').filter({hasText:'添加项目…'}).click()
    await owner.getByLabel('项目文件夹',{exact:true}).waitFor()
    assert.doesNotMatch(await owner.innerText(),/会议室|练习/)
    await owner.getByLabel('项目文件夹',{exact:true}).fill(root)
    await button(owner,'添加项目').click()
    await owner.waitFor({state:'hidden'})
    await desk.locator('#projectLabel').filter({hasText:'相同目录'}).waitFor()
  }
  await bind('A')
  await page.locator('#projects .projectName').getByText('相同目录').waitFor()
  await input.fill(first)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  // D-33. Nothing was sent, so there is no history row. The one open now is a placeholder,
  // and starting again in the same project returns to it with its draft.
  const rows=page.locator('#projects .session'),blank=page.locator('#projects .blankSession')
  const addHere=page.locator('#projects .projectHead.currentProject .projectAdd')
  await addHere.waitFor({state:'attached'})
  const addA=await addHere.getAttribute('data-ref')
  await blank.filter({hasText:'草稿'}).waitFor()
  await addHere.press('Enter')
  assert.equal(await input.inputValue(),first)
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  await page.locator('#newSession').click()
  await page.locator('#projects .chatHead.currentProject').waitFor()
  await drafted(input,first)
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  assert.equal(await page.locator('#projects .projectHead').count(),1)
  await bind('B')
  await page.waitForFunction(()=>document.querySelectorAll('#projects .projectHead').length===2)
  await input.fill('另一份独立清单')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  const addB=await addHere.getAttribute('data-ref')
  assert.notEqual(addA,addB)
  assert.equal(await input.inputValue(),'另一份独立清单')
  const startIn=ref=>page.locator(`#projects [data-ref="${ref}"]`).press('Enter')
  await startIn(addA)
  await page.locator(`#projects .projectHead.currentProject [data-ref="${addA}"]`).waitFor({state:'attached'})
  await desk.locator('#toast').filter({hasText:'已找回'}).waitFor()
  assert.equal(await input.inputValue(),first)
  await startIn(addB)
  await page.locator(`#projects .projectHead.currentProject [data-ref="${addB}"]`).waitFor({state:'attached'})
  await drafted(input,'另一份独立清单')
  assert.deepEqual([await rows.count(),await blank.count()],[0,1])
  const names=await page.locator('#projects .projectName').allInnerTexts()
  assert.notEqual(names[0],names[1])
  assert.equal((await page.locator('#rail').innerText()).includes(temp),false)
  await checkGeometry(page,1024,768)
  await shot(page,'projects-1024')
  // D-67. Help & Tutorial embeds directly inside Settings (no top-right #tutorial button, no #showTutorial switch).
  await startPracticeFromSettings(page,false)
  await desk.locator('#backToWork').waitFor()
  await desk.locator('#model:enabled').waitFor()
  await input.fill('练习专用草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.doesNotMatch(await page.locator('#rail').innerText(),/练习专用草稿/)
  await desk.locator('#backToWork').click()
  await desk.locator('#backToWork').waitFor({state:'hidden'})
  assert.equal(await desk.locator('#tutorial').count(),0)
  assert.equal(await input.inputValue(),'另一份独立清单')
  const peer=await launch()
  const other=await openApp(peer)
  assert.equal(await other.locator('#tutorial').count(),0)
  await peer.locator('#openSettings').click()
  await peer.locator('#settingsPage').waitFor()
  assert.equal(await peer.locator('#showTutorial').count(),0)
  await shot(peer,'preferences')
  await peer.keyboard.press('Escape')
  await peer.close()
  await page.close()
  down()
  const fresh=await launch()
  const next=await openApp(fresh)
  assert.equal(await next.locator('#tutorial').count(),0)
  assert.equal(await next.locator('#input').inputValue(),'另一份独立清单')
  assert.equal(await fresh.locator('#projects .projectHead').count(),2)
  assert.equal(state()[0].installation.receiptCount,1)
  await fresh.locator('#openSettings').click()
  await fresh.locator('#settingsPage').waitFor()
  await fresh.locator('#settingsTab-help').click()
  const reader=fresh.locator('#helpReader.embeddedHelp')
  await reader.waitFor()
  await reader.locator('#coverDesign').click()
  await reader.locator('#coverDetails').click()
  await reader.locator('#guideTerms h1').waitFor()
  await reader.locator('#guideTerms [data-topic=guideLesson]').click()
  await reader.locator('#guideLesson h1').waitFor()
  await reader.locator('#helpPracticeSessions .helpPracticeRow').first().waitFor()
  await reader.locator('#helpSearch').fill('会议室')
  await reader.locator('#helpMatches mark').first().waitFor()
  await fresh.keyboard.press('Escape')
  await fresh.keyboard.press('Escape')
  await fresh.locator('#settingsPage').waitFor({state:'hidden'})
  await reader.waitFor({state:'hidden'})
  await fresh.locator('#settingsPage').waitFor({state:'hidden'})
  await checkGeometry(fresh,390,844)
  await shot(fresh,'home-390')
  await fresh.locator('#toggleNav').press('Enter')
  await shot(fresh,'projects-390')
  await fresh.locator(`#projects [data-ref="${addA}"]`).press('Enter')
  await fresh.locator('#rail').waitFor({state:'hidden'})
  await next.locator('#project').filter({hasText:'相同目录'}).waitFor({state:'attached'})
  await next.locator('#input').evaluate(el=>new Promise((resolve,reject)=>{
    const until=Date.now()+3500
    function check(){
      if(el.value.startsWith('整理发布清单'))return resolve()
      if(Date.now()>=until)return reject(new Error('draft not restored'))
      requestAnimationFrame(check)
    }
    check()
  }))
  assert.equal(await next.locator('#input').inputValue(),first)
  assert.deepEqual(submits,[])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-1, S-2, S-3, S-6, S-12, S-16, S-17, S-19 / installed app to verified document and cold handoff',
  {timeout:180000},async t=>{
  const {launch,run,down,errors,outside,temp}=await entry(t)
  const seed=meetingSeed(0)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0], target=join(sample.project,sample.target)
  const decision=readFileSync(join(sample.project,sample.sources[1]),'utf8').match(/D-[a-f0-9]{16}/)[0]
  const page=await launch()
  const peer=await launch('应用管理')
  const desk=await openApp(page)
  await checkGeometry(page,1024,768)
  await shot(page,'start-1024')
  await practice(desk)
  await desk.locator('#input').waitFor()
  const owner=dialog(page)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  const input=desk.locator('#input')
  await input.fill('拼音输入中')
  await input.dispatchEvent('compositionstart')
  await input.press('Enter')
  await input.dispatchEvent('compositionend')
  assert.equal(await desk.locator('[data-kind=accepted]').count(),0)
  const first=await propose(page,seed.question)
  assert.match(first,new RegExp(decision))
  assert.match(first,/09:59\s*不可以.*\n.*10:00\s*不可以.*\n.*10:09\s*不可以.*\n.*10:10\s*可以/)
  assert.doesNotMatch(first,/NOT_SELECTED_|已过期/)
  assert.equal(existsSync(target),false)
  await checkGeometry(page,702,587,true)
  await shot(page,'review-702')
  await button(owner,'批准写入').press('Enter')
  assert.equal(await owner.isVisible(),true)
  assert.equal(existsSync(target),false)
  await page.keyboard.press('Escape')
  await press(page,button(desk,'审阅文档'))
  await button(owner,'拒绝修改').click()
  await desk.locator('#phase').filter({hasText:'未采纳'}).waitFor()
  assert.equal(existsSync(target),false)
  await checkGeometry(page,702,587)
  await shot(page,'declined-702')
  await checkGeometry(page,390,844)
  await shot(page,'mobile-390')
  await checkGeometry(page,1024,768)
  const second=await propose(page,seed.question)
  await button(owner,'批准写入').click()
  // S-19. The receipt can paint before the pointer returns from the Host approval sheet.
  await press(page,button(desk,'打开文档'))
  const bytes=readFileSync(target)
  assert.deepEqual(bytes,Buffer.from(second))
  await owner.getByText(hash(bytes),{exact:true}).waitFor()
  assert.equal(await owner.locator('pre').textContent(),second)
  await page.keyboard.press('Escape')
  assert.equal(await desk.locator('[data-kind=receipt]').count(),1)
  await shot(page,'published-1024')
  await input.fill('重启后还在的草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await button(row(peer),'管理'+appName).click()
  await button(peer.locator('#modal'),'停用').click()
  await managed(peer,'停用')
  await desk.locator('#input[readonly]').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.deepEqual(readFileSync(target),bytes)
  await button(row(peer),'启用').click()
  await managed(peer,'启用')
  await page.close()
  await peer.close()
  down()
  const reopened=await launch()
  const next=await openApp(reopened)
  assert.equal(await next.locator('#input').inputValue(),'')
  await practice(next,true)
  assert.equal(await next.locator('#input').inputValue(),'重启后还在的草稿')
  await next.locator('#model').click()
  // D-40. Model picker carries visible conversation history automatically without a checkbox.
  assert.equal(await models(reopened).getByRole('checkbox').count(),0)
  await choose(reopened,'交接复核')
  await next.locator('#label').filter({hasText:'交接复核'}).waitFor()
  await next.locator('#input').fill('昨天采用的决议编号是什么？最早几点，提前一分钟呢？')
  await next.locator('#send').click()
  const answer=next.locator('[data-kind=answer]').last()
  await answer.waitFor()
  assert.match(await answer.innerText(),new RegExp(decision))
  assert.match(await answer.innerText(),/10:10/)
  assert.deepEqual(readFileSync(target),bytes)
  await management(reopened)
  await button(row(reopened),'管理'+appName).click()
  await button(reopened.locator('#modal'),'卸载').click()
  await managed(reopened,'卸载')
  await reopened.close()
  down()
  const manager=await launch('应用管理')
  await manager.locator('#tabs button').filter({hasText:'已卸载'}).click()
  await button(row(manager),'管理'+appName).click()
  const saved=manager.waitForEvent('download')
  await button(manager.locator('#modal'),'导出会话').click()
  const exported=await saved
  const dest=join(temp,'history.jsonl')
  await exported.saveAs(dest)
  const result=JSON.parse(readFileSync(dest,'utf8'))
  assert.equal(result.snapshot.status,'verified')
  assert.equal(result.snapshot.events.filter(e=>e.kind==='receipt').length,1)
  assert.equal(result.snapshot.events.filter(e=>e.kind==='issuing').length,1)
  await manager.keyboard.press('Escape')
  await reinstall(manager)
  const same=await openApp(manager)
  await practice(same,true)
  await same.locator('[data-kind=answer]').last().waitFor()
  assert.equal(await same.locator('[data-kind=receipt]').count(),1)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  writeFileSync(join(output,'workbench.json'),JSON.stringify({pass:true,tests:1,seed:seed.seed,bytes:bytes.length,
    published:1,declined:1,restarted:true,handoff:true,exported:true,externalRequests:outside.length}))
})

test('S-6 / a delayed decision from a disabled generation cannot publish after re-enable',
  {timeout:70000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(27)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0], target=join(sample.project,sample.target)
  const page=await launch()
  const peer=await launch('应用管理')
  const desk=await openApp(page),owner=dialog(page)
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  await propose(page,seed.question)
  const arrived=Promise.withResolvers(),resume=Promise.withResolvers(),done=Promise.withResolvers()
  let decisions=0
  await page.route('**/api/authority',async route=>{
    if(route.request().postDataJSON().operation!=='decide')return route.fallback()
    decisions++
    arrived.resolve()
    await resume.promise
    try{
      const response=await route.fetch({maxRedirects:0})
      const {code}=await response.json()
      done.resolve({status:response.status(),code})
      await route.fulfill({response})
    }catch{done.reject(new Error('No rejection from the local Host'))}
  })
  try{
    await button(owner,'批准写入').click()
    await arrived.promise
    assert.equal(existsSync(target),false)
    await button(row(peer),'管理'+appName).click()
    await button(peer.locator('#modal'),'停用').click()
    await managed(peer,'停用')
    await desk.locator('#input[readonly]').waitFor()
    await owner.waitFor({state:'hidden'})
    await button(row(peer),'启用').click()
    await managed(peer,'启用')
  }finally{resume.resolve()}
  const rejection=await done.promise
  assert.ok(rejection.status>=400&&rejection.status<500)
  assert.equal(rejection.code,'DENIED')
  assert.equal(decisions,1)
  assert.equal(existsSync(target),false)
  const reopened=await openApp(peer)
  await practice(reopened,true)
  await reopened.locator('#entry').waitFor()
  await reopened.locator('#phase').filter({hasText:'已终止'}).waitFor()
  assert.equal(await reopened.locator('[data-kind=receipt]').count(),0)
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-revocation.json'),JSON.stringify({pass:true,tests:1,decisions,
    code:rejection.code,writes:0,receipts:0,externalRequests:0,authorityRestored:false}))
})

test('D-127 / incognito text stays out of ordinary projects and a conflicting draft survives close',
  {timeout:90000},async t=>{
  const {launch,temp,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page),input=desk.locator('#input')
  const folder=join(temp,'草稿测试项目')
  mkdirSync(folder)
  await addFolder(page,folder)
  await desk.locator('#projectLabel').filter({hasText:'草稿测试项目'}).waitFor()

  // A-191. Select an existing project with an empty composer, the normal draft-carry path.
  const writes=[]
  page.on('request',r=>{
    if(new URL(r.url()).pathname==='/api/service'&&r.postDataJSON()?.operation==='draft')writes.push(r.postDataJSON().input.text)
  })
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'新建无痕会话（零记忆）'}).click()
  await desk.locator('#incognitoBadge').waitFor()
  await input.fill('只在无痕会话里输入')
  await desk.locator('#chooseProject').click()
  await desk.getByRole('menuitem',{name:'草稿测试项目'}).click()
  await desk.locator('#projectLabel').filter({hasText:'草稿测试项目'}).waitFor()
  await desk.locator('#chooseProject:enabled').waitFor()
  assert.equal(await input.inputValue(),'')
  await input.fill('普通会话草稿')
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.deepEqual(writes,['普通会话草稿'])

  // A-190. Hold this window's write while the other window advances its revision.
  const other=await launch(),otherDesk=await openApp(other)
  await until(async()=>await otherDesk.locator('#input').inputValue()==='普通会话草稿','shared draft')
  const gate=await hold(page,'service',b=>b.operation==='draft'&&b.input.text==='先前窗口的新输入')
  try{
    await input.fill('先前窗口的新输入')
    await gate.held
    await otherDesk.locator('#input').fill('另一个窗口的更新')
    await otherDesk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  }finally{gate.release()}
  await desk.locator('#draft').filter({hasText:'草稿有冲突'}).waitFor()
  await button(page.locator('#opened'),'关闭'+appName+'的页面').click()
  await button(page.locator('#modal'),'留下').click()
  assert.equal(await input.inputValue(),'先前窗口的新输入')
  assert.equal(await otherDesk.locator('#input').inputValue(),'另一个窗口的更新')
  assert.deepEqual([errors,outside],[[],[]])
})

test('S-17 / thirty real close and reopen cycles with a long retained draft',
  {timeout:180000},async t=>{
  const {launch,run,errors,outside}=await entry(t)
  const page=await launch()
  await page.setViewportSize({width:1280,height:800})
  await app(page).locator('#input').waitFor()
  // R-44 / S-17. Measure the same desk throughout, including all automatically installed apps.
  await until(()=>run('./lg','api','state').bundled.every(item=>!item.offer),'bundled applications installed')
  const context=page.context()
  const cdp=await context.newCDPSession(page)
  await cdp.send('Performance.enable')
  const counts=[]
  const message='这段待办只有本地草稿。'+('const greeting = "你好 🌐" \n').repeat(96)
  async function profile(){
    await page.evaluate(()=>Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations===1).map(a=>a.finished)))
    await cdp.send('HeapProfiler.collectGarbage')
    await cdp.send('HeapProfiler.collectGarbage')
    const {jsEventListeners,nodes,documents}=await cdp.send('Memory.getDOMCounters')
    const {metrics}=await cdp.send('Performance.getMetrics')
    return {jsEventListeners,nodes,documents,heap:metrics.find(m=>m.name==='JSHeapUsedSize').value}
  }
  const times=[]
  for(let i=0;i<30;i++){
    const start=performance.now()
    const desk=await openApp(page)
    if(i===0){
      await desk.locator('#input').fill(message)
      await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
    }else{
      await desk.locator('#input').waitFor()
      assert.equal(await desk.locator('#input').inputValue(),message)
      times.push(Math.round(performance.now()-start))
    }
    await button(page.locator('#opened'),'关闭'+appName+'的页面').click()
    await page.locator('#library').waitFor()
    assert.ok(!await page.locator('#modal').isVisible(),'Routine close must not show confirmation modal (D-127)')
    assert.equal(await page.locator('#surface iframe').count(),0)
    // Leave the closing control and let the desk paint before counting retained DOM and handlers.
    await page.mouse.move(0,0)
    await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))))
    counts.push(await profile())
  }
  const middle=key=>values=>values.map(v=>v[key]).sort((a,b)=>a-b)[Math.floor(values.length/2)]
  const compare=key=>[middle(key)(counts.slice(0,5)),middle(key)(counts.slice(-5))]
  const [before,after]=compare('jsEventListeners')
  assert.ok(after<=before+12,'Document listeners accumulated after close')
  const [oldDocs,newDocs]=compare('documents')
  assert.ok(newDocs<=oldDocs+1,'A document remained alive after close')
  const [oldNodes,newNodes]=compare('nodes')
  const [oldHeap,newHeap]=compare('heap')
  // Account for JIT and browser cache growth after the first few cycles. A retained
  // iframe adds hundreds of nodes, a document and dozens of handlers each time.
  assert.ok(newNodes<=oldNodes+120,'Detached nodes accumulated after close')
  assert.ok(newHeap<=oldHeap+2*1024*1024,'Heap continued growing across closed pages')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-cycles.json'),JSON.stringify({pass:true,tests:30,opens:30,
    externalRequests:0,activeFramesAfterClose:0,openMs:times,heap:[oldHeap,newHeap],listeners:[before,after],
    documents:[oldDocs,newDocs],nodes:[oldNodes,newNodes],samples:counts}))
})

test('D-27 / simultaneous first launch, deliberate disable and removal never revive the workbench',
  {timeout:150000},async t=>{
  const {launch,down,run,errors,outside}=await entry(t)
  const [left,right]=await Promise.all([launch(),launch()])
  await Promise.all([app(left).locator('#input').waitFor(),app(right).locator('#input').waitFor()])
  const installation=()=>{
    const found=run('./lg','api','state').applications.filter(item=>item.name===appName)
    assert.equal(found.length,1)
    return found[0].installation
  }
  assert.equal(installation().receiptCount,1)
  assert.equal(installation().generation,1)
  assert.equal(installation().state,'active')
  // Host R-44. What else came with Longe goes in quietly, one by one, while the workbench is open. Stopped halfway,
  // 「随附应用」 lists what is left instead of going straight to the workbench.
  await until(()=>run('./lg','api','state').bundled.every(item=>!item.offer),'all that came with Longe is in')
  await right.close()
  await management(left)
  async function change(page,action){
    await button(row(page),'管理'+appName).click()
    await button(page.locator('#modal'),action).click()
    await managed(page,action)
  }
  async function restartTwice(page,expected){
    const original=installation()
    assert.equal(original.state,expected)
    for(let i=0;i<2;i++){
      await page.close()
      down()
      page=await launch()
      await page.locator('#library').waitFor()
      assert.equal(await page.locator('#surface iframe').count(),0)
      assert.deepEqual(installation(),original)
      assert.equal(await page.locator('#rail .appLink').count(),0)
    }
    return page
  }
  await change(left,'停用')
  const disabled=await restartTwice(left,'disabled')
  await change(disabled,'卸载')
  const removed=await restartTwice(disabled,'removed')
  await removed.locator('#bundled').click()
  await button(removed.locator('#modal'),'取消').click()
  assert.equal(installation().state,'removed')
  await reinstall(removed)
  assert.equal(installation().state,'active')
  assert.equal(installation().generation,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
