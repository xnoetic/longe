import assert from 'node:assert/strict'
import { test } from 'node:test'
import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import { act, app, begin, bench, fixture, manage, modal, press, row, shelf, shelved, ship, shots, take, until, visit } from './apps-harness.mjs'

// F-13, S-46, S-47 / R-44. What this build of Longe brings (the workbench, the skill library and Shiye Notes) and, after them, an
// application with a background program that came with the same Longe, as their owner meets them. What the Host decides
// about them is in tests/Longe.Host.Tests/BundledScenarios.cs (A-91 to A-94).
const desk = 'Agent 工作台', library = '技能', shiye = '笔记', calendar = '日历', whiteboard = '白板', ledger = '账本', github = 'GitHub', name = shelved
const offers = page => page.locator('#firstBundled:visible,#bundled:visible')
const confirm = async page => {
  await modal(page).locator('#actions .primary').click()
  await modal(page).waitFor({ state:'hidden' })
}
// Each application once: its state, version, receipts and generation.
const records = own => Object.fromEntries(own.run('./lg','api','state').applications.map(({ name,installation:i }) =>
  [name,[i.pending ? 'pending' : i.state,i.version,i.receiptCount,i.generation]]))
const settled = (own,state,which = name) => until(() => records(own)[which]?.[0] === state,which + ' is ' + state)
const installs = own => own.posts.filter(path => ['/api/preview','/api/trial','/api/actions'].includes(path))

