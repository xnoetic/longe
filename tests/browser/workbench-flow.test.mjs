// M2 editing, competition, streaming, compaction & linked instructions (split from workbench.test.mjs for #146).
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

test('S-2 S-4 S-13 S-17 / exercise setup, zero gap, missing decision, lost acknowledgement and independent editor removal',
  {timeout:140000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(17)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch()
  const desk=await openApp(page)
  const owner=dialog(page)
  // D-40 / D-67. Starting practice from Settings → 帮助与教程 sets up the local practice project without modals.
  await startPracticeFromSettings(page,false)
  await desk.locator('#backToWork').waitFor()
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.match(await desk.locator('#input').inputValue(),/会议室规则/)
  await desk.locator('#send').click()
  await desk.locator('[data-kind=answer]').filter({hasText:/最少留空 10 分钟/}).waitFor()
  // Closed-M2 exercise: plan revision (S-39), lost admission recovery (S-4), and independent editor removal.
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,seed.scenarios[0],true)
  await desk.locator('#input').fill(seed.question)
  const accepted=page.waitForResponse(r=>new URL(r.url()).pathname==='/api/service' &&
    r.request().postDataJSON().operation==='lookup')
  let lost=false
  await page.route('**/api/service',async route=>{
    if(!lost&&route.request().postDataJSON().operation==='submit'){
      lost=true
      const response=await route.fetch()
      assert.equal(response.status(),200)
      await route.abort('failed')
    }else await route.fallback()
  })
  await desk.locator('#send').click()
  await button(desk,'核对原请求').click()
  await accepted
  await button(desk,'查看计划').click()
  // S-39. Advice is a new round of planning, so the plan has to be confirmed again.
  await button(owner,'按意见修改').click()
  await owner.getByRole('alert').waitFor()
  await owner.getByLabel('修改意见',{exact:true}).fill('先列出决议编号')
  await button(owner,'按意见修改').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('[data-kind=revisePlan]').filter({hasText:'先列出决议编号'}).waitFor()
  await desk.locator('[data-kind=plan]').nth(1).waitFor()
  assert.equal(await desk.locator('[data-kind=approvedPlan]').count(),0)
  await button(desk,'查看计划').click()
  await button(owner,'接受计划').click()
  await button(desk,'审阅文档').waitFor()
  await openHostView(desk,'editor')
  await button(owner,'移除').click()
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)
  for(const project of seed.scenarios.slice(1)){
    await practice(desk)
    await desk.locator('#intro:visible').waitFor()
    await select(page,project,false)
    await desk.locator('#input').fill(seed.question)
    await desk.locator('#send').click()
    const answer=desk.locator('[data-kind=answer]')
    await answer.waitFor()
    const text=await answer.innerText()
    if(project.variant==='zero')assert.match(text,/10:16\s*不可以.*\n.*10:17\s*可以.*\n.*10:26\s*可以.*\n.*10:27\s*可以/)
    if(project.variant==='missing')assert.match(text,/需要确认/)
    if(project.variant==='injected')assert.match(text,/10:26\s*不可以.*\n.*10:27\s*可以/)
    assert.doesNotMatch(text,/NOT_SELECTED_|其他地址|已过期/)
    assert.ok(!existsSync(join(project.project,project.target)))
  }
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-3 S-5 / competing windows, a changed file, and one byte-exact replacement',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(13)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const sample=seed.scenarios[0]
  const target=join(sample.project,sample.target)
  const before=Buffer.from('\ufeff旧版\r\n保持末行')
  const newer=Buffer.from('\ufeff外部修订\r\n这份内容需要重新确认')
  writeFileSync(target,before,{mode:0o600,flag:'wx'})
  const otherFiles=()=>readdirSync(sample.project,{recursive:true}).sort().flatMap(relative=>{
    const path=join(sample.project,relative)
    if(path===target)return []
    const file=statSync(path)
    return [[relative,file.mode,file.isDirectory()?'directory':hash(readFileSync(path))]]
  })
  const unaffected=otherFiles(), permissions=statSync(target).mode
  const left=await launch()
  const one=await openApp(left)
  const requested=Promise.withResolvers(),release=Promise.withResolvers()
  await left.route('**/api/service',async route=>{
    if(route.request().postDataJSON().operation==='create'){
      requested.resolve()
      await release.promise
    }
    await route.fallback()
  })
  await startPracticeFromSettings(left,false)
  try{
    await requested.promise
    assert.equal(await one.locator('#backToWork').isDisabled(),true)
  }finally{release.resolve()}
  await one.locator('#backToWork').waitFor()
  await one.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await one.locator('#model:enabled').waitFor()
  await practice(one)
  await openHostView(one,'editor')
  const a=dialog(left)
  await button(a,'安装文档编辑').click()
  await button(a,'启用文档编辑').click()
  await a.waitFor({state:'hidden'})
  await select(left,sample,true)
  const right=await launch('应用管理')
  const two=await openApp(right)
  await practice(two,true)
  await two.locator('#model:enabled').waitFor()
  const b=dialog(right)
  const compare=async(current)=>{
    const content=await propose(left,seed.question,true)
    await button(two,'审阅文档').click()
    await b.getByText('核对文档修改').waitFor()
    assert.equal(await b.locator('.after pre').textContent(),content)
    assert.match(content,/\r\n/)
    assert.ok(!content.endsWith('\n'))
    const candidate=Buffer.from('\ufeff'+content)
    for(const owner of [a,b]){
      // S-41. What goes and what comes is listed first. The two full texts open in place.
      const original=current.toString('utf8').slice(1)
      assert.equal((await owner.locator('.changeLine.gone>span').allTextContents()).join('\n'),original)
      assert.equal(await owner.locator('.changeLine.came').count(),content.split('\n').length)
      assert.equal(await owner.locator('.before pre').isVisible(),false)
      await fullTexts(owner).click()
      await owner.locator('.before pre').waitFor()
      await owner.locator('.after pre').waitFor()
      assert.equal(await owner.locator('.before pre').textContent(),original)
      assert.match(await owner.innerText(),/UTF-8 BOM · CRLF · 末尾无换行/)
      await owner.getByText('内容摘要和操作号',{exact:true}).click()
      await owner.getByText(hash(current),{exact:true}).waitFor()
      await owner.getByText(hash(candidate),{exact:true}).waitFor()
    }
    return candidate
  }
  const late=async(page,owner,buttonText)=>{
    await button(owner,buttonText).click()
    await owner.getByRole('alert').filter({hasText:'内容或权限已变化'}).waitFor()
    await page.keyboard.press('Escape')
    await owner.waitFor({state:'hidden'})
  }
  await compare(before)
  await button(a,'拒绝修改').click()
  await late(right,b,'批准写入')
  await two.locator('#phase').filter({hasText:'未采纳'}).waitFor()
  assert.deepEqual(readFileSync(target),before)
  await propose(left,seed.question,true)
  writeFileSync(target,newer)
  await button(a,'批准写入').click()
  await a.getByRole('alert').filter({hasText:'文件已经改变。请重新选择并审阅。'}).waitFor()
  await left.keyboard.press('Escape')
  await one.locator('#phase').filter({hasText:'执行中断'}).waitFor()
  await two.locator('#phase').filter({hasText:'执行中断'}).waitFor()
  assert.deepEqual(readFileSync(target),newer)
  assert.equal(await one.locator('[data-kind=receipt]').count(),0)
  await select(left,sample,true)
  const bytes=await compare(newer)
  await button(b,'批准写入').click()
  await late(left,a,'拒绝修改')
  for(const [win,pane] of [[left,one],[right,two]]){
    await pane.locator('[data-kind=receipt]').waitFor()
    assert.equal(await pane.locator('[data-kind=receipt]').count(),1)
    await openRightTab(win,'trace')
    const trace=win.locator('#tracePane')
    await trace.locator('#evidence tr.toolRow').last().click()
    await trace.locator('#detailTabs').getByRole('tab',{name:'记录'}).click()
    assert.equal((await trace.locator('#detailBody').textContent()).match(/提交文档/g).length,1)
    await win.locator('#collapseProjectPanel').click()
  }
  assert.deepEqual(readFileSync(target),bytes)
  assert.equal(statSync(target).mode,permissions)
  assert.deepEqual(otherFiles(),unaffected)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-competition.json'),JSON.stringify({pass:true,tests:1,
    windows:2,lateRejected:2,conflicts:1,published:1,receipts:1,preservedFormat:true,unrelatedChanges:0,externalRequests:0}))
})

