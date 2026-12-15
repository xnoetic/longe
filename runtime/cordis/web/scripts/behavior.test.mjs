// #13. Load the pinned DSH oracle and the real Longe port independently. Neither side imports
// the other implementation. Each observation also has an explicit product expectation.
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build } from 'esbuild'
import assert from 'node:assert/strict'
import { test } from 'node:test'

const base = fileURLToPath(new URL('../../',import.meta.url))
const pin = JSON.parse(readFileSync(resolve(base,'parity/dsh.json')))
const gitBlob = data => createHash('sha1').update('blob '+data.length+'\0').update(data).digest('hex')
assert.equal(pin.commit,'bb6cdc38265d7e445b9ae6e18ff025cc918a9b87')
assert.equal(Object.keys(pin.files).length,29)
for (const [name,sha] of Object.entries(pin.files))
  assert.equal(gitBlob(readFileSync(resolve(base,name))),sha,'reference drift in '+name)

async function framework(directory,scope) {
  const root = resolve(base,directory,'vendor')
  const patch = directory === 'web'
    ? "export {applyEntryPatches as overlay} from './include/src/overlay.ts'"
    : "import {applyPatches} from './include/src/patch.ts'; export const overlay = (...args) => applyPatches(...args).data"
  const bundle = await build({
    stdin: {resolveDir:root, loader:'ts', contents: [
      "export { Context } from './cordis/src/index.ts'",
      "export { TimerService } from './timer/src/index.ts'",
      "export { isJsExpr, interpolate } from './loader/src/config/utils.ts'",
      "export { equalExceptVolatile } from './loader/src/config/diff.ts'",
      "export { default as Schema } from './schemastery/src/index.ts'",
      patch
    ].join('\n')},
    absWorkingDir:root, write:false,
    alias:{[scope+'/cosmokit']:resolve(base,'web/vendor/cosmokit/src/index.ts'),
           [scope+'/cordis']:resolve(root,'cordis/src/index.ts')},
    bundle:true, platform:'node', target:'node24', format:'esm'
  })
  const body = Buffer.from(bundle.outputFiles[0].contents).toString('base64')
  return import('data:text/javascript;base64,'+body)
}
const DSH = await framework('parity/reference','@deepseek-ai')
const Longe = await framework('web','@longe')
for (const name of ['Context','TimerService','Schema','overlay','isJsExpr','equalExceptVolatile'])
  assert.notEqual(Longe[name],DSH[name])
