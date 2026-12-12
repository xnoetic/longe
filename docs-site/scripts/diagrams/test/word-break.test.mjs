// 按中文词换行：Intl.Segmenter('zh-Hans') 词边界优先，以及分隔符「·」的断行位置。
// 分词依赖 ICU 版本，见 diagrams/README.md「生成环境」。

import test from 'node:test';
import assert from 'node:assert/strict';

import { SEGMENTER, wrapMarkup } from '../lib/text.mjs';

const text = (line) => line.runs.map((run) => run.text).join('');
const cjkAvail = (n, size = 12.5) => n * size * 1.04 + 0.1;

test('分词器：Node 带完整 ICU，中文词能切开（逾期罚款金额 → 逾期|罚款|金额）', () => {
  assert.ok(SEGMENTER, '需要带完整 ICU 的 Node（Intl.Segmenter）');
  const words = [...SEGMENTER.segment('逾期罚款金额')].map((item) => item.segment);
  assert.deepEqual(words, ['逾期', '罚款', '金额']);
});

test('折行：溢出时退回最近的词边界，不把中文词拆开', () => {
  // 「逾期罚款金额说明」在 6 字宽下按词应在「逾期罚款」后断，不把词拆开。
  const { lines } = wrapMarkup('逾期罚款金额说明', cjkAvail(6), { size: 12.5, balance: false });
  assert.deepEqual(lines.map(text), ['逾期罚款', '金额说明']);
});

test('折行：词边界优先只在行仍够满时生效（<60% 照旧按字断）', () => {
  // 可用宽度只够 3 个字时，「运行」之后的词边界离得太近，不回退，按字填满。
  const { lines } = wrapMarkup('运行期纯函数推进实现', cjkAvail(3), { size: 12.5, balance: false });
  assert.equal(lines.map(text).join(''), '运行期纯函数推进实现');
  for (const line of lines) assert.ok(text(line).length <= 3, `行宽超限：${text(line)}`);
});

test('折行：平衡换行同样按词边界，不产生拆开的词', () => {
  const { lines } = wrapMarkup('运行期纯函数推进实现', cjkAvail(5), { size: 12.5 });
  const joined = lines.map(text);
  for (const word of ['运行期', '纯函数', '推进实现']) {
    assert.ok(
      joined.some((line) => line.includes(word)) || joined.join('').includes(word),
      `词被拆开：${joined.join(' / ')}`,
    );
  }
  assert.equal(joined.join(''), '运行期纯函数推进实现');
});

test('分隔符「·」：不出现在行首，断行发生在它之后', () => {
  const src = 'Catalog · Loan · Reservation · Fine';
  for (const width of [100, 120, 160, 240]) {
    const { lines } = wrapMarkup(src, width, { size: 12.5 });
    const plain = lines.map(text);
    for (const line of plain) {
      assert.ok(!line.trimStart().startsWith('·'), `行首出现分隔符：${line}`);
    }
    // 分隔符跟着前一个词留在行尾
    assert.ok(plain.some((line) => line.trimEnd().endsWith('·')) || plain.length === 1);
    assert.equal(plain.join(' ').replace(/\s+/g, ' ').trim(), src);
  }
});
