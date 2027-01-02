import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { appendFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { test } from 'node:test'
import vm from 'node:vm'
import { root } from '../../tools/lg/client.mjs'
import { skill, skillsSeed, weekly } from '../../tools/lg/skills.mjs'
import { chromium } from 'playwright-core'
import { act, begin, bench, chrome, fitWindow, manage, modal, press as meet, report, row, until } from './apps-harness.mjs'

// F-1, F-2 of semantics/skills. The signed skill library that comes with this Longe, as its owner uses it: the
// product's own Host and page, the program in the repository, and a throwaway home folder with synthetic skills.
// What the engine and its worker decide case by case is in runtime/reuse/tests.
// The one in front. A page of an earlier generation stays behind it until its owner closes it (host S-5).
const lib = page => page.frameLocator('#surface .appPane:not([hidden]) iframe[title="技能"]')
const under = folder => readdirSync(folder,{ recursive:true,withFileTypes:true }).filter(f => f.isFile()).map(f => join(f.parentPath,f.name)).sort()
const digest = folder => createHash('sha256').update(under(folder).map(f => f + '\0' + readFileSync(f,'hex')).join('\n')).digest('hex')
const kept = own => join(own.env.LONGE_DEV_HOME,'bundled-ai.longe.jineng-v1/private/library/revisions')
const versions = own => existsSync(kept(own)) ? readdirSync(kept(own)) : []

/** Longe as it comes, on a computer whose home folder holds what `fill` puts there, with the library's page open. */
async function start(t,fill = () => {}) {
  const home = mkdtempSync(join(tmpdir(),'longe-skills-'))
  t.after(() => rmSync(home,{ recursive:true,force:true }))
  const put = (path,content) => {
    const file = join(home,path)
    mkdirSync(dirname(file),{ recursive:true })
    writeFileSync(file,content)
    return dirname(file)
  }
  fill(put,home)
  const own = await begin(t,{ extra:{ HOME:home },samples:false })
  await own.page.locator('#firstBundled').click()
  await bench(own.page).locator('#input').waitFor({ timeout:60000 })
  await open(own.page)
  return { own,home,put,page:own.page }
}
async function open(page) {
  await manage(page)
  await row(page,'技能').getByRole('button',{name:'打开',exact:true}).click({timeout:30000})
  await lib(page).locator('#count').filter({ hasText:/^\d+$/ }).waitFor()
}
const press = (page,target) => meet(page,target,12)
const turn = (page,name) => press(page,lib(page).getByRole('tab',{ name }))
const line = (page,name,where) => lib(page).locator('#rows .row').filter({ has:page.locator('.pick b',{ hasText:new RegExp('^' + name + '$') }) })
  .filter(where ? { hasText:where } : {})
const pick = async (page,name,where) => {
  await press(page,line(page,name,where).locator('.pick'))
  await lib(page).locator('#sheet h2').filter({ hasText:new RegExp('^' + name + '$') }).waitFor()
}
const bar = (page,name) => lib(page).locator('#bar').getByRole('button',{ name,exact:true })
const tap = (page,name) => press(page,bar(page,name))
const said = (page,text) => lib(page).locator('#note').filter({ hasText:text }).waitFor()
const why = (page,text) => lib(page).locator('#bar p').filter({ hasText:text }).waitFor()
const count = (page,number) => lib(page).locator('#count').filter({ hasText:new RegExp('^' + number + '$') }).waitFor()
// The value beside a label on the right.
const fact = (page,label) => lib(page).locator('#sheet dt',{ hasText:new RegExp('^' + label + '$') }).locator('xpath=following-sibling::dd[1]')
const shown = page => lib(page).locator('#sheet .text > div').evaluateAll(lines => lines.map(line => line.textContent).join('\n'))
const reads = async (page,text) => {
  const raw = lib(page).getByRole('button',{ name:'原始 Markdown' })
  await raw.waitFor()
  if (await raw.getAttribute('aria-pressed') !== 'true') await raw.click()
  await until(async () => await shown(page) === text,'the whole document is shown')
}
const quiet = own => { assert.deepEqual(own.outside,[]); assert.deepEqual(own.errors,[]) }

test('S-1, A-1, A-2, A-4, A-5, A-13 / a folder on this computer becomes one skill in the library, once its owner has seen it', { timeout:240000 }, async t => {
  const { own,home,page } = await start(t,(put,home) => {
    put('.claude/skills/weekly-report/SKILL.md',weekly('1.0'))
    put('.claude/skills/weekly-report/scripts/collect.sh','#!/bin/sh\ngit log\n')
    put('.claude/skills/weekly-report/scripts/format.py','print("ok")\n')
    mkdirSync(join(home,'.agents/skills'),{ recursive:true })
    symlinkSync('../../.claude/skills/weekly-report',join(home,'.agents/skills/weekly-report'))
    put('.codex/skills/weekly/SKILL.md',skill('写周报','另一份同名的。','# 另一份'))
    put('.codex/skills/define/SKILL.md',skill('longe-define-requirements','和自带的重名。','# 一'))
    put('.claude/skills/define/SKILL.md',skill('定需求','和自带的重名。','# 二'))
    put('work/project/.agents/skills/deploy/SKILL.md',skill('deploy','项目里的，没有导入过。','# deploy'))
  })
  const source = join(home,'.claude/skills/weekly-report'), before = digest(source)
  // Nothing is kept yet, so it opens on what there is to choose from. The project's own is not among it (A-5), and the
  // one that is reached through a link as well is there once (A-4).
  await count(page,0)
  await lib(page).getByRole('tab',{ name:'发现',selected:true }).waitFor()
  await line(page,'写周报').first().waitFor()
  assert.deepEqual((await lib(page).locator('#rows .pick b').allInnerTexts()).sort(),['longe-define-requirements','写周报','写周报','定需求'])
  const mine = line(page,'写周报','Claude Code')
  assert.equal(await mine.count(),1)
  assert.deepEqual((await mine.locator('small').innerText()).split('、').sort(),['Claude Code','通用目录'])

  // A-1. All of it, before anything is kept.
  await pick(page,'写周报','Claude Code')
  await reads(page,readFileSync(join(source,'SKILL.md'),'utf8'))
  assert.equal(await fact(page,'文件夹').innerText(),'~/.claude/skills/weekly-report')
  assert.match(await fact(page,'文件').innerText(),/^另有 2 个文件，整份 \d+ 字节，一起存着。Agent 暂时读不到它们，也不会运行。$/)
  assert.match(await fact(page,'摘要').innerText(),/^[a-f0-9]{12}$/)
  assert.equal(await bar(page,'导入').isEnabled(),true)
  assert.equal(await lib(page).locator('#bar').getByRole('checkbox',{ name:'导入后启用' }).getAttribute('aria-checked'),'true')
  assert.deepEqual(versions(own),[])
  await tap(page,'导入')
  await said(page,'「写周报」已收进技能库，在工作台输入 / 就能选。')
  await count(page,1)
  await why(page,'已经在技能库里了。')
  assert.equal(versions(own).length,1)
  assert.equal(digest(source),before)

  // A-2. The names of what comes with the workbench are taken, both of each.
  for (const name of ['longe-define-requirements','定需求']) {
    await pick(page,name)
    await why(page,'名称和 Longe 自带的技能一样。')
    assert.equal(await bar(page,'导入').count(),0)
  }
  // A-13. So is the name of one that is kept, as long as it is.
  await pick(page,'写周报','Codex')
  await why(page,'库里已经有一份同名的，来自 ~/.claude/skills/weekly-report。')
  assert.equal(await bar(page,'导入').count(),0)
  await tap(page,'看那一份')
  await reads(page,readFileSync(join(source,'SKILL.md'),'utf8'))
  assert.equal(await lib(page).getByRole('switch',{ name:'启用「写周报」' }).first().getAttribute('aria-checked'),'true')
  await tap(page,'移出')
  await said(page,'「写周报」已移出，工作台里选不到了。')
  await count(page,0)
  await turn(page,'发现')
  await pick(page,'写周报','Codex')
  await tap(page,'导入')
  await said(page,'「写周报」已收进技能库')
  await tap(page,'去技能库看')
  await press(page,lib(page).getByRole('button',{ name:'已移出 1' }))
  await pick(page,'写周报','把这周的提交')
  await tap(page,'恢复')
  await said(page,'库里已经有一份同名的，来自 ~/.codex/skills/weekly。')
  await count(page,1)
  await pick(page,'写周报','另一份同名的')
  await tap(page,'移出')
  await count(page,0)
  await pick(page,'写周报','把这周的提交')
  await tap(page,'恢复')
  await said(page,'「写周报」已恢复，在工作台输入 / 就能选。')
  await count(page,1)
  assert.equal(digest(source),before)
  quiet(own)
})

test('S-1, A-3, A-14 / a folder that cannot be kept as it is does not come in at all, and says why', { timeout:240000 }, async t => {
  // The folders of `./lg data seed skills`, and what it says each of them should bring up here.
  const { folder,samples,update } = skillsSeed()
  t.after(() => rmSync(folder,{ recursive:true,force:true }))
  const { own,home,page } = await start(t)
  await lib(page).getByText('这台电脑上没有找到技能').waitFor()
  const paste = async (path,says) => {
    await lib(page).locator('#filter').fill(path)
    await lib(page).locator('#filter').press('Enter')
    await fact(page,'文件夹').filter({ hasText:new RegExp('/' + path.split('/').at(-1).replaceAll('.','\\.') + '$') }).waitFor()
    await lib(page).locator('#detail').filter({ hasText:says }).waitFor().catch(async error => {
      throw new Error(path + ': ' + await lib(page).locator('#detail').innerText(),{ cause:error })
    })
  }
  assert.equal(samples.filter(sample => !sample.import).length,11)
  for (const sample of samples) {
    await paste(sample.folder,sample.says)
    assert.equal(await bar(page,'导入').count(),Number(sample.import),sample.sample)
  }
  await paste(join(home,'nowhere'),'找不到这个文件夹。')
  await count(page,0)
  assert.deepEqual(versions(own),[])

  // Put right, the same folder comes in from where it is.
  const mended = samples.find(sample => sample.sample === 'undeclared').folder, fine = skill('好的','说明。','# 好')
  writeFileSync(join(mended,'SKILL.md'),fine)
  await paste(mended,'说明。')
  await reads(page,fine)
  await tap(page,'导入')
  await count(page,1)

  // The rest of the samples: one that shares its name, and the same one later on.
  await paste(update.of,'另有 2 个文件')
  await tap(page,'导入')
  await count(page,2)
  for (const sample of samples.filter(sample => sample.after)) await paste(sample.folder,sample.after['weekly-report'])
  rmSync(update.of,{ recursive:true })
  cpSync(update.with,update.of,{ recursive:true })
  await tap(page,'看那一份')
  await tap(page,'检查更新')
  await bar(page,'更新').waitFor()
  assert.equal(await fact(page,'SKILL.md').innerText(),update.says)
  quiet(own)
})

test('S-3, A-7, A-8, A-15, A-16 / what changed in the folder is shown before it comes in, and the version before stays', { timeout:300000 }, async t => {
  const { own,home,put,page } = await start(t,put => {
    put('.claude/skills/weekly-report/SKILL.md',weekly('1.0'))
    put('.claude/skills/weekly-report/scripts/collect.sh','#!/bin/sh\ngit log\n')
    put('.claude/skills/weekly-report/scripts/format.py','print("ok")\n')
  })
  const file = '.claude/skills/weekly-report/SKILL.md', source = dirname(join(home,file))
  // A-15. Changed after it was read and before it was taken. What comes in is what was read, or nothing.
  await pick(page,'写周报')
  await reads(page,weekly('1.0'))
  put(file,weekly('1.0') + '\n看过以后加的一行。\n')
  await tap(page,'导入')
  await said(page,'这个文件夹刚刚又变了，没有导入。')
  await reads(page,weekly('1.0') + '\n看过以后加的一行。\n')
  await count(page,0)
  put(file,weekly('1.0'))
  await turn(page,'技能库')
  await turn(page,'发现')
  await pick(page,'写周报')
  await reads(page,weekly('1.0'))
  await tap(page,'导入')
  await count(page,1)
  await tap(page,'去技能库看')

  await tap(page,'检查更新')
  await said(page,'「写周报」和原来的文件夹一样，没有变化。')
  // A-16. Two lines, one script less, one reference more.
  const next = weekly('1.1').replace('每节只写三句：做成了什么、还差什么、下周做什么。','每节只写两句：做成了什么、还差什么。')
  put(file,next)
  rmSync(join(source,'scripts/format.py'))
  put('.claude/skills/weekly-report/references/style.md','说人话。\n')
  await tap(page,'检查更新')
  await bar(page,'更新').waitFor()
  assert.equal(await fact(page,'SKILL.md').innerText(),'加 2 行，删 2 行')
  const lines = kind => lib(page).locator('#sheet .line.' + kind + ' > span').allInnerTexts()
  assert.deepEqual(await lines('gone'),['version: 1.0','2. 每节只写三句：做成了什么、还差什么、下周做什么。'])
  assert.deepEqual(await lines('came'),['version: 1.1','2. 每节只写两句：做成了什么、还差什么。'])
  assert.deepEqual(await lib(page).locator('#sheet .files li').evaluateAll(items => items.map(i => [...i.children].map(c => c.textContent))),
    [['加','references/style.md'],['删','scripts/format.py']])
  await pictures(page,'skills-compare')
  // A-15 again, on the way to a new version.
  put(file,next + '\n又加的一行。\n')
  await tap(page,'更新')
  await said(page,'原来的文件夹刚刚又变了，没有更新。')
  assert.equal(await fact(page,'SKILL.md').innerText(),'加 4 行，删 2 行')
  assert.equal(versions(own).length,1)
  await tap(page,'先不更新')
  assert.match(await fact(page,'当前版').innerText(),/^1\.0 · /)
  put(file,next)
  await tap(page,'检查更新')
  await tap(page,'更新')
  await said(page,'「写周报」已更新，原来那版留作上一版。')
  assert.match(await fact(page,'当前版').innerText(),/^1\.1 · /)
  assert.match(await fact(page,'上一版').innerText(),/^1\.0 · /)
  await reads(page,next)
  // A-7. Back, and the two change places.
  await tap(page,'退回上一版')
  await said(page,'「写周报」已退回上一版。')
  assert.match(await fact(page,'当前版').innerText(),/^1\.0 · /)
  assert.match(await fact(page,'上一版').innerText(),/^1\.1 · /)
  await reads(page,weekly('1.0'))

  // Two more in a row. After the next start of Longe there are two on the disk as well.
  for (const version of ['1.2','1.3']) {
    put(file,weekly(version))
    await tap(page,'检查更新')
    await tap(page,'更新')
    await said(page,'「写周报」已更新')
    await fact(page,'当前版').filter({ hasText:version }).waitFor()
  }
  // A-8. The folder is gone. What is kept is not.
  rmSync(source,{ recursive:true })
  await tap(page,'检查更新')
  await said(page,'原来的文件夹找不到了。库里的两版不变。')
  // Close the old origin before restarting on another port. A window left open keeps asking the old one,
  // which then counts as outside, while the new window may only use the new origin.
  await page.close()
  own.run('bash','build/local.sh','down')
  own.up = false
  own.origin = own.run('./desktop/应用管理.command').origin
  own.up = true
  const later = await own.context.newPage()
  await later.goto(readFileSync(own.env.LONGE_TEST_FILE,'utf8'))
  await row(later,'技能').getByRole('button',{ name:'打开',exact:true }).click()
  await count(later,1)
  assert.match(await fact(later,'当前版').innerText(),/^1\.3 · /)
  assert.match(await fact(later,'上一版').innerText(),/^1\.2 · /)
  await reads(later,weekly('1.3'))
  await until(() => versions(own).length === 2,'two versions are left on the disk')
  quiet(own)
})

test('S-4, A-11, A-17, A-18 / other windows, damaged content, taking it out and reinstalling lose nothing', { timeout:300000 }, async t => {
  const { own,home,put,page } = await start(t,put => {
    put('.claude/skills/weekly-report/SKILL.md',weekly('1.0'))
    put('.codex/skills/review/SKILL.md',skill('评审清单','合并之前照着看一遍。','# 评审清单\n\n- 边界\n- 错误'))
  })
  await pick(page,'写周报')
  await pictures(page,'skills-discover')
  for (const name of ['写周报','评审清单']) {
    await pick(page,name)
    await tap(page,'导入')
    await bar(page,'去技能库看').waitFor()
  }
  put('.claude/skills/weekly-report/SKILL.md',weekly('1.1'))
  await turn(page,/^技能库/)
  await pick(page,'写周报')
  await tap(page,'检查更新')
  await tap(page,'更新')
  await said(page,'「写周报」已更新')
  await pictures(page,'skills-library')

  // A-18. The second window still shows what was. What it asks for on that ground is not done.
  own.run('./lg','login','--open','--write')
  const other = await own.context.newPage()
  await other.goto(readFileSync(own.env.LONGE_TEST_FILE,'utf8'))
  await bench(other).locator('#input').waitFor({ timeout:60000 })
  await open(other)
  await pick(other,'写周报')
  const toggle = where => line(where,'写周报').getByRole('switch',{ name:'启用「写周报」' })
  await press(page,toggle(page))
  await said(page,'「写周报」已停用，工作台里选不到了。')
  assert.equal(await toggle(other).getAttribute('aria-checked'),'true')
  await tap(other,'移出')
  await said(other,'技能库刚在别处改过，这一次没有做。')
  assert.equal(await toggle(other).getAttribute('aria-checked'),'false')
  await count(other,2)
  // A-28. Return to the already open library without clicking inside the iframe.
  await manage(page)
  await row(page,'Agent 工作台').getByRole('button',{name:'打开',exact:true}).click()
  await bench(page).locator('#input').waitFor()
  await tap(other,'移出')
  await said(other,'「写周报」已移出')
  await count(other,1)
  await open(page)
  await count(page,1)
  await toggle(page).waitFor({state:'hidden'})
  await bar(page,'恢复').waitFor()
  // A-11. Both versions are still there, and so is whether it was enabled.
  await press(other,lib(other).locator('#note').getByRole('button',{ name:'恢复' }))
  await said(other,'「写周报」已恢复，还没有启用。')
  assert.match(await fact(other,'上一版').innerText(),/^1\.0 · /)
  await press(other,toggle(other))
  await said(other,'「写周报」已启用')
  await page.close()

  // A-17. Someone changed a file in the library's own folder. What is stored is compared when the program starts.
  const current = under(kept(own)).filter(f => f.endsWith('SKILL.md') && readFileSync(f,'utf8') === weekly('1.1'))
  assert.equal(current.length,1)
  appendFileSync(current[0],'\n改掉的一行。\n')
  await manage(other)
  for (const step of ['停用','启用']) {
    if (step === '停用') await row(other,'技能').getByRole('button',{ name:'管理技能' }).click()
    await (step === '停用' ? modal(other) : row(other,'技能')).getByRole('button',{ name:step,exact:true }).click()
    await modal(other).locator('#actions .primary').click()
    await modal(other).waitFor({ state:'hidden' })
  }
  await row(other,'技能').getByRole('button',{ name:'打开',exact:true }).click()
  await line(other,'写周报').getByText('内容坏了，现在用不了').waitFor()
  await pick(other,'写周报')
  await lib(other).getByText('存着的内容和收进来时对不上，工作台已经不用它了。').waitFor()
  await tap(other,'检查更新')
  await tap(other,'重新取一份')
  await said(other,'「写周报」重新取好了，又能用了。')
  await reads(other,weekly('1.1'))
  assert.match(await fact(other,'上一版').innerText(),/^1\.0 · /)

  // A-11. Uninstalled and installed again, with everything in it.
  await manage(other)
  await row(other,'技能').getByRole('button',{ name:'管理技能' }).click()
  await modal(other).getByRole('button',{ name:'卸载',exact:true }).click()
  await act(other,'确认卸载')
  await modal(other).waitFor({ state:'hidden' })
  await other.locator('#bundled').click()
  await modal(other).locator('#actions .primary').click()
  await row(other,'技能').getByText('运行中').waitFor()
  await row(other,'技能').getByRole('button',{ name:'打开',exact:true }).click()
  await count(other,2)
  await pick(other,'写周报')
  assert.match(await fact(other,'当前版').innerText(),/^1\.1 · /)
  assert.match(await fact(other,'上一版').innerText(),/^1\.0 · /)
  assert.equal(home.length > 0,true)
  quiet(own)
})

// D-100, 05-ui. Both widths, in the light and the dark of Longe itself. Nothing may leave its box, and everything that
// can be pressed is at least 40px high.
async function pictures(page,name) {
  const size = async (width,height) => { await page.setViewportSize({ width,height }); await fitWindow(page) }
  for (const dark of [false,true]) {
    await page.locator('#arrange').click()
    await page.locator('#settingsPage').waitFor()
    await page.locator(dark ? '#themeDark' : '#themeLight').click()
    await page.keyboard.press('Escape')
    await page.locator('#settingsPage').waitFor({ state:'hidden' })
    await lib(page).locator('html[data-theme=' + (dark ? 'dark' : 'light') + ']').waitFor({ state:'attached' })
    for (const width of [1120,390]) {
      await size(width,780)
      const wrong = await lib(page).locator('body').evaluate(body => {
        const out = [], edge = innerWidth
        if (document.documentElement.scrollWidth > edge) out.push('scrolls sideways')
        for (const item of body.querySelectorAll('*')) {
          if (!item.getClientRects().length) continue
          const box = item.getBoundingClientRect(), more = getComputedStyle(item,'::before')
          if (box.right > edge + 1 || box.left < -1) out.push('outside: ' + item.tagName + ' ' + item.textContent.slice(0,20))
          const reach = more.position === 'absolute' ? -parseFloat(more.top) * 2 : 0
          if (item.tagName === 'BUTTON' && box.height + reach < 40) out.push('small: ' + item.textContent)
        }
        return out
      })
      assert.deepEqual(wrong,[],name + ' ' + width)
      await page.screenshot({ path:join(report,name + (dark ? '-dark' : '') + '-' + width + '.png') })
    }
    await size(1120,700)
  }
  await page.locator('#arrange').click()
  await page.locator('#themeLight').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state:'hidden' })
}

