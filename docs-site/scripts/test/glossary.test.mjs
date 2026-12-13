// 术语页生成：拆词表、嵌进页面、渲染全文。
import assert from 'node:assert/strict'
import test from 'node:test'

import { countTerms, embedGlossaryBody, renderGlossaryPage, splitGlossary } from '../build-glossary.mjs'

test('拆词表：第一个一级标题当节名，front matter 去掉', () => {
  assert.deepEqual(splitGlossary('---\nowner: x\n---\n# 借阅\n\n| 编号 | 词 |\n'), { title: '借阅', body: '\n| 编号 | 词 |\n' })
  assert.deepEqual(splitGlossary('| 编号 | 词 |\n'), { title: null, body: '| 编号 | 词 |\n' })
})

test('嵌入：标题降一级，围栏里的 # 不动，语义包内的相对链接只留文字', () => {
  const body = ['## 核心词', '见[规则](03-rules.md#r-1)和[外部资料](https://example.org/a)、[本页](#核心词)。', '```', '## 不是标题', '```', '###### 最深'].join('\n')
  assert.equal(
    embedGlossaryBody(body),
    ['### 核心词', '见规则和[外部资料](https://example.org/a)、[本页](#核心词)。', '```', '## 不是标题', '```', '###### 最深'].join('\n'),
  )
})

test('数词：只数表格里以 T-<序号> 开头的行', () => {
  assert.equal(countTerms('| 编号 | 词 |\n| --- | --- |\n| T-1 | 读者 |\n|T-2| 借阅 |\n| R-1 | 不是词 |\n正文里提到 T-3'), 2)
})

test('渲染：front matter、生成说明、各节按给定顺序', () => {
  const page = renderGlossaryPage({
    title: '术语',
    description: '每个词是什么、不是什么',
    sections: [
      { title: '项目级词表', from: 'semantics/glossary.md', body: '| T-1 | 读者 |' },
      { title: '借阅', from: 'semantics/lending/01-glossary.md', body: '| T-1 | 借阅 |' },
    ],
  })
  assert.ok(page.startsWith('---\ntitle: 术语\ndescription: 每个词是什么、不是什么\norder: 1\n---\n'))
  assert.match(page, /不要直接改/)
  assert.ok(page.indexOf('## 项目级词表') < page.indexOf('## 借阅'))
  assert.match(page, /来源：`semantics\/lending\/01-glossary\.md`/)
  assert.ok(page.endsWith('\n'))
})

test('渲染：没有词表时写明是空的', () => {
  assert.match(renderGlossaryPage({ title: '术语', description: '', sections: [] }), /语义包里还没有词表。/)
})
