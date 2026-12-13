// S-5, A-33. Both import scopes resolve to the Longe port. The comparison copy is excluded.
import { defineConfig } from 'vitest/config'
import { fileURLToPath } from 'node:url'

const local = relative => fileURLToPath(new URL(relative, import.meta.url))
const modules = {
  'cordis': './vendor/cordis/src/index.ts',
  'cosmokit': './vendor/cosmokit/src/index.ts',
  'cordis-plugin-timer': './vendor/timer/src/index.ts',
  'cordis-plugin-loader': './vendor/loader/src/index.ts',
  'cordis-plugin-include': './vendor/include/src/index.ts',
  'cordis-plugin-hmr': './packages/boot/hmr/src/index.ts',
  'schemastery': './vendor/schemastery/src/index.ts',
}
const hmr = 'tests/dsh/cordis-vendor-hmr-include.spec.ts'
const aliases = ['@longe', '@deepseek-ai'].flatMap(scope =>
  Object.entries(modules).map(([pkg, file]) => [scope + '/' + pkg, local(file)]))
aliases.push(['../vendor/loader/src/resolve.ts', local('./vendor/loader/src/resolve.ts')])

export default defineConfig({
  resolve: { alias: Object.fromEntries(aliases) },
  test: {
    environment: 'node',
    maxWorkers: 2,
    fileParallelism: true,
    testTimeout: 10000,
    hookTimeout: 10000,
    passWithNoTests: false,
    projects: [
      {
        extends: true,
        test: {
          name: 'runtime',
          include: ['tests/cordis-lifecycle-origin.client.spec.ts', 'tests/dsh/*.spec.ts'],
          exclude: [hmr],
        },
      },
      {
        // The legacy watcher needs Node's module cache. Expose it only in this trusted test process.
        extends: true,
        test: { name: 'hmr', include: [hmr], pool: 'forks', execArgv: ['--expose-internals'] },
      },
    ],
  },
})
