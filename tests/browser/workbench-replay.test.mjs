// Local turns/fork, replay, error states, retries & providers/routes (split from workbench.test.mjs for #146).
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

test('D-28 / two real local turns, calls, inspection, receipts and a bounded fork survive restart',
  {timeout:125000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const seed=meetingSeed(0),sample=seed.scenarios[0]
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const target=join(sample.project,sample.target)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await checkGeometry(page,1360,820)
  const input=desk.locator('#input')
  const trace=page.locator('#tracePane')
  const tab=(name)=>trace.locator('#detailTabs').getByRole('tab',{name,exact:true})
  const evidence=trace.locator('#evidence'),detail=trace.locator('#detailBody')
  const records=desk.locator('#record')
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,false)
  await input.fill('@ru')
  await desk.locator('#suggestions [role=option]').filter({hasText:'rules.md'}).waitFor()
  await input.press('Tab')
  assert.equal(await input.inputValue(),'@'+sample.sources[0]+' ')
  await input.fill('已有草稿内容')
  await desk.locator('#add').click()
  await desk.locator('#menu').getByRole('menuitem',{name:'添加图片或文件…'}).waitFor()
  await desk.locator('#menu').getByRole('menuitem',{name:'使用技能或指令 (/)'}).waitFor()
  assert.equal(await input.inputValue(),'已有草稿内容')
  await page.keyboard.press('Escape')
  await input.fill('/file')
  await desk.locator('#suggestions [role=option][aria-selected=true]').filter({hasText:'/file'}).waitFor()
  await input.press('Enter')
  await page.locator('#panelTabs .rpTab[data-kind="files"] [role=tab][aria-selected="true"]').waitFor()
  await page.locator('#filesPane .rpFileTree [role=treeitem]').first().waitFor()
  await page.locator('#collapseProjectPanel').click()
  await input.fill('整理材料中的关键时间点')
  await input.press('Enter')
  await records.locator('[data-kind=answer]').waitFor()
  await records.locator('[data-rating=up]').first().click()
  await records.locator('[data-rating=up][aria-pressed=true]').waitFor()
  await select(page,sample,true)
  const content=await propose(page,seed.question)
  await button(owner,'批准写入').click()
  await records.locator('[data-kind=receipt]').waitFor()
  assert.deepEqual(readFileSync(target),Buffer.from(content))
  const digest=hash(readFileSync(target))
  const draft='未发送的下一项，请保留'
  await input.fill(draft)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await desk.locator('#jump button').first().click()
  await shot(page,'classic-two-turns')
  assert.equal(await desk.locator('#tabs, #chatTab, #traceTab').count(),0)
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  await desk.locator('.turnActions').last().locator('summary').click()
  await desk.locator('.turnActions .toolLink:visible').last().click()
  await page.locator('#panelTabs .rpTab[data-kind="trace"] [role=tab][aria-selected="true"]').waitFor()
  assert.equal(await desk.locator('#reading').isVisible(),true)
  await trace.locator('#inspect').waitFor()
  await shot(page,'classic-tool')
  await tab('参数').click()
  assert.match(await detail.innerText(),/target/)
  await tab('结果').click()
  assert.match(await detail.textContent(),new RegExp(digest))
  await tab('Schema').click()
  assert.match(await detail.innerText(),/propose_document/)
  const group=detail.locator('.jsonFields details').first()
  await group.locator('summary').first().press('Enter')
  assert.equal(await group.evaluate(el=>el.open),false)
  await group.locator('summary').first().press('Space')
  assert.equal(await group.evaluate(el=>el.open),true)
  await button(detail,'原文').click()
  const schema=JSON.parse(await detail.locator('pre').innerText())
  assert.equal(schema.function.name,'propose_document')
  await button(detail,'原文').click()
  assert.equal(await detail.locator('.jsonFields').isVisible(),true)
  await tab('计时').click()
  assert.match(await detail.innerText(),/总时长/)
  await tab('记录').click()
  assert.equal((await detail.innerText()).match(/提交文档/g).length,1)
  await trace.locator('#closeInspect').click()
  await evidence.locator('tr.toolRow').last().click()
  assert.equal(await trace.locator('#inspect').isVisible(),true)
  await trace.locator('#closeInspect').click()
  assert.equal(await evidence.locator('.turnStart').count(),2)
  assert.ok(await evidence.locator('tr.toolRow').count()>=2)
  const requestCount=await trace.locator('#blocks .assistant').count()
  assert.ok(requestCount>=2)
  await trace.locator('#calls').click()
  assert.equal(await evidence.locator('tr.toolRow').count(),0)
  await trace.locator('#calls').click()
  await trace.locator('#turns').click()
  assert.equal(await evidence.locator('tr.toolRow').count(),0)
  assert.equal(await evidence.locator('.turnStart').count(),2)
  await trace.locator('#turns').click()
  await trace.locator('#duration').click()
  await trace.locator('#duration[aria-pressed=true]').waitFor()
  await shot(page,'classic-trajectory')
  await trace.locator('#blocks .assistant').first().press('Enter')
  await tab('选项').click()
  assert.match(await detail.innerText(),/estimatedInput/)
  await tab('系统提示词').click()
  assert.ok((await detail.innerText()).length>20)
  await tab('用量').click()
  assert.match(await detail.innerText(),/字节/)
  assert.doesNotMatch(await detail.innerText(),/NaN|undefined|Infinity/)
  await tab('计时').click()
  assert.match(await detail.innerText(),/首段文本延迟/)
  await shot(page,'classic-request')
  const find=trace.locator('#searchTrace')
  await find.fill('read_material')
  assert.ok(await evidence.locator('mark').count()>=1)
  await find.press('Enter')
  assert.match(await trace.locator('#found').innerText(),/^1\//)
  await trace.locator('#nextHit').click()
  assert.match(await trace.locator('#found').innerText(),/^2\//)
  await trace.locator('#prevHit').click()
  await evidence.locator('.toolRow').first().press('Enter')
  await tab('Schema').click()
  assert.match(await detail.innerText(),/read_material/)
  await shot(page,'classic-search')
  await find.fill('NO_SUCH_EVENT_42')
  assert.equal(await evidence.locator('tr').count(),0)
  await find.press('Escape')
  assert.equal(await evidence.locator('.turnStart').count(),2)
  await checkGeometry(page,390,844,page.locator('#projectPanel'))
  await evidence.locator('tr.toolRow').first().press('Enter')
  await trace.locator('#inspect').waitFor()
  await checkGeometry(page,390,844,page.locator('#projectPanel'))
  await shot(page,'classic-inspect-390')
  await page.keyboard.press('Escape')
  await trace.locator('#inspect').waitFor({state:'hidden'})
  await checkGeometry(page,1360,820)
  await page.locator('#collapseProjectPanel').click()
  assert.equal(await input.inputValue(),draft)
  await openRightTab(page,'info')
  await page.locator('#panelTabs .rpTab[data-kind="info"] [role=tab][aria-selected="true"]').waitFor()
  const count=async key=>page.locator('#infoPane .rpPair').filter({hasText:key}).locator('span').last().innerText()
  assert.equal(await count('审批请求'),'2')
  assert.equal(await count('有文件改动的轮次'),'1')
  assert.equal(await count('模型请求'),String(requestCount))
  await shot(page,'classic-details')
  await openRightTab(page,'results')
  assert.match(await page.locator('#resultsPane').innerText(),new RegExp(digest))
  await button(page.locator('#resultsPane'),'查看回执').click()
  await records.locator('[data-kind=receipt] details[open]').waitFor()
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'反馈',exact:true}).click()
  await desk.locator('#organizer textarea').fill('仅保存在本机的反馈')
  await button(desk.locator('#organizer'),'保存反馈').click()
  await desk.locator('#toast').filter({hasText:'已保存'}).waitFor()
  await desk.locator('#more').click()
  await desk.getByRole('menuitem',{name:'下载会话日志'}).click()
  const download=page.waitForEvent('download')
  await button(owner,'下载 JSON').click()
  const log=JSON.parse(readFileSync(await (await download).path(),'utf8'))
  assert.equal(log.events.filter(e=>e.item.kind==='accepted').length,2)
  assert.equal(log.events.filter(e=>e.item.kind==='receipt').length,1)
  assert.equal(log.events.filter(e=>e.item.kind==='modelIntent').length,requestCount)
  assert.doesNotMatch(JSON.stringify(log),/未发送的下一项|NOT_SELECTED_/)
  await records.locator('.branch:visible').first().click()
  await desk.locator('#title').filter({hasText:'分支'}).waitFor()
  assert.equal(await input.inputValue(),'')
  assert.equal(await records.locator('[data-kind=accepted]').count(),1)
  assert.equal(await records.locator('[data-kind=receipt]').count(),0)
  await input.fill('@')
  const quote=desk.locator('#suggestions [role=option]').filter({hasText:'对话摘录'})
  await quote.first().click()
  await desk.locator('#organizer .excerpt summary').first().click()
  await button(desk.locator('#organizer'),'插入这段原文').first().click()
  assert.match(await input.inputValue(),/引用《.*》.*\n> /)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await page.locator('#projects .session').count(),0)
  await page.close()
  down()
  const fresh=await launch(),next=await openApp(fresh)
  await practice(next,true)
  await next.locator('#title').filter({hasText:'分支'}).waitFor()
  assert.match(await next.locator('#input').inputValue(),/引用/)
  assert.equal(await fresh.locator('#projectPanel').isVisible(),false)
  await openRightTab(fresh,'trace')
  assert.equal(await fresh.locator('#tracePane #evidence .turnStart').count(),1)
  assert.equal(hash(readFileSync(target)),digest)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  writeFileSync(join(output,'workbench-classic.json'),JSON.stringify({pass:true,tests:1,turns:2,requests:requestCount,
    receipts:1,externalRequests:0,observedAfterRestart:true,inheritedTurns:1,inheritedGrants:0}))
})

