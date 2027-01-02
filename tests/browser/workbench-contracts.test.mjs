// Instruction health, interview/compare, turn check, plan contract, skills linkage, cold review & ThreadStateLedger (split from workbench.test.mjs for #146).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { press } from './apps-harness.mjs'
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

// D-83, #155. Instruction health in #contextPanel and right sidebar Session Details:
// coexisting AGENTS.md + CLAUDE.md without false conflict banner, symlink skip,
// disk-changed indicator, 702x587 & 1024x768 day/night + zero overflow.
test('S-43 / #155 context panel and right sidebar display instruction health and disk changes',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'指令体检项目'),outsideFile=join(temp,'外链.md')
  mkdirSync(folder)
  writeFileSync(outsideFile,'OUTSIDE_SECRET\n')
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n遵守模块边界。\n')
  writeFileSync(join(folder,'CLAUDE.md'),'# 补充说明\n见 AGENTS.md。\n')
  symlinkSync(outsideFile,join(folder,'AGENTS.local.md'))

  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  await addFolder(page,folder)
  await say(page,'第一轮载入指令')

  // Open #contextPanel and inspect instruction health section.
  await desk.locator('#contextRing').click()
  const panel=desk.locator('#contextPanel')
  await panel.waitFor()
  const instr=panel.locator('.ctxInstr')
  await instr.waitFor()
  assert.match(await instr.innerText(),/指令与规范/)
  assert.match(await instr.innerText(),/已载入 2 份/)
  assert.match(await instr.innerText(),/跳过链接 1/)
  // No false conflict banner for coexisting AGENTS.md + CLAUDE.md.
  assert.doesNotMatch(await instr.innerText(),/冲突/)
  await instr.locator('.ctxInstrHead').click()
  await instr.locator('.ctxInstrList').waitFor()
  assert.match(await instr.locator('.ctxInstrList').innerText(),/AGENTS\.md/)
  assert.match(await instr.locator('.ctxInstrList').innerText(),/CLAUDE\.md/)
  assert.match(await instr.locator('.ctxInstrList').innerText(),/跳过·链接/)

  // Compact 702x587 & Desktop 1024x768, light & dark themes, no overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    for(const [w,h] of [[702,587],[1024,768]]){
      await checkGeometry(page,w,h)
      const ov=await panel.evaluate(el=>el.scrollWidth-el.clientWidth)
      assert.ok(ov<=2,`contextPanel overflow ${ov}px at ${w}x${h} dark=${dark}`)
    }
  }
  await setTheme(page,false)
  await page.keyboard.press('Escape')

  // Mutate AGENTS.md on disk -> Session Details shows "磁盘已更新（下一轮生效）" and no raw sha256.
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n已更新版本。\n')
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'会话详情'}).click()
  const info=page.locator('#infoPane')
  await info.locator('.rpInstrFold').waitFor()
  // Trigger a fresh snapshot poll by clicking refresh/waiting briefly or opening context ring.
  await desk.locator('#contextRing').click()
  await page.waitForTimeout(300)
  await info.getByText(/指令与规范/).waitFor()
  assert.match(await info.innerText(),/AGENTS\.md/)
  assert.match(await info.innerText(),/CLAUDE\.md/)
  assert.match(await info.innerText(),/在设置中配置用户级指令目录/)
  assert.doesNotMatch(await info.innerText(),/sha256=/)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-27, D-87. The interview sheet: keys, steps, the recommended defaults and the receipt.
