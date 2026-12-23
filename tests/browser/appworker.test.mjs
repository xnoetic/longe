import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { chmodSync, cpSync, existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { root } from '../../tools/lg/client.mjs'
import { act, app, begin, fixture, install, manage, modal, press, row, shots, stands, trusted, visit, wire, wireAct } from './apps-harness.mjs'

// S-40 to S-45 / R-37 to R-43. An application with a background program, as its owner meets it: real pages, the
// real Host and a real process. What goes wrong inside a call is in tests/Longe.Host.Tests/AppWorkerScenarios.cs.
const name = '后台随记'
const program = join(root,'tests/Longe.AppWorker.Sample/bin/Debug/net10.0')

// One version in the folder the fixture reads as Longe's own catalogue. `mode` makes it fail in one way.
function ship(own,version,mode) {
  const folder = join(own.dir,'shelf','notes'), source = join(root,'tests/applications/worker-notes')
  assert.ok(existsSync(join(program,'Longe.AppWorker.Sample.dll')),'Build tests/Longe.AppWorker.Sample first')
  mkdirSync(join(folder,'program'),{ recursive:true })
  for (const file of readdirSync(program).filter(f => f.endsWith('.dll'))) cpSync(join(program,file),join(folder,'program',file))
  if (mode) writeFileSync(join(folder,'program','mode.' + mode + '.dll'),mode)
  const manifest = JSON.parse(readFileSync(join(source,'longe-plugin.json'),'utf8'))
  writeFileSync(join(folder,'longe-plugin.json'),JSON.stringify({ ...manifest,version }))
  cpSync(join(source,'notes.html'),join(folder,'notes.html'))
}
const alive = pid => { try { process.kill(pid,0); return true } catch { return false } }
async function until(done,what) {
  for (let i = 0; !await done(); i++) {
    assert.ok(i < 300,'Still waiting: ' + what)
    await new Promise(go => setTimeout(go,50))
  }
}
const detail = async page => {
  await row(page,name).getByRole('button',{ name:'管理' + name }).click()
  await modal(page).getByRole('heading',{ name }).waitFor()
}
// The value beside a label in the detail.
const fact = (page,label) => modal(page).locator('dt',{ hasText:new RegExp('^' + label + '$') }).locator('xpath=following-sibling::dd[1]')
const says = (page,text) => modal(page).getByRole('status').filter({ hasText:text }).waitFor()
// Back to one whose page is already open.
async function turn(page,to) {
  await row(page,to).getByRole('button',{ name:'打开',exact:true }).click()
  await app(page).getByRole('heading',{ name:to }).waitFor()
}
// From the bundled list, as the owner would.
async function take(page) {
  await page.locator('#firstBundled:visible,#bundled:visible').first().click()
  await modal(page).locator('#actions .primary').waitFor().catch(async error => {
    throw new Error('No preview: ' + await page.locator('#note').textContent() + ' / ' + await modal(page).textContent(),{ cause:error })
  })
}

test('S-40, S-43, S-44 / a background program answers with its page closed, and its files are the owner\'s to take', { timeout:240000 }, async t => {
  const own = await begin(t)
  mkdirSync(join(own.dir,'shelf'))
  ship(own,'1.0.0')
  const host = await fixture(t,own,[join(own.dir,'shelf')])
  let page = await host.start()

  // R-37. What it adds is said before anything is installed.
  await take(page)
  await modal(page).getByText('带一个后台程序，用到时以你的身份运行，闲下来自动停。').waitFor()
  await shots(page,'appworker-preview','#modal')
  await modal(page).locator('#actions .primary').click()
  await row(page,name).getByText('运行中').waitFor()
  await install(own,'wired-tasks','接线待办',page)
  const key = (await trusted(page,'/api/state')).applications.find(a => a.name === name).key
  const files = join(own.env.LONGE_DEV_HOME,'applications',key,'private')
  const starts = () => existsSync(join(files,'starts.log')) ? readFileSync(join(files,'starts.log'),'utf8').trim().split('\n').map(Number) : []

  // R-38, T-51. Looking starts nothing. Nothing is offered while there is nothing to take.
  await detail(page)
  assert.equal(await fact(page,'后台程序').textContent(),'没在运行，用到时自动启动')
  assert.equal(await fact(page,'数据').textContent(),'尚无内容')
  assert.equal(await modal(page).getByRole('button',{ name:'导出数据' }).count(),0)
  await modal(page).locator('#dismiss').click()
  // S-40, R-39. Nobody has opened its page, and that is no obstacle: only the asking one still has to be open.
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','没有打开')
  assert.deepEqual(own.why().detail.map(d => [d.side,d.reason]),[['user','closed']])
  assert.deepEqual(starts(),[])
  assert.equal(own.run('./lg','why','worker').state,'idle')
  await visit(page,'接线待办')
  await press(page,app(page).getByRole('button',{ name:'从笔记里找' }))
  await app(page).getByRole('alert').filter({ hasText:'没有找到。' }).waitFor()
  assert.equal(starts().length,1)

  // R-39. Its own page asks it without any wiring, and what one stores the other finds.
  await manage(page)
  await stands(page,'接线待办','能用')
  await visit(page,name)
  await app(page).getByLabel('一行笔记').fill('周二 买牛奶')
  await press(page,app(page).getByRole('button',{ name:'存下' }))
  await app(page).getByRole('status').filter({ hasText:'已存下' }).waitFor()
  // Only what its manifest lists, only as an object, and nobody else's.
  const reach = await app(page).locator('body').evaluate(async () => {
    const said = (...args) => window.Longe.worker(...args).then(() => 'answered',e => e.message)
    return [await said('find',{ query:'' }),await said('put',{ name:'x',text:'y',more:1 }),await said('put','x'),await said('list')]
  })
  assert.deepEqual(reach,['INTERFACE_NOT_DECLARED','BAD_INPUT','BAD_INPUT','INTERFACE_NOT_DECLARED'])
  await manage(page)
  await turn(page,'接线待办')
  await press(page,app(page).getByRole('button',{ name:'从笔记里找' }))
  await app(page).locator('.found span').filter({ hasText:'周二 买牛奶' }).waitFor()
  assert.deepEqual(await app(page).locator('body').evaluate(() => window.Longe.worker('put',{ name:'x',text:'y' }).catch(e => e.message)),'INTERFACE_NOT_DECLARED')
  assert.equal(starts().length,1)

  // S-44, R-43. While it has something in hand the owner is told what is being waited for.
  await manage(page)
  await turn(page,name)
  await app(page).locator('body').evaluate(() => { window.slow = window.Longe.worker('wait',{ name:'slow' }).then(r => r.items[0],e => e.message) })
  await until(() => existsSync(join(files,'slow.waiting')),'the program took it')
  await manage(page)
  await detail(page)
  await until(async () => await fact(page,'后台程序').textContent() === '正在运行','the detail shows it')
  await shots(page,'appworker-detail','#modal')
  const download = page.waitForEvent('download',{ timeout:30000 })
  await modal(page).getByRole('button',{ name:'导出数据' }).click()
  await says(page,'正在等后台程序停下，停下以后打包…')
  await shots(page,'appworker-export','#modal',[390])
  // Pressed again it does not start a second one.
  await modal(page).getByRole('button',{ name:'导出数据' }).click({ force:true })
  writeFileSync(join(files,'slow.go'),'')
  const file = await download
  assert.equal(file.suggestedFilename(),'dev.longe.worker.notes.zip')
  await says(page,'已导出 dev.longe.worker.notes.zip。')
  await file.saveAs(join(own.dir,'export.zip'))
  const inside = JSON.parse(execFileSync('python3',['-I','-c','import json,sys,zipfile; z=zipfile.ZipFile(sys.argv[1]); print(json.dumps({n:z.read(n).decode() for n in z.namelist()}))',join(own.dir,'export.zip')],{ encoding:'utf8' }))
  assert.deepEqual(Object.values(inside).filter(text => text === '周二 买牛奶').length,1)
  assert.ok(Object.keys(inside).every(n => n.startsWith('files/')),Object.keys(inside).join())
  assert.equal(starts().length,1)
  // A file that cannot be read ends it. Half an archive is never handed over as a whole one.
  let handed = 0
  page.on('download',() => handed++)
  writeFileSync(join(files,'zz-large.bin'),randomBytes(3_000_000))
  writeFileSync(join(files,'zzz-closed.bin'),'x',{ mode:0 })
  await modal(page).getByRole('button',{ name:'导出数据' }).click()
  await says(page,'打包中途断了，没有导出。请再试一次。')
  chmodSync(join(files,'zzz-closed.bin'),0o600)
  await modal(page).locator('#dismiss').click()
  assert.equal(handed,0)

  // S-43. Disabled, it stops, and what it kept can still be taken from the list.
  await detail(page)
  await modal(page).getByRole('button',{ name:'停用',exact:true }).click()
  await act(page,'确认停用')
  await modal(page).waitFor({ state:'hidden' })
  await until(() => !alive(starts().at(-1)),'it stopped')
  await stands(page,'接线待办','对方没在运行')
  await detail(page)
  assert.equal(await fact(page,'后台程序').count(),0)
  await modal(page).getByRole('button',{ name:'卸载',exact:true }).click()
  await act(page,'确认卸载')
  await modal(page).waitFor({ state:'hidden' })
  await row(page,name).getByText('已保存的内容仍在本机').waitFor()
  const again = page.waitForEvent('download')
  await row(page,name).getByRole('button',{ name:'导出数据' }).click()
  assert.equal((await again).suggestedFilename(),'dev.longe.worker.notes.zip')
  await page.locator('#note').getByText('已导出 dev.longe.worker.notes.zip。').waitFor()
  assert.equal(starts().length,1)

  // S-43, A-84. Installed again it finds what it kept. Longe is killed by the system: the program notices and goes.
  await take(page)
  await modal(page).locator('#actions .primary').click()
  await row(page,name).getByText('运行中').waitFor()
  await visit(page,name)
  await app(page).getByLabel('一行笔记').fill('周三 交房租')
  await press(page,app(page).getByRole('button',{ name:'存下' }))
  await app(page).getByRole('status').filter({ hasText:'已存下' }).waitFor()
  const left = starts().at(-1)
  assert.ok(alive(left))
  page = await host.again('SIGKILL')
  await until(() => !alive(left),'the program left behind went by itself')
  await wireAct(page,'接线待办','重新接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','没有打开')
  await visit(page,'接线待办')
  await press(page,app(page).getByRole('button',{ name:'从笔记里找' }))
  for (const line of ['周二 买牛奶','周三 交房租']) await app(page).locator('.found span').filter({ hasText:line }).waitFor()
  // Closing Longe the ordinary way leaves nothing behind either. It is said to be down once the program has finished
  // what it had in hand and is gone, so Longe can be started again at once.
  await manage(page)
  await turn(page,name)
  await app(page).locator('body').evaluate(() => { window.Longe.worker('wait',{ name:'late' }).catch(() => {}) })
  await until(() => existsSync(join(files,'late.waiting')),'the program took it')
  const last = starts().at(-1)
  assert.equal(own.run('bash','build/local.sh','down').stopped,true)
  assert.ok(existsSync(join(files,'late.done')))
  assert.ok(!alive(last))
  await host.end()
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('S-42, S-45 / a background program that does not come up says why and waits for the owner', { timeout:240000 }, async t => {
  const own = await begin(t)
  mkdirSync(join(own.dir,'shelf'))
  // It comes up once a file named ok is in its folder. The trial runs somewhere else and passes.
  ship(own,'1.0.0','flaky')
  // S-45, R-37. Packing one of the owner's own is refused before anything is signed.
  const mine = join(own.dir,'mine'), source = join(root,'tests/applications/worker-notes')
  mkdirSync(mine)
  cpSync(join(source,'notes.html'),join(mine,'notes.html'))
  writeFileSync(join(mine,'longe-plugin.json'),readFileSync(join(source,'longe-plugin.json'),'utf8').replace('"digest": ""','"digest": "' + '0'.repeat(64) + '"'))
  assert.throws(() => own.run('./lg','pack',mine,join(own.dir,'mine.longe'),'--write'),e => JSON.parse(e.stdout).code === 'WORKER_NOT_ALLOWED')
  assert.equal(existsSync(join(own.dir,'mine.longe')),false)

  const host = await fixture(t,own,[join(own.dir,'shelf')])
  const page = await host.start()
  await take(page)
  await modal(page).locator('#actions .primary').click()
  await row(page,name).getByText('运行中').waitFor()
  await install(own,'wired-tasks','接线待办',page)
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','没有打开')
  const key = (await trusted(page,'/api/state')).applications.find(a => a.name === name).key
  const files = join(own.env.LONGE_DEV_HOME,'applications',key,'private')
  const starts = () => readFileSync(join(files,'starts.log'),'utf8').trim().split('\n').length
  await visit(page,'接线待办')
  await press(page,app(page).getByRole('button',{ name:'从笔记里找' }))
  await app(page).getByRole('alert').filter({ hasText:'提供笔记的应用没在运行' }).waitFor()
  assert.equal(starts(),3)

  // R-40. Marked on its row and in 接线, which leads to the detail and not to its page.
  await manage(page)
  await row(page,name).getByText('后台程序起不来').waitFor()
  await row(page,name).getByText('运行中').waitFor()
  await stands(page,'接线待办','起不来')
  await wire(page,'接线待办').getByText('「后台随记」的后台程序起不来。').waitFor()
  assert.equal(await wire(page,'接线待办').getByRole('button',{ name:/^打开，/ }).count(),0)
  await shots(page,'appworker-held','#wirings')
  assert.deepEqual((({ state,problem,code }) => ({ state,problem,code }))(own.run('./lg','why','worker','dev.longe.worker.notes')),
    { state:'held',problem:'exited',code:'PROVIDER_STOPPED' })
  assert.deepEqual(own.why().detail.map(d => [d.side,d.reason,d.text]),[['provider','held','提供方的后台程序起不来']])
  await wireAct(page,'接线待办','查看').click()
  await modal(page).getByRole('heading',{ name }).waitFor()
  assert.equal(await fact(page,'后台程序').textContent(),'起不来')
  await modal(page).getByText('启动后就退出了。连续三次都这样，Longe 不再自动试。页面照常能打开。').waitFor()
  await shots(page,'appworker-problem','#modal')
  // One click is one try, and what came of it is said right there.
  await modal(page).getByRole('button',{ name:'重试' }).click()
  await says(page,'又试了一次，还是起不来。')
  assert.equal(starts(),4)
  await shots(page,'appworker-retried','#modal',[390])
  // Its page still opens and says what it could not do.
  await modal(page).locator('#dismiss').click()
  await visit(page,name)
  await app(page).getByLabel('一行笔记').fill('存不下')
  await press(page,app(page).getByRole('button',{ name:'存下' }))
  await app(page).getByRole('status').filter({ hasText:'后台程序起不来，没有存下。' }).waitFor()
  assert.equal(starts(),4)
  writeFileSync(join(files,'ok'),'')
  await manage(page)
  await detail(page)
  await modal(page).getByRole('button',{ name:'重试' }).click()
  await says(page,'后台程序起来了，可以照常用。')
  assert.equal(await fact(page,'后台程序').textContent(),'正在运行')
  await modal(page).locator('#dismiss').click()
  await stands(page,'接线待办','能用')
  assert.equal(await row(page,name).getByText('后台程序起不来').count(),0)

  // S-45. The preview says why, not only that. The refusal itself is the Host's (A-86).
  await page.route('**/api/preview',route => route.fulfill({ status:409,json:{ code:'WORKER_NOT_ALLOWED' } }))
  const chooser = page.waitForEvent('filechooser')
  await page.locator('#add').click()
  await (await chooser).setFiles(own.file('wired-notes'))
  await modal(page).getByText('只有 Longe 自己出的应用能带后台程序，未执行。').waitFor()
  await modal(page).getByText('后台程序以你的身份运行，Longe 拦不住它读写别的文件。').waitFor()
  assert.deepEqual(await modal(page).locator('#actions button').allTextContents(),['取消','重新选择'])
  await shots(page,'appworker-refused','#modal')
  await host.end()
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})