/* S-10. Feed a reversed delivery order to the installed renderer. This fixture
 * intercepts list and snapshot only. It is neither a provider nor a runner test. */

test('S-10 S-17 / ordinary conversation replay joins calls by identity and renders inert Markdown',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='c'.repeat(32),workspace='d'.repeat(32)
  const title='核对周三的发布安排'
  const sources=['release.md','review.md'].map((name,i)=>({id:String(i+1).repeat(32),name,digest:hash(name)}))
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,4,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:true,capacity:8000,estimatedInput:800,
    instruction:'根据用户选择的两份材料核对计划。',tools:['read_material']}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'replay',options});record('dispatch',task,step)}
  const settle=(task,step)=>record('settled',task,step,{code:'PROVIDER',timing:{elapsedMs:450,firstTextMs:150},
    usage:{input:120,output:60,reasoning:10,cacheRead:30,write5m:0,write1h:0}})
  const first='1/1/first',next='2/1/second',retry='1/1/retry',end='1/2/last'
  record('accepted','a',null,{text:'请把发布和复核时间整理成表格。',sources})
  request('a',first)
  settle('a',first)
  const keys=[first+'/0/read-0',first+'/1/read-1']
  for(const [i,key] of keys.entries())record('tool','a',key,{sources:[sources[i]],text:'读取 '+sources[i].name})
  for(const key of keys)record('toolStarted','a',key)
  for(const i of [1,0])record('toolResult','a',keys[i],{text:i?'复核人已确认':'发布表已确认',sources:[sources[i]]})
  request('a',next)
  settle('a',next)
  record('answer','a',next,{phase:'completed',text:[
    '### 周三的安排','','| 时间 | 阶段 |','| --- | --- |','| 14:00 | 起草 |','| 15:00 | 复核 |',
    '| 16:00 | 送审 |','','**还需确认** 谁负责最后审阅。','',
    '~~~','<span>只作为文本</span>','~~~'].join('\n').replaceAll('~~~',String.fromCharCode(96).repeat(3))})
  record('accepted','b',null,{text:'最晚几点开始复核？'})
  // Two attempts of one step. A missing usage report is neither free nor a new step.
  request('b',retry)
  record('attemptFailed','b',retry,{code:'SERVER',text:''})
  record('retry','b',retry,{code:'SERVER',text:'等待 0.5 秒后再试。'})
  request('b',end)
  settle('b',end)
  record('answer','b',end,{phase:'completed',text:'最晚在 **15:00** 开始复核，给送审留出一小时。'})
  const summary={session,title,workspace,project:'发布计划',seq:history.length,model:'replay',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy:false,readOnly:false,phase:'completed',hasTurns:true,external:true,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length}
  let unexpected=0
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary,history:history.slice(input.after)}})
    // The header badge reads the task board; it is not part of the replay and may fail quietly.
    if(operation==='taskBoard'&&input.action==='snapshot')return route.abort()
    unexpected++
    return route.abort()
  })
  const page=await launch(),desk=await openApp(page)
  await desk.locator('#record [data-kind=answer]').last().waitFor()
  await checkGeometry(page,1360,820)
  assert.equal(await desk.locator('#record table tr').count(),4)
  assert.equal(await desk.locator('#record .codebox pre').innerText(),'<span>只作为文本</span>')
  assert.equal(await desk.locator('#record .codebox pre span').count(),0)
  // D-40. Cindy-style context ring opens popover with usage, progress and compact button.
  await desk.locator('#contextRing').click()
  const ctx=desk.locator('#contextPanel:popover-open')
  await ctx.waitFor()
  assert.match(await ctx.innerText(),/540 tok.*1 次用量未报告.*25%/)
  assert.match(await ctx.innerText(),/2 轮 · 3 步.*200 tok/)
  await desk.locator('#record').click({position:{x:10,y:10}})
  await ctx.waitFor({state:'hidden'})
  await openRightTab(page,'info')
  const info=page.locator('#infoPane')
  const number=key=>info.locator('.rpPair').filter({hasText:key}).locator('span').last().innerText()
  assert.equal(await number('模型请求'),'4')
  assert.equal(await number('有文件改动的轮次'),'0')
  assert.equal(await number('已报告的输入'),'360 tok')
  assert.equal(await number('已报告的输出'),'180 tok')
  assert.equal(await number('缓存命中率'),'25%')
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#record [data-kind=answer]').first().scrollIntoViewIfNeeded()
  await shot(page,'classic-replay-chat')
  await desk.locator('.usageLink').first().click()
  const summaryBox=desk.locator('#organizer')
  assert.match(await summaryBox.innerText(),/360 tok/)
  assert.match(await summaryBox.innerText(),/180 tok/)
  assert.match(await summaryBox.innerText(),/60 tok/)
  assert.equal(await summaryBox.locator('.usageDetail').count(),2)
  await summaryBox.locator('.usageDetail').first().click()
  const trace=page.locator('#tracePane')
  assert.match(await trace.locator('#detailBody').innerText(),/120 tok/)
  assert.equal(await desk.locator('#reading').isVisible(),true)
  await trace.locator('#closeInspect').click()
  const tools=trace.locator('#evidence .toolRow')
  assert.equal(await tools.count(),2)
  const tab=name=>trace.locator('#detailTabs').getByRole('tab',{name,exact:true})
  for(const i of [0,1]){
    await tools.nth(i).press('Enter')
    await tab('结果').click()
    const body=await trace.locator('#detailBody').textContent()
    assert.ok(body.includes(i?'复核人已确认':'发布表已确认'))
    assert.ok(body.includes(sources[i].digest)&&!body.includes(sources[1-i].digest))
  }
  await shot(page,'classic-replay-call')
  await trace.locator('#closeInspect').click()
  await trace.locator('#blocks .assistant').nth(1).press('Enter')
  await tab('概述').click()
  await button(trace.locator('#detailBody'),'在对话中查看').click()
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  assert.equal(await desk.locator('#record [data-kind=answer]').first().evaluate(el=>el===document.activeElement),true)
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

