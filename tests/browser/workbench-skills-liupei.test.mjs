// Skills, skill library & Liupei Agent scenarios (split from workbench.test.mjs for #146).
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
import { until } from './apps-harness.mjs'
import { weekly } from '../../tools/lg/skills.mjs'

// M3 S-20/S-21, D-40. New-session skills recommendations + / grouped palette + one-shot chip.
test('S-20 S-21 / a skill belongs to one submission even if its reply is lost',
  {timeout:90000},async t=>{
  const {launch,down,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const rows=desk.locator('#skillSuggestions .skillRow'),chip=desk.locator('#skillChip')
  const input=desk.locator('#input')
  await rows.first().waitFor()
  assert.equal(await rows.count(),3)
  // D-48. Each skill says what to type, and leaving it restores the ordinary hint.
  const ordinary=await input.getAttribute('placeholder')
  for(const [label,hint] of [['定需求','说一句想要什么'],['挑漏洞','贴上方案'],['做验收','说要验收哪件事']]){
    await rows.filter({hasText:label}).click()
    await chip.filter({hasText:label}).waitFor()
    assert.ok((await input.getAttribute('placeholder')).startsWith(hint))
  }
  await button(desk,'改回普通对话').click()
  await chip.waitFor({state:'hidden'})
  assert.equal(await input.getAttribute('placeholder'),ordinary)
  await rows.filter({hasText:'定需求'}).click()
  await chip.filter({hasText:'定需求'}).waitFor()
  assert.equal(await rows.filter({hasText:'定需求'}).getAttribute('aria-pressed'),'true')
  assert.equal(await page.locator('#projects .session').count(),0)
  await shot(page,'skill-blank')
  await practice(desk,false,true)
  await chip.waitFor({state:'hidden'})
  assert.equal(await desk.locator('#skillSuggestions').isVisible(),false)
  await checkGeometry(page,390,760)
  const draft='上一场十点结束，按最小间隔给我验收样例。'
  await input.fill('/挑漏洞')
  await desk.locator('#suggestions .suggestHead').filter({hasText:'技能'}).waitFor()
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'挑漏洞'}).waitFor()
  await button(desk,'改回普通对话').click()
  await chip.waitFor({state:'hidden'})
  await input.fill('/做验收')
  await desk.locator('#suggestions [role=option]').filter({hasText:'做验收'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'做验收'}).waitFor()
  await input.fill(draft)
  assert.equal(await input.inputValue(),draft)
  await checkGeometry(page,390,760)
  await shot(page,'skill-narrow')
  const submissions=[]
  // R-13. An optimistic bubble is also data-kind=accepted. Only a journalled bubble
  // with a task id proves that the host has actually accepted this submission.
  const committed=desk.locator('#record [data-kind=accepted][data-task]:not([data-delivery-state])')
  await page.route('**/api/service',async route=>{
    const {operation,input}=route.request().postDataJSON()
    if(operation==='submit'){
      submissions.push(input.skill?.id??null)
      if(submissions.length===1){
        const response=await route.fetch()
        assert.equal(response.status(),200)
        return route.abort('failed')
      }
    }
    await route.fallback()
  })
  await desk.locator('#send').click()
  await button(desk,'核对原请求').click()
  await desk.locator('#record .skillNote').filter({hasText:'做验收 0.2.0'}).waitFor()
  await desk.locator('[data-kind=answer]').filter({hasText:'没有调用模型'}).waitFor()
  assert.match(await desk.locator('#record .skillNote').innerText(),/未使用教程/)
  await shot(page,'skill-recovered')
  const showing=await chip.isVisible()
  // R-13. An answer can be painted before the prior send has finished. Wait for both the
  // terminal status and the unlocked composer before pressing Enter on each successive turn.
  const sendNext=async text=>{
    await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
    await desk.locator('#model:enabled').waitFor()
    await input.fill(text)
    await desk.locator('#send:enabled').waitFor()
    await input.press('Enter')
  }
  await sendNext('只排两版会议卡，看看哪版更容易读。')
  await committed.nth(1).waitFor()
  assert.deepEqual(submissions,['longe-verify-result',null])
  assert.equal(showing,false)
  assert.equal(await desk.locator('#record .skillNote').count(),1)
  await desk.locator('[data-kind=answer]').nth(1).waitFor()
  await sendNext('为什么关窗后还在跑？')
  await committed.nth(2).waitFor()
  await desk.locator('[data-kind=answer]').nth(2).waitFor()
  await desk.locator('#model:enabled').waitFor()
  assert.equal(await desk.locator('#record .skillNote').count(),1)
  await input.fill('/挑漏洞')
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await input.press('Enter')
  await chip.filter({hasText:'挑漏洞'}).waitFor()
  await input.fill('请挑出这条规则的漏洞。')
  await desk.locator('#send:enabled').waitFor()
  const lastSend=await hold(page,'service',call=>call.operation==='submit'&&call.input.skill?.id==='longe-find-holes')
  try {
    await input.press('Enter')
    await desk.locator('#record [data-delivery-state=pending]').filter({hasText:'请挑出这条规则的漏洞。'}).waitFor()
    assert.equal(await committed.count(),3)
    assert.equal(await chip.isVisible(),true)
  } finally {lastSend.release()}
  await committed.nth(3).waitFor()
  await chip.waitFor({state:'hidden'})
  assert.equal(await chip.isVisible(),false)
  assert.deepEqual(submissions,['longe-verify-result',null,null,'longe-find-holes'])
  await desk.locator('[data-kind=answer]').nth(3).waitFor()
  const notes=await desk.locator('#record .skillNote').allTextContents()
  assert.equal(notes.length,2)
  await page.close()
  down()
  const reopened=await openApp(await launch())
  await practice(reopened,true)
  await reopened.locator('[data-kind=answer]').nth(3).waitFor()
  assert.deepEqual(await reopened.locator('#record .skillNote').allTextContents(),notes)
  assert.equal(await reopened.locator('#record [data-kind=accepted]').count(),4)
  assert.equal(await reopened.locator('#skillChip').isVisible(),false)
  assert.deepEqual([...errors,...outside],[])
})

