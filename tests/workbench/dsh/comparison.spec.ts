import { it, expect } from 'vitest'
import { truncateWithoutSplittingSurrogatePair } from '@deepseek-ai/dsh-output-retention'
import samples from '../clip-cases.json'

// A06: the original DSH function implements head clipping only.
it.each(samples)('retains a valid prefix of %j at %i UTF-16 units', (text, max, head) => {
  expect(truncateWithoutSplittingSurrogatePair(text, max)).toBe(head)
})
