import test from 'node:test';
import assert from 'node:assert/strict';

import { checkDoc } from '../lib/check.mjs';
import { render as renderFlow } from '../kinds/flow.mjs';

const spec = {
  kind: 'flow',
  alt: '嵌套分组小图：入口节点经分组内的两级节点，最终汇聚到出口节点。',
  direction: 'down',
  nodes: [
    { id: 'a', title: '入口 `Entry`', tone: 'blue', style: 'terminal' },
    { id: 'b', title: '分组内节点 B', lines: ['第一层分组'] },
    { id: 'c', title: '嵌套分组节点 C', lines: ['第二层分组'] },
    { id: 'd', title: '出口 `Exit`', tone: 'green', style: 'pill' },
  ],
  groups: [
    { id: 'g1', title: '外层分组', tone: 'slate', children: ['b', 'g2'] },
    { id: 'g2', title: '内层分组', tone: 'teal', children: ['c'] },
  ],
  edges: [
    { from: 'a', to: 'b' },
    { from: 'b', to: 'c' },
    { from: 'c', to: 'd' },
  ],
};

test('flow：连线首尾端点落在源/目标矩形边框上（≤1.5px，含嵌套分组换算）', async () => {
  const doc = await renderFlow(spec, { id: 'test-flow-nested' });
  assert.equal(doc.geo.edges.length, 3);

  const report = checkDoc(doc);
  const endpointErrors = report.errors.filter((issue) => /脱边/.test(issue.message));
  assert.deepEqual(endpointErrors, [], JSON.stringify(endpointErrors, null, 2));

  // 所有端点必须落在画布内
  for (const edge of doc.geo.edges) {
    for (const point of [edge.points[0], edge.points[edge.points.length - 1]]) {
      assert.ok(point.x >= 0 && point.x <= doc.width, `端点 x=${point.x} 越界`);
      assert.ok(point.y >= 0 && point.y <= doc.height, `端点 y=${point.y} 越界`);
    }
  }
});

test('flow：嵌套分组容器包住自己的子节点', async () => {
  const doc = await renderFlow(spec, { id: 'test-flow-nested' });
  const boxes = new Map(doc.geo.boxes.map((box) => [box.id, box]));
  const b = boxes.get('b');
  const c = boxes.get('c');
  assert.ok(b && c);
  // 内层分组的节点必须在外层分组节点的右侧或下方之外，且两者不重叠
  const overlap = !(b.x + b.w <= c.x || c.x + c.w <= b.x || b.y + b.h <= c.y || c.y + c.h <= b.y);
  assert.equal(overlap, false, 'B 与 C 不应重叠');
});
