import test from 'node:test';
import assert from 'node:assert/strict';

import { render as renderFlow } from '../kinds/flow.mjs';
import { render as renderSteps } from '../kinds/steps.mjs';
import { render as renderMatrix } from '../kinds/matrix.mjs';
import { render as renderSequence } from '../kinds/sequence.mjs';
import { render as renderLayers } from '../kinds/layers.mjs';
import { checkDoc } from '../lib/check.mjs';

const stepsSpec = {
  kind: 'steps',
  alt: '确定性测试用例：两步管线，含子项、结果分支与旁注。',
  steps: [
    { title: '第一步 `Probe`', lines: ['读取输入并校验'], aside: '零业务写事务' },
    {
      title: '第二步 `Commit`',
      items: [{ text: '原子提交' }, { text: '写审计' }],
      branches: [
        { when: '失败', then: '回滚', tone: 'red' },
        { when: '成功', then: '签发收据', tone: 'green' },
      ],
      connector: '重试',
    },
  ],
  start: { title: '起点', tone: 'blue' },
  end: { title: '完成', tone: 'green' },
};

const flowSpec = {
  kind: 'flow',
  alt: '确定性测试用例：四个节点与三条连线的小型流程图。',
  nodes: [
    { id: 'a', title: 'A', tone: 'blue', style: 'terminal' },
    { id: 'b', title: 'B', lines: ['说明一', '说明二'] },
    { id: 'c', title: 'C', tone: 'amber', style: 'note' },
    { id: 'd', title: 'D', tone: 'green', style: 'pill' },
  ],
  groups: [{ id: 'g', title: '分组', children: ['b', 'c'] }],
  edges: [
    { from: 'a', to: 'b', label: '进入' },
    { from: 'b', to: 'c', style: 'dashed' },
    { from: 'g', to: 'd', tone: 'green', label: '结果' },
  ],
};

test('steps：同一规格渲染两次逐字节一致', () => {
  const first = renderSteps(stepsSpec, { id: 'test-steps' }).toSvg();
  const second = renderSteps(stepsSpec, { id: 'test-steps' }).toSvg();
  assert.equal(first, second);
});

test('flow：同一规格渲染两次逐字节一致（ELK 布局确定性）', async () => {
  const first = (await renderFlow(flowSpec, { id: 'test-flow' })).toSvg();
  const second = (await renderFlow(flowSpec, { id: 'test-flow' })).toSvg();
  assert.equal(first, second);
});

test('输出结构：契约要求的根元素、id 前缀与分组', () => {
  const svg = renderSteps(stepsSpec, { id: 'test-steps' }).toSvg();
  assert.match(svg, /^<svg xmlns="http:\/\/www\.w3\.org\/2000\/svg" id="test-steps" class="dg dg--steps"/);
  assert.match(svg, /aria-labelledby="test-steps-title test-steps-desc" data-dg-version="1"/);
  assert.match(svg, /<title id="test-steps-title">/);
  assert.match(svg, /<desc id="test-steps-desc">/);
  assert.match(svg, /<g class="dg-pulses">/);
  assert.match(svg, /class="dg-node" data-dg-node="s0"/);
  assert.match(svg, /class="dg-line dg-draw[ "]/);
  assert.match(svg, /pathLength="1"/);
  // 所有 id 都带图 ID 前缀
  for (const match of svg.matchAll(/\sid="([^"]+)"/g)) {
    assert.ok(match[1] === 'test-steps' || match[1].startsWith('test-steps-'), `id ${match[1]} 缺少前缀`);
  }
  // 不用 <marker>
  assert.ok(!svg.includes('<marker'));
});

test('flow：箭头是独立 path，不用 <marker>', async () => {
  const svg = (await renderFlow(flowSpec, { id: 'test-flow' })).toSvg();
  assert.ok(!svg.includes('<marker'));
  assert.match(svg, /class="dg-arrow dg-in"/);
  assert.match(svg, /class="dg-elabel dg-in"/);
});

test('matrix：span 布局与数字格式稳定', () => {
  const spec = {
    kind: 'matrix',
    alt: '确定性测试用例：两列一行的矩阵，含跨列单元格。',
    columns: [{ title: 'A' }, { title: 'B', weight: 2 }],
    rows: [{ cells: [{ text: '跨列', span: 2 }] }],
  };
  const svg = renderMatrix(spec, { id: 'test-matrix' }).toSvg();
  assert.equal(svg, renderMatrix(spec, { id: 'test-matrix' }).toSvg());
  assert.match(svg, /viewBox="0 0 760 \d+"/);
});

test('sequence：自调用与状态胶囊可渲染且确定', () => {
  const spec = {
    kind: 'sequence',
    alt: '确定性测试用例：两参与方一次自调用与一次状态迁移。',
    actors: [
      { id: 'a', title: 'A' },
      { id: 'b', title: 'B' },
    ],
    messages: [
      { from: 'a', to: 'a', label: '自调用', state: 'Ready' },
      { from: 'a', to: 'b', label: '投递', style: 'dashed', tone: 'teal' },
    ],
  };
  const svg = renderSequence(spec, { id: 'test-sequence' }).toSvg();
  assert.equal(svg, renderSequence(spec, { id: 'test-sequence' }).toSvg());
  assert.match(svg, /class="dg-pulse"/);
});

test('layers：金字塔 + 子卡片 + 层间连线，子卡片是独立 .dg-node', () => {
  const spec = {
    kind: 'layers',
    alt: '确定性测试用例：两层金字塔，底层拆分两块子卡片并带层间连线。',
    shape: 'pyramid',
    order: 'bottom-up',
    width: 700,
    layers: [
      { title: '上层', items: ['`A`', '`B`'], note: '说明一\n`script.sh`' },
      {
        title: '下层',
        columns: [
          { title: '左块', lines: ['第一块'] },
          { title: '右块', lines: ['第二块'], tone: 'teal' },
        ],
        tone: 'blue',
      },
    ],
    links: [{ from: 0, to: 1, label: '向下', fromColumn: 0, toColumn: 1 }],
  };
  const doc = renderLayers(spec, { id: 'test-layers' });
  const svg = doc.toSvg();
  assert.equal(svg, renderLayers(spec, { id: 'test-layers' }).toSvg());
  assert.match(svg, /data-dg-node="l1c0"/);
  assert.match(svg, /data-dg-node="l1c1"/);
  const report = checkDoc(doc);
  assert.deepEqual(report.errors, [], JSON.stringify(report.errors, null, 2));
});
