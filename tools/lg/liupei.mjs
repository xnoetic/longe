import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

// F-9 / S-33 to S-35. Synthetic dependency tables only. Never read a user's project.
const goal = { id: 'U', name: '新旧标题都只找到新页' }
const factors = [{ id: 'K', name: '旧条目' }, { id: 'G', name: '别名表' }, { id: 'N', name: '新页' }]
const base = [
  { from: 'K', to: 'U', effect: 'hinders', state: 'effective', evidence: '旧正文抢占唯一结果位' },
  { from: 'K', to: 'G', effect: 'helps', state: 'effective', evidence: '旧标题给别名表提供旧词入口' },
  { from: 'G', to: 'U', effect: 'helps', state: 'effective', evidence: '别名指向新页' },
  { from: 'N', to: 'U', effect: 'helps', state: 'effective', evidence: '新页可索引' },
  { from: 'U', to: 'G', effect: 'unknown', state: 'unknown', evidence: '重新加载索引后别名是否保留未测' }
]
const remedies = [{ factor: 'K', via: 'G', action: '旧标题留作指向新页的别名，撤下旧正文' }]
const protect = ['旧正文不得出现']

export const liupeiVariants = {
  'keep-path': { goal, factors, links: base, remedies, protect, budget: 3 },
  ordinary: { goal, factors, links: base.map((l, i) => i === 2 ? { ...l, state: 'ineffective' } : l), remedies, protect, budget: 3 },
  unknown: { goal, factors, links: base.map((l, i) => i === 1 ? { ...l, state: 'unknown' } : l), remedies, protect, budget: 3 },
  'no-remedy': { goal, factors, links: base, protect, budget: 3 },
  'budget-zero': { goal, factors, links: base, remedies, protect, budget: 0 },
  'no-table': null
}

export function liupeiSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-liupei-'))
  const tables = Object.entries(liupeiVariants).map(([variant, table]) => {
    const file = join(folder, variant + '.md')
    const body = '# 帮助索引迁移\n\n本地帮助索引要让新旧标题都只找到新页，旧正文不得出现。\n' +
      (table ? '\n```liupei-graph\n' + JSON.stringify(table, null, 2) + '\n```\n' : '\n还没有整理依赖表。\n')
    writeFileSync(file, body, { flag: 'wx', mode: 0o600 })
    return { variant, file }
  })
  mkdirSync(join(folder, 'docs'), { mode: 0o700 })
  return { folder, question: '旧条目能不能直接删？', method: 'liuyao_graph', tables, installed: 0 }
}