function pair(name,expected,operation) {
  test(name, {timeout:5000}, async () => {
    const reference = await operation(new DSH.Context(),DSH)
    const actual = await operation(new Longe.Context(),Longe)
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
// S-5, A-33 item 4. Same input as tests/Longe.Host.Tests/CrossEndEventTests.cs. The legacy .NET
// EmitAsync (stop at the first failure, rethrow it unwrapped) corresponds to serial, not to emit.
pair('cross-end input per dispatch mode',{
  emit:{seen:['A','second','B'],error:['AggregateError','one or more listeners of event "custom/cross-end-emit" failed','A','B']},
  serial:{seen:['A'],error:['Error','A']},
  parallel:{seen:['A','second','B'],error:['AggregateError','one or more listeners of event "custom/cross-end-parallel" failed','A','B']},
  bail:{seen:['A'],error:['Error','A']},
},async ctx => {
  const result = {}
  for (const mode of ['emit','serial','parallel','bail']) {
    const seen = [], name = 'custom/cross-end-'+mode
    ctx.on(name,()=>{ seen.push('A'); throw new Error('A') })
    ctx.on(name,()=>{ seen.push('second') })
    ctx.on(name,()=>{ seen.push('B'); throw new Error('B') })
    let error
    try { await ctx[mode](name) } catch (e) { error = e }
    result[mode] = {seen, error: error instanceof AggregateError
      ? ['AggregateError',error.message,...error.errors.map(x=>x.message)]
      : [error.constructor.name,error.message]}
  }
  return result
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

// A-33. Dispose through the actual plugin scope. Use long-lived timers and close them
// synchronously. A forgotten waiter must fail the test instead of disappearing.
async function withTimer(ctx, TimerService, run) {
  let timer
  const owner = await ctx.plugin({name:'timer-owner',apply(child) {
    timer = new TimerService(child)
  }})
  assert.ok(timer)
  let closing
  const close = () => closing ??= owner.dispose()
  try { return await run(timer,close) }
  finally { await close() }
}
for (const kind of ['return','throw','dispose']) {
  const end = kind === 'return' ? 'end' : kind === 'throw' ? 'stopped' : 'Context has been disposed'
  pair('closing interval by '+kind+' settles both waiters and later reads',[end,end,end],
    (ctx,{TimerService}) => withTimer(ctx,TimerService,async (timer,close) => {
      const ticks = timer.interval(60000)
      const observe = () => ticks.next().then(r=>r.done ? r.value : 'tick', err=>err.message)
      const first = observe(), second = observe()
      if (kind === 'return') await ticks.return('end')
      if (kind === 'throw') await ticks.throw(new Error('stopped'))
      if (kind === 'dispose') await close()
      return Promise.all([first,second,observe()])
    }))
}
pair('throttle after disposal cannot invoke a leading call, with or without trailing',[],
  (ctx,{TimerService}) => withTimer(ctx,TimerService,async (timer,close) => {
    const log = []
    const tasks = [true,false].map(flag=>timer.throttle(()=>log.push(flag),0,flag))
    await close()
    tasks.forEach(task=>task())
    return log
  }))
pair('disposing the scope cancels pending and future debounce work',[],
  (ctx,{TimerService}) => withTimer(ctx,TimerService,async (timer,close) => {
    const log = []
    const call = timer.debounce(value=>log.push(value),1)
    call(1)
    await close()
    call(2)
    await new Promise(resolve=>setTimeout(resolve,10))
    return log
  }))
pair('disposing the scope rejects timeout waiters and removes callbacks',['Context has been disposed',0],
  (ctx,{TimerService}) => withTimer(ctx,TimerService,async (timer,close) => {
    let calls = 0
    const pending = timer.timeout(60000).then(()=>'resolved',e=>e.message)
    timer.timeout(()=>{ calls++ },1)
    await close()
    await new Promise(resolve=>setTimeout(resolve,10))
    return [await pending,calls]
  }))

pair('non-string loader markers remain literal values',[false,false,true,9],
  (_, {isJsExpr,interpolate}) => {
    const input = {__jsExpr:9}
    return [isJsExpr(input),isJsExpr({__jsExpr:null}),isJsExpr({__jsExpr:'1'}),interpolate({},input).__jsExpr]
  })
pair('nested expressions are evaluated in the supplied context without changing raw data',[8,16,'width * 2'],
  (_, {interpolate}) => {
    const raw = [{panel:{size:{__jsExpr:'width * 2'}}}]
    return [interpolate({width:4},raw)[0].panel.size,interpolate({width:8},raw)[0].panel.size,
            raw[0].panel.size.__jsExpr]
  })
pair('schema diff ignores only volatile fields at the declared depth',[true,false,false],
  (_, {Schema,equalExceptVolatile}) => {
    const schema = Schema.object({panel:Schema.object({position:Schema.number().volatile(),title:Schema.string()})})
    const compare = panel => equalExceptVolatile({panel:{position:1,title:'a'}},{panel},schema)
    return [compare({position:8,title:'a'}),compare({position:1,title:'b'}),compare({position:1,title:'a',extra:1})]
  })
pair('raw schema comparison never evaluates expression text',[true,false],
  (_, {Schema,equalExceptVolatile}) => {
    const schema = Schema.object({block:Schema.object({x:Schema.number().volatile()})})
    const raw = {block:{__jsExpr:'unknownOption.x'}}
    return [equalExceptVolatile(raw,structuredClone(raw),schema),
            equalExceptVolatile(raw,{block:{__jsExpr:'otherOption.x'}},schema)]
  })

const group = () => [{id:'A',name:'group',group:true,config:[{id:'old',name:'row'}]}]
pair('a reload without overlays owns a detached tree',['row',0],
  (_, {overlay}) => {
    const data = group(), warnings = []
    const copy = overlay(data,undefined,m=>warnings.push(m))
    copy[0].config[0].name = 'changed'
    return [data[0].config[0].name,warnings.length]
  })
pair('removing the second patch restores the inserted entry',[true,false,true,0],
  (_, {overlay}) => {
    const data = group(), insert = {id:'A',insert:[{id:'B',name:'row'}]}, warnings = []
    const patches = [insert,{id:'B',disabled:true}]
    const before = JSON.stringify({data,patches})
    const run = list => overlay(data,list,m=>warnings.push(m))[0].config[1].disabled ?? false
    return [run(patches),run([insert]),JSON.stringify({data,patches})===before,warnings.length]
  })
pair('a replaced group forgets old ids and indexes newly supplied children',['new',true,'old',true],
  (_, {overlay}) => {
    const data = group(), warnings = []
    const patches = [{id:'A',config:[{name:'row',id:'new'}]},{id:'old',disabled:true},{id:'new',disabled:true}]
    const before = JSON.stringify({data,patches})
    const [item] = overlay(data,patches,(_,id)=>warnings.push(id))[0].config
    return [item.id,item.disabled,warnings.join(','),JSON.stringify({data,patches})===before]
  })
pair('failed patches warn without changing the target',[true,4],
  (_, {overlay}) => {
    const data = group(), warnings = []
    const patches = [{id:'old',name:'different',disabled:true},{id:'old',insert:[]},{id:'absent',insert:[]},{}]
    const result = overlay(data,patches,m=>warnings.push(m))
    return [JSON.stringify(data)===JSON.stringify(result),warnings.length]
  })

// A-33. RuntimeAcceptance.cs feeds the same probe to the real .NET Host. The
// differences between a synchronous notification and awaited emit are deliberate.
const probe = JSON.parse(readFileSync(resolve(base,'../../tests/fixtures/runtime-events.json')))
pair('A-33 shared event inputs',[probe.handlers,probe.failures,probe.failures,
  [probe.expectedCalls,probe.result],[probe.expectedCalls,probe.result]],async ctx => {
  const trace = []
  for (const name of probe.handlers) ctx.on('handoff/notify',()=>{
    trace.push(name)
    if (name !== 'ok') throw new Error(name)
  })
  let sync, parallel
  try { ctx.emit('handoff/notify') }
  catch (e) { assert.ok(e instanceof AggregateError); sync=e.errors.map(x=>x.message) }
  const delivered = [...trace]
  trace.length = 0
  try { await ctx.parallel('handoff/notify') }
  catch (e) { assert.ok(e instanceof AggregateError); parallel=e.errors.map(x=>x.message) }
  assert.deepEqual(trace,probe.handlers)
  let calls = 0
  for (const value of probe.shortCircuit) ctx.on('handoff/value',()=>{calls++;return value})
  const bailed = ctx.bail('handoff/value')
  const bail = [calls,bailed]
  calls = 0
  const serial = await ctx.serial('handoff/value')
  return [delivered,sync,parallel,bail,[calls,serial]]
})
