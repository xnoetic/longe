import test from 'node:test';
import assert from 'node:assert/strict';

import { measureMarkup, measureString, parseMarkup, wrapMarkup } from '../lib/text.mjs';

test('测宽：CJK 逐字 1em，ASCII 分类宽度，含 1.04 安全余量', () => {
  const size = 10;
  assert.equal(Math.round(measureString('中', { size })), Math.round(10 * 1.04));
  // 小写 0.55em、空格 0.30em、数字 1 属窄字符 0.30em
  const expected = (0.55 * 2 + 0.3 + 0.3) * size * 1.04;
  assert.equal(Math.round(measureString('ab 1', { size })), Math.round(expected));
  // 等宽片段 ASCII 统一 0.62em
  assert.equal(Math.round(measureString('abc', { size, mono: true })), Math.round(3 * 0.62 * size * 1.04));
  // 粗体 ×1.05
  assert.ok(measureString('abc', { size, bold: true }) > measureString('abc', { size }));
});

test('行内标记：`code` 与 **粗体** 解析为独立片段', () => {
  const runs = parseMarkup('调用 `RequireAsync` 然后 **拒绝**');
  assert.deepEqual(
    runs.map((run) => [run.text, run.code, run.bold]),
    [
      ['调用 ', false, false],
      ['RequireAsync', true, false],
      [' 然后 ', false, false],
      ['拒绝', false, true],
    ],
  );
});

test('折行：中文可在字间断行，不丢字也不超宽', () => {
  const avail = 5 * 12.5 * 1.04 + 0.1;
  const src = '中文字符测试断行效果';
  const { lines } = wrapMarkup(src, avail, { size: 12.5, balance: false });
  assert.ok(lines.length >= 2, '应当折成多行');
  const plain = lines.map((line) => line.runs.map((run) => run.text).join(''));
  assert.equal(plain.join(''), src, '折行不得丢字或改字');
  for (const line of plain) {
    assert.ok(measureString(line, { size: 12.5 }) <= avail + 0.01, `行宽超出可用宽度：${line}`);
  }
});

test('折行：英文整词不断行', () => {
  const avail = 7 * 12.5 * 1.04;
  const { lines } = wrapMarkup('alpha beta gamma delta', avail, { size: 12.5 });
  assert.ok(lines.length > 1);
  const words = new Set(['alpha', 'beta', 'gamma', 'delta']);
  for (const line of lines) {
    const text = line.runs.map((run) => run.text).join('');
    for (const token of text.split(/\s+/).filter(Boolean)) {
      assert.ok(words.has(token), `单词被拆断：${token}`);
    }
  }
  const joined = lines.map((line) => line.runs.map((run) => run.text).join('')).join(' ');
  assert.equal(joined.replace(/\s+/g, ' ').trim(), 'alpha beta gamma delta');
});

test('折行：`code` 片段整体不断（未超宽时）', () => {
  const avail = 260;
  const { lines } = wrapMarkup('服务 `LoanEligibilityChecker` 五级评估', avail, { size: 12.5 });
  const codeLines = lines.filter((line) => line.runs.some((run) => run.code));
  assert.equal(codeLines.length, 1);
  const codeRun = codeLines[0].runs.find((run) => run.code);
  assert.equal(codeRun.text, 'LoanEligibilityChecker');
});

test('折行：行首禁则（标点不出现在行首）', () => {
  const avail = 6 * 12.5 * 1.04 + 0.1;
  const samples = ['一二三，四五六七八九十', '甲乙丙、丁戊己庚辛壬癸', '（一二三四）五六七八'];
  for (const sample of samples) {
    for (const balance of [false, true]) {
      const { lines } = wrapMarkup(sample, avail, { size: 12.5, balance });
      const plain = lines.map((line) => line.runs.map((run) => run.text).join(''));
      assert.equal(plain.join(''), sample);
      for (const line of plain) {
        assert.ok(!'，。、；：！？）」』】》'.includes(line[0]), `行首出现收尾标点：${line}`);
        assert.ok(!'（「『【《'.includes(line[line.length - 1]), `行尾出现开引号：${line}`);
      }
    }
  }
});

test('折行：超长无空格片段硬断且不超出可用宽度', () => {
  const avail = 120;
  const token = 'A'.repeat(60);
  const { lines, width } = wrapMarkup(token, avail, { size: 12.5 });
  assert.ok(lines.length > 1);
  assert.ok(width <= avail + 0.01, `估算宽 ${width} > ${avail}`);
  for (const line of lines) assert.ok(line.width <= avail + 0.01);
});

test('测宽：行内标记与纯文本一致', () => {
  const plain = measureString('读者 ABC 12', { size: 12.5 });
  const marked = measureMarkup('读者 ABC 12', { size: 12.5 });
  assert.equal(Math.round(plain), Math.round(marked));
});
