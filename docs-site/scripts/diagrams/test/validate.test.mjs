import test from 'node:test';
import assert from 'node:assert/strict';

import { formatIssue, validateSpec } from '../lib/validate.mjs';

const base = {
  kind: 'flow',
  alt: '一个足够长的图示说明文字，用于满足最少二十字的要求。',
  nodes: [
    { id: 'a', title: '节点 A' },
    { id: 'b', title: '节点 B' },
  ],
  edges: [{ from: 'a', to: 'b' }],
};

const messages = (result) => result.errors.map(formatIssue);

test('未知字段报错并带 JSON 路径', () => {
  const spec = structuredClone(base);
  spec.nodes[0].titel = '拼错的字段';
  const result = validateSpec(spec, { file: 'specs/tech/x.json' });
  assert.equal(result.errors.length, 1);
  assert.equal(messages(result)[0], 'specs/tech/x.json: nodes[0].titel 未知字段 "titel"');
});

test('错误 tone 报错并带合法值集合', () => {
  const spec = structuredClone(base);
  spec.nodes[0].tone = 'purple';
  const result = validateSpec(spec, { file: 'specs/tech/x.json' });
  assert.equal(result.errors.length, 1);
  assert.match(messages(result)[0], /nodes\[0\]\.tone 非法值 "purple"/);
  assert.match(messages(result)[0], /navy/);
});

test('悬空连线端点报错', () => {
  const spec = structuredClone(base);
  spec.edges.push({ from: 'a', to: 'ghost' });
  const result = validateSpec(spec, { file: 'specs/tech/x.json' });
  assert.ok(result.errors.some((issue) => /edges\[1\]\.to 悬空端点 "ghost"/.test(formatIssue(issue))));
});

test('matrix 行 span 之和必须等于列数', () => {
  const spec = {
    kind: 'matrix',
    alt: '一个足够长的矩阵说明文字，用于满足最少二十字的要求。',
    columns: [{ title: 'A' }, { title: 'B' }],
    rows: [{ cells: [{ text: 'x', span: 2 }, { text: 'y' }] }],
  };
  const result = validateSpec(spec, { file: 'specs/dev/x.json' });
  assert.ok(result.errors.some((issue) => /rows\[0\]\.cells span 之和 3 与列数 2 不符/.test(formatIssue(issue))));
});

test('文本里的 ASCII 框线字符被拒绝', () => {
  const spec = structuredClone(base);
  spec.nodes[0].title = '├─ 节点 A';
  const result = validateSpec(spec, { file: 'specs/tech/x.json' });
  assert.ok(result.errors.some((issue) => /禁止使用 ASCII 框线字符/.test(formatIssue(issue))));
});

test('alt 过短被拒绝；组合 id 重复被拒绝', () => {
  const spec = structuredClone(base);
  spec.alt = '太短';
  spec.nodes[1].id = 'a';
  const result = validateSpec(spec, { file: 'specs/tech/x.json' });
  assert.ok(messages(result).some((text) => /alt 长度必须 ≥ 20/.test(text)));
  assert.ok(messages(result).some((text) => /nodes\[1\]\.id id "a" 重复/.test(text)));
});

test('未知 kind 直接失败', () => {
  const result = validateSpec({ kind: 'diagram', alt: 'x'.repeat(30) });
  assert.equal(result.errors.length, 1);
  assert.match(formatIssue(result.errors[0]), /非法值 "diagram"/);
});

test('合法的 flow 规格没有错误', () => {
  const result = validateSpec(structuredClone(base), { file: 'specs/tech/x.json' });
  assert.deepEqual(result.errors, []);
});
