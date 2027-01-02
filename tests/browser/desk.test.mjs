// Host S-49..S-53 and workbench S-85..S-88 (D-101). The desk, what is kept on it and the Agents beside it,
// on the real Host and the bundled workbench. The Agent programs are stand-ins on a private PATH: they
// answer locally, so no account is used and nothing leaves this computer.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { standIns } from '../../tools/lg/desk.mjs'
import { press } from './apps-harness.mjs'

const report = join(root,'artifacts/verification')
const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome','/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable','/usr/bin/chromium','/usr/bin/chromium-browser'].find(p => p && existsSync(p))
const bench = 'Agent 工作台', NOTES = 'dev.longe.notes', TASKS = 'dev.longe.tasks'
// A-97. A click on the outer document can be retried. A slow reply from an app that already acted cannot.
test('A-97 / retry a missed frame press exactly once, never a delayed acknowledgement',{timeout:60000},async t=>{
  const browser = await chromium.launch({executablePath:chrome,headless:true})
  t.after(()=>browser.close())
  const page = await browser.newPage()
  const origin = 'http://127.0.0.1:43217/'
  await page.route(origin,r=>r.fulfill({contentType:'text/html; charset=utf-8',body:'<iframe sandbox="allow-scripts" srcdoc="<button>0</button>"></iframe>'}))
  await page.goto(origin)
  const add = page.frameLocator('iframe').getByRole('button')
  await add.evaluate(el=>{ el.onclick=()=>{ el.textContent=String(Number(el.textContent)+1) } })
  let attempts=0
  const target={
    hover:opts=>add.hover(opts), evaluate:fn=>add.evaluate(fn),
    click:()=>++attempts===1 ? page.mouse.click(460,240) : add.click(),
    async evaluateHandle(fn){
      const handle=await add.evaluateHandle(fn)
      const read=handle.evaluate.bind(handle)
      handle.evaluate=async(...args)=>{
        const result=await read(...args)
        if(attempts===2)await page.waitForTimeout(950)
        return result
      }
      return handle
    }
  }
  await press(page,target)
  assert.equal(await add.innerText(),'1')
  assert.equal(attempts,2)
})

const button = (scope,name) => scope.getByRole('button',{ name,exact:true })
const modal = page => page.locator('#modal')
const band = page => page.locator('#deskband')
const app = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const tile = (page,name) => band(page).locator('.deskTile').filter({ has:page.locator('.deskOpen b').getByText(name,{ exact:true }) })
const crew = (page,name) => band(page).locator('.crewRow').filter({ has:page.locator('.crewOpen').getByText(name,{ exact:true }) })
const heading = (page,text) => page.locator('#heading').filter({ hasText:text }).waitFor()
const row = (page,name) => page.locator('#list article').filter({ has:page.getByRole('heading',{ name,exact:true }) })
const closed = page => modal(page).waitFor({ state:'hidden' })
const shot = (page,name) => page.screenshot({ path:join(report,'desk-'+name+'.png') })

