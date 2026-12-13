import { isBuiltin } from 'node:module'
import { defineConfig } from 'tsdown'
import { PLATFORM_MODULES, PRELOADED_CLIENT_EXTERNALS } from '../../../packages/client/web/src/platform.ts'
const id = '@longe/client-cordis-composition'
const external = new Set([...PLATFORM_MODULES, ...PRELOADED_CLIENT_EXTERNALS])
export default defineConfig(({ env }) => env?.LONGE_BUILD_FACE === 'host' ? { entry: '' } : {
  name: `${id}/client`, entry: { client: 'src/client/index.tsx' }, outDir: 'lib',
  format: 'cjs', platform: 'browser', dts: false, clean: false, sourcemap: true,
  deps: { neverBundle: (source: string) => external.has(source), alwaysBundle: (source: string) => !external.has(source) },
  define: { 'process.env.NODE_ENV': JSON.stringify(process.env.NODE_ENV ?? 'production') },
  plugins: [{
    name: 'panel-node-guard',
    resolveId(source: string) {
      if (isBuiltin(source)) throw new Error(`Cordis console panel cannot import Node builtin: ${source}`)
      return null
    },
  }],
  outputOptions: {
    entryFileNames: 'client.js', sourcemapExcludeSources: false,
    banner: `window.__ModuleLoader__.load({ id: ${JSON.stringify(id)}, factory: (require) => {`,
    footer: 'return module.exports; } });', intro: 'var module = { exports: {} }; var exports = module.exports;',
  },
})