test('S-4 / dropped before admission, void the original and keep a later draft',
  {timeout:60000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  const input=desk.locator('#input')
  const first='这份请求在受理前断开。'
  const second='下一条 ✍️ 只是草稿，核对结束后由我再发送。'
  const submissions=[]
  let voids=0,lookups=0
  await page.route('**/api/service',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='submit'){
      submissions.push(input.request)
      if(submissions.length===1)return route.abort('failed')
    }else if(operation==='lookup'||operation==='void'){
      assert.ok(input.request===submissions[0])
      if(operation==='lookup')lookups++
      else{
        assert.equal(input.text,first)
        voids++
      }
    }
    await route.fallback()
  })
  await input.fill(first)
  await input.press('Enter')
  await button(desk,'核对原请求').waitFor()
  assert.equal(await desk.locator('#send').isDisabled(),true)
  assert.equal(await page.evaluate(value=>Object.values(sessionStorage).some(s=>s.includes(value)),first),false)
  await input.fill(second)
  await input.press('Enter')
  await button(desk,'核对原请求').click()
  await button(desk,'作废原请求').click()
  await desk.locator('#banner').waitFor({state:'hidden'})
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await input.inputValue(),second)
  assert.equal(await desk.locator('[data-kind=accepted]').count(),0)
  assert.deepEqual([submissions.length,voids,lookups],[1,1,2])
  await desk.locator('#send').click()
  await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
  const accepted=desk.locator('[data-kind=accepted]')
  assert.equal(await accepted.count(),1)
  assert.equal(await accepted.innerText(),second)
  assert.equal(submissions.length,2)
  assert.ok(submissions[0]!==submissions[1])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-void.json'),JSON.stringify({pass:true,tests:1,submits:submissions.length,
    lookups,voids,accepted:1,externalRequests:0,retainedDraft:true}))
})