async function start(t,size = { width:1440,height:900 }) {
  assert.ok(chrome,'A local Chrome installation is required')
  mkdirSync(report,{ recursive:true })
  const dir = mkdtempSync(join(tmpdir(),'longe-desk-')), ticket = join(dir,'ticket')
  const opener = join(dir,process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener,'#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener,0o700)
  // Always first on the PATH, so a real program with an account is never started here.
  standIns(dir)
  const env = { ...process.env,LONGE_DEV_HOME:join(dir,'home'),LONGE_DEV_PREBUILT:'1',LONGE_TEST_FILE:ticket,
    PATH:dir+':'+process.env.PATH,LONGE_TEST_MARK:'host-only',DESK_FAKE_API_KEY:'not-a-key' }
  function run(...args) {
    const proc = spawnSync(args[0],args.slice(1),{ cwd:root,env,encoding:'utf8',timeout:55000 })
    assert.equal(proc.status,0,'Local launcher failed: '+proc.stdout.slice(0,300))
    return JSON.parse(proc.stdout).result
  }
  const browser = await chromium.launch({ executablePath:chrome,headless:true,args:['--disable-background-networking'] })
  const context = await browser.newContext({ locale:'zh-CN',viewport:size,acceptDownloads:true })
  context.setDefaultTimeout(15000)
  const outside = [], errors = []
  let origin, running = false
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page',p => p.on('pageerror',e => errors.push(e.name+': '+e.message.slice(0,120))))
  const down = () => { if (running) run('bash','build/local.sh','down');running = false }
  async function launch() {
    origin = run('./desktop/Longe.command').origin
    running = true
    const url = readFileSync(ticket,'utf8')
    unlinkSync(ticket)
    const page = await context.newPage()
    if (process.platform === 'darwin') {
      const session = await context.newCDPSession(page), { windowId } = await session.send('Browser.getWindowForTarget')
      await session.send('Browser.setWindowBounds',{ windowId,bounds:{ width:size.width,height:size.height+140 } })
      await session.detach()
    }
    await page.goto(url)
    await page.locator('#layout:not([hidden])').waitFor()
    await app(page).locator('#input').waitFor()
    await band(page).waitFor()
    return page
  }
  t.after(async () => {
    try {
      if (!t.passed) for (const p of context.pages().slice(0,2)) await shot(p,'failure-'+t.name.slice(0,5).trim()).catch(() => {})
      await browser.close()
    } finally { down();rmSync(dir,{ recursive:true,force:true }) }
  })
  const file = name => join(dir,name)
  return { launch,run,down,errors,outside,dir,file,context,
    mode:(agent,text) => writeFileSync(file(agent+'.mode'),text),
    seen:(agent,what) => readFileSync(file(agent+'.'+what),'utf8'),
    starts:agent => existsSync(file(agent+'.starts')) ? readFileSync(file(agent+'.starts'),'utf8').trim().split('\n').length : 0,
    installed:id => run('./lg','api','state').applications.find(a => a.id === id)?.installation }
}
/** The Host's own answer, asked with this page's session, as the trusted surface would. */
const ask = (page,path,body) => page.evaluate(async ([path,body]) => {
  const reply = await fetch('/api/'+path,{ method:body ? 'POST' : 'GET',credentials:'omit',cache:'no-store',body:body && JSON.stringify(body),
    headers:{ 'Content-Type':'application/json','X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })
  const text = await reply.text()
  return { status:reply.status,value:text ? JSON.parse(text) : null }
},[path,body])
const problem = reply => [reply.status,reply.value.error?.code ?? reply.value.code]
const unfold = async (page,open) => {
  if (await band(page).getAttribute('data-open') === String(open)) return
  // Blank space on the line belongs to the one button that spans it. Some is always left before the palette.
  await page.locator('#deskToggle').click({ position:{ x:(await band(page).boundingBox()).width-80,y:24 } })
  await page.locator('#deskband[data-open='+open+']').waitFor()
}
// The browser keeps clicks away from an isolated page while its frame is still sliding in (A-34).
const settled = page => page.waitForFunction(() => {
  const pane = document.querySelector('#surface .appPane[data-slot="main"]:not([hidden])')
  return pane && !pane.getAnimations().length
})
const shelf = (page,name) => modal(page).locator('.shelfRow').filter({ has:page.locator('b').getByText(name,{ exact:true }) })
const adding = page => button(band(page),'添加应用').click().then(() => heading(page,'添加应用'))
async function install(page,name) {
  await unfold(page,true)
  await adding(page)
  await button(shelf(page,name),'装上').click()
  await heading(page,'安装「'+name+'」')
  await button(modal(page),'确认安装').click()
  await closed(page)
  await page.locator('#note').filter({ hasText:'「'+name+'」已安装' }).waitFor()
  if (await page.locator('#library').isVisible()) await home(page)
}
async function library(page) {
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
}
async function home(page) {
  await button(row(page,bench),'打开').click()
  await app(page).locator('#input').waitFor()
}
async function more(page,item,action) {
  await item.hover()
  await item.locator('.deskMore').click()
  if (action) await page.getByRole('menuitem',{ name:action,exact:true }).click()
}
async function settings(page,tab,act) {
  await page.locator('#openSettings').click()
  await page.locator('#settingsTab-'+tab).click()
  await act(page.locator('#settingsPage'))
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state:'hidden' })
}

test('S-49 S-50 S-52 / A-95..A-98 the desk opens things, folds to one line and changes nothing',{ timeout:240000 },async t => {
  const own = await start(t), { launch,down,installed,errors,outside } = own
  // R-44 / A-95. Hold only the second bundled application's real trial.
  // A quick trial must not race the assertion that the workbench opens first.
  let page, release
  const waiting = new Promise(resolve => { release = resolve })
  const skills = 'ai.longe.skills', shiye = 'ai.longe.shiye', calendar = 'ai.longe.calendar', whiteboard = 'ai.longe.whiteboard', ledger = 'ai.longe.ledger', github = 'ai.longe.github'
  await own.context.route('**/api/trial', async route => {
    const request = route.request()
    if (request.method() === 'POST' && new URL(request.url()).hostname === '127.0.0.1') {
      const manifest = request.postDataJSON()?.package?.manifest
      if (manifest && [skills,shiye,calendar,whiteboard,ledger,github].includes(JSON.parse(manifest).packageId)) await waiting
    }
    return route.fallback()
  })
  try {
    page = await launch()
    assert.equal(await band(page).getAttribute('data-open'),'true')
    assert.deepEqual(await band(page).locator('.crewOpen').allInnerTexts(),['Longe Agent'])
    assert.equal(await band(page).locator('.deskTiles .deskTile').count(),0)
  } finally { release() }
  await tile(page,'技能').waitFor()
  await tile(page,'笔记').waitFor()
  await tile(page,'日历').waitFor()
  await tile(page,'白板').waitFor()
  await tile(page,'账本').waitFor()
  await tile(page,'GitHub').waitFor()
  const bundledNames = own.run('./lg','api','state').applications.map(a => a.name).filter(name => ['技能','笔记','日历','白板','账本','GitHub'].includes(name))
  assert.deepEqual(await band(page).locator('.deskTiles .deskOpen b').allInnerTexts(),bundledNames)
  assert.equal(await band(page).locator('.deskTiles .deskOpen b svg.appMark').count(),6)
  assert.equal(installed(skills).state,'active')
  assert.equal(installed(shiye).state,'active')
  assert.equal(installed(calendar).state,'active')
  assert.equal(installed(whiteboard).state,'active')
  assert.equal(installed(ledger).state,'active')
  assert.equal(installed(github).state,'active')
  // A-98. The same window from the desk and from 应用管理.
  await adding(page)
  const offered = () => modal(page).locator('.shelfRow b').allInnerTexts()
  const fromDesk = await offered()
  assert.deepEqual(fromDesk,['随记','待办','Codex','Claude Code','pi'])
  await page.keyboard.press('Escape')
  await closed(page)
  await library(page)
  // The full list is already there, so the desk steps aside, and comes back.
  assert.equal(await band(page).isVisible(),false)
  await page.locator('#add').click()
  await heading(page,'添加应用')
  assert.deepEqual(await offered(),fromDesk)
  // Turned down at the preview, nothing is written.
  await button(shelf(page,'随记'),'装上').click()
  await heading(page,'安装「随记」')
  await button(modal(page),'取消').click()
  await closed(page)
  assert.equal(installed(NOTES),undefined)
  await home(page)
  assert.equal(await band(page).isVisible(),true)
  for (const name of ['随记','待办','Codex','Claude Code']) await install(page,name)

  // A-95. One tile each. Every Agent shares one card, narrower than a tile.
  await tile(page,'待办').waitFor()
  // R-46. In the same order as 应用管理.
  const listed = own.run('./lg','api','state').applications.map(a => a.name).filter(name => ['技能','笔记','日历','白板','账本','GitHub','随记','待办'].includes(name))
  assert.equal(listed.length,8)
  assert.deepEqual(await band(page).locator('.deskTiles .deskOpen b').allInnerTexts(),listed)
  assert.deepEqual(await band(page).locator('.crewOpen').allInnerTexts(),['Longe Agent','Codex','Claude Code'])
  const width = async item => (await item.boundingBox()).width
  assert.ok(await width(band(page).locator('.deskCrew')) < await width(tile(page,'随记')))
  await tile(page,'随记').locator('.deskOpen').click()
  // The page above is opaque, so the hills fade out under it.
  await page.locator('#deskband[data-mist=true]').waitFor()
  await settled(page)
  await app(page).getByText('已打开',{ exact:true }).waitFor()
  await app(page).getByLabel('正文').fill('周五之前交稿')
  await press(page,app(page).locator('#save'))
  await app(page).getByText('已保存',{ exact:true }).waitFor()
  await tile(page,'随记').getByText('周五之前交稿',{ exact:true }).waitFor()
  await shot(page,'open-1440')

  // Only looking, folding, opening and unfolding. Installations, receipts, generations and content stay as they were.
  const before = [installed(skills),installed(NOTES),installed(TASKS)]
  await unfold(page,false)
  // One line once it has settled.
  await page.waitForFunction(() => document.getElementById('deskband').getBoundingClientRect().height === 48)
  await shot(page,'line-1440')
  const names = band(page).locator('.deskNames')
  await button(names,'打开待办').click()
  await app(page).getByText('已打开',{ exact:true }).waitFor()
  await page.locator('#surface iframe[title="待办"]').waitFor()
  // D-124. The folded desk includes the workbench, and both forms mark its current slot.
  const lead = names.locator('.deskAgent.lead')
  await lead.click({button:'right'})
  await page.getByRole('menuitem',{name:'并排打开',exact:true}).click()
  await page.locator('#sideTitle').filter({hasText:bench}).waitFor()
  assert.match(await lead.getAttribute('aria-label'),/在并排栏/)
  await unfold(page,true)
  const agent = crew(page,'Longe Agent').locator('.crewOpen')
  assert.equal(await agent.locator('use[href="#i-beside"]').count(),1)
  await agent.click()
  assert.equal(await page.evaluate(()=>document.activeElement.id),'sideTitle')
  await page.locator('#hideSide').click()
  assert.equal(await tile(page,'待办').locator('.deskOpen').getAttribute('aria-current'),'page')
  // A-96. The menu opens, sets beside and takes apart. The rest is in 应用管理.
  await more(page,tile(page,'随记'))
  assert.deepEqual((await page.getByRole('menuitem').allInnerTexts()).map(x => x.trim()),['打开','并排打开','拆开看看','管理…'])
  await page.getByRole('menuitem',{ name:'并排打开',exact:true }).click()
  // Beside the new session only the page beside it is opaque. The hills run on under it, and it stays on top of them.
  await crew(page,'Longe Agent').locator('.crewOpen').click()
  await app(page).locator('#input').waitFor()
  await page.locator('#deskband[data-mist=right]').waitFor()
  const across = await page.evaluate(() => {
    const at = id => document.querySelector(id).getBoundingClientRect(), side = at('.appPane[data-slot=side]')
    return [Math.round(at('#horizon').right-at('#deskband').right),
      document.elementFromPoint(side.left+side.width/2,side.top+side.height/2).closest('.appPane')?.dataset.slot,
      Number(getComputedStyle(document.querySelector('.appPane[data-slot=side]')).zIndex) > 0]
  })
  assert.deepEqual(across,[0,'side',true])
  // Dragging #sideGrip updates --mist in lockstep with the resized side panel (D-124 starts near 1:1,
  // leaving main at 600px, so drag right to narrow side while keeping the D-37 landscape threshold).
  const grip = await page.locator('#sideGrip').boundingBox()
  await page.mouse.move(grip.x+grip.width/2,grip.y+100)
  await page.mouse.down()
  await page.mouse.move(grip.x+100,grip.y+100,{ steps:5 })
  await page.mouse.up()
  await page.waitForFunction(() => {
    const s = document.getElementById('sideHead').getBoundingClientRect(), d = document.getElementById('deskband').getBoundingClientRect()
    return Math.abs(parseFloat(document.getElementById('deskband').style.getPropertyValue('--mist')) - (d.right - s.left)) <= 2
  })
  await shot(page,'side-1440')
  await page.locator('#hideSide').click()
  // Opening the project right panel (#projectPanel) must keep #horizon full-width and mist over the panel seam.
  await page.locator('#openProjectPanel').click()
  await page.locator('#layout.hasProjectPanel').waitFor()
  await page.locator('#deskband[data-mist=right]').waitFor()
  await page.waitForFunction(() => {
    const h = document.getElementById('horizon').getBoundingClientRect(), d = document.getElementById('deskband').getBoundingClientRect()
    const p = document.getElementById('projectPanel').getBoundingClientRect()
    return Math.round(h.right - d.right) === 0 &&
      Math.abs(parseFloat(document.getElementById('deskband').style.getPropertyValue('--mist')) - p.width) <= 2
  })
  await page.locator('#projectPanel button[aria-label*="收起"], #projectPanel button[title*="收起"], #projectPanel button[aria-label*="关闭"]').first().click()
  await page.locator('#deskband[data-mist=false]').waitFor()
  await unfold(page,false)
  assert.deepEqual([installed(skills),installed(NOTES),installed(TASKS)],before)

  // A-96. Stopped, and in need of repair after a restart. Both still show, say so, and only lead to their detail.
  await library(page)
  await button(row(page,'随记'),'管理随记').click()
  await button(modal(page),'停用').click()
  await button(modal(page),'确认停用').click()
  await closed(page)
  const keyOf = id => own.run('./lg','api','state').applications.find(a => a.id === id).key
  const registry = join(own.dir,'home/applications',keyOf(TASKS),'registry.json'), other = join(own.dir,'home/applications',keyOf(NOTES),'registry.json')
  await page.close()
  down()
  const record = JSON.parse(readFileSync(registry)), { signature } = JSON.parse(readFileSync(other)).active
  record.active.signature = signature
  if (record.recovery) record.recovery.signature = signature
  writeFileSync(registry,JSON.stringify(record))
  page = await launch()
  // A-95. It is still folded, as it was left.
  assert.equal(await band(page).getAttribute('data-open'),'false')
  await unfold(page,true)
  await tile(page,'随记').getByText('已停用',{ exact:true }).waitFor()
  await tile(page,'待办').getByText('需要修一下',{ exact:true }).waitFor()
  const stopped = [installed(NOTES),installed(TASKS)]
  for (const name of ['随记','待办']) {
    await tile(page,name).locator('.deskOpen').click()
    await heading(page,name)
    await page.keyboard.press('Escape')
    await closed(page)
  }
  assert.deepEqual([installed(NOTES),installed(TASKS)],stopped)
  assert.deepEqual(stopped.map(s => s.state),['disabled','repair'])
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// Everything readable on the desk: inside it, apart from its neighbours, and against what is painted behind it.
// D-123. The desk has no ground of its own, so what is behind the words is taken from the screen with the words hidden.
async function readable(page) {
  const hide = await page.addStyleTag({ content:'#deskband * { color:transparent !important;transition:none !important }' })
  const screen = await page.screenshot({ clip:await band(page).boundingBox() })
  await hide.evaluate(el => el.remove())
  await band(page).evaluate(desk => desk.getAnimations({ subtree:true }).forEach(a => a instanceof CSSTransition && a.finish()))
  return band(page).evaluate(async (desk,png) => {
    const bad = [], frame = desk.getBoundingClientRect(), bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob(png),c => c.charCodeAt(0))],{ type:'image/png' }))
    const g = new OffscreenCanvas(bitmap.width,bitmap.height).getContext('2d'), ratio = bitmap.width/frame.width
    g.drawImage(bitmap,0,0)
    const colour = text => { const n = text.match(/[\d.]+/g).map(Number);return text.startsWith('color(') ? [...n.slice(-4,-1).map(x => x*255),n.at(-1)] : [...n.slice(0,3),n[3] ?? 1] }
    const over = (top,under) => under.map((x,i) => top[i]*top[3]+x*(1-top[3]))
    const light = c => { const [r,g2,b] = c.map(x => (x /= 255) <= .04045 ? x/12.92 : ((x+.055)/1.055)**2.4);return .2126*r+.7152*g2+.0722*b }
    const contrast = (a,b) => { const [x,y] = [light(a),light(b)].sort((p,q) => q-p);return (x+.05)/(y+.05) }
    const seen = el => el.checkVisibility({ opacityProperty:true,visibilityProperty:true })
    const texts = [...desk.querySelectorAll('span,b,small,p,i')].filter(el => seen(el) && [...el.childNodes].some(n => n.nodeType === 3 && n.data.trim()))
    const placed = []
    for (const el of texts) {
      const range = document.createRange()
      range.selectNodeContents(el)
      let r = range.getBoundingClientRect()
      // A list that scrolls sideways may be cut at its own edge, never over something else.
      for (let at = el;at !== desk;at = at.parentElement) {
        if (!at.matches('.deskTiles,.deskNames,.deskCrew,.deskPeek,.truncate')) continue
        const clip = at.getBoundingClientRect()
        r = new DOMRect(Math.max(r.x,clip.x),Math.max(r.y,clip.y),Math.min(r.right,clip.right)-Math.max(r.x,clip.x),Math.min(r.bottom,clip.bottom)-Math.max(r.y,clip.y))
      }
      if (r.width < 2 || r.height < 4 || r.bottom > frame.bottom+1 && desk.dataset.open === 'false') continue
      const label = el.textContent.trim().slice(0,12)
      if (r.left < frame.left-1 || r.right > frame.right+1 || r.bottom > frame.bottom+1) bad.push('outside '+label)
      for (const [name,b,owner] of placed) if (!owner.contains(el) && Math.min(r.right,b.right)-Math.max(r.left,b.left) > 1 && Math.min(r.bottom,b.bottom)-Math.max(r.top,b.top) > 3) bad.push('overlap '+label+' / '+name)
      placed.push([label,r,el])
      const { data } = g.getImageData((r.x-frame.x)*ratio,(r.y-frame.y)*ratio,Math.max(1,r.width*ratio),Math.max(1,r.height*ratio)), under = [0,0,0]
      for (let i = 0;i < data.length;i += 4) for (let k = 0;k < 3;k++) under[k] += data[i+k]/(data.length/4)
      const c = contrast(over(colour(getComputedStyle(el).color),under),under)
      if (c < 4.5) bad.push('faint '+label+' '+c.toFixed(1))
    }
    if (desk.scrollWidth > desk.clientWidth+1) bad.push('desk too wide')
    if (document.documentElement.scrollWidth > innerWidth) bad.push('page too wide')
    return bad
  },screen.toString('base64'))
}

