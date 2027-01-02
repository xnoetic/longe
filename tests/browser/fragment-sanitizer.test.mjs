import assert from 'node:assert/strict'
import { existsSync, readFileSync } from 'node:fs'
import test from 'node:test'
import { chromium } from 'playwright-core'
import { MALICIOUS_FRAGMENT_PAYLOAD, createSyntheticCorpus } from '../applications/dengxia-mock/corpus.mjs'

// M15 #334 (R-88, T-97, A-144). Real Chromium DOMParser whitelist sanitizer tests for web/fragment-sanitizer.js,
// plus identical-output parity check against tests/applications/dengxia-reader/reader.html.

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const sanitizerSource = readFileSync(new URL('../../web/fragment-sanitizer.js', import.meta.url), 'utf8')
const readerHtmlSource = readFileSync(new URL('../applications/dengxia-reader/reader.html', import.meta.url), 'utf8')

test('R-88 / A-144: Chromium DOMParser fragment-sanitizer strips scripts, events, style url(), javascript:/data: links, forms, and iframes', async t => {
  assert.ok(chrome, 'Chromium executable is required for real DOMParser fragment-sanitizer verification')
  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  t.after(() => browser.close())

  const page = await browser.newPage()
  await page.setContent(`<!doctype html><meta charset="utf-8"><div id="out"></div>`)
  const moduleCode = sanitizerSource
    .replaceAll('export const ', 'const ')
    .replaceAll('export function ', 'function ') +
    '\nwindow.__sanitizer = { FRAGMENT_WHITELIST, sanitizeFragment, sanitizeFragmentHtml };'
  await page.addScriptTag({ content: moduleCode })

  const sampleVol = createSyntheticCorpus()[0].volumes[0]

  const cleanResult = await page.evaluate(html => {
    const out = document.getElementById('out')
    out.replaceChildren(window.__sanitizer.sanitizeFragment(html))
    return {
      hasH2: Boolean(out.querySelector('h2#v1-head')),
      hasVerse: Boolean(out.querySelector('p.verse[data-at="0"] span')),
      hasNote: Boolean(out.querySelector('p.note[data-author="yuanzhu"][data-tone="zhu"] b')),
      hasMark: Boolean(out.querySelector('mark')),
      hasInote: Boolean(out.querySelector('span.inote[data-nid="n-jia-1"] .inote-raw')),
      inoteBtnDisabled: out.querySelector('button.inote-pin')?.hasAttribute('disabled') === true,
      inoteBtnType: out.querySelector('button.inote-pin')?.getAttribute('type'),
      hasPairTable: Boolean(out.querySelector('table.pair td[data-at]')),
      text: out.textContent
    }
  }, sampleVol.html)

  assert.equal(cleanResult.hasH2, true)
  assert.equal(cleanResult.hasVerse, true)
  assert.equal(cleanResult.hasNote, true)
  assert.equal(cleanResult.hasMark, true)
  assert.equal(cleanResult.hasInote, true)
  assert.equal(cleanResult.inoteBtnDisabled, true)
  assert.equal(cleanResult.inoteBtnType, 'button')
  assert.equal(cleanResult.hasPairTable, true)
  assert.ok(cleanResult.text.includes('SHANLIN-JIA-V1'))

  const extraAttacks = [
    MALICIOUS_FRAGMENT_PAYLOAD,
    '<div class="verse evil-class" data-at="abc" onclick="window.__xss=1" style="background:url(javascript:alert(1))">安全文字</div>',
    '<button type="submit" formaction="https://evil.invalid" onclick="window.__xss=2">按钮</button>',
    '<a href="javascript:window.__xss=3" onclick="window.__xss=4">拆包文本</a>',
    '<a href="data:text/html,<script>window.__xss=5</script>">数据拆包</a>',
    '<object data="https://evil.invalid/x.swf"></object><embed src="https://evil.invalid/x">',
    '<math><mtext><img src=x onerror="window.__xss=6"></mtext></math>',
    '<template><script>window.__xss=7</script></template>',
    '<h2 id="bad id with spaces">标题</h2><p lang="zh-Hans" dir="ltr" data-at="42">合法属性</p>',
    '<section class="tb-band tb-think" onclick="window.__xss=8"><h3 class="tb-head"><span class="tb-tag">思考</span></h3><p><ruby>彳亍<rp>（</rp><rt>chì chù</rt><rp>）</rp></ruby><span class="fnref" data-fnid="fn-1" data-fnlayer="footnote" data-tone="zhe"><button type="button" class="fnref-pin" data-ui="1" data-mark="javascript:alert(1)" data-label="注释">注</button></span></p></section>'
  ].join('\n')

  const malResult = await page.evaluate(html => {
    window.__dengxiaXss = 0
    window.__xss = 0
    window.__bridgeCalls = 0
    window.Longe = { save() { window.__bridgeCalls++ }, request() { window.__bridgeCalls++ } }
    const out = document.getElementById('out')
    out.replaceChildren(window.__sanitizer.sanitizeFragment(html))
    for (const el of out.querySelectorAll('*')) {
      try { el.click() } catch {}
    }
    const serialized = out.innerHTML
    const allAttrs = [...out.querySelectorAll('*')].flatMap(e => [...e.attributes].map(a => `${e.localName}:${a.name}=${a.value}`))
    return {
      xss: window.__xss,
      dengxiaXss: window.__dengxiaXss,
      bridgeCalls: window.__bridgeCalls,
      forbiddenTags: out.querySelectorAll('script,style,iframe,svg,math,form,input,object,embed,img,a,template,link,meta').length,
      hasOnAttr: allAttrs.some(a => a.includes(':on')),
      hasStyleAttr: allAttrs.some(a => a.includes(':style=')),
      hasHrefAttr: allAttrs.some(a => a.includes(':href=')),
      hasUrlInHtml: /url\s*\(|javascript:|data:text\/html/i.test(serialized),
      hasEvilClass: serialized.includes('evil-class'),
      buttonTypes: [...out.querySelectorAll('button')].map(b => ({ type: b.getAttribute('type'), disabled: b.hasAttribute('disabled') })),
      badIdDropped: out.querySelector('h2')?.hasAttribute('id') === false,
      goodAttrsKept: out.querySelector('p[lang="zh-Hans"][dir="ltr"][data-at="42"]')?.textContent === '合法属性',
      unwrappedTextKept: out.textContent.includes('拆包文本') && out.textContent.includes('数据拆包') && out.textContent.includes('安全文字')
    }
  }, extraAttacks)

  assert.equal(malResult.xss, 0)
  assert.equal(malResult.dengxiaXss, 0)
  assert.equal(malResult.bridgeCalls, 0)
  assert.equal(malResult.forbiddenTags, 0)
  assert.equal(malResult.hasOnAttr, false)
  assert.equal(malResult.hasStyleAttr, false)
  assert.equal(malResult.hasHrefAttr, false)
  assert.equal(malResult.hasUrlInHtml, false)
  assert.equal(malResult.hasEvilClass, false)
  assert.ok(malResult.buttonTypes.every(b => b.type === 'button' && b.disabled === true))
  assert.equal(malResult.badIdDropped, true)
  assert.equal(malResult.goodAttrsKept, true)
  assert.equal(malResult.unwrappedTextKept, true)

  const embeddedMatch = /\/\/ === BEGIN SHARED FRAGMENT SANITIZER[\s\S]*?\/\/ === END SHARED FRAGMENT SANITIZER ===/.exec(readerHtmlSource)
  assert.ok(embeddedMatch, 'reader.html must embed the shared fragment sanitizer block')
  const parityPage = await browser.newPage()
  await parityPage.setContent(`<!doctype html><meta charset="utf-8"><div id="out"></div>`)
  await parityPage.addScriptTag({ content: embeddedMatch[0] + '\nwindow.__embeddedSanitize = sanitizeFragment;' })
  for (const input of [sampleVol.html, extraAttacks]) {
    const a = await page.evaluate(h => window.__sanitizer.sanitizeFragmentHtml(h), input)
    const b = await parityPage.evaluate(h => {
      const d = document.createElement('div')
      d.appendChild(window.__embeddedSanitize(h))
      return d.innerHTML
    }, input)
    assert.equal(b, a, 'reader.html embedded sanitizer must match web/fragment-sanitizer.js output identically')
  }
})