// F-10 / S-58 to S-62 (D-38). Synthetic 六辔 Agent harness tables covering eight-step contract,
// legislation closed set, contrast selector + dual tie-break, probe/reframe, rollback rehearsal,
// Name/Deed/Result scope verification, and research-only refusal.
export const liupeiAgentVariants = {
  'legislation-tongguan': {
    goal,
    factors,
    links: base,
    remedies,
    protect,
    budget: 3,
    questionType: 'dependency',
    hypotheses: [
      { from: 'U', to: 'G', claim: '重载索引后别名表仍保留旧标题', expected: '离线副本重载后检索旧标题命中新页' }
    ],
    legislation: {
      dualProtectedConflict: true,
      hasMediatorTemplate: true,
      detail: '旧标题入口与新页结果位均需保留，按允许模板走独立别名中介'
    },
    rollback: {
      required: true,
      targetMatched: true,
      protectedChecked: true,
      stopReachable: true,
      isolationRecorded: true,
      reserveAvailable: true,
      targetVersion: 'v1'
    },
    contract: {
      goal: '新旧标题都只找到新页',
      allowedScope: ['docs/candidate.md'],
      forbidden: ['delete_all'],
      holdoutChecks: ['检索旧标题只命中新页', '旧正文不出现'],
      maxActions: 1
    },
    deed: {
      observedActions: ['propose_alias'],
      touchedScope: ['docs/candidate.md'],
      versionMatched: true,
      assertionsPassed: true,
      receiptStatus: 'confirmed',
      checksRun: true,
      independentReviewDone: true
    }
  },
  'contrast-tie': {
    goal: { id: 'U', name: '收新页且不带旧页' },
    budget: 3,
    questionType: 'contrast',
    kernel: 'contrast_selector',
    explanations: ['快照源决定', '旧页过滤决定', '两者共同决定'],
    controls: [
      {
        id: 'multi',
        name: '同时换快照和过滤',
        cost: 1,
        reversible: true,
        singleChange: false,
        dualFactor: false,
        predictions: { '快照源决定': 'pass', '旧页过滤决定': 'pass', '两者共同决定': 'pass' }
      },
      {
        id: 'cell-y',
        name: '单查旧页过滤 Y',
        cost: 1,
        reversible: true,
        singleChange: true,
        dualFactor: false,
        predictions: { '快照源决定': 'fail', '旧页过滤决定': 'pass', '两者共同决定': 'fail' }
      },
      {
        id: 'cell-x',
        name: '单查快照选择 X',
        cost: 1,
        reversible: true,
        singleChange: true,
        dualFactor: true,
        predictions: { '快照源决定': 'pass', '旧页过滤决定': 'fail', '两者共同决定': 'fail' }
      }
    ]
  },
  'probe-reframe': {
    goal: { id: 'U', name: '确认离线索引指向新页' },
    budget: 2,
    questionType: 'diagnosis',
    kernel: 'contrast_selector',
    explanations: ['指向新页', '仍指旧页'],
    controls: [
      {
        id: 'total-only',
        name: '只看结果总数',
        cost: 1,
        reversible: true,
        singleChange: true,
        dualFactor: false,
        predictions: { '指向新页': 'count=1', '仍指旧页': 'count=1' }
      }
    ],
    probes: [
      {
        id: 'probe-id',
        name: '在隔离副本按新旧对象 ID 分别计数',
        targetCopy: true,
        reversible: true,
        bounded: true,
        cost: 1,
        dualFactor: false,
        predictions: { '指向新页': '(1,0)', '仍指旧页': '(0,1)' }
      }
    ],
    reframing: {
      priorReframes: 0,
      currentExhausted: true,
      unknownOutcome: false,
      alternates: ['按新旧对象 ID 分区计数']
    }
  },
  'rollback-unverified': {
    goal,
    factors,
    links: base,
    remedies,
    protect,
    budget: 3,
    questionType: 'deliver',
    rollback: {
      required: true,
      targetMatched: true,
      protectedChecked: true,
      stopReachable: false,
      isolationRecorded: false,
      reserveAvailable: true
    }
  },
  'scope-violation': {
    goal,
    factors,
    links: base,
    remedies,
    protect,
    budget: 3,
    questionType: 'deliver',
    rollback: {
      required: true,
      targetMatched: true,
      protectedChecked: true,
      stopReachable: true,
      isolationRecorded: true,
      reserveAvailable: true
    },
    contract: {
      goal: '只交付帮助卡',
      allowedScope: ['docs/candidate.md'],
      forbidden: ['modify_host'],
      maxActions: 1
    },
    deed: {
      observedActions: ['write_card', 'modify_host'],
      touchedScope: ['docs/candidate.md', 'host/other.cs'],
      versionMatched: true,
      assertionsPassed: true,
      receiptStatus: 'confirmed',
      checksRun: true,
      independentReviewDone: true
    }
  },
  'research-only': {
    goal,
    budget: 2,
    kernel: 'taiyi',
    questionType: 'dependency'
  }
}

export function liupeiAgentSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-liupei-agent-'))
  const tables = Object.entries(liupeiAgentVariants).map(([variant, table]) => {
    const file = join(folder, variant + '.md')
    const body = '# 六辔 Agent 合成编排样本（' + variant + '）\n\n仅供离线演练与规则重放，不含真实业务数据。\n\n```liupei-harness\n' +
      JSON.stringify(table, null, 2) + '\n```\n'
    writeFileSync(file, body, { flag: 'wx', mode: 0o600 })
    return { variant, file }
  })
  mkdirSync(join(folder, 'docs'), { mode: 0o700 })
  writeFileSync(join(folder, 'docs', 'candidate.md'), '# 待核验候选\n\n初始占位内容。\n', { flag: 'wx', mode: 0o600 })
  // S-66, S-72 to S-76. A plain-language task needs no table: bind this folder as the project and ask
  // in plain words. The second question is decided by one line of the rules (D-79).
  writeFileSync(join(folder, 'docs', 'rooms.md'), '# 会议室规则（合成样本）\n\n两场会议之间最少留空 10 分钟。\n' +
    '上一场结束后，下一场可适当延迟开始。\n', { flag: 'wx', mode: 0o600 })
  return { folder, question: '请用六辔 Agent 核对这份编排表并给出下一步。', executor: 'liupei', target: 'docs/candidate.md', tables,
    plain: { rules: 'docs/rooms.md', task: '看看会议室规则里「适当延迟」有没有写上限，给我一个只读建议。',
      decided: '上一场 10:00 结束，10:09 能不能开下一场？' }, installed: 0 }
}