test('S-46, A-91 / what else came with Longe follows the workbench once, without a question', { timeout:240000 }, async t => {
  const own = await begin(t)
  ship(own,'1.0.0')
  const host = await fixture(t,own,[shelf(own),'beside'])
  // From 应用管理 nothing is installed.
  let page = await host.start()
  assert.equal(await offers(page).innerText(),'打开工作台')
  assert.deepEqual(records(own),{})
  assert.deepEqual(installs(own),[])

  // From the Longe icon, in two windows at the same moment. Neither shows more than the workbench.
  const pages = await host.again('SIGTERM',{ home:true,windows:2 })
  await settled(own,'active')
  await settled(own,'active',shiye)
  await settled(own,'active',calendar)
  await settled(own,'active',whiteboard)
  await settled(own,'active',ledger)
  await settled(own,'active',github)
  const [first,second,third,fourth,fifth,sixth,seventh] = [desk,library,shiye,calendar,whiteboard,ledger,github].map(which => records(own)[which][1])
  assert.deepEqual(records(own),{
    [desk]:['active',first,1,1],
    [library]:['active',second,1,1],
    [shiye]:['active',third,1,1],
    [calendar]:['active',fourth,1,1],
    [whiteboard]:['active',fifth,1,1],
    [ledger]:['active',sixth,1,1],
    [github]:['active',seventh,1,1],
    [name]:['active','1.0.0',1,1]
  })
  assert.deepEqual(own.posts.filter(path => path === '/api/actions').length,8)
  for (page of pages) {
    // D-101. Bundled applications join the desk without navigating to management.
    await page.locator('#deskband .deskTile').filter({hasText:name}).waitFor({state:'attached'})
    assert.deepEqual(await page.evaluate(() => window.asked),[])
    assert.equal(await page.locator('#title').innerText(),desk)
    assert.equal(await page.locator('#note').isVisible(),false)
    await bench(page).locator('#input').waitFor()
  }
  // It is there to be used, like any other.
  await manage(page)
  assert.equal(await offers(page).count(),0)
  await visit(page,name)
  await app(page).getByLabel('一行笔记').fill('周二 买牛奶')
  await press(page,app(page).getByRole('button',{ name:'存下' }))
  await app(page).getByRole('status').filter({ hasText:'已存下' }).waitFor()

  const before = records(own)
  for (let i = 0; i < 2; i++) {
    page = await host.again('SIGTERM',{ home:true })
    await page.waitForTimeout(500)
    assert.deepEqual(records(own),before)
    assert.deepEqual(installs(own),[])
  }
  await host.end()
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('S-46, S-47, A-92, A-93 / one that did not come up, was uninstalled or has a new version waits for its owner', { timeout:300000 }, async t => {
  const own = await begin(t)
  // Someone who has worked with the workbench since before Longe brought one more application.
  await own.page.locator('#firstBundled').click()
  const input = bench(own.page).locator('#input')
  await input.waitFor({ timeout:60000 })
  await input.fill('先把周会的草稿写完')
  await bench(own.page).locator('#draft').filter({ hasText:'草稿已保存' }).waitFor()
  await settled(own,'active',library)
  await settled(own,'active',shiye)
  await settled(own,'active',calendar)
  await settled(own,'active',whiteboard)
  await settled(own,'active',ledger)
  await settled(own,'active',github)
  const workbench = records(own)[desk]

  // Its background program says nothing, so the trial takes as long as Longe waits for one.
  ship(own,'1.0.0','mute')
  const host = await fixture(t,own,[shelf(own),'beside'])
  let page = await host.start({ home:true })
  await until(async () => await bench(page).locator('#input').inputValue() === '先把周会的草稿写完','the draft is back')
  await settled(own,'pending')
  // Nobody asked for it, so nobody is told to check on it.
  await manage(page)
  await row(page,name).getByText('待安装').waitFor()
  assert.equal(await page.locator('#pending').isVisible(),false)
  await row(page,name).getByText('需修复').waitFor({ timeout:30000 })
  assert.deepEqual(await page.evaluate(() => window.asked),[])
  assert.equal(await page.locator('#note').isVisible(),false)
  assert.deepEqual(records(own)[desk],workbench)
  const failed = records(own)
  assert.deepEqual(failed[name],['repair',null,1,0])

  // A-93. The next start does not try it again. Its owner can, and hears what came of it.
  page = await host.again('SIGTERM',{ home:true })
  await page.waitForTimeout(500)
  assert.deepEqual(installs(own),[])
  assert.deepEqual(records(own),failed)
  await manage(page)
  assert.equal(await offers(page).innerText(),'随附应用')
  await take(page)
  await modal(page).getByText('上次没有装成，这次等于重新安装。').waitFor()
  await act(page,'取消')

  // The next Longe has it right. That is no reason to install it without its owner either.
  ship(own,'1.0.1')
  page = await host.again('SIGTERM',{ home:true })
  await page.waitForTimeout(500)
  assert.deepEqual(installs(own),[])
  await manage(page)
  await take(page)
  await confirm(page)
  await row(page,name).getByText('运行中').waitFor()
  assert.equal(await offers(page).count(),0)
  await visit(page,name)
  await app(page).getByLabel('一行笔记').fill('周三 交房租')
  await press(page,app(page).getByRole('button',{ name:'存下' }))
  await app(page).getByRole('status').filter({ hasText:'已存下' }).waitFor()

  // S-47. Uninstalled, it stays away, and what it kept is still here.
  await manage(page)
  const uninstall = async which => {
    await row(page,which).getByRole('button',{ name:'管理' + which }).click()
    await modal(page).getByRole('button',{ name:'卸载',exact:true }).click()
    await act(page,'确认卸载')
    await modal(page).waitFor({ state:'hidden' })
  }
  await uninstall(name)
  page = await host.again('SIGTERM',{ home:true })
  await page.waitForTimeout(500)
  assert.deepEqual(installs(own),[])
  assert.equal(records(own)[name][0],'removed')

  // Without the workbench there are two on offer. Each says what can be done with it.
  await manage(page)
  await uninstall(desk)
  await take(page)
  await modal(page).getByRole('heading',{ name:'随附应用' }).waitFor()
  const line = which => modal(page).locator('.relation').filter({ has:page.locator('.relationName',{ hasText:new RegExp('^' + which + '$') }) })
  for (const which of [desk,name])
    assert.equal(await line(which).locator('.relationMeta').innerText(),'已卸载，已保存的内容仍在本机。')
  assert.deepEqual(await modal(page).locator('.relation button').allInnerTexts(),['重新安装','重新安装'])
  await shots(page,'bundled-list','#modal')
  await modal(page).getByRole('button',{ name:'重新安装' + name }).click()
  await modal(page).getByRole('heading',{ name:'重新安装「' + name + '」' }).waitFor()
  await confirm(page)
  await row(page,name).getByText('运行中').waitFor()
  assert.equal(records(own)[desk][0],'removed')

  // R-44. A new version waits too, and what the earlier one kept is there afterwards.
  const key = own.find('dev.longe.worker.notes').key
  const notes = () => readdirSync(join(own.env.LONGE_DEV_HOME,'applications',key,'private')).filter(file => file.endsWith('.note'))
  assert.equal(notes().length,1)
  ship(own,'1.1.0')
  page = await host.again('SIGTERM')
  assert.equal(records(own)[name][1],'1.0.1')
  await take(page)
  assert.equal(await line(name).locator('.relationMeta').innerText(),'有新版，1.0.1 → 1.1.0。')
  await modal(page).getByRole('button',{ name:'升级' + name }).click()
  await modal(page).getByText('1.0.1 → 1.1.0',{ exact:true }).waitFor()
  await confirm(page)
  await until(() => records(own)[name][1] === '1.1.0','the new version is in')
  assert.equal(notes().length,1)
  // Only the workbench is left to take, so the list is skipped.
  await take(page)
  await modal(page).getByRole('heading',{ name:'重新安装「' + desk + '」' }).waitFor()
  await act(page,'取消')
  await host.end()
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})
