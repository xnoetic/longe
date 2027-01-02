import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { arch, platform, release as osRelease, tmpdir } from 'node:os'
import { createHash } from 'node:crypto'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { sampleNetwork } from './loopback.mjs'

const report = join(root,'artifacts/verification')
const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))

function launcher(dir, repo = root) {
  const ticketFile = join(dir,'launch-url')
  const env = { ...process.env, LONGE_DEV_HOME: join(dir,'profile'), LONGE_DEV_PREBUILT:'1',
    PATH:dir + ':' + process.env.PATH, LONGE_TEST_FILE: ticketFile }
  const opener = join(dir,process.platform === 'darwin' ? 'open' : 'xdg-open')
  // This is the only test adapter. The host, login ticket, apps, frames and HTTP requests are real.
  writeFileSync(opener,'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener,0o700)
  function run(...args) {
    const proc = spawnSync(args[0],args.slice(1),{cwd:repo, env, encoding:'utf8', timeout:55000})
    assert.equal(proc.status,0,'Local launcher failed: ' + proc.stdout.slice(0,450))
    return JSON.parse(proc.stdout).result
  }
  function take() {
    const target = readFileSync(ticketFile,'utf8')
    unlinkSync(ticketFile)
    const url = new URL(target)
    assert.equal(url.hostname,'127.0.0.1')
    assert.ok(/^#ticket=[a-f0-9]{64}$/.test(url.hash))
    return target
  }
  return {run,take}
}
async function geometry(page, selector = 'body') {
  const result = await page.locator(selector).evaluate(node => {
    const view = node.ownerDocument.defaultView
    const width = view.innerWidth
    const visible = [...node.querySelectorAll('button,a,textarea,h1,dd,aside,form')]
      .filter(x => x.getClientRects().length && getComputedStyle(x).visibility !== 'hidden')
    return { width, scroll:node.ownerDocument.documentElement.scrollWidth,
      clipped:visible.filter(x => x.getBoundingClientRect().right > width + 2 ||
        x.getBoundingClientRect().left < -2).map(x => x.id || x.tagName) }
  })
  assert.ok(result.scroll <= result.width + 2, JSON.stringify(result))
  assert.deepEqual(result.clipped,[])
}
async function pageWithTicket(context,ticket,expected) {
  const page = await context.newPage()
  try { await page.goto(ticket) } catch { throw Error('Could not open the local launcher target') }
  await page.locator(expected).waitFor()
  assert.equal(new URL(page.url()).hash,'')
  return page
}

const text = (page,selector,expected) => page.waitForFunction(
  ([sel,needle]) => document.querySelector(sel)?.textContent.includes(needle),[selector,expected],{timeout:12000})
const row = (page,name) => page.locator('#list article').filter({has:page.getByRole('heading',{name,exact:true})})
// A-35. Parked and side documents stay mounted. Locate the visible main document explicitly.
const frame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
// Pages of one context share a headless window, and the last viewport change sized it. On macOS,
// mouse input outside that window never reaches a sandboxed application frame.
async function fitWindow(page) {
  if (process.platform !== 'darwin') return
  const session = await page.context().newCDPSession(page)
  try {
    const {windowId} = await session.send('Browser.getWindowForTarget')
    await session.send('Browser.setWindowBounds',{windowId,bounds:page.viewportSize()})
  } finally { await session.detach() }
}
const beside = page => page.frameLocator('#surface .appPane[data-slot="side"]:not([hidden]) iframe')
const menu = (page,name) => row(page,name).getByRole('button',{name:'管理'+name}).click()
const dialogAction = (page,name) => page.locator('#modal').getByRole('button',{name,exact:true}).click()
const fact = (page,label) => page.locator('#body > dl').getByText(label,{exact:true})
  .locator('xpath=following-sibling::dd[1]')
const declared = '读取自己的数据、保存自己的数据'
async function expectAccess(page,requested,available) {
  await fact(page,'声明能力').waitFor()
  assert.equal(await fact(page,'声明能力').textContent(),requested)
  assert.equal(await fact(page,'当前可用权限').textContent(),available)
}
// UI spec item 5. Field groups in one dialog share the value edge; secondary actions look alike.
async function uniformDialog(page,actions = false) {
  const layout = await page.locator('#body').evaluate(body => {
    const groups = [...body.querySelectorAll('details')]
    groups.forEach(d => { d.open = true })
    const lefts = [...body.querySelectorAll('dd')].map(dd => Math.round(dd.getBoundingClientRect().left))
    const borders = [...body.querySelectorAll('.split button')].map(b => getComputedStyle(b).borderTopStyle)
    groups.forEach(d => { d.open = false })
    const removal = body.querySelector('.split .remove')
    const removalLast = !removal || removal === removal.parentElement.lastElementChild
    const latin = [...body.querySelectorAll('dt,summary,h2,p')].filter(n => /[A-Za-z]{3,}/.test(n.textContent)).map(n => n.textContent)
    return { lefts:[...new Set(lefts)], borders:[...new Set(borders)], latin, removalLast }
  })
  assert.equal(layout.lefts.length,1,JSON.stringify(layout))
  assert.ok(layout.borders.every(style => style === 'solid'),JSON.stringify(layout))
  assert.deepEqual(layout.latin,[],JSON.stringify(layout))
  if (actions) assert.ok(layout.borders.length && layout.removalLast,JSON.stringify(layout))
}
const stateFor = (run, id='dev.longe.notes') =>
  run('./lg','api','state').applications.find(item => item.id === id).installation

function revision(run,dir,version,entry) {
  const src = join(dir,version)
  cpSync(join(root,'tests/applications/notebook'),src,{recursive:true})
  const meta = join(src,'longe-plugin.json')
  writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta)), version }))
  if (entry) writeFileSync(join(src,'note.html'),entry)
  return run('./lg','pack',src,join(dir,version+'.longe'),'--write').file
}
// A third application for the first-installation case. Same signed fixture, another identity.
function another(run,dir,id,name) {
  const src = join(dir,id)
  cpSync(join(root,'tests/applications/notebook'),src,{recursive:true})
  const meta = join(src,'longe-plugin.json')
  writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta)), packageId:id, name }))
  // Give the copies distinct headings as well as independent manifests.
  assert.match(name,/^\p{Script=Han}+$/u)
  const html = join(src,'note.html')
  writeFileSync(html,readFileSync(html,'utf8').replaceAll('随记',name))
  return run('./lg','pack',src,join(dir,id+'.longe'),'--write').file
}
// A-38. The network finally delivers the original bytes of a request that was cut off earlier.
const deliverLate = (page,body) => page.evaluate(async body => {
  const reply = await fetch('/api/actions',{ method:'POST',credentials:'omit',body,
    headers:{ 'Content-Type':'application/json','X-Longe-Client':'ui',
      Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })
  return reply.json()
},body)
// The resize event arrives with the next frame. Measure and capture the layout it produced, not the one before it.
const settled = page => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))))
async function sizes(page, name, widths=[1120,390,320]) {
  for (const width of widths) {
    await page.setViewportSize({width,height:width>760 ? 700 : 844})
    await settled(page)
    await geometry(page)
    if (width === 1120 || width === 390)
      await page.screenshot({path:join(report,name+'-'+width+'.png'),fullPage:true})
  }
  await page.setViewportSize({width:1120,height:700})
  // A macOS headless window can still be narrow after the viewport expands.
  // Real pointer events outside that window never reach the application iframe.
  await fitWindow(page)
  await settled(page)
}
async function selectFile(page,path,heading,button) {
  const pick = page.waitForEvent('filechooser')
  // 「添加应用」 asks where from. 「重装」 and 「选择安装包」 already know it is a file.
  const adding = await button.evaluate(b=>['first','add'].includes(b.id))
  await button.click()
  if (adding) await page.locator('#modal').getByRole('button',{name:'从文件添加',exact:true}).click()
  await (await pick).setFiles(path)
  await page.locator('#modal[open]').waitFor()
  await text(page,'#heading',heading)
}
async function confirm(page,name) {
  await dialogAction(page,'确认'+name)
  await page.locator('#modal').waitFor({state:'hidden'})
}
async function approve(page,name) {
  await confirm(page,name)
  await text(page,'#note','已'+name)
  await page.locator('#add:enabled').waitFor()
}
async function install(page,path,name,first=false) {
  await selectFile(page,path,'安装「'+name+'」',page.locator(first?'#first':'#add'))
  await approve(page,'安装')
  // A first installation is not in the earlier list. The notice still names the application.
  await text(page,'#note','「'+name+'」已安装')
  await row(page,name).getByText('运行中').waitFor()
}
async function openNote(page,name = '随记') {
  await row(page,name).getByRole('button',{name:'打开'}).click()
  const app = frame(page)
  await app.locator('textarea:enabled').waitFor()
  return app.locator('textarea')
}
async function library(page) {
  if (await page.locator('#rail[aria-modal=true]').isVisible()) await page.keyboard.press('Escape')
  await page.locator('#barBrand').click()
}
// The band opens applications. In 应用管理 it steps aside and the list opens them. A small window folds
// the band to one line of names. A name that does not fit there is one unfold away.
async function fromBand(page,name,side=false) {
  if (!side && await page.locator('#library').isVisible()) return row(page,name).getByRole('button',{name:'打开'}).click()
  const band = page.locator('#deskband')
  await band.waitFor()
  const folded = await band.getAttribute('data-open')==='false', fold = async open => {
    await page.locator('#deskToggle').press('Enter')
    await page.locator('#deskband[data-open='+open+']').waitFor()
  }
  const short = band.locator('.deskName').getByText(name,{exact:true})
  if (folded && !side && await short.isVisible()) return short.click()
  if (folded) await fold(true)
  const tile = band.locator('.deskTile').filter({has:page.locator('.deskOpen b').getByText(name,{exact:true})})
  if (side) {
    await tile.hover()
    await tile.locator('.deskMore').click()
    await page.getByRole('menuitem',{name:'并排打开',exact:true}).click()
  } else await tile.locator('.deskOpen').click()
  if (folded) await fold(false)
}
// R-47 (A-49). A profile that never chose starts with developer mode on, and says so. lg signs only then.
const developerMode = page => page.locator('#developerBadge').waitFor()
// R-22. Once closed, only the owner opens it again, in 应用管理, through its one trusted confirmation.
async function reopenDeveloper(page) {
  await page.getByRole('switch',{name:'开发者模式',exact:true}).click()
  await dialogAction(page,'打开开发者模式')
  await page.locator('#modal').waitFor({state:'hidden'})
  await developerMode(page)
}
// A newly attached sandbox can paint before headless Chrome routes the pointer into it.
// A click in that gap lands on the Host's iframe element and is lost. The same gap, a few
// frames long, follows the closing of a modal dialog above the sandbox and a growing viewport.
async function routed(page,target) {
  for(let i=0;;i++){
    await target.hover({position:{x:4+i%2,y:4}})
    if(await target.evaluate(el=>el.matches(':hover')))return
    assert.ok(i<100,'The application frame never received the pointer')
    await page.waitForTimeout(50)
  }
}
async function saveNote(page) {
  await frame(page).getByText('有修改未保存',{exact:true}).waitFor()
  // A newly attached cross-origin frame can accept keyboard input before
  // Chrome routes its first pointer event into the document. Verify the actual
  // target before issuing a single click, never retry a potentially committed save.
  const save=frame(page).locator('#save')
  await routed(page,save)
  const [saved]=await Promise.all([
    page.waitForResponse(response=>new URL(response.url()).pathname==='/api/call' &&
      response.request().postDataJSON()?.operation==='data.write'),
    save.click()
  ])
  assert.equal(saved.status(),200)
  await frame(page).getByText('已保存',{exact:true}).waitFor()
}
async function writeNote(page,body,name = '随记') {
  const entry = await openNote(page,name)
  await entry.fill(body)
  await saveNote(page)
  await library(page)
}