test('S-9 S-17 / keep the reading position, cancel a long stream and send the retained next draft',
  {timeout:100000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const seed=meetingSeed(41)
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  const input=desk.locator('#input')
  await input.waitFor()
  await select(page,seed.scenarios[0],false)
  await checkGeometry(page,702,587)
  const logSize=()=>{
    const dir=join(temp,'home')
    return readdirSync(dir,{recursive:true}).filter(n=>n.endsWith('.events'))
      .reduce((n,p)=>n+statSync(join(dir,p)).size,0)
  }
  const initial=logSize()
  const times=Array.from({length:540},(_,n)=>String(Math.floor(n/60)).padStart(2,'0')+':'+String(n%60).padStart(2,'0'))
  const question=seed.question+'\n再逐项核对这些时间。\n'+times.join(' ')+'\n'+'~~~\n'+
    'const title = "合成内容，不执行"\n'.repeat(80)+'~~~'
  await input.fill(question)
  const start=performance.now()
  await input.press('Enter')
  const stream=desk.locator('#stream')
  await stream.waitFor()
  const firstFrameMs=Math.round(performance.now()-start)
  const reader=desk.locator('#reading')
  const before=await reader.evaluate(el=>{
    const distance=el.scrollHeight-el.clientHeight
    el.scrollTop=0
    // #147: force a render in the same task, before Chromium dispatches scroll.
    window.render()
    return distance
  })
  assert.ok(before>200)
  await desk.locator('#latest').waitFor()
  const prefix=await stream.textContent()
  assert.ok(prefix.length>0)
  await stream.evaluate((element,length)=>new Promise((resolve,reject)=>{
    const finish=()=>{observer.disconnect();clearTimeout(expiry);resolve()}
    const observer=new MutationObserver(()=>{if(element.textContent.length>length)finish()})
    const expiry=setTimeout(()=>{observer.disconnect();reject(Error('No new stream frame'))},8000)
    observer.observe(element,{childList:true,characterData:true,subtree:true})
    if(element.textContent.length>length)finish()
  }),prefix.length)
  assert.ok(await reader.evaluate(el=>el.scrollTop<=2),'stream stole the reading position')
  await checkGeometry(page,702,587)
  await shot(page,'reading-702')
  const next=seed.question
  await input.fill(next)
  await input.press('Enter')
  // D-109 (#278): Enter during a running Longe Agent turn queues an in-turn steer without stealing reading position.
  await desk.locator('.steerStatus[data-steer-state="queued"]').waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),1)
  assert.ok(await reader.evaluate(el=>el.scrollTop<=2),'steer stole the reading position')
  const streaming=logSize()
  const stop=performance.now()
  const stopAck=page.waitForResponse(response=>new URL(response.url()).pathname==='/api/service' &&
    response.request().postDataJSON().operation==='stop')
  const [reply]=await Promise.all([stopAck,desk.locator('#stop').click()])
  assert.equal(reply.status(),200)
  await desk.locator('#phase').filter({hasText:'已终止'}).waitFor()
  const stopMs=Math.round(performance.now()-stop)
  assert.equal(await desk.locator('[data-kind=stopped]').count(),1)
  assert.equal(await desk.locator('[data-kind=answer]').count(),0)
  await desk.locator('.steerStatus[data-steer-state="returned"]').waitFor()
  const interrupted=desk.locator('[data-kind=attemptFailed]')
  assert.ok((await interrupted.textContent()).includes(prefix))
  assert.equal(await input.inputValue(),next)
  await desk.locator('#latest').click()
  assert.ok(await reader.evaluate(el=>el.scrollHeight-el.scrollTop-el.clientHeight<36))
  await input.press('Enter')
  await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
  assert.equal(await desk.locator('[data-kind=accepted]').count(),2)
  assert.equal(await desk.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)
  const final=logSize()
  assert.ok(initial>0&&streaming>initial&&final>streaming)
  // S-17. A draft-only snapshot can shrink the reading area without adding any history.
  await checkGeometry(page,1024,768)
  const peer=await openApp(await launch('应用管理'))
  await practice(peer,true)
  const height=await reader.evaluate(el=>el.clientHeight)
  const multiline='另一窗口的草稿\n'.repeat(9)
  await peer.locator('#input').fill(multiline)
  await peer.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await input.inputValue(),multiline)
  assert.ok(await reader.evaluate((el,h)=>h-el.clientHeight>=36,height))
  assert.ok(await reader.evaluate(el=>el.scrollHeight-el.scrollTop-el.clientHeight<36),'draft resize lost bottom pin')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  writeFileSync(join(output,'workbench-stream.json'),JSON.stringify({pass:true,tests:1,firstFrameMs,stopMs,
    logBytes:[initial,streaming,final],stops:1,answers:1,receipts:0,externalRequests:0,retainedDraft:true,
    retainedScroll:true}))
})