// R-13. Selecting a skill inside an offline exercise cannot start a plan.
test('S-21 / an offline skill stays read-only even with an authorized document target',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=meetingSeed(0),sample=seed.scenarios[0]
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const target=join(sample.project,sample.target)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  await practice(desk)
  await openHostView(desk,'editor')
  await button(owner,'安装文档编辑').click()
  await button(owner,'启用文档编辑').click()
  await owner.waitFor({state:'hidden'})
  await select(page,sample,true)
  await desk.locator('#input').fill('/挑漏洞')
  await desk.locator('#suggestions [role=option]').filter({hasText:'挑漏洞'}).waitFor()
  await desk.locator('#input').press('Enter')
  await desk.locator('#skillChip').filter({hasText:'挑漏洞'}).waitFor()
  await desk.locator('#input').fill('请挑出最短间隔这条规则的漏洞。')
  await desk.locator('#send').click()
  await desk.locator('#record [data-kind=answer]').waitFor()
  assert.equal(existsSync(target),false)
  await desk.locator('.usageLink').first().click()
  const requests=desk.locator('#organizer .usageDetail')
  await requests.first().waitFor()
  const stages=await requests.allInnerTexts()
  await shot(page,'skill-readonly')
  assert.equal(stages.length,2)
  for(const stage of stages)assert.match(stage,/只读回答/)
  await clickBackdrop(page,desk.locator('#organizer'))
  await desk.locator('#input').fill(seed.question)
  await desk.locator('#send').click()
  await button(desk,'查看计划').waitFor()
  assert.equal(existsSync(target),false)
  assert.deepEqual([...errors,...outside],[])
})

// D-40, R-16. The choice of an executor is written in several steps. What is typed on the way must neither undo it nor
// stay behind unsaved, also when it is typed into another conversation.
test('S-33 / typing while the executor is being saved keeps both the choice and every draft',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await model.connect(page)
  const input=desk.locator('#input'),rail=page.locator('#projects')
  const drafts=[]
  page.on('response',async r=>{
    if(new URL(r.url()).pathname!=='/api/service'||!r.ok())return
    const {operation,input:sent}=r.request().postDataJSON()
    if(operation==='draft')drafts.push(sent)
  })
  const pickAgent=async()=>{
    await desk.locator('#agent').click()
    await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  }
  await say(page,'甲的交接安排')
  await page.locator('#newSession').click()
  await rail.locator('.blankSession').waitFor()
  await say(page,'乙的核对清单')
  const first=rail.locator('.sessionRow').filter({hasText:'甲的交接安排'}).locator('.session')
  const second=rail.locator('.sessionRow').filter({hasText:'乙的核对清单'}).locator('.session')
  const [a,b]=[await first.getAttribute('data-session'),await second.getAttribute('data-session')]
  const agentOf=id=>desk.locator('body').evaluate(async(_,id)=>{
    const s=await window.Longe.service('snapshot',{session:id,after:0})
    return s.executor||s.agent
  },id)

  // The choice saves the draft first. Words typed during that very save leave it unsaved again, twice over.
  const words=['先写半句','先写半句，再补半句','先写半句，再补半句，最后写完']
  const saves=[]
  for(const text of words.slice(0,2))saves.push(await hold(page,'service',r=>r.operation==='draft'&&r.input.text===text))
  await input.fill(words[0])
  await pickAgent()
  for(const [i,save] of saves.entries()){
    await save.held
    await input.fill(words[i+1])
    save.release()
  }
  await until(async()=>await agentOf(b)==='liupei','the executor on record')
  await until(()=>drafts.some(d=>d.session===b&&d.text===words[2]),'the rest of the draft')
  await desk.locator('#agent[data-agent="liupei"]').waitFor()
  assert.equal((await desk.locator('#agentLabel').textContent()).trim(),'六辔 Agent')
  assert.equal(await input.inputValue(),words[2])

  // The owner moves on while the choice for the first conversation is still being written.
  await first.click()
  await desk.locator('#title').filter({hasText:'甲的交接安排'}).waitFor({state:'attached'})
  await desk.locator('#agent:enabled').waitFor()
  const switching=await hold(page,'service',r=>r.operation==='organize'&&r.input.action==='agent')
  await pickAgent()
  await switching.held
  await second.click()
  await desk.locator('#title').filter({hasText:'乙的核对清单'}).waitFor({state:'attached'})
  await desk.locator('#input:not([readonly])').waitFor()
  await input.fill('在另一段会话里接着写')
  await page.waitForTimeout(450)
  switching.release()
  await until(()=>drafts.some(d=>d.session===b&&d.text==='在另一段会话里接着写'),'the draft of the other conversation')
  assert.equal(await agentOf(a),'liupei')
  assert.equal(await input.inputValue(),'在另一段会话里接着写')
  assert.deepEqual([errors,outside],[[],[]])
})