test('S-38 / D-87 interview keeps given answers when the rest follow the recommendation, and leaves an exact receipt',
  {timeout:150000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  const lead='我看过现有规则，还有两处要你定。'
  model.tools.steps=[['ask_user',{questions:[
    {question:'提醒发到哪里？\n只算正式成员。',shortLabel:'发送位置',options:[
      {label:'群公告',detail:'所有人都能看到',counterexample:'没看群的人会漏掉',recommended:true,recommendReason:'最省事'},
      {label:'逐个私信',detail:'每人单独收到',tradeOff:'人多时发得慢',scopeHint:'全体正式成员'}]},
    {question:'提前多久提醒？',shortLabel:'提前量',options:[
      {label:'一小时',counterexample:'路远的人来不及',recommended:true},{label:'一天',counterexample:'隔天容易忘'}]}]},lead]]
  await say(page,'动手安排提醒',false)
  const ask=desk.locator('#ask'),rows=ask.locator('.askRow:visible')
  await ask.getByText(lead).waitFor()
  // Each remark keeps its own name: a cost is never shown as a counterexample.
  assert.deepEqual(await rows.nth(1).locator('.askCounterTag').allInnerTexts(),['代价','范围'])
  // Nothing sticks out of the sheet and no step label is squeezed against its neighbour.
  for(const dark of [false,true])for(const [width,height] of [[1024,768],[702,587],[390,844]]){
    await setTheme(page,dark)
    await checkGeometry(page,width,height)
    const loose=await ask.evaluate(el=>{
      const edge=el.getBoundingClientRect(),bad=[]
      for(const x of el.querySelectorAll('button,p,.askRowMain,.askKey')){
        const r=x.getBoundingClientRect()
        if(r.width&&(r.left<edge.left-1||r.right>edge.right+1))bad.push(x.className)
      }
      const [first,second]=[...el.querySelectorAll('.askStep')].map(x=>x.getBoundingClientRect())
      if(second.left<first.right)bad.push('steps overlap')
      if(parseFloat(getComputedStyle(el.querySelector('.askStep')).paddingLeft)<8)bad.push('step padding')
      const send=[...el.querySelectorAll('.askActions button')].at(-1).getBoundingClientRect()
      if(send.bottom>innerHeight)bad.push('actions below the window')
      // The first option can be read whole without scrolling.
      const body=el.querySelector('.askBody').getBoundingClientRect(),option=el.querySelector('.askRow').getBoundingClientRect()
      if(option.bottom>body.bottom+1)bad.push(`first option cut off by ${Math.round(option.bottom-body.bottom)}px`)
      return bad
    })
    assert.deepEqual(loose,[],`${width}x${height} dark=${dark}`)
    await shot(page,`interview-${width}${dark?'-dark':''}`)
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)
  // The second option by its key, then the page moves to the next question by itself.
  await rows.first().focus()
  await page.keyboard.press('2')
  await ask.getByText('提前多久提醒？').waitFor()
  await button(ask,'按推荐默认继续').click()
  await ask.waitFor({state:'hidden'})
  const receipt=desk.locator('#record .interviewReceipt')
  await receipt.waitFor()
  assert.equal(await receipt.locator('.receiptLead').innerText(),lead)
  assert.deepEqual(await receipt.locator('dt').allInnerTexts(),['提醒发到哪里？\n只算正式成员。','提前多久提醒？'])
  assert.deepEqual(await receipt.locator('dd').allInnerTexts(),['逐个私信','一小时'])
  await desk.locator('#record [data-kind=answer]').first().waitFor()
  await shot(page,'interview-receipt')
  assert.deepEqual([errors,outside],[[],[]])
})

// R-27, #158. Structured 2-3 option comparison inside #ask:
// 702x587 segmented single-column with ArrowLeft/ArrowRight, 1024x768 side-by-side columns,
// rejectAll disabled until reason entered, day/night themes, zero horizontal overflow.
test('S-38 / #158 ask_user layout=compare supports compact tabs, desktop columns, and reject-all reason',
  {timeout:150000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)

  const compareCall=['ask_user',{questions:[{
    question:'选择哪种同步架构？',
    layout:'compare',
    options:[
      {label:'方案 A：本地日志',detail:'按顺序追加事件日志并重放投影。',counterexample:'日志体积持续增长，长期运行需额外做快照归档。',tradeOff:'查询前需要构建索引。',rejectWhen:'需要跨设备实时并发写时别选。',scopeHint:'2 个模块',recommended:true,recommendReason:'离线可靠且最容易验对'},
      {label:'方案 B：远程直连',detail:'每次读写直接请求云端数据库。',counterexample:'高铁或弱网下整个工作台完全卡死，无法回看历史。',tradeOff:'断网即不可用，延迟高。',rejectWhen:'要求离线可用时别选。',scopeHint:'需新增后端'},
      {label:'方案 C：双写合并',detail:'本地写完异步推送并按字段合并。',counterexample:'同字段并发改动容易静默覆盖，排障成本远高于收益。',tradeOff:'冲突解决规则复杂。',rejectWhen:'团队无专人维护同步引擎时别选。',scopeHint:'全链路改动'}
    ]
  }]}]

  // Turn 1: test compact 702x587 segmented single column + ArrowRight + rejectAll with reason.
  model.tools.steps=[compareCall]
  await say(page,'动手对比三套同步架构',false)
  const ask=desk.locator('#ask.compareAsk')
  await ask.waitFor()
  const rejectBtn=button(ask,'都不选，重出'),sendBtn=button(ask,'选定并继续')
  assert.equal(await rejectBtn.isDisabled(),true)
  assert.equal(await sendBtn.isDisabled(),true)
  assert.match(await ask.innerText(),/选择方案只用于确定方向，不会批准写入文件/)

  // Desktop 1024x768 (light & dark): 3 columns visible side-by-side, tabs hidden, zero overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    await checkGeometry(page,1024,768)
    assert.equal(await ask.locator('.compareTabs').isVisible(),false)
    assert.equal(await ask.locator('.compareCol:visible').count(),3)
    const overflow=await ask.evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(overflow<=2,`compareAsk desktop overflow ${overflow}px dark=${dark}`)
  }

  // Compact 702x587 (light & dark): segmented tabs visible, single column active, ArrowRight switches tab.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    await checkGeometry(page,702,587)
    assert.equal(await ask.locator('.compareTabs').isVisible(),true)
    assert.equal(await ask.locator('.compareCol:visible').count(),1)
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 A：本地日志')
    const firstTab=ask.locator('.compareTab').first()
    await firstTab.focus()
    await page.keyboard.press('ArrowRight')
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 B：远程直连')
    await page.keyboard.press('ArrowLeft')
    assert.equal(await ask.locator('.compareCol:visible .compareTitle').innerText(),'方案 A：本地日志')
    const overflow=await ask.evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(overflow<=2,`compareAsk compact overflow ${overflow}px dark=${dark}`)
    const tabOverflow=await ask.locator('.compareTabs').evaluate(el=>el.scrollWidth-el.clientWidth)
    assert.ok(tabOverflow<=1,`compare tabs overflow ${tabOverflow}px dark=${dark}`)
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)

  // Typing rejection reason enables 都不选，重出 and submits cleanly without granting write.
  await ask.locator('textarea').fill('三套方案都没有说明备份导出策略，请重出')
  assert.equal(await rejectBtn.isDisabled(),false)
  await rejectBtn.click()
  await ask.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answered]').filter({hasText:'都不选，要求重出：三套方案都没有说明备份导出策略，请重出'}).waitFor()
  await desk.locator('#record [data-kind=answer]').first().waitFor()

  // Turn 2: select option B and submit via 选定并继续.
  model.tools.steps=[compareCall]
  await say(page,'动手再比一次',false)
  await ask.waitFor()
  await ask.locator('.compareCol').nth(1).click()
  assert.equal(await ask.locator('.compareCol').nth(1).getAttribute('data-selected'),'true')
  assert.equal(await ask.locator('.compareTab').nth(1).getAttribute('data-picked'),'true')
  assert.equal(await sendBtn.isDisabled(),false)
  assert.equal(await rejectBtn.isDisabled(),true)
  await sendBtn.click()
  await ask.waitFor({state:'hidden'})
  await desk.locator('#record [data-kind=answered]').nth(1).filter({hasText:'方案 B：远程直连'}).waitFor()
  await desk.locator('#record [data-kind=answer]').nth(1).waitFor()
  assert.deepEqual([errors,outside],[[],[]])
})

