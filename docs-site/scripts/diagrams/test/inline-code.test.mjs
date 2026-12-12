// 行内代码：所有图类型的文字字段都要解析成等宽 tspan（README §6），自检见到反引号即报错。

import test from 'node:test';
import assert from 'node:assert/strict';

import { checkDoc, checkInlineMarkupArtifacts } from '../lib/check.mjs';
import { render as renderSteps } from '../kinds/steps.mjs';

const stepsSpec = {
  kind: 'steps',
  alt: '行内代码用例：分支胶囊与子项里的反引号都要渲染成等宽片段，不允许原样画出反引号。',
  start: { title: '入口 `POST /api/admin/forms`', tone: 'blue' },
  steps: [
    {
      title: '节点字段矩阵门禁 `FieldGuard`',
      lines: ['核对当前流程节点下调用者对该字段的可写权限'],
      items: [{ text: '校验 `Idempotency-Key` 与 `ConcurrencyStamp`' }],
      branches: [
        { when: '硬阻断 `Block`', then: '整单拒绝并返回 `SYS:FieldWriteDenied`', tone: 'red' },
        { when: '全部通过', then: '放行 `Submit`', tone: 'green' },
      ],
      tag: '门禁 `Guard`',
    },
    {
      title: '落库',
      lines: ['写入记录快照与修订行'],
    },
  ],
  end: { title: '写入完成 `FormRecordRevision`', tone: 'green' },
};

test('steps：分支胶囊、子项、标签与起止节点的行内代码都渲染成等宽片段', async () => {
  const doc = await renderSteps(stepsSpec, { id: 'test-inline-code-steps' });
  const svg = doc.toSvg();

  assert.ok(!svg.includes('`'), '渲染结果里仍出现反引号');
  assert.match(svg, /<tspan class="dg-mono"[^>]*>Block<\/tspan>/, '分支的 when 未按行内代码渲染');
  assert.match(svg, /<tspan class="dg-mono"[^>]*>SYS:FieldWriteDenied<\/tspan>/, '分支的 then 未按行内代码渲染');
  assert.match(svg, /<tspan class="dg-mono"[^>]*>Idempotency-Key<\/tspan>/, '子项未按行内代码渲染');
  assert.match(svg, /<tspan class="dg-mono"[^>]*>POST \/api\/admin\/forms<\/tspan>/, '起点标题未按行内代码渲染');

  assert.deepEqual(checkInlineMarkupArtifacts(doc), []);
  const report = checkDoc(doc);
  assert.deepEqual(report.errors.filter((issue) => /反引号/.test(issue.message)), []);
});

test('自检：渲出的 <text> 里残留反引号会被抓成 error', () => {
  const doc = { groups: [], nodes: [], edges: [], geo: { boxes: [], texts: [], edges: [], labels: [], prims: new Map() } };
  doc.nodes.push({
    id: 'n1',
    delay: 0,
    svg: '<text x="0" y="0"><tspan>硬阻断 `Block`</tspan></text>',
  });
  const issues = checkInlineMarkupArtifacts(doc);
  assert.equal(issues.length, 1);
  assert.match(issues[0].message, /未解析的反引号/);
});
