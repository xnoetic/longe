// 分层图连接标签：标签按行数定高、宽度不超出层内边距、层间距按整块高度撑开。

import test from 'node:test';
import assert from 'node:assert/strict';

import { checkDoc } from '../lib/check.mjs';
import { linkLabelBlock, render as renderLayers } from '../kinds/layers.mjs';

const LABEL = '受控 MCP 网关 / Outbox 秒级撤权与事件流，并与实时验签、多维权限求交、决策动作拦截待批共用同一条链路';
const SUB = ['实时验签 · 多维权限求交 · 决策动作拦截待批'];

test('linkLabelBlock：按实际行数定高，宽度不超过可用宽度', () => {
  const block = linkLabelBlock({ label: LABEL, lines: SUB }, 240);
  assert.ok(block.label);
  assert.ok(block.label.lines.length >= 2, '窄栏下长标签应换行');
  assert.equal(block.labelH, block.label.lines.length * 15 + 6);
  assert.ok(block.label.width <= 240, `标签宽 ${block.label.width} 超出可用宽度`);
  assert.equal(block.subLines.length >= 1, true);
  assert.ok(block.blockH >= block.labelH + block.subH);
  assert.ok(block.gap >= block.blockH + 24, '层间距必须容纳整块标签并给箭头留出余量');
  assert.ok(block.gap >= 64, '带连线的层间距不得小于最小间距');
});

test('linkLabelBlock：单行标签保持最小 20px 高', () => {
  const block = linkLabelBlock({ label: '`POST` 请求' }, 400);
  assert.equal(block.label.lines.length, 1);
  assert.equal(block.labelH, block.label.lines.length * 15 + 6);
  assert.ok(block.labelH >= 20);
});

test('layers：两行标签的框按两行高绘制，且不压住下一层', async () => {
  const spec = {
    kind: 'layers',
    alt: '分层连接用例：两层之间带两行标签与副标签，标签框按行数撑高，不覆盖下一层方框。',
    layers: [
      { title: '上层', lines: ['运行时平面'], tone: 'blue' },
      { title: '下层', lines: ['控制面'], tone: 'navy' },
    ],
    links: [{ from: 0, to: 1, label: LABEL, lines: SUB, tone: 'navy', arrow: 'end' }],
  };
  const doc = await renderLayers(spec, { id: 'test-layers-link' });
  const avail = 760 - 24 * 2 - 20 * 2;
  const block = linkLabelBlock(spec.links[0], avail);

  assert.equal(doc.geo.labels.length, 1);
  const label = doc.geo.labels[0];
  assert.ok(Math.abs(label.h - block.labelH) < 0.6, `标签框高 ${label.h} 与行数不一致（应为 ${block.labelH}）`);

  const [upper, lower] = doc.geo.boxes.filter((box) => /^l\d$/.test(box.id)).sort((a, b) => a.y - b.y);
  assert.ok(label.y >= upper.y + upper.h, '标签不能压住上层');
  assert.ok(label.y + label.h <= lower.y, '标签不能压住下层');

  const report = checkDoc(doc);
  assert.deepEqual(report.errors, [], JSON.stringify(report.errors, null, 2));
  assert.deepEqual(
    report.warnings.filter((issue) => /标签压住节点/.test(issue.message)),
    [],
    '标签与副标签都不得压线',
  );
});

test('layers：没有连线的层间用正常小间距', async () => {
  const spec = {
    kind: 'layers',
    alt: '无连线分层用例：两层之间没有连接线，间距应按常规小间距而不是留出连线空间。',
    layers: [
      { title: '上层', tone: 'blue' },
      { title: '下层', tone: 'navy' },
    ],
  };
  const doc = await renderLayers(spec, { id: 'test-layers-gap' });
  const [upper, lower] = doc.geo.boxes.filter((box) => /^l\d$/.test(box.id)).sort((a, b) => a.y - b.y);
  assert.ok(lower.y - (upper.y + upper.h) <= 16, `无连线层间距 ${lower.y - (upper.y + upper.h)} 过大`);
});
