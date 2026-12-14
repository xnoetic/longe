import { fileURLToPath } from 'node:url'

// W02. Only the pinned pure library and its own spec. No shell, HTTP or live model.
const local = p => fileURLToPath(new URL(p, import.meta.url))
export default {
  root: local('./'),
  resolve: { alias: {
    '@deepseek-ai/dsh-output-retention': local('./packages/util/output-retention/src/index.ts'),
    vitest: local('../../../runtime/cordis/web/node_modules/vitest/dist/index.js'),
  } },
  test: {
    environment: 'node', maxWorkers: 1, fileParallelism: false, passWithNoTests: false,
    include: ['packages/util/output-retention/tests/output-retention.spec.ts', 'comparison.spec.ts']
  },
}