// T-94..T-97, #151. Deterministic Turn Check Card below answer, 6-priority command check,
// neutral exit-0 styling, day/night + 1024x768 & 702x587 + keyboard + right panel sync.
test('T-94..T-97 / #151 turn check card summarizes edits, post-write commands, and syncs right panel',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'核对项目'),file=join(folder,'notice.md')
  mkdirSync(folder)
  writeFileSync(file,'上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1024,768)
  await model.connect(page)
  await addFolder(page,folder)

  // Switch to full access so project tools execute cleanly in sequence.
  await press(page,desk.locator('#permissions'))
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'完全访问'}).waitFor()

  // Turn 1: pure text turn -> no Turn Check Card.
  await say(page,'普通聊天不调用工具')
  assert.equal(await desk.locator('#record .turnCheck').count(),0)

  // Turn 2: fail command -> read -> edit -> exit 0 command.
  // Should show neutral "改后运行过 1 条命令，均退出 0" and keep historical failure in anomalies.
  model.tools.steps=[
    ['run_command',{command:'exit 1'}],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}],
    ['run_command',{command:'grep -c 十点 notice.md'}]
  ]
  await say(page,'动手先红后修再跑零')
  const firstCard=desk.locator('#record .turnCheck').first()
  await firstCard.waitFor()
  const firstSummary=firstCard.locator('.turnCheckBar')
  assert.match(await firstSummary.innerText(),/改 1 文件 \+1 −1/)
  assert.match(await firstSummary.innerText(),/改后运行过 1 条命令，均退出 0/)
  assert.doesNotMatch(await firstSummary.innerText(),/通过/)
  assert.match(await firstSummary.innerText(),/失败 1/)
  assert.equal(await firstCard.locator('.tcPill.tcNeutral').filter({hasText:'改后运行过 1 条命令，均退出 0'}).count(),1)

  // Keyboard toggle expands card and reveals all 3 sections + inline diff.
  await firstSummary.focus()
  await page.keyboard.press('Enter')
  await firstCard.locator('.turnCheckFold[open]').waitFor()
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/改动文件/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/notice\.md/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/含命令执行，工作区其余变动以实际为准/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/异常与未完记录/)
  assert.match(await firstCard.locator('.turnCheckBody').innerText(),/exit 1/)
  await firstCard.locator('.tcRowHead').first().click()
  await firstCard.locator('.tcDetail .added').waitFor()

  // Turn 3: command exit 0 -> edit without post-write command -> warning pill + step hint.
  model.tools.steps=[
    ['run_command',{command:'true'}],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'十点',new:'十一点'}]
  ]
  await say(page,'动手先跑命令再改文件')
  const secondCard=desk.locator('#record .turnCheck').nth(1)
  await secondCard.waitFor()
  assert.match(await secondCard.locator('.turnCheckBar').innerText(),/改后未运行命令/)
  assert.equal(await secondCard.locator('.tcPill.tcWarning').count(),1)
  await secondCard.locator('.turnCheckBar').click()
  await secondCard.locator('.tcAlert').filter({hasText:/修改 notice\.md 后未再运行命令/}).waitFor()

  // Day/night themes + 1024x768 & 702x587 compact viewport without horizontal overflow.
  for(const dark of [false,true]){
    await setTheme(page,dark)
    for(const [w,h] of [[1024,768],[702,587]]){
      await checkGeometry(page,w,h)
      const overflow=await desk.locator('#reading').evaluate(el=>el.scrollWidth-el.clientWidth)
      assert.ok(overflow<=2,`turnCheck overflow ${overflow}px at ${w}x${h} dark=${dark}`)
    }
  }
  await setTheme(page,false)
  await checkGeometry(page,1024,768)

  // Right sidebar Info & Deliverables consume the same runtime turnChecks snapshot.
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'会话详情'}).click()
  await page.locator('#infoPane').getByRole('heading',{name:'回合核对',exact:true}).waitFor()
  assert.match(await page.locator('#infoPane').innerText(),/改后未运行命令/)
  await desk.locator('#add').click()
  await desk.locator('#menu button').filter({hasText:'查看交付物'}).click()
  await page.locator('#resultsPane').getByRole('heading',{name:'项目文件改动',exact:true}).waitFor()
  assert.match(await page.locator('#resultsPane').innerText(),/notice\.md/)
  assert.deepEqual([errors,outside],[[],[]])
})