/* R-3, R-12 / S-6, S-8, S-9. Verify attempt end records render cleanly in both conversation and trajectory. */

test('S-6 S-8 S-9 / stopped without text, not-started and unknown attempts render cleanly in chat and trace',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='e'.repeat(32),workspace='f'.repeat(32)
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,5,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:false,capacity:8000,estimatedInput:200,
    instruction:'只读回答。',tools:[]}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'practice',options});record('dispatch',task,step)}
  record('accepted','a',null,{text:'首帧前停止'})
  request('a','1/1/silent')
  record('stopping','a','1/1/silent',{phase:'stopping',code:'USER_STOP',text:'正在停止。'})
  record('attemptFailed','a','1/1/silent',{code:'CANCELLED',text:''})
  record('stopped','a','1/1/silent',{phase:'stopped',text:'已终止。'})
  record('accepted','b',null,{text:'流式后停止'})
  request('b','1/1/partial')
  record('stopping','b','1/1/partial',{phase:'stopping',code:'USER_STOP',text:'正在停止。'})
  record('attemptFailed','b','1/1/partial',{code:'CANCELLED',text:'已收到的半句'})
  record('stopped','b','1/1/partial',{phase:'stopped',text:'已终止。'})
  record('accepted','c',null,{text:'发出前失败'})
  request('c','1/1/refuse')
  record('modelInterrupted','c','1/1/refuse',{code:'MODEL_NOT_STARTED',text:''})
  record('failed','c','1/1/refuse',{phase:'failed',code:'INTERRUPTED',text:'执行中断。'})
  record('accepted','d',null,{text:'发出后断开'})
  request('d','1/1/fault')
  record('modelInterrupted','d','1/1/fault',{code:'MODEL_OUTCOME_UNKNOWN',text:'断前片段'})
  record('failed','d','1/1/fault',{phase:'failed',code:'INTERRUPTED',text:'执行中断。'})
  record('accepted','e',null,{text:'服务拒绝'})
  request('e','1/1/rejected')
  record('attemptFailed','e','1/1/rejected',{code:'MODEL_ERROR',text:''})
  record('failed','e','1/1/rejected',{phase:'failed',code:'MODEL_ERROR',text:'执行中断。'})
  const summary={session,title:'请求收尾回放',workspace,project:'测试项目',seq:history.length,model:'practice',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy:false,readOnly:false,phase:'failed',hasTurns:true,external:false,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length}
  let unexpected=0
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary,history:history.slice(input.after)}})
    // The header badge reads the task board; it is not part of the replay and may fail quietly.
    if(operation==='taskBoard'&&input.action==='snapshot')return route.abort()
    unexpected++
    return route.abort()
  })
  const page=await launch(),desk=await openApp(page)
  await desk.locator('#record [data-kind=failed]').last().waitFor()
  // Text already received stays in view; empty CANCELLED stays silent. A refused request without a retry is explained once.
  assert.equal(await desk.locator('#record [data-kind=attemptFailed]').count(),2)
  assert.equal(await desk.locator('#record [data-kind=attemptFailed]:visible').count(),1)
  assert.equal(await desk.locator('#record pre:visible').filter({hasText:'模型服务拒绝了这次请求'}).count(),1)
  assert.ok((await desk.locator('#record [data-kind=attemptFailed]').first().innerText()).includes('已收到的半句'))
  assert.ok((await desk.locator('#record [data-kind=attemptFailed]').last().innerText()).includes('模型服务拒绝了这次请求'))
  const transcript=await desk.locator('#record').innerText()
  assert.ok(!transcript.includes('无法确认结果'))
  assert.ok(transcript.includes('执行已中断。'))
  await openRightTab(page,'trace')
  const trace=page.locator('#tracePane')
  const bars=trace.locator('#blocks .assistant')
  assert.equal(await bars.count(),5)
  const expected=[
    ['已停止','已停止本次请求。'],
    ['已停止','已停止本次请求。'],
    ['尚未发送','请求尚未发送。'],
    ['结果未知','请求已发出，结果未知。'],
    ['','模型服务拒绝了这次请求'],
  ]
  for(const [i,[phase,reason]] of expected.entries()){
    await bars.nth(i).click()
    const detail=await trace.locator('#detailBody').innerText()
    assert.ok(detail.includes(phase),`bar ${i} missing phase ${phase}: ${detail}`)
    assert.ok(detail.includes(reason),`bar ${i} missing reason ${reason}: ${detail}`)
  }
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

