import assert from 'node:assert/strict'
import { test } from 'node:test'
import { join } from 'node:path'
import { act, app, begin, fitWindow, fixture, install, manage, modal, press, report, review, row, shots, stands, trusted,
  visit, wire, wireAct } from './apps-harness.mjs'
import { createWiring, relayWiring } from '../../web/wiring.js'
import { createWirings } from '../../web/wirings.js'

// S-28 / A-64. Hold a poll across the owner's decision and deliver its snapshot last.
for (const action of ['confirm','revoke']) {
  test('S-28 / a late poll cannot undo wiring/' + action, async () => {
    const user = { key:'tasks',name:'待办',packageId:'tasks' }
    const provider = { key:'notes',name:'随记',packageId:'notes' }
    const snapshot = connected => ({ readable:true,rows:[{
      user,interface:'notes.lines@1',scope:['count'],reasons:[],candidates:[provider],
      provider:connected ? provider : null,code:connected ? 'OK' : 'WIRING_MISSING'
    }] })
    const confirming = action === 'confirm'
    const before = snapshot(!confirming), after = snapshot(confirming)
    const poll = Promise.withResolvers()
    let read = Promise.resolve(before)
    const buttons = new Map(), labels = []
    const noop = () => {}
    const node = (_,text) => {
      labels.push(text)
      return { append:noop,setAttribute:noop,dataset:{} }
    }
    const wiring = createWirings({
      api:path => {
        if (path === 'wiring') return read
        assert.equal(path,'wiring/' + action)
        return after
      },
      node,button:(label,click) => { buttons.set(label,click); return node() },
      rows:noop,publisherOf:noop,modal:noop,close:noop,notice:noop,announce:noop,onChange:noop,
      isBusy:noop,isPaused:noop,isUnavailable:noop,exclusive:work => work(),
      report:error => { throw error }
    })
    function check(connected) {
      buttons.clear()
      labels.length = 0
      wiring.content()
      assert.deepEqual([...buttons.keys()],[connected ? '撤回' : '接线'])
      assert.ok(labels.includes(connected ? '能用' : '还没有接线'))
    }
    wiring.content()
    await read
    read = poll.promise
    wiring.outdated()
    check(!confirming)
    if (confirming) buttons.get('接线')()
    await buttons.get(confirming ? '确认接线' : '撤回')()
    check(confirming)
    poll.resolve(before)
    await read
    check(confirming)
    // A new read can still reflect a subsequent change in another window.
    read = Promise.resolve(before)
    wiring.outdated()
    wiring.content()
    await read
    check(!confirming)
  })
}

// S-28 to S-39 / R-29 to R-36. Real application pages, the real shell, Host and socket. Every decision is
// taken on the owner's own screens, as the owner would.
const lines = 'dev.longe.wired.notes.lines@1'