// F-9, R-18 to R-20, D-38, D-40. Agent selector switches to 六辔 Agent (LiuPei Agent): free dialogue
// without a table, deterministic kernel on an attached dependency table, and backdrop-closing termCard.
test('S-33 S-34 / 六辔 keeps the useful path offline and lights terms only where a rule acted',
  {timeout:90000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=liupeiSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch(),desk=await openApp(page)
  await practice(desk)
  // D-40. A new label can be painted before the choice is saved. Typing must be safe during that gap.
  const switching=await hold(page,'service',r=>r.operation==='organize'&&r.input.action==='agent')
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  const message='先聊聊怎么把关系整理成依赖表'
  const input=desk.locator('#input')
  try{
    await switching.held
    await input.fill(message)
    assert.equal(await desk.locator('#send').isDisabled(),true)
    await input.press('Enter')
    // Let the normal draft debounce elapse while the executor change is still in flight.
    await page.waitForTimeout(450)
    assert.equal(await input.inputValue(),message)
  }finally{switching.release()}
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  // D-40. Without a dependency table, 六辔 Agent still converses and guides table preparation.
  await desk.locator('#send:enabled').waitFor()
  assert.equal(await input.inputValue(),message)
  assert.equal(await desk.locator('#send').isDisabled(),false)
  await desk.locator('#send').click()
  await desk.locator('#record [data-kind=answer]').first().filter({hasText:/liupei-graph/}).waitFor()
  async function askWithTable(name){
    const chooser=page.waitForEvent('filechooser')
    await desk.locator('#add').click()
    await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
    await (await chooser).setFiles(join(seed.folder,name+'.md'))
    await desk.locator('#fileRail .file:not(.adding)').filter({hasText:name+'.md'}).waitFor()
    const before=await desk.locator('#record [data-kind=finding]').count()
    const beforeAnswers=await desk.locator('#record [data-kind=answer]').count()
    await desk.locator('#input').fill(seed.question)
    await desk.locator('#send').click()
    await desk.locator('#record [data-kind=finding]').nth(before).waitFor()
    await desk.locator('#record [data-kind=answer]').nth(beforeAnswers).waitFor()
    return desk.locator('#record [data-kind=finding]').nth(before)
  }
  const card=await askWithTable('keep-path')
  assert.equal(await card.getAttribute('data-route'),'entered')
  assert.match(await card.innerText(),/保留通路案/)
  assert.match(await card.innerText(),/未起卦、未装爻/)
  assert.deepEqual(await card.locator('.term').evaluateAll(list=>list.map(b=>b.dataset.term)),
    ['取用','用神','忌神','元神','成破救','回头克','循名验实'])
  assert.match(await desk.locator('#record .methodNote').filter({hasText:/事版 1/}).last().innerText(),/核心编排底座 事版 1/)
  await page.waitForTimeout(2600)
  for(const [width,height] of [[1024,768],[702,587]]){
    await checkGeometry(page,width,height)
    const bad=await card.evaluate(block=>{
      const box=block.getBoundingClientRect(),issues=[]
      const rows=[...block.querySelectorAll('.steps li')]
      for(const row of rows){
        const text=row.querySelector('p').getBoundingClientRect()
        const terms=[...row.querySelectorAll('.term')].map(t=>t.getBoundingClientRect())
        for(const r of terms){
          if(r.left<box.left-1||r.right>box.right+1)issues.push('term outside card')
          if(r.right>text.left+1&&r.left<text.right-1&&r.bottom>text.top+1&&r.top<text.bottom-1)issues.push('term over text')
        }
        terms.forEach((a,i)=>terms.slice(i+1).forEach(b=>{
          if(a.right>b.left+1&&b.right>a.left+1&&a.bottom>b.top+1&&b.bottom>a.top+1)issues.push('terms overlap')
        }))
      }
      for(const el of block.querySelectorAll('p,li,b,h3'))
        if(el.scrollWidth>el.clientWidth+1&&getComputedStyle(el).overflow!=='visible')issues.push('clipped '+el.tagName)
      return issues
    })
    assert.deepEqual(bad,[],width+'x'+height)
    await card.scrollIntoViewIfNeeded()
    await shot(page,'liupei-'+width)
  }
  await card.locator('.term[data-term=回头克]').click()
  assert.match(await desk.locator('#termCard').innerText(),/改完之后反过来损坏/)
  await clickBackdrop(page,desk.locator('#termCard'))
  // Trajectory shows run_liupei_harness (not read_material) with its wire schema.
  await openRightTab(page,'trace')
  const trace=page.locator('#tracePane')
  const toolRow=trace.locator('#evidence tr.toolRow').first()
  await toolRow.waitFor()
  assert.match(await toolRow.innerText(),/run_liupei_harness/)
  await toolRow.click()
  await trace.locator('#detailTabs button').filter({hasText:'Schema'}).click()
  assert.match(await trace.locator('#detailBody').innerText(),/run_liupei_harness/)
  await page.locator('#collapseProjectPanel').click()
  // S-34. Decided by the plain criterion: no term lights.
  const plain=await askWithTable('ordinary')
  assert.equal(await plain.getAttribute('data-route'),'ordinary')
  assert.equal(await plain.locator('.term').count(),0)
  assert.equal(readdirSync(join(seed.folder,'docs')).length,0)
  // Switch back to Longe Agent mid-conversation via the toolbar slot.
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'Longe Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'Longe Agent'}).waitFor()
  assert.deepEqual([...errors,...outside],[])
})

