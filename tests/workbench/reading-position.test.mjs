// S-17. Bound layout reads independently of machine speed.
import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {test} from 'node:test'
import vm from 'node:vm'

test('Long conversations track the visible turn without scrolling the transcript',()=>{
  let reads=0
  const reading={scrollTop:0,clientHeight:300,getBoundingClientRect:()=>({top:10})}
  const messages=new Map()
  const selected=new Set()
  const children=Array.from({length:4096},(_,index)=>{
    const seq=String(index*5+1)
    messages.set('event-'+seq,{getBoundingClientRect(){
      reads++
      return {top:10+index*100-reading.scrollTop}
    }})
    return {
      dataset:{seq},offsetTop:index*12,offsetHeight:12,
      setAttribute:()=>selected.add(index),removeAttribute:()=>selected.delete(index)
    }
  })
  const jump={children,childElementCount:children.length,scrollTop:0,clientHeight:120,
    contains:element=>children.includes(element)}
  const context=vm.createContext({
    reading,pinned:true,document:{activeElement:null},
    $:id=>id==='jump'?jump:messages.get(id)
  })
  vm.runInContext(readFileSync(new URL('../../apps/workbench/conversation.js',import.meta.url),'utf8'),context)
  context.updatePosition()
  assert.deepEqual([...selected],[4095])
  assert.equal(reads,0)
  assert.equal(jump.scrollTop,4096*12-120)

  context.pinned=false
  for(const [top,index] of [[380010,3801],[380009,3800],[0,0]]){
    reads=0
    reading.scrollTop=top
    context.updatePosition()
    assert.deepEqual([...selected],[index])
    assert.ok(reads<=12)
    assert.equal(reading.scrollTop,top)
    assert.equal(jump.scrollTop,index*12)
  }
  context.document.activeElement=children[0]
  reading.scrollTop=5000
  context.updatePosition()
  assert.equal(jump.scrollTop,0)
  context.document.activeElement=null
  context.updatePosition(true)
  assert.equal(jump.scrollTop,51*12-120)

  // The reader browses the rail, then resumes scrolling within the same turn.
  jump.scrollTop=0
  context.updatePosition(false)
  assert.equal(jump.scrollTop,0)
  reading.scrollTop+=5
  context.updatePosition()
  assert.deepEqual([...selected],[50])
  assert.equal(jump.scrollTop,51*12-120)
})
