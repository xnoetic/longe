// Usage: node --test prototypes/liupei/playback.test.mjs
import test from 'node:test'
import assert from 'node:assert/strict'
import { start, move, suggest } from './playback.js'
import { scenarios } from './scenarios.js'
import { byKey } from './terms.js'

const scene = id => scenarios.find(s => s.id === id)

test('暂停、单步和继续共用一个位置，旧回放不能越过选择', () => {
  const first = start(scene('revision'))
  const paused = move(first, 'pause')
  assert.equal(paused.phase, 'paused')
  assert.equal(move(paused, 'tick'), paused)
  const stepped = move(paused, 'step')
  assert.equal(stepped.index, 1)
  assert.equal(stepped.phase, 'paused')
  const playing = move(stepped, 'resume')
  assert.equal(playing.phase, 'playing')
  assert.equal(move(playing, 'answer', '先列成待定'), playing)
  assert.equal(first.index, 0)
  let waiting = playing
  for (let i = 0; i < 5; i++) waiting = move(waiting, 'tick')
  assert.equal(waiting.phase, 'waiting')
  for (const command of ['step', 'resume', 'tick', 'pause', 'bogus']) {
    assert.equal(move(waiting, command), waiting)
  }
  assert.equal(move(waiting, 'answer', 'toString'), waiting)
  const chosen = move(waiting, 'answer', '先列成待定')
  assert.equal(chosen.phase, 'playing')
  assert.equal(move(chosen, 'answer', '只改已确认的部分'), chosen)
})

test('各分支的交付范围分别核对，未验、停手和草稿不能变成成功', () => {
  const paths = [
    ['revision', '先列成待定', 'draft', '第 5 版'],
    ['revision', '只改已确认的部分', 'draft', '只改了关窗说明'],
    ['overlap', '试着缩小链接范围', 'pending', '副本里'],
    ['overlap', '停在这里，给我复现步骤', 'stopped', '未继续修改'],
    ['motion', null, 'draft', '保留两种手感'],
    ['handoff', '每个编号留一行', 'pending', '缺失编号'],
    ['handoff', '同名要合计', 'pending', '少算了'],
    ['sessions', null, 'draft', '绑定对象'],
    ['index', null, 'done', '演示副本'],
    ['trial', null, 'draft', '具体规则'],
    ['demo', '验证同名项能分开', 'pending', '选中与复核'],
    ['demo', '让观众走完一次交付', 'draft', '看得见结果']
  ]
  assert.deepEqual(new Set(scenarios.map(s => s.id)), new Set(paths.map(p => p[0])))
  assert.equal(scenarios.length, 8)
  for (const [id, label, expected, result] of paths) {
    let run = start(scene(id))
    const seen = []
    for (let n = 0; n < 30; n++) {
      if (run.phase === 'waiting') {
        const options = Object.keys(run.events[run.index - 1].paths)
        assert.deepEqual(options.sort(), paths.filter(p => p[0] === id).map(p => p[1]).sort())
        run = move(run, 'answer', label)
      }
      const next = move(run, 'tick')
      assert.notEqual(run, next)
      run = next
      const entry = run.events[run.index - 1]
      for (const key of entry.terms || []) assert.ok(byKey[key], key)
      seen.push(entry)
      if (entry.kind === 'finish') break
    }
    assert.equal(run.phase, expected, id)
    assert.equal(run.index, run.events.length)
    const end = seen.at(-1)
    assert.ok(end.result.includes(result) && end.open && end.basis && end.next)
    assert.ok(seen.some(e => e.alternative))
    assert.ok(seen.some(e => ['撤回', '未通过', '未复现', '缺证', '超时'].includes(e.status)), id)
    for (const step of seen.filter(e => e.kind === 'check')) {
      assert.ok(step.source && step.rule && step.observed && step.decision, step.title)
    }
    for (const action of ['tick', 'step', 'answer', 'resume', 'pause']) {
      assert.equal(move(run, action, label), run)
    }
  }
})

test('自由输入仅找相近示例，未命中时不伪造动作', () => {
  assert.deepEqual(suggest('校对一封信', scenarios), [])
  assert.equal(suggest('整理 ISSUE 的新评论', scenarios)[0].id, 'revision')
  assert.equal(suggest('手机按钮点不到', scenarios)[0].id, 'overlap')
  assert.equal(suggest('同样的 Tools 和 Skills', scenarios)[0].id, 'trial')
})