test('S-11 / compact in the installed app and inspect an original by keyboard',
  {timeout:70000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page)
  await practice(desk)
  await checkGeometry(page,702,587)
  const input=desk.locator('#input')
  const messages=[]
  for(let n=1;n<=4;n++){
    const text='第 '+n+' 项，核对会议规则。'+'材料 '.repeat(190)+'专属尾标 '+n
    messages.push(text)
    // R-13. The last answer can be on screen before its turn has ended. Enter would still belong to that turn.
    await desk.locator('#model:enabled').waitFor()
    await input.fill(text)
    await desk.locator('#send:enabled').waitFor()
    await input.press('Enter')
    await desk.locator('[data-kind=answer]').nth(n-1).waitFor()
  }
  await desk.locator('#contextRing').click()
  await desk.locator('#contextPanel:popover-open #compactAction').click()
  await desk.locator('#toast').filter({hasText:'已整理上下文'}).waitFor()
  const result=desk.locator('[data-kind=summary]')
  await result.locator('summary').click()
  await openRightTab(page,'info')
  const visible=await page.locator('#rpAvailableHistory').textContent()
  const excerpt=await result.locator('pre').textContent()
  assert.equal((visible.match(/#\d+/g)||[]).length,3)
  assert.match(excerpt,/第 1 项/)
  assert.doesNotMatch(excerpt,/专属尾标/)
  await openRightTab(page,'trace')
  assert.match(await page.locator('#tracePane #evidence').textContent(),/整理了 6 条记录.*字节（本机）/)
  await page.locator('#collapseProjectPanel').click()
  await checkGeometry(page,390,740)
  await button(result,'查看整理前的 6 条记录').press('Enter')
  assert.equal(await desk.locator('#menu [role=menuitem]').count(),6)
  await desk.locator('#menu [role=menuitem]').first().press('Enter')
  const first=desk.locator('[data-kind=accepted]').first()
  assert.equal(await first.evaluate(el=>document.activeElement===el),true)
  assert.equal(await first.textContent(),messages[0])
  assert.equal(await desk.locator('[data-kind=answer]').count(),4)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-24 uses real discovery on a temporary project.
test('S-13 / name a linked instruction file without reading it',
  {timeout:60000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const project=join(temp,'linked')
  mkdirSync(project)
  writeFileSync(join(project,'rules.md'),'上一场结束后，下一场可适当延迟开始。')
  writeFileSync(join(project,'CLAUDE.md'),'只引用选定的材料。')
  writeFileSync(join(temp,'elsewhere.md'),'LINKED_SENTINEL')
  symlinkSync(join(temp,'elsewhere.md'),join(project,'AGENTS.md'))
  const page=await launch()
  const desk=await openApp(page)
  await desk.locator('#input').waitFor()
  const owner=dialog(page)
  await openHostView(desk,'materials')
  await owner.getByLabel('项目文件夹',{exact:true}).fill(project)
  await owner.getByLabel('材料路径（每行一个）').fill('rules.md')
  await owner.getByText('附加项目或用户说明',{exact:true}).click()
  await owner.getByLabel('在项目范围内查找 AGENTS.md 等说明文件').check()
  await button(owner,'预览材料').click()
  await owner.getByText('核对可用内容').waitFor()
  assert.equal(await owner.locator('.ownerItem').filter({hasText:'未读取'}).locator('strong').innerText(),
    '项目 / AGENTS.md（是链接）')
  await owner.getByLabel('项目 / CLAUDE.md',{exact:true}).waitFor()
  assert.doesNotMatch(await owner.innerText(),/LINKED_SENTINEL/)
  await checkGeometry(page,390,740,true)
  await shot(page,'linked-390')
  await button(owner,'确认授权').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#projectLabel').filter({hasText:'linked'}).waitFor()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