test('S-52 / A-97 focus survives folding and resizing the desk style picker',async t => {
  const { launch } = await start(t)
  const page = await launch()
  await tile(page,'笔记').waitFor()
  await install(page,'随记')
  await install(page,'待办')
  await band(page).locator('.crewOpen').first().focus()
  await page.setViewportSize({ width:1024,height:720 })
  await page.locator('#deskToggle:focus[aria-expanded=false]').waitFor()
  const names = band(page).locator('.deskName:visible')
  await names.last().focus()
  await page.setViewportSize({ width:320,height:720 })
  await page.locator('#deskToggle:focus').waitFor()

  await page.setViewportSize({ width:1024,height:720 })
  await page.locator('#deskPlace').press('Enter')
  const selected = page.locator('#deskStyles [role=radio]:focus[aria-checked=true]')
  assert.equal(await selected.getAttribute('data-desk-style'),'shore')
  assert.equal(await page.locator('#deskStyles [role=radio]').evaluateAll(items => items.filter(b => b.tabIndex === 0).length),1)
  await page.keyboard.press('ArrowUp')
  await page.locator('#deskband[data-style=glaze]').waitFor()
  assert.equal(await selected.getAttribute('tabindex'),'0')
  await page.setViewportSize({ width:320,height:300 })
  await page.waitForFunction(() => {
    const box = document.activeElement.getBoundingClientRect()
    return document.activeElement.dataset.deskStyle === 'glaze' &&
      box.left >= 0 && box.right <= innerWidth && box.top >= 0 && box.bottom <= innerHeight - 12
  })
  await shot(page,'keyboard')
  await page.keyboard.press('Escape')
  await page.locator('#deskPlace:focus').waitFor()
})

