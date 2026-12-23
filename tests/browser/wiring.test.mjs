import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { createWiring, relayWiring } from '../../web/wiring.js'

// S-28, S-29, S-35, S-39 / R-36. Two real application pages, the real shell, Host and socket. The owner's
// confirmation goes through the trusted endpoint with the page's own session: its screen is #134.
const report = join(root,'artifacts/verification')
const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))
const lines = 'dev.longe.wired.notes.lines@1'
const app = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
async function fitWindow(page) {
  if (process.platform !== 'darwin') return
  const session = await page.context().newCDPSession(page)
  try {
    const { windowId } = await session.send('Browser.getWindowForTarget')
    await session.send('Browser.setWindowBounds',{ windowId,bounds:page.viewportSize() })
  } finally { await session.detach() }
}
const trusted = (page,path,body) => page.evaluate(async ([path,body]) => {
  const reply = await fetch(path,{ method:body ? 'POST' : 'GET',credentials:'omit',body:body && JSON.stringify(body),
    headers:{ 'Content-Type':'application/json','X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })
  return reply.json()
},[path,body])
// Chrome routes the pointer into a new sandbox a few frames after it is painted.
async function press(page,target) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position:{ x:4 + i % 2,y:4 } })
    if (await target.evaluate(el => el.matches(':hover'))) return target.click()
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

test('S-28, S-29, S-39 / two applications call each other through the owner, in tabs and separate windows', { timeout:180000 }, async t => {
  assert.ok(chrome,'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report,{ recursive:true })
  const dir = mkdtempSync(join(tmpdir(),'longe-wiring-'))
  const env = { ...process.env,LONGE_DEV_HOME:join(dir,'profile'),LONGE_TEST_FILE:join(dir,'entry'),LONGE_DEV_PREBUILT:'1',PATH:dir+':'+process.env.PATH }
  // The only test adapter: the system opener writes the one-time address here instead of starting a browser.
  writeFileSync(join(dir,process.platform === 'darwin' ? 'open' : 'xdg-open'),'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n',{ mode:0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0],args.slice(1),{ cwd:root,env,encoding:'utf8' })).result
  let browser, host
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (host) run('bash','build/local.sh','down')
      rmSync(dir,{ recursive:true,force:true })
    }
  })
  host = run('./desktop/应用管理.command')
  browser = await chromium.launch({ executablePath:chrome,headless:true,args:['--disable-background-networking'] })
  const context = await browser.newContext({ viewport:{ width:1120,height:700 },locale:'zh-CN',reducedMotion:'reduce' })
  context.setDefaultTimeout(12000)
  const outside = [], errors = [], sockets = []
  context.on('page',p => {
    p.on('pageerror',e => errors.push(e.message))
    p.on('websocket',socket => sockets.push(socket))
  })
  await context.route('**/*',route => {
    if (new URL(route.request().url()).origin === host.origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })
  const page = await context.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE,'utf8'))
  await page.getByRole('switch',{ name:'开发者模式',exact:true }).click()
  await page.locator('#modal').getByRole('button',{ name:'打开开发者模式',exact:true }).click()
  await page.locator('#modal').waitFor({ state:'hidden' })
  await page.locator('#developerBadge').waitFor()
  const seeded = run('./lg','data','seed','m4','--write')
  t.after(() => rmSync(seeded.folder,{ recursive:true,force:true }))
  const file = name => seeded.packages.find(p => p.name === name).file
  const row = name => page.locator('#list article').filter({ has:page.getByRole('heading',{ name,exact:true }) })
  for (const [name,heading] of [['wired-tasks','接线待办'],['wired-notes','接线随记']]) {
    const trigger = page.locator('#first:visible,#add:visible').first()
    const chooser = page.waitForEvent('filechooser')
    await trigger.click()
    await (await chooser).setFiles(file(name))
    await page.locator('#modal').getByRole('button',{ name:'确认安装' }).click()
    await row(heading).getByText('运行中').waitFor()
  }
  // Applications that take no part in wiring open no socket.
  assert.equal(sockets.length,0)
  const state = () => run('./lg','api','state').applications
  const find = id => state().find(a => a.id === id)
  const change = () => {
    const [user,provider] = [find('dev.longe.wired.tasks'),find('dev.longe.wired.notes')]
    return { user:user.key,provider:provider.key,interface:lines,userRevision:user.installation.revision,providerRevision:provider.installation.revision }
  }

  await row('接线待办').getByRole('button',{ name:'打开',exact:true }).click()
  const tasks = app(page)
  await tasks.getByText('已打开',{ exact:true }).waitFor()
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

  await trusted(page,'/api/wiring/confirm',change())
  await press(page,look)
  await says('提供笔记的应用没在运行，请打开它的页面。')
  assert.equal(run('./lg','why','call').code,'PROVIDER_STOPPED')

  // The provider opens in another tab of the same window and only gives out what is saved.
  await page.locator('#openApps').click()
  await page.locator('#manage').click()
  await row('接线随记').getByRole('button',{ name:'打开',exact:true }).click()
  const notes = app(page)
  await notes.locator('textarea:enabled').fill('周二 买牛奶\n周三 交报告\n周三 订会议室')
  await press(page,notes.getByRole('button',{ name:'保存' }))
  await notes.getByRole('status').filter({ hasText:'已保存' }).waitFor()
  await notes.locator('textarea').fill('没有保存的一行')
  const tab = name => page.locator('#opened .placeName').filter({ hasText:name })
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
  await page.locator('#modal').getByRole('button',{ name:'关闭页面' }).click()
  await settled('PROVIDER_STOPPED')
  await press(caller,again)
  await told('提供笔记的应用没在运行，请打开它的页面。')
  await page.locator('#openApps').click()
  await page.locator('#manage').click()
  await row('接线随记').getByRole('button',{ name:'打开',exact:true }).click()
  await app(page).getByText('已打开',{ exact:true }).waitFor()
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
  await trusted(page,'/api/wiring/revoke',change())
  await told('查找期间接线变了，没有拿到结果。')
  await app(page).locator('body').evaluate(() => window.held.resolve())
  await caller.waitForTimeout(150)
  assert.equal(await away.locator('.found li').count(),0)
  await press(caller,again)
  await told('还没有接线，要由用户确认。')
  assert.equal(run('./lg','why','call').ended.detail.reason,'revoked')
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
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
  assert.equal(left,true)
  // The session is over: nothing reconnects.
  const next = wiring.attend({ key:'k',generation:2,token:'t' },() => {})
  over = true
  opened[5].onclose()
  assert.equal(timers.length,2)
  await assert.rejects(next.call(lines,'find'),{ code:'OFFLINE' })
})