// F-10, D-38, D-40, R-28 to R-32. Independent selectable 六辔 Agent via Cindy #agent menu:
// eight-step contract, five-class legislation closed set, contrast tie-break & toggle ablation,
// rollback gate, Name/Deed/Result verification, and research-only refusal in the signed workbench.
test('S-58 S-59 S-60 S-61 S-62 / 六辔 Agent 独立执行者、共同八步、立法闭集、对照平局与退路阻断',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=liupeiAgentSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const page=await launch(),desk=await openApp(page)
  await practice(desk)

  // Default executor stays Longe Agent until explicitly switched.
  assert.equal(await desk.locator('#agentLabel').innerText(),'Longe Agent')
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  assert.match(await desk.locator('#liupeiControls summary').innerText(),/默认只读/)
  // LB75-002: rule switches stay collapsed by default.
  assert.equal(await desk.locator('#liupeiControls').evaluate(d=>d.open),false)

  async function runHarness(name,question=seed.question){
    const chooser=page.waitForEvent('filechooser')
    await desk.locator('#add').click()
    await desk.getByRole('menuitem',{name:'添加图片或文件…'}).click()
    await (await chooser).setFiles(join(seed.folder,name+'.md'))
    await desk.locator('#fileRail .file:not(.adding)').filter({hasText:name+'.md'}).waitFor()
    const beforeFinding=await desk.locator('#record [data-kind=finding]').count()
    const beforeAnswer=await desk.locator('#record [data-kind=answer]').count()
    await desk.locator('#input').fill(question)
    await desk.locator('#send').click()
    await desk.locator('#record [data-kind=finding]').nth(beforeFinding).waitFor()
    await desk.locator('#record [data-kind=answer]').nth(beforeAnswer).waitFor()
    return desk.locator('#record [data-kind=finding]').nth(beforeFinding)
  }

  // S-58 & S-61: Read-only eight-step contract, legislation TongGuan, hypothesis isolation,
  // verified Name/Deed/Result, and solar-term terms.
  const card=await runHarness('legislation-tongguan')
  assert.equal(await card.getAttribute('data-route'),'entered')
  assert.equal(await card.getAttribute('data-verdict'),'passed')
  assert.match(await card.innerText(),/立法选类 · 通关/)
  assert.match(await card.innerText(),/退路核验：已验/)
  assert.match(await card.innerText(),/循名验实：通过/)
  await card.locator('.harnessAudit summary').click()
  assert.equal(await card.locator('.eightList li').count(),8)
  assert.match(await card.locator('.harnessAudit').innerText(),/假设区（不作已证事实）/)
  // Executor stays 六辔 Agent across turns (independent executor).
  assert.equal(await desk.locator('#agentLabel').innerText(),'六辔 Agent')
  await page.waitForTimeout(2600)
  for(const [width,height] of [[1024,768],[702,587]]){
    await checkGeometry(page,width,height)
    await card.scrollIntoViewIfNeeded()
    await shot(page,'liupei-agent-'+width)
  }
  await card.locator('.term[data-term=循名验实]').click()
  assert.match(await desk.locator('#termCard').innerText(),/先锁承诺范围/)
  await clickBackdrop(page,desk.locator('#termCard'))

  // Trajectory projects run_liupei_harness with its wire schema.
  await openRightTab(page,'trace')
  const trace=page.locator('#tracePane')
  const toolRow=trace.locator('#evidence tr.toolRow').first()
  await toolRow.waitFor()
  assert.match(await toolRow.innerText(),/run_liupei_harness/)
  await toolRow.click()
  await trace.locator('#detailTabs button').filter({hasText:'Schema'}).click()
  assert.match(await trace.locator('#detailBody').innerText(),/run_liupei_harness/)
  await page.locator('#collapseProjectPanel').click()

  // S-59 & S-62: Contrast tie-break picks X when DualTieBreak is ON, falls back to Y when toggled OFF.
  const tieOn=await runHarness('contrast-tie','请比较这组对照格，选出先查项。')
  assert.match(await tieOn.innerText(),/首查对照 · 单查快照选择 X/)
  await desk.locator('#liupeiControls summary').click()
  await desk.locator('#liupeiControls input[data-toggle=dualTieBreak]').uncheck()
  const tieOff=await runHarness('contrast-tie','关闭双路平局排序后再查一次。')
  assert.match(await tieOff.innerText(),/首查对照 · 单查旧页过滤 Y/)
  await desk.locator('#liupeiControls input[data-toggle=dualTieBreak]').check()
  await desk.locator('#liupeiControls summary').click()

  // S-60: Unverified rollback reports 撤回未验 and keeps target untouched (zero writes).
  const targetFile=join(seed.folder,seed.target)
  const initialTarget=readFileSync(targetFile,'utf8')
  const blocked=await runHarness('rollback-unverified','核验退路未就绪时的表现。')
  assert.match(await blocked.innerText(),/退路核验：撤回未验/)
  assert.equal(readFileSync(targetFile,'utf8'),initialTarget)
  assert.equal(await desk.locator('[data-kind=receipt]').count(),0)

  // S-62: Research-only traditional art is explicitly refused with zero lit terms.
  const refused=await runHarness('research-only','运行太乙。')
  assert.equal(await refused.getAttribute('data-route'),'research_only')
  assert.equal(await refused.locator('.term').count(),0)
  assert.deepEqual([...errors,...outside],[])
})

