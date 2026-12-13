// S-5. Run the upstream specifications against the Longe files, never the comparison fixtures.
// Keep the legacy lifecycle attribution tests on the same module instance for each spec.
import { defineConfig } from 'vitest/config'
import { fileURLToPath } from 'node:url'

const source = name => fileURLToPath(new URL('./vendor/'+name+'/src/index.ts',import.meta.url))
const paths = {
  'cordis': 'cordis',
  'cosmokit':'cosmokit',
  'cordis-plugin-timer':'timer',
  'cordis-plugin-loader':'loader',
  'schemastery':'schemastery',
}

export default defineConfig({
  resolve: {
    alias: Object.fromEntries(['@longe','@deepseek-ai'].flatMap(scope =>
      Object.entries(paths).map(([pkg,folder]) => [scope+'/'+pkg,source(folder)]))),
  },
  test:{
    environment:'node',
    maxWorkers:2,
    fileParallelism:true,
    include:['tests/cordis-lifecycle-origin.client.spec.ts','tests/dsh/*.spec.ts'],
    testTimeout:10000,
    hookTimeout:10000,
    passWithNoTests:false,
  },
})
