// 代码符号：取标记、去标记、在源码里找。
import assert from 'node:assert/strict'
import test from 'node:test'

import { collectStrings, createSourceIndex, extractLineRefs, extractSymbols, stripSymbolMarkers } from '../lib/symbols.mjs'

test('取标记：只认带前缀的行内代码，带行号', () => {
  const text = ['状态是 `sym:LoanStatus.Overdue`，普通代码 `npm run check` 不算。', '', '错误码 `sym:LOAN:LimitExceeded`。'].join('\n')
  assert.deepEqual(extractSymbols(text, 'sym:'), [
    { symbol: 'LoanStatus.Overdue', line: 1 },
    { symbol: 'LOAN:LimitExceeded', line: 3 },
  ])
})

test('取标记：围栏代码块里的写法示例不算；只有前缀没有名字的不算', () => {
  const text = ['讲写法：前缀是 `sym:`。', '```markdown', '`sym:NotARealSymbol`', '```', '`sym:Real`'].join('\n')
  assert.deepEqual(extractSymbols(text, 'sym:'), [{ symbol: 'Real', line: 5 }])
})

test('取标记：前缀可配置，含正则元字符也按字面匹配', () => {
  assert.deepEqual(extractSymbols('`code.Foo` 与 `codexFoo`', 'code.'), [{ symbol: 'Foo', line: 1 }])
})

test('去标记：深度遍历，只去前缀', () => {
  const spec = { title: '在借 `sym:LoanStatus.OnLoan`', lines: ['`sym:A` 和 `B`'], n: 1, nested: { label: '`sym:`' } }
  assert.deepEqual(stripSymbolMarkers(spec, 'sym:'), {
    title: '在借 `LoanStatus.OnLoan`',
    lines: ['`A` 和 `B`'],
    n: 1,
    nested: { label: '`sym:`' },
  })
  assert.deepEqual(collectStrings(spec), ['在借 `sym:LoanStatus.OnLoan`', '`sym:A` 和 `B`', '`sym:`'])
})

test('行号引用：认「文件.扩展名:行号」和「#L行号」，不误伤主机端口', () => {
  const text = '见 `src/Loan.cs:42` 和 LoanService.cs#L10；服务在 example.com:8080。'
  assert.deepEqual(extractLineRefs(text, ['.cs', '.ts']).map((r) => r.ref), ['src/Loan.cs:42', 'LoanService.cs#L10'])
})

const index = createSourceIndex([
  { file: 'Loan.cs', text: 'public enum LoanStatus { OnLoan, Overdue }\npublic class LoanService { void Borrow() {} }' },
  { file: 'Errors.cs', text: 'const string LimitExceeded = "LOAN:LimitExceeded";' },
  { file: 'Other.cs', text: 'class Catalog { void Lost() {} }' },
])

test('找符号：整体出现，两侧不能是标识符字符', () => {
  assert.deepEqual(index.find('LoanStatus'), { file: 'Loan.cs', how: 'whole' })
  assert.deepEqual(index.find('LOAN:LimitExceeded'), { file: 'Errors.cs', how: 'whole' })
  assert.equal(index.find('Loan'), null, '`Loan` 不能被 `LoanStatus` 冒充')
  assert.equal(index.find('LOAN:Limit'), null)
})

test('找符号：点分符号各段要在同一个文件里', () => {
  assert.deepEqual(index.find('LoanStatus.Overdue'), { file: 'Loan.cs', how: 'segments' })
  assert.deepEqual(index.find('LoanService.Borrow()'), { file: 'Loan.cs', how: 'segments' })
  assert.equal(index.find('LoanStatus.Lost'), null, '`Lost` 只在别的文件里出现，不算')
  assert.equal(index.find('LoanStatus.Missing'), null)
})

test('找符号：不存在的符号、空符号都返回 null', () => {
  assert.equal(index.find('ReservationService'), null)
  assert.equal(index.find('  '), null)
  assert.equal(index.find('::'), null)
})
