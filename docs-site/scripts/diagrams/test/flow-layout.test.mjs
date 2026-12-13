import test from 'node:test';
import assert from 'node:assert/strict';

import { render as renderFlow, __internal } from '../kinds/flow.mjs';
import { checkDoc, checkEdgeLabels, checkTableCells } from '../lib/check.mjs';
import { measureString } from '../lib/text.mjs';

const labelSpec = {
  kind: 'flow',
  alt: '连线标签用例：两个状态节点之间一来一回两条边，标签较长且需要换行。',
  direction: 'down',
  nodes: [
    { id: 'a', title: '`Setup` 初始空库', lines: ['未注册时查询返回 null'], tone: 'slate', width: 240 },
    { id: 'b', title: '`Demo` 沙盘演示态', lines: ['已加载演示数据包'], tone: 'amber', width: 240 },
  ],
  edges: [
    { from: 'a', to: 'b', label: '`InstallDemoAsync`：装演示数据并校验资产清单', tone: 'amber' },
    { from: 'b', to: 'a', label: '`UninstallDemoAsync`：合格备份 + 逆序软删', tone: 'slate', style: 'dashed' },
  ],
};

const tableSpec = {
  kind: 'flow',
  alt: '表格节点用例：键列含长标识符，值列需要换行，徽标单独占一列。',
  direction: 'down',
  nodes: [
    {
      id: 't',
      title: '`sys_demo_installations`',
      rows: [
        { key: 'id', value: '批次主键' },
        { key: 'installed_at', value: '安装时间戳', tone: 'amber', tag: '备份必须晚于它' },
        { key: 'installation_id', value: '回指安装批次' },
        { key: 'batch_label', value: '数据集标识，如 `org-basics-v1` 与更长的说明文字' },
      ],
      style: 'table',
      tone: 'navy',
      width: 320,
    },
  ],
  edges: [],
};

test('表格节点：键 / 值 / 徽标三列不重叠且文字不溢出', async () => {
  const doc = await renderFlow(tableSpec, { id: 'test-table' });
  const cells = doc.geo.tableCells;
  assert.equal(cells.length, 4);
  for (const cell of cells) {
    assert.ok(cell.key && cell.value, '每行都应有序号列与值列');
    assert.ok(cell.key.x + cell.key.w <= cell.value.x + 0.5, '键列与值列不得重叠');
    if (cell.tag) assert.ok(cell.value.x + cell.value.w <= cell.tag.x + 0.5, '值列与徽标列不得重叠');
    assert.equal(checkTableCells({ geo: { tableCells: [cell] } }).errors.length, 0);
  }
  const report = checkDoc(doc);
  assert.deepEqual(report.errors, [], JSON.stringify(report.errors, null, 2));
});

test('表格节点：键列按最长键（等宽宽度）加宽，长值不被硬拆', async () => {
  const doc = await renderFlow(tableSpec, { id: 'test-table' });
  const cell = doc.geo.tableCells.find((item) => item.row === 'installation_id');
  const keyWidth = measureString('installation_id', { size: 12, mono: true });
  assert.ok(cell.key.w >= Math.round(keyWidth), `键列 ${cell.key.w} 应不小于最长键 ${keyWidth}`);
  const node = doc.geo.boxes.find((box) => box.id === 't');
  assert.ok(node.w > 320, '表格节点应在需要时加宽到请求宽度以上');
});

test('连线标签：一来一回两条边分置两侧，不重叠、不越画布、最多两行', async () => {
  const doc = await renderFlow(labelSpec, { id: 'test-labels' });
  const labels = doc.geo.labels;
  assert.equal(labels.length, 2);
  for (const label of labels) {
    assert.ok(label.x >= 0 && label.y >= 0, '标签不得超出画布左上');
    assert.ok(label.x + label.w <= doc.width && label.y + label.h <= doc.height, '标签不得超出画布右下');
    assert.ok(label.h <= 2 * 15 + 6 + 0.5, `标签高度 ${label.h} 超过两行`);
  }
  const [first, second] = labels;
  const overlap =
    first.x < second.x + second.w && second.x < first.x + first.w && first.y < second.y + second.h && second.y < first.y + first.h;
  assert.equal(overlap, false, '两条边的标签不得重叠');
  assert.deepEqual(checkEdgeLabels(doc).errors, []);
});

test('连线标签：长标签最多换两行（靠加宽而不是截断）', () => {
  const short = __internal.labelLayout('短标签');
  assert.equal(short.lines.length, 1);
  const long = __internal.labelLayout('`UninstallDemoAsync`：合格备份 + 逆序软删 + 还有更长的补充说明');
  assert.ok(long.lines.length <= 2, `实际 ${long.lines.length} 行`);
  const text = long.lines.map((line) => line.runs.map((run) => run.text).join('')).join('');
  assert.ok(text.includes('补充说明'), '标签文字不得被截断');
});

