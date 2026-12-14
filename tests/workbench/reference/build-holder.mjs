// A10. Build the unmodified ESM inputs in one pass so the three packages share
// Cordis singletons. Vitest uses the original sources. The child runs plain Node.
import { build } from 'esbuild'
import { mkdirSync, writeFileSync } from 'node:fs'
import { resolve } from 'node:path'

const sources = {
  'cordis': 'vendor/cordis/src/index.ts',
  'dsh-session': 'packages/core/session/src/index.ts',
  'dsh-session-persistence-jsonl': 'packages/session/session-persistence-jsonl/src/index.ts',
}
const outdir = resolve('../runner/compiled')
await build({
  entryPoints: sources, bundle: true, splitting: true, format: 'esm', platform: 'node',
  target: 'node24', outdir, tsconfig: 'tsconfig.base.json',
  plugins: [{
    name: 'npm',
    setup(b) {
      b.onResolve({ filter: /^[^./]/ }, args =>
        args.path.startsWith('@deepseek-ai/') ? undefined : { path: args.path, external: true })
    },
  }],
})
for (const key of Object.keys(sources)) {
  const name = '@deepseek-ai/' + key
  const here = 'node_modules/' + name
  mkdirSync(here, { recursive: true })
  writeFileSync(here + '/package.json', JSON.stringify({
    name, type: 'module', exports: { '.': './index.js', './package.json': './package.json' },
  }))
  writeFileSync(here + '/index.js', "export * from '../../../compiled/" + key + ".js'\n")
}
