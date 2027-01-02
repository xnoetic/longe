import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { cpSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// What the tests about several applications share: a throwaway profile with the M4 samples, and the owner's own
// steps in 应用管理.
export const report = join(root,'artifacts/verification')
export const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))
export const app = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
export const bench = page => page.frameLocator('#surface iframe[title="Agent 工作台"]')
// After a resize, headless Chrome on macOS keeps a window lower than the page, and the pointer below it never reaches
// a sandboxed application. The outer height includes about 88 pixels that the page does not get.
export async function fitWindow(page) {
  if (process.platform !== 'darwin') return
  const session = await page.context().newCDPSession(page)
  try {
    const { windowId } = await session.send('Browser.getWindowForTarget'), { width,height } = page.viewportSize()
    await session.send('Browser.setWindowBounds',{ windowId,bounds:{ width,height:height + 120 } })
  } finally { await session.detach() }
}
export const trusted = (page,path,body) => page.evaluate(async ([path,body]) => {
  const reply = await fetch(path,{ method:body ? 'POST' : 'GET',credentials:'omit',body:body && JSON.stringify(body),
    headers:{ 'Content-Type':'application/json','X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })
  return reply.json()
},[path,body])
// Chrome routes the pointer into a new sandbox a few frames after it is painted. `x`: where to meet it. The first few
// pixels of a page belong to the divider beside it.
// The same gap can open again between that and the click. The click then lands on the page around the sandbox, and
// Playwright reports it as done. So the sandbox itself says whether it was pressed; only a press it never saw is repeated.
export async function press(page,target,x = 4) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position:{ x:x + i % 2,y:4 } })
    if (await target.evaluate(el => el.matches(':hover'))) {
      const sandbox = await target.evaluateHandle(el => {
        const frame = el.ownerDocument.defaultView
        let pressed = false
        const note = () => { pressed = true }
        frame.addEventListener('pointerdown',note,{ capture:true,once:true })
        return () => {
          frame.removeEventListener('pointerdown',note,true)
          return pressed
        }
      })
      // click() has dispatched pointerdown by the time it returns. Only a definite miss permits a retry.
      // A slow acknowledgement or a page replaced by the click does not mean it missed.
      let pressed
      try { await target.click() }
      finally {
        pressed = await sandbox.evaluate(read => read()).catch(() => undefined)
        await sandbox.dispose()
      }
      if (pressed !== false) return
    }
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

// A throwaway profile with locally signed M4 samples, in one owner window. `extra`: more of the
// environment the Host starts in. `samples:false`: as Longe comes, without either.
export async function begin(t,{ extra = {},samples = true } = {}) {
  assert.ok(chrome,'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report,{ recursive:true })
  const dir = mkdtempSync(join(tmpdir(),'longe-wiring-'))
  const env = { ...process.env,...extra,LONGE_DEV_HOME:join(dir,'profile'),LONGE_TEST_FILE:join(dir,'entry'),LONGE_DEV_PREBUILT:'1',PATH:dir+':'+process.env.PATH }
  // The only test adapter: the system opener writes the one-time address here instead of starting a browser.
  writeFileSync(join(dir,process.platform === 'darwin' ? 'open' : 'xdg-open'),'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n',{ mode:0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0],args.slice(1),{ cwd:root,env,encoding:'utf8' })).result
  const own = { dir,env,run,up:false,browser:null,outside:[],errors:[],sockets:[],origin:'' }
  t.after(async () => {
    try { await own.browser?.close() }
    finally {
      if (own.up) run('bash','build/local.sh','down')
      rmSync(dir,{ recursive:true,force:true })
    }
  })
  own.origin = run('./desktop/应用管理.command').origin
  own.up = true
  own.browser = await chromium.launch({ executablePath:chrome,headless:true,args:['--disable-background-networking'] })
  own.context = await own.browser.newContext({ viewport:{ width:1120,height:700 },locale:'zh-CN',reducedMotion:'reduce' })
  own.context.setDefaultTimeout(12000)
  own.context.on('page',p => {
    p.on('pageerror',e => own.errors.push(e.message))
    p.on('websocket',socket => own.sockets.push(socket))
  })
  await own.context.route('**/*',route => {
    if (new URL(route.request().url()).origin === own.origin) return route.continue()
    own.outside.push(route.request().url())
    return route.abort()
  })
  own.page = await own.context.newPage()
  await own.page.goto(readFileSync(env.LONGE_TEST_FILE,'utf8'))
  if (!samples) return own
  // R-24. The management page and lg share this temporary profile’s signing key.
  await own.page.locator('#pack:not([hidden])').waitFor({state:'attached'})
  const seeded = run('./lg','data','seed','m4','--write')
  t.after(() => rmSync(seeded.folder,{ recursive:true,force:true }))
  own.publisher = seeded.publisher
  own.file = name => seeded.packages.find(p => p.name === name).file
  own.find = id => run('./lg','api','state').applications.find(a => a.id === id)
  own.why = (id = 'dev.longe.wired.tasks') => {
    const answer = run('./lg','why','call')
    return (answer.calls ?? [answer]).find(c => c.app === id)
  }
  return own
}
export const modal = page => page.locator('#modal')
export const act = (page,name) => modal(page).getByRole('button',{ name,exact:true }).click()
export const row = (page,name) => page.locator('#list article').filter({ has:page.getByRole('heading',{ name,exact:true }) })
// One line of 「接线」: what it says and how it stands.
export const wire = (page,name) => page.locator('#wiringList .wire').filter({ has:page.locator('.relationName span:first-child',{ hasText:new RegExp('^'+name+'$') }) })
export const wireAct = (page,name,word) => wire(page,name).getByRole('button',{ name:new RegExp('^'+word+'，') })
export const stands = (page,name,state) => wire(page,name).locator('.wireState').filter({ hasText:new RegExp('^'+state+'$') }).waitFor()
export async function review(page,file) {
  const trigger = page.locator('#first:visible,#add:visible').first()
  const chooser = page.waitForEvent('filechooser')
  await trigger.click()
  await modal(page).getByRole('button',{ name:'从文件添加',exact:true }).click()
  await (await chooser).setFiles(file)
  await modal(page).locator('#actions button').first().waitFor()
}
export async function install(own,name,heading,page = own.page) {
  await review(page,own.file(name))
  await modal(page).locator('#actions .primary').click()
  await row(page,heading).getByText('运行中').waitFor()
}
export async function manage(page) {
  await page.locator('#barBrand').click()
  await page.locator('#list').waitFor()
}
export async function visit(page,name) {
  await row(page,name).getByRole('button',{ name:'打开',exact:true }).click()
  await app(page).getByText('已打开',{ exact:true }).waitFor()
}
// Both widths and both themes. Nothing may leave its box, and every control keeps its size.
export async function shots(page,name,scope,widths = [1120,390]) {
  for (const width of widths) for (const colorScheme of ['light','dark']) {
    await page.setViewportSize({ width,height:900 })
    await page.evaluate(dark => {
      document.getElementById('layout').classList.toggle('dark',dark)
      document.documentElement.style.colorScheme = dark ? 'dark' : 'light'
      return new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))
    },colorScheme === 'dark')
    const wrong = await page.locator(scope).evaluate(box => {
      if (box.tagName !== 'DIALOG') box.scrollIntoView({ block:'end' })
      const out = [], edge = box.getBoundingClientRect(), shown = [...box.querySelectorAll('*')].filter(e => e.getClientRects().length)
      if (document.documentElement.scrollWidth > innerWidth) out.push('page scrolls sideways')
      for (const e of shown) {
        const r = e.getBoundingClientRect()
        if (r.right > edge.right + 1 || r.left < edge.left - 1) out.push('outside: ' + e.className + ' ' + e.textContent.slice(0,20))
        if (e.tagName === 'BUTTON' && r.height < 36) out.push('small: ' + e.textContent)
      }
      const buttons = shown.filter(e => e.tagName === 'BUTTON' || e.classList.contains('wireState')).map(e => [e.textContent,e.getBoundingClientRect()])
      buttons.forEach(([a,x],i) => buttons.slice(i + 1).forEach(([b,y]) => {
        if (x.left < y.right - 1 && y.left < x.right - 1 && x.top < y.bottom - 1 && y.top < x.bottom - 1) out.push('overlap: ' + a + ' / ' + b)
      }))
      return out
    })
    assert.deepEqual(wrong,[],name + ' ' + width + ' ' + colorScheme)
    await page.screenshot({ path:join(report,name + (colorScheme === 'dark' ? '-dark' : '') + '-' + width + '.png') })
  }
  await page.evaluate(() => { document.getElementById('layout').classList.remove('dark'); document.documentElement.style.colorScheme = '' })
  await page.setViewportSize({ width:1120,height:700 })
}
// The application with a background program, one version of it, in the folder the fixture reads as Longe's own
// catalogue. `mode` makes that version fail in one way.
export const shelved = '后台随记'
export const shelf = own => join(own.dir,'shelf')
export function ship(own,version,mode) {
  const program = join(root,'tests/Longe.AppWorker.Sample/bin/Debug/net10.0')
  const folder = join(shelf(own),'notes'), source = join(root,'tests/applications/worker-notes')
  assert.ok(existsSync(join(program,'Longe.AppWorker.Sample.dll')),'Build tests/Longe.AppWorker.Sample first')
  rmSync(folder,{ recursive:true,force:true })
  mkdirSync(join(folder,'program'),{ recursive:true })
  for (const file of readdirSync(program).filter(f => f.endsWith('.dll'))) cpSync(join(program,file),join(folder,'program',file))
  if (mode) writeFileSync(join(folder,'program','mode.' + mode + '.dll'),mode)
  const manifest = JSON.parse(readFileSync(join(source,'longe-plugin.json'),'utf8'))
  writeFileSync(join(folder,'longe-plugin.json'),JSON.stringify({ ...manifest,version }))
  cpSync(join(source,'notes.html'),join(folder,'notes.html'))
}
// 「随附应用」, as the owner presses it. With one on offer that is its preview, with more it is the list.
export async function take(page) {
  await page.locator('#firstBundled:visible,#bundled:visible').first().click()
  await modal(page).locator('#actions button').first().waitFor().catch(async error => {
    throw new Error('Nothing opened: ' + await page.locator('#note').textContent() + ' / ' + await modal(page).textContent(),{ cause:error })
  })
}
export async function until(done,what) {
  for (let i = 0; !await done(); i++) {
    assert.ok(i < 300,'Still waiting: ' + what)
    await new Promise(go => setTimeout(go,50))
  }
}
// The product ships no wiring plan yet, and nothing in it fails on purpose. The same Host, records and page run with
// what is supplied from outside, on the profile `begin` made.
export async function fixture(t,own,args) {
  if (own.up) own.run('bash','build/local.sh','down')
  own.up = false
  await own.context.close()
  const dll = join(root,'tests/Longe.WiringFixture/bin/Debug/net10.0/Longe.WiringFixture.dll')
  assert.ok(existsSync(dll),'Build tests/Longe.WiringFixture first')
  const log = join(own.dir,'fixture.log')
  let host = null, exited = null, context = null
  const end = async (signal = 'SIGTERM') => {
    await context?.close()
    context = null
    if (host && host.exitCode === null && host.signalCode === null) { host.kill(signal); await exited }
  }
  t.after(() => end())
  // `home`: opened from the Longe icon. Otherwise from the one for 应用管理. More windows open at the same moment.
  const start = async ({ home = false,windows = 1 } = {}) => {
    const out = openSync(log,'a',0o600)
    host = spawn('dotnet',[dll,...args],{ cwd:root,env:{ ...own.env,DOTNET_ENVIRONMENT:'Development',ASPNETCORE_ENVIRONMENT:'Development' },stdio:['ignore',out,out] })
    exited = new Promise(done => host.once('exit',done))
    const entries = []
    const enter = () => {
      own.run('./lg','login','--open',...(home ? [] : ['--apps']),'--write')
      entries.push(readFileSync(own.env.LONGE_TEST_FILE,'utf8'))
    }
    for (let i = 0; !entries.length; i++) {
      assert.ok(i < 100 && host.exitCode === null,'The fixture host did not start: ' + readFileSync(log,'utf8').slice(-600))
      await new Promise(done => setTimeout(done,150))
      try { enter() } catch { /* still starting */ }
    }
    while (entries.length < windows) enter()
    context = await own.browser.newContext({ viewport:{ width:1120,height:700 },locale:'zh-CN',reducedMotion:'reduce',acceptDownloads:true })
    context.setDefaultTimeout(12000)
    const origin = new URL(entries[0]).origin
    own.posts = []
    context.on('page',p => p.on('pageerror',e => own.errors.push(e.message)))
    context.on('request',request => { if (request.method() === 'POST') own.posts.push(new URL(request.url()).pathname) })
    // Every dialog a page opens, from the first moment on.
    await context.addInitScript(() => {
      const show = HTMLDialogElement.prototype.showModal
      window.asked = []
      HTMLDialogElement.prototype.showModal = function() { window.asked.push(this.id); return show.call(this) }
    })
    await context.route('**/*',route => {
      if (new URL(route.request().url()).origin === origin) return route.continue()
      own.outside.push(route.request().url())
      return route.abort()
    })
    const pages = await Promise.all(entries.map(async entry => {
      const page = await context.newPage()
      await page.goto(entry)
      if (home) await bench(page).locator('#input').waitFor({ timeout:60000 })
      else await page.locator('#add:visible,#first:visible').first().waitFor()
      return page
    }))
    return windows > 1 ? pages : pages[0]
  }
  // `signal`: how the one before it ends.
  return { start,end,again:async (signal,options) => { await end(signal); return start(options) } }
}
