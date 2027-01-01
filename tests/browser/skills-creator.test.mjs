import assert from 'node:assert/strict'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { press } from './apps-harness.mjs'
import { app, row, button, choose, entry, loopbackModel, management, models, openApp, say, shot } from './workbench-harness.mjs'

// Skills S-8, A-29 / A-30. Real signed applications, real Host, synthetic HOME and a local model.
async function setup(t,seed) {
  const home = mkdtempSync(join(tmpdir(),'longe-skill-creator-'))
  t.after(() => rmSync(home,{recursive:true,force:true}))
  seed?.(home)
  const own = await entry(t,{HOME:home,LONGE_DEV_PORT:'0'})
  const page = await own.launch(), desk = await openApp(page)
  return {...own,page,desk}
}

async function openLibrary(page) {
  if (!await page.locator('#library').isVisible()) await management(page)
  await button(row(page,'技能库'),'打开').click({timeout:30000})
  const library = app(page)
  await library.locator('#count').filter({hasText:/^\d+$/}).waitFor()
  return library
}

test('S-8 A-29 A-30 / creation leaves the old draft intact and only the owner imports the proposed skill', {timeout:180000}, async t => {
  const {page,desk,errors,outside} = await setup(t)
  const model = await loopbackModel(t)
  const markdown = '---\nname: weekly-brief\ndescription: 按负责人写一份周报。\n---\n# 本周进度\n\n只列已经完成的工作。\n'
  model.tools.steps = [['propose_skill',{markdown}]]
  await model.connect(page)
  const input = desk.locator('#input'), previous = '上次还没写完的草稿\n请保留这一行。'
  await input.fill(previous)
  await desk.locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  const library = await openLibrary(page)
  const initial = await library.locator('#count').textContent()
  await press(page,button(library,'创建技能'))
  await desk.locator('#skillChip').filter({hasText:'skills-creator'}).waitFor()
  assert.equal(await desk.locator('#agentLabel').innerText(),'Longe Agent')
  assert.equal(await input.inputValue(),'')
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),0)
  assert.equal(model.bodies.length,0)
  await say(page,'动手写一个按负责人整理记录的技能')
  const proposal = desk.locator('#record [data-kind=skillProposed]')
  await button(proposal,'查看并导入').waitFor()
  assert.equal(await proposal.locator('pre').textContent(),markdown)
  assert.ok(model.bodies.some(body=>body.tools?.some(tool=>tool.function.name==='propose_skill')))
  await shot(page,'skill-proposal')
  await button(proposal,'暂不导入').click()
  await proposal.getByRole('status').filter({hasText:'草稿保留'}).waitFor()
  await proposal.locator('summary').click()
  await button(proposal,'查看并导入').click()
  const confirm = library.locator('#bar').getByRole('button',{name:/^(确认)?导入/})
  await confirm.waitFor()
  assert.equal(await library.locator('#count').textContent(),initial)
  await library.locator('#sheet').filter({hasText:'只列已经完成的工作。'}).waitFor()
  await press(page,confirm)
  await library.locator('#count').filter({hasText:new RegExp('^'+(Number(initial)+1)+'$')}).waitFor()

  await management(page)
  await button(row(page),'打开').click()
  await input.fill('/weekly-brief')
  await desk.locator('#suggestions .fromLibrary').filter({hasText:'weekly-brief'}).waitFor()
  await input.press('Enter')
  await desk.locator('#skillChip').filter({hasText:'weekly-brief'}).waitFor()
  await page.locator('#newSession').click()
  await desk.locator('#toast').filter({hasText:'已找回'}).waitFor()
  assert.equal(await input.inputValue(),previous)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})

test('S-8 A-29 / a fresh window opens the creator, then losing the wire selects no fallback skill', {timeout:120000}, async t => {
  const {launch,errors,outside} = await setup(t)
  const page = await launch('应用管理')
  const library = await openLibrary(page)
  await press(page,button(library,'创建技能'))
  const desk = app(page)
  await desk.locator('#skillChip').filter({hasText:'skills-creator'}).waitFor()
  await management(page)
  await page.getByRole('button',{name:/^撤回，Agent 工作台用技能库/}).click()
  await page.locator('#note').filter({hasText:'已撤回'}).waitFor()
  await openLibrary(page)
  await press(page,button(library,'创建技能'))
  await desk.locator('#banner').filter({hasText:'检查工作台与技能库的接线'}).waitFor()
  assert.equal(await desk.locator('#skillChip').isVisible(),false)
  assert.equal(await desk.locator('#record [data-kind=accepted]').count(),0)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})