test('S-28, S-29, S-39 / two applications call each other through the owner, in tabs and separate windows', { timeout:180000 }, async t => {
  const own = await begin(t)
  const { page,context,outside,errors,sockets,run } = own
  const host = { origin:own.origin }
  await install(own,'wired-tasks','接线待办')
  await install(own,'wired-notes','接线随记')
  // Applications that take no part in wiring open no socket.
  assert.equal(sockets.length,0)

  await visit(page,'接线待办')
  const tasks = app(page)
  const look = tasks.getByRole('button',{ name:'从笔记里找' })
  const says = text => tasks.getByRole('alert').filter({ hasText:text }).waitFor()
  await press(page,look)
  await says('还没有接线，要由用户确认。')
  assert.equal(sockets.length,1)
  // R-30, R-36. The sandbox reaches neither the endpoint nor the socket, and a second message channel is not offered.
  const reach = await tasks.locator('body').evaluate(async (_,origin) => {
    const attempt = async work => { try { await work(); return 'reached' } catch { return 'refused' } }
    return [await attempt(() => fetch(origin+'/api/wiring/confirm',{ method:'POST',body:'{}' })),
      await attempt(() => new Promise((done,fail) => {
        const socket = new WebSocket(origin.replace('http','ws')+'/api/wiring/follow')
        socket.onopen = done
        socket.onerror = fail
      })),await window.Longe.call('dev.longe.wired.notes.lines@1','count').catch(e => e.message+' '+Object.keys(e))]
  },host.origin)
  assert.deepEqual(reach,['refused','refused','INTERFACE_NOT_DECLARED interface'])
  assert.equal((await trusted(page,'/api/wiring')).rows[0].provider,null)

  // S-28. The owner reads what is asked and by whom, and agrees here and nowhere else.
  await manage(page)
  await stands(page,'接线待办','还没有接线')
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await modal(page).waitFor({ state:'hidden' })
  await stands(page,'接线待办','对方没在运行')
  const tab = name => page.locator('#opened .placeName[title="' + name + '"]')
  await tab('接线待办').click()
  await press(page,look)
  await says('提供笔记的应用没在运行，请打开它的页面。')
  assert.equal(run('./lg','why','call').code,'PROVIDER_STOPPED')

  // The provider opens in another tab of the same window and only gives out what is saved.
  await manage(page)
  await wireAct(page,'接线待办','打开').click()
  const notes = app(page)
  await notes.locator('textarea:enabled').fill('周二 买牛奶\n周三 交报告\n周三 订会议室')
  await press(page,notes.getByRole('button',{ name:'保存' }))
  await notes.getByRole('status').filter({ hasText:'已保存' }).waitFor()
  await notes.locator('textarea').fill('没有保存的一行')
  await tab('接线待办').click()
  await tasks.locator('.entry input').fill('周三')
  await press(page,look)
  await tasks.locator('.found li').first().waitFor()
  assert.deepEqual(await tasks.locator('.found span').allTextContents(),['周三 交报告','周三 订会议室'])
  await tasks.getByRole('button',{ name:'加入 周三 交报告' }).click()
  await tasks.getByRole('status').filter({ hasText:'已保存' }).waitFor()
  assert.deepEqual(await tasks.locator('.items label').allTextContents(),['周三 交报告'])
  assert.equal(sockets.length,1)
  for (const width of [1120,390]) {
    await page.setViewportSize({ width,height:700 })
    await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))))
    const fit = await tasks.locator('html').evaluate(html => [html.scrollWidth,innerWidth])
    assert.ok(fit[0] <= fit[1],fit.join())
    await page.screenshot({ path:join(report,'wiring-tasks-'+width+'.png') })
  }
  await page.setViewportSize({ width:1120,height:700 })
  await fitWindow(page)

  // S-10. The provider moves to a window of its own: another page, another connection, the same wiring.
  await tab('接线随记').click()
  await page.locator('#opened .place.selected .placeName').click({ button:'right' })
  const [alone] = await Promise.all([context.waitForEvent('page'),
    page.locator('.uiPopup [role=menuitem]').filter({ hasText:'在新窗口打开' }).click()])
  await app(alone).getByText('已打开',{ exact:true }).waitFor()
  // Mark the detached provider so we verify it is the one answering before it closes.
  await app(alone).locator('body').evaluate(() => {
    window.Longe.provide({ 'dev.longe.wired.notes.lines@1':{ find:async () => ({ lines:['独立窗口 买牛奶'] }) } })
  })
  const main = await trusted(page,'/api/wiring')
  assert.equal(main.rows[0].code,'OK')
  await tab('接线待办').click()
  await tasks.locator('.entry input').fill('牛奶')
  await press(page,look)
  await tasks.locator('.found span').filter({ hasText:'独立窗口 买牛奶' }).waitFor()

  // The user's page in its own window calls as well.
  await page.locator('#opened .place.selected .placeName').click({ button:'right' })
  const [caller] = await Promise.all([context.waitForEvent('page'),
    page.locator('.uiPopup [role=menuitem]').filter({ hasText:'在新窗口打开' }).click()])
  const away = app(caller)
  await away.getByText('已打开',{ exact:true }).waitFor()
  await away.locator('.entry input').fill('会议室')
  await press(caller,away.getByRole('button',{ name:'从笔记里找' }))
  await away.locator('.found span').filter({ hasText:'独立窗口 买牛奶' }).waitFor()
  await caller.screenshot({ path:join(report,'wiring-tasks-window.png') })

  // S-39. One of the provider's two pages goes away: the other one answers. Then the last one goes too.
  const again = away.getByRole('button',{ name:'从笔记里找' })
  const told = text => away.getByRole('alert').filter({ hasText:text }).waitFor()
  const settled = async code => {
    for (let i = 0; run('./lg','why','call').code !== code; i++) {
      assert.ok(i < 40,'Still not ' + code)
      await page.waitForTimeout(100)
    }
  }
  await alone.close()
  await page.waitForTimeout(150)
  await away.locator('.entry input').fill('牛奶')
  await press(caller,again)
  await away.locator('.found span').filter({ hasText:'周二 买牛奶' }).waitFor()
  await page.locator('#opened').getByRole('button',{ name:'关闭接线随记的页面' }).click()
  await settled('PROVIDER_STOPPED')
  await press(caller,again)
  await told('提供笔记的应用没在运行，请打开它的页面。')
  await manage(page)
  await visit(page,'接线随记')
  await press(caller,again)
  await away.locator('.found span').filter({ hasText:'周二 买牛奶' }).waitFor()

  // R-36. A provider handler that returns null is refused as PROVIDER_FAILED, never silently turned into {}.
  await app(page).locator('body').evaluate(() => {
    window.Longe.provide({ 'dev.longe.wired.notes.lines@1':{ find:async () => null } })
  })
  await press(caller,again)
  await told('提供笔记的应用没有给出可用的答复。')

  // A request that is still open when the owner withdraws the wiring is not answered later.
  await app(page).locator('body').evaluate(() => {
    window.held = Promise.withResolvers()
    window.arrived = Promise.withResolvers()
    window.Longe.provide({ 'dev.longe.wired.notes.lines@1':{ find:async () => { window.arrived.resolve(); await window.held.promise; return { lines:['迟到'] } } } })
  })
  await press(caller,again)
  await app(page).locator('body').evaluate(() => window.arrived.promise)
  // The provider keeps its page; the owner withdraws beside it.
  await manage(page)
  await stands(page,'接线待办','能用')
  await wireAct(page,'接线待办','撤回').click()
  await told('查找期间接线变了，没有拿到结果。')
  await tab('接线随记').click()
  await app(page).locator('body').evaluate(() => window.held.resolve())
  await caller.waitForTimeout(150)
  assert.equal(await away.locator('.found li').count(),0)
  await press(caller,again)
  await told('还没有接线，要由用户确认。')
  assert.equal(run('./lg','why','call').ended.detail.reason,'revoked')
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
})

