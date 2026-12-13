// 流转页固定结构的检查。
import assert from 'node:assert/strict'
import test from 'node:test'

import { FLOW_SECTIONS, checkFlowPage, firstTable, splitSections } from '../lib/flow-page.mjs'

const good = `
## 这条主线解决什么

读者把书借走，到归还为止。

## 流转图

![借阅的状态机：借出后进入在借，归还后结束。](assets/diagrams/lending-loan-states.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 借出 | 馆员 | 扫条码 | 状态是在借 | 副本不在架：\`sym:LOAN:CopyUnavailable\` |

## 对应的规则

| 规则 | 说的是什么 |
| --- | --- |
| R-2 | 副本在架才能借 |

## 实现入口

\`sym:LoanService.Borrow\`

## 相关主线

五节之后可以再加别的。
`

const check = (body) => checkFlowPage(body, { marker: 'sym:' })

test('按模板写的流转页通过', () => {
  assert.deepEqual(check(good), [])
  assert.deepEqual(splitSections(good).map((s) => s.title), [...FLOW_SECTIONS, '相关主线'])
})

test('标题缺失或顺序不对：报出应有的顺序', () => {
  const swapped = good.replace('## 步骤', '## 临时').replace('## 对应的规则', '## 步骤').replace('## 临时', '## 对应的规则')
  const problems = check(swapped)
  assert.equal(problems.length, 1)
  assert.match(problems[0], /必须依次是：这条主线解决什么 → 流转图 → 步骤 → 对应的规则 → 实现入口/)
  assert.match(check('只有一段话')[0], /没有二级标题/)
})

test('围栏代码块里的 ## 不算标题', () => {
  const fenced = good.replace('读者把书借走，到归还为止。', '读者把书借走。\n\n```markdown\n## 流转图\n```')
  assert.deepEqual(check(fenced), [])
})

test('各节缺东西时分别报出', () => {
  assert.match(check(good.replace(/!\[[^\n]*\n/, '图以后再补。\n'))[0], /「流转图」一节要有至少一张由规格生成的图/)
  assert.match(check(good.replace('| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |', '| 步骤 | 谁 | 动作 | 结果 | 失败与恢复 |'))[0], /步骤表的列必须依次是/)
  assert.match(check(good.replace('| R-2 | 副本在架才能借 |', '| 无 | 副本在架才能借 |'))[0], /规则编号/)
  assert.match(check(good.replace('`sym:LoanService.Borrow`', '`LoanService.Borrow`'))[0], /至少一个标记过的代码符号/)
  assert.match(check(good.replace('读者把书借走，到归还为止。', '【待填：谁，为了什么】'))[0], /没写完/)
})

test('取一节里的第一张表', () => {
  assert.deepEqual(firstTable('前言\n\n| 甲 | 乙 |\n| --- | --- |\n| 1 | 2 |\n| 3 | 4 |\n\n后记'), {
    header: ['甲', '乙'],
    rows: [['1', '2'], ['3', '4']],
  })
  assert.equal(firstTable('没有表'), null)
})
