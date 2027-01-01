import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { root } from './client.mjs'

// M17 (#407) — Synthetic AG-UI 1.0 demo fixtures (`./lg data seed agui`) and read-only
// diagnostic explanation (`./lg why agui`). Never installs, starts services, or sends network requests.

const PINNED_BAICI_COMMIT = '992aaaf6b4542a2bcf3d6b24891e268548a151b3'

export function aguiSeed() {
  const dir = mkdtempSync(join(tmpdir(), 'longe-agui-seed-'))
  const fixturesSrc = join(root, 'semantics/worker/ag-ui-contract-fixtures.json')
  const contractFixtures = JSON.parse(readFileSync(fixturesSrc, 'utf8'))

  const contractPath = join(dir, 'contract-fixtures.json')
  writeFileSync(contractPath, JSON.stringify(contractFixtures, null, 2) + '\n', 'utf8')

  const baiciSamples = {
    version: '1.0',
    pinnedCatalogCommit: PINNED_BAICI_COMMIT,
    catalogId: 'https://longe.io/ui/baici/1.0',
    activityType: 'longe.baici.v1',
    samples: [
      {
        id: 'compare',
        plainText: '三档套餐对比：A 59元 / B 89元 / C 129元。',
        expectedDraftOnClickB: '我选套餐 B',
        card: {
          version: '1.0',
          catalogCommit: PINNED_BAICI_COMMIT,
          createSurface: {
            surfaceId: 'compare',
            catalogId: 'https://longe.io/ui/baici/1.0',
            components: [
              { id: 'root', component: 'Column', children: ['t', 'go'] },
              { id: 't', component: 'Text', text: 'B 每月 89 元，含 80 GB 流量' },
              { id: 'go', component: 'Button', label: '选套餐 B', action: { event: { name: 'pick', userMessage: '我选套餐 B' } } }
            ]
          }
        }
      },
      {
        id: 'signup-zero-leak',
        plainText: '请填写周六团建报名信息，确认人数后发送。',
        expectedVisibleMessage: '我想报名，参加人数为 2 人。',
        unsentLocalFieldsMustRemainZeroInWireAndDb: ['周明远', '海鲜过敏', '自驾拼车不需接送', '2027-01-16', '火车站北广场', '13900139000']
      }
    ]
  }
  const baiciPath = join(dir, 'baici-samples.json')
  writeFileSync(baiciPath, JSON.stringify(baiciSamples, null, 2) + '\n', 'utf8')

  const subagentMatrix = {
    version: '1.0',
    activityType: 'longe.subagent.progress.v1',
    maxSummaryScalars: 600,
    cases: [
      { id: 'same-agent-two-threads', keys: [['thread-A', 'run-1', 'sub-1'], ['thread-B', 'run-1', 'sub-1']], expected: 'isolated' },
      { id: 'two-subcalls-one-run', keys: [['thread-A', 'run-1', 'sub-1'], ['thread-A', 'run-1', 'sub-2']], expected: 'isolated' },
      { id: 'reused-local-id-across-runs', keys: [['thread-A', 'run-1', 'sub-1'], ['thread-A', 'run-2', 'sub-1']], expected: 'isolated' },
      { id: 'parent-stop-cascade', expected: 'done_keeps_receipt_inflight_cancelled_approvals_voided' },
      { id: 'missing-subagent-id', expected: 'plain_progress_fallback_zero_guessing' }
    ]
  }
  const subagentPath = join(dir, 'subagent-matrix.json')
  writeFileSync(subagentPath, JSON.stringify(subagentMatrix, null, 2) + '\n', 'utf8')

  return {
    directory: dir,
    syntheticOnly: true,
    files: {
      contractFixtures: contractPath,
      baiciSamples: baiciPath,
      subagentMatrix: subagentPath
    },
    verifyCommands: {
      dualClientBrowser: 'node --test tests/browser/ag-ui-dual-clients.test.mjs',
      baiciBrowser: 'node --test tests/browser/ag-ui-baici.test.mjs',
      e2eAndDisableDrill: 'node --test tests/browser/ag-ui-e2e-and-disable.test.mjs',
      handbook: 'docs/ag-ui-handbook.md'
    }
  }
}

export function explainAgUi(topic = null) {
  const normalized = (topic || 'entry').trim().toLowerCase()
  const knownTopics = new Set(['entry', 'disable', 'baici', 'subagent', 'external'])
  if (!knownTopics.has(normalized)) {
    return {
      topic: normalized,
      knownTopics: [...knownTopics],
      summary: '未知 AG-UI 诊断主题；可用 entry、disable、baici、subagent 或 external。'
    }
  }
  return {
    topic: normalized,
    protocolVersion: '1.0',
    defaultEnabled: false,
    enableConfigKey: 'LongeWorker:AgUi:Enabled',
    baiciConfigKey: 'LongeWorker:AgUi:AllowBaiciActivity',
    endpoints: [
      'POST /v1/ag-ui',
      'GET /v1/ag-ui/runs/{threadId}/{runId}',
      'POST /v1/ag-ui/runs/{threadId}/{runId}/stop'
    ],
    requirements: [
      '必须显式将 LongeWorker:AgUi:Enabled 设为 true，否则统一返回 503 AGUI_DISABLED。',
      '请求头须声明 X-AG-UI-Protocol-Version: 1.0，且目标会话须由 POST /v1/sessions 创建并标记 agUiReadOnly: true。',
      '首批仅允许企业只读工具与 ask_user，禁止业务写操作、确认卡批准、个人 MCP、个人记忆、例行任务、前端工具与共享 state。',
      '关闭入口后原嵌入工作台与 GET /v1/sessions/{id} 仍可查回旧回执；重新启用绝不自动重放旧动作。'
    ],
    externalWorkbenchRules: [
      '仅可向已登记且未撤回的外部 AG-UI 1.0 端点逐次确认外发选中文本（R-69），零自动重试与零本机副作用。',
      '白瓷卡片（longe.baici.v1）仅限受信 Longe 源已完成回合与锁定 27 组件白名单（R-70），其余退回纯文字。',
      '多 Agent 进度按 (threadId, runId, subagentRunId) 归属（R-71），缺标识退回普通进度，绝不猜测。'
    ],
    handbook: 'docs/ag-ui-handbook.md',
    nextCommand: './lg data seed agui'
  }
}