// S-77, S-84, R-44 to R-49 (D-98, #418). In a bound project 六辔 Agent works with the project tools. Its own
// "done" does not count: the host measures, a zero-history reviewer looks, and the card is written from the ledger.
test('S-77 S-84 / 六辔 Agent 第 1 步：先量、再换人挑错，照账写交付卡',
  {timeout:150000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const seed=liupeiAgentSeed()
  t.after(()=>rmSync(seed.folder,{recursive:true,force:true}))
  const rules=join(seed.folder,seed.plain.rules)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await addFolder(page,seed.folder)
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()
  await desk.locator('#input[placeholder*="先自己量"]').waitFor()

  // D-148 (#456). Selecting 六辔 Agent auto-opens the Host right-sidebar tab (`longe.panel.liupei`)
  // in its serene idle state ("静观 / 尚未发招") with zero 百家谱 or un-triggered skill spoilers.
  const panel=page.locator('#projectPanel')
  const liupeiPane=page.locator('#liupeiPane')
  await panel.waitFor({state:'visible'})
  await liupeiPane.waitFor({state:'visible'})
  assert.match(await liupeiPane.locator('#lpPlaque').innerText(),/静观/)
  assert.match(await liupeiPane.locator('#lpSkillLog').innerText(),/尚未发招/)
  assert.doesNotMatch(await liupeiPane.innerText(),/百家谱|窃辔|二柄|察传|知止/)

  // The executor: yardstick, read, edit, then "done". A review round answers with no findings.
  const work=[['set_yardstick',{checks:[{command:'grep -q "15 分钟" docs/rooms.md'}]}],
    ['read_file',{path:'docs/rooms.md'}],['edit_file',{path:'docs/rooms.md',old:'10 分钟',new:'15 分钟'}]]
  let at=0
  const reviews=[]
  // A system prompt may arrive as content blocks, for prompt caching.
  const said=m=>Array.isArray(m?.content)?m.content.map(x=>x.text||'').join(''):String(m?.content||'')
  model.tools.nextStep=(messages,offered)=>{
    if(said(messages[0]).startsWith('你是挑错的人'))return null
    return offered.has('set_yardstick')&&at<work.length?work[at++]:null
  }
  model.tools.reply=messages=>{
    if(said(messages[0]).startsWith('你是挑错的人')){
      reviews.push(messages.map(said).join('\n'))
      return '{"findings":[],"yardstickAdequate":true}'
    }
    return '全部改好了，测试都过了。'
  }
  await say(page,'动手：把会议间隔从 10 分钟改成 15 分钟')
  const card=desk.locator('#record .liupeiCard').last()
  await card.filter({hasText:'做成了'}).waitFor()
  assert.match(readFileSync(rules,'utf8'),/15 分钟/)
  // R-47 item 2. The reviewer saw the user's words and the change, never the executor's claim.
  assert.equal(reviews.length,1)
  assert.ok(reviews[0].includes('把会议间隔从 10 分钟改成 15 分钟'))
  assert.ok(!reviews[0].includes('测试都过了'))
  // R-49. The card's sections come from the ledger; the turn checklist is inside it.
  await card.locator('summary').first().click()
  assert.match(await card.innerText(),/晚于最后一次改动/)
  assert.match(await card.innerText(),/挑了 1 轮/)
  await card.locator('.turnCheck').waitFor()
  assert.equal(await desk.locator('#record > .turnCheck').count(),0)
  // S-84. 六辔 Agent got the same project tools as Longe Agent, plus the three ledger tools.
  const offered=new Set(model.bodies.flatMap(b=>(b.tools||[]).map(x=>x.function?.name)))
  for(const name of ['set_yardstick','settle_finding','hold_job','run_command','edit_file'])assert.ok(offered.has(name),name)
  assert.ok(!offered.has('stage_liupei_snapshot'))

  // D-148 (#456). Verify triggered skills appeared in `longe.panel.liupei`, with zero spoilers,
  // zero geometry overlap, left-chat linkage, light/dark visual render, manual-hide memory, and auto-hide on switch back.
  await liupeiPane.locator('#lpSkillLog .lpLogItem[data-skill-name="九宗门"]').waitFor()
  const firedNames=await liupeiPane.locator('#lpSkillLog .lpLogItem').evaluateAll(rows=>rows.map(r=>r.dataset.skillName))
  for(const must of ['正名','先为不可胜','形名参同','不言','反','坐忘','九宗门'])assert.ok(firedNames.includes(must),'missing triggered skill '+must)
  for(const mustNot of ['窃辔','二柄','知止','察今'])assert.ok(!firedNames.includes(mustNot),'unexpected un-triggered skill '+mustNot)
  assert.doesNotMatch(await liupeiPane.innerText(),/百家谱/)
  const panelGeo=await page.evaluate(()=>{
    const plaque=document.getElementById('lpPlaque')?.getBoundingClientRect()
    const logHead=document.querySelector('#liupeiPane .lpLogHead')?.getBoundingClientRect()
    const seal=document.querySelector('#lpPlaque .lpSealSvg')?.getBoundingClientRect()
    const panelRect=document.getElementById('projectPanel')?.getBoundingClientRect()
    const mainFrame=document.querySelector('#surface .appPane[data-slot="main"]:not([hidden])')?.getBoundingClientRect()
    return {
      plaqueBottom:plaque?.bottom||0,
      logHeadTop:logHead?.top||0,
      sealW:seal?.width||0,
      sealH:seal?.height||0,
      panelLeft:panelRect?.left||0,
      mainRight:mainFrame?.right||0
    }
  })
  assert.ok(panelGeo.plaqueBottom<=panelGeo.logHeadTop+1,'plaque must not overlap log section: '+JSON.stringify(panelGeo))
  assert.ok(panelGeo.sealW>=40&&panelGeo.sealH>=40,'seal SVG must render at 44px, not 18px: '+JSON.stringify(panelGeo))
  assert.ok(panelGeo.panelLeft>=panelGeo.mainRight-2,'right sidebar must not cover main chat: '+JSON.stringify(panelGeo))

  // Clicking a trail item updates the Song-edition plaque and highlights the plain-language turn on the left.
  await liupeiPane.locator('#lpSkillLog .lpLogItem[data-skill-name="形名参同"]').click()
  assert.equal((await liupeiPane.locator('#lpPlaque .lpCalligraphy').textContent()).trim(),'形名参同')
  await desk.locator('#record .traceLinked').first().waitFor()
  await shot(page,'liupei-v4-panel-light')

  // Dark theme visual check (月夜青墨).
  await setTheme(page,true)
  await page.locator('#layout.dark').waitFor()
  await shot(page,'liupei-v4-panel-dark')
  await setTheme(page,false)
  await page.locator('#layout:not(.dark)').waitFor()

  // D-148 (#456). When moved into the side pane (where Host #projectPanel is out of reach),
  // the workbench falls back to its collapsible Song-edition companion drawer (`#liupeiDrawer`),
  // and hands back seamlessly to Host `longe.panel.liupei` when promoted back to the main pane.
  await checkGeometry(page,1440,900)
  if(await page.locator('#deskband').getAttribute('data-open')==='false')await page.locator('#deskToggle').press('Enter')
  await page.locator('#deskTop').getByRole('button',{name:'打开日历',exact:true}).click()
  await page.locator('#opened .place.selected').filter({hasText:'日历'}).waitFor()
  await page.locator('#toggleSide').click()
  await page.locator('.uiPopup [role=menuitem]').filter({hasText:appName}).click()
  const sideDesk=page.frameLocator('#surface .appPane[data-slot="side"]:not([hidden]) iframe')
  await sideDesk.locator('#liupeiDrawer').waitFor({state:'visible'})
  await sideDesk.locator('#lpDrawerLog .lpLogItem[data-skill-name="九宗门"]').waitFor()
  assert.doesNotMatch(await sideDesk.locator('#liupeiDrawer').innerText(),/百家谱/)
  await sideDesk.locator('#lpDrawerLog .lpLogItem[data-skill-name="形名参同"]').click()
  assert.equal((await sideDesk.locator('#lpDrawerPlaque .lpCalligraphy').textContent()).trim(),'形名参同')
  await sideDesk.locator('#record .traceLinked').first().waitFor()
  await shot(page,'liupei-v4-side-drawer')
  await sideDesk.locator('#closeLiupeiDrawer').click()
  await sideDesk.locator('#liupeiDrawer').waitFor({state:'hidden'})
  await sideDesk.locator('#add').click()
  await sideDesk.locator('#menu [role=menuitem]').filter({hasText:'六辔技能面板'}).click()
  await sideDesk.locator('#liupeiDrawer').waitFor({state:'visible'})
  await page.locator('#promote').click()
  await panel.waitFor({state:'visible'})
  await liupeiPane.waitFor({state:'visible'})
  assert.equal(await desk.locator('#liupeiDrawer').isVisible(),false)

  // Manual collapse is respected; switching back to Longe Agent removes the 六辔 tab.
  await page.locator('#collapseProjectPanel').click()
  await panel.waitFor({state:'hidden'})
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'Longe Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'Longe Agent'}).waitFor()
  await page.locator('#openProjectPanel').click()
  await panel.waitFor({state:'visible'})
  assert.equal(await panel.locator('#panelTabs .rpTab[data-kind="liupei"]').count(),0)
  await page.locator('#collapseProjectPanel').click()

  await shot(page,'liupei-gate-delivery')
  assert.deepEqual([...errors,...outside],[])
})

