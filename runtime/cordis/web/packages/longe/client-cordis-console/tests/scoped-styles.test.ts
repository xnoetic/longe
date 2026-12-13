import assert from 'node:assert/strict'
import { test } from 'node:test'
import { JSDOM } from 'jsdom'
import { Context } from '@longe/cordis'
import { fileURLToPath } from 'node:url'
import { registerModuleStyle, installModuleStyles } from '../src/client/scoped-styles.ts'
import configure from '../tsdown.config.ts'

test('CSS module evaluation is inert; exact console scope owns and removes all styles', async () => {
  const dom = new JSDOM('<!doctype html><html><head></head><body></body></html>')
  const oldDocument = globalThis.document
  globalThis.document = dom.window.document
  try {
    registerModuleStyle('LanguageRow.module.css', '.language { color: red }')
    assert.equal(document.querySelectorAll('style').length, 0)
    const first = new Context()
    installModuleStyles(first)
    assert.equal(document.querySelectorAll('style[data-plugin="@longe/client-cordis-console"]').length, 1)
    await first.fiber.dispose()
    assert.equal(document.querySelectorAll('style').length, 0)
    const second = new Context()
    installModuleStyles(second)
    assert.equal(document.querySelectorAll('style').length, 1)
    await second.fiber.dispose()
    assert.equal(document.querySelectorAll('style').length, 0)
  } finally { globalThis.document = oldDocument; dom.window.close() }
})

test('the actual CSS loader registers bytes without unscoped DOM writes', async () => {
  const config = await (configure as Function)({ env: { LONGE_BUILD_FACE: 'client' } })
  const plugin = config.plugins.find((value: { name: string }) => value.name === 'console-platform-css')
  const file = fileURLToPath(new URL('../../../../packages/client/locale/src/client/LanguageRow.module.css', import.meta.url))
  const text = plugin.load('\0console-css:' + file + '.mjs') as string
  assert.match(text, /registerModuleStyle/)
  assert.doesNotMatch(text, /document\.|createElement|append\(/)
})