test('S-28, S-30, S-36, S-37 / the owner agrees, withdraws and changes the provider, only on their own page', { timeout:240000 }, async t => {
  const own = await begin(t)
  const { page } = own
  await install(own,'wired-notes','接线随记')
  assert.equal(await page.locator('#wirings').isVisible(),false)
  await install(own,'wired-tasks','接线待办')
  await install(own,'wired-reader','接线读书笔记')
  // S-28. Two want it, nobody was asked yet, and nothing is wired by installing.
  for (const name of ['接线待办','接线读书笔记']) await stands(page,name,'还没有接线')

  // Cancelling changes nothing. The dialog names both sides, both publishers, the interface and each operation.
  await wireAct(page,'接线待办','接线').click()
  await modal(page).getByRole('heading',{ name:'让「接线待办」用「接线随记」？' }).waitFor()
  const facts = await modal(page).locator('#body').innerText()
  for (const word of ['使用方','提供方','本机开发者',lines,'find','只读','读不到「接线随记」的其他内容']) assert.ok(facts.includes(word),word)
  await shots(page,'wiring-confirm','#modal')
  await act(page,'取消')
  await stands(page,'接线待办','还没有接线')
  assert.equal(await own.why().code,'WIRING_MISSING')
  for (const name of ['接线待办','接线读书笔记']) {
    await wireAct(page,name,'接线').click()
    await act(page,'确认接线')
    await modal(page).waitFor({ state:'hidden' })
    await stands(page,name,'对方没在运行')
  }
  assert.equal(own.why().code,'PROVIDER_STOPPED')
  await shots(page,'wiring-list','#wirings')

  // S-30. One click, one wiring. The other stays, and the one withdrawn waits for the owner.
  await wireAct(page,'接线读书笔记','撤回').click()
  await page.locator('#note').getByText('已撤回：「接线读书笔记」不再用「接线随记」。需要时可以重新接线。').waitFor()
  await stands(page,'接线读书笔记','还没有接线')
  await stands(page,'接线待办','对方没在运行')
  assert.equal(await wireAct(page,'接线读书笔记','撤回').count(),0)

  // S-36, A-73. Another one opens the same interface and says nothing about taking over: the preview lists
  // nobody, and the wiring still points at the first.
  await review(page,own.file('wired-memo-unmarked'))
  assert.equal(await modal(page).getByRole('heading',{ name:'接替' }).count(),0)
  await act(page,'确认安装')
  await row(page,'接线便签').getByText('运行中').waitFor()
  await wire(page,'接线待办').getByText('接线随记',{ exact:true }).waitFor()
  assert.equal(own.why('dev.longe.wired.tasks').provider.app,'dev.longe.wired.notes')

  // S-37. The owner changes it to the other one, and back to the first one, which ran all along.
  const change = async (from,to) => {
    await wireAct(page,'接线待办','更换').click()
    await modal(page).getByText('现在用的是「' + from + '」').waitFor()
    if (from === '接线随记') await shots(page,'wiring-change','#modal',[390])
    await act(page,'选择' + to)
    await modal(page).getByText('现在用的是「' + from + '」，确认后换成「' + to + '」').waitFor()
    await act(page,'确认更换')
    await modal(page).waitFor({ state:'hidden' })
    await wire(page,'接线待办').getByText(to,{ exact:true }).waitFor()
  }
  await change('接线随记','接线便签')
  assert.equal(own.why('dev.longe.wired.tasks').provider.app,'dev.longe.wired.memo')
  await row(page,'接线随记').getByText('运行中').waitFor()
  await change('接线便签','接线随记')
  assert.equal(own.why('dev.longe.wired.tasks').provider.app,'dev.longe.wired.notes')

  // R-30, R-34. One that takes several: each is its own wiring, and withdrawing one leaves the other.
  await install(own,'wired-digest','接线摘要')
  await wireAct(page,'接线摘要','接线').click()
  await act(page,'选择接线随记')
  await act(page,'确认接线')
  await wire(page,'接线摘要').getByText('接线随记',{ exact:true }).waitFor()
  await wireAct(page,'接线摘要','再接一个').click()
  await act(page,'选择接线便签')
  assert.equal(await modal(page).getByText('确认后换成').count(),0)
  await act(page,'确认接线')
  await wire(page,'接线摘要').nth(1).waitFor()
  assert.deepEqual((await wire(page,'接线摘要').locator('.relationName span:last-child').allTextContents()).sort(),['接线便签','接线随记'].sort())
  await page.getByRole('button',{ name:'撤回，接线摘要用接线随记',exact:true }).click()
  await wire(page,'接线摘要').nth(1).waitFor({ state:'detached' })
  await wire(page,'接线摘要').getByText('接线便签',{ exact:true }).waitFor()

  // R-30. Either side moved on while the owner was reading: nothing is agreed, and they read it again.
  await wireAct(page,'接线读书笔记','接线').click()
  await act(page,'选择接线随记')
  const reader = own.find('dev.longe.wired.reader').installation
  await trusted(page,'/api/actions',{ key:own.find('dev.longe.wired.reader').key,change:{ action:'disable',digest:null,
    generation:reader.generation,revision:reader.revision,requestId:crypto.randomUUID().replaceAll('-','') } })
  await act(page,'确认接线')
  await modal(page).getByText('刚才有一边变了，还没有接上。请再看一次。').waitFor()
  assert.equal(own.why('dev.longe.wired.reader').provider ?? null,null)
  await act(page,'确认接线')
  await modal(page).waitFor({ state:'hidden' })
  await stands(page,'接线读书笔记','(没在运行|对方没在运行)')
  await wire(page,'接线读书笔记').getByText('「接线读书笔记」已停用。').waitFor()

  // The same wirings and controls inside Settings, where the workbench keeps its application list.
  await page.locator('#openSettings').click()
  const settings = page.locator('#settingsPage')
  await settings.getByRole('tab',{ name:'应用管理' }).or(settings.getByRole('button',{ name:'应用管理',exact:true })).first().click()
  await settings.locator('.spWirings .wire').first().waitFor()
  assert.deepEqual(await settings.locator('.spWirings .wire .wireState').allTextContents(),await page.locator('#wiringList .wireState').allTextContents())
  await shots(page,'wiring-settings','#settingsPage .spWirings')
  // Feedback from actions inside full-screen Settings stays visible inside Settings → 应用管理, and
  // R-27: while storage admission is paused, confirm/replace stay disabled while revoke still works.
  await page.route('**/api/storage',route => route.fulfill({ json:{
    status:'paused',admissionPaused:true,automaticPaused:true,freeBytes:0,totalBytes:1024,
    checkedAt:new Date().toISOString(),reason:'threshold',operationGeneration:1,snapshotRevision:99
  } }))
  await page.reload()
  await page.locator('#openSettings').click()
  await settings.getByRole('tab',{ name:'应用管理' }).or(settings.getByRole('button',{ name:'应用管理',exact:true })).first().click()
  await settings.locator('.spStorageNote').waitFor()
  await settings.locator('.spWirings .wire').first().waitFor()
  const pausedRow = settings.locator('.spWirings .wire').filter({ has:page.locator('.relationName span:first-child',{ hasText:/^接线待办$/ }) })
  assert.equal(await pausedRow.getByRole('button',{ name:/^更换，/ }).isDisabled(),true)
  assert.equal(await pausedRow.getByRole('button',{ name:/^撤回，/ }).isDisabled(),false)
  await pausedRow.getByRole('button',{ name:/^撤回，/ }).click()
  await settings.locator('#settingsAppsNotice').filter({ hasText:'已撤回：「接线待办」不再用「接线随记」。需要时可以重新接线。' }).waitFor()
  assert.equal(await settings.locator('#settingsAppsNotice').isVisible(),true)
  await page.unroute('**/api/storage')
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('S-35, S-37 / the preview says whom it takes over from, and a list that changed is read again', { timeout:240000 }, async t => {
  const own = await begin(t)
  const { page } = own
  await install(own,'wired-notes','接线随记')
  await install(own,'wired-tasks','接线待办')
  await install(own,'wired-reader','接线读书笔记')
  const agree = async name => {
    await wireAct(page,name,'接线').click()
    await act(page,'确认接线')
    await modal(page).waitFor({ state:'hidden' })
    await stands(page,name,'对方没在运行')
  }
  await agree('接线待办')
  await agree('接线读书笔记')
  const using = id => own.why(id).provider?.app ?? null
  const taken = () => modal(page).locator('#body').getByRole('heading',{ name:'接替' })
    .locator('xpath=following-sibling::ul[1]').locator('.relationName').evaluateAll(all => all.map(e => [...e.children].map(c => c.textContent).join('')))

  // A-71. Every application it takes over from is listed. Cancelling leaves both where they were.
  await review(page,own.file('wired-memo'))
  await modal(page).getByRole('heading',{ name:'安装「接线便签」' }).waitFor()
  assert.deepEqual((await taken()).sort(),['接线待办从接线随记换成接线便签','接线读书笔记从接线随记换成接线便签'].sort())
  await shots(page,'wiring-takeover','#modal')
  await act(page,'取消')
  await modal(page).waitFor({ state:'hidden' })
  assert.deepEqual([using('dev.longe.wired.tasks'),using('dev.longe.wired.reader')],['dev.longe.wired.notes','dev.longe.wired.notes'])
  assert.equal(own.find('dev.longe.wired.memo'),undefined)

  // A-72. One wiring is withdrawn elsewhere while the preview is open. The Host refuses the old list.
  await review(page,own.file('wired-memo'))
  assert.equal((await taken()).length,2)
  const [user,provider] = [own.find('dev.longe.wired.reader'),own.find('dev.longe.wired.notes')]
  await trusted(page,'/api/wiring/revoke',{ user:user.key,provider:provider.key,interface:lines,
    userRevision:user.installation.revision,providerRevision:provider.installation.revision })
  await act(page,'确认安装')
  await modal(page).getByText('接替清单刚刚变了，还没有安装。请按现在的清单再看一次。').waitFor()
  assert.equal(own.find('dev.longe.wired.memo')?.running ?? false,false)
  assert.equal(using('dev.longe.wired.tasks'),'dev.longe.wired.notes')
  assert.deepEqual(await taken(),['接线待办从接线随记换成接线便签'])
  await shots(page,'wiring-takeover-changed','#modal',[390])

  // Confirmed: the listed one moves with the install, the one nobody listed does not, and nobody is stopped.
  await modal(page).locator('#actions .primary').click()
  await row(page,'接线便签').getByText('运行中').waitFor()
  await wire(page,'接线待办').getByText('接线便签',{ exact:true }).waitFor()
  assert.deepEqual([using('dev.longe.wired.tasks'),using('dev.longe.wired.reader')],['dev.longe.wired.memo',null])
  await row(page,'接线随记').getByText('运行中').waitFor()

  // S-37, A-74. The one that took over is removed. Longe does not put the old one back; the owner does.
  await row(page,'接线便签').getByRole('button',{ name:'管理接线便签' }).click()
  await act(page,'卸载')
  await act(page,'确认卸载')
  await stands(page,'接线待办','已断开')
  await wire(page,'接线待办').getByText('「接线便签」卸载过，原来的同意已经作废。').waitFor()
  assert.equal(await wireAct(page,'接线待办','更换').count(),0)
  assert.equal(own.why().code,'WIRING_MISSING')
  await wireAct(page,'接线待办','接线').click()
  await modal(page).getByRole('heading',{ name:'让「接线待办」用「接线随记」？' }).waitFor()
  await act(page,'确认接线')
  await modal(page).waitFor({ state:'hidden' })
  await stands(page,'接线待办','对方没在运行')
  assert.equal(using('dev.longe.wired.tasks'),'dev.longe.wired.notes')
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('S-35, S-37, D-95 / a first install that failed takes over when tried again, and an own part comes back', { timeout:240000 }, async t => {
  const own = await begin(t)
  const { page } = own
  await install(own,'wired-notes','接线随记')
  await install(own,'wired-tasks','接线待办')
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','对方没在运行')

  // R-34. The trial fails, so nothing is installed and nobody is moved.
  await review(page,own.file('wired-memo-broken'))
  await modal(page).getByRole('heading',{ name:'接替' }).waitFor()
  await act(page,'确认安装')
  await row(page,'接线便签').getByText('需修复').waitFor()
  await wire(page,'接线待办').getByText('接线随记',{ exact:true }).waitFor()
  await review(page,own.file('wired-memo'))
  await modal(page).getByRole('heading',{ name:'恢复「接线便签」' }).waitFor()
  await modal(page).getByText('「接线便签」上次没有装成，这次等于重新安装。').waitFor()
  await modal(page).getByRole('heading',{ name:'接替' }).waitFor()
  await shots(page,'wiring-retry','#modal')
  await act(page,'恢复并接替')
  await row(page,'接线便签').getByText('运行中').waitFor()
  await wire(page,'接线待办').getByText('接线便签',{ exact:true }).waitFor()

  // D-71. An application that carries the part itself needs nobody. Taking it over is listed as well, and the
  // owner can go back to its own part, which also answers while the other one is stopped.
  await install(own,'wired-desk','接线书桌')
  await stands(page,'接线书桌','用自己带着的')
  await review(page,own.file('wired-shelf'))
  await modal(page).locator('.relationName').filter({ hasText:'自己带着的' }).waitFor()
  await act(page,'确认安装')
  await wire(page,'接线书桌').getByText('接线书架',{ exact:true }).waitFor()
  await row(page,'接线书架').getByRole('button',{ name:'管理接线书架' }).click()
  await act(page,'停用')
  await act(page,'确认停用')
  await stands(page,'接线书桌','用自己带着的')
  await wire(page,'接线书桌').getByText('接替它的「接线书架」停下时，「接线书桌」先用自己带着的。').waitFor()
  await shots(page,'wiring-own','#wirings')
  await wireAct(page,'接线书桌','撤回').click()
  await page.locator('#note').getByText('「接线书桌」用回自己带着的了。').waitFor()
  assert.equal(await wire(page,'接线书桌').getByText('接替它的').count(),0)
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

// The provider holds its answer. The owner then does something on the management page.
async function hold(page) {
  await app(page).locator('body').evaluate((_,lines) => {
    window.held = Promise.withResolvers()
    window.arrived = Promise.withResolvers()
    window.Longe.provide({ [lines]:{ find:async () => { window.arrived.resolve(); await window.held.promise; return { lines:['迟到'] } } } })
  },lines)
}
// Two wired applications, and a call that is on its way when the owner decides something else.
async function wired(t) {
  const own = await begin(t)
  const { page } = own
  await install(own,'wired-notes','接线随记')
  await install(own,'wired-tasks','接线待办')
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','对方没在运行')
  const tab = name => page.locator('#opened .placeName[title="' + name + '"]')
  const look = () => app(page).getByRole('button',{ name:'从笔记里找' })
  const says = text => app(page).getByRole('alert').filter({ hasText:text }).waitFor()
  const manageApp = async (name,action) => {
    await row(page,name).getByRole('button',{ name:'管理' + name }).click()
    await act(page,action)
    await act(page,'确认' + action)
    await modal(page).waitFor({ state:'hidden' })
  }
  // One call from the user's page is on its way. Both pages are open.
  const call = async () => {
    await manage(page)
    // Pages of an earlier generation stay to be read. Close them, or the strip folds the live ones away.
    const stopped = page.locator('#opened').getByRole('button',{ name:/^关闭.* · 已停止的页面$/ })
    while (await stopped.count()) {
      const before = await stopped.count()
      await stopped.first().click()
      await page.waitForFunction(n => document.querySelectorAll('#opened button[aria-label^="关闭"][aria-label$=" · 已停止的页面"]').length < n, before)
    }
    await visit(page,'接线随记')
    await hold(page)
    await manage(page)
    await visit(page,'接线待办')
    await press(page,look())
    await tab('接线随记').click()
    await app(page).locator('body').evaluate(() => window.arrived.promise)
    await manage(page)
    await stands(page,'接线待办','能用')
  }
  // The provider's page still holds the request and answers now, too late. A page of an ended generation stays
  // to be read, so its code can really try. Nothing may reach the page that asked, live or ended.
  const late = async () => {
    const at = async name => {
      const place = page.locator('#opened .placeName[title="' + name + '"],#opened .placeName[title="' + name + ' · 已停止"]').last()
      await place.click()
      await page.locator('#opened .place.selected .placeName[title^="' + name + '"]').waitFor()
      return app(page)
    }
    await (await at('接线随记')).locator('body').evaluate(async () => {
      window.held.resolve()
      await new Promise(done => setTimeout(done,150))
    })
    const asked = await at('接线待办')
    assert.equal(await asked.locator('.found li').count(),0)
    assert.equal(await asked.getByText('迟到').count(),0)
    await manage(page)
  }
  // Whether the user's own page ended with it is part of each case, not of when its tab happens to change.
  const dropped = async (code,reason,ended = false) => {
    if (ended) await tab('接线待办 · 已停止').first().waitFor()
    else {
      await tab('接线待办').click()
      await says('查找期间接线变了，没有拿到结果。')
      await manage(page)
    }
    await late()
    if (!ended) {
      await tab('接线待办').click()
      await press(page,look())
      await app(page).getByRole('alert').filter({ hasText:/还没有接线|没在运行|等用户重新确认/ }).waitFor()
      assert.equal(await app(page).locator('.found li').count(),0)
      await manage(page)
    }
    const now = own.why()
    assert.equal(now.code,code)
    assert.equal(now.ended?.detail.reason,reason,JSON.stringify(now))
  }
  return { own,page,tab,look,says,manageApp,call,late,dropped }
}
test('M4 exit, S-30, S-39 / stopping, upgrading or removing the provider, or stopping the user, ends the call at once', { timeout:240000 }, async t => {
  const { own,page,manageApp,call,dropped } = await wired(t)
  // The provider stops.
  await call()
  await manageApp('接线随记','停用')
  await dropped('PROVIDER_STOPPED','disabled')
  await wire(page,'接线待办').getByText('「接线随记」已停用。').waitFor()
  await row(page,'接线随记').getByRole('button',{ name:'启用',exact:true }).click()
  await act(page,'确认启用')
  await stands(page,'接线待办','对方没在运行')

  // S-30. The provider is upgraded and asks for nothing more. The call is dropped, the wiring carries on, and
  // the result says so with one click to withdraw it.
  await call()
  await review(page,own.file('wired-notes-1.1.0'))
  assert.equal(await modal(page).getByRole('heading',{ name:'会断开的接线' }).count(),0)
  await act(page,'确认升级')
  await modal(page).getByRole('heading',{ name:'已升级「接线随记」' }).waitFor()
  await modal(page).getByText('没有多要什么，不用再确认。').waitFor()
  await shots(page,'wiring-upgraded','#modal')
  await modal(page).getByRole('button',{ name:/^撤回，/ }).click()
  await modal(page).getByText('已撤回：「接线待办」不再用「接线随记」。').waitFor()
  await act(page,'知道了')
  await stands(page,'接线待办','还没有接线')
  await dropped('WIRING_MISSING','generation')
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','对方没在运行')
  // The user stops.
  await call()
  await manageApp('接线待办','停用')
  await wire(page,'接线待办').getByText('「接线待办」已停用。').waitFor()
  await dropped('NO_APP','disabled',true)
  await row(page,'接线待办').getByRole('button',{ name:'启用',exact:true }).click()
  await act(page,'确认启用')
  await modal(page).waitFor({ state:'hidden' })

  // The provider is removed.
  await call()
  await manageApp('接线随记','卸载')
  await stands(page,'接线待办','已断开')
  await dropped('WIRING_MISSING','uninstalled')
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('M4 exit, S-31, S-32, S-39 / a user that asks for more or is removed, and an interface that is withdrawn', { timeout:240000 }, async t => {
  const { own,page,tab,look,says,manageApp,call,late,dropped } = await wired(t)
  // S-31. The user asks for one operation more. Its page closes with the upgrade, and the wiring waits.
  await call()
  await review(page,own.file('wired-tasks-wider'))
  await act(page,'确认升级')
  await modal(page).getByRole('heading',{ name:'已升级「接线待办」' }).waitFor()
  await modal(page).getByText('「接线待办」多要了操作：count。').waitFor()
  await shots(page,'wiring-widened','#modal')
  await act(page,'知道了')
  await stands(page,'接线待办','等重新确认')
  await dropped('WIRING_RECONFIRM','scope',true)
  await visit(page,'接线待办')
  await press(page,look())
  await says('接线在等用户重新确认。')
  await manage(page)
  await wire(page,'接线待办').getByText('上一次调用没有交付：有一边多要了操作。').waitFor()
  await shots(page,'wiring-reconfirm','#wirings')
  await wireAct(page,'接线待办','重新确认').click()
  await modal(page).getByText('「接线待办」多要了操作：count。确认之前这条接线不能用。').waitFor()
  await act(page,'重新确认')
  await modal(page).waitFor({ state:'hidden' })
  await page.waitForFunction(() => !/等重新确认/.test(document.getElementById('wiringList').textContent))

  // The user is removed while a call is open: the provider hears nothing more and nothing is left to use.
  await call()
  await manageApp('接线待办','卸载')
  await wire(page,'接线待办').waitFor({ state:'detached' })
  await tab('接线待办 · 已停止').first().waitFor()
  await late()
  await install(own,'wired-tasks','接线待办')
  await stands(page,'接线待办','已断开')
  await wireAct(page,'接线待办','重新接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','(没有打开|能用)')

  // S-32. The provider withdraws the interface. The preview says who loses it, before anything is installed.
  await call()
  await review(page,own.file('wired-notes-withdrawn'))
  await modal(page).getByRole('heading',{ name:'会断开的接线' }).waitFor()
  await modal(page).getByText('接口撤掉了').waitFor()
  await shots(page,'wiring-losing','#modal')
  await act(page,'确认升级')
  await modal(page).getByRole('heading',{ name:'已升级「接线随记」' }).waitFor()
  await modal(page).getByText('「接线随记」撤掉过这个接口，原来的同意已经作废。').waitFor()
  await act(page,'知道了')
  await stands(page,'接线待办','已断开')
  await dropped('WIRING_MISSING','withdrawn')
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

test('S-34 / a changed signing key: every wiring waits, and one confirmation covers them (simulated answer)', { timeout:120000 }, async t => {
  // D-15 is not built, so no real application can change its key yet. Only the Host's answer is simulated here;
  // the page, the dialogs and the requests it sends are the real ones. A real key change is not covered.
  const own = await begin(t)
  const { page } = own
  await install(own,'wired-notes','接线随记')
  await install(own,'wired-tasks','接线待办')
  await install(own,'wired-reader','接线读书笔记')
  for (const name of ['接线待办','接线读书笔记']) {
    await wireAct(page,name,'接线').click()
    await act(page,'确认接线')
    await stands(page,name,'对方没在运行')
  }
  const real = await trusted(page,'/api/wiring')
  let waiting = new Set(real.rows.map(r => r.user.key))
  const answer = () => ({ ...real,rows:real.rows.map(r => waiting.has(r.user.key) ?
    { ...r,code:'WIRING_RECONFIRM',reasons:[{ side:'provider',reason:'key' }] } : r) })
  const sent = []
  let refuse = 0
  await page.route('**/api/wiring',route => route.fulfill({ json:answer() }))
  await page.route('**/api/wiring/confirm',route => {
    const body = route.request().postDataJSON()
    sent.push(body)
    if (sent.length === refuse) return route.fulfill({ status:409,json:{ code:'STALE',message:'' } })
    waiting = new Set([...waiting].filter(key => key !== body.user))
    return route.fulfill({ json:answer() })
  })
  await page.reload()
  for (const name of ['接线待办','接线读书笔记']) await stands(page,name,'等重新确认')
  await wire(page,'接线待办').getByText('「接线随记」换了签名密钥。').waitFor()
  await page.locator('#wiringList').getByText('2 条接线等重新确认，可以一次确认完。').waitFor()
  await shots(page,'wiring-rekeyed','#wirings')
  await page.getByRole('button',{ name:'一次确认完',exact:true }).click()
  await modal(page).getByRole('heading',{ name:'一次重新确认 2 条接线？' }).waitFor()
  assert.equal(await modal(page).locator('.relation').count(),2)
  await shots(page,'wiring-rekeyed-confirm','#modal')
  assert.equal(sent.length,0)
  // One side of the second one moved on in between. The page says how many were made and how many were not.
  refuse = 2
  await act(page,'全部重新确认')
  await modal(page).waitFor({ state:'hidden' })
  await page.locator('#note').getByText('已重新确认 1 条。其余的刚才有一边变了，还没有接上，请再看一次。').waitFor()
  assert.equal(await page.locator('#wiringList .wireState').filter({ hasText:'等重新确认' }).count(),1)
  waiting = new Set(real.rows.map(r => r.user.key))
  sent.length = refuse = 0
  await page.reload()
  await page.getByRole('button',{ name:'一次确认完',exact:true }).click()
  await act(page,'全部重新确认')
  await modal(page).waitFor({ state:'hidden' })
  await page.locator('#note').getByText('已重新确认 2 条接线。').waitFor()
  assert.deepEqual(sent.map(s => s.user).sort(),real.rows.map(r => r.user.key).sort())
  assert.equal(await page.getByRole('button',{ name:'一次确认完',exact:true }).count(),0)
  // R-30. The consent file cannot be read: nothing can be decided until it can (even with empty rows).
  await page.unroute('**/api/wiring')
  await page.route('**/api/wiring',route => route.fulfill({ json:{ readable:false,rows:[] } }))
  await page.reload()
  await page.locator('#wiringList').getByText('接线的同意读不出来，现在都不能用。原文件没有改动，应用照常运行。').waitFor()
  assert.equal(await page.locator('#wiringList button').count(),0)
  assert.deepEqual(own.errors,[])
})

test('S-38 / a default wiring works without asking, and once withdrawn does not come back by itself', { timeout:240000 }, async t => {
  // The product ships no plan yet. The same Host, consent file and page run with one supplied from outside.
  const own = await begin(t)
  const id = name => 'dev.longe.wired.' + name + '@' + own.publisher
  const { start,again } = await fixture(t,own,[id('tasks'),id('notes'),lines])

  let page = await start()
  await install(own,'wired-notes','接线随记',page)
  await install(own,'wired-tasks','接线待办',page)
  // T-48, A-75. Nobody was asked. It is marked as given by Longe, and it really answers.
  await wire(page,'接线待办').getByText('默认',{ exact:true }).waitFor()
  await stands(page,'接线待办','对方没在运行')
  await visit(page,'接线随记')
  await app(page).locator('textarea:enabled').fill('周二 买牛奶')
  await press(page,app(page).getByRole('button',{ name:'保存' }))
  await app(page).getByRole('status').filter({ hasText:'已保存' }).waitFor()
  await manage(page)
  await visit(page,'接线待办')
  await press(page,app(page).getByRole('button',{ name:'从笔记里找' }))
  await app(page).locator('.found span').filter({ hasText:'周二 买牛奶' }).waitFor()
  await manage(page)
  await stands(page,'接线待办','能用')
  await shots(page,'wiring-default','#wirings')
  await wireAct(page,'接线待办','撤回').click()
  await stands(page,'接线待办','还没有接线')
  // R-35. Two restarts later it is still withdrawn.
  for (let i = 0; i < 2; i++) {
    page = await again()
    await stands(page,'接线待办','还没有接线')
    assert.equal(await wire(page,'接线待办').getByText('默认',{ exact:true }).count(),0)
  }
  // The owner wires it again. That is their own decision now, not the one Longe gave.
  await wireAct(page,'接线待办','接线').click()
  await act(page,'确认接线')
  await stands(page,'接线待办','对方没在运行')
  page = await again()
  await stands(page,'接线待办','对方没在运行')
  assert.equal(await wire(page,'接线待办').getByText('默认',{ exact:true }).count(),0)
  await page.context().close()
  assert.deepEqual(own.outside,[])
  assert.deepEqual(own.errors,[])
})

// R-36. The window's side of a lost connection, with a socket and clock the test controls.
test('R-36 / a dropped connection fails open calls once, repeats nothing and announces its pages again', async () => {
  const opened = [], timers = [], cleared = []
  let over = false
  const wiring = createWiring({ session:() => 's',ended:() => over,address:'ws://x',open:() => {
    const socket = { readyState:1,sent:[],send(text) { this.sent.push(JSON.parse(text)) },close() { this.closed = true; this.readyState = 3 } }
    opened.push(socket)
    return socket
  },clock:{ setTimeout:(work,delay) => { timers.push({ work,delay }); return timers.length },
    clearTimeout:id => cleared.push(id) } })
  const say = (socket,frame) => socket.onmessage({ data:JSON.stringify(frame) })
  const page = wiring.attend({ key:'k',generation:1,token:'t' },() => {})
  page.ready()
  const early = page.call(lines,'find',{ query:'a' })
  opened[0].onopen()
  assert.deepEqual(opened[0].sent,[{ op:'hello',session:'s' }])
  say(opened[0],{ kind:'hello' })
  assert.deepEqual(opened[0].sent.slice(1).map(m => m.op),['attend','ready','call'])
  say(opened[0],{ kind:'result',page:'page-1',id:1,output:'{"lines":[]}' })
  assert.deepEqual(await early,{ lines:[] })
  const lost = page.call(lines,'find')
  opened[0].onclose()
  await assert.rejects(lost,{ code:'OFFLINE',interface:lines })
  timers[0].work()
  opened[1].onopen()
  say(opened[1],{ kind:'hello' })
  assert.deepEqual(opened[1].sent.map(m => m.op),['hello','attend','ready'])
  // Frames of the old connection no longer count.
  const now = page.call(lines,'find')
  say(opened[0],{ kind:'result',page:'page-1',id:3,output:'{"lines":["旧"]}' })
  say(opened[1],{ kind:'result',page:'page-1',id:3,error:'WIRING_ENDED' })
  await assert.rejects(now,{ code:'WIRING_ENDED' })
  for (const bad of [[1,'find'],[lines,'x y'],[lines,'find',[]],[lines,'find',{ a:'x'.repeat(70000) }],
    [lines,'find',{ a:'记'.repeat(30000) }],[lines,'find',{},'']])
    await assert.rejects(page.call(...bad),{ code:'BAD_INPUT' })
  // R-39. The page's own worker: nothing says whose, and the same limits hold.
  const own = page.worker('put',{ text:'记' })
  assert.deepEqual(opened[1].sent.at(-1),{ op:'worker',operation:'put',input:'{"text":"记"}',page:'page-1',id:4 })
  say(opened[1],{ kind:'result',page:'page-1',id:4,output:'{"items":["ok"]}' })
  assert.deepEqual(await own,{ items:['ok'] })
  for (const bad of [[1],['x y'],['put',[]],['put',{ a:'x'.repeat(70000) }]]) await assert.rejects(page.worker(...bad),{ code:'BAD_INPUT' })
  const last = page.call(lines,'find')
  page.leave()
  await assert.rejects(last,{ code:'WIRING_ENDED' })
  assert.ok(opened[1].closed)
  opened[1].onclose()
  assert.equal(timers.length,1)
  // Leaving while a reconnect timer is pending cancels that timer and prevents an idle reconnect.
  const retryPage = wiring.attend({ key:'k',generation:2,token:'t' },() => {})
  opened[2].onclose()
  assert.equal(timers.length,2)
  retryPage.leave()
  assert.deepEqual(cleared,[2])
  // A late onopen from a closed socket does not throw or send.
  opened[2].onopen()
  assert.deepEqual(opened[2].sent,[])
  // A refused (DENIED) attend removes the page and closes the idle connection.
  const refusedPage = wiring.attend({ key:'k',generation:2,token:'bad' },() => {})
  const pendingRefused = refusedPage.call(lines,'find')
  opened[3].onopen()
  say(opened[3],{ kind:'hello' })
  say(opened[3],{ kind:'refused',page:'page-3',error:'DENIED' })
  await assert.rejects(pendingRefused,{ code:'DENIED',interface:lines })
  assert.ok(opened[3].closed)
  // Waiting queue limit prevents unbounded buffering before hello.
  const flooded = wiring.attend({ key:'k',generation:2,token:'t' },() => {})
  const queued = []
  for (let i = 0; i < 64; i++) queued.push(flooded.call(lines,'find'))
  await assert.rejects(flooded.call(lines,'find'),{ code:'UNAVAILABLE',interface:lines })
  // Leaving never throws even if socket.send throws.
  opened[4].send = () => { throw new Error('closed') }
  flooded.leave()
  await Promise.allSettled(queued)
  // relayWiring ignores wiring requests without a safe integer id and honors leaving.
  let replied = false, left = false
  assert.equal(relayWiring({ call:() => assert.fail(),leave:() => { left = true } },
    { operation:'wiring',id:'bad',text:{ interface:lines,operation:'find' } },() => { replied = true }),true)
  assert.equal(replied,false)
  assert.equal(relayWiring({ leave:() => { left = true } },{ leaving:true },() => {}),true)
  const answer = await new Promise(done => relayWiring({ worker:async (...args) => args,call:() => assert.fail() },
    { id:1,operation:'wiring',text:{ operation:'put',input:{ a:1 } },revision:'worker' },done))
  assert.deepEqual(answer,{ value:['put',{ a:1 }] })
  assert.equal(left,true)
  // The session is over: nothing reconnects.
  const next = wiring.attend({ key:'k',generation:2,token:'t' },() => {})
  over = true
  opened[5].onclose()
  assert.equal(timers.length,2)
  await assert.rejects(next.call(lines,'find'),{ code:'OFFLINE' })
})