// A-18, R-3. Control the revision between pages without timing a second window against the worker.
test('A-18 / a busy library never shows a partial list and retry only reads', async t => {
  const browser = await chromium.launch({ executablePath:chrome })
  t.after(() => browser.close())
  const page = await browser.newPage({ viewport:{ width:480,height:700 } })
  const errors = []
  page.on('pageerror',error => errors.push(error.message))
  let reads = 0, writes = 0
  await page.exposeFunction('worker',(operation,{ from }) => {
    if (operation === 'summary') return { count:2,revision:1 }
    if (operation === 'disable') {
      writes++
      return { refused:'stale' }
    }
    assert.equal(operation,'state')
    // Initially stable, five interrupted reads, then one more interruption before recovery.
    const revision = reads < 2 ? 1 : Math.min(reads,14)
    reads++
    const name = revision === 1 ? '写周报' : '修订' + revision
    const skill = { name:name + from,id:String(from),enabled:true,place:'~/skills' }
    return { revision,skills:[skill],next:from === 0 ? 1 : null }
  })
  await page.evaluate(() => {
    window.Longe = { worker:window.worker,signal:new AbortController().signal,ready() {} }
  })
  const source = file => readFileSync(join(root,'apps/skills',file),'utf8')
  await page.setContent(source('index.html').replace(/\/\* @([\w.]+) \*\//g,(_,file) => source(file)))
  await page.locator('#rows [role=switch]').first().click()
  await page.locator('#note span').waitFor()
  assert.equal(reads,12)
  assert.equal(await page.locator('#rows .pick').count(),0)
  assert.equal(await page.locator('#count').textContent(),'')
  assert.doesNotMatch(await page.locator('#note').textContent(),/列表已经/)
  await page.getByRole('button',{ name:'再试一次' }).click()
  await page.locator('#rows .pick').nth(1).waitFor()
  assert.deepEqual(await page.locator('#rows .pick b').allTextContents(),['修订140','修订141'])
  assert.equal(writes,1)
  assert.deepEqual(errors,[])
})

// 05-ui. The part of the page that never touches it: what a line is, what nobody would see in it, and how two
// documents differ.
const words = vm.createContext({})
vm.runInContext(readFileSync(join(root,'apps/skills/compare.js'),'utf8') + '\n;globalThis.out = { linesOf,pieces,kindsOf,differences,folded }',words)
const { linesOf,pieces,kindsOf,differences,folded } = words.out
const plain = value => JSON.parse(JSON.stringify(value))

test('S-3, R-3 / the shortest way from one document to the next, with every line in its place', () => {
  // Compared with the longest common subsequence, counted the plain way. The same pairs every time.
  let seed = 20261224
  const roll = below => (seed = Math.imul(seed ^ seed >>> 15,0x2c1b3c6d) + 0x6d2b79f5 | 0,(seed >>> 0) % below)
  const longest = (a,b) => {
    const t = Array.from({ length:a.length + 1 },() => new Array(b.length + 1).fill(0))
    for (let i = a.length - 1; i >= 0; i--) for (let j = b.length - 1; j >= 0; j--)
      t[i][j] = a[i] === b[j] ? t[i + 1][j + 1] + 1 : Math.max(t[i + 1][j],t[i][j + 1])
    return t[0][0]
  }
  for (let round = 0; round < 4000; round++) {
    const text = () => Array.from({ length:roll(12) },() => 'abcd'[roll(1 + round % 4)]).join('\n')
    const [before,after] = [text(),text()], rows = plain(differences(before,after)), [a,b] = [plain(linesOf(before)),plain(linesOf(after))]
    assert.deepEqual(rows.filter(r => r.kind !== 'came').map(r => r.text),a)
    assert.deepEqual(rows.filter(r => r.kind !== 'gone').map(r => r.text),b)
    assert.equal(rows.filter(r => r.kind === 'same').length,longest(a,b))
    assert.ok(rows.every(r => (r.kind === 'gone' ? a : b)[r.line - 1] === r.text))
    assert.ok(rows.every((r,i) => r.kind !== 'gone' || rows[i - 1]?.kind !== 'came'),'what went stands before what came')
    assert.deepEqual(plain(folded(rows,1)).flatMap(r => r.kind === 'fold' ? r.rows : [r]),rows)
  }
  // Nobody reads thousands of differing lines side by side, and nobody waits for them.
  const many = word => Array.from({ length:6000 },(_,i) => word + i).join('\n')
  assert.deepEqual(plain(differences(many('a'),many('b'))).map(r => r.kind).filter((k,i,all) => k !== all[i - 1]),['gone','came'])
})

test('S-1, 05-ui / characters nobody would see are named, and the declaration, headings and code are told apart', () => {
  const tags = [...'do it'].map(c => String.fromCodePoint(c.charCodeAt(0) + 0xe0000)).join('')
  for (const [text,expected] of [
    ['普通的一行',['普通的一行']],['',[]],['\t缩进\t',['\t缩进\t']],
    ['a\u200bb',['a',{ note:'零宽空格',codes:'U+200B' },'b']],
    ['x\u202e\u202ey',['x',{ note:'看不见的字符 ×2',codes:'U+202E' },'y']],
    ['总结' + tags + '。',['总结',{ note:'藏着的文字：do it',codes:'U+E0064 U+E006F U+E0020 U+E0069 U+E0074' },'。']],
    ['👨‍👩‍👧 和 ❤️',['👨‍👩‍👧 和 ❤️']]
  ]) assert.deepEqual(plain(pieces(text)),expected,JSON.stringify(text))
  assert.deepEqual(plain(kindsOf(linesOf('---\nname: x\n---\n# 标题\n正文\n```js\n# 不是标题\n```\n| a | b |\n#也不是'))),
    ['told','told','told','head','','code','code','code','code',''])
  assert.deepEqual(plain(kindsOf(linesOf('---\n没有收尾'))),['',''])
})

// R-9 / R-12. Start from a real local directory, publish to another Agent and move only the new copy.
test('S-7, A-25, A-27 / read and manage an Agent copy without changing the source', { timeout:240000 }, async t => {
  const original = skill('weekly-plan','每周整理计划。',`# 计划

- **日期**
- 任务

> 仅供参考

|项目|进度|
|---|---|
|书稿|初稿|

![外部图片](https://example.invalid/tracker)`)
  const { page,home,own } = await start(t,put => put('.claude/skills/weekly-plan/SKILL.md',original))
  const ui = lib(page)
  await pick(page,'weekly-plan')
  await ui.locator('.prose h3').waitFor()
  assert.equal(await ui.locator('.prose li strong').innerText(),'日期')
  assert.equal(await ui.locator('.prose tbody tr').count(),1)
  assert.equal(await ui.locator('.prose img').count(),0)
  await reads(page,original)
  await tap(page,'导入')
  await tap(page,'去技能库看')
  await tap(page,'添加到 Agent')
  const dialog = ui.getByRole('dialog')
  await dialog.getByRole('button',{name:'Codex',exact:true}).click()
  await dialog.getByRole('button',{name:'确认添加'}).click()
  await said(page,'已添加到')
  const path = join(home,'.codex/skills/weekly-plan/SKILL.md')
  assert.equal(readFileSync(path,'utf8'),original)
  await turn(page,'发现')
  await pick(page,'weekly-plan','Codex')
  await ui.getByRole('button',{name:'从Codex删除'}).click()
  await dialog.getByRole('button',{name:'确认删除'}).click()
  await said(page,'已删除')
  assert.equal(existsSync(path),false)
  assert.equal(readFileSync(join(home,'.claude/skills/weekly-plan/SKILL.md'),'utf8'),original)
  await ui.locator('#note').getByRole('button',{name:'恢复'}).click()
  await said(page,'已恢复到')
  assert.equal(readFileSync(path,'utf8'),original)
  await count(page,1)
  quiet(own)
})
