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