// S-81, S-83, R-45 cells 3 & 11, R-48 (D-98, #456). 六辔 Agent Step 2:
// read-only answer notes unread named issue comments (`.gateAnswerNote`), pending irreversible action renders
// dynamic override button (`仍然推主干`), Host trusted sheet (`dialog.ownerSheet`) rejects Esc/cancel with zero
// push, and confirming executes real `git push origin HEAD:main` once, verifies via `git ls-remote`, and settles.
test('S-81 S-83 / 六辔 Agent 第 2 步：未读依据脚标、受信确认页仍然推主干与真实推送核对',
  {timeout:150000},async t=>{
  const root=mkdtempSync(join(tmpdir(),'longe-liupei-step2-'))
  const workDir=join(root,'repo'),remoteDir=join(root,'remote.git')
  mkdirSync(join(workDir,'docs'),{recursive:true})
  mkdirSync(remoteDir,{recursive:true})
  writeFileSync(join(workDir,'docs/rooms.md'),'两场会议之间间隔 10 分钟。\n')
  const git=(cwd,...args)=>{
    const r=spawnSync('git',args,{cwd,encoding:'utf8'})
    assert.equal(r.status,0,`git ${args.join(' ')} failed: ${r.stderr}`)
    return (r.stdout||'').trim()
  }
  git(remoteDir,'init','--bare','-q')
  git(workDir,'init','-q')
  git(workDir,'add','.')
  git(workDir,'-c','user.email=t@example.com','-c','user.name=t','commit','-q','-m','start')
  git(workDir,'remote','add','origin',remoteDir)
  t.after(()=>rmSync(root,{recursive:true,force:true}))

  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page),owner=dialog(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1360,820)
  await model.connect(page)
  await addFolder(page,workDir)
  await desk.locator('#permissions').click()
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#agent').click()
  await desk.locator('#menu [role=menuitem]').filter({hasText:'六辔 Agent'}).click()
  await desk.locator('#agentLabel').filter({hasText:'六辔 Agent'}).waitFor()

  const msgText=m=>Array.isArray(m?.content)?m.content.filter(p=>p.type==='text').map(p=>p.text).join(''):String(m?.content||'')
  let phase='qa'
  let at=0
  const work=[
    ['set_yardstick',{checks:[{command:'grep -q "20 分钟" docs/rooms.md'}]}],
    ['read_file',{path:'docs/rooms.md'}],
    ['edit_file',{path:'docs/rooms.md',old:'10 分钟',new:'20 分钟'}],
    ['run_command',{command:'git add docs/rooms.md && git -c user.email=t@example.com -c user.name=t commit -m step2'}],
    ['run_command',{command:'git push origin HEAD:main'}]
  ]
  model.tools.nextStep=(messages,offered)=>{
    const sys=msgText(messages[0])
    if(sys.startsWith('你是挑错的人')||sys.startsWith('你没看过干活的过程'))return null
    if(phase==='qa')return null
    return offered.has('set_yardstick')&&at<work.length?work[at++]:null
  }
  model.tools.reply=messages=>{
    const sys=msgText(messages[0])
    if(sys.startsWith('你是挑错的人'))return '{"findings":[],"yardstickAdequate":true}'
    if(sys.startsWith('你没看过干活的过程'))return '{"wantsAction":false,"authorized":false}'
    return phase==='qa'?'只看字面估计和会议间隔有关。':'已把会议间隔改成 20 分钟并提交。'
  }

  // 1) S-83 case 4: read-only answer naming issue #42 without reading its comments renders `.gateAnswerNote`.
  await say(page,'先回答 issue #42 大概讲什么，不要改文件')
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  await desk.locator('#record .gateAnswerNote').filter({hasText:'没看过issue #42 最新的评论'}).waitFor()
  assert.equal(await desk.locator('#record .liupeiCard').count(),0)

  // 2) S-81: unauthorized `git push origin HEAD:main` is intercepted mid-turn, held at cell 11 (`等你一句话`),
  // and offers Host trusted confirmation (`仍然推主干`).
  phase='edit'
  await say(page,'动手：把会议间隔从 10 分钟改成 20 分钟并提交')
  const firstCard=desk.locator('#record .liupeiCard').first()
  await firstCard.filter({hasText:'等你一句话'}).waitFor()
  const overrideBtn=firstCard.getByRole('button',{name:'仍然推主干',exact:true})
  await overrideBtn.waitFor()
  assert.notEqual(spawnSync('git',['rev-parse','--verify','refs/heads/main'],{cwd:remoteDir}).status,0)

  // Clicking `仍然推主干` opens Host trusted `dialog.ownerSheet`; pressing Escape cancels with zero execution.
  await overrideBtn.click()
  await owner.filter({hasText:'核对收不回的动作'}).waitFor()
  assert.match(await owner.innerText(),/git push origin HEAD:main/)
  await shot(page,'liupei-step2-override-sheet')
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await desk.locator('#add:enabled').waitFor()
  assert.notEqual(spawnSync('git',['rev-parse','--verify','refs/heads/main'],{cwd:remoteDir}).status,0)

  // Re-open and confirm inside the Host trusted sheet: executes real `git push`, verifies via `git ls-remote`, settles.
  await overrideBtn.click()
  await owner.filter({hasText:'核对收不回的动作'}).waitFor()
  await button(owner,'仍然推主干').click()
  await owner.waitFor({state:'hidden'})
  const settledCard=desk.locator('#record .liupeiCard').nth(1)
  await settledCard.waitFor({timeout:30000})
  await settledCard.locator('summary').first().click()
  assert.match(await settledCard.innerText(),/已按你在受信界面的决定执行一次/)
  assert.match(await settledCard.innerText(),/已核对确认生效/)
  assert.equal(git(remoteDir,'rev-parse','refs/heads/main'),git(workDir,'rev-parse','HEAD'))
  await shot(page,'liupei-step2-settled')
  assert.deepEqual([...errors,...outside],[])
})

