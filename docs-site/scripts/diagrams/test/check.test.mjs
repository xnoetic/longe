import test from 'node:test';
import assert from 'node:assert/strict';

import { checkDoc } from '../lib/check.mjs';
import { Doc } from '../lib/svg.mjs';

function makeDoc() {
  const doc = new Doc({ id: 'test-check', kind: 'flow', alt: '几何自检用例', width: 400, height: 300 });
  doc.addNode({
    id: 'n1',
    delay: 0,
    prims: [
      { t: 'rect', x: 100, y: 100, w: 120, h: 60, rx: 8, fill: '#fff' },
      {
        t: 'text',
        x: 112,
        y: 110,
        lines: [{ runs: [{ text: '标题', code: false, bold: false }], width: 30 }],
        lh: 18,
        size: 14,
        est: 30,
        avail: 96,
      },
    ],
  });
  doc.geo.boxes.push({ id: 'n1', x: 100, y: 100, w: 120, h: 60, container: 'root' });
  return doc;
}

test('节点内图元越界（局部坐标没加偏移）会被抓到', () => {
  const doc = makeDoc();
  const clean = checkDoc(doc);
  assert.deepEqual(clean.errors, []);

  doc.geo.prims.get('n1').push({ t: 'text', x: 4, y: 6, lines: [{ runs: [{ text: 'x', code: false, bold: false }], width: 10 }], lh: 18, est: 10 });
  const report = checkDoc(doc);
  assert.equal(report.errors.length, 1);
  assert.match(report.errors[0].message, /节点 n1 内 text .* 越界/);
});

test('连线端点脱边会被抓到', () => {
  const doc = makeDoc();
  doc.geo.edges.push({
    from: 'n1',
    to: 'n1',
    points: [
      { x: 110, y: 190 },
      { x: 110, y: 250 },
    ],
  });
  const report = checkDoc(doc);
  assert.ok(report.errors.some((issue) => /起点脱边/.test(issue.message)));
});

test('同一容器内节点重叠会被抓到', () => {
  const doc = makeDoc();
  doc.geo.boxes.push({ id: 'n2', x: 150, y: 130, w: 120, h: 60, container: 'root' });
  const report = checkDoc(doc);
  assert.ok(report.errors.some((issue) => /重叠/.test(issue.message)));
});

test('文字估算宽度超出容器会被抓到', () => {
  const doc = makeDoc();
  doc.geo.texts.push({ owner: 'n1', avail: 50, est: 80, sample: '很长的文字' });
  const report = checkDoc(doc);
  assert.ok(report.errors.some((issue) => /文字溢出/.test(issue.message)));
});

test('flow 画布宽度 > 1000 报错、> 840 告警', () => {
  const doc = makeDoc();
  doc.width = 1100;
  doc.height = 300;
  assert.ok(checkDoc(doc).errors.some((issue) => /超过 1000px/.test(issue.message)));
  doc.width = 900;
  assert.ok(checkDoc(doc).warnings.some((issue) => /超过 840px/.test(issue.message)));
});
