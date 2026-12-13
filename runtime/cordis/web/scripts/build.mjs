// Build only the legacy Cordis console shell, nine real panels, and their rendering dependencies.
// Standalone assets never import the old account, application, store, or chat boot manifests.
import { createHash, randomUUID } from 'node:crypto'
import { readFileSync, mkdirSync, writeFileSync, renameSync } from 'node:fs'
import { resolve, dirname, relative, sep, isAbsolute } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build } from 'esbuild'
import { transform } from 'lightningcss'

const root = fileURLToPath(new URL('../',import.meta.url))
const out = resolve(root,'.longe-build')
const entry = id => 'packages/longe/client-cordis-'+id+'/src/client/index.tsx'
const panels = ['composition','fibers','services','hmr','events','scopes','scenarios','health','log']
const styleApi = resolve(root,'packages/longe/client-cordis-console/src/client/scoped-styles.ts')
const rel = (base,p) => relative(base,p).split(sep).join('/')
const modules = ['console.js',...panels.map(id => 'panels/'+id+'.js')]
const client = name => resolve(root,'packages/client',name,'src/index.ts')
const vendor = name => resolve(root,'vendor',name,'src/index.ts')

// Retain the existing lifetime of CSS modules. Evaluating a module records its bytes;
// only applying the console scope inserts the style tags and owns their disposers.
const adapter = {
  name:'standalone-console',
  setup(api) {
    api.onLoad({filter:/[/\\](locale|ui-theme)[/\\]src[/\\]client[/\\]index\.ts$/},({path}) => {
      const source = readFileSync(path,'utf8')
      const marker = source.indexOf('export const inject =')
      if (marker <= 0 || !source.slice(0,marker).includes('export class ')) throw Error('Unexpected settings boundary')
      // App-only apply() functions register settings rows with the old remote client.
      // The console imports the actual LocaleRuntime and ThemeRuntime classes above them.
      return { contents:source.slice(0,marker), loader:'ts', resolveDir:dirname(path) }
    })
    api.onResolve({filter:/\.css(?:\?inline)?$/},args => ({
      path:resolve(args.resolveDir,args.path.replace(/\?inline$/,'')),
      namespace:'console-style',pluginData:{ inline:args.path.endsWith('?inline') }
    }))
    api.onLoad({filter:/.*/,namespace:'console-style'},({path,pluginData}) => {
      const name = rel(root,path)
      if (name.startsWith('../') || isAbsolute(name)) throw Error('Unexpected stylesheet')
      const result = transform({ filename:name, code:readFileSync(path), cssModules:name.endsWith('.module.css') })
      const css = JSON.stringify(result.code.toString())
      const classes = Object.fromEntries(Object.entries(result.exports ?? {}).map(([k,v])=>[k,v.name]))
      const contents = pluginData.inline ? 'export default '+css :
        'import {registerModuleStyle} from '+JSON.stringify(styleApi)+';\nregisterModuleStyle('+
        JSON.stringify(name)+','+css+');\nexport default '+JSON.stringify(classes)
      return { contents, loader:'js', resolveDir:dirname(path) }
    })
  }
}

const logical = resolve(out,'output')
const bundle = await build({
  absWorkingDir:root, outdir:logical, write:false, bundle:true, splitting:true, format:'esm',
  platform:'browser', target:'es2022', jsx:'automatic', minify:true, legalComments:'eof',
  define:{'process.env.NODE_ENV':'"production"'}, plugins:[adapter], chunkNames:'chunks/[name]-[hash]',
  entryPoints:{ boot:'scripts/boot.mjs',console:entry('console'),
    ...Object.fromEntries(panels.map(id=>['panels/'+id,entry(id)])) },
  alias:{
    '@longe/cordis':vendor('cordis'),'@longe/cosmokit':vendor('cosmokit'),
    '@longe/schemastery':vendor('schemastery'),'@longe/client-ui-slots':client('ui-slots'),
    '@longe/client-store':client('store'),
    '@longe/client-ui-primitives':resolve(root,'scripts/primitives.ts')
  }
})
const content = new Map(bundle.outputFiles.map(file => [rel(logical,file.path),file.contents]))
for (const name of ['boot.js',...modules]) if (!content.has(name)) throw Error('Missing asset '+name)
const html = '<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">'+
  '<meta name="viewport" content="width=device-width,initial-scale=1"><title>Cordis Console</title>'+
  '</head><body><div id="root"></div><script id="__LONGE_CLIENT_BOOT__" type="application/json">'+
  JSON.stringify({modules})+'</script><script type="module" src="/cordis-assets/boot.js"></script></body></html>\n'
content.set('index.html',Buffer.from(html))
const files = [...content.keys()].sort()
content.set('.manifest.json',Buffer.from(JSON.stringify({files})+'\n'))
const names = [...files,'.manifest.json']
const hash = createHash('sha256')
for (const name of names) {
  if (isAbsolute(name) || name.split('/').some(part=>['','.','..'].includes(part))) throw Error('Invalid asset')
  hash.update(name).update('\0').update(createHash('sha256').update(content.get(name)).digest())
}
const id = hash.digest('hex')
const snapshot = resolve(out,'artifacts',id,'consoleclient')
const paths = []
for (const name of names) {
  const target = resolve(snapshot,name)
  mkdirSync(dirname(target),{ recursive:true })
  try { writeFileSync(target,content.get(name),{flag:'wx'}) }
  catch (e) {
    if (e.code !== 'EEXIST' || !readFileSync(target).equals(content.get(name))) throw e
  }
  paths.push(target)
}
const index = resolve(out,'console-artifacts.txt')
const next = index+'.'+randomUUID()
writeFileSync(next,paths.join('\n')+'\n',{flag:'wx'})
renameSync(next,index)
console.log('Cordis developer console',id,'modules',modules.length,'files',files.length)