test('S-1..S-9 / real browser and launcher, synthetic local data, no outside requests', {timeout:180000}, async t => {
  assert.ok(chrome,'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-browser-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
  let running = false
  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })

  const started = run('./desktop/应用管理.command')
  running = true
  const second = run('bash','build/local.sh','up')
  assert.equal(started.reused,false)
  assert.equal(second.reused,true)
  assert.equal(started.instance,second.instance)
  // The host forbids workers by CSP. Playwright's optional blocking shim itself tries to
  // access navigator.serviceWorker in the opaque editor, which Chrome correctly rejects.
  const context = await browser.newContext({viewport:{width:1440,height:900},locale:'zh-CN'})
  context.setDefaultTimeout(12000)
  const outside = [], errors = [], managementReads = []
  let origin = started.origin
  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) {
      outside.push(url.protocol)
      return route.abort()
    }
    return route.continue()
  })
  context.on('page', page => {
    page.on('pageerror', e => {
      // The fixture is synthetic. Exclude one-time URLs or credentials from diagnostics.
      const detail = [e.name,e.message,e.stack?.split('\n').slice(1,3).join(' ')].join(' ')
        .replace(/https?:\/\/[^\s)]+/g,'[local]').replace(/[a-fA-F0-9]{32,}/g,'[redacted]')
      if (!errors.includes(detail)) errors.push(detail)
    })
    page.on('request', request => {
      const path = new URL(request.url()).pathname
      if (path === '/api/workbench' || path.startsWith('/api/open/')) managementReads.push('open')
    })
  })
  const page = await pageWithTicket(context,take(),'#first')
  let trialRequests = 0
  page.on('request',request=>{
    if (new URL(request.url()).pathname === '/api/trial') trialRequests++
  })
  assert.equal(new URL(page.url()).pathname,'/apps')
  assert.equal(await page.title(),'应用管理 · Longe Host')
  assert.equal(await page.locator('iframe').count(),0)
  // Offline help ships with examples. It must be closed and none may leak into the live workspace.
  assert.equal(await page.locator('#helpReader').isVisible(),false)
  assert.equal(await page.locator('#layout').getByText(/升级到|随记|待办/).count(),0)
  assert.equal(await page.getByText(/升级到|随记|待办/).filter({visible:true}).count(),0)
  assert.equal(await page.locator('#firstBundled').innerText(),'打开工作台')
  assert.equal(await page.locator('#rail .appLink,#rail #manage').count(),0)
  const direct = await context.request.get(origin + '/')
  assert.equal(new URL(direct.url()).pathname,'/apps')
  const policy = direct.headers()['content-security-policy']
  assert.match(policy,/form-action 'none'/)
  assert.match(policy,/worker-src 'none'/)
  assert.deepEqual(run('./lg','api','state').applications,[])
  await sizes(page,'empty',[1440,1120,820,390,320])
  await developerMode(page)
  const [notes,tasks] = run('./lg','data','seed','--write').files
  const altered = join(dir,'altered.longe')
  writeFileSync(altered,JSON.stringify({...JSON.parse(readFileSync(notes)),signature:JSON.parse(readFileSync(tasks)).signature}))
  await selectFile(page,altered,'无法添加应用',page.locator('#first'))
  await text(page,'#body','签名')
  await dialogAction(page,'取消')
  await selectFile(page,notes,'安装「随记」',page.locator('#first'))
  for (const detail of ['本机开发者','1.0.0','读取自己的数据','保存自己的数据','notebook.longe'])
    await text(page,'#body',detail)
  await uniformDialog(page)
  await sizes(page,'preview')
  assert.equal(await page.locator('iframe').count(),0)
  assert.equal(trialRequests,0)
  assert.equal(await page.evaluate(() => document.activeElement.id),'dismiss')
  await page.keyboard.press('Escape')
  await page.locator('#modal').waitFor({state:'hidden'})
  assert.equal(await page.evaluate(() => document.activeElement.id),'first')
  assert.equal(trialRequests,0)
  assert.deepEqual(run('./lg','api','state').applications,[])
  await install(page,notes,'随记',true)
  await install(page,tasks,'待办')
  assert.equal(trialRequests,2)
  assert.equal(await page.locator('iframe').count(),0)
  await sizes(page,'management',[1440,1120,820,390,320])
  await menu(page,'随记')
  await expectAccess(page,declared,declared)
  await uniformDialog(page,true)
  await page.keyboard.press('Escape')
  // D-67. Clicking bottom-left #runtime opens a dismissible modal without replacing #library (no separate #health page).
  assert.equal(await page.locator('#health').count(),0)
  await page.locator('#runtime').click()
  const runtimeDialog = page.locator('#runtimeDialog')
  await runtimeDialog.waitFor()
  const rtBox = await runtimeDialog.boundingBox()
  assert.ok(rtBox && rtBox.x >= 16 && rtBox.y >= 16 && rtBox.width < 1120 - 32,
    `Runtime modal must stay smaller than main page: ${JSON.stringify(rtBox)}`)
  assert.equal(await page.locator('#library').isVisible(),true)
  await text(page,'#runtimeDialog','2 个运行中')
  await text(page,'#runtimeDialog','生命周期监督')
  // UI spec. Services are listed in Chinese only; the runtime's type name is on hover.
  assert.equal(await runtimeDialog.evaluate(n => /[A-Za-z]{3,}/.test(n.innerText.replaceAll('Longe Host',''))),false)
  assert.equal(await runtimeDialog.locator('.service[title="ILifecycleSupervisor"]').count(),1)
  await sizes(page,'runtime',[1120,320])
  // Clicking the backdrop outside #runtimeDialog closes it and restores focus to #runtime.
  await page.setViewportSize({width:1120,height:760})
  await page.mouse.click(8, 8)
  await runtimeDialog.waitFor({state:'hidden'})
  assert.equal(await page.evaluate(()=>document.activeElement?.id),'runtime')
  await library(page)
  assert.deepEqual(managementReads,[])
  const initialLoads = managementReads.length
  await writeNote(page,'第一章')
  await row(page,'待办').getByRole('button',{name:'打开'}).click()
  // The click starts a Host request. Count both sandboxes only after the new document arrives.
  await page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe[title="待办"]').waitFor()
  assert.deepEqual(await page.locator('#surface iframe').evaluateAll(items=>items.map(f=>f.getAttribute('sandbox'))),
    ['allow-scripts','allow-scripts'])
  await frame(page).getByText('已打开',{exact:true}).waitFor()
  await frame(page).getByLabel('新待办').fill('一件独立的事')
  await routed(page,frame(page).getByRole('button',{name:'添加'}))
  await frame(page).getByRole('button',{name:'添加'}).click()
  await frame(page).getByText('已保存',{exact:true}).waitFor()
  await sizes(page,'application',[390,320])
  await library(page)
  const beforeTasks = stateFor(run,'dev.longe.tasks')
  // A-32 / S-3. A detail left open in another window must stop advertising old access.
  assert.equal(run('./desktop/应用管理.command').reused,true)
  const observer = await pageWithTicket(context,take(),'#library')
  await menu(observer,'随记')
  await expectAccess(observer,declared,declared)
  for (let generation = 2; generation <= 8; generation++) {
    await menu(page,'随记')
    await dialogAction(page,'停用')
    await approve(page,'停用')
    await row(page,'随记').getByText('已停用',{exact:true}).waitFor()
    if (generation === 2) {
      await fact(observer,'当前可用权限').filter({hasText:/^无$/}).waitFor()
      await expectAccess(observer,declared,'无')
      await observer.locator('#body').getByRole('button',{name:'启用',exact:true}).waitFor()
      await observer.close()
      await menu(page,'随记')
      await expectAccess(page,declared,'无')
      await sizes(page,'disabled')
      await page.keyboard.press('Escape')
    }
    await row(page,'随记').getByRole('button',{name:'启用'}).click()
    await approve(page,'启用')
    await row(page,'随记').getByText('运行中').waitFor()
  }
  const atEight = stateFor(run)
  assert.equal(atEight.generation,8)
  assert.equal(atEight.receiptCount,15)
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),beforeTasks)
  assert.equal(run('./desktop/应用管理.command').reused,true)
  const editor = await pageWithTicket(context,take(),'#library')
  const draft = await openNote(editor)
  assert.equal(await draft.inputValue(),'第一章')
  await draft.fill('尚未保存')
  assert.equal(run('./desktop/应用管理.command').reused,true)
  const b = await pageWithTicket(context,take(),'#library')
  for (const view of [page,b]) {
    await view.locator('#runtime').click()
    await view.locator('#runtimeDialog').waitFor()
    await view.locator('#reload').click()
    await text(view,'#runtimeDialog','第 8 代')
    await view.mouse.click(8, 8)
    await view.locator('#runtimeDialog').waitFor({state:'hidden'})
    await library(view)
  }
  // A-29. Failure to refresh state is distinct from a missing receipt. Preserve both rows on retry.
  await page.route('**/api/state',route => route.abort('failed'))
  await library(page)
  await text(page,'#stale','上次的记录')
  await page.locator('#stale').waitFor()
  assert.doesNotMatch(await page.locator('#stale').innerText(),/lg |重启|重新启动|原页面/)
  assert.equal(await page.locator('#ready').textContent(),'未连接')
  assert.equal(await page.locator('#ready.ok').count(),0)
  await row(page,'随记').waitFor()
  await row(page,'待办').waitFor()
  assert.equal(await page.locator('#list .status.running').count(),0)
  assert.equal(await page.locator('#list .status').filter({hasText:'待刷新'}).count(),2)
  await sizes(page,'connection',[1120,390,320])
  await menu(page,'随记')
  await expectAccess(page,declared,'待刷新')
  await page.keyboard.press('Escape')
  // A-29. Repeated failures alone cannot establish that the process restarted.
  await page.locator('#reconnect').click()
  await text(page,'#connectionMessage','从桌面打开「应用管理」')
  assert.doesNotMatch(await page.locator('#stale').innerText(),/lg |重启|重新启动|原页面/)
  assert.equal(await page.locator('#list .status').filter({hasText:'待刷新'}).count(),2)
  await sizes(page,'reopen',[1120,390,320])
  await page.unroute('**/api/state')
  await page.locator('#reconnect').click()
  await page.locator('#stale').waitFor({state:'hidden'})
  assert.equal(await page.locator('#ready').textContent(),'已连接')
  assert.equal(await page.locator('#list .status.running').count(),2)
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),beforeTasks)
  assert.deepEqual(stateFor(run),atEight)
  await menu(b,'随记')
  await dialogAction(b,'停用')
  const update = revision(run,dir,'1.2.0')
  await selectFile(page,update,'升级「随记」',page.locator('#add'))
  await text(page,'#body','1.0.0 → 1.2.0')
  let sends = 0, id, peerId, peerSends = 0
  await page.route('**/api/actions',async route => {
    const command = route.request().postDataJSON().change
    if (command.action === 'upgrade') { sends++; id = command.requestId }
    else { assert.equal(command.action,'disable'); peerSends++; peerId = command.requestId }
    const reply = await route.fetch()
    assert.equal(reply.status(),200)
    assert.equal((await reply.json()).phase,'applied')
    await route.abort('failed')
  })
  await confirm(page,'升级')
  await text(page,'#unanswered','无需重复操作')
  assert.equal(await page.locator('#note').isVisible(),false)
  assert.equal(await page.locator('#stale').isVisible(),false)
  assert.equal(await page.locator('#ready').textContent(),'已连接')
  // A-29 / S-7. This unresolved acknowledgement cannot disable the second app's controls.
  await row(page,'随记').getByRole('button',{name:'核对'}).waitFor()
  await text(page,'#unanswered','随记')
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),beforeTasks)
  assert.equal(await page.locator('#add').isEnabled(),true)
  await menu(page,'随记')
  await expectAccess(page,declared,'待核对')
  assert.equal(await page.locator('#body').getByRole('button',{name:'停用'}).count(),0)
  await page.keyboard.press('Escape')
  await menu(page,'待办')
  await dialogAction(page,'停用')
  await confirm(page,'停用')
  await row(page,'待办').getByRole('button',{name:'核对'}).waitFor()
  await text(page,'#unanswered','2 个应用')
  assert.equal(peerSends,1)
  assert.notEqual(peerId,id)
  const peerDisabled = stateFor(run,'dev.longe.tasks')
  assert.equal(peerDisabled.latest.requestId,peerId)
  assert.equal(peerDisabled.state,'disabled')
  await sizes(page,'reconcile',[1120,390,320])

  // A-29, S-7. Hold the first receipt open until the other app has been enabled.
  // A page lock or waiting for the whole batch before updating either row would deadlock.
  const queried = []
  let releaseReceipt
  const holdReceipt = new Promise(resolve => { releaseReceipt = resolve })
  await page.route('**/api/receipt/**',async route => {
    const receiptId = new URL(route.request().url()).pathname.split('/').at(-1)
    queried.push(receiptId)
    if (receiptId === id) {
      await holdReceipt
      return route.abort('failed')
    }
    return route.continue()
  })
  try {
    await page.reload({waitUntil:'domcontentloaded'})
    await row(page,'待办').getByRole('button',{name:'启用'}).waitFor()
    const checking = row(page,'随记').getByRole('button',{name:'核对中'})
    await checking.waitFor()
    assert.equal(await checking.isDisabled(),true)
    assert.equal(await page.locator('#query').isDisabled(),true)
    assert.equal(await page.locator('#stale').isVisible(),false)
    assert.deepEqual(queried.slice().sort(),[id,peerId].sort())
    await page.unroute('**/api/actions')
    await row(page,'待办').getByRole('button',{name:'启用'}).click()
    await approve(page,'启用')
    await row(page,'待办').getByText('运行中').waitFor()
    assert.equal(await checking.isVisible(),true)
    await text(page,'#unanswered','随记')
    assert.deepEqual(queried.slice().sort(),[id,peerId].sort())
    assert.equal(sends,1)
    assert.equal(peerSends,1)
  } finally {
    releaseReceipt()
  }
  await row(page,'随记').getByRole('button',{name:'核对',exact:true}).waitFor()
  await text(page,'#unanswered','稍后再查')
  assert.equal((await page.locator('#note').textContent()).includes('不可达'),false)
  await page.unroute('**/api/receipt/**')
  const afterPeer = stateFor(run,'dev.longe.tasks')
  assert.equal(afterPeer.generation,beforeTasks.generation+1)
  assert.equal(afterPeer.receiptCount,beforeTasks.receiptCount+2)
  assert.equal(afterPeer.state,'active')
  await page.locator('#query').click()
  await text(page,'#note','已升级')
  assert.equal(sends,1)
  assert.equal(stateFor(run).latest.requestId,id)
  await confirm(b,'停用')
  await text(b,'#note','重新核对')
  await row(b,'随记').getByText(/1\.2\.0/).waitFor()
  const atNine = stateFor(run)
  assert.equal(atNine.generation,9)
  assert.equal(atNine.receiptCount,atEight.receiptCount+1)
  await page.locator('#pending').waitFor({state:'hidden'})
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),afterPeer)
  await b.close()
  await editor.bringToFront()
  await fitWindow(editor)
  await text(editor,'#surface .appPane:not([hidden]) .pageWarning','请复制')
  assert.equal(await draft.inputValue(),'尚未保存')
  await draft.evaluate(async () => {
    const signal = window.Longe.signal
    if (!signal.aborted) await new Promise((resolve,reject) => {
      const timer = setTimeout(() => reject(new Error('Old generation did not stop')),5000)
      signal.addEventListener('abort',() => { clearTimeout(timer); resolve() },{once:true})
    })
  })
  // S-6 / R-6, R-7. The expired editor must reject keyboard activation before help.
  // Recheck the pointer path after reading at a second size and returning to the original one.
  const stoppedSave = frame(editor).locator('#save')
  await stoppedSave.press('Enter')
  await frame(editor).getByText(/保存失败/).waitFor()
  assert.equal(await draft.inputValue(),'尚未保存')
  await draft.fill('尚未保存的第二稿')
  await frame(editor).getByText('有修改未保存').waitFor()
  const editorSize = editor.viewportSize()
  await editor.locator('#openSettings').click()
  await editor.locator('#settingsPage').waitFor()
  if (await editor.locator('#settingsPage .spMobileNavBtn').isVisible()) await editor.locator('#settingsPage .spMobileNavBtn').click()
  await editor.locator('#settingsTab-help').click()
  await editor.locator('#helpReader.embeddedHelp').waitFor()
  await editor.setViewportSize({width:1120,height:760})
  await editor.locator('#coverDetails').click()
  await editor.locator('#guideAgent h1').waitFor()
  await editor.setViewportSize(editorSize)
  await editor.keyboard.press('Escape')
  await editor.locator('#settingsPage').waitFor({state:'hidden'})
  await editor.locator('#helpReader').waitFor({state:'hidden'})
  assert.equal(await draft.inputValue(),'尚未保存的第二稿')
  await text(editor,'#surface .appPane:not([hidden]) .pageWarning','请复制')
  // Help has just closed and the viewport has just grown back. Wait until the pointer is inside
  // the editor, then click once. The click is the pointer path under test and must not be retried.
  await routed(editor,frame(editor).locator('#save'))
  await frame(editor).locator('#save').click()
  await frame(editor).getByText(/保存失败/).waitFor()
  assert.equal(await draft.inputValue(),'尚未保存的第二稿')
  assert.deepEqual(stateFor(run),atNine)
  await editor.close()
  await page.bringToFront()
  await menu(page,'随记')
  await dialogAction(page,'卸载')
  await text(page,'#body','内容保留')
  await dialogAction(page,'取消')
  assert.equal(stateFor(run).state,'active')
  await menu(page,'随记')
  await dialogAction(page,'卸载')
  await approve(page,'卸载')
  // S-3, A-32. Owner export is a direct read. No app load, trial or reinstallation.
  await row(page,'随记').getByText('已保存的内容仍在本机').waitFor()
  await sizes(page,'removed',[1120,820,390,320])
  const removed = stateFor(run)
  const beforeExport = {loads:managementReads.length,trials:trialRequests}
  const directDownload = page.waitForEvent('download')
  const exportButton = row(page,'随记').getByRole('button',{name:'导出数据',exact:true})
  await exportButton.focus()
  await page.keyboard.press('Enter')
  const exported = await directDownload
  assert.equal(exported.suggestedFilename(),'dev.longe.notes.txt')
  assert.equal(readFileSync(await exported.path(),'utf8'),'第一章')
  assert.equal(await page.locator('#modal').isVisible(),false)
  await menu(page,'随记')
  await expectAccess(page,'已移除安装包','无')
  const download = page.waitForEvent('download')
  await dialogAction(page,'导出数据')
  assert.equal(readFileSync(await (await download).path(),'utf8'),'第一章')
  assert.deepEqual({loads:managementReads.length,trials:trialRequests},beforeExport)
  assert.deepEqual(stateFor(run),removed)
  await page.close()
  let last, again
  for (let i = 0; i < 2; i++) {
    run('bash','build/local.sh','down')
    running = false
    again = run('./desktop/应用管理.command')
    running = true
    origin = again.origin
    last = await pageWithTicket(context,take(),'#library')
    assert.equal(new URL(last.url()).pathname,'/apps')
    assert.equal(await last.locator('iframe').count(),0)
    assert.equal(stateFor(run).state,'removed')
    await row(last,'待办').getByRole('button',{name:'打开'}).click()
    await frame(last).getByText('一件独立的事').waitFor()
    await library(last)
    if (i === 0) await last.close()
  }
  await last.locator('#tabs').getByText(/已卸载/).click()
  await selectFile(last,notes,'重新安装「随记」',row(last,'随记').getByRole('button',{name:'重装'}))
  await approve(last,'重新安装')
  const reinstalledEditor = await openNote(last)
  // D-127, R-103: formal saved data remains '第一章' (and post-stop edits were refused);
  // pre-disable temporary draft '尚未保存' is restored uncommitted after reinstall.
  assert.equal(await reinstalledEditor.evaluate(async () => (await window.Longe.read()).text),'第一章')
  await frame(last).getByText('有修改未保存',{exact:true}).waitFor()
  assert.equal(await reinstalledEditor.inputValue(),'尚未保存')
  const result = stateFor(run)
  assert.equal(result.generation,10)
  assert.equal(result.receiptCount,18)
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),afterPeer)

  // A-38, R-10. The confirmation never reaches the Host. The original window finds nothing,
  // voids it on request, and the person confirms again. The late original changes nothing.
  await library(last)
  let lateVoided = 0
  const late = async body => {
    const reply = await deliverLate(last,body)
    if (reply.phase === 'voided') lateVoided++
    return reply
  }
  const voids = []
  last.on('request',r => { if (new URL(r.url()).pathname === '/api/void') voids.push(r.postDataJSON()) })
  let cut
  await last.route('**/api/actions',async route => { cut = route.request().postData(); await route.abort('failed') })
  await menu(last,'随记')
  await dialogAction(last,'停用')
  await confirm(last,'停用')
  await row(last,'随记').getByRole('button',{name:'核对'}).waitFor()
  await last.unroute('**/api/actions')
  assert.deepEqual(stateFor(run),result)
  await row(last,'随记').getByRole('button',{name:'核对'}).click()
  await text(last,'#unanswered','未查到这次操作，可以重新确认')
  const offer = row(last,'随记').getByRole('button',{name:'重新确认'})
  await offer.waitFor()
  assert.equal(voids.length,0)
  assert.equal(await last.locator('#reconfirm').isVisible(),false)
  await sizes(last,'void-offer',[1120,390,320])
  await offer.click()
  await text(last,'#body','原请求没有被受理，已作废')
  assert.equal(voids.length,1)
  assert.equal(voids[0].change.requestId,JSON.parse(cut).change.requestId)
  const afterVoid = stateFor(run)
  assert.deepEqual([afterVoid.state,afterVoid.generation,afterVoid.receiptCount,afterVoid.latest.phase],
    ['active',result.generation,result.receiptCount+1,'voided'])
  assert.equal(await fact(last,'当前版本').textContent(),afterVoid.version)
  await expectAccess(last,declared,declared)
  await uniformDialog(last,true)
  await sizes(last,'void-detail',[1120,390,320])
  assert.equal((await late(cut)).phase,'voided')
  assert.deepEqual(stateFor(run),afterVoid)
  await dialogAction(last,'停用')
  await confirm(last,'停用')
  await text(last,'#note','已停用')
  const once = stateFor(run)
  assert.deepEqual([once.state,once.generation,once.receiptCount],['disabled',result.generation,result.receiptCount+2])
  assert.equal((await late(cut)).phase,'voided')
  assert.deepEqual(stateFor(run),once)
  assert.equal(await last.locator('#pending').isVisible(),false)

  // A-38. Accepted after the window's query: re-confirmation returns to the original receipt.
  await last.route('**/api/actions',async route => { cut = route.request().postData(); await route.abort('failed') })
  await row(last,'随记').getByRole('button',{name:'启用'}).click()
  await confirm(last,'启用')
  await row(last,'随记').getByRole('button',{name:'核对'}).click()
  await last.unroute('**/api/actions')
  await row(last,'随记').getByRole('button',{name:'重新确认'}).waitFor()
  const accepted = await late(cut)
  assert.equal(accepted.phase,'applied')
  await row(last,'随记').getByRole('button',{name:'重新确认'}).click()
  await text(last,'#note','「随记」已启用')
  assert.equal(voids.length,2)
  const enabled = stateFor(run)
  assert.deepEqual([enabled.state,enabled.receiptCount,enabled.latest.requestId],
    ['active',once.receiptCount+1,accepted.requestId])
  await last.locator('#pending').waitFor({state:'hidden'})

  // A-38-4. A first installation that never arrived has no row. The banner offers the void,
  // and the late original cannot create the application afterwards.
  const journal = another(run,dir,'dev.longe.journal','日记')
  await last.route('**/api/actions',async route => { cut = route.request().postData(); await route.abort('failed') })
  await selectFile(last,journal,'安装「日记」',last.locator('#add'))
  await confirm(last,'安装')
  await text(last,'#unanswered','「日记」的操作结果待核对')
  await last.unroute('**/api/actions')
  await last.locator('#query').click()
  await text(last,'#unanswered','未查到这次操作')
  await last.locator('#reconfirm').click()
  await text(last,'#heading','安装「日记」')
  await text(last,'#body','原请求没有被受理，已作废。「日记」尚未安装。')
  assert.equal(voids.length,3)
  assert.equal((await late(cut)).phase,'voided')
  assert.equal(run('./lg','api','state').applications.some(item => item.id === 'dev.longe.journal'),false)
  await selectFile(last,journal,'安装「日记」',last.locator('#modal').getByRole('button',{name:'选择安装包'}))
  await text(last,'#body','签名验证通过')
  await approve(last,'安装')
  await text(last,'#note','「日记」已安装')
  assert.equal((await late(cut)).phase,'voided')
  const installedOnce = stateFor(run,'dev.longe.journal')
  assert.deepEqual([installedOnce.state,installedOnce.generation,installedOnce.receiptCount],['active',1,1])
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),afterPeer)
  assert.equal(context.serviceWorkers().length,0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  const evidence = { pass:true, tests:1, chrome:browser.version(), firstProfileMs:started.ms,
    alreadyUpMs:second.ms,restartMs:again.ms,externalRequests:outside.length,
    managementAppLoads:initialLoads,upgradeCalls:sends,applications:run('./lg','api','state').applications.length,trialRequests,keyboardCancel:true,
    stateReadRecovery:true,independentReconciliation:true,restoredRequests:queried.length,peerDisableCalls:peerSends,
    voidCalls:voids.length,lateOriginalsAfterVoid:lateVoided,acceptedFirstReturnedReceipt:true,voidedFirstInstall:true,
    directOwnerExport:true,declaredAndAvailable:true,peerEnabledBeforeFirstReply:true,openDetailUpdated:true,
    upgradeStopped:true,observedGenerations:[atEight.generation,atNine.generation,result.generation],
    finalGeneration:result.generation, receipts:result.receiptCount }
  writeFileSync(join(report,'entry.json'),JSON.stringify(evidence,null,2)+'\n')
  console.log('entry evidence',JSON.stringify(evidence))
})