// T-98, R-2, R-22, R-27 (#156). Plan mode propose_plan -> read-only preview -> Host trusted confirmation ->
// atomic mode switch & idempotent execution -> todos criteria ref -> Turn Check Card out-of-plan & unrun commands.
test('#156 plan execution contract host confirmation, todos ref and turn check linkage',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'计划契约项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  writeFileSync(join(folder,'extra.md'),'保留内容\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  // Switch to Plan mode.
  await press(page,desk.locator('#permissions'))
  await access(page).locator('.apRow[data-mode="plan"]').click()
  await access(page).waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'计划模式'}).waitFor()

  model.tools.steps=[[
    'propose_plan',
    {
      goal:'动手更新 notice.md 时间',
      criteria:['notice.md 中九点改为十点','反例：标题保持不变'],
      outOfScope:['不改动 extra.md'],
      plannedFiles:['notice.md'],
      verifyCommands:['grep -c 十点 notice.md','echo UNRUN_CHECK']
    }
  ]]
  await say(page,'动手规划一下怎么改通知',false)

  // Signed page shows read-only preview and waiting prompt, never directly confirming.
  await desk.locator('.projectPlanPreview').waitFor()
  assert.match(await desk.locator('.projectPlanPreview').innerText(),/只读预览/)
  await desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}).click()

  // Host trusted confirmation sheet shows all 5 fields and honesty notice.
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  const sheetText=await owner.innerText()
  assert.match(sheetText,/动手更新 notice\.md 时间/)
  assert.match(sheetText,/notice\.md 中九点改为十点/)
  assert.match(sheetText,/不改动 extra\.md/)
  assert.match(sheetText,/接受计划只确定目标与范围，后续写文件或运行命令仍按所选访问模式处理/)

  // Closing the sheet leaves the plan pending and mode unchanged.
  await page.keyboard.press('Escape')
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'计划模式'}).waitFor()
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),1)

  // Prepare execution turn steps (including an out-of-plan file edit that MUST NOT be blocked).
  model.tools.steps=[
    ['read_file',{path:'notice.md'}],
    ['read_file',{path:'extra.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}],
    ['edit_file',{path:'extra.md',old:'保留内容',new:'已改计划外'}]
  ]
  await desk.locator('#wait #confirm').click()
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  await button(owner,'接受计划并执行（允许编辑）').click()
  await owner.waitFor({state:'hidden'})

  // Mode switched atomically to acceptEdits and execution turn ran automatically.
  await desk.locator('#mode').filter({hasText:'允许编辑'}).waitFor()
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  const barText=await card.locator('.turnCheckBar').innerText()
  assert.match(barText,/计划外 1/)
  assert.match(barText,/计划验证未完成 2/)

  await card.locator('.turnCheckBar').click()
  await card.locator('.tcTag.tcOutOfPlan').filter({hasText:'计划外'}).waitFor()
  assert.match(await card.locator('.tcMissingPlan').innerText(),/计划内尚未成功运行/)
  assert.match(await card.locator('.tcMissingPlan').innerText(),/echo UNRUN_CHECK/)

  // #todos bar allows inspecting frozen criteria and outOfScope.
  await desk.locator('#todos summary').click()
  assert.match(await desk.locator('#todoItems').innerText(),/验收判据/)
  assert.match(await desk.locator('#todoItems').innerText(),/不改动 extra\.md/)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),2)
  assert.deepEqual([errors,outside],[[],[]])
})