// R-13. The model judges the numbered source. The resulting link and digest come from Longe.
test('S-9 A-32 A-33 A-34 / one click produces a review in the workbench and opens the exact local copy', {timeout:180000}, async t => {
  const original = '---\nname: meeting-notes\ndescription: 汇总会议。\n---\n# 整理会议\n'+
    '只列原文中有依据的结论。\n'.repeat(3)
  let source
  const {page,desk,errors,outside} = await setup(t,home => {
    const directory = join(home,'.claude','skills','meeting-notes')
    mkdirSync(directory,{recursive:true})
    source = join(directory,'SKILL.md')
    writeFileSync(source,original)
  })
  const model = await loopbackModel(t)
  model.tools.skillReview = true
  model.tools.steps = [['review_local_skills',{}],['read_local_skill',{ref:1}],['publish_skill_review',{
    summary:'同一条要求写了三次。',findings:[{ref:1,action:'improve',reason:'核对原文的要求重复。',suggestion:'只保留一次。'}]
  }]]
  await model.connect(page)
  // A-32. An available model is not a selection. No local data is sent until the user chooses one.
  await press(page,button(desk,'审查本机技能'))
  await models(page).waitFor()
  assert.equal(model.bodies.length,0)
  await choose(page,'回环模型')
  await models(page).waitFor({state:'hidden'})
  await desk.locator('#label').filter({hasText:'回环模型'}).waitFor()
  const input = desk.locator('#input')
  await input.fill('这段草稿不能随审查发送')
  await press(page,button(desk,'审查本机技能'))
  await desk.locator('#banner').filter({hasText:'已为你保留'}).waitFor()
  assert.equal(await input.inputValue(),'这段草稿不能随审查发送')
  assert.equal(model.bodies.length,0)
  await desk.locator('#hideError').click()
  await input.fill('')
  await press(page,button(desk,'审查本机技能'))
  const report = desk.locator('[data-kind="skillReviewed"]')
  await report.getByText('meeting-notes',{exact:true}).waitFor()
  await report.locator('.reviewImprove:enabled').waitFor()
  await shot(page,'skill-review')
  assert.match(await report.innerText(),/已读完正文 1 份/)
  assert.equal(await report.getByRole('link').getAttribute('href'),'longe://app/ai.longe.skills')
  await press(page,button(report,'建议改进 1'))
  assert.equal(await button(report,'建议改进 1').getAttribute('aria-pressed'),'true')
  assert.equal(await report.locator('li:visible').count(),1)
  await press(page,button(report,'去技能库查看'))
  const library = app(page)
  await library.locator('#sheet h2').filter({hasText:'meeting-notes'}).waitFor()
  assert.equal(readFileSync(source,'utf8'),original)
  const count = Number(await library.locator('#count').innerText())
  const back = async () => {
    await management(page)
    await button(row(page),'打开').click()
    await report.locator('.reviewImprove:enabled').waitFor()
  }
  await back()
  const markdown = original.replace('meeting-notes','concise-notes').replace(/(只列.*\n){3}/,'只列原文中有依据的结论。\n')
  model.tools.steps = [['review_local_skills',{}],['read_local_skill',{ref:1}],['propose_skill',{markdown}]]
  await press(page,button(report,'帮我改进'))
  const proposal = desk.locator('[data-kind="skillProposed"]')
  await button(proposal,'查看并导入').waitFor()
  assert.equal(await proposal.locator('pre').textContent(),markdown)
  await press(page,button(proposal,'查看并导入'))
  const confirm = button(library,'导入到工作台')
  await confirm.waitFor()
  assert.equal(Number(await library.locator('#count').innerText()),count)
  await press(page,confirm)
  await library.locator('#count').filter({hasText:new RegExp('^'+(count+1)+'$')}).waitFor()
  assert.equal(readFileSync(source,'utf8'),original)

  // A-34. Neither a same-name copy nor a new version can stand in for the reported original.
  await back()
  const copy = join(source,'..','..','copy')
  mkdirSync(copy)
  writeFileSync(join(copy,'SKILL.md'),original)
  writeFileSync(source,original+'已改过。\n')
  await press(page,button(report,'去技能库查看'))
  await library.locator('#note').filter({hasText:'报告中的技能已改变或找不到了'}).waitFor()
  assert.equal(await library.locator('#sheet h2').count(),0)
  await back()
  await press(page,report.getByRole('link'))
  await page.locator('#surface .appPane:not([hidden]) iframe[title="技能库"]').waitFor()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
