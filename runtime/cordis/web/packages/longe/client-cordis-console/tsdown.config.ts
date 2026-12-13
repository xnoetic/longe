import { readFileSync } from 'node:fs'
import { isBuiltin } from 'node:module'
import { resolve, dirname, relative } from 'node:path'
import { fileURLToPath } from 'node:url'
const styleRegistry = fileURLToPath(new URL('./src/client/scoped-styles.ts', import.meta.url))
import { transform } from 'lightningcss'
import { defineConfig } from 'tsdown'
import { PLATFORM_MODULES, PRELOADED_CLIENT_EXTERNALS } from '../../../packages/client/web/src/platform.ts'
const id = '@longe/client-cordis-console'
const external = new Set([...PLATFORM_MODULES, ...PRELOADED_CLIENT_EXTERNALS])
export default defineConfig(({ env }) => env?.LONGE_BUILD_FACE === 'host' ? { entry: '' } : {
  name: `${id}/client`, entry: { client: 'src/client/index.tsx' }, outDir: 'lib',
  format: 'cjs', platform: 'browser', dts: false, clean: false, sourcemap: true,
  deps: { neverBundle: (source: string) => external.has(source), alwaysBundle: (source: string) => !external.has(source) },
  define: { 'process.env.NODE_ENV': JSON.stringify(process.env.NODE_ENV ?? 'production') },
  plugins: [{
    name: 'console-platform-css',
    resolveId(source: string, importer?: string) {
      if (isBuiltin(source)) throw new Error(`Console cannot import Node: ${source}`)
      if (/\.css(?:\?inline)?$/.test(source) && importer) return '\0console-css:' + resolve(dirname(importer), source) + '.mjs'
      return null
    },
    load(path: string) {
      if (!path.startsWith('\0console-css:')) return null
      const filename = path.slice(13, -4).replace(/\?inline$/, '')
      const compiled = transform({ filename, code: readFileSync(filename), cssModules: filename.endsWith('.module.css') })
      const css = compiled.code.toString()
      if (path.includes('?inline')) return `export default ${JSON.stringify(css)}`
      const classes = Object.fromEntries(Object.entries(compiled.exports ?? {}).map(([key, value]) => [key, value.name]))
      return `import { registerModuleStyle } from ${JSON.stringify(styleRegistry)};registerModuleStyle(${JSON.stringify(relative(fileURLToPath(new URL('../../../', import.meta.url)), filename).replaceAll('\\', '/'))},${JSON.stringify(css)});export default ${JSON.stringify(classes)}`
    },
  }],
  outputOptions: {
    entryFileNames: 'client.js', sourcemapExcludeSources: false,
    banner: `window.__ModuleLoader__.load({ id: ${JSON.stringify(id)}, factory: (require) => {`,
    footer: 'return module.exports; } });', intro: 'var module = { exports: {} }; var exports = module.exports;',
  },
})