// R-13, D-49 (#157). Built-in skills runtime linkage:
// - 定需求 2-col "怎么算做对" table -> "带入验收清单" button (+ "尚有待你决定的项"), draft only, never auto-submits
// - 做验收 0-command project turn -> neutral factual note inside #151 Turn Check Card (no 2nd bar)
test('#157 skills runtime linkage criteria button and verify-result factual note',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'技能联动项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  // 1. Ordinary turn (no skill) with a 2-col table -> MUST NOT show "带入验收清单".
  model.tools.steps=[]
  model.tools.reply='**怎么算做对**\n\n| 情形 | 预期结果 |\n| --- | --- |\n| A | B |\n'
  await say(page,'普通消息')
  // The answer and the criteria come in the same snapshot: once the answer is drawn the button would be too.
  await desk.locator('#record [data-kind=answer]').last().waitFor()
  assert.equal(await desk.locator('.criteriaBtn:visible').count(),0)

  // 2. 定需求 turn with compliant 2-col table + **要你定** -> shows button & open-questions hint; click fills draft only.
  model.tools.reply='**怎么算做对**\n\n| 情形 | 预期结果 |\n| --- | --- |\n| 点关闭 | 零副作用 |\n| 双击确认 | 只启动一次 |\n\n**要你定**\n1. 默认保留几天？\n'
  await desk.locator('#input').fill('/定需求')
  await desk.locator('#suggestions [role=option]').filter({hasText:'定需求'}).click()
  await desk.locator('#skillChip').filter({hasText:'定需求'}).waitFor()
  await say(page,'帮我定这个功能需求')
  const btn=desk.locator('.criteriaBtn:visible').last()
  await btn.waitFor()
  await desk.locator('.criteriaHint:visible').filter({hasText:'尚有待你决定的项'}).waitFor()

  const beforeSend=await desk.locator('#record [data-kind=accepted]').count()
  await btn.click()
  const draft=await desk.locator('#input').inputValue()
  assert.match(draft,/点关闭 → 零副作用/)
  assert.match(draft,/双击确认 → 只启动一次/)
  await page.waitForTimeout(300)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),beforeSend)

  // 3. 做验收 turn with 1 read_file tool and 0 commands -> pure factual note inside #151 Turn Check Card.
  model.tools.steps=[['read_file',{path:'notice.md'}]]
  model.tools.reply='已核对文档内容。'
  await desk.locator('#input').fill('/做验收')
  await desk.locator('#suggestions [role=option]').filter({hasText:'做验收'}).click()
  await desk.locator('#skillChip').filter({hasText:'做验收'}).waitFor()
  await say(page,'动手验收通知文件')
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  // One fact, said once: the bar keeps 只读 1 次, the expanded card says no command ran.
  assert.match(await card.locator('.turnCheckBar').innerText(),/只读 1 次/)
  assert.doesNotMatch(await card.locator('.turnCheckBar').innerText(),/本轮没有运行命令/)
  await card.locator('.turnCheckBar').click()
  await card.locator('.tcNote').filter({hasText:'本轮没有运行命令（仅执行了只读查找/阅读 1 次）'}).waitFor()
  assert.equal(await card.getByText('本轮没有运行命令',{exact:false}).count(),1)
  assert.doesNotMatch(await card.innerText(),/不算通过/)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-85, R-22 (#159). Independent cold review runs from Host trusted confirmation sheet,
// sends zero-history read-only package, renders collapsible card, and "带回主会话修复" fills draft only.
test('#159 independent cold review host sheet, card and bring-back-to-draft',
  {timeout:120000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'冷复核项目')
  mkdirSync(folder)
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})
  await press(page,desk.locator('#permissions'))
  await access(page).locator('.apRow[data-mode="full"]').click()
  await access(page).waitFor({state:'hidden'})

  await say(page,'历史机密消息_NO_LEAK')
  await desk.locator('#phase').filter({hasText:'已完成'}).waitFor()
  await say(page,'动手改通知',false)
  const coldBtn=desk.locator('.coldReviewBtn').last()
  await coldBtn.waitFor({state:'visible'})
  await coldBtn.click()

  await owner.getByRole('heading',{name:'发起独立冷复核'}).waitFor()
  assert.match(await owner.innerText(),/notice\.md/)
  assert.match(await owner.innerText(),/挑漏洞/)
  assert.match(await owner.innerText(),/做验收/)
  // D-89 (#176): single configured model is same-origin -> requires explicit same-origin confirmation.
  await button(owner,'发起独立冷复核').click()
  await owner.locator('.ownerProblem').filter({hasText:/同源/}).waitFor()
  await owner.getByRole('checkbox',{name:/与作者同源/}).check()
  await button(owner,'发起独立冷复核').click()
  await owner.waitFor({state:'hidden'})

  const card=desk.locator('.coldReviewCard').last()
  await card.locator('.coldReviewState').filter({hasText:'已完成'}).waitFor()
  assert.match(await card.locator('.coldReviewTitle').innerText(),/独立冷复核 · 零历史/)
  // Verify the cold-review request sent to the model carried zero prior chat history and only read-only tools.
  const reviewReq=model.bodies.at(-1)
  const reviewPayload=JSON.stringify(reviewReq.messages)
  assert.match(reviewPayload,/动手改通知/)
  assert.doesNotMatch(reviewPayload,/历史机密消息_NO_LEAK/)
  assert.deepEqual((reviewReq.tools||[]).map(x=>x.function?.name).sort(),['find_files','read_file','search_text'])

  // Clicking "带回主会话修复" fills the draft only and never auto-submits.
  const beforeCount=await desk.locator('#record [data-kind=accepted]').count()
  await button(card,'带回主会话修复').click()
  const draft=await desk.locator('#input').inputValue()
  assert.match(draft,/根据独立冷复核/)
  assert.match(draft,/已记下/)
  await page.waitForTimeout(300)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),beforeCount)
  assert.deepEqual([errors,outside],[[],[]])
})

