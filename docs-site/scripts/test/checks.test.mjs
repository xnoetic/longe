// 配置校验，以及两条检查在一个临时站点上的整体行为：
// 找不到的符号要报错、术语页过期要报错、源码目录缺失不能当成通过。
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'

import { buildGlossary } from '../build-glossary.mjs'
import { checkSymbols } from '../check-symbols.mjs'
import { loadSiteConfig, validateSiteConfig } from '../lib/site-config.mjs'

const baseConfig = () => ({
  name: '测试站',
  mark: '测',
  description: '',
  footer: '',
  themeColor: { light: '#000000', dark: '#000000' },
  collections: [
    { id: 'flows', title: '业务流转', tagline: '主线', layout: 'flow' },
    { id: 'glossary', title: '术语', tagline: '词表' },
  ],
  semantics: { dir: 'semantics', glossaryPage: 'content/glossary/index.md' },
  symbols: { marker: 'sym:', sourceDirs: ['code'], extensions: ['.cs'], ignoreDirs: ['obj'] },
})

/** 建一个临时站点：files 是 { 相对路径: 内容 }。 */
function makeSite(t, files, config = baseConfig()) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'docs-site-test-'))
  t.after(() => fs.rmSync(root, { recursive: true, force: true }))
  const all = { 'site.config.json': JSON.stringify(config), ...files }
  for (const [rel, text] of Object.entries(all)) {
    fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true })
    fs.writeFileSync(path.join(root, rel), text)
  }
  return root
}

function capture() {
  const lines = []
  const push = (line) => lines.push(String(line))
  return { lines, log: push, error: push }
}

test('配置校验：仓库自带的配置通过；常见错误逐条报出', () => {
  assert.deepEqual(validateSiteConfig(loadSiteConfig()), [])
  assert.deepEqual(validateSiteConfig(baseConfig()), [])

  const bad = baseConfig()
  bad.name = ''
  bad.collections.push({ id: 'Flows-2', title: '', tagline: '' }, { id: 'flows', title: '重复', tagline: '' })
  bad.symbols.marker = '`'
  bad.symbols.sourceDirs = []
  const problems = validateSiteConfig(bad).join('\n')
  for (const expected of [/name 必须是非空字符串/, /collections\[2\]\.id 必须匹配/, /collections\[3\]\.id 重复/, /marker 不能含反引号/, /sourceDirs 至少要有一个/]) {
    assert.match(problems, expected)
  }
})

test('符号核对：正文和图示规格里的符号都在源码里时通过', (t) => {
  const root = makeSite(t, {
    'content/flows/index.md': '入口是 `sym:LoanService.Borrow`。',
    'diagrams/specs/flows/a.json': JSON.stringify({ kind: 'flow', nodes: [{ id: 'n', title: '在借 `sym:LoanStatus.OnLoan`' }] }),
    'semantics/lending/specs/states.diagram.json': JSON.stringify({ kind: 'flow', nodes: [{ id: 'n', title: '`sym:LoanStatus`' }] }),
    'code/Loan.cs': 'enum LoanStatus { OnLoan }\nclass LoanService { void Borrow() {} }',
    'code/obj/Generated.cs': 'class Ignored {}',
  })
  const out = capture()
  assert.equal(checkSymbols({ root, ...out }), 0)
  assert.match(out.lines.at(-1), /3 个文件，3 处标记（前缀 sym:），3 个不同的符号找到，0 个错误/)
})

test('符号核对：找不到的符号报错并返回 1，指出文件和行', (t) => {
  const root = makeSite(t, {
    'content/flows/index.md': '第一行\n状态 `sym:LoanStatus.Archived` 不存在。',
    'diagrams/specs/flows/a.json': JSON.stringify({ kind: 'flow', nodes: [{ id: 'n', title: '`sym:Ignored`' }] }),
    'code/Loan.cs': 'enum LoanStatus { OnLoan }',
    'code/obj/Generated.cs': 'class Ignored {}',
  })
  const out = capture()
  assert.equal(checkSymbols({ root, ...out }), 1)
  const text = out.lines.join('\n')
  assert.match(text, /error content\/flows\/index\.md:2: 代码符号 `LoanStatus\.Archived` 在源码里找不到/)
  assert.match(text, /error diagrams\/specs\/flows\/a\.json: 代码符号 `Ignored` 在源码里找不到/, 'ignoreDirs 里的文件不算源码')
  assert.match(text, /2 个错误/)
})

test('符号核对：正文写了行号要报错', (t) => {
  const root = makeSite(t, {
    'content/flows/index.md': '实现在 `code/Loan.cs:12`。',
    'code/Loan.cs': 'enum LoanStatus { OnLoan }',
  })
  const out = capture()
  assert.equal(checkSymbols({ root, ...out }), 1)
  assert.match(out.lines.join('\n'), /正文不写行号（code\/Loan\.cs:12）/)
})

test('符号核对：源码目录不存在或为空，不能当成通过', (t) => {
  const missing = makeSite(t, { 'content/flows/index.md': '没有标记。' })
  const out = capture()
  assert.equal(checkSymbols({ root: missing, ...out }), 1)
  assert.match(out.lines.join('\n'), /源码目录不存在：code/)

  const empty = makeSite(t, { 'content/flows/index.md': '没有标记。', 'code/readme.txt': '不是源码' })
  const out2 = capture()
  assert.equal(checkSymbols({ root: empty, ...out2 }), 1)
  assert.match(out2.lines.join('\n'), /源码目录里没有扩展名为 \.cs 的文件/)
})

test('术语页：生成后核对通过；词表改了没重新生成，核对报错', (t) => {
  const root = makeSite(t, {
    'semantics/glossary.md': '# 全局\n\n| 编号 | 词 |\n| --- | --- |\n| T-1 | 读者 |\n',
    'semantics/lending/01-glossary.md': '# 借阅\n\n| 编号 | 词 |\n| --- | --- |\n| T-1 | 借阅 |\n| T-2 | 应还日 |\n',
  })
  const out = capture()
  assert.equal(buildGlossary({ root, check: true, ...out }), 1, '还没生成时核对不通过')
  assert.match(out.lines.join('\n'), /术语页还没有生成/)

  assert.equal(buildGlossary({ root, ...capture() }), 0)
  const page = fs.readFileSync(path.join(root, 'content/glossary/index.md'), 'utf8')
  assert.ok(page.indexOf('## 全局') < page.indexOf('## 借阅'), '项目级词表排最前')
  assert.match(page, /来源：`semantics\/lending\/01-glossary\.md`/)

  const ok = capture()
  assert.equal(buildGlossary({ root, check: true, ...ok }), 0)
  assert.match(ok.lines.join('\n'), /2 份词表，3 个词/)

  fs.appendFileSync(path.join(root, 'semantics/lending/01-glossary.md'), '| T-3 | 续借 |\n')
  const stale = capture()
  assert.equal(buildGlossary({ root, check: true, ...stale }), 1)
  assert.match(stale.lines.join('\n'), /术语页与语义包的词表不一致/)
})

test('术语页：语义包目录不存在时报错', (t) => {
  const root = makeSite(t, {})
  const out = capture()
  assert.equal(buildGlossary({ root, ...out }), 1)
  assert.match(out.lines.join('\n'), /语义包目录不存在：semantics/)
})
