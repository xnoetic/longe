// S-4 / A-29. Drive the same retry controller as the desktop shell without wall-clock sleeps.
import assert from 'node:assert/strict'
import {test} from 'node:test'
import {observeConnection} from '../../web/connection.js'

function setup() {
  const timers=new Map(), reads=[], states=[], failures=[], transitions=[]
  const clock={
    setTimeout(fn,ms) { timers.set(fn,ms);return fn },
    clearTimeout(fn) { timers.delete(fn) }
  }
  const connection=observeConnection({
    clock,
    read:() => {const work=Promise.withResolvers();reads.push(work);return work.promise},
    change:phase=>transitions.push(phase),
    accept:value=>states.push(value),
    report:error=>failures.push(error.code)
  })
  function tick() {
    assert.equal(timers.size,1)
    const [fn]=timers.keys()
    timers.delete(fn)
    return fn()
  }
  return {connection,timers,reads,states,failures,transitions,tick}
}
const lost={code:'OFFLINE'}

test('A-29 / wait, share manual and automatic probes, pause after two retries, then reset',async()=>{
  const {connection,timers,reads,transitions,states,tick}=setup()
  const first=connection.refresh()
  await Promise.resolve()
  reads[0].reject(lost)
  await first
  const automatic=tick()
  const manual=connection.refresh()
  await Promise.resolve()
  assert.equal(reads.length,2)
  reads[1].reject(lost)
  await Promise.all([automatic,manual])
  const retry=connection.refresh()
  await Promise.resolve()
  assert.equal(timers.size,0)
  reads[2].reject(lost)
  await retry
  assert.deepEqual(transitions,['waiting','retrying','waiting','retrying','paused'])
  assert.equal(timers.size,0)
  const again=connection.refresh()
  await Promise.resolve()
  reads[3].resolve('fresh')
  await again
  assert.deepEqual(states,['fresh'])
  assert.equal(connection.phase,'connected')
  const next=connection.refresh()
  await Promise.resolve()
  reads[4].reject(lost)
  await next
  assert.equal(connection.phase,'waiting')
  connection.end()
  assert.equal(timers.size,0)
})

test('A-29 / late state cannot replace a newer read or reopen an expired window',async()=>{
  const {connection,timers,reads,states}=setup()
  const older=connection.refresh()
  await Promise.resolve()
  const newer=connection.refresh(true)
  await Promise.resolve()
  reads[1].resolve('latest')
  await newer
  reads[0].reject(lost)
  await older
  assert.equal(connection.phase,'connected')
  assert.equal(timers.size,0)
  const last=connection.refresh()
  await Promise.resolve()
  connection.end()
  reads[2].resolve('late')
  await last
  await connection.refresh(true)
  assert.equal(connection.phase,'ended')
  assert.equal(reads.length,3)
  assert.deepEqual(states,['latest'])
})

test('A-29 / a definite refusal is reported and cancels the automatic retry',async()=>{
  const {connection,timers,reads,failures,tick}=setup()
  const first=connection.refresh()
  await Promise.resolve()
  reads[0].reject(lost)
  await first
  const pending=tick()
  await Promise.resolve()
  reads[1].reject({code:'UNAUTHORIZED'})
  await pending
  assert.deepEqual(failures,['UNAUTHORIZED'])
  assert.equal(timers.size,0)
  connection.end()
  assert.equal(connection.ended,true)
})