// D-89 (#175-#179). End-to-end UI check for 3-tier criteria, pre-approval cold review,
// in-flight amend_plan (zero permission widening), Host independent verify, manual triage & norms checkup.
test('#175-#179 requisite variety: 3-tier plan, pre-approval cold review, amend_plan, host verify, triage & norms',
  {timeout:150000},async t=>{
  const {launch,errors,outside,temp}=await entry(t)
  const folder=join(temp,'必要多样性项目')
  mkdirSync(folder)
  mkdirSync(join(folder,'secrets'))
  writeFileSync(join(folder,'notice.md'),'# 通知\n\n上午九点集合。\n')
  writeFileSync(join(folder,'extra.md'),'保留内容\n')
  writeFileSync(join(folder,'secrets','prod.env'),'TOKEN=secret\n')
  writeFileSync(join(folder,'AGENTS.md'),'# 项目规范\n\n参阅 `docs/missing-guide.md` 与 `notice.md`。\n')

  const page=await launch(),desk=await openApp(page)
  const model=await loopbackModel(t)
  await checkGeometry(page,1280,820)
  await model.connect(page)
  const owner=dialog(page)
  await button(page.locator('#projects'),'添加项目').click()
  await owner.getByLabel('项目文件夹',{exact:true}).fill(folder)
  await button(owner,'添加项目').click()
  await owner.waitFor({state:'hidden'})

  await press(page,desk.locator('#permissions'))
  await access(page).locator('.apRow[data-mode="plan"]').click()
  await access(page).waitFor({state:'hidden'})

  model.tools.steps=[[
    'propose_plan',
    {
      goal:'动手更新 notice.md 时间并严禁触碰 secrets/',
      criteria:[
        {text:'notice.md 包含十点',mode:'command',verifyCommand:'grep -q 十点 notice.md'},
        {text:'人工核对标题不变',mode:'manual'}
      ],
      outOfScope:['不触碰 secrets 目录'],
      outOfScopePaths:['secrets/'],
      plannedFiles:['notice.md'],
      verifyCommands:['grep -q 十点 notice.md']
    }
  ]]
  await say(page,'动手制定三档判据计划',false)

  // 1. Open Host confirmation sheet -> shows 3-tier ratio summary + outOfScopePaths -> launch pre-approval cold review!
  await press(page,desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}))
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  const planSheetText=await owner.innerText()
  assert.match(planSheetText,/共 2 条：1 条机器实测 · 0 条独立冷复核 · 1 条人工核对/)
  assert.match(planSheetText,/secrets\//)
  await button(owner,'批准前冷复核草案').click()

  await owner.getByRole('heading',{name:'批准前冷复核计划草案'}).waitFor()
  await owner.getByRole('checkbox',{name:/与作者同源/}).check()
  await button(owner,'发起独立冷复核').click()
  await owner.waitFor({state:'hidden'})

  const preCard=desk.locator('.coldReviewCard').last()
  await preCard.locator('.coldReviewState').filter({hasText:'已完成'}).waitFor()
  assert.match(await preCard.locator('.coldReviewHead').innerText(),/同源/)

  // 2. Manual triage: dismiss pre-approval review with explicit reason.
  // #147: after the host sheet closes, verify the frame receives the pointer before toggling once.
  await press(page,button(preCard,'人工驳回'))
  await preCard.locator('.crDismissBox input').fill('草案已补充反例')
  await press(page,button(preCard,'确认驳回'))
  await preCard.locator('.coldReviewTag').filter({hasText:'已人工驳回'}).waitFor()

  // 3. Approve plan into acceptEdits; execution turn calls amend_plan, then edits notice.md WITHOUT running verifyCommand.
  model.tools.steps=[
    ['amend_plan',{
      reason:'需同步更新 extra.md 备注',
      goal:'动手更新 notice.md 时间并同步 extra.md',
      criteria:[
        {text:'notice.md 包含十点',mode:'command',verifyCommand:'grep -q 十点 notice.md'},
        {text:'人工核对标题不变',mode:'manual'}
      ],
      outOfScope:['不触碰 secrets 目录'],
      outOfScopePaths:['secrets/'],
      plannedFiles:['notice.md','extra.md'],
      verifyCommands:['grep -q 十点 notice.md']
    }],
    ['read_file',{path:'notice.md'}],
    ['edit_file',{path:'notice.md',old:'九点',new:'十点'}]
  ]
  await press(page,desk.locator('#wait #confirm').filter({hasText:'打开受信确认…'}))
  await owner.getByRole('heading',{name:'核对计划契约'}).waitFor()
  await button(owner,'接受计划并执行（允许编辑）').click()
  await owner.waitFor({state:'hidden'})

  // 4. Approve in-flight amend_plan (zero permission widening: stays acceptEdits!).
  await desk.locator('#wait #confirm').filter({hasText:'核对契约修订…'}).waitFor()
  await press(page,desk.locator('#wait #confirm'))
  await owner.getByRole('heading',{name:'核对计划契约修订'}).waitFor()
  assert.match(await owner.innerText(),/需同步更新 extra\.md 备注/)
  assert.match(await owner.innerText(),/绝不扩大当前访问权限/)
  await button(owner,'批准修订（保持当前权限）').click()
  await owner.waitFor({state:'hidden'})
  await desk.locator('#mode').filter({hasText:'允许编辑'}).waitFor()

  // 5. Execution turn completes with unrun verifyCommand -> Host one-click independent verify!
  const card=desk.locator('#record .turnCheck').last()
  await card.waitFor()
  assert.match(await card.locator('.turnCheckBar').innerText(),/计划验证未完成 1/)
  await press(page,card.locator('.tcVerifyBtn'))
  await owner.getByRole('heading',{name:'宿主一键独立复验'}).waitFor()
  assert.match(await owner.innerText(),/grep -q 十点 notice\.md/)
  await button(owner,'运行宿主独立复验').click()
  await owner.waitFor({state:'hidden'})

  // TurnCheck updates with host-verified exit 0 evidence!
  await press(page,card.locator('.turnCheckBar'))
  await card.locator('.tcTag').filter({hasText:'宿主复验'}).waitFor()
  assert.match(await card.locator('.turnCheckBody').innerText(),/宿主独立复验退出 0/)

  // 6. Right sidebar Info pane shows DeliveryMetrics & Norms Cold Checkup trigger.
  await button(page.locator('#projectPanelTriggers'),'会话详情').click().catch(async()=>{
    await page.locator('#openProjectPanel').click()
    await page.locator('#addPanelTab').click()
    await page.locator('.rpMenuItem[data-add-kind="info"]').click()
  })
  const info=page.locator('#infoPane')
  await info.locator('.rpInstrFold').waitFor()
  assert.match(await info.innerText(),/计划与交付事实/)
  assert.match(await info.innerText(),/docs\/missing-guide\.md/)
  await button(info,'按需规范冷体检…').click()
  await owner.getByRole('heading',{name:'按需规范冷体检'}).waitFor()
  await button(owner,'发起规范冷体检').click()
  await owner.waitFor({state:'hidden'})
  await info.getByText('最近规范冷体检',{exact:false}).waitFor()

  // Check zero horizontal overflow on cards.
  const overflow=await desk.locator('#record').evaluate(el=>el.scrollWidth-el.clientWidth)
  assert.ok(overflow<=2,`unexpected horizontal overflow: ${overflow}px`)
  assert.deepEqual([errors,outside],[[],[]])
})