/* R-9 / S-14. The history grows between polls, as it does while a provider is unreachable. */

test('S-14 / retries stay on one closed line that updates in place and replays the same way',
  {timeout:65000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='a'.repeat(32),workspace='b'.repeat(32)
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2026,11,1,6,0,0,history.length*100)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'回放模型',external:true,capacity:8000,estimatedInput:200,instruction:'只读回答。',tools:[]}
  const request=(task,step)=>{record('modelIntent',task,step,{model:'replay',options});record('dispatch',task,step)}
  const refuse=(task,step,text='')=>{request(task,step);record('attemptFailed',task,step,{code:'TRANSPORT',text})}
  const wait=(task,step,code='TRANSPORT')=>record('retry',task,step,{code,text:'等待 '+step.split('/')[1]+' 秒后再试。'})
  const settle=(task,step)=>record('settled',task,step,{code:'PROVIDER',timing:{elapsedMs:450},usage:{input:120,output:60}})
  let busy=true,unexpected=0
  const summary=()=>({session,title:'重试回放',workspace,project:'测试项目',seq:history.length,model:'replay',label:'回放模型',
    draft:'',draftVersion:0,available:[],busy,readOnly:false,phase:busy?'running':'failed',hasTurns:true,external:true,
    updated:new Date().toISOString(),sources:[],unresolved:[],through:history.length})
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary()]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary(),history:history.slice(input.after)}})
    // The header badge reads the task board; it is not part of the replay and may fail quietly.
    if(operation==='taskBoard'&&input.action==='snapshot')return route.abort()
    unexpected++
    return route.abort()
  })
  record('accepted','a',null,{text:'你好'})
  refuse('a','1/1/x');wait('a','1/1/x')
  const page=await launch(),desk=await openApp(page)
  const folds=desk.locator('#record .retries'),line=folds.locator('summary'),pre=desk.locator('#record pre:visible')
  await line.filter({hasText:'连不上模型服务，正在重试（第 1 次）'}).waitFor()
  const height=(await folds.first().boundingBox()).height,quiet=await pre.count()
  for(const n of [2,3,4]){refuse('a',`1/${n}/x`);wait('a',`1/${n}/x`)}
  await line.filter({hasText:'正在重试（第 4 次）'}).waitFor()
  assert.equal(await folds.count(),1)
  assert.equal((await folds.first().boundingBox()).height,height,'More attempts must not take more room')
  assert.equal(await pre.count(),quiet)
  await shot(page,'retries-running')

  // Opened by hand, it stays open while attempts keep arriving.
  await line.click()
  assert.equal(await folds.locator('[data-kind=attemptFailed]:visible').count(),4)
  refuse('a','1/5/x');wait('a','1/5/x')
  await line.filter({hasText:'正在重试（第 5 次）'}).waitFor()
  assert.equal(await folds.first().evaluate(el=>el.open),true)
  await line.click()

  // The step got its reply and went on to a tool. Nothing is being retried any more.
  request('a','1/6/x');settle('a','1/6/x')
  await line.filter({hasText:/^已重试 5 次$/}).waitFor()
  record('answer','a','1/6/x',{phase:'completed',text:'你好，有什么可以帮你？'})

  // A cut-off reply is kept in view until the next attempt replaces it; the end states its reason once.
  record('accepted','b',null,{text:'再试一次'})
  refuse('b','1/1/y','只收到半句')
  await pre.filter({hasText:'只收到半句'}).waitFor()
  wait('b','1/1/y')
  await folds.nth(1).locator('summary').filter({hasText:'正在重试（第 1 次）'}).waitFor()
  assert.equal(await pre.filter({hasText:'只收到半句'}).count(),0)
  refuse('b','1/2/y')
  record('failed','b','1/2/y',{phase:'failed',code:'TRANSPORT',text:'执行中断。'})
  busy=false
  await desk.locator('#record [data-kind=failed]').waitFor()
  const look=async()=>({lines:await line.allInnerTexts(),open:await folds.evaluateAll(all=>all.map(x=>x.open)),
    causes:await pre.filter({hasText:'连不上模型服务'}).count()})
  const live=await look()
  assert.deepEqual(live,{lines:['已重试 5 次','已重试 1 次'],open:[false,false],causes:1})
  await shot(page,'retries-ended')

  // A cold start reads the same record. The trace still has one bar per request.
  await page.reload()
  const again=await openApp(page)
  await again.locator('#record [data-kind=failed]').waitFor()
  assert.deepEqual(await look(),live)
  await openRightTab(page,'trace')
  assert.equal(await page.locator('#tracePane #blocks .assistant').count(),8)
  assert.equal(unexpected,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('D-35 S-37 / configure providers, build a route, choose beside the composer and switch on failure',
  {timeout:90000},async t=>{
  const asked=[]
  const fake=createServer((req,res)=>{
    if(req.url==='/v1/models'){
      res.writeHead(200,{'content-type':'application/json'})
      res.end(JSON.stringify({data:Array.from({length:10},(_,i)=>({id:`local-model-${String(i+1).padStart(2,'0')}`}))}))
      return
    }
    let text=''
    req.setEncoding('utf8')
    req.on('data',d=>{text+=d}).on('end',()=>{
      const {model}=JSON.parse(text)
      asked.push(model)
      if(model==='local-model-01'){res.writeHead(429,{'content-type':'application/json'});res.end('{}');return}
      res.writeHead(200,{'content-type':'text/event-stream'})
      const send=o=>res.write('data: '+JSON.stringify({id:'x',model,...o})+'\n\n')
      send({choices:[{index:0,delta:{role:'assistant',content:'回复来自 '+model}}]})
      send({choices:[{index:0,delta:{},finish_reason:'stop'}]})
      send({choices:[],usage:{prompt_tokens:40,completion_tokens:6,total_tokens:46}})
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve=>fake.listen(0,'127.0.0.1',resolve))
  t.after(()=>new Promise(resolve=>fake.close(resolve)))
  const baseUrl=`http://127.0.0.1:${fake.address().port}/v1`

  const {launch,errors,outside}=await entry(t)
  const page=await launch()
  const desk=await openApp(page), view=centre(page)
  const natives=()=>page.evaluate(()=>[...document.querySelectorAll('select,input')]
    .filter(e=>e.matches('select')||!['text','password','file'].includes(e.type)).length)
  const settled=()=>page.locator('#settingsPage:not([hidden]) .modelCentre.embedded:not([aria-busy]), dialog.modelCentre[open]:not([aria-busy])').waitFor()

  await checkGeometry(page,1024,768)
  // The centre opens from the empty picker. A local service needs no key, and its list is read at once.
  await desk.locator('#model').click()
  await button(models(page),'添加模型提供方').click()
  await button(view,'添加提供方').first().click()
  await sheet(page).getByLabel('搜索提供方').fill('LM Studio')
  await sheet(page).locator('.mcChoice').click()
  await sheet(page).getByLabel('服务地址').fill(baseUrl)
  await button(sheet(page),'添加').click()
  await view.getByText('服务还提供 10 个').waitFor()
  await view.getByLabel('搜索模型').fill('local-model-0')
  for(const n of ['01','02']){
    const toggle=view.getByRole('switch',{name:'在选择器里显示 local-model-'+n})
    assert.equal(await toggle.getAttribute('aria-checked'),'false')
    await toggle.click()
    await settled()
  }
  assert.match(await view.innerText(),/已显示 2 \/ 2/)

  // D-66. Visibility and admission are separate: disabling moves the row out of the visible list,
  // toggling another model's visibility preserves its visibility override, and one click re-enables it.
  const first=view.locator('.mcModel',{hasText:'local-model-01'})
  await button(first,'停用模型 local-model-01').click()
  await page.getByRole('menuitem',{name:'停用此模型'}).click()
  await view.getByText('已停用 1',{exact:true}).waitFor()
  assert.equal(await first.getByRole('switch').count(),0)
  const secondToggle=view.getByRole('switch',{name:'在选择器里显示 local-model-02'})
  await secondToggle.click()
  await settled()
  await secondToggle.click()
  await settled()
  await button(first,'启用模型 local-model-01').click()
  const restored=first.getByRole('switch',{name:'在选择器里显示 local-model-01'})
  await restored.waitFor()
  assert.equal(await restored.getAttribute('aria-checked'),'true')

  // A custom provider, its advanced settings and its retry budget (R-9).
  await button(view,'添加提供方').click()
  await button(sheet(page),'没找到？添加自定义').click()
  await sheet(page).getByLabel('显示名称').fill('本地思考')
  await sheet(page).getByLabel('服务地址').fill(baseUrl)
  await button(sheet(page),'添加').click()
  await view.getByRole('heading',{name:'本地思考'}).waitFor()
  await button(view,'编辑连接').click()
  await button(sheet(page),'高级设置（JSON）').click()
  await sheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind:'openai-compatible',api:'openai-completions',baseURL:baseUrl,displayName:'本地思考',
    models:[{id:'think-1',name:'Think One',contextWindow:131072,maxTokens:16384,
      reasoningEfforts:['off','low','high'],defaultReasoningEffort:'high'}]
  }))
  await button(sheet(page),'保存').click()
  await view.getByRole('switch',{name:'在选择器里显示 Think One'}).waitFor()
  await button(view,'编辑连接').click()
  await pick(page,sheet(page),'自动重试','最多 2 次')
  await button(sheet(page),'保存').click()
  await sheet(page).waitFor({state:'hidden'})
  await button(view,'编辑连接').click()
  assert.equal(await sheet(page).getByRole('combobox',{name:/^自动重试：/}).innerText(),'最多 2 次')
  assert.equal(await natives(),0)
  await page.keyboard.press('Escape')
  await checkGeometry(page,1120,760,view)
  await shot(page,'providers-1120')
  await checkGeometry(page,390,740,view)
  await shot(page,'providers-390')
  await checkGeometry(page,1120,760,view)

  // R-21. A route in strict order: the preview names the first source without sending anything.
  await view.locator('.mcRailTop button').click()
  await button(view,'新建路由').click()
  await view.getByLabel('路由名称').fill('日常任务')
  await view.getByLabel('路由名称').press('Enter')
  for(const n of ['01','02']){
    await settled()
    await pick(page,view,'添加模型','local-model-'+n)
    await view.locator('.mcCandidate').filter({hasText:'local-model-'+n}).waitFor()
  }
  await pick(page,view,'选法','按顺序用')
  await settled()
  await button(view,'看看会选谁').click()
  await view.locator('.mcRow.picked').filter({hasText:'local-model-01'}).waitFor()
  assert.deepEqual(asked,[])
  await view.locator('.mcPane').evaluate(e=>{e.scrollTop=0})
  await checkGeometry(page,390,740,view)
  await shot(page,'route-390')
  await checkGeometry(page,1120,760,view)
  await shot(page,'route-1120')
  await page.locator('#settingsBack').click()
  await view.waitFor({state:'hidden'})

  // S-37. Choosing is one click. The refused source is replaced, and the conversation says so.
  await desk.locator('#model').click()
  await models(page).locator('.mpRow').first().waitFor()
  await shot(page,'model-select-1120')
  await choose(page,'日常任务')
  await models(page).waitFor({state:'hidden'})
  await desk.locator('#label').filter({hasText:'日常任务'}).waitFor()
  await desk.locator('#input').fill('说一句话')
  await desk.locator('#send').click()
  await desk.locator('[data-kind=answer]').filter({hasText:'回复来自 local-model-02'}).waitFor()
  assert.deepEqual(asked,['local-model-01','local-model-02'])
  await desk.getByText(/local-model-01.*改用 local-model-02/).waitFor()
  // S-37 / R-21: The trajectory right-sidebar tab also records the automatic source switch.
  await openRightTab(page,'trace')
  await page.locator('#tracePane').getByText(/local-model-01.*改用 local-model-02/).waitFor()
  await page.locator('#collapseProjectPanel').click()

  // Each conversation keeps its own model. The last choice and its effort start the next one.
  await desk.locator('#model').click()
  await models(page).getByLabel('搜索模型').fill('think')
  await choose(page,'Think One')
  await models(page).waitFor({state:'hidden'})
  await desk.locator('#model').click()
  await pick(page,models(page),'推理强度','低')
  await page.locator('dialog.modelPicker[open]:not([aria-busy])').waitFor()
  await clickBackdrop(page,models(page))
  await desk.locator('#effort').filter({hasText:'低'}).waitFor()
  await page.locator('#newSession').click()
  await desk.locator('#effort').filter({hasText:'低'}).waitFor()
  assert.equal(await desk.locator('#label').innerText(),'Think One')
  assert.deepEqual(asked.length,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// S-11, S-12 (#309, #311). The signed workbench and real Host send exactly two requests to a local fixture.
test('S-11 S-12 / context ring mirrors admission and the trace shows host time without editing the question',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page),model=await loopbackModel(t)
  const input='今天处理哪些工作？'
  await model.connect(page)
  await say(page,input)
  const ring=desk.locator('#contextRing'),panel=desk.locator('#contextPanel:popover-open')
  await desk.locator('#contextPct').filter({hasText:/约/}).waitFor()
  await ring.click()
  await panel.getByText('本地估算',{exact:true}).waitFor()
  await shot(page,'input-estimate')
  await page.keyboard.press('Escape')
  await panel.waitFor({state:'hidden'})
  await say(page,'接着核对日期。')
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.equal(model.bodies.length,2)
  const sent=model.bodies[0].messages
  assert.match(sent.at(-2).content,/longe-runtime/)
  assert.doesNotMatch(sent.at(-2).content,/bash|arm64|x64/)
  assert.ok(sent.at(-1).content.endsWith(input))
  assert.deepEqual(model.bodies[1].messages.slice(0,sent.length),sent)
  assert.doesNotMatch(await ring.innerText(),/约/)
  await ring.click()
  await panel.getByText('提供方用量与新增估算',{exact:true}).waitFor()
  const parts=panel.getByRole('group',{name:'上下文构成'})
  for(const label of ['固定前缀','历史','工具输出','附件','新增内容'])await parts.getByText(label,{exact:true}).waitFor()
  const expected=await desk.locator('body').evaluate(()=>{
    const event=events.findLast(e=>e.item.kind==='modelIntent').item.options
    return {used:event.estimatedInput,limit:event.effectiveMaxInput,output:event.effectiveMaxTokens}
  })
  assert.equal(expected.limit,Math.min(Math.floor(131072*0.9),131072-16384))
  assert.equal(expected.output,model.bodies[1].max_tokens)
  assert.ok((await panel.innerText()).includes(expected.output.toLocaleString()+' token'))
  assert.ok((await panel.innerText()).includes(expected.used.toLocaleString()+' / '+expected.limit.toLocaleString()))
  assert.equal((await parts.innerText()).replaceAll(',','').match(/\d+/g).map(Number).reduce((a,b)=>a+b),expected.used)
  for(const [w,h,dark] of [[1024,768,false],[702,587,true]]){
    await setTheme(page,dark)
    await checkGeometry(page,w,h)
    if(!await panel.isVisible())await ring.click()
    await panel.waitFor()
    assert.ok(await panel.evaluate(p=>p.scrollWidth-p.clientWidth<=2 && p.getBoundingClientRect().bottom<=innerHeight))
    await shot(page,'input-parts-'+w)
  }
  await page.keyboard.press('Escape')
  await openRightTab(page,'trace')
  await page.locator('#tracePane #evidence').getByText(/运行时上下文/).first().waitFor()
  await shot(page,'input-clock')
  assert.equal(model.bodies.length,2)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// D-142 (#459): Trajectory moves to Host right sidebar (longe.panel.trace), default hidden,
// works in unbound pure-chat sessions, opens from turn-check card, links scroll to chat,
// preserves D-112 provider request/trace IDs and zero extra model requests, and fits 1024x768 & 702x587.
test('D-142 #459 / trajectory right-sidebar panel side-by-side linking, turn-check entry, D-112 IDs & compact window',
  {timeout:90000},async t=>{
  const {launch,context,errors,outside}=await entry(t)
  const session='a'.repeat(32)
  const history=[]
  const record=(kind,task,step,data={})=>history.push({seq:history.length+1,
    time:new Date(Date.UTC(2027,0,2,7,0,0,history.length*120)),item:{kind,task,step,...data}})
  const options={stage:'answer',label:'DeepSeek',external:true,capacity:64000,estimatedInput:900,
    instruction:'你是工作台助手。',tools:['read_file']}
  record('accepted','t1',null,{text:'第一轮：检查配置说明。'})
  record('modelIntent','t1','1/1/r1',{model:'deepseek/deepseek-v4',options})
  record('dispatch','t1','1/1/r1')
  record('settled','t1','1/1/r1',{code:'PROVIDER',timing:{elapsedMs:320,firstTextMs:90},
    usage:{input:150,output:40,reasoning:0,cacheRead:20,write5m:0,write1h:0},
    providerRequestId:'req-459-alpha',providerTraceId:'trace-459-beta'})
  record('tool','t1','1/1/r1/0/read',{code:'read_file',text:'读取 README.md'})
  record('toolStarted','t1','1/1/r1/0/read')
  record('toolResult','t1','1/1/r1/0/read',{text:'已读取 12 行'})
  record('modelIntent','t1','2/1/r2',{model:'deepseek/deepseek-v4',options})
  record('dispatch','t1','2/1/r2')
  record('settled','t1','2/1/r2',{code:'PROVIDER',timing:{elapsedMs:280,firstTextMs:80},
    usage:{input:210,output:55,reasoning:0,cacheRead:30,write5m:0,write1h:0}})
  record('answer','t1','2/1/r2',{phase:'completed',text:'第一轮回答：配置说明已核对完成。'})
  const t1End=history.length
  record('accepted','t2',null,{text:'第二轮：补充说明。'})
  record('modelIntent','t2','1/1/r3',{model:'deepseek/deepseek-v4',options})
  record('dispatch','t2','1/1/r3')
  record('settled','t2','1/1/r3',{code:'PROVIDER',timing:{elapsedMs:240,firstTextMs:70},
    usage:{input:260,output:48,reasoning:0,cacheRead:40,write5m:0,write1h:0}})
  record('steerAccepted','t2',null,{request:'steer-459',text:'补一句：注意日期。'})
  const steerSeq=history.length
  record('answer','t2','1/1/r3',{phase:'completed',text:'第二轮回答：补充说明已写明。'})
  // Unbound pure-chat session (workspace empty, bound false) with a turnCheck card.
  const summary={
    session,title:'纯对话轨迹验收',workspace:'',bound:false,folder:false,project:'',
    seq:history.length,through:history.length,model:'deepseek/deepseek-v4',label:'DeepSeek',
    draft:'',draftVersion:0,available:[],busy:false,readOnly:false,phase:'completed',
    hasTurns:true,external:true,authorized:true,updated:new Date().toISOString(),
    sources:[],unresolved:[],
    turnChecks:[{
      task:'t1',turnNumber:1,acceptedSeq:1,boundarySeq:t1End,
      changeLabel:'只读 1 次',statusKind:'clean',statusTone:'neutral',statusLabel:'',
      files:[],commands:[],failedTools:[],deniedActions:[],
      outOfScopeHitCount:0,unregisteredWriteCount:0,incompleteTodoCount:0
    }]
  }
  let unexpected=0
  await context.route('**/api/service',route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='list')return route.fulfill({json:{sessions:[summary]}})
    if(operation==='snapshot'&&input.session===session)
      return route.fulfill({json:{...summary,history:history.slice(input.after)}})
    if(operation==='taskBoard'&&input.action==='snapshot')return route.abort()
    unexpected++
    return route.abort()
  })
  const page=await launch(),desk=await openApp(page)
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()

  // 1. No top #tabs / #chatTab / #traceTab; conversation visible and trace hidden by default.
  assert.equal(await desk.locator('#tabs, #chatTab, #traceTab').count(),0)
  assert.equal(await desk.locator('#reading').isVisible(),true)
  assert.equal(await page.locator('#projectPanel').isVisible(),false)

  // 2. Unbound pure-chat session can open right sidebar empty state and click 「轨迹」.
  await checkGeometry(page,1024,768)
  await page.locator('#openProjectPanel').click()
  await page.locator('#projectPanel').waitFor()
  await page.locator('.rpEmptyRow[data-empty-kind="trace"]').click()
  const trace=page.locator('#tracePane')
  await trace.locator('#evidence .turnStart').first().waitFor()
  assert.equal(await desk.locator('#reading').isVisible(),true)
  await checkGeometry(page,1024,768)
  await checkGeometry(page,1024,768,page.locator('#projectPanel'))

  // 3. D-112 providerRequestId & providerTraceId searchable & copyable with zero model calls.
  await trace.locator('#searchTrace').fill('req-459-alpha')
  await trace.locator('#found').filter({hasText:'1'}).waitFor()
  await trace.locator('#evidence tr').first().click()
  await trace.locator('#detailBody').getByText('req-459-alpha').waitFor()
  await trace.locator('#detailBody').getByText('trace-459-beta').waitFor()
  await trace.locator('#detailBody button[aria-label="复制提供方请求号"]').click()
  await trace.locator('#searchTrace').press('Escape')
  await trace.locator('#inspect').waitFor({state:'hidden'})

  // 4. Side-by-side click on a trace row links/highlights corresponding conversation message without hiding chat.
  await trace.locator('#evidence tr.turnStart').first().click()
  await desk.locator('#record article.traceLinked').waitFor()
  assert.equal(await desk.locator('#reading').isVisible(),true)
  await shot(page,'trace-459-1024-light')
  await setTheme(page,true)
  await shot(page,'trace-459-1024-dark')
  await setTheme(page,false)

  // 4b. A record links to its own message when the transcript shows one, otherwise to the question of its turn.
  await trace.locator(`#evidence tr[data-key="user-${steerSeq}"]`).click()
  await desk.locator(`#event-${steerSeq}.traceLinked`).waitFor()
  await trace.locator('#evidence tr').filter({hasText:'read_file'}).first().click()
  await desk.locator('#event-1.traceLinked').waitFor()

  // 4c. More records arrive for the running task. The open detail keeps its nodes, so nothing the reader opened is lost.
  await trace.locator('#detailTabs [role=tab]').last().click()
  const tab=await trace.locator('#detailTabs [aria-selected=true]').textContent()
  await trace.locator('#detailBody').evaluate(el=>{el.firstElementChild.dataset.kept='yes'})
  const before=await trace.locator('#evidence tr').count()
  record('accepted','t3',null,{text:'第三轮：继续。'})
  summary.seq=summary.through=history.length
  await desk.locator('body').evaluate(()=>window.fresh())
  await trace.locator('#evidence tr').nth(before).waitFor()
  assert.equal(await trace.locator('#detailBody [data-kept=yes]').count(),1)
  assert.equal(await trace.locator('#detailTabs [aria-selected=true]').textContent(),tab)

  // 5. Collapse right sidebar restores single-column conversation; turnCheck card「查看轨迹」reopens & locates turn.
  await page.locator('#collapseProjectPanel').click()
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  assert.equal(await desk.locator('#reading').isVisible(),true)
  const tcCard=desk.locator('#record .turnCheck').first()
  await tcCard.locator('.tcLink').filter({hasText:'查看轨迹'}).click()
  await page.locator('#panelTabs .rpTab[data-kind="trace"] [role=tab][aria-selected="true"]').waitFor()
  await trace.locator('#inspect').waitFor()
  assert.equal(await desk.locator('#reading').isVisible(),true)

  // 6. Compact 702x587 window (side-by-side + maximize) & narrow 560x587 overlay mode, zero overflow, collapse cleanly.
  await checkGeometry(page,702,587,page.locator('#projectPanel'))
  await checkGeometry(page,702,587)
  await shot(page,'trace-459-702-compact')
  await page.locator('#maximizeProjectPanel').click()
  await page.locator('#projectPanel.maximized').waitFor()
  await checkGeometry(page,702,587,page.locator('#projectPanel'))
  await shot(page,'trace-459-702-maximized')
  await page.locator('#maximizeProjectPanel').click()
  await page.locator('#projectPanel:not(.maximized)').waitFor()
  await checkGeometry(page,560,587,page.locator('#projectPanel'))
  assert.equal(await page.locator('#layout.rpOverlay').count(),1)
  await page.locator('#collapseProjectPanel').click()
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  assert.equal(await desk.locator('#reading').isVisible(),true)
  assert.equal(unexpected,0)

  // 7. In the side pane the Host sidebar is out of reach, so the workbench opens its own drawer and takes focus back.
  await checkGeometry(page,1440,900)
  if(await page.locator('#deskband').getAttribute('data-open')==='false')await page.locator('#deskToggle').press('Enter')
  await page.locator('#deskTop').getByRole('button',{name:'打开日历',exact:true}).click()
  await page.locator('#opened .place.selected').filter({hasText:'日历'}).waitFor()
  await page.locator('#toggleSide').click()
  const choice=page.locator('.uiPopup [role=menuitem]').filter({hasText:appName})
  await choice.click()
  const side=page.frameLocator('#surface .appPane[data-slot="side"]:not([hidden]) iframe')
  const link=side.locator('#record .turnCheck .tcLink').filter({hasText:'查看轨迹'}).first()
  await link.click()
  await side.locator('#trace').waitFor()
  await side.locator('#evidence .turnStart').first().waitFor()
  assert.equal(await page.locator('#projectPanel').isVisible(),false)
  await shot(page,'trace-459-side-pane')
  await side.locator('#closeTraceDrawer').click()
  await side.locator('#trace').waitFor({state:'hidden'})
  // Moved back to the main pane with the drawer open, the sidebar takes over at the same record.
  await link.click()
  await side.locator('#inspect').waitFor()
  await page.locator('#promote').click()
  await page.locator('#tracePane #inspect').waitFor()
  await page.locator('#tracePane #detailBody').getByText('req-459-alpha').waitFor()
  assert.equal(await desk.locator('#trace').isVisible(),false)
  await page.locator('#collapseProjectPanel').click()
  await desk.locator('#record .turnCheck .tcLink').filter({hasText:'查看轨迹'}).first().click()
  await page.locator('#tracePane #inspect').waitFor()

  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
