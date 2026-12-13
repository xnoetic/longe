// #13. Load the pinned DSH oracle and the real Longe port independently. Neither side imports
// the other implementation. Each observation also has an explicit product expectation.
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { resolve, dirname } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build } from 'esbuild'
import assert from 'node:assert/strict'
import { test } from 'node:test'

const base = fileURLToPath(new URL('../../',import.meta.url))
const pin = JSON.parse(readFileSync(resolve(base,'parity/dsh.json')))
const gitBlob = data => createHash('sha1').update('blob '+data.length+'\0').update(data).digest('hex')
assert.equal(pin.commit,'bb6cdc38265d7e445b9ae6e18ff025cc918a9b87')
assert.equal(Object.keys(pin.files).length,19)
for (const [name,sha] of Object.entries(pin.files))
  assert.equal(gitBlob(readFileSync(resolve(base,name))),sha,'reference drift in '+name)

async function core(directory,scope) {
  const entry = resolve(base,directory,'vendor/cordis/src/index.ts')
  const bundle = await build({
    entryPoints:[entry], absWorkingDir:dirname(entry), write:false,
    alias:{[scope+'/cosmokit']:resolve(base,'web/vendor/cosmokit/src/index.ts')},
    bundle:true, platform:'node', target:'node24', format:'esm'
  })
  const body = Buffer.from(bundle.outputFiles[0].contents).toString('base64')
  return (await import('data:text/javascript;base64,'+body)).Context
}
const DSH = await core('parity/reference','@deepseek-ai')
const Longe = await core('web','@longe')
assert.notEqual(Longe,DSH)
function pair(name,expected,operation) {
  test(name, async () => {
    const reference = await operation(new DSH())
    const actual = await operation(new Longe())
    assert.deepEqual(reference, expected, 'pinned behavior changed')
    assert.deepEqual(actual, reference, 'Longe and DSH disagree')
  })
}

pair('listeners are ordered, once-only and disposable',['first','once','late','first'],ctx => {
  const seen = []
  ctx.once('custom/run',()=>seen.push('once'))
  const remove = ctx.on('custom/run',()=>seen.push('late'))
  ctx.on('custom/run',()=>seen.push('first'),{prepend:true})
  ctx.emit('custom/run')
  remove()
  ctx.emit('custom/run')
  return seen
})
pair('in-flight listener removal takes effect immediately',['first','last'],ctx => {
  const seen = []
  ctx.on('custom/cancel',()=>{seen.push('first'); remove()})
  const remove = ctx.on('custom/cancel',()=>seen.push('removed'))
  ctx.on('custom/cancel',()=>seen.push('last'))
  ctx.emit('custom/cancel')
  return seen
})
pair('synchronous emit reports all failures after delivering to later listeners',[1,'A','B'],ctx => {
  let called = 0
  ctx.on('custom/emit',()=>{ throw new Error('A') })
  ctx.on('custom/emit',()=>{ called++ })
  ctx.on('custom/emit',()=>{ throw new Error('B') })
  try { ctx.emit('custom/emit') }
  catch (e) { assert.ok(e instanceof AggregateError);return [called,...e.errors.map(x=>x.message)] }
  return [called]
})
pair('parallel joins every listener and aggregates failures',[1,'A','B'],async ctx => {
  let called = 0
  ctx.on('custom/parallel',async ()=>{ throw new Error('A') })
  ctx.on('custom/parallel',async ()=>{ await Promise.resolve(); called++ })
  ctx.on('custom/parallel',()=>{ throw new Error('B') })
  try { await ctx.parallel('custom/parallel') }
  catch (e) { assert.ok(e instanceof AggregateError); return [called,...e.errors.map(x=>x.message)] }
  return [called]
})
pair('bail skips false and null, but accepts zero',[0,3],ctx => {
  let calls = 0
  for (const value of [false,null,0,4])ctx.on('custom/bail',()=>{calls++;return value})
  return [ctx.bail('custom/bail'),calls]
})
pair('serial stops after an awaited result',['one','two','stop'],async ctx => {
  const order = []
  ctx.on('custom/serial',async ()=>{await Promise.resolve();order.push('one')})
  ctx.on('custom/serial',()=>{order.push('two');return 'stop'})
  ctx.on('custom/serial',()=>{order.push('bad')})
  const result = await ctx.serial('custom/serial')
  return [...order,result]
})
pair('waterfall nests in stack order',['A','B','inner','b','a',42],ctx => {
  const order = []
  for (const key of ['A','B'])ctx.on('custom/around',next=>{
    order.push(key)
    const value = next()
    order.push(key.toLowerCase())
    return value
  })
  const result = ctx.waterfall('custom/around',()=>{order.push('inner');return 42})
  return [...order,result]
})
pair('a waterfall veto never reaches terminal',['veto',0],ctx => {
  let count = 0
  ctx.on('custom/veto',()=> 'veto')
  return [ctx.waterfall('custom/veto',()=>++count),count]
})
pair('one continuation can never execute a terminal twice',[true,1],ctx => {
  let count = 0, denied = false
  ctx.on('custom/once',next=>{next();next()})
  try { ctx.waterfall('custom/once',()=>++count) } catch { denied = true }
  return [denied,count]
})
pair('a service never leaks into a named isolation scope',['outer',undefined,'inner','outer'],ctx => {
  const inner = ctx.isolate('privateValue')
  ctx.provide('privateValue','outer')
  const result = [ctx.get('privateValue'),inner.get('privateValue')]
  inner.provide('privateValue','inner')
  return [...result,inner.get('privateValue'),ctx.get('privateValue')]
})
pair('disposing a plugin removes both listener and service',[42,1,undefined,1],async ctx => {
  let calls = 0
  const plugin = await ctx.plugin({
    name:'service-owner',apply(child) {
      child.provide('sharedAnswer',42)
      child.on('custom/observe',()=>{calls++})
    }
  })
  ctx.emit('custom/observe')
  const result = [ctx.get('sharedAnswer'),calls]
  await plugin.dispose()
  ctx.emit('custom/observe')
  return [...result,ctx.get('sharedAnswer'),calls]
})
