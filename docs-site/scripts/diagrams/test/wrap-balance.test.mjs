// 换行质量：末行孤字的平衡换行与避头尾（README §6「行内标记」之后的排版约定）。

import test from 'node:test';
import assert from 'node:assert/strict';

import { shouldBalanceLines, wrapMarkup } from '../lib/text.mjs';

const text = (line) => line.runs.map((run) => run.text).join('');
const cjkAvail = (n, size = 12.5) => n * size * 1.04 + 0.1;
const atom = (w, unit = '中') => ({ unit, code: false, bold: false, w });

test('平衡换行：末行只剩两个字时重排，且不增加行数', () => {
  const avail = cjkAvail(5);
  const src = '运行期纯函数推进实现';
  const greedy = wrapMarkup(src, avail, { size: 12.5, balance: false });
  assert.equal(greedy.lines.length, 3);
  assert.equal(text(greedy.lines[2]), '实现');

  const balanced = wrapMarkup(src, avail, { size: 12.5 });
  assert.equal(balanced.lines.length, 3, '平衡换行不得增加行数');
  assert.equal(text(balanced.lines[2]), '推进实现');
  assert.equal(text(balanced.lines[0]) + text(balanced.lines[1]) + text(balanced.lines[2]), src, '不得丢字');
  assert.ok(balanced.width <= avail + 0.01, `平衡后行宽 ${balanced.width} 超出可用 ${avail}`);
});

test('平衡换行：词边界优先已让贪心末行足够宽，平衡换行保持行数不变', () => {
  const avail = cjkAvail(6);
  const src = '一二三四五六七';
  const greedy = wrapMarkup(src, avail, { size: 12.5, balance: false });
  const balanced = wrapMarkup(src, avail, { size: 12.5 });
  assert.equal(balanced.lines.length, greedy.lines.length);
  assert.ok(text(balanced.lines[balanced.lines.length - 1]).length >= 3, '末行不得只剩一两个字');
});

test('平衡换行：末行本来就够宽时保持贪心结果（不无谓重排）', () => {
  const avail = cjkAvail(7);
  const src = '一二三四五六七八九十十一';
  const greedy = wrapMarkup(src, avail, { size: 12.5, balance: false });
  const balanced = wrapMarkup(src, avail, { size: 12.5 });
  assert.deepEqual(
    balanced.lines.map(text),
    greedy.lines.map(text),
    '末行宽度超过最宽行 25% 时不应重排',
  );
});

test('平衡换行：行首仍是收尾标点、行尾仍是开引号时不出现', () => {
  const avail = cjkAvail(5);
  const samples = ['一二三，四五六七', '（一二三四）五六', '甲乙丙、丁戊己庚辛'];
  for (const sample of samples) {
    const { lines } = wrapMarkup(sample, avail, { size: 12.5 });
    for (const line of lines) {
      const plain = text(line);
      assert.ok(!'，。、；：！？）」』】》'.includes(plain[0]), `行首出现收尾标点：${plain}`);
      assert.ok(!'（「『【《'.includes(plain[plain.length - 1]), `行尾出现开引号：${plain}`);
    }
  }
});

test('平衡换行：优先在空格断行，不把中文词拆开', () => {
  // 可用宽度只差一点就能放下后半句时，应在空格处断开而不是切汉字。
  const { lines } = wrapMarkup('运行期 `WorkflowGraphReducer` 纯函数推进', 300, { size: 12.5 });
  const joined = lines.map(text).join('|');
  assert.ok(!joined.includes('纯函|数'), `中文词被拆开：${joined}`);
});

test('shouldBalanceLines：末行 ≤2 个原子或宽度不足最宽行 25% 才触发', () => {
  assert.equal(shouldBalanceLines([[atom(50), atom(50)], [atom(20)]]), true);
  assert.equal(shouldBalanceLines([[atom(50), atom(50)], [atom(5)]]), true);
  assert.equal(shouldBalanceLines([[atom(50), atom(50), atom(50)], [atom(30), atom(30), atom(30)]]), false);
  assert.equal(shouldBalanceLines([[atom(50)]]), false);
});