test('S-52 / A-97 desk style popover dismisses on outside clicks including app iframes and trigger toggle',async t => {
  const { launch,errors,outside } = await start(t)
  const page = await launch()
  await tile(page,'笔记').waitFor()
  const panel = page.locator('#deskStyles')
  const waitClosed = () => page.locator('#deskStyles:popover-open').waitFor({ state:'hidden' })
  const settledBand = () => page.waitForFunction(() =>
    !document.getElementById('deskband').getAnimations({ subtree:true }).some(a => a.playState === 'running' && a.effect.getTiming().iterations === 1))
  const openAndSwitch = async toStyle => {
    await page.locator('#deskPlace').click()
    await page.locator('#deskStyles:popover-open').waitFor()
    await page.locator('#deskStyles [data-desk-style='+toStyle+']').click()
    await page.locator('#deskband[data-style='+toStyle+']').waitFor()
    await settledBand()
  }
  const gapToPlace = () => page.evaluate(() => {
    const p = document.getElementById('deskStyles').getBoundingClientRect()
    const b = document.getElementById('deskPlace').getBoundingClientRect()
    return { panelBottom:p.bottom, placeTop:b.top, gap:b.top - p.bottom }
  })

  // 1. Switch shore -> glaze: popover follows desk height, ignores untrusted iframe pointerdown, and closes on real iframe whitespace click.
  await openAndSwitch('glaze')
  const afterGlaze = await gapToPlace()
  assert.ok(afterGlaze.gap >= 4 && afterGlaze.gap <= 24,'Popover should stay anchored above #deskPlace after shrinking to glaze: '+JSON.stringify(afterGlaze))
  await shot(page,'style-popover-glaze')
  await app(page).locator('body').evaluate(() => {
    window.dispatchEvent(new PointerEvent('pointerdown',{ bubbles:true,composed:true }))
  })
  await page.waitForTimeout(100)
  assert.equal(await panel.evaluate(el => el.matches(':popover-open')),true,'Untrusted synthetic pointerdown inside iframe must not dismiss Host popover')
  const mainFrame = await page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe').boundingBox()
  await page.mouse.click(mainFrame.x + 120,mainFrame.y + 120)
  await waitClosed()
  assert.equal(await page.locator('#deskPlace').getAttribute('aria-expanded'),'false')
  assert.notEqual(await page.evaluate(() => document.activeElement?.id),'deskPlace','Clicking app iframe must not steal focus back to #deskPlace')

  // 2. Switch glaze -> shore: popover rises above #deskPlace without overlapping it, and clicking workbench #input closes popover while keeping focus in #input.
  await openAndSwitch('shore')
  const afterShore = await gapToPlace()
  assert.ok(afterShore.gap >= 4 && afterShore.gap <= 24,'Popover must not overlap #deskPlace after expanding to shore: '+JSON.stringify(afterShore))
  await shot(page,'style-popover-shore')
  await app(page).locator('#input').click()
  await waitClosed()
  await page.keyboard.type('关掉弹窗后直接输入')
  assert.equal(await app(page).locator('#input').inputValue(),'关掉弹窗后直接输入')

  // 3. Clicking #deskPlace again closes the popover instead of immediately reopening it; a follow-up click opens it again.
  await openAndSwitch('glaze')
  await page.locator('#deskPlace').click()
  await waitClosed()
  assert.equal(await page.locator('#deskPlace').getAttribute('aria-expanded'),'false')
  await page.locator('#deskPlace').click()
  await page.locator('#deskStyles:popover-open').waitFor()

  // 4. Clicking outside in Host whitespace (#rail, #workbar, #deskTop) closes popover without forcing focus back to #deskPlace.
  const rail = await page.locator('#rail').boundingBox()
  await page.mouse.click(rail.x + 20,rail.y + 220)
  await waitClosed()
  assert.notEqual(await page.evaluate(() => document.activeElement?.id),'deskPlace')

  // 5. Clicking inside a side-pane iframe also dismisses #deskStyles.
  await more(page,tile(page,'笔记'),'并排打开')
  const sideFrameLocator = page.locator('.appPane[data-slot="side"]:not([hidden]) iframe')
  await sideFrameLocator.waitFor()
  await openAndSwitch('shore')
  const sideBox = await sideFrameLocator.boundingBox()
  await page.mouse.click(sideBox.x + 80,sideBox.y + 80)
  await waitClosed()

  // 6. A manual command menu (.uiPopup) opened from the desk also dismisses when clicking inside the main iframe.
  await tile(page,'笔记').hover()
  await tile(page,'笔记').locator('.deskMore').click()
  await page.locator('.uiPopup:popover-open').waitFor()
  await page.mouse.click(mainFrame.x + 120,mainFrame.y + 120)
  await page.locator('.uiPopup:popover-open').waitFor({ state:'detached' })

  // 7. Escape still closes #deskStyles and restores focus to #deskPlace (A-97).
  await page.locator('#deskPlace').click()
  await page.locator('#deskStyles:popover-open').waitFor()
  await page.keyboard.press('Escape')
  await waitClosed()
  await page.locator('#deskPlace:focus').waitFor()
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-52 / A-97 both desk styles stay readable by day and night at every width',{ timeout:240000 },async t => {
  const { launch,errors,outside } = await start(t)
  const page = await launch()
  for (const name of ['随记','待办','Codex','Claude Code']) await install(page,name)
  await page.locator('#deskPlace').click()
  const styles = await page.locator('#deskStyles [data-desk-style]').evaluateAll(all => all.map(x => x.dataset.deskStyle))
  assert.deepEqual(styles,['shore','glaze'])
  await page.keyboard.press('Escape')
  await settings(page,'appearance',at => at.locator('#themeDark').click())
  // D-123. The owner changes the style in settings; the desk follows at once.
  for (const to of ['glaze','shore']) {
    await settings(page,'appearance',async at => {
      await at.locator('[data-desk-style='+to+']').click()
      await at.locator('[data-desk-style='+to+'][aria-checked=true]').waitFor()
      await shot(page,'settings-'+to)
    })
    await page.locator('#deskband[data-style='+to+']').waitFor()
  }
  await page.locator('#deskPlace').click()
  const popBg = await page.locator('#deskStyles').evaluate(el => getComputedStyle(el).backgroundColor)
  assert.notEqual(popBg,'rgb(255, 255, 255)','Dark mode #deskStyles popover must not render white')
  await page.keyboard.press('Escape')
  // The card of Agents must not truncate a name at 1440px.
  await page.locator('#deskPlace').click()
  await page.locator('#deskStyles [data-desk-style=glaze]').click()
  await page.locator('#deskband[data-style=glaze]').waitFor()
  await page.keyboard.press('Escape')
  const crewOverflow = await band(page).locator('.crewRow.lead .crewOpen .truncate').evaluate(el => el.scrollWidth - el.clientWidth)
  assert.ok(crewOverflow <= 1,'Longe Agent should not truncate in glaze at 1440px, overflow=' + crewOverflow)
  // Shelf app follows Longe dark theme (not OS color scheme), and numeric text is never shown as empty.
  await tile(page,'随记').locator('.deskOpen').click()
  // D-18, R-46. Distinguish opening, the user's draft, the app's save receipt,
  // and the Host preview. A visible textarea alone is not a completed read.
  const notes = app(page), body = notes.getByLabel('正文',{ exact:true })
  const status = notes.getByRole('status')
  await status.filter({ hasText:'已打开' }).waitFor()
  assert.equal(await notes.locator(':root').evaluate(el => el.dataset.theme),'dark')
  await body.fill('13800138000')
  await status.filter({ hasText:'有修改未保存' }).waitFor()
  const save = button(notes,'保存')
  // A press the frame never got, a missing write and a lost receipt are separate failures.
  const [receipt]=await Promise.all([
    page.waitForResponse(r=>new URL(r.url()).pathname==='/api/call' &&
      r.request().postDataJSON()?.operation==='data.write'),
    press(page,save)
  ])
  assert.equal(receipt.status(),200,'Host declined the note save')
  await status.filter({ hasText:/^已保存$/ }).waitFor()
  assert.equal(await body.inputValue(),'13800138000')
  await tile(page,'随记').getByText('13800138000',{ exact:true }).waitFor()
  // Read from a new document so an unsaved draft cannot satisfy the check.
  await page.reload()
  await app(page).locator('#input').waitFor()
  await tile(page,'随记').getByText('13800138000',{ exact:true }).waitFor()
  await tile(page,'随记').locator('.deskOpen').click()
  await status.filter({ hasText:'已打开' }).waitFor()
  assert.equal(await notes.locator(':root').evaluate(el => el.dataset.theme),'dark')
  assert.equal(await body.inputValue(),'13800138000')
  // Switch back to workbench before the full theme loop.
  await band(page).locator('.crewRow.lead .crewOpen').click()
  const found = []
  for (const theme of ['light','dark']) {
    await page.setViewportSize({ width:1440,height:900 })
    await settings(page,'appearance',at => at.locator(theme === 'dark' ? '#themeDark' : '#themeLight').click())
    for (const [width,height] of [[1440,900],[1024,860],[702,860],[390,844]]) {
      await page.setViewportSize({ width,height })
      for (const style of styles) {
        await page.locator('#deskPlace').click()
        await page.locator('#deskStyles [data-desk-style='+style+']').click()
        await page.locator('#deskband[data-style='+style+']').waitFor()
        await page.keyboard.press('Escape')
        await page.mouse.move(0,0)
        for (const open of height >= 840 && width >= 480 ? [true,false] : [false]) {
          await unfold(page,open)
          await page.waitForFunction(() => !document.getElementById('deskband').getAnimations({ subtree:true }).some(a => a.playState === 'running' && a.effect.getTiming().iterations === 1))
          found.push(...(await readable(page)).map(x => [style,theme,width,open ? 'open' : 'line',x].join(' ')))
          if (width === 1440 || width === 390) await shot(page,[style,theme,width,open ? 'open' : 'line'].join('-'))
        }
      }
    }
    // What does not fit on the line is counted, never cut in half.
    await page.setViewportSize({ width:320,height:844 })
    await band(page).locator('.deskLeft').filter({ hasText:/^还有 \d+ 款$/ }).waitFor()
    found.push(...(await readable(page)).map(x => ['320',theme,x].join(' ')))
    await shot(page,'line-'+theme+'-320')
  }
  assert.deepEqual(found,[])
  // Another window shows the same choice. An older one cannot put its own back, and a made-up one is refused.
  const { value:now } = await ask(page,'preferences')
  assert.equal(now.deskStyle,'glaze')
  const second = await launch()
  assert.equal(await band(second).getAttribute('data-style'),'glaze')
  assert.notEqual((await ask(page,'preferences',{ revision:now.revision-1,deskStyle:'shore' })).status,200)
  assert.notEqual((await ask(page,'preferences',{ revision:now.revision,deskStyle:'lacquer' })).status,200)
  assert.deepEqual((await ask(page,'preferences')).value,now)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-50 S-51 / A-98 A-99 taking an application apart, changing it and putting it back',{ timeout:240000 },async t => {
  const { launch,run,dir,installed,errors,outside } = await start(t)
  const page = await launch(), source = readFileSync(join(root,'web/shelf/tasks/tasks.html'),'utf8')
  const offer = async (name,does) => {
    await unfold(page,true)
    await adding(page)
    await does(shelf(page,name))
  }
  // A-98. An older copy is installed from a file. The shelf then offers 更新, through the upgrade preview.
  const older = join(dir,'older'), meta = join(older,'longe-plugin.json')
  cpSync(join(root,'web/shelf/tasks'),older,{ recursive:true })
  writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta)),version:'0.9.0' }))
  const { file } = run('./lg','pack',older,join(dir,'older.longe'),'--write')
  await adding(page)
  const choosing = page.waitForEvent('filechooser')
  await button(modal(page),'从文件添加').click()
  await (await choosing).setFiles(file)
  await heading(page,'安装「待办」')
  await button(modal(page),'确认安装').click()
  await closed(page)
  if (await page.locator('#library').isVisible()) await home(page)
  // The bundled applications are still arriving, and each has the list read again. One read half way says 已停用, and the
  // tile then opens the details. Inside, Enter does nothing until the application has read its own list.
  await tile(page,'待办').getByText('还是空的',{ exact:true }).waitFor()
  await tile(page,'待办').locator('.deskOpen').click()
  await settled(page)
  await app(page).getByText('已打开',{ exact:true }).waitFor()
  await app(page).getByLabel('新待办').fill('给客户回电话')
  await app(page).getByLabel('新待办').press('Enter')
  await app(page).getByText('已保存',{ exact:true }).waitFor()
  await offer('待办',item => button(item,'更新').click())
  await heading(page,'升级「待办」')
  await button(modal(page),'取消').click()
  await closed(page)
  assert.equal(installed(TASKS).version,'0.9.0')
  await offer('待办',item => button(item,'更新').click())
  await heading(page,'升级「待办」')
  await button(modal(page),'确认升级').click()
  await closed(page)
  assert.equal(installed(TASKS).version,'1.0.0')

  // A-99. The source is the package's own, byte for byte, with nothing the application has stored.
  const apart = async () => {
    await unfold(page,true)
    await more(page,tile(page,'待办'),'拆开看看')
    await heading(page,'拆开「待办」')
  }
  const text = modal(page).locator('textarea')
  await apart()
  assert.equal(await text.inputValue(),source)
  assert.ok(!(await modal(page).innerText()).includes('给客户回电话'))
  await modal(page).locator('summary').click()
  assert.deepEqual(JSON.parse(await modal(page).locator('pre').innerText()),JSON.parse(readFileSync(join(root,'web/shelf/tasks/longe-plugin.json'))))
  await page.setViewportSize({ width:390,height:844 })
  assert.ok(await modal(page).evaluate(m => m.scrollWidth <= m.clientWidth+1 && m.getBoundingClientRect().right <= innerWidth))
  await shot(page,'apart-390')
  await page.setViewportSize({ width:1440,height:900 })
  await shot(page,'apart-1440')
  // One line changed. Turned down at the preview, the running version stays.
  const mine = source.replace('尚未添加','还没添加')
  assert.notEqual(mine,source)
  const before = installed(TASKS)
  const change = async words => {
    await text.fill(words)
    await button(modal(page),'装上改过的').click()
    await heading(page,'升级「待办」')
  }
  await change(mine)
  for (const version of ['1.0.0','1.0.1']) assert.ok((await modal(page).innerText()).includes(version),version)
  await button(modal(page),'取消').click()
  await closed(page)
  assert.deepEqual(installed(TASKS),before)
  await apart()
  await change(mine)
  await button(modal(page),'确认升级').click()
  await closed(page)
  const after = installed(TASKS)
  assert.deepEqual([after.version,after.generation],['1.0.1',before.generation+1])
  await unfold(page,true)
  await tile(page,'待办').locator('.deskOpen').click()
  await app(page).getByRole('checkbox',{ name:'完成 给客户回电话' }).waitFor()
  // The owner's own version is newer, so the shelf does not offer to put the old one back.
  await offer('待办',item => item.getByText('已装上',{ exact:true }).waitFor())
  await page.keyboard.press('Escape')
  await closed(page)
  // One that cannot start never replaces the running version.
  await apart()
  await change(mine.replace('<script>','<script>\nthrow new Error("fails before it is ready")\n'))
  await button(modal(page),'确认升级').click()
  await page.locator('#note').filter({ hasText:'未就绪' }).waitFor({ timeout:40000 })
  assert.deepEqual([installed(TASKS).version,installed(TASKS).state,installed(TASKS).generation],['1.0.1','active',after.generation])
  if (await modal(page).isVisible()) await page.keyboard.press('Escape')
  await closed(page)

  // The bundled workbench can be looked at, never changed here.
  const { value:state } = await ask(page,'state'), key = state.home.key
  const workbench = await ask(page,'source/'+key)
  assert.deepEqual([workbench.status,workbench.value.own],[200,false])
  assert.deepEqual(problem(await ask(page,'source/'+key,{ text:'<p>改</p>',name:bench,version:workbench.value.version })),[403,'DENIED'])

  // R-48, R-49. The shelf and editor remain usable. Cancelling the first local installation
  // must leave the other applications and the running version unchanged.
  await offer('随记', async item => assert.equal(await button(item,'装上').isEnabled(),true))
  assert.equal(await button(modal(page),'从文件夹打包').isEnabled(),true)
  await shot(page,'shelf-ready')
  await button(shelf(page,'随记'),'装上').click()
  await heading(page,'安装「随记」')
  await modal(page).getByText('这份是在这台电脑上打包的，没有别人核过里面的内容。',{ exact:true }).waitFor()
  await button(modal(page),'取消').click()
  await closed(page)
  assert.deepEqual((await ask(page,'state')).value.applications.map(a => a.key),state.applications.map(a => a.key))
  await apart()
  assert.equal(await text.inputValue(),mine)
  assert.equal(await text.isEditable(),true)
  assert.equal(await button(modal(page),'装上改过的').isEnabled(),true)
  assert.ok((await modal(page).innerText()).includes('清单没有声明联网目的地。'))

  // A-99, R-22, R-48. Keep this editor open while a second window replaces the very same version.
  const draft = mine.replace('还没添加','先留着这次修改')
  await text.fill(draft)
  const second = await launch()
  writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta)),version:after.version }))
  const rebuilt = run('./lg','pack',older,join(dir,'rebuilt.longe'),'--write')
  await unfold(second,true)
  await adding(second)
  const picker = second.waitForEvent('filechooser')
  await button(modal(second),'从文件添加').click()
  await (await picker).setFiles(rebuilt.file)
  await heading(second,'重装同一版本「待办」')
  await button(modal(second),'确认重装同一版本').click()
  await closed(second)
  const replaced = installed(TASKS)
  assert.deepEqual([replaced.version,replaced.generation],[after.version,after.generation+1])
  await button(modal(page),'装上改过的').click()
  const warning = modal(page).getByRole('alert').filter({ hasText:'请先复制你的修改' })
  await warning.waitFor()
  assert.ok(await warning.evaluate(el => el.getBoundingClientRect().bottom <= el.parentElement.getBoundingClientRect().bottom + 1))
  assert.equal(await text.inputValue(),draft)
  assert.equal(await button(modal(page),'装上改过的').isDisabled(),true)
  assert.deepEqual(installed(TASKS),replaced)
  await shot(page,'apart-stale')
  await button(modal(page),'合上').click()
  await apart()
  assert.equal(await text.inputValue(),source)
  await change(draft)
  await button(modal(page),'取消').click()
  await closed(page)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

