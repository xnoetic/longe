// S-27 / R-62 (#41). Pure unit checks for the exact 8-cell table, two flips, and strict-greater mutant.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import {
  EXPECTED_EIGHT_CELLS,
  EXPECTED_FLIPPED,
  EXPECTED_UNCHANGED,
  TRANSFER_EXAMPLE,
  diffGaps,
  evaluateGrid,
  evaluatePrediction,
  explainCell,
  verifyEightCellGrid
} from '../../web/lesson-core.js'

test('S-27 / R-62 eight-cell matrix matches the exact specification and flips only 10:00 and 10:09', () => {
  const grid = evaluateGrid()
  assert.deepEqual(grid[0], ['拒绝', '允许', '允许', '允许'])
  assert.deepEqual(grid[10], ['拒绝', '拒绝', '拒绝', '允许'])
  assert.deepEqual(verifyEightCellGrid(grid), { ok: true, mismatches: [] })

  const diff = diffGaps()
  assert.deepEqual(diff.flipped, [...EXPECTED_FLIPPED])
  assert.deepEqual(diff.unchanged, [...EXPECTED_UNCHANGED])
  assert.deepEqual(diff.flipped, ['10:00', '10:09'])
  assert.deepEqual(diff.unchanged, ['09:59', '10:10'])

  assert.match(explainCell(0, -1), /重叠 1 分钟/)
  assert.match(explainCell(10, -1), /重叠 1 分钟/)
  assert.match(explainCell(10, 9), /还差 1 分钟/)
  assert.match(explainCell(10, 10), /恰好满足较严规则/)
  assert.equal(TRANSFER_EXAMPLE.projectQuestion, '主动卸载后能否自动装回')
})

test('S-27 / R-62 strict greater-than mutant MUST fail at (0, 10:00) and (10, 10:10)', () => {
  const mutant = evaluateGrid({ strict: true })
  const check = verifyEightCellGrid(mutant)
  assert.equal(check.ok, false)
  assert.deepEqual(
    check.mismatches.map(m => [m.gap, m.time, m.expected, m.actual]),
    [
      [0, '10:00', '允许', '拒绝'],
      [10, '10:10', '允许', '拒绝']
    ]
  )
  // Sanity: the baseline expectation itself passes.
  assert.equal(verifyEightCellGrid(EXPECTED_EIGHT_CELLS).ok, true)
})

test('S-27 / prediction feedback reflects current interval without modifying rule', () => {
  assert.equal(evaluatePrediction(0, null).ready, false)
  assert.equal(evaluatePrediction(0, '允许').matched, true)
  assert.equal(evaluatePrediction(0, '拒绝').matched, false)
  assert.equal(evaluatePrediction(10, '允许').matched, false)
  assert.equal(evaluatePrediction(10, '拒绝').matched, true)
})