// A-29 / S-4, S-7. Only the OS opener and the named faults are simulated.
// Keep the original tabs across a real shutdown and a new desktop launch.
test('A-29 / reconnect from both desktop entries without replaying writes or losing input',
  {timeout:90000},async t=>{
  mkdirSync(report,{recursive:true})
  const dir=mkdtempSync(join(tmpdir(),'longe-reconnect-'))
  const {run,take}=launcher(dir)
  const browser=await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  let live=false
  t.after(async()=>{
    try {await browser.close()}
    finally {
      if(live)run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  const origins=new Set(), outside=[], errors=[]
  const launch=entry=>{
    const result=run('./desktop/'+entry+'.command')
    live=true
    origins.add(result.origin)
    return take()
  }
  const context=await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
  context.setDefaultTimeout(12000)
  await context.route('**/*',route=>{
    const url=new URL(route.request().url())
    if(origins.has(url.origin))return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page',page=>page.on('pageerror',error=>errors.push(error.name)))
  const noCommand=async page=>{
    assert.doesNotMatch(await page.locator('body').innerText(),/\.\/lg\b|\blg (login|doctor)|--write|原页面不能继续使用/)
  }

  const manager=await context.newPage()
  const posts=[]
  manager.on('request',request=>{
    if(request.method()==='POST')posts.push(new URL(request.url()).pathname)
  })
  await manager.route('**/api/state',route=>route.abort('failed'),{times:1})
  try { await manager.goto(launch('应用管理')) } catch { throw Error('Could not open management') }
  await manager.locator('#retryOpen').waitFor()
  await noCommand(manager)
  assert.match(await manager.locator('#hint').innerText(),/应用管理/)
  await sizes(manager,'retry-start',[1120,390,320])
  await manager.locator('#retryOpen').press('Enter')
  await manager.locator('#first').waitFor()
  function assertNoReplay() {
    const lifecycle = ['/api/windows/register', '/api/layout/restore']
    assert.deepEqual(posts.filter(path => !lifecycle.includes(path)), ['/api/session'])
    for (const path of lifecycle) assert.ok(posts.filter(p => p === path).length <= 1, path)
  }
  assertNoReplay()

  // A brief outage clears itself without a reload or another ticket.
  let reads=0
  await manager.route('**/api/state',route=>++reads===1?route.abort('failed'):route.continue())
  await manager.locator('#runtime').click()
  await manager.locator('#runtimeDialog').waitFor()
  await manager.locator('#runtimeStale').waitFor()
  await manager.locator('#runtimeStale').waitFor({state:'hidden'})
  assert.equal(reads,2)
  assert.equal(await manager.locator('#ready').innerText(),'已连接')
  await manager.unroute('**/api/state')
  const held=Promise.withResolvers()
  let probes=0
  await manager.route('**/api/state',async route=>{
    if(++probes===1)return route.abort('failed')
    await held.promise
    return route.continue()
  })
  await manager.locator('#reload').click()
  const retry=manager.locator('#runtimeReconnect')
  await retry.waitFor()
  await retry.focus()
  await retry.press('Enter')
  await manager.locator('#runtimeReconnect[aria-disabled=true]').waitFor()
  await retry.press('Enter')
  await manager.evaluate(()=>window.dispatchEvent(new Event('focus')))
  held.resolve()
  await manager.locator('#runtimeStale').waitFor({state:'hidden'})
  assert.equal(probes,2)
  assert.equal(await manager.evaluate(()=>document.activeElement.id),'runtimeHeading')
  await manager.mouse.click(8, 8)
  await manager.locator('#runtimeDialog').waitFor({state:'hidden'})
  assertNoReplay()
  await manager.unroute('**/api/state')

  // A tab opened without the trusted desktop launcher has no retryable session.
  const direct=await context.newPage()
  await direct.goto(new URL(manager.url()).origin+'/apps?home')
  await text(direct,'#hint','「Longe」')
  await noCommand(direct)
  assert.equal(await direct.locator('#retryOpen').isVisible(),false)
  await sizes(direct,'desktop-entry',[1120,390,320])
  await direct.close()

  const expired=await context.newPage()
  const catalogue=Promise.withResolvers(), preparing=Promise.withResolvers()
  let exchanges=0
  const installs=[]
  expired.on('request',request=>{
    const path=new URL(request.url()).pathname
    if(path==='/api/session')exchanges++
    if(path==='/api/actions')installs.push(request.postDataJSON().key)
  })
  await expired.route('**/api/state',route=>route.abort('failed'),{times:1})
  await expired.route('**/api/catalogue',async route=>{
    preparing.resolve()
    await catalogue.promise
    return route.continue()
  },{times:1})
  try {await expired.goto(launch('Longe'))} catch {throw Error('Could not open Longe')}
  await expired.locator('#retryOpen').waitFor()
  assert.match(await expired.locator('#hint').innerText(),/「Longe」/)
  await expired.locator('#retryOpen').press('Enter')
  try {
    await preparing.promise
    assert.equal(await expired.locator('#retryOpen').isVisible(),false)
    assert.match(await expired.locator('#opening').innerText(),/正在打开/)
  } finally {catalogue.resolve()}
  await expired.locator('#surface iframe').waitFor()
  // The workbench once, and what else came with this Longe once (S-46: skill library and Shiye Notes).
  const settled=()=>run('./lg','api','state').applications.filter(item=>item.installation.state==='active').map(item=>item.key).sort()
  for (let i=0; settled().length<3; i++) {
    assert.ok(i<100,'The other bundled applications did not come up')
    await expired.waitForTimeout(100)
  }
  assert.equal(exchanges,1)
  assert.deepEqual(installs.toSorted(),settled())
  const draft=frame(expired).locator('#input')
  await draft.waitFor()
  const unsent='只在这个窗口里，保留给我复制。'
  // Keep the editor in composition so no autosave should be sent.
  await draft.dispatchEvent('compositionstart')
  await draft.fill(unsent)
  let refusals=0
  await expired.route('**/api/state',route=>{
    refusals++
    return route.fulfill({status:401,json:{code:'UNAUTHORIZED'}})
  })
  await expired.evaluate(()=>window.dispatchEvent(new Event('focus')))
  await text(expired,'#connectionMessage','连接已结束')
  await frame(expired).locator('#input[readonly]').waitFor()
  assert.equal(await draft.inputValue(),unsent)
  assert.equal(await expired.locator('#reconnect').isVisible(),false)
  assert.equal(await expired.locator('#openApps').count(),0)
  assert.equal(await expired.locator('#barBrand').isVisible(),false)
  assert.match(await expired.locator('#connectionMessage').innerText(),/复制.*「Longe」/)
  await noCommand(expired)
  await sizes(expired,'expired',[1120,390,320])
  await expired.evaluate(()=>window.dispatchEvent(new Event('focus')))
  assert.equal(refusals,1)

  const old=await pageWithTicket(context,launch('Longe'),'#surface iframe')
  const input=frame(old).locator('#input')
  const confirmed='已收到保存回执的草稿。'
  await input.fill(confirmed)
  await frame(old).locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  await old.locator('#arrange').click()
  await old.locator('#settingsPage').waitFor()
  await old.locator('#themeMode').waitFor()
  await old.locator('#navPosition').waitFor()
  await old.locator('#themeDark').click()
  await old.locator('#layout.dark').waitFor()
  await old.keyboard.press('Escape')
  await old.locator('#settingsPage').waitFor({state:'hidden'})
  const statusBefore=stateFor(run,'ai.longe.workbench')
  run('bash','build/local.sh','down')
  live=false
  // No synthetic focus or IME event here. An ordinary edit after shutdown
  // must surface the lost autosave and keep that warning across background reads.
  await input.fill(unsent)
  const problem=frame(old).locator('#message')
  await problem.filter({hasText:/无法确认.*保存结果.*保留输入/}).waitFor()
  await text(old,'#connectionMessage','从桌面打开「Longe」')
  await noCommand(old)
  assert.doesNotMatch(await frame(old).locator('body').innerText(),/应用管理|本机服务|\.\/lg\b|--write/)
  assert.match(await problem.innerText(),/无法确认.*保存结果.*保留输入/)
  assert.equal(await input.inputValue(),unsent)
  await input.selectText()
  assert.equal(await input.evaluate(n=>n.selectionEnd-n.selectionStart),unsent.length)
  // Check the actual banner instead of assuming the toolbar has the same surface.
  const contrast=await old.locator('#connectionMessage').evaluate(message=>{
    const light=rgb=>rgb.match(/[\d.]+/g).slice(0,3).map(Number).reduce((total,c,i)=>{
      const s=c/255
      return total+[.2126,.7152,.0722][i]*(s<=.04045?s/12.92:((s+.055)/1.055)**2.4)
    },0)
    const ink=light(getComputedStyle(message).color)
    const banner=light(getComputedStyle(message.parentElement).backgroundColor)
    const surface=getComputedStyle(document.querySelector('#layout')).backgroundColor
    return {ratio:(ink+.05)/(banner+.05),dark:surface.startsWith('rgb(')&&light(surface)<.1}
  })
  assert.ok(contrast.ratio>=4.5 && contrast.dark,JSON.stringify(contrast))
  await sizes(old,'workbench-disconnected',[1120,390,320])
  const fresh=await pageWithTicket(context,launch('Longe'),'#surface iframe')
  await frame(fresh).locator('#draft').filter({hasText:'草稿已保存'}).waitFor()
  assert.equal(await frame(fresh).locator('#input').inputValue(),confirmed)
  assert.equal(await fresh.locator('#ready').textContent(),'已连接')
  assert.equal(await fresh.locator('#stale').isVisible(),false)
  assert.equal(await input.inputValue(),unsent)
  assert.equal(await old.locator('#ready.ok').count(),0)
  assert.equal(await draft.inputValue(),unsent)
  assert.equal(refusals,1)
  assert.deepEqual(stateFor(run,'ai.longe.workbench'),statusBefore)
  assertNoReplay()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// S-2. Damage only an isolated copy. Exercise the same direct entry with an unready
// candidate, an unusable installed package, no viable fallback, and unreadable metadata.
test('S-2 / recover independently, keep the draft when both copies are unusable', {timeout:120000}, async t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-recovery-'))
  const repo = join(dir,'repo')
  const distro = 'host/Longe.Host/bin/Debug/net10.0'
  const {run,take} = launcher(dir,repo)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
  context.setDefaultTimeout(10000)
  let origin, running = false
  const outside = [], errors = []
  context.on('page',page => page.on('pageerror',e => errors.push(e.name)))
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  function stop() {
    if (running) run('bash','build/local.sh','down')
    running = false
  }
  t.after(async () => {
    try { await browser.close() }
    finally {
      stop()
      rmSync(dir,{recursive:true,force:true})
    }
  })
  async function open() {
    const info = run('./desktop/应用管理.command')
    running = true
    origin = info.origin
    const page = await pageWithTicket(context,take(),'#library')
    assert.equal(new URL(page.url()).pathname,'/apps')
    assert.equal(await page.locator('iframe').count(),0)
    return page
  }
  for (const path of ['build','tools/lg','contracts','tests/applications','desktop','lg',distro,'host/Longe.Migrate/bin/Debug/net10.0']) {
    cpSync(join(root,path),join(repo,path),{recursive:true})
  }
  const start = await open()
  await developerMode(start)
  const [notes,tasks] = run('./lg','data','seed','--write').files
  await install(start,notes,'随记',true)
  await install(start,tasks,'待办')
  // S-3. Never offer an export for a record that has not been saved.
  await menu(start,'待办')
  await dialogAction(start,'卸载')
  await approve(start,'卸载')
  await row(start,'待办').getByText('尚无内容').waitFor()
  assert.equal(await row(start,'待办').getByRole('button',{name:'导出数据'}).count(),0)
  await menu(start,'待办')
  assert.equal(await start.locator('#body').getByRole('button',{name:'导出数据'}).count(),0)
  await start.keyboard.press('Escape')
  await selectFile(start,tasks,'重新安装「待办」',row(start,'待办').getByRole('button',{name:'重装'}))
  await approve(start,'重新安装')
  await writeNote(start,'第一章')
  const key = run('./lg','api','state').applications.find(a => a.id === 'dev.longe.notes').key
  const dirA = join(dir,'profile/applications',key)
  const registry = join(dirA,'registry.json'), draft = join(dirA,'content.json')
  const originalDraft = readFileSync(draft)
  const peer = stateFor(run,'dev.longe.tasks')
  // A-33. Do not cancel the original consumer on a candidate's failure.
  const retained = await open()
  const liveDraft = await openNote(retained)
  await liveDraft.fill('继续使用旧版')
  // A-12. This valid signed entry actually edits its trial copy and throws, before ready.
  // If the wrong data arrived or the bridge rejected a permitted edit, the page would signal
  // ready and the assertions below would fail. The current notebook must stay usable.
  const crash = revision(run,dir,'1.0.1',`<!doctype html><html lang="zh-CN"><body>
    <script>
      window.Longe.read().then(async copy=>{
        if (copy.text !== '第一章') return window.Longe.ready()
        const changed = await window.Longe.save('只改副本',copy.revision).catch(()=>null)
        if (changed?.text !== '只改副本') return window.Longe.ready()
        throw new Error('before ready')
      },()=>window.Longe.ready())
    </script></body></html>`)
  let crashResult
  const onSend = request => {
    if (new URL(request.url()).pathname === '/api/actions') crashResult = request.postDataJSON().trial?.ready
  }
  start.on('request',onSend)
  await selectFile(start,crash,'升级「随记」',start.locator('#add'))
  await confirm(start,'升级')
  await text(start,'#note','未就绪')
  start.off('request',onSend)
  assert.equal(crashResult,false)
  assert.equal(stateFor(run).latest.code,'NOT_READY')
  assert.equal(stateFor(run).version,'1.0.0')
  assert.equal(stateFor(run).generation,1)
  assert.deepEqual(stateFor(run,'dev.longe.tasks'),peer)
  assert.deepEqual(readFileSync(draft),originalDraft)
  assert.equal(await (await openNote(start)).inputValue(),'第一章')
  await library(start)
  const broken = revision(run,dir,'1.1.0','<title>no application entry</title>')
  await selectFile(start,broken,'升级「随记」',start.locator('#add'))
  await confirm(start,'升级')
  await text(start,'#note','未就绪')
  const preserved = stateFor(run)
  assert.equal(preserved.latest.code,'NOT_READY')
  assert.equal(preserved.generation,1)
  assert.deepEqual(readFileSync(draft),originalDraft)
  await retained.bringToFront()
  assert.equal(await liveDraft.inputValue(),'继续使用旧版')
  const oldState = await liveDraft.evaluate(async () => {
    const saved = await window.Longe.read()
    return [saved.text,window.Longe.signal.aborted]
  })
  assert.deepEqual(oldState,['第一章',false])
  await retained.close()
  await start.close()
  stop()
  const copy = JSON.parse(readFileSync(registry))
  copy.active.signature = copy.recovery.signature = JSON.parse(readFileSync(tasks)).signature
  writeFileSync(registry,JSON.stringify(copy))
  const rescue = await open()
  await row(rescue,'随记').getByText('需修复').waitFor()
  await row(rescue,'待办').getByText('运行中').waitFor()
  await menu(rescue,'随记')
  await expectAccess(rescue,'无可核验的安装包','无')
  assert.equal(await rescue.getByRole('button',{name:/恢复到/}).count(),0)
  const download = rescue.waitForEvent('download')
  await dialogAction(rescue,'导出数据')
  assert.equal(readFileSync(await (await download).path(),'utf8'),'第一章')
  const unchanged = readFileSync(registry)
  await sizes(rescue,'recovery',[1120,390,320])
  assert.deepEqual(readFileSync(registry),unchanged)
  assert.deepEqual(readFileSync(draft),originalDraft)
  // Chosen from one application's details, another application's package is refused.
  await selectFile(rescue,tasks,'无法添加应用',rescue.getByRole('button',{name:'选择安装包'}))
  await selectFile(rescue,notes,'恢复「随记」',rescue.locator('#modal').getByRole('button',{name:'重新选择'}))
  await approve(rescue,'恢复')
  const restoredEditor = await openNote(rescue)
  // D-127: formal saved content stays '第一章'; unsaved draft '继续使用旧版' left by retained is restored uncommitted.
  assert.equal(await restoredEditor.evaluate(async () => (await window.Longe.read()).text),'第一章')
  await rescue.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe').getByText('有修改未保存',{exact:true}).waitFor()
  assert.equal(await restoredEditor.inputValue(),'继续使用旧版')
  const restored = stateFor(run)
  assert.equal(restored.generation,2)
  assert.equal(restored.latest.action,'restore')
  assert.deepEqual(readFileSync(draft),originalDraft)
  await rescue.close()
  stop()
  writeFileSync(registry,'{')
  const diagnostics = await open()
  await row(diagnostics,'随记').getByText('只读').waitFor()
  await menu(diagnostics,'随记')
  await text(diagnostics,'#body','无法读取安装记录')
  await geometry(diagnostics)
  await diagnostics.screenshot({path:join(report,'diagnostics-1120.png'),fullPage:true})
  assert.deepEqual(await diagnostics.locator('#body button').allTextContents(),['导出数据'])
  assert.equal(readFileSync(registry,'utf8'),'{')
  assert.deepEqual(readFileSync(draft),originalDraft)
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  assert.equal(context.serviceWorkers().length,0)
  const evidence = {pass:true,tests:1,refused:preserved.latest.code,generation:restored.generation,
    preservedDraft:true,oldSessionRetained:true,allowExport:true,readOnly:true,
    scriptFailureBeforeReady:crashResult === false,
    externalRequests:outside.length}
  writeFileSync(join(report,'recovery.json'),JSON.stringify(evidence,null,2)+'\n')
})

// D-18. Deliver the real acknowledgement only after the editor contains newer input.
async function saveWhileEditing(page,submitted,newer) {
  const app = frame(page)
  const note = app.getByLabel('正文')
  const save = app.locator('#save')
  const release = Promise.withResolvers()
  const sent = page.waitForRequest(r => r.url().endsWith('/api/call') &&
    r.postDataJSON()?.operation === 'data.write')
  await page.route('**/api/call',async route => {
    const response = await route.fetch()
    await release.promise
    await route.fulfill({response})
  },{times:1})
  try {
    await note.fill(submitted)
    await app.getByText('有修改未保存',{exact:true}).waitFor()
    await routed(page,save)
    await save.click()
    await sent
    await app.getByText('保存中…',{exact:true}).waitFor()
    await note.fill(newer)
    assert.equal(await save.isDisabled(),true)
  } finally { release.resolve() }
  await app.locator('#save:enabled').waitFor()
  await app.getByText('有修改未保存',{exact:true}).waitFor()
  assert.equal(await note.inputValue(),newer)
  assert.equal(await note.evaluate(async () => (await window.Longe.read()).text),submitted)
}

// D-18, A-33. This time the Host commits first. Delay only its response, then revoke.
// Inspect the text and revision through a new window rather than issuing a second write.
async function stopBeforeReceipt(peer,manager,windowFor,deadline) {
  const note = frame(peer).getByLabel('正文')
  const warning = frame(peer).getByText('请先保留原文，再核对保存结果。',{exact:true})
  const before = await note.evaluate(async () => (await window.Longe.read()).revision)
  const committed = Promise.withResolvers(), release = Promise.withResolvers(), done = Promise.withResolvers()
  let writes = 0
  await peer.route('**/api/call',async route => {
    if (route.request().postDataJSON().operation !== 'data.write') return route.continue()
    writes++
    try {
      const response = await route.fetch()
      committed.resolve([response.status(),(await response.json()).revision])
      await release.promise
      await route.fulfill({response})
      done.resolve(true)
    } catch (error) {
      committed.resolve([0,error.name])
      done.resolve(false)
    }
  })
  try {
    await note.fill('停用前提交的正文')
    await frame(peer).locator('#save').click()
    assert.deepEqual(await deadline(committed.promise,'Missing committed write'),[200,before+1])
    await note.fill('停用时尚未提交的输入')
    await menu(manager,'随记')
    await dialogAction(manager,'停用')
    await approve(manager,'停用')
    await warning.waitFor()
    assert.equal(await note.evaluate(() => window.Longe.signal.aborted),true)
  } finally { release.resolve() }
  assert.equal(await deadline(done.promise,'Missing delayed response'),true)
  await row(manager,'随记').getByRole('button',{name:'启用'}).click()
  await approve(manager,'启用')
  const current = await windowFor('随记')
  await frame(current).getByText('已打开',{exact:true}).waitFor()
  const saved = await frame(current).getByLabel('正文').evaluate(async el => {
    const content = await window.Longe.read()
    return [el.value,content.text,content.revision]
  })
  assert.deepEqual(saved,['停用前提交的正文','停用前提交的正文',before+1])
  assert.equal(await note.inputValue(),'停用时尚未提交的输入')
  assert.equal(await warning.isVisible(),true)
  assert.equal(writes,1)
  return {writes,revisionDelta:saved[2]-before,oldInputPreserved:true,oldPageAsksToCheck:true}
}

// S-5, A-33. Exercise a real consumer without a privileged session or host-specific plug-in.
test('A-33 / signed consumer stops, stale work is rejected and its peer remains live', {timeout:120000}, async t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-consumer-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome, headless:true, args:['--disable-background-networking']})
  const context = await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
  context.setDefaultTimeout(10000)
  let running = false
  const release = Promise.withResolvers()
  t.after(async () => {
    release.resolve()
    try { await browser.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  const {origin} = run('./desktop/应用管理.command')
  running = true
  const outside = [], errors = []
  context.on('page',p => p.on('pageerror',e => errors.push(e.name)))
  await context.route('**/*',route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().method())
    return route.abort()
  })
  const manager = await pageWithTicket(context,take(),'#library')
  await developerMode(manager)
  const pack = run('./lg','pack',join(root,'tests/applications/observer'),join(dir,'observer.longe'),'--write').file
  const [notes] = run('./lg','data','seed','--write').files
  await install(manager,pack,'字数统计',true)
  await install(manager,notes,'随记')
  async function windowFor(name) {
    assert.equal(run('./desktop/应用管理.command').reused,true)
    const page = await pageWithTicket(context,take(),'#library')
    await row(page,name).getByRole('button',{name:'打开'}).click()
    return page
  }
  const peer = await windowFor('随记')
  await frame(peer).getByText('已打开',{exact:true}).waitFor()
  const peerGeneration = stateFor(run).generation
  const app = await windowFor('字数统计')
  const view = frame(app)
  const input = view.getByLabel('正文')
  const status = view.locator('#status')
  await status.filter({hasText:'运行中'}).waitFor()
  await input.fill('初稿')
  await routed(app,view.getByRole('button',{name:'保存'}))
  await view.getByRole('button',{name:'保存'}).click()
  await status.filter({hasText:'已保存'}).waitFor()
  const first = stateFor(run,'dev.longe.observer').generation
  const storedEdit = app.waitForResponse(r => r.url().endsWith('/api/draft') && r.request().postDataJSON().payload?.includes('尚未保存的输入'))
  await input.fill('尚未保存的输入')
  await status.filter({hasText:'有修改未保存'}).waitFor()
  await view.locator('#count').filter({hasText:'7 字'}).waitFor()
  // D-127. Only a confirmed draft is expected to survive deactivation.
  assert.ok((await storedEdit).ok())
  await input.evaluate(() => {
    window.stops = 0
    window.Longe.signal.addEventListener('abort',() => window.stops++)
  })
  await sizes(app,'consumer-running',[1120,390])
  const entered = Promise.withResolvers(), delivered = Promise.withResolvers()
  const deadline = async (pending,label) => {
    let timer
    try {
      return await Promise.race([pending,new Promise((_,reject) => {
        timer = setTimeout(() => reject(new Error(label)),14000)
      })])
    } finally { clearTimeout(timer) }
  }
  // The original signed-in UI issues the request. Only its delivery is delayed.
  await app.route('**/api/call',async route => {
    if (route.request().postDataJSON().operation !== 'data.write') return route.continue()
    entered.resolve()
    await release.promise
    try {
      const response = await route.fetch()
      delivered.resolve([response.status(),(await response.json()).code])
      await route.fulfill({response})
    } catch (error) { delivered.resolve([0,error.name]) }
  },{times:1})
  await view.getByRole('button',{name:'保存'}).click()
  await deadline(entered.promise,'The first save did not reach the transport')
  await menu(manager,'字数统计')
  await dialogAction(manager,'停用')
  await approve(manager,'停用')
  await status.filter({hasText:'已停止'}).waitFor()
  assert.equal(await input.inputValue(),'尚未保存的输入')
  assert.equal(await input.isEditable(),false)
  await sizes(app,'consumer-stopped',[1120,390,320])
  const old = () => input.evaluate(async el => {
    const original = el.value
    el.value = 'x'
    el.dispatchEvent(new Event('input'))
    el.value = original
    let refused
    try { await window.Longe.read() } catch (e) { refused = e.message }
    return [window.stops,window.Longe.signal.aborted,document.querySelector('#count').textContent,refused]
  })
  assert.deepEqual(await old(),[1,true,'7 字','DENIED'])
  await saveWhileEditing(peer,'继续处理','继续处理，补充')
  assert.equal(stateFor(run).generation,peerGeneration)
  await row(manager,'字数统计').getByRole('button',{name:'启用'}).click()
  await approve(manager,'启用')
  const second = stateFor(run,'dev.longe.observer').generation
  assert.equal(second,first+1)
  release.resolve()
  const rejection = await deadline(delivered.promise,'The late save did not return')
  assert.deepEqual(rejection,[403,'DENIED'])
  const fresh = await windowFor('字数统计')
  const next = frame(fresh).getByLabel('正文')
  await next.waitFor()
  // D-127, R-103: formal saved data stays '初稿' (delayed gen-1 write was rejected);
  // pre-disable temporary draft '尚未保存的输入' is restored uncommitted after re-enable.
  await frame(fresh).locator('#status').filter({hasText:'有修改未保存'}).waitFor()
  assert.equal(await next.evaluate(async () => (await window.Longe.read()).text),'初稿')
  assert.equal(await next.inputValue(),'尚未保存的输入')
  assert.deepEqual(await old(),[1,true,'7 字','DENIED'])
  await saveWhileEditing(fresh,'第二稿','第三稿')
  await frame(fresh).locator('#count').filter({hasText:'3 字'}).waitFor()
  await frame(fresh).getByRole('button',{name:'保存'}).click()
  await frame(fresh).getByText('已保存',{exact:true}).waitFor()
  const reread = await next.evaluate(async () => (await window.Longe.read()).text)
  assert.equal(reread,'第三稿')
  await next.fill('卸载前未保存的输入')
  await menu(manager,'字数统计')
  await dialogAction(manager,'卸载')
  await approve(manager,'卸载')
  await frame(fresh).locator('#status').filter({hasText:'已停止'}).waitFor()
  assert.equal(await next.inputValue(),'卸载前未保存的输入')
  assert.equal(await next.evaluate(() => window.Longe.signal.aborted),true)
  assert.deepEqual(await old(),[1,true,'7 字','DENIED'])
  // Uninstall takes the owner to the removed list. Return to the installed peer
  // before holding its response so the test cannot time out looking in the wrong tab.
  const tabs = manager.locator('#tabs')
  await tabs.getByRole('button',{name:/已卸载/,pressed:true}).waitFor()
  await tabs.getByRole('button',{name:/已安装/}).click()
  await row(manager,'随记').waitFor()
  const committedBeforeStop = await stopBeforeReceipt(peer,manager,windowFor,deadline)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
  const result = {pass:true,tests:1,chrome:browser.version(),generations:[first,second],stops:(await old())[0],
    staleWrite:rejection[1],peerSaved:true,listenerRemoved:true,originalPreserved:true,freshSaved:true,
    editsAfterSave:2,uninstallStopped:true,committedBeforeStop,
    externalRequests:outside.length}
  writeFileSync(join(report,'consumer.json'),JSON.stringify(result,null,2)+'\n')
})

// S-1 / A-1, A-34. Copy only prepared binaries and launch files. The staging directory
// has no source project, no package, no developer credentials, no samples and no profile.
// This checks the process environment; it cannot attest to a physical cable or native window.
test('S-1 / prepared launchers preserve disabled content across a cold start',{timeout:125000},async t => {
  const stages = []
  const isolated = process.env.LONGE_CHECK_LOOPBACK_ONLY === '1'
  stages.push(await sampleNetwork('start', isolated))
  assert.ok(chrome)
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-prepared-'))
  const folder = join(dir,'Longe 启动')
  const {run,take} = launcher(dir,folder)
  let running = false, browser, origin
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  for (const item of ['lg','build/local.sh','tools/lg','desktop','contracts/errors.json',
    'host/Longe.Host/bin/Debug/net10.0','host/Longe.Migrate/bin/Debug/net10.0'])
    cpSync(join(root,item),join(folder,item),{recursive:true})
  const output = join(folder,'host/Longe.Host/bin/Debug/net10.0')
  for (const path of ['host/Longe.slnx','tests','node_modules','.git'])
    assert.equal(existsSync(join(folder,path)),false)
  assert.equal(existsSync(join(output,'packages')),false)
  assert.equal(existsSync(join(dir,'profile')),false)
  const hostSha256 = createHash('sha256').update(readFileSync(join(output,'Longe.Host.dll'))).digest('hex')
  browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  let externalRequests = 0
  const errors = []
  async function boot(name,selector) {
    const start = run('./desktop/'+name+'.command')
    running = true
    assert.equal(start.reused,false)
    origin = start.origin
    const context = await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
    context.setDefaultTimeout(10000)
    context.on('page',p => p.on('pageerror',e => errors.push(e.name)))
    await context.route('**/*',route => {
      if (new URL(route.request().url()).origin === origin) return route.continue()
      externalRequests++
      return route.abort()
    })
    const page = await pageWithTicket(context,take(),selector)
    assert.equal(new URL(page.url()).pathname,'/apps')
    return {context,page,start}
  }
  const first = await boot('应用管理','#first')
  assert.deepEqual(run('./lg','api','state').applications,[])
  stages.push(await sampleNetwork('empty', isolated))
  await developerMode(first.page)
  const pack = run('./lg','pack',join(root,'tests/applications/notebook'),join(dir,'notebook.longe'),'--write').file
  await selectFile(first.page,pack,'安装「随记」',first.page.locator('#first'))
  await first.page.keyboard.press('Escape')
  await first.page.locator('#modal').waitFor({state:'hidden'})
  assert.deepEqual(run('./lg','api','state').applications,[])
  await install(first.page,pack,'随记',true)
  const installed = stateFor(run)
  assert.deepEqual([installed.state,installed.receiptCount,installed.generation],['active',1,1])
  await writeNote(first.page,'断网验收用稿')
  await menu(first.page,'随记')
  await dialogAction(first.page,'停用')
  await approve(first.page,'停用')
  const disabled = stateFor(run)
  assert.equal(disabled.state,'disabled')
  stages.push(await sampleNetwork('disabled', isolated))
  await first.context.close()
  assert.equal(run('bash','build/local.sh','down').stopped,true)
  running = false
  stages.push(await sampleNetwork('between', isolated))
  const second = await boot('Longe','#surface iframe[title="Agent 工作台"]')
  await library(second.page)
  assert.notEqual(first.start.instance,second.start.instance)
  await row(second.page,'随记').getByText('已停用',{exact:true}).waitFor()
  assert.deepEqual(stateFor(run),disabled)
  const live=run('./lg','api','state')
  const alive=live.runtime.applications.map(app=>app.key)
  assert.ok(alive.includes(live.home.key))
  assert.ok(!alive.includes(live.applications.find(app=>app.id==='dev.longe.notes').key))
  assert.equal(live.applications.find(app=>app.key===live.home.key).installation.receiptCount,1)
  await row(second.page,'随记').getByRole('button',{name:'启用'}).click()
  await approve(second.page,'启用')
  assert.equal(await (await openNote(second.page)).inputValue(),'断网验收用稿')
  assert.ok(await second.page.locator('#toggleSide').isVisible())
  const restored = stateFor(run)
  assert.deepEqual([restored.state,restored.generation,restored.receiptCount],['active',2,3])
  await second.context.close()
  assert.equal(run('bash','build/local.sh','down').stopped,true)
  running = false
  stages.push(await sampleNetwork('finished', isolated))
  assert.deepEqual(errors,[])
  assert.equal(externalRequests,0)
  const evidence = {pass:true,tests:1,platform:platform(),kernel:osRelease(),arch:arch(),chrome:browser.version(),
    hostSha256,appVersion:installed.version,launchers:['应用管理','Longe'],preinstalled:true,stages,
    loopbackOnlyRequired:isolated,physicalCheck:false,nativeOpener:false,
    noProject:true,emptyAfterCancel:true,installReceipts:installed.receiptCount,externalRequests,
    preservedDisabled:true,restoredAfterEnable:true}
  writeFileSync(join(report,'prepared.json'),JSON.stringify(evidence,null,2)+'\n')
})

test('A-108 / shell appearance before modules and profile preferences arrive', {timeout:90000}, async t => {
  assert.ok(chrome)
  const dir = mkdtempSync(join(tmpdir(),'longe-first-paint-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  let running = false
  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  for (const [marker,scheme] of [['dark','light'],['system','dark']]) {
    const {origin} = run('./desktop/应用管理.command')
    running = true
    const context = await browser.newContext({colorScheme:scheme,locale:'zh-CN'})
    const page = await context.newPage()
    page.setDefaultTimeout(10000)
    // This is just the native marker. Use a real ticket, CSS, settings endpoint and profile.
    await page.addInitScript(value=>{
      if (window.top!==window) return
      window.__LONGE_BOOT_THEME__=value
      const mark = ()=>{ document.documentElement.dataset.bootTheme=value }
      if (document.documentElement) mark()
      else {
        const observer=new MutationObserver(()=>{
          if (!document.documentElement) return
          observer.disconnect()
          mark()
        })
        observer.observe(document,{childList:true})
      }
    },marker)
    const script = Promise.withResolvers(), settings = Promise.withResolvers()
    await page.route('**/*',async route=>{
      const url = new URL(route.request().url())
      if (url.origin!==origin) return route.abort()
      if (url.pathname==='/shell.js') await script.promise
      if (url.pathname==='/api/preferences') {
        await settings.promise
      }
      return route.continue()
    })
    async function checkPaint(){
      assert.deepEqual(await page.evaluate(()=>{
        const root = document.documentElement
        return [root,document.body].map(el=>getComputedStyle(el).backgroundColor)
      }),['rgb(10, 15, 19)','rgb(10, 15, 19)'])
    }
    try {
      await page.goto(take(),{waitUntil:'commit'})
      await page.waitForFunction(()=>document.querySelector('#opening') &&
        [...document.styleSheets].some(sheet=>sheet.href?.endsWith('/shell.css')))
      await checkPaint()
      const request = page.waitForRequest(req=>new URL(req.url()).pathname==='/api/preferences')
      script.resolve()
      await request
      await checkPaint()
      settings.resolve()
      await page.locator('#first').waitFor()
      assert.equal(await page.locator('#layout').evaluate(el=>el.classList.contains('dark')),true)
      assert.equal(await page.evaluate(()=>localStorage.length),0)
    } finally {
      script.resolve()
      settings.resolve()
      await context.close()
    }
  }
})

test('A-34..36 / multiple pages retain drafts, resize and stop independently', {timeout:120000}, async t => {
  assert.ok(chrome)
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-workspace-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  let running = false
  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  const {origin} = run('./desktop/应用管理.command')
  running = true
  const context = await browser.newContext({viewport:{width:1440,height:900},locale:'zh-CN'})
  context.setDefaultTimeout(10000)
  let outside = 0, opens = 0, actions = 0
  const errors = []
  context.on('page',p=>p.on('pageerror',e=>errors.push(e.name)))
  await context.route('**/*',route=>{
    const url = new URL(route.request().url())
    if (url.origin!==origin) { outside++;return route.abort() }
    if (url.pathname.startsWith('/api/open/')) opens++
    if (url.pathname==='/api/actions') actions++
    return route.continue()
  })
  const page = await pageWithTicket(context,take(),'#first')
  const at = selector => page.locator(selector)
  const click = selector => at(selector).click()
  const image = async name => {
    await geometry(page)
    await page.screenshot({path:join(report,'workspace-'+name+'.png'),animations:'disabled'})
  }
  // A-35. Test actual rendered geometry and focus, not just the stored dock.
  const edge = async (container,button,onLeft) => {
    assert.equal(await at(container+' '+button).count(),1)
    const box = await at(container).boundingBox(), control = await at(button).boundingBox()
    assert.ok(box && control && control.width>=44 && control.height>=44,button)
    const distance = onLeft ? control.x-box.x : box.x+box.width-control.x-control.width
    assert.ok(distance>=8 && distance<=14,button+' inset '+distance)
    assert.ok(control.y>=box.y && control.y+control.height<=box.y+box.height,button)
  }
  const panelEdges = async (nav,aux) => {
    await edge('#rail','#hideRail',nav==='right')
    // D-124. Side header always places title left and exit button flush right regardless of dock side.
    await edge('#sideHead','#hideSide',false)
    assert.ok(!await at('#toggleNav').isVisible())
    assert.ok(await at('#toggleSide').isVisible())
    assert.equal(await at('#toggleSide').getAttribute('aria-pressed'),'true')
    const a = await at('#hideRail').boundingBox(), b = await at('#hideSide').boundingBox()
    assert.ok(Math.abs(a.y-b.y)<1)
  }
  await developerMode(page)
  // D-124. With no candidates the button keeps its place but cannot open an empty menu.
  assert.ok(await at('#toggleSide').isVisible() && await at('#toggleSide').isDisabled())
  const [notes,tasks] = run('./lg','data','seed','--write').files
  await install(page,notes,'随记',true)
  await install(page,tasks,'待办')
  await click('#runtime')
  await at('#runtimeDialog').waitFor()
  await page.mouse.click(8, 8)
  await at('#runtimeDialog').waitFor({state:'hidden'})
  await library(page)
  assert.equal(await at('#surface iframe').count(),0)
  assert.equal(opens,0)
  await image('management-1440')

  const saved = '周五 · 第一次内测\n\n上午整理邀请名单，下午把试用包交给第一批朋友。'
  const draft = saved+'\n\n重点观察\n他们在写东西时，能不能顺手记下待办？\n切回来的时候，刚才写的字还在吗？'
  const next = '约好下次访谈时间'
  await (await openNote(page)).fill(saved)
  // D-29. A normal signed app must not inherit the workbench's appearance.
  assert.equal(await frame(page).locator('style[data-longe-home]').count(),0)
  await saveNote(page)
  await frame(page).getByLabel('正文').fill(draft)
  // D-124. Only one other app (待办) is enabled: clicking #toggleSide opens it side-by-side in one click.
  await click('#toggleSide')
  const todo = beside(page).getByLabel('新待办')
  await beside(page).getByText('已打开',{exact:true}).waitFor()
  // D-124. Default side width is ~1:1 equal split (not 360px).
  assert.equal(Number(await at('#sideGrip').getAttribute('aria-valuenow')),608)
  for (const name of ['整理邀请名单','准备试用包','汇总访谈记录']) {
    await todo.fill(name)
    await todo.press('Enter')
    await beside(page).getByRole('checkbox',{name:'完成 '+name}).waitFor()
  }
  await todo.fill(next)
  await click('#sideTitle')
  const main = '#surface .appPane[data-slot="main"]:not([hidden])'
  const side = '#surface .appPane[data-slot="side"]:not([hidden])'
  const pair = async () => {
    assert.equal(await frame(page).getByLabel('正文').inputValue(),draft)
    assert.equal(await todo.inputValue(),next)
    assert.equal(await beside(page).getByRole('status').textContent(),'尚未添加')
    assert.ok(await at(main).isVisible() && await at(side).isVisible())
  }
  await pair()
  assert.ok(!await at('#pickSide').isVisible())
  // D-124. A filled half marks the page in the side panel on both deskband and top tabs.
  for (const list of ['#deskband','#opened'])
    assert.equal(await at(list+' [aria-label="待办，在并排栏"] use').getAttribute('href'),'#i-beside')
  // D-124 (1A). Clicking the tab of the app already in the side pane focuses it in place instead of swapping.
  await at('#opened [aria-label="待办，在并排栏"]').click()
  await pair()
  assert.equal(await page.evaluate(()=>document.activeElement.id),'sideTitle')
  // S-49 / R-46. No Agent is installed here: no empty card on the desk, and no divider in front of the names.
  assert.equal(await at('#deskTop .deskCrew').count(),0)
  await click('#deskToggle')
  await at('#deskband .deskName').first().waitFor()
  assert.equal(await at('#deskband .deskGap').count(),0)
  await click('#deskToggle')
  await at('#deskTop .deskTile').first().waitFor()
  await panelEdges('left','right')
  await image('pair-1440')
  // S-6 / A-34 / D-67. Help & Tutorial embeds directly inside full-screen Settings (#settingsPage → 帮助与教程), leaving live panes untouched.
  const beforeHelp = [opens,actions]
  assert.equal(await at('#rail #openHelp').count(),0)
  await click('#openSettings')
  await at('#settingsPage').waitFor()
  await click('#settingsTab-help')
  await at('#helpReader.embeddedHelp').waitFor()
  await click('#coverDesign')
  await click('#coverDetails')
  await at('#guideTerms h1').waitFor()
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  await at('#helpReader').waitFor({state:'hidden'})
  await pair()
  assert.deepEqual([opens,actions],beforeHelp)
  await click('#promote')
  assert.equal(await frame(page).getByLabel('新待办').inputValue(),next)
  assert.equal(await beside(page).getByLabel('正文').inputValue(),draft)
  await click('#promote')
  await click('#hideSide')
  assert.equal(await at('#toggleSide').getAttribute('aria-pressed'),'false')
  // D-124. Duplicate top-right #openApps is removed; #arrange sits flush right; #barBrand is the sole top-bar management entry.
  assert.equal(await at('#openApps').count(),0)
  await edge('#workbar','#arrange',false)
  assert.equal(await at('#workbar #reload, #workbar #detachWindow, #workbar #openTerminal, #workbar #theme').count(),0)
  assert.equal(await page.evaluate(()=>document.activeElement.id),'toggleSide')
  assert.equal(await at(side).count(),0)
  await click('#toggleSide')
  await library(page)
  assert.ok(await at('#library').isVisible() && await at(side).isVisible())
  await install(page,another(run,dir,'dev.longe.research','资料摘录'),'资料摘录')
  assert.ok(await at('#pickSide').isVisible())
  assert.equal((await at('#pickSide').innerText()).trim(),'更换')
  // D-67, D-124. The apps icon only lives in Settings → 应用管理; top bar uses Longe brand mark.
  assert.deepEqual(await page.evaluate(() =>
    [...document.querySelectorAll('button:has(use[href="#i-apps"])')].map(b => b.id)),['settingsTab-apps'])
  assert.equal(await at('#rail .appLink').count(),0)
  await click('#runtime')
  await at('#runtimeDialog').waitFor()
  assert.ok(await at('#runtimeDialog').isVisible() && await at(side).isVisible())
  assert.equal(await at('#runtimeDialog #reload').isVisible(),true)
  await page.mouse.click(8, 8)
  await at('#runtimeDialog').waitFor({state:'hidden'})
  await fromBand(page,'随记')
  await pair()
  assert.equal(opens,2)
  // D-124. #pickSide opens an inline dropdown menu without hiding the current side pane.
  await click('#pickSide')
  assert.ok(await at(side).isVisible())
  await at('.uiMenu:popover-open').getByRole('menuitem',{name:'资料摘录',exact:true}).click()
  await beside(page).getByLabel('正文').fill('另一份摘录')
  // D-124. Exiting side does not remember the old app; reopening with 2+ candidates shows the picker menu.
  await click('#toggleSide')
  assert.equal(await at(side).count(),0)
  await click('#toggleSide')
  await at('.uiMenu:popover-open').getByRole('menuitem',{name:'待办',exact:true}).click()
  await pair()
  // D-124. Top-bar tab context menu also offers 并排打开.
  await at('#opened .placeName').filter({hasText:'资料摘录'}).click({button:'right'})
  await at('.uiMenu:popover-open').getByRole('menuitem',{name:'并排打开',exact:true}).click()
  assert.equal(await beside(page).getByLabel('正文').inputValue(),'另一份摘录')
  await fromBand(page,'待办',true)
  await pair()
  assert.equal(await at('#surface iframe').count(),3)
  await at('#hideRail').press('Enter')
  assert.equal(await at('#rail').isVisible(),false)
  await edge('#workbar','#toggleNav',true)
  assert.equal(await page.evaluate(()=>document.activeElement.id),'toggleNav')
  await page.keyboard.press('Enter')
  assert.equal(await page.evaluate(()=>document.activeElement.id),'hideRail')
  await panelEdges('left','right')

  const measure = async id => Number(await at('#'+id+'Grip').getAttribute('aria-valuenow'))
  async function drag(id,dx,dy,growth) {
    const before = await measure(id)
    const {x,y,width,height} = await at('#'+id+'Grip').boundingBox()
    await page.mouse.move(x+width/2,y+height/2)
    await page.mouse.down()
    await page.mouse.move(x+width/2+dx,y+height/2+dy,{steps:6})
    await page.mouse.up()
    assert.equal(await measure(id),before+growth)
  }
  await at('#navGrip').press('Home')
  assert.equal(await measure('nav'),184)
  await panelEdges('left','right')
  assert.ok(await at('#rail').evaluate(e=>e.scrollWidth<=e.clientWidth))
  await at('#navGrip').dblclick()
  assert.equal(await measure('nav'),224)
  // D-67. Top-right 外观与布局 opens full-screen Settings directly on the 外观与布局 tab (no legacy #settings popover or width sliders).
  await click('#arrange')
  await at('#settingsPage').waitFor()
  assert.equal(await at('#settingsTab-appearance').getAttribute('aria-selected'),'true')
  assert.equal(await at('#settings, #appSettings, #navRange, #sideRange').count(),0)
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  await drag('nav',32,0,32)
  // After nav grows to 256, auto 1:1 side width is Math.round((1440-256)/2) = 592.
  assert.equal(await measure('side'),592)
  await drag('side',-36,0,36)
  await at('#navGrip').press('ArrowRight')
  await at('#sideGrip').press('ArrowLeft')
  assert.equal(await measure('nav'),268)
  assert.equal(await measure('side'),640)
  // D-124. Side pane can exceed the old 760px cap (maxSide = 1440 - 392 - 268 = 780) and double-click resets to 1:1.
  await at('#sideGrip').press('End')
  assert.equal(await measure('side'),780)
  await at('#sideGrip').dblclick()
  assert.equal(await measure('side'),586)
  await drag('side',-54,0,54)
  assert.equal(await measure('side'),640)
  await click('#arrange')
  await at('#settingsPage').waitFor()
  const anchored = async (trigger,popup) => {
    const a = await at(trigger).boundingBox(), b = await at(popup).boundingBox()
    assert.ok(Math.abs(a.x+a.width-b.x-b.width)<2 && b.y>=a.y+a.height)
  }
  await image('layout-1440')
  const left = async selector => (await at(selector).boundingBox()).x
  await click('#navPosition [data-dock="right"]')
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  assert.ok(await left(main)<await left(side) && await left(side)<await left('#rail'))
  await panelEdges('right','right')
  await click('#hideRail')
  await click('#hideSide')
  await edge('#workbar','#toggleNav',false)
  assert.ok(await left('#toggleSide')<await left('#arrange') && await left('#arrange')<await left('#toggleNav'))
  await click('#toggleSide')
  await at('.uiMenu:popover-open').getByRole('menuitem',{name:'待办',exact:true}).click()
  await click('#toggleNav')
  await pair()
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#sidePosition [data-dock="left"]')
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  assert.ok(await left(side)<await left(main) && await left(main)<await left('#rail'))
  await panelEdges('right','left')
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#navPosition [data-dock="left"]')
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  await panelEdges('left','left')
  await click('#hideRail')
  await click('#hideSide')
  await edge('#workbar','#toggleNav',true)
  // D-124. Even when side is docked left, #toggleSide stays in the right utility group (never before #barBrand).
  assert.ok(await left('#toggleNav')<await left('#barBrand') && await left('#barBrand')<await left('#toggleSide') && await left('#toggleSide')<await left('#arrange'))
  await click('#toggleNav')
  await click('#toggleSide')
  await at('.uiMenu:popover-open').getByRole('menuitem',{name:'待办',exact:true}).click()
  await pair()
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#navPosition [data-dock="right"]')
  await click('#togglePages')
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  await panelEdges('right','left')
  assert.ok(!await at('#opened').isVisible() && await at('#showPages').isVisible())
  await click('#showPages')
  // D-124. Open a parked page from the list. Its original draft survives both switches.
  await at('#pageList').getByRole('button',{name:'并排打开资料摘录'}).click()
  assert.equal(await at('#pagesMenu').isVisible(),false)
  assert.equal(await page.evaluate(()=>document.activeElement.id),'sideTitle')
  assert.equal(await beside(page).getByLabel('正文').inputValue(),'另一份摘录')
  await click('#showPages')
  await at('#pageList').getByRole('button',{name:'并排打开待办'}).click()
  await pair()
  await click('#showPages')
  await at('#pageList').getByRole('button',{name:'关闭随记的页面'}).waitFor()
  await page.keyboard.press('Escape')
  await pair()
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#focusMode')
  await at('#settingsPage').waitFor({state:'hidden'})
  assert.ok(!await at('#workbar').isVisible() && !await at('#rail').isVisible())
  assert.ok(await at(main).isVisible() && !await at(side).isVisible())
  assert.equal((await at('#leaveFocus').innerText()).trim(),'退出专注')
  await image('focus-1440')
  await click('#leaveFocus')
  await pair()
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#focusMode')
  await page.keyboard.press('Escape')
  await pair()
  await image('reversed-1440')
  await click('#arrange')
  await at('#settingsPage').waitFor()
  await click('#togglePages')
  await page.keyboard.press('Escape')
  await at('#settingsPage').waitFor({state:'hidden'})
  await at('#opened').getByRole('button',{name:'关闭资料摘录的页面'}).click()
  await page.waitForFunction(() => document.querySelectorAll('#surface iframe').length === 2)
  assert.ok(!await page.locator('#modal').isVisible())
  assert.equal(await at('#surface iframe').count(),2)
  assert.equal(opens,3)
  const managementChanges = actions
  await pair()

  for (const width of [1120,940,939,760,759,390,320]) {
    await page.setViewportSize({width,height:844})
    await settled(page)
    await page.waitForFunction(width => document.querySelector('#layout').classList.contains('stack')===(width<760)
      && document.querySelector('#rail').hidden===(width<940),width)
    await pair()
    await geometry(page)
    const a = await at(main).boundingBox(), b = await at(side).boundingBox()
    if (width<760) {
      assert.ok(a.y+a.height<=b.y && a.width>=width-2 && b.width>=width-2)
      await edge('#sideHead','#hideSide',false)
    } else assert.ok(a.width>=392 && b.width>=304 && b.x+b.width<=a.x,JSON.stringify({width,a,b}))
    if ([1120,390].includes(width)) await image('pair-'+width)
    if (width===390) {
      // D-124. Top-left Longe icon stays visible and reachable on 390px narrow viewports.
      assert.ok(await at('#barBrand').isVisible())
      await drag('side',0,-30,30)
      // R-63. The optimistic resize can precede the queued Host write.
      const [resize] = await Promise.all([
        page.waitForResponse(response=>new URL(response.url()).pathname==='/api/preferences' &&
          response.request().method()==='POST' && response.request().postDataJSON()?.layoutSideHeight===372),
        at('#sideGrip').press('ArrowUp')
      ])
      assert.equal(resize.status(),200)
      assert.equal(await measure('side'),372)
      await click('#toggleNav')
      await edge('#rail','#hideRail',true)
      await image('drawer-390')
      await page.keyboard.press('Escape')
      assert.equal(await at('#toggleNav').getAttribute('aria-expanded'),'false')
      assert.equal(await page.evaluate(()=>document.activeElement.id),'toggleNav')
      await fromBand(page,'随记')
      assert.ok(!await at('#rail').isVisible())
      await click('#showPages')
      await at('#pageList').getByRole('button',{name:'随记',exact:true}).click()
    }
  }
  await page.setViewportSize({width:1440,height:900})
  await at('#navGrip').waitFor()
  await pair()
  assert.equal(await measure('nav'),268)
  assert.equal(await measure('side'),640)
  assert.equal(actions,managementChanges)
  assert.equal(opens,3)
  // R-63. Layout preferences persist in Host profile; browser localStorage remains empty.
  assert.equal(await page.evaluate(()=>localStorage.length),0)
  const storedLayout = await page.evaluate(async()=>{
    const res = await fetch('/api/preferences',{headers:{'X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session')}})
    return res.json()
  })
  assert.equal(storedLayout.layoutNav,'right')
  assert.equal(storedLayout.layoutSide,'left')
  assert.equal(storedLayout.layoutNavWidth,268)
  assert.equal(storedLayout.layoutSideWidth,640)
  assert.equal(storedLayout.layoutSideHeight,372)
  assert.equal(storedLayout.layoutRail,true)
  assert.equal(storedLayout.layoutTabs,true)

  // An app that has no visible pane still receives its stop. Other apps keep working.
  await library(page)
  await menu(page,'随记')
  await dialogAction(page,'停用')
  await approve(page,'停用')
  await text(page,'#opened','已停止')
  assert.equal(await page.frameLocator('iframe[title="随记"]').locator('textarea')
    .evaluate(()=>window.Longe.signal.aborted),true)
  await at('#opened .placeName').filter({hasText:'随记'}).click()
  await pair()
  await at(main+' .pageWarning').waitFor()
  await todo.press('Enter')
  await beside(page).getByRole('checkbox',{name:'完成 '+next}).waitFor()
  await beside(page).getByText('已保存',{exact:true}).waitFor()
  await page.evaluate(()=>localStorage.clear())
  await page.reload()
  await row(page,'随记').waitFor()
  assert.equal(await at('#surface iframe').count(),0)
  assert.equal(await measure('nav'),268)
  assert.equal(await at('#layout').getAttribute('data-side'),'left')
  await click('#arrange')
  await click('#resetLayout')
  assert.equal(await measure('nav'),224)
  assert.equal(await at('#layout').getAttribute('data-nav'),'left')
  await page.evaluate(()=>{ localStorage.clear(); localStorage.setItem('longe:layout:1','{') })
  await page.reload()
  await row(page,'随记').waitFor()
  assert.equal(await measure('nav'),224)
  assert.equal(opens,3)

  // The installed list, page list and primary editor serve different purposes.
  // These are additional test packages, all using the same independent note fixture.
  for (const [id,name] of [['minutes','访谈纪要'],['projects','项目周报'],['ideas','选题草稿']])
    await install(page,another(run,dir,'dev.longe.'+id,name),name)
  await at('#search').fill('访谈')
  assert.equal(await at('#list article').count(),1)
  // 应用管理 already lists everything, so the band steps aside.
  assert.equal(await at('#deskband').isVisible(),false)
  await at('#search').clear()
  assert.equal(await at('#list article').count(),6)
  await click('#runtime')
  await at('#runtimeDialog').waitFor()
  await page.mouse.click(8, 8)
  await at('#runtimeDialog').waitFor({state:'hidden'})
  await library(page)
  await image('library-1440')
  await page.setViewportSize({width:820,height:800})
  for (const name of ['待办','资料摘录','访谈纪要','项目周报','选题草稿']) {
    await fromBand(page,name)
    await at(main+' iframe[title="'+name+'"]').waitFor()
    await frame(page).getByText(/^(已打开|有修改未保存)$/).waitFor()
  }
  await frame(page).getByLabel('正文').fill('只在当前窗口保留的输入')
  await at('#showPages').waitFor()
  assert.ok(await at('#opened .place[hidden]').count()>0)
  assert.ok(await at('#opened .selected').isVisible())
  assert.ok(await at('#opened').evaluate(list=>list.scrollWidth<=list.clientWidth+1))
  await geometry(page)
  assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth))
  await click('#showPages')
  assert.equal(await at('#pageList .placeName').count(),5)
  assert.equal(await at('#pageCount').textContent(),'5')
  await anchored('#showPages','#pagesMenu')
  await image('pages-820')
  await at('#pageList .placeName').filter({hasText:'待办'}).click()
  await frame(page).getByRole('checkbox',{name:'完成 '+next}).waitFor()
  await fromBand(page,'选题草稿')
  assert.equal(await frame(page).getByLabel('正文').inputValue(),'只在当前窗口保留的输入')
  await click('#showPages')
  await at('#pageList').getByRole('button',{name:'关闭选题草稿的页面'}).click()
  await at(main+' iframe[title="项目周报"]').waitFor()
  assert.ok(!await page.locator('#modal').isVisible())
  assert.equal(await at('#surface iframe').count(),4)
  assert.equal(opens,8)
  assert.equal(outside,0)
  assert.deepEqual(errors,[])
  writeFileSync(join(report,'layout.json'),JSON.stringify({
    pass:true,tests:1,failed:0,opens,externalRequests:outside,retainedDrafts:2,
    independentStop:true,resizable:true,keyboard:true,sameEdge:true,stacked:true,
    panelEdges:true,preferencesOnly:true,focusRestored:true,minimumWidth:320,overflowPages:5
  },null,2))
})

// S-6 / R-6 / A-32, A-34. Launch a real Host, then disconnect the browser for the whole guide.
test('S-6 / built-in help stays offline and preserves the active editor', {timeout:90000}, async t => {
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-help-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  let started
  t.after(async () => {
    try { await browser.close() }
    finally {
      if (started) run('bash','build/local.sh','down')
      rmSync(dir,{recursive:true,force:true})
    }
  })
  started = run('./desktop/应用管理.command')
  const context = await browser.newContext({viewport:{width:1120,height:760},locale:'zh-CN',reducedMotion:'reduce'})
  context.setDefaultTimeout(6000)
  const outside = [], errors = [], requests = []
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin === started.origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page',p => p.on('pageerror',e => errors.push(e.name)))
  const page = await pageWithTicket(context,take(),'#first')
  const settingsBtn = page.locator('#openSettings')
  const openHelp = async () => {
    if (!await page.locator('#settingsPage').isVisible()) {
      await settingsBtn.click()
      await page.locator('#settingsPage').waitFor()
    }
    const mobileNav = page.locator('#settingsPage .spMobileNavBtn')
    if (await mobileNav.isVisible() && await page.locator('#settingsTab-help').isHidden()) {
      await mobileNav.click()
    }
    await page.locator('#settingsTab-help').click()
    await page.locator('#helpReader.embeddedHelp').waitFor()
  }
  const help = page.locator('#helpReader')
  const input = help.getByRole('searchbox',{name:'搜索帮助'})
  const active = () => page.evaluate(() => document.activeElement.id)
  const chapter = name => help.locator('#helpChapters').getByRole('button',{name,exact:true})
  const button = name => help.getByRole('button',{name,exact:true})
  const checkWidth = async () => {
    await geometry(page,'#helpReader')
    const clipped = await help.evaluate(dialog => [...dialog.querySelectorAll('nav,article,button,section,p,h1,h2,li,.helpBar,.helpBody,#helpReading')]
      .filter(node => node.clientWidth && node.scrollWidth > node.clientWidth+1).map(node => node.id || node.tagName))
    assert.deepEqual(clipped,[])
  }
  const capture = async name => {
    // Let Chromium finish painting a resized viewport before capturing the embedded reader.
    await settled(page)
    await page.screenshot({path:join(report,'help-'+name+'.png')})
  }
  // D-67. Built-in Help & Tutorial embeds directly inside Settings (no #openHelp modal launcher, no #showTutorial switch).
  assert.equal(await page.locator('#rail #openHelp').count(),0)
  // R-26. The host polls local disk space every 20 s even while Help is open. Only this exact
  // same-origin read is unrelated to Help. All other requests remain visible, including writes.
  const request = r => {
    if (r.method() === 'GET' && r.url() === started.origin + '/api/storage') return
    requests.push(r.method() + ' ' + new URL(r.url()).pathname)
  }
  page.on('request',request)
  await context.setOffline(true)
  await settingsBtn.focus()
  await page.keyboard.press('Enter')
  await page.locator('#settingsPage').waitFor()
  assert.equal(await page.locator('#showTutorial').count(),0)
  await page.locator('#settingsTab-help').click()
  await help.locator('#helpCover').waitFor()
  assert.equal(await help.evaluate(el => el.classList.contains('embeddedHelp') && !!el.closest('#settingsPage')),true)
  assert.equal(await page.locator('#openHelp').count(),0)
  assert.equal(await active(),'coverTitle')
  assert.equal(await help.getByRole('heading',{level:1}).count(),1)
  assert.equal(await input.isVisible(),false)
  await page.keyboard.press('Tab')
  assert.equal(await active(),'coverDetails')
  await page.keyboard.press('Tab')
  assert.equal(await active(),'coverAgent')
  const cover = help.locator('#helpCover')
  for (const [id,icon] of Object.entries({openSettings:'settings',coverStart:'book',coverSearch:'search',
    coverSource:'citation',coverDetails:'forward',helpHome:'back'})) {
    assert.equal(await page.locator('#'+id+' use').getAttribute('href'),'#i-'+icon)
    assert.equal(await page.locator('symbol#i-'+icon).count(),1)
  }
  const motion = button('动效')
  const animations = () => cover.evaluate(node => node.getAnimations({subtree:true}).length)
  const checkCover = async (width,height) => {
    await page.setViewportSize({width,height})
    await checkWidth()
    const view = await cover.evaluate(node => ({
      boxWidth:node.getBoundingClientRect().width,
      width:node.scrollWidth-node.clientWidth,
      height:node.scrollHeight-node.clientHeight,
      images:[...node.querySelectorAll('img')].every(img => img.complete && img.naturalWidth),
      outside:[...node.querySelectorAll('h1,p,button,#coverChart')].filter(el => el.getClientRects().length)
        .filter(el => el.getBoundingClientRect().bottom > innerHeight+1).map(el => el.id)
    }))
    assert.equal(view.images,true)
    const brand = await help.locator('#helpName').boundingBox()
    assert.ok(brand.height <= 34,'Brand must stay on one line')
    assert.ok(view.width <= 1,JSON.stringify({width,height,view}))
    if (width > 760 && view.boxWidth > 760 && height >= 700) {
      assert.ok(view.height <= 1,JSON.stringify({width,height,view}))
      assert.deepEqual(view.outside,[])
    }
  }
  const sizes = [[1440,900],[1120,760],[1024,768],[820,760],[800,600],[761,580],[760,844],[560,380],[390,844],[320,640]]
  assert.equal(await motion.getAttribute('aria-pressed'),'false')
  assert.equal(await animations(),0)
  for (const [width,height] of sizes) {
    await checkCover(width,height)
    if ([1440,1120,800,390,320].includes(width)) await capture('cover-'+width)
  }
  await page.setViewportSize({width:1120,height:760})
  await button('核对依据').press('Enter')
  await help.locator('#coverEvidence').waitFor()
  await text(page,'#coverEvidence','审核通过后至少等待 10 分钟')
  await capture('cover-evidence')
  await button('查看详细帮助').press('Enter')
  await help.locator('#guideAgent h1').waitFor()
  assert.equal(await page.evaluate(() => document.activeElement.closest('article').id),'guideAgent')
  await button('返回简介').press('Enter')
  assert.equal(await active(),'coverTitle')
  await button('收起依据').click()
  await button('语义设计').press('Space')
  await text(page,'#coverResult','10:09 可以发布')
  await button('留出 10 分钟').press('Enter')
  await text(page,'#coverResult','还差 1 分钟')
  assert.equal(await animations(),0)
  for (const [width,height] of sizes) {
    await checkCover(width,height)
    if ([1120,390].includes(width)) await capture('cover-design-'+width)
  }
  await button('查看详细帮助').click()
  await help.locator('#guideTerms h1').waitFor()
  await help.locator('#guideTerms [data-topic="guideLesson"]').click()
  assert.equal(await help.locator('#guideLesson [data-gap="10"]').getAttribute('aria-pressed'),'true')
  await text(page,'#helpRule','10:10')
  await button('返回简介').click()
  await button('无需间隔').click()
  await button('查看详细帮助').click()
  await help.locator('#guideTerms [data-topic="guideLesson"]').click()
  await text(page,'#helpRule','10:00')
  await button('返回简介').click()
  await button('Agent 工作台').click()
  await button('查看详细帮助').click()
  await help.locator('#guideAgent h1').waitFor()
  await button('返回简介').click()
  await page.setViewportSize({width:1120,height:760})
  await page.emulateMedia({reducedMotion:'no-preference'})
  await help.locator('#coverMotion[aria-pressed=true]').waitFor()
  assert.ok(await animations() > 0)
  assert.ok(await cover.evaluate(node => node.getAnimations({subtree:true})
    .some(animation => animation.animationName === 'cover-make-room')))
  await motion.press('Enter')
  assert.equal(await animations(),0)
  await motion.click()
  assert.ok(await animations() > 0)
  await page.emulateMedia({reducedMotion:'reduce'})
  await help.locator('#coverMotion[aria-pressed=false]').waitFor()
  assert.equal(await animations(),0)
  await button('使用入门').click()
  await help.getByRole('heading',{name:'第一次使用 Longe'}).waitFor()
  assert.equal(await help.getByRole('heading',{level:1}).count(),1)
  assert.equal(await page.evaluate(() => document.activeElement.textContent),'第一次使用 Longe')
  for (const width of [1440,1120,820,761,760,560,390,320]) {
    await page.setViewportSize({width,height:width === 560 ? 380 : width > 760 ? 760 : 844})
    await checkWidth()
    if ([390,1120].includes(width)) await capture('start-'+width)
  }
  await button('目录').click()
  await checkWidth()
  await page.keyboard.press('Escape')
  assert.equal(await active(),'helpMenu')
  await input.fill('没有这个小节')
  await button('返回正文').click()
  await help.getByRole('heading',{name:'第一次使用 Longe'}).waitFor()
  await button('目录').press('Enter')
  await chapter('会议室练习').press('Enter')
  const choices = help.locator('#helpTimes button')
  for (const [label,expected] of [['无需间隔',['拒绝','允许','允许','允许']],['留出 10 分钟',['拒绝','拒绝','拒绝','允许']]]) {
    await button(label).click()
    assert.deepEqual(await choices.locator('span').allTextContents(),expected)
    for (const [i,time] of ['09:59','10:00','10:09','10:10'].entries()) {
      await choices.nth(i).click()
      assert.equal(await choices.nth(i).getAttribute('aria-pressed'),'true')
      assert.ok((await help.locator('#helpReason').innerText()).startsWith(time+' '+expected[i]+'。'))
    }
    await checkWidth()
  }
  await choices.nth(2).click()
  await text(page,'#helpReason','还差 1 分钟')
  await capture('exercise-320')
  await page.setViewportSize({width:1120,height:760})
  await checkWidth()
  await capture('exercise-1120')
  await page.keyboard.press('Control+k')
  assert.equal(await active(),'helpSearch')
  await input.fill('请求号')
  await text(page,'#helpCount','找到 1 条')
  assert.equal(await help.locator('#helpChapters [aria-current]').count(),0)
  assert.equal(await help.locator('#helpMatches mark').textContent(),'请求号')
  await capture('search-1120')
  await input.press('Enter')
  await help.getByRole('heading',{name:'操作结果待核对'}).waitFor()
  assert.equal(await page.evaluate(() => document.activeElement.textContent),'查询结果')
  assert.equal(await help.locator('#helpOutline [aria-current=location]').innerText(),'查询结果')
  await button('连接中断').click()
  assert.equal(await page.evaluate(() => document.activeElement.textContent),'连接中断')
  assert.match(await help.locator('#guidePending').innerText(),/自动重连.*不会重做/)
  assert.doesNotMatch(await help.locator('#guidePending').innerText(),/\.\/lg|原页面不能继续使用/)
  await input.fill('<img src=x>🔍'.repeat(6))
  await text(page,'#helpCount','没有找到')
  assert.equal(await help.locator('#helpMatches img').count(),0)
  await page.keyboard.press('Escape')
  assert.equal(await active(),'helpSearch')
  await input.fill('语义软件设计')
  await text(page,'#helpCount','找到 2 条')
  assert.deepEqual(await help.locator('#helpMatches strong mark').allTextContents(),['语义软件设计','语义软件设计'])
  assert.equal(await help.getByRole('heading',{level:1}).count(),1)
  await input.press('ArrowDown')
  assert.equal(await help.locator('#helpMatches button').first().evaluate(node => node === document.activeElement),true)
  await page.keyboard.press('Enter')
  await help.getByRole('heading',{name:'从用词到验收'}).waitFor()
  await input.fill('导出')
  await help.locator('#helpMatches button').first().click()
  await input.fill('LONge')
  await button('清除搜索').click()
  assert.equal(await input.inputValue(),'')
  for (const [from,to] of [['升级与恢复','导出数据与重装'],['权限与运行状态','操作结果待核对'],['从用词到验收','会议室练习']]) {
    await chapter(from).click()
    await help.locator('article:visible [data-topic]').click()
    await help.getByRole('heading',{name:to,level:1}).waitFor()
  }
  await help.locator('#helpPager button').first().click()
  await help.getByRole('heading',{name:'从用词到验收'}).waitFor()
  for (const item of await help.locator('#helpChapters button').all()) {
    await item.click()
    assert.equal(await item.getAttribute('aria-current'),'page')
    assert.equal(await help.locator('article:visible h1').textContent(),await item.textContent())
    await checkWidth()
  }
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await help.waitFor({state:'hidden'})
  assert.equal(await active(),'openSettings')
  assert.equal(new URL(page.url()).hash,'')
  assert.deepEqual(requests,[])
  assert.deepEqual(run('./lg','api','state').applications,[])
  await context.setOffline(false)

  // Shrinking while reading may hide the original rail button. Closing settings returns focus to disclosure.
  await openHelp()
  await page.setViewportSize({width:320,height:640})
  await page.locator('#rail').waitFor({state:'hidden'})
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await help.waitFor({state:'hidden'})
  await page.waitForFunction(() => document.activeElement.id === 'toggleNav')
  assert.equal(await active(),'toggleNav')
  // Opening from a narrow drawer must preserve the drawer and its original view; #runtime opens a dismissible modal.
  await geometry(page)
  const status = page.getByRole('button',{name:'运行状态',exact:true})
  await page.locator('#toggleNav').click()
  await status.click()
  await page.locator('#runtimeDialog').waitFor()
  await page.mouse.click(8, 8)
  await page.locator('#runtimeDialog').waitFor({state:'hidden'})
  assert.equal(await active(),'runtime')
  await openHelp()
  await page.keyboard.press('Meta+k')
  assert.equal(await active(),'helpSearch')
  await input.fill('运行状态')
  await help.locator('#helpMatches mark').first().waitFor()
  await page.keyboard.press('Escape')
  await help.locator('#helpReading').waitFor()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await help.waitFor({state:'hidden'})
  assert.equal(await active(),'openSettings')
  assert.equal(await page.locator('#rail').isVisible(),true)
  await library(page)
  await page.locator('#first').waitFor()
  await page.setViewportSize({width:1120,height:760})

  await developerMode(page)
  const [notes] = run('./lg','data','seed','--write').files
  await install(page,notes,'随记',true)
  const editor = await openNote(page)
  const draft = '只在这个窗口输入，尚未保存'
  // D-127. Wait for the actual write before measuring help's independent requests.
  const draftWritten = page.waitForResponse(r => r.url().endsWith('/api/draft') && r.request().postDataJSON().payload?.includes(draft))
  await editor.fill(draft)
  assert.ok((await draftWritten).ok())
  const before = stateFor(run)
  requests.length = 0
  await openHelp()
  await button('搜索帮助').click()
  await input.fill(draft)
  await text(page,'#helpCount','没有找到')
  await button('清除搜索').click()
  await chapter('导出数据与重装').click()
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({state:'hidden'})
  await help.waitFor({state:'hidden'})
  assert.equal(await editor.inputValue(),draft)
  assert.deepEqual(stateFor(run),before)
  // The two status reads run on their own. Help itself asks for nothing and writes nothing.
  assert.deepEqual(requests.filter(path => path !== 'GET /api/state'),[])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// S-19..S-24, R-16..R-25 (A-49, A-53, A-57). Developer mode, packing, dependencies and its close,
// all through the real management page and Host. Local packages are signed by this profile's own
// development key, so the bundled workbench is the one application from another publisher.
test('S-19..S-24 / developer mode, packing and dependencies in 应用管理', {timeout:240000}, async t => {
  assert.ok(chrome,'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report,{recursive:true})
  const dir = mkdtempSync(join(tmpdir(),'longe-developer-'))
  const {run,take} = launcher(dir)
  const browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({viewport:{width:1120,height:700},locale:'zh-CN'})
  context.setDefaultTimeout(12000)
  let origin, running = false, folder = ''
  const outside = [], errors = []
  context.on('page',p => p.on('pageerror',e => errors.push(e.name+': '+e.message)))
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  function stop() {
    if (running) run('bash','build/local.sh','down')
    running = false
  }
  t.after(async () => {
    try { await browser.close() }
    finally {
      stop()
      rmSync(dir,{recursive:true,force:true})
    }
  })
  async function open(selector = '#library') {
    const info = run('./desktop/应用管理.command')
    running = true
    origin = info.origin
    const page = await pageWithTicket(context,take(),selector)
    // Test adapter, the only one here: the Host opens the system's own folder dialog for 「打包」, which
    // a headless run cannot answer. Only that answer is supplied, as the dialog would return it. The
    // Host still reads the folder, decides, signs it with the local key and returns the real preview.
    await page.route('**/api/developer/folder',route => route.request().method() === 'POST' ?
      route.fulfill({json:{folder}}) : route.fallback())
    return page
  }
  // What the Host itself says about the mode, read with this page's own session (never lg).
  const mode = page => page.evaluate(async () => (await fetch('/api/developer',{credentials:'omit',cache:'no-store',
    headers:{'X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session')}})).json())
  const keyOf = id => run('./lg','api','state').applications.find(item => item.id === id).key
  // Without what came with Longe: once the workbench is open, that goes in quietly and one by one (R-44).
  const count = () => {
    const { applications,bundled } = run('./lg','api','state')
    return applications.filter(item => !bundled.some(({ key }) => key === item.key)).length
  }
  // A copy of the notebook fixture with the given manifest changes and a distinct heading.
  function fixture(name,change = {}) {
    const src = join(dir,name)
    cpSync(join(root,'tests/applications/notebook'),src,{recursive:true})
    const meta = join(src,'longe-plugin.json')
    writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta)), ...change }))
    if (change.name) {
      const html = join(src,'note.html')
      writeFileSync(html,readFileSync(html,'utf8').replaceAll('随记',change.name))
    }
    return src
  }
  async function pack(page,src,heading) {
    folder = src
    await page.locator('#devStrip').getByRole('button',{name:'打包',exact:true}).click()
    await page.locator('#modal[open]').waitFor()
    await text(page,'#heading',heading)
  }
  async function theme(page,dark) {
    await page.locator('#arrange').click()
    await page.locator('#settingsPage').waitFor()
    await page.locator(dark ? '#themeDark' : '#themeLight').click()
    await page.keyboard.press('Escape')
    await page.locator('#settingsPage').waitFor({state:'hidden'})
  }
  const noConfirmation = async page =>
    assert.equal(await page.locator('#modal').getByRole('button',{name:/^确认/}).count(),0)

  const page = await open('#first')
  const toggle = page.getByRole('switch',{name:'开发者模式',exact:true})
  // R-47 (A-49, D-101). On from the first start, marked, and only looking leaves no record of a choice.
  const choice = join(dir,'profile/developer-mode.json')
  await developerMode(page)
  assert.equal((await mode(page)).enabled,true)
  assert.equal(await toggle.getAttribute('aria-checked'),'true')
  assert.equal(existsSync(choice),false)
  // The owner closes it once. It stays closed: no mark anywhere, no packing, and the switch is in management.
  await toggle.click()
  await dialogAction(page,'关闭开发者模式')
  await page.locator('#developerBadge').waitFor({state:'hidden'})
  assert.equal(existsSync(choice),true)
  assert.equal((await mode(page)).enabled,false)
  assert.equal(await toggle.getAttribute('aria-checked'),'false')
  assert.equal(await page.locator('#developerBadge').isVisible(),false)
  assert.equal(await page.getByRole('button',{name:'打包'}).count(),0)
  // D-64 second point. One trusted dialog names the three relaxations, packing and what stays strict.
  await toggle.click()
  await text(page,'#heading','打开开发者模式？')
  assert.deepEqual(await page.locator('#body .points li').allTextContents(),
    ['信任本机开发密钥签的包','试用试验接口','重装同一版本'])
  await text(page,'#body','另外可以打包。清单准入、能力和隔离都不放宽。')
  await sizes(page,'developer-dialog',[1120,390,320])
  // Cancel, Esc and a click on the backdrop each leave it closed.
  await dialogAction(page,'取消')
  await page.locator('#modal').waitFor({state:'hidden'})
  await toggle.click()
  await text(page,'#heading','打开开发者模式？')
  await page.keyboard.press('Escape')
  await page.locator('#modal').waitFor({state:'hidden'})
  await toggle.click()
  await text(page,'#heading','打开开发者模式？')
  await page.mouse.click(6,6)
  await page.locator('#modal').waitFor({state:'hidden'})
  assert.equal((await mode(page)).enabled,false)
  assert.equal(await toggle.getAttribute('aria-checked'),'false')
  assert.equal(await page.locator('#developerBadge').isVisible(),false)
  await toggle.click()
  await dialogAction(page,'打开开发者模式')
  await page.locator('#modal').waitFor({state:'hidden'})
  await text(page,'#note','已打开开发者模式')
  // S-19. Words, in the top bar and on the management page, with 「打包」 beside them.
  await page.locator('#developerBadge').filter({hasText:'开发者模式'}).waitFor()
  await page.locator('#devStrip .modeBadge').filter({hasText:'开发者模式'}).waitFor()
  assert.equal(await toggle.getAttribute('aria-checked'),'true')
  assert.deepEqual((await mode(page)).relying,[])
  await sizes(page,'developer-empty',[1120,390,320])
  // D-81. The full-screen settings page covers the 横栏, so its own title carries the words, in every
  // category and at every width, and they come and go with the 横栏's wherever the mode is switched.
  const settingsOf = p => p.locator('#settingsPage')
  const titled = p => p.locator('#settingsDeveloper')
  async function openSettings(p) {
    await p.locator('#openSettings').click()
    await settingsOf(p).waitFor()
  }
  await openSettings(page)
  await titled(page).filter({hasText:'开发者模式'}).waitFor()
  await page.locator('#settingsTab-terminal').click()
  for (const width of [1120,390,320]) {
    await page.setViewportSize({width,height:width > 760 ? 700 : 844})
    assert.equal(await titled(page).isVisible(),true,'settings title words at '+width)
  }
  await sizes(page,'developer-settings-title',[1120,390,320])
  // Switched off and on inside settings, the title's words follow at once, with the 横栏's.
  await page.locator('#settingsTab-apps').click()
  const inSettings = settingsOf(page).getByRole('switch',{name:'开发者模式',exact:true})
  await inSettings.click()
  await dialogAction(page,'关闭开发者模式')
  await titled(page).waitFor({state:'hidden'})
  assert.equal(await page.locator('#developerBadge').isHidden(),true)
  await inSettings.click()
  await dialogAction(page,'打开开发者模式')
  await titled(page).waitFor()
  assert.equal(await page.locator('#developerBadge').isHidden(),false)
  // Switched in another window, the words in this window's settings follow too.
  const second = await open()
  await openSettings(second)
  await titled(second).waitFor()
  await page.keyboard.press('Escape')
  await settingsOf(page).waitFor({state:'hidden'})
  await toggle.click()
  await dialogAction(page,'关闭开发者模式')
  await titled(second).waitFor({state:'hidden'})
  await toggle.click()
  await dialogAction(page,'打开开发者模式')
  await titled(second).waitFor()
  await second.close()
  await page.locator('#modal').waitFor({state:'hidden'})

  // The bundled workbench, prepared the usual way. It is another publisher's application below.
  await page.locator('#firstBundled').click()
  await page.locator('#surface iframe[title="Agent 工作台"]').waitFor({timeout:60000})
  await library(page)
  await row(page,'Agent 工作台').waitFor()
  const bench = stateFor(run,'ai.longe.workbench')
  assert.equal(bench.state,'active')

  // S-23, R-24. 「打包」 reads the chosen folder, signs it locally and goes straight to the preview.
  const notebook = fixture('随记')
  await pack(page,notebook,'安装「随记」')
  assert.equal(await fact(page,'发布者').textContent(),'本机开发者')
  assert.equal(await fact(page,'版本').textContent(),'1.0.0')
  assert.equal(await fact(page,'来源').textContent(),'随记')
  await uniformDialog(page)
  await sizes(page,'developer-preview',[1120,390])
  await approve(page,'安装')
  await text(page,'#note','「随记」已安装')
  // T-37. An application installed through developer mode says so on its row and in its detail.
  await row(page,'随记').locator('.tag').filter({hasText:'开发者模式'}).waitFor()
  assert.equal(stateFor(run).publisher,'本机开发者')
  await menu(page,'随记')
  await page.locator('#body .tags .tag').filter({hasText:'开发者模式'}).waitFor()
  await uniformDialog(page,true)
  await page.keyboard.press('Escape')
  // R-22 (versionGate). The same version with other content is 「重装同一版本」, marked as such.
  const entry = join(notebook,'note.html')
  writeFileSync(entry,readFileSync(entry,'utf8').replace('</body>','<!-- 同一版本里的新内容 --></body>'))
  const original = stateFor(run)
  await pack(page,notebook,'重装同一版本「随记」')
  assert.equal(await fact(page,'版本').textContent(),'1.0.0')
  await approve(page,'重装同一版本')
  const replaced = stateFor(run)
  assert.equal(replaced.version,'1.0.0')
  assert.notEqual(replaced.digest,original.digest)
  assert.equal(replaced.generation,original.generation+1)

  // R-11, R-12, R-24. A refused folder lists every reason, offers no confirmation and signs nothing.
  const apps = count()
  const declared = fixture('带声明',{ themes:['夜色'],replaces:['editor'],patches:[] })
  await pack(page,declared,'无法打包')
  await text(page,'#body','清单里有 Longe 不接的声明')
  assert.deepEqual(await page.locator('#body .points li').allTextContents(),['配置补丁','替换内置组件','主题'])
  await noConfirmation(page)
  await sizes(page,'developer-refused',[1120,390])
  await dialogAction(page,'取消')
  await pack(page,fixture('旧写法',{ api:'1.0',data:1 }),'无法打包')
  await text(page,'#body','清单写法过时')
  await noConfirmation(page)
  await dialogAction(page,'取消')
  await pack(page,fixture('新契约',{ contract:'>=9.0.0 <10.0.0' }),'无法打包')
  assert.equal(await fact(page,'需要的范围').textContent(),'>=9.0.0 <10.0.0')
  await noConfirmation(page)
  await dialogAction(page,'取消')
  assert.equal(count(),apps)

  // R-16, D-63 fifth point. The preview lists each dependency as it stands now; the workbench is
  // another publisher's application and is marked so, confirmed together with this install.
  const notes = stateFor(run)
  const range = '>=1.0.0 <2.0.0'
  const reading = fixture('读书笔记',{ packageId:'dev.longe.reading',name:'读书笔记',dependencies:[
    { packageId:'ai.longe.workbench',publisher:bench.fingerprint,versions:range },
    { packageId:'dev.longe.notes',publisher:notes.fingerprint,versions:range }] })
  await pack(page,reading,'安装「读书笔记」')
  await text(page,'#body','依赖')
  const needs = page.locator('#body .relation')
  assert.equal(await needs.count(),2)
  const other = needs.filter({hasText:'Agent 工作台'})
  await other.getByText('另一位发布者的应用',{exact:true}).waitFor()
  for (const part of ['Longe · 开发版','ai.longe.workbench',range,'已启用']) assert.ok((await other.innerText()).includes(part),part)
  const same = needs.filter({hasText:'随记'})
  assert.equal(await same.getByText('另一位发布者的应用').count(),0)
  for (const part of ['本机开发者','dev.longe.notes',range,'已启用']) assert.ok((await same.innerText()).includes(part),part)
  await uniformDialog(page)
  await sizes(page,'developer-dependencies',[1120,390,320])
  await approve(page,'安装')
  await row(page,'读书笔记').getByText('运行中').waitFor()
  await writeNote(page,'读书笔记里的摘要','读书笔记')
  // R-16, R-17. A dependency that is not there is named with what is missing; nothing can be confirmed.
  await pack(page,fixture('摘抄',{ packageId:'dev.longe.excerpt',name:'摘抄',dependencies:[
    { packageId:'dev.longe.absent',publisher:notes.fingerprint,versions:range }] }),'无法添加应用')
  await text(page,'#body','依赖未满足')
  const unmet = page.locator('#body .relation')
  assert.equal(await unmet.count(),1)
  for (const part of ['dev.longe.absent','本机开发者',range,'未安装']) assert.ok((await unmet.innerText()).includes(part),part)
  await noConfirmation(page)
  await dialogAction(page,'取消')
  assert.equal(count(),apps+1)

  // R-18, R-21. Stopping or removing a depended-on application is refused before any confirmation,
  // naming who depends on it, their publisher and range. Another publisher's dependent is marked.
  const benchBefore = stateFor(run,'ai.longe.workbench')
  await menu(page,'Agent 工作台')
  const users = page.locator('#body details').filter({has:page.locator('summary',{hasText:'依赖它的应用'})})
  await users.locator('summary').click()
  await users.locator('.relation').filter({hasText:'读书笔记'}).waitFor()
  await dialogAction(page,'停用')
  await text(page,'#heading','无法停用「Agent 工作台」')
  await text(page,'#body','还有启用中的应用依赖它')
  const blocker = page.locator('#body .relation').filter({hasText:'读书笔记'})
  await blocker.getByText('另一位发布者的应用',{exact:true}).waitFor()
  for (const part of ['本机开发者','dev.longe.reading',range,'启用中']) assert.ok((await blocker.innerText()).includes(part),part)
  await noConfirmation(page)
  await sizes(page,'developer-depended',[1120,390,320])
  // Each one opens its own detail.
  await blocker.getByRole('button',{name:'查看读书笔记'}).click()
  await text(page,'#heading','读书笔记')
  await page.locator('#body .tags .tag').filter({hasText:'开发者模式'}).waitFor()
  await page.keyboard.press('Escape')
  await page.locator('#modal').waitFor({state:'hidden'})
  await menu(page,'Agent 工作台')
  await page.locator('#body .split').getByRole('button',{name:'卸载',exact:true}).click()
  await text(page,'#heading','无法卸载「Agent 工作台」')
  await page.locator('#body .relation').filter({hasText:'读书笔记'}).waitFor()
  await noConfirmation(page)
  await page.keyboard.press('Escape')
  assert.deepEqual(stateFor(run,'ai.longe.workbench'),benchBefore)
  // The same publisher's dependent is not marked as another publisher's.
  await menu(page,'随记')
  await dialogAction(page,'停用')
  await text(page,'#heading','无法停用「随记」')
  const peer = page.locator('#body .relation').filter({hasText:'读书笔记'})
  await peer.waitFor()
  assert.equal(await peer.getByText('另一位发布者的应用').count(),0)
  await page.keyboard.press('Escape')
  await writeNote(page,'开发版里写的草稿')

  // R-23 (D-64 sixth point). Closing lists what it disables; afterwards they stay exportable.
  await toggle.click()
  await text(page,'#heading','关闭开发者模式？')
  assert.deepEqual((await page.locator('#body .points li').allTextContents()).sort(),['读书笔记','随记'].sort())
  await sizes(page,'developer-close',[1120,390])
  await dialogAction(page,'关闭开发者模式')
  await page.locator('#modal').waitFor({state:'hidden'})
  await text(page,'#note','已关闭开发者模式')
  await page.locator('#developerBadge').waitFor({state:'hidden'})
  assert.equal(await page.getByRole('button',{name:'打包'}).count(),0)
  for (const name of ['随记','读书笔记']) await row(page,name).getByText('已停用',{exact:true}).waitFor()
  assert.equal(stateFor(run,'ai.longe.workbench').state,'active')
  const closed = await mode(page)
  assert.deepEqual([closed.enabled,closed.relying],[false,[]])
  await menu(page,'随记')
  assert.equal(await fact(page,'当前可用权限').textContent(),'无')
  const download = page.waitForEvent('download')
  await dialogAction(page,'导出数据')
  assert.equal(readFileSync(await (await download).path(),'utf8'),'开发版里写的草稿')
  await page.keyboard.press('Escape')
  // Opening it again enables nothing by itself. Each one is enabled from its own row, in order.
  await reopenDeveloper(page)
  for (const name of ['随记','读书笔记']) await row(page,name).getByText('已停用',{exact:true}).waitFor()
  assert.equal(stateFor(run).state,'disabled')
  // R-17. The dependent cannot come back before what it depends on, and says so first.
  await row(page,'读书笔记').getByRole('button',{name:'启用'}).click()
  await text(page,'#heading','无法启用「读书笔记」')
  await page.locator('#body .relation').filter({hasText:'随记'}).getByText('已停用',{exact:true}).waitFor()
  await noConfirmation(page)
  await dialogAction(page,'取消')
  await row(page,'随记').getByRole('button',{name:'启用'}).click()
  await approve(page,'启用')
  // The refreshed list that shows 随记 running also carries 读书笔记's renewed offer.
  await row(page,'随记').getByText('运行中').waitFor()
  await row(page,'读书笔记').getByRole('button',{name:'启用'}).click()
  await approve(page,'启用')
  await row(page,'读书笔记').getByText('运行中').waitFor()

  // T-32, R-20, R-25 (D-63 first point). A restart re-checks every copy. 随记's copy no longer
  // passes: it needs repair, while its dependent keeps running with a mark that points to it.
  const notesKey = keyOf('dev.longe.notes')
  const signature = JSON.parse(readFileSync(join(dir,'profile/applications',keyOf('dev.longe.reading'),'registry.json')))
    .active.signature
  await page.close()
  stop()
  const registry = join(dir,'profile/applications',notesKey,'registry.json')
  const record = JSON.parse(readFileSync(registry))
  record.active.signature = signature
  if (record.recovery) record.recovery.signature = signature
  writeFileSync(registry,JSON.stringify(record))
  const rescue = await open()
  // D-64 eighth point. The mode is still on after the restart, and still says so.
  await rescue.locator('#developerBadge').filter({hasText:'开发者模式'}).waitFor()
  assert.equal((await mode(rescue)).enabled,true)
  await row(rescue,'随记').getByText('需修复',{exact:true}).waitFor()
  const marked = row(rescue,'读书笔记')
  await marked.getByText('运行中').waitFor()
  await marked.locator('.flag').filter({hasText:'依赖待修复：随记'}).waitFor()
  assert.equal(await marked.locator('.flag svg').count(),1)
  await sizes(rescue,'developer-repair',[1120,390,320])
  // D-67. Settings embeds 应用管理: the same mark, marks on rows, and the same switch and dialogs.
  const settings = rescue.locator('#settingsPage')
  await rescue.locator('#openSettings').click()
  await settings.waitFor()
  await rescue.locator('#settingsTab-apps').click()
  await settings.locator('.spDevStrip .modeBadge').filter({hasText:'开发者模式'}).waitFor()
  const embedded = settings.locator('.spAppRow').filter({hasText:'读书笔记'})
  await embedded.locator('.flag').filter({hasText:'依赖待修复：随记'}).waitFor()
  await embedded.locator('.tag').filter({hasText:'开发者模式'}).waitFor()
  const embeddedSwitch = settings.getByRole('switch',{name:'开发者模式',exact:true})
  assert.equal(await embeddedSwitch.getAttribute('aria-checked'),'true')
  await sizes(rescue,'developer-settings',[1120,390])
  await embeddedSwitch.click()
  await text(rescue,'#heading','关闭开发者模式？')
  await dialogAction(rescue,'取消')
  await rescue.locator('#modal').waitFor({state:'hidden'})
  assert.equal(await embeddedSwitch.getAttribute('aria-checked'),'true')
  assert.equal((await mode(rescue)).enabled,true)
  await rescue.keyboard.press('Escape')
  await settings.waitFor({state:'hidden'})
  await menu(rescue,'随记')
  assert.equal(await fact(rescue,'修复原因').textContent(),'签名不受信')
  await text(rescue,'#body','请选择新写法或重新打包的新版本')
  await rescue.keyboard.press('Escape')
  await menu(rescue,'读书笔记')
  const note = rescue.locator('#body .flagNote')
  await note.filter({hasText:'依赖待修复'}).waitFor()
  await text(rescue,'#body','「随记」需修复。打开和保存不受影响。')
  await uniformDialog(rescue,true)
  await sizes(rescue,'developer-repair-detail',[1120,390])
  await note.getByRole('button',{name:'查看随记'}).click()
  await text(rescue,'#heading','随记')
  await rescue.keyboard.press('Escape')
  // Stopping the dependent now cannot be undone until the repair: it is said first, then confirmed.
  await menu(rescue,'读书笔记')
  await dialogAction(rescue,'停用')
  await text(rescue,'#heading','停用「读书笔记」？')
  await text(rescue,'#body','被依赖的应用修好之前，启用不回来。')
  await sizes(rescue,'developer-repair-stop',[1120,390])
  await dialogAction(rescue,'取消')
  await rescue.locator('#modal').waitFor({state:'hidden'})
  assert.equal(stateFor(run,'dev.longe.reading').state,'active')
  // The same marks in the dark theme.
  await theme(rescue,true)
  await sizes(rescue,'developer-repair-dark',[1120,390])
  await rescue.locator('#openSettings').click()
  await settings.waitFor()
  await rescue.locator('#settingsTab-apps').click()
  await embedded.locator('.flag').waitFor()
  await sizes(rescue,'developer-settings-dark',[1120,390])
  await rescue.keyboard.press('Escape')
  await settings.waitFor({state:'hidden'})
  await menu(rescue,'读书笔记')
  await dialogAction(rescue,'停用')
  await text(rescue,'#body','被依赖的应用修好之前，启用不回来。')
  await sizes(rescue,'developer-repair-stop-dark',[1120,390])
  await approve(rescue,'停用')
  await row(rescue,'读书笔记').getByText('已停用',{exact:true}).waitFor()
  await row(rescue,'读书笔记').getByRole('button',{name:'启用'}).click()
  await text(rescue,'#heading','无法启用「读书笔记」')
  await rescue.locator('#body .relation').filter({hasText:'随记'}).getByText('需修复',{exact:true}).waitFor()
  await noConfirmation(rescue)
  await sizes(rescue,'developer-unmet-dark',[1120,390])
  await dialogAction(rescue,'取消')
  await theme(rescue,false)
  assert.equal(stateFor(run,'dev.longe.reading').state,'disabled')

  // D-74 third point. 随记 comes back as 2.0.0, outside the range 读书笔记 accepts. Its enabling
  // is refused before any confirmation, naming the dependency; the way back is another version.
  const notesMeta = join(notebook,'longe-plugin.json')
  writeFileSync(notesMeta,JSON.stringify({ ...JSON.parse(readFileSync(notesMeta)),version:'2.0.0' }))
  await pack(rescue,notebook,'恢复「随记」')
  await approve(rescue,'恢复')
  await row(rescue,'随记').getByText('运行中').waitFor()
  assert.equal(stateFor(run).version,'2.0.0')
  await row(rescue,'读书笔记').getByRole('button',{name:'启用'}).click()
  await text(rescue,'#heading','无法启用「读书笔记」')
  const moved = rescue.locator('#body .relation').filter({hasText:'随记'})
  await moved.getByText('在用版本不在范围内',{exact:true}).waitFor()
  assert.ok((await moved.innerText()).includes(range))
  await text(rescue,'#body','要先卸载，再装接受新范围的版本。卸载不删内容。')
  await noConfirmation(rescue)
  await sizes(rescue,'developer-out-of-range',[1120,390])
  await dialogAction(rescue,'卸载')
  await text(rescue,'#heading','卸载「读书笔记」？')
  await approve(rescue,'卸载')
  await row(rescue,'读书笔记').getByRole('button',{name:'重装'}).waitFor()
  // D-74 second point. A reinstall that would change the data version of what was left is refused
  // before any confirmation, and the content stays exportable.
  // Contract 2 carries data version 2 and takes the service scopes instead of the data ones.
  const later = fixture('读书笔记-契约二',{ packageId:'dev.longe.reading',name:'读书笔记',version:'1.2.0',
    contract:'>=2.0.0 <3.0.0',capabilities:['sessions@1'],dependencies:[{ packageId:'dev.longe.notes',publisher:notes.fingerprint,versions:'>=2.0.0 <3.0.0' }] })
  const laterFile = run('./lg','pack',later,join(dir,'reading-1.2.0.longe'),'--write').file
  await selectFile(rescue,laterFile,'无法添加应用',row(rescue,'读书笔记').getByRole('button',{name:'重装'}))
  assert.equal(await fact(rescue,'数据版本').textContent(),'1 → 2')
  await text(rescue,'#body','已保存的内容仍可导出。')
  await noConfirmation(rescue)
  await uniformDialog(rescue)
  await sizes(rescue,'developer-data-version',[1120,390])
  await dialogAction(rescue,'取消')
  assert.equal(stateFor(run,'dev.longe.reading').state,'removed')
  // The version that accepts the new range, with the same data version, reinstalls with the content.
  await pack(rescue,fixture('读书笔记-新范围',{ packageId:'dev.longe.reading',name:'读书笔记',version:'1.1.0',
    dependencies:[{ packageId:'dev.longe.notes',publisher:notes.fingerprint,versions:'>=2.0.0 <3.0.0' }] }),'重新安装「读书笔记」')
  await approve(rescue,'重新安装')
  assert.equal(await (await openNote(rescue,'读书笔记')).inputValue(),'读书笔记里的摘要')
  await library(rescue)
  assert.equal(stateFor(run,'dev.longe.reading').version,'1.1.0')
  assert.deepEqual(outside,[])
  assert.deepEqual(errors,[])
  const evidence = {pass:true,tests:1,chrome:browser.version(),defaultOff:true,keptOffBy:['取消','Esc','背景'],
    badges:['横栏','应用管理','设置页标题'],afterRestart:true,packedPreview:'本机开发者',replaced:replaced.generation-original.generation,
    refusals:['UNSUPPORTED_DECLARATION','OUTDATED_MANIFEST','INCOMPATIBLE','DEPENDENCY_UNMET','DATA_VERSION_CHANGED'],
    otherPublisherMarked:true,dependedOnBeforeConfirmation:['停用','卸载'],closedDisabled:2,
    reopenedStillDisabled:true,repairMarked:true,repairReason:'签名不受信',outOfRangeReinstalled:true,
    untested:['试验接口: 本机未登记任何试验接口（M4-25）','关闭时有待核对的应用'],externalRequests:outside.length}
  writeFileSync(join(report,'developer.json'),JSON.stringify(evidence,null,2)+'\n')
})