// The workbench end of it. Each helper works on what the owner sees.
const label = page => app(page).locator('#agentLabel')
const hint = page => band(page).locator('.deskHint')
const answers = page => app(page).locator('#record [data-kind=answer]')
async function say(page,text) {
  const had = await answers(page).count()
  await app(page).locator('#input').fill(text)
  await app(page).locator('#send:enabled').click()
  await answers(page).nth(had).waitFor()
}
async function newWith(page,name) {
  await unfold(page,true)
  // Just installed it can still say 已停用, and would only open its details.
  await button(band(page),'和 '+name+' 开一段新会话').click()
  await opened(page,name)
}
// The new conversation is the empty one. Words typed before it opens stay with the one that was open.
const opened = async (page,name) => {
  await app(page).locator('#record:not(:has([data-kind=accepted]))').waitFor({ state:'attached' })
  await label(page).filter({ hasText:name }).waitFor()
}
async function switchTo(page,name) {
  await app(page).locator('#agent').click()
  await app(page).locator('#menu').getByRole('menuitem').filter({ hasText:name }).first().click()
}
const sheet = page => page.locator('dialog.ownerSheet[open]')

test('S-53 / A-100 a thing done three times is offered once, on this computer only',{ timeout:240000 },async t => {
  const { launch,down,errors,outside } = await start(t)
  let page = await launch()
  await install(page,'Codex')
  const rail = page => page.locator('#projects')
  for (const day of ['12月10日','12月17日']) {
    await newWith(page,'Codex')
    await say(page,'写周报，'+day)
  }
  await rail(page).getByText('写周报，12月17日').waitFor()
  assert.equal(await hint(page).count(),0)
  await newWith(page,'Codex')
  await say(page,'写周报，12月24日')
  await hint(page).filter({ hasText:'「写周报」做过 3 次' }).waitFor()
  assert.equal(await hint(page).count(),1)
  await shot(page,'hint')
  const manage = async (name,action) => {
    const line = rail(page).locator('.sessionRow').filter({ hasText:name })
    await line.hover()
    await line.getByRole('button',{ name:/^管理会话/ }).click()
    await page.locator('#projectMenu').getByRole('menuitem',{ name:action,exact:true }).click()
  }
  // Put away, one of them no longer counts.
  await manage('写周报，12月10日','归档')
  await hint(page).waitFor({ state:'detached' })
  await newWith(page,'Codex')
  await say(page,'写周报，12月31日')
  // The offer opens a new conversation with a draft. Nothing is sent.
  await hint(page).locator('.deskHintGo').click()
  await page.waitForFunction(() => true)
  const input = app(page).locator('#input')
  await input.evaluate(async el => { for (let i = 0;i < 100 && !el.value.includes('写周报');i++) await new Promise(r => setTimeout(r,50)) })
  assert.equal(await input.inputValue(),'把「写周报」这件事做成一款 Longe 应用，下次我直接打开用：')
  assert.equal(await app(page).locator('#record [data-kind=accepted]').count(),0)
  // Switched off in Settings, nothing is offered. On again, it is.
  const reminders = at => at.getByRole('switch',{ name:'常做的事，提醒我留下来',exact:true }).click()
  await settings(page,'appearance',reminders)
  await hint(page).waitFor({ state:'detached' })
  await settings(page,'appearance',reminders)
  await hint(page).waitFor()
  // Turned down, it stays away after a restart, which opens another port. The Host keeps a mark, not the words.
  await button(hint(page),'不用提了').click()
  await hint(page).waitFor({ state:'detached' })
  await page.waitForFunction(async () => (await (await fetch('/api/preferences',{ credentials:'omit',
    headers:{ 'X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })).json()).deskPassed?.length === 1)
  const { value:saved } = await ask(page,'preferences')
  assert.match(saved.deskPassed[0],/^[0-9a-f]{14}$/)
  assert.ok(!JSON.stringify(saved).includes('周报'))
  // R-50. 2-char date-bearing titles ("周报 12月10日") normalize cleanly and do not collide with "日报".
  for (const day of ['12月10日','12月17日','12月24日']) {
    await newWith(page,'Codex')
    await say(page,'周报 '+day)
  }
  await hint(page).filter({ hasText:'「周报」做过 3 次' }).waitFor()
  await button(hint(page),'不用提了').click()
  await hint(page).waitFor({ state:'detached' })
  await page.waitForFunction(async () => (await (await fetch('/api/preferences',{ credentials:'omit',
    headers:{ 'X-Longe-Client':'ui',Authorization:'Bearer '+sessionStorage.getItem('longe:session') } })).json()).deskPassed?.length === 2)
  await page.close()
  down()
  page = await launch()
  await rail(page).getByText('写周报，12月31日').waitFor()
  await unfold(page,true)
  assert.equal(await hint(page).count(),0)
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-49 / A-186 the desk counts conversations, never calls an Agent busy, and lists which ones',{ timeout:240000 },async t => {
  const { launch,mode,errors,outside } = await start(t)
  const page = await launch(), desk = app(page), work = () => crew(page,'Codex').locator('.deskTally')
  await install(page,'Codex')
  assert.equal(await band(page).locator('.deskTally').count(),0)
  mode('codex','slow')
  const begin = async text => {
    await newWith(page,'Codex')
    await desk.locator('#input').fill(text)
    await desk.locator('#send:enabled').click()
  }
  await begin('慢慢看第一件')
  await work().filter({ hasText:/^1 在做$/ }).waitFor()
  // The same Agent takes a second one while the first goes on. Its name still starts a new conversation.
  await begin('慢慢看第二件')
  await work().filter({ hasText:/^2 在做$/ }).waitFor()
  assert.equal(await crew(page,'Longe Agent').locator('.deskTally').count(),0)
  assert.equal(await crew(page,'Codex').locator('.crewOpen').getAttribute('aria-label'),'和 Codex 开一段新会话')
  // Shore crew row's overflow button sits in the gutter and never overlaps the first app tile.
  await crew(page,'Codex').hover()
  const crewGap = await page.evaluate(() => {
    const m = document.querySelector('#deskband .crewRow:nth-child(2) .deskMore').getBoundingClientRect()
    const t = document.querySelector('#deskband .deskTile')?.getBoundingClientRect()
    return t ? Math.round(m.right - t.left) : 0
  })
  assert.ok(crewGap <= 0,'crew .deskMore should not overlap first app tile, overlap=' + crewGap)
  await shot(page,'tally')
  await work().click()
  const items = page.getByRole('menuitem')
  assert.deepEqual((await items.allInnerTexts()).map(x => x.trim()).sort(),['慢慢看第一件 · 未关联项目 · 在做','慢慢看第二件 · 未关联项目 · 在做'])
  await shot(page,'tally-list')
  await items.filter({ hasText:'第一件' }).click()
  await desk.locator('#record').getByText('慢慢看第一件').waitFor()
  // A conversation above is opaque, so the hills start behind mist and not at a straight cut.
  assert.equal(await band(page).getAttribute('data-mist'),'true')
  // Folded, one count for everybody, beside the Agents and not on any of them.
  await unfold(page,false)
  const line = band(page).locator('.deskNames>.deskTally')
  assert.equal(await line.innerText(),'2 件在做')
  assert.equal(await band(page).locator('.deskAgent small').count(),0)
  await shot(page,'tally-line')
  // At 320px folded with an active tally, the count compacts so "还有 N 款" never clips out of view.
  await page.setViewportSize({ width:320,height:844 })
  await page.waitForFunction(() => {
    const names = document.querySelector('#deskband .deskNames'), left = names?.querySelector('.deskLeft')
    return !!left && names.scrollWidth <= names.clientWidth + 1 &&
      left.getBoundingClientRect().right <= names.getBoundingClientRect().right + 1
  })
  await page.setViewportSize({ width:1440,height:900 })
  await line.filter({ hasText:/^2 件在做$/ }).waitFor()
  await desk.getByRole('button',{ name:/停止/ }).first().click()
  await line.filter({ hasText:/^1 件在做$/ }).waitFor()
  // Only one left: the count goes straight to it.
  await line.click()
  await desk.locator('#record').getByText('慢慢看第二件').waitFor()
  await desk.getByRole('button',{ name:/停止/ }).first().click()
  await line.waitFor({ state:'detached' })
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})

test('S-85..S-88 / handing a conversation to a local Agent, who looks and never writes',{ timeout:240000 },async t => {
  const own = await start(t), { file,mode,seen,starts,errors,outside } = own
  const page = await own.launch(), desk = app(page)
  await install(page,'Codex')
  await install(page,'Claude Code')
  // S-85. Named on the desk for a new conversation: that click is the owner's word. It only looks.
  await newWith(page,'Codex')
  assert.equal(await desk.locator('#model').isVisible(),false)
  assert.equal(await desk.locator('#permissions').isDisabled(),true)
  assert.match(await desk.locator('#permissions').innerText(),/只看不写/)
  await say(page,'看看这里有什么')
  assert.match(await answers(page).last().innerText(),/改法写在这里/)
  assert.ok(seen('codex','asked').includes('看看这里有什么'))
  const args = seen('codex','args')
  for (const part of ['read-only','--ignore-user-config','--ignore-rules']) assert.ok(args.includes(part),part)
  assert.ok(!args.includes('看看这里有什么'))
  // R-52. Nothing of Longe's own, and no key that happens to be in its environment.
  assert.doesNotMatch(seen('codex','env'),/^LONGE_|DESK_FAKE_API_KEY/m)
  // The empty folder it worked in is gone.
  assert.equal(existsSync(seen('codex','cwd').trim()),false)
  await shot(page,'codex-answer')

  // With a history, another one takes over only after the owner has read where it goes.
  await switchTo(page,'Claude Code')
  await sheet(page).getByRole('heading',{ name:'交给 Claude Code' }).waitFor()
  // T-107. What Longe cannot keep it from is said where the owner agrees.
  await sheet(page).getByText(/拦不住它读这个文件夹以外的文件/).waitFor()
  const told = await sheet(page).innerText()
  for (const part of ['Anthropic','这段会话里你说过的话和已有的答复','空文件夹','只看不写']) assert.ok(told.includes(part),part)
  await shot(page,'handoff')
  await button(sheet(page),'取消').click()
  await sheet(page).waitFor({ state:'hidden' })
  assert.equal(await label(page).innerText(),'Codex')
  assert.equal(starts('claude'),0)
  await switchTo(page,'Claude Code')
  await button(sheet(page),'交给 Claude Code').click()
  await label(page).filter({ hasText:'Claude Code' }).waitFor()
  await say(page,'你也看一眼')
  for (const part of ['看看这里有什么','改法写在这里','你也看一眼']) assert.ok(seen('claude','asked').includes(part),part)
  assert.match(await answers(page).last().innerText(),/换我来看/)

  // S-88. Back to Longe's own: no model until the owner picks one, and the way out was withdrawn.
  await switchTo(page,'Longe Agent')
  await label(page).filter({ hasText:'Longe Agent' }).waitFor()
  await desk.locator('#model').filter({ hasText:/选/ }).waitFor()
  await switchTo(page,'Claude Code')
  await sheet(page).getByRole('heading',{ name:'交给 Claude Code' }).waitFor()
  await button(sheet(page),'取消').click()
  await sheet(page).waitFor({ state:'hidden' })
  assert.equal(await label(page).innerText(),'Longe Agent')

  // S-87. Not signed in, too old, cannot be started. One start at most, plain words, and none of its own text.
  await newWith(page,'Codex')
  const fails = async (kind,words) => {
    mode('codex',kind)
    const had = starts('codex')
    await desk.locator('#input').fill('再看一次，'+kind)
    await desk.locator('#send:enabled').click()
    await desk.locator('#record').getByText(words).last().waitFor()
    assert.ok(starts('codex')-had <= 1)
    assert.ok(!(await desk.locator('body').innerText()).includes('PRIVATE-WORDS'))
    assert.ok((await desk.locator('#record [data-kind=accepted]').last().innerText()).includes('再看一次，'+kind))
  }
  await fails('login','它在这台电脑上还没有登录')
  await fails('old','不认识 Longe 用来保证它只看不写的参数')
  chmodSync(file('codex'),0o600)
  await fails('gone','这台电脑上还没有找到它的程序')
  chmodSync(file('codex'),0o700)
  // Stopped: the program and what it started both end.
  mode('codex','slow')
  await desk.locator('#input').fill('慢慢看')
  await desk.locator('#send:enabled').click()
  for (let i = 0;i < 200 && !existsSync(file('codex.child'));i++) await page.waitForTimeout(50)
  const child = Number(seen('codex','child'))
  await desk.getByRole('button',{ name:/停止/ }).first().click()
  const alive = () => { try { process.kill(child,0);return true } catch { return false } }
  for (let i = 0;i < 200 && alive();i++) await page.waitForTimeout(50)
  assert.equal(alive(),false)
  mode('codex','')
  await desk.locator('#send').waitFor()

  // S-86. Another one keeps the desk. New conversations go to it, those already open stay as they are.
  await unfold(page,true)
  await more(page,crew(page,'Claude Code'),'请它来管案头')
  await heading(page,'请 Claude Code 来管案头')
  assert.match(await modal(page).innerText(),/Anthropic/)
  await shot(page,'steward')
  await button(modal(page),'请它来管').click()
  await closed(page)
  await band(page).locator('.crewRow.lead').filter({ hasText:'Claude Code' }).waitFor()
  assert.equal(await label(page).innerText(),'Codex')
  const fresh = async name => {
    await page.locator('#newSession').click()
    await opened(page,name)
  }
  await fresh('Claude Code')
  await say(page,'今天先做什么')
  assert.ok(seen('claude','asked').includes('今天先做什么'))
  const toggle = async (from,to) => {
    await library(page)
    if (from === '停用') await button(row(page,'Claude Code'),'管理Claude Code').click().then(() => button(modal(page),'停用').click())
    else await button(row(page,'Claude Code'),'启用').click()
    await button(modal(page),'确认'+from).click()
    await closed(page)
    await row(page,'Claude Code').getByText(to,{ exact:true }).waitFor()
    await home(page)
  }
  // S-86. Changing steward while a blank session is open updates the blank composer immediately.
  await toggle('停用','已停用')
  await fresh('Longe Agent')
  await toggle('启用','运行中')
  await fresh('Claude Code')
  // Switching back from a local steward on a blank session restores model selector & permissions immediately.
  await switchTo(page,'Longe Agent')
  await label(page).filter({ hasText:'Longe Agent' }).waitFor()
  assert.equal(await desk.locator('#model').isVisible(),true)
  assert.equal(await desk.locator('#permissions').isDisabled(),false)
  const { value:now } = await ask(page,'preferences')
  assert.equal(now.steward,'claude')
  assert.notEqual((await ask(page,'preferences',{ revision:now.revision,steward:'someone' })).status,200)
  assert.notEqual((await ask(page,'preferences',{ revision:now.revision,steward:'longe' })).status,200)
  assert.equal((await ask(page,'preferences')).value.steward,'claude')
  assert.deepEqual(errors,[])
  assert.deepEqual(outside,[])
})