test('节点标题：标题型节点在画布预算内加宽，标题放一行', async () => {
  const spec = {
    kind: 'flow',
    alt: '标题宽度用例：窄节点声明宽度不足以放下标题，渲染时应在预算内加宽。',
    direction: 'down',
    nodes: [
      { id: 'job', title: '`PushDeliveryPollingJob` 轮询', tone: 'blue', width: 150 },
      { id: 'next', title: '短事务 `CAS` 认领', tone: 'violet', width: 200 },
    ],
    edges: [{ from: 'job', to: 'next' }],
  };
  const doc = await renderFlow(spec, { id: 'test-title' });
  const box = doc.geo.boxes.find((item) => item.id === 'job');
  assert.ok(box.w > 150, `标题型节点应加宽，实际 ${box.w}`);
  assert.ok(box.w >= measureString('PushDeliveryPollingJob', { size: 14, mono: true }), '加宽后应能放下代码片段');
});

test('分组扇入：分组 id 作为连线端点，成员排成一列而不是阶梯', async () => {
  const spec = {
    kind: 'flow',
    alt: '分组扇入用例：分组内四个成员没有内部连线，整组连一条边到下游节点。',
    direction: 'down',
    nodes: [
      { id: 'm1', title: '`TestClock`', style: 'pill', width: 140 },
      { id: 'm2', title: '`TestDistributedCache`', style: 'pill', width: 180 },
      { id: 'm3', title: '`CapturingLocalEventBus`', style: 'pill', width: 190 },
      { id: 'm4', title: '`FixedEnterpriseTimeZone`', style: 'pill', width: 200 },
      { id: 'sink', title: '`Configure` 注入测试替身', tone: 'violet', style: 'pill', width: 220 },
    ],
    groups: [{ id: 'doubles', title: '中间件与环境测试替身', children: ['m1', 'm2', 'm3', 'm4'] }],
    edges: [
      { from: 'doubles', to: 'sink', tone: 'slate' },
    ],
  };
  const doc = await renderFlow(spec, { id: 'test-group-fanin' });
  const boxes = new Map(doc.geo.boxes.map((box) => [box.id, box]));
  const centers = ['m1', 'm2', 'm3', 'm4'].map((id) => boxes.get(id).x + boxes.get(id).w / 2);
  const spread = Math.max(...centers) - Math.min(...centers);
  assert.ok(spread < 1, `成员应居中对齐成一列，实际中心差 ${spread.toFixed(1)}`);
  assert.equal(doc.geo.edges.length, 1);
  assert.equal(doc.geo.edges[0].from, 'doubles');
  const group = doc.geo.groupBoxes.find((box) => box.id === 'doubles');
  const last = doc.geo.edges[0].points[doc.geo.edges[0].points.length - 1];
  const sink = boxes.get('sink');
  assert.ok(last.y <= sink.y + 1.5 && last.y >= sink.y - 1.5, '连线终点应贴在 sink 顶边');
  assert.ok(group, '应记录分组盒子');
});

test('自检：标签出画布 / 互相重叠 / 压节点 / 压分组边框都报 error', () => {
  const doc = {
    width: 300,
    height: 200,
    geo: {
      labels: [
        { from: 'a', to: 'b', x: 10, y: 10, w: 100, h: 20 },
        { from: 'b', to: 'c', x: 50, y: 15, w: 100, h: 20 },
        { from: 'c', to: 'd', x: 280, y: 10, w: 100, h: 20 },
      ],
      boxes: [{ id: 'n', x: 0, y: 0, w: 120, h: 40 }],
      groupBoxes: [{ id: 'g', x: 0, y: 100, w: 200, h: 100 }],
    },
  };
  const report = checkEdgeLabels(doc);
  const text = report.errors.map((issue) => issue.message).join('\n');
  assert.match(text, /超出画布/);
  assert.match(text, /重叠/);
  assert.match(text, /压住节点/);
  doc.geo.labels.push({ from: 'd', to: 'e', x: 10, y: 95, w: 60, h: 20 });
  assert.match(
    checkEdgeLabels(doc).errors.map((issue) => issue.message).join('\n'),
    /压住分组 g 的边框/,
  );
});

test('自检：表格单元格文字溢出与列重叠都报 error', () => {
  const doc = {
    geo: {
      tableCells: [
        {
          owner: 't',
          row: 'k1',
          x: 0,
          y: 0,
          w: 200,
          h: 30,
          key: { x: 0, w: 80, est: 120 },
          value: { x: 60, w: 100, est: 60 },
          tag: null,
        },
      ],
    },
  };
  const messages = checkTableCells(doc).errors.map((issue) => issue.message).join('\n');
  assert.match(messages, /键列文字溢出/);
  assert.match(messages, /键列与值列重叠/);
});

test('确定性：同一表格 / 标签规格渲染两次逐字节一致', async () => {
  const a = (await renderFlow(tableSpec, { id: 'test-table' })).toSvg();
  const b = (await renderFlow(tableSpec, { id: 'test-table' })).toSvg();
  assert.equal(a, b);
  const c = (await renderFlow(labelSpec, { id: 'test-labels' })).toSvg();
  const d = (await renderFlow(labelSpec, { id: 'test-labels' })).toSvg();
  assert.equal(c, d);
});
