// S-5. The renderer, panels, assets, composition, HTTP and event stream are all the restored implementations.
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { spawn } from 'node:child_process'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const chrome = [process.env.CHROME_BIN,process.env.CHROME_PATH,process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/usr/bin/google-chrome','/usr/bin/google-chrome-stable','/opt/google/chrome/google-chrome',
  '/usr/bin/chromium','/usr/bin/chromium-browser'].find(path => path && existsSync(path))

test('S-5 / real developer console, ten panels, live status and reconnect', { timeout:90000 }, async t => {
  assert.ok(chrome && process.platform === 'linux' && process.env.CALLTABLE_JOB_ID)
  const dll = join(root,'tests/Cordis.BrowserFixture/bin/Debug/net10.0/Cordis.BrowserFixture.dll')
  assert.ok(existsSync(dll))
  // Keep the worker's preinstalled .NET globalization runtime, not the whole caller environment.
  const env = Object.fromEntries(['LANG','PATH','DOTNET_ROOT','CALLTABLE_JOB_ID','HOME','TMPDIR',
    'LD_LIBRARY_PATH','DOTNET_ICU_VERSION_OVERRIDE','DOTNET_SYSTEM_GLOBALIZATION_INVARIANT',
    'DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU']
    .filter(key=>process.env[key]).map(key=>[key,process.env[key]]))
  const child = spawn('dotnet',[dll],{ cwd:root, env, stdio:['pipe','pipe','inherit'] })
  const exit = once(child,'exit')
  child.stdin.on('error', error => {
    if (error.code !== 'EPIPE') throw error
  })
  const deadline = setTimeout(()=>child.kill(),75000)
  let browser
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (child.exitCode == null && child.signalCode == null && child.stdin.writable && !child.killed)
        child.stdin.end('stop\n')
      try { assert.deepEqual(await exit,[0,null]) }
      finally { clearTimeout(deadline) }
    }
  })
  let origin
  const output = createInterface({input:child.stdout})
  for await (const line of output) {
    if (line.startsWith('ready ')) { origin = new URL(line.slice(6)).origin;break }
  }
  assert.match(origin,/^http:\/\/127\.0\.0\.1:\d+$/)
  browser = await chromium.launch({executablePath:chrome,headless:true,args:['--disable-background-networking']})
  const context = await browser.newContext({locale:'zh-CN',viewport:{width:1280,height:850}})
  const failures = []
  const scripts = new Set()
  let streams = 0, snapshots = 0
  await context.route('**/*',route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) { failures.push('external request');return route.abort() }
    return route.continue()
  })
  const page = await context.newPage()
  page.setDefaultTimeout(12000)
  page.on('pageerror',error=>failures.push(error.message.slice(0,180)))
  page.on('response',r=>{
    const path = new URL(r.url()).pathname
    if (r.status() >= 400) failures.push([r.status(),path])
    if (path.endsWith('.js')) scripts.add(path)
    if (path === '/api/cordis/events' && r.status() === 200) streams++
    if (path === '/api/cordis/state' && r.status() === 200) snapshots++
  })
  try {
    await page.goto(origin+'/cordis',{waitUntil:'domcontentloaded'})
    const health = page.getByTestId('runtime-health')
    const stream = page.getByTestId('stream-status')
    await health.waitFor()
    await stream.locator('.cc-dot.ok').waitFor()
    assert.match(await page.locator('h1').innerText(), /Cordis 控制台/)
    assert.match(await health.innerText(),/supervisor/i)
    assert.equal(await page.locator('.cc-stat b').first().textContent(),'2/2')
    const tabs = page.locator('nav[aria-label="Console sections"] button')
    assert.equal(await tabs.count(),10)
    assert.equal(new Set(await tabs.allTextContents()).size,10)
    const shots = join(root,'artifacts/verification')
    await page.screenshot({path:join(shots,'cordis-console.png')})
    for (let n=0;n<10;n++) {
      await tabs.nth(n).click()
      assert.equal(await tabs.nth(n).getAttribute('aria-pressed'),'true')
      assert.equal(await tabs.locator('..').first().locator('[aria-pressed=true]').count(),1)
      await health.waitFor()
    }
    await page.reload({waitUntil:'domcontentloaded'})
    await health.waitFor()
    await stream.locator('.cc-dot.ok').waitFor()
    assert.equal([...scripts].filter(x=>x.startsWith('/cordis-assets/panels/')).length,9)
    assert.ok(streams >= 2 && snapshots >= 2,JSON.stringify({streams,snapshots}))
    assert.deepEqual(failures,[])
    console.log('Console: 9 panel modules + built-in packages, 2 live sessions, 2 mounted plugins')
  } catch (error) {
    console.error('Console state',JSON.stringify({scripts:scripts.size,streams,snapshots,failures,
      text:(await page.locator('body').innerText()).slice(0,280)}))
    throw error
  }
})