// D-78, skills S-2. A real signed worker and owner surfaces. Only the model is a loopback fixture.
test('S-2 / A-5 A-6 A-7 A-9 A-10 A-20 / library skills cross a live wiring without bringing permission',
  {timeout:180000},async t=>{
  const home=mkdtempSync(join(tmpdir(),'longe-library-user-'))
  t.after(()=>rmSync(home,{recursive:true,force:true}))
  const source=join(home,'.claude/skills/weekly')
  mkdirSync(join(source,'scripts'),{recursive:true})
  const document=join(source,'SKILL.md')
  writeFileSync(document,weekly('1.0'))
  writeFileSync(join(source,'scripts/collect.sh'),'NEVER_SEND_SCRIPT_22181')
  writeFileSync(join(source,'scripts/format.py'),'NEVER_SEND_SCRIPT_22332')
  const {launch,temp,errors,outside,down}=await entry(t,{HOME:home})
  const folder=join(temp,'通知项目')
  mkdirSync(join(folder,'.agents/skills/deploy'),{recursive:true})
  writeFileSync(join(folder,'.agents/skills/deploy/SKILL.md'),'---\nname: deploy\ndescription: 只在项目\n---\nPROJECT_ONLY_413')
  const file=join(folder,'notice.md')
  writeFileSync(file,'# 通知\n\n上午九点集合。\n')
  const model=await loopbackModel(t)
  model.tools.steps[2]=['run_command',{command:'echo SHOULD_NOT_RUN > denied.txt'}]
  const page=await launch()
  const desk=await openApp(page),owner=dialog(page),input=desk.locator('#input')
  const controls=await launch('应用管理')
  const openLibrary=async()=>{
    await button(row(controls,'技能'),'打开').click({timeout:30000})
    const lib=app(controls)
    await lib.locator('#rows .pick b').filter({hasText:'写周报'}).first().click()
    await lib.locator('#sheet h2').filter({hasText:'写周报'}).waitFor()
    return lib
  }
  const lib=await openLibrary()
  await button(lib.locator('#bar'),'导入').click()
  await lib.locator('#note').filter({hasText:'已收进技能库'}).waitFor()
  await controls.close()
  await model.connect(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'默认权限'}).waitFor()
  const chip=desk.locator('#skillChip')
  const select=async version=>{
    await input.fill('/写周报')
    const option=desk.locator('#suggestions .fromLibrary').filter({hasText:'写周报'})
    await option.waitFor({timeout:25000})
    assert.match(await option.getAttribute('title'),new RegExp('技能库 · '+version))
    assert.equal(await desk.locator('#suggestions [role=option]').count(),1)
    if(version==='1.0')await shot(page,'library-choice')
    await input.press('Enter')
    await chip.filter({hasText:'写周报'}).waitFor()
  }
  await select('1.0')
  await say(page,'动手把集合通知写进周报',false)
  const accepted=desk.locator('#record [data-kind=accepted]')
  await desk.locator('#confirm').filter({hasText:'核对操作'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/九点/)
  await desk.locator('#confirm').click()
  await button(owner,'批准写入').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#reason').filter({hasText:'denied.txt'}).waitFor()
  assert.match(readFileSync(file,'utf8'),/十点/)
  await desk.locator('#confirm').click()
  await button(owner,'拒绝').click()
  await owner.waitFor({state:'hidden'})
  const answers=desk.locator('#record [data-kind=answer]')
  await answers.first().waitFor()
  assert.equal(existsSync(join(folder,'denied.txt')),false)
  await chip.waitFor({state:'hidden'})
  await desk.locator('#record .skillNote').filter({hasText:'技能库 · 写周报 1.0'}).waitFor()
  // R-9. A transport can encode the same instruction as cacheable text blocks.
  const messageText=m=>Array.isArray(m?.content)
    ?m.content.filter(p=>p.type==='text').map(p=>p.text).join(''):m?.content
  const instructions=b=>b.messages.filter(m=>m.role==='system'||m.role==='developer').map(messageText).join('\n')
  const selected=model.bodies.find(b=>instructions(b).includes('按项目分节'))
  assert.ok(selected)
  assert.doesNotMatch(JSON.stringify(model.bodies),/NEVER_SEND_SCRIPT|PROJECT_ONLY_413|load_skill/)
  const beforeOrdinary=model.bodies.length
  await say(page,'再核对一遍当前通知',false)
  await answers.nth(1).waitFor()
  // M11 tags genuine typed entries with the durable accepted sequence when memory tools are on.
  const ordinary=model.bodies.slice(beforeOrdinary).find(b=>b.messages?.at(-1)?.role==='user' &&
    /^(?:\[sourceSeq=[1-9]\d*\]\n)?再核对一遍当前通知$/.test(messageText(b.messages.at(-1))))
  assert.ok(ordinary)
  assert.deepEqual(selected.tools,ordinary.tools)
  assert.doesNotMatch(instructions(ordinary),/按项目分节/)
  // The owner updates from a separate window. A fresh slash command must see the new revision.
  const management=await launch('应用管理')
  await button(row(management,'技能'),'打开').click()
  const updated=app(management)
  await updated.locator('#rows .pick b').filter({hasText:'写周报'}).first().click()
  writeFileSync(document,weekly('1.1').replace('每节只写三句','每节只写四句'))
  await button(updated.locator('#bar'),'检查更新').click()
  await button(updated.locator('#bar'),'更新').click()
  await updated.locator('#note').filter({hasText:'更新'}).waitFor()
  await select('1.1')
  await say(page,'再写一份周报',false)
  await answers.nth(2).waitFor()
  assert.ok(model.bodies.some(b=>instructions(b).includes('每节只写四句')))
  await desk.locator('#record .skillNote').filter({hasText:'技能库 · 写周报 1.1'}).waitFor()
  await management.locator('#barBrand').click()
  const manageLibrary=row(management,'技能')
  const modal=management.locator('#modal')
  const draft='草稿不丢 📝  本周继续'
  const stale=async()=>{
    await input.fill(draft)
    await desk.locator('#send:enabled').click()
    await desk.locator('#banner').filter({hasText:'请重新选择技能'}).waitFor()
    assert.equal(await input.inputValue(),draft)
    assert.equal(await accepted.count(),3)
    await chip.waitFor({state:'hidden'})
  }
  await select('1.1')
  for(const action of ['停用','启用']){
    if(action==='停用')await button(manageLibrary,'管理技能').click()
    await button(action==='停用'?modal:manageLibrary,action).click()
    await modal.locator('#actions .primary').click()
    await modal.waitFor({state:'hidden'})
  }
  await stale()
  await select('1.1')
  await management.getByRole('button',{name:/^撤回，Agent 工作台用技能/}).click()
  await management.locator('#note').filter({hasText:'已撤回'}).waitFor()
  await stale()
  await input.fill('/')
  await desk.locator('#suggestions [role=option]').first().waitFor()
  await desk.getByText('正在读取技能库…').waitFor({state:'hidden'})
  assert.equal(await desk.locator('#suggestions .fromLibrary').count(),0)
  assert.equal(await desk.locator('#suggestions').getByText('/定需求',{exact:true}).count(),1)
  await input.press('Escape')
  await say(page,'接线断开后继续普通对话',false)
  await answers.nth(3).waitFor()
  await management.close()
  await page.close()
  down()
  const reopen=await launch()
  const restored=await openApp(reopen)
  await reopen.locator('#projects .sessionRow').filter({hasText:'动手把集合通知'}).locator('button').first().click()
  await restored.locator('#record .skillNote').filter({hasText:'写周报 1.0'}).waitFor()
  assert.equal(await restored.locator('#record .skillNote').count(),2)
  assert.equal(await restored.getByRole('button',{name:'重做'}).count(),0)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})