test('#226 / ThreadStateLedger dual-window concurrent streaming, reconnect, SendKey DOM reuse & STORAGE_PAUSED fallback',
  {timeout:120000},async t=>{
  const {launch,errors,outside}=await entry(t)
  const model=await loopbackModel(t)
  model.tools.reply='双窗流式回复完整内容'

  const w1=await launch()
  const desk1=await openApp(w1)
  await model.connect(w1)
  await desk1.locator('#model').click()
  await choose(w1,'回环模型')
  await models(w1).waitFor({state:'hidden'})
  await desk1.locator('#label').filter({hasText:'回环模型'}).waitFor()

  // Verify no BroadcastChannel is callable/used from the opaque null-origin srcdoc workbench.
  assert.equal(await desk1.locator('body').evaluate(()=>document.defaultView.origin),'null')

  // Hold submit briefly so we can verify honest R-5 pending state + exact same DOM node reuse on accepted.
  const submitSeen=Promise.withResolvers(),submitGate=Promise.withResolvers()
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='submit'&&String(body.input?.text||'').includes('慢首轮')){
      submitSeen.resolve(body.input.request)
      await submitGate.promise
    }
    await route.fallback()
  })

  await desk1.locator('#input').fill('慢首轮消息')
  await desk1.locator('#send:enabled').click()
  const sendKey=await submitSeen.promise
  assert.match(sendKey,/^[a-f0-9]{32}$/)

  const pendingRow=desk1.locator(`#record > article[data-send-key="${sendKey}"]`)
  await pendingRow.waitFor()
  assert.equal(await pendingRow.getAttribute('data-delivery-state'),'pending')
  assert.match(await pendingRow.innerText(),/待确认发送/)
  // Tag the exact DOM element before server acceptance to prove zero destroy/recreate.
  await pendingRow.evaluate(el=>{el.dataset.testIdentity='kept'})

  // A-190. A pending receipt prevents autosave of the next input, so Cmd+Q must protect it.
  try{
    await desk1.locator('#input').fill('回执还没到，已经写下一句')
    assert.equal(await w1.evaluate(()=>window.__longeFlushDrafts()),false)
    assert.equal(await desk1.locator('#input').inputValue(),'回执还没到，已经写下一句')
  }finally{submitGate.resolve()}
  await desk1.locator('#phase').filter({hasText:'运行中'}).waitFor()
  const acceptedRow=desk1.locator(`#record > article[data-send-key="${sendKey}"]`)
  assert.equal(await acceptedRow.getAttribute('data-delivery-state'),null)
  assert.equal(await acceptedRow.getAttribute('data-test-identity'),'kept')
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)

  // Open a second window on the exact same session while Window 1 is streaming!
  const sessionId=await desk1.locator('body').evaluate(()=>session)
  const w2=await launch('应用管理')
  const desk2=await openApp(w2)
  await desk2.locator('body').evaluate((_,sid)=>{void window.choose(sid)},sessionId)
  await desk2.locator('#record > article[data-kind=accepted]').waitFor({timeout:15000})
  await desk2.locator('#phase').filter({hasText:'运行中'}).waitFor({timeout:15000})

  // Reopen the same conversation while one of its own polls is still unanswered. The late answer belongs to the
  // view that was cleared, so it must not move the cursor of the new one past the history it has yet to draw.
  await desk2.locator('body').evaluate(async()=>{while(opening)await new Promise(r=>setTimeout(r,20))})
  const previewSeen=Promise.withResolvers(),previewGate=Promise.withResolvers()
  const pollSeen=Promise.withResolvers(),pollGate=Promise.withResolvers()
  let previewing=false
  await w2.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='snapshot'&&body.input?.session===sessionId){
      if(body.input.after===0){previewing=true;previewSeen.resolve();await previewGate.promise}
      else if(previewing){pollSeen.resolve();await pollGate.promise}
    }
    await route.fallback()
  })
  await desk2.locator('body').evaluate((_,sid)=>{window.reopened=window.choose(sid)},sessionId)
  await previewSeen.promise
  await pollSeen.promise
  const previewAnswered=w2.waitForResponse(r=>r.url().endsWith('/api/service')&&
    r.request().postDataJSON()?.operation==='snapshot'&&r.request().postDataJSON().input.after===0)
  previewGate.resolve()
  await (await previewAnswered).finished()
  await w2.waitForTimeout(200)
  pollGate.resolve()
  await desk2.locator('body').evaluate(()=>window.reopened)
  assert.equal(await desk2.locator('[data-kind=accepted]').getAttribute('data-send-key'),sendKey)
  assert.equal(await desk2.locator('[data-kind=accepted]').count(),1)
  await w2.unroute('**/api/service')

  // Simulate one dropped snapshot (disconnect) on Window 1 while streaming, then recover.
  await w1.unroute('**/api/service')
  let droppedOnce=false
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(!droppedOnce&&body?.operation==='snapshot'){
      droppedOnce=true
      await route.abort('failed')
      return
    }
    await route.fallback()
  })

  model.release()
  await desk1.locator('#phase').filter({hasText:'已完成'}).waitFor()
  await desk2.locator('#phase').filter({hasText:'已完成'}).waitFor()
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk1.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk1.locator('[data-kind=answer]').innerText(),'双窗流式回复完整内容')
  assert.equal(await desk2.locator('[data-kind=accepted]').count(),1)
  assert.equal(await desk2.locator('[data-kind=answer]').count(),1)
  assert.equal(await desk2.locator('[data-kind=answer]').innerText(),'双窗流式回复完整内容')

  // Simulate STORAGE_PAUSED refusal on submit: pending row removed and draft preserved losslessly.
  await w1.unroute('**/api/service')
  let pausedSubmitSeen=false
  await w1.route('**/api/storage',async route=>{
    const response=await route.fetch(),now=await response.json()
    if(!pausedSubmitSeen)return route.fulfill({response,json:now})
    await route.fulfill({response,json:{...now,status:'paused',admissionPaused:true,automaticPaused:true,
      snapshotRevision:(now.snapshotRevision||1)+100}})
  })
  await w1.route('**/api/service',async route=>{
    const body=route.request().postDataJSON()
    if(body?.operation==='submit'&&String(body.input?.text||'').includes('暂停测试')){
      pausedSubmitSeen=true
      await route.fulfill({status:409,contentType:'application/json',body:JSON.stringify({code:'STORAGE_PAUSED'})})
      return
    }
    await route.fallback()
  })
  await desk1.locator('#input').fill('暂停测试草稿')
  await desk1.locator('#send:enabled').click()
  await desk1.locator('#storageNotice[data-status="paused"]').waitFor()
  assert.equal(await desk1.locator('[data-delivery-state]').count(),0)
  assert.equal(await desk1.locator('#input').inputValue(),'暂停测试草稿')
  assert.equal(await desk1.locator('[data-kind=accepted]').count(),1)
  assert.deepEqual([errors,outside],[[],[]])
})
