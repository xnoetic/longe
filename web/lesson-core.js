// S-27 / R-13, R-62 (#41). Pure offline meeting-room rule evaluator shared by help.js and tests.
// Zero DOM, zero network, zero storage, zero model calls.
// Fixed assumptions: same room, previous meeting ends at 10:00 (offset 0), next duration unchanged.

export const MEETING_GAPS = Object.freeze([0, 10])
export const MEETING_TIMES = Object.freeze([
  Object.freeze({ minutes: -1, label: '09:59' }),
  Object.freeze({ minutes: 0, label: '10:00' }),
  Object.freeze({ minutes: 9, label: '10:09' }),
  Object.freeze({ minutes: 10, label: '10:10' })
])

export const EXPECTED_EIGHT_CELLS = Object.freeze({
  0: Object.freeze(['拒绝', '允许', '允许', '允许']),
  10: Object.freeze(['拒绝', '拒绝', '拒绝', '允许'])
})

export const EXPECTED_FLIPPED = Object.freeze(['10:00', '10:09'])
export const EXPECTED_UNCHANGED = Object.freeze(['09:59', '10:10'])

export const TRANSFER_EXAMPLE = Object.freeze({
  lessonClaim: '空就能订',
  lessonCounterexample: '加上 10 分钟最小间隔后，10:00 和 10:09 从允许翻转为拒绝',
  projectQuestion: '主动卸载后能否自动装回',
  projectRuleContrast: '把「没装就重装」拆成首次未装与主动卸载；后者绝不自动装回',
  whatMoves: '迁移的是「找出能翻转结论的那个条件」的方法，绝不是会议室的 10 分钟或示例编号'
})

/**
 * Evaluate one cell. `strict: true` deliberately mutates `>=` into `>` for negative testing.
 */
export function evaluateCell(gap, minutes, { strict = false } = {}) {
  const allowed = strict ? minutes > gap : minutes >= gap
  return allowed ? '允许' : '拒绝'
}

export function earliestLabel(gap) {
  return gap === 10 ? '10:10' : '10:00'
}

export function explainCell(gap, minutes, { strict = false } = {}) {
  const time = MEETING_TIMES.find(t => t.minutes === minutes)?.label ?? String(minutes)
  const verdict = evaluateCell(gap, minutes, { strict })
  if (minutes < 0) {
    return `${time} ${verdict}。上一场还没有结束，两场仍重叠 ${-minutes} 分钟。`
  }
  if (minutes < gap) {
    return `${time} ${verdict}。距离允许开始的时间还差 ${gap - minutes} 分钟。`
  }
  if (minutes === gap) {
    return gap > 0
      ? `${time} ${verdict}。恰好满足较严规则，正好达到最早允许的开始时间 ${earliestLabel(gap)}。`
      : `${time} ${verdict}。正好达到最早允许的开始时间。`
  }
  return gap > 0
    ? `${time} ${verdict}。已超过最早允许的开始时间 ${earliestLabel(gap)}。`
    : `${time} ${verdict}。上一场已经结束，且无需额外间隔。`
}

export function evaluateGrid({ strict = false } = {}) {
  const grid = {}
  for (const gap of MEETING_GAPS) {
    grid[gap] = MEETING_TIMES.map(t => evaluateCell(gap, t.minutes, { strict }))
  }
  return grid
}

export function diffGaps({ strict = false } = {}) {
  const grid = evaluateGrid({ strict })
  const flipped = []
  const unchanged = []
  for (let i = 0; i < MEETING_TIMES.length; i++) {
    const label = MEETING_TIMES[i].label
    if (grid[0][i] !== grid[10][i]) flipped.push(label)
    else unchanged.push(label)
  }
  return { flipped, unchanged }
}

/**
 * Independent verifier against the exact eight-cell specification table.
 * Returns { ok, mismatches } so a strict-greater mutant must fail at (0, 10:00) and (10, 10:10).
 */
export function verifyEightCellGrid(grid) {
  const mismatches = []
  for (const gap of MEETING_GAPS) {
    const row = grid?.[gap]
    const expected = EXPECTED_EIGHT_CELLS[gap]
    if (!Array.isArray(row) || row.length !== expected.length) {
      mismatches.push({ gap, time: '*', expected: expected.join('/'), actual: String(row) })
      continue
    }
    for (let i = 0; i < expected.length; i++) {
      if (row[i] !== expected[i]) {
        mismatches.push({
          gap,
          time: MEETING_TIMES[i].label,
          expected: expected[i],
          actual: row[i]
        })
      }
    }
  }
  return { ok: mismatches.length === 0, mismatches }
}

export function evaluatePrediction(gap, prediction) {
  const actual = evaluateCell(gap, 0)
  if (prediction !== '允许' && prediction !== '拒绝') {
    return { ready: false, actual, matched: false, message: '先预测 10:00 能否开始，再揭示结果。' }
  }
  const matched = prediction === actual
  return {
    ready: true,
    actual,
    matched,
    message: matched
      ? `你的预测「${prediction}」与当前规则一致：间隔 ${gap} 分钟时，10:00 ${actual}。`
      : `你的预测是「${prediction}」，但在间隔 ${gap} 分钟下，10:00 实际为「${actual}」。看看 10:00 与 10:09 为什么翻转。`
  }
}
