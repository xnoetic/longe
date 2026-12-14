// Source mode only. Generated lib entries are needed only by the plain Node lease-holder child.
import { defineConfig } from 'vitest/config'
import tsconfigPaths from 'vite-tsconfig-paths'
import { standardDecoratorPlugin, vitestExecArgv } from './vitest.shared.ts'
import { sourceRemotePlugin } from './scripts/vitest-source-remote.ts'
import counts from './counts.longe.json'

export default defineConfig({
  plugins: [
    tsconfigPaths({ projects: ['./tsconfig.base.json'] }),
    standardDecoratorPlugin(),
    sourceRemotePlugin(import.meta.dirname, '@deepseek-ai/dsh-device-hub'),
    sourceRemotePlugin(import.meta.dirname, '@deepseek-ai/dsh-client-remote-connection'),
  ],
  test: {
    setupFiles: ['./scripts/test-proxy-environment.ts', './scripts/test-dom-environment.ts', './scripts/test-official-listing-guard.ts'],
    execArgv: vitestExecArgv,
    pool: 'forks',
    maxWorkers: 2,
    testTimeout: 44000,
    hookTimeout: 30000,
    include: [...Object.keys(counts), 'paired.longe.spec.ts'],
  },
})
