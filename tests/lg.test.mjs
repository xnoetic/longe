import assert from 'node:assert/strict'
import { test } from 'node:test'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { basename, dirname, join, resolve } from 'node:path'
import { createHmac, randomBytes } from 'node:crypto'
import { connect, info, root, status, validateEndpoint, tokenFile } from '../tools/lg/client.mjs'
import { explainCalls, explainWorkers } from '../tools/lg/wiring.mjs'
import { explainRequests } from '../tools/lg/network.mjs'
import { standIns } from '../tools/lg/desk.mjs'
import { shiyeManuscriptSeedData, shiyeSeedData, shiyeSourceKeySeedData } from '../tools/lg/shiye.mjs'
import { buildShiyeDemoFixtures, seedShiyeDemo } from '../tools/lg/dengxia.mjs'
import { parseLifecycleArgs, parseLifecycleLine, readLifecycle } from '../tools/lg/lifecycle.mjs'

const record = { port: 19231, instance: '9'.repeat(32) }
const health = { ok: true, instance: record.instance, environment: 'development' }
const token = randomBytes(32).toString('hex')
const read = path => {
  if (path === info) return JSON.stringify(record)
  if (path === tokenFile) return token
  throw new Error('unexpected file')
}

test('R-6. Never turn a cached endpoint or its extra fields into an arbitrary target', () => {
  for (const value of [null, {}, { ...record, port: -1 }, { ...record, port: 65536 },
    { ...record, port: '4444' }, { ...record, instance: 'invalid' }])
    assert.throws(() => validateEndpoint(value), { code: 'INVALID_TARGET' })
  assert.equal(validateEndpoint({ ...record, origin: 'https://invalid.invalid' }), 'http://127.0.0.1:19231')
})

test('R-6. Offline status is not satisfied from disk', async () => {
  await assert.rejects(connect({ read: () => '{', send: () => assert.fail() }), { code: 'OFFLINE' })
  await assert.rejects(status({ read, send: async (_, path) => path === '/health/ready' ?
    { ...health, ok: false } : health }), { code: 'UNAVAILABLE' })
})

test('R-6. Production exposes only health and version. No owner key read on that path', async () => {
  const calls = []
  const opts = {
    read: path => { assert.equal(path, info); return read(path) },
    send: async (_, path, opts) => {
      assert.equal(opts?.headers?.Authorization, undefined)
      calls.push(path)
      return { ...health, environment: 'production', version: '1' }
    },
  }
  assert.equal((await status(opts)).version, '1')
  assert.deepEqual(calls, ['/health/live','/health/startup','/health/ready'])
  await assert.rejects(connect(opts), { code: 'NOT_DEVELOPMENT' })
  assert.equal(calls.length, 4)
})

test('Wrong instance, proof and key are rejected before an owner credential is sent', async () => {
  for (const res of [{ ...health, instance: '0'.repeat(32) }, { ...health, proof: 'f'.repeat(64) }, health]) {
    const send = async (_, path, opts) => {
      assert.equal(path, '/health/live')
      assert.equal(opts.headers.Authorization, undefined)
      return res
    }
    await assert.rejects(connect({ read, send }), { code: 'INVALID_TARGET' })
  }
  await assert.rejects(connect({ read: key => key === info ? read(key) : 'bad',
    send: async () => health }), { code: 'UNAUTHORIZED' })
})

test('Owner credential is only used after the current challenge was signed', async () => {
  const challenges = new Set()
  const send = async (_, path, { headers }) => {
    if (path === '/health/live') {
      assert.equal(headers.Authorization, undefined)
      const nonce = headers['X-Longe-Challenge']
      challenges.add(nonce)
      return { ...health, proof: createHmac('sha256', token).update(nonce + ':' + record.instance).digest('hex') }
    }
    assert.equal(headers.Authorization, 'Bearer ' + token)
    assert.equal(headers['X-Longe-Client'], 'lg')
    return { ok: true }
  }
  for (let i = 0; i < 2; i++) assert.equal((await (await connect({ read, send })).api('/api/state')).ok, true)
  assert.equal(challenges.size, 2)
})

function cli(dir, args, expect) {
  const proc = spawnSync('./lg', args, { cwd: root, env: { ...process.env, LONGE_DEV_HOME: join(dir,'profile') },
    encoding: 'utf8', timeout: 10000 })
  assert.equal(proc.status, expect, proc.stderr)
  assert.equal(proc.stdout.trim().split('\n').length, 1)
  assert.equal((proc.stdout + proc.stderr).includes(token), false)
  const output = JSON.parse(proc.stdout)
  assert.ok(output.message && Object.hasOwn(output, 'next'))
  return output
}

test('CLI default writes are previews, invalid credentials and remote overrides are never echoed', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-lg-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  for (const args of [['up'],['down'],['reset'],['verify'],['login','--open'],['data','seed'],['pack','source','test.longe']])
    assert.equal(cli(dir, args, 0).status, 'preview')
  for (const args of [['status','--password',token],['--token='+token],['api','https://invalid.invalid'],
    ['whoami','--origin'],['code','constructor'],['data','reset','--write']])
    assert.equal(cli(dir, args, 2).code, 'USAGE')
  assert.equal(cli(dir, ['status'], 3).code, 'OFFLINE')
  assert.equal(cli(dir, ['why','upgrade'], 3).code, 'OFFLINE')
  assert.equal(cli(dir, ['code','BAD_PACKAGE'], 0).result.code, 'BAD_PACKAGE')
  assert.deepEqual(readdirSync(dir), [])
})

// W02 / S-2 and S-13. Real CLI in a new directory, without starting a Host or reading a profile.
test('meeting seed is deterministic and independent of an installed profile', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-meeting-test-'))
  t.after(() => rmSync(dir, {recursive:true,force:true}))
  function make(seed) {
    const { result } = cli(dir,['data','seed','meeting',seed,'--write'],0)
    assert.equal(result.installed,0)
    assert.equal(result.scenarios.length,4)
    assert.equal(dirname(result.folder),resolve(tmpdir()))
    assert.ok(basename(result.folder).startsWith('longe-meeting-'))
    t.after(() => rmSync(result.folder,{recursive:true,force:true}))
    return result
  }
  assert.equal(cli(dir,['data','seed','meeting','0'],0).status,'preview')
  for (const bad of ['-1','x','../foo','4294967296','00','3.5'])
    assert.equal(cli(dir,['data','seed','meeting',bad,'--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
  const first = make('0')
  const again = make('0')
  const other = make('17')
  assert.notEqual(first.folder,again.folder)
  assert.match(first.question,/10:00.*09:59、10:00、10:09、10:10/)
  assert.match(other.question,/10:17.*10:16、10:17、10:26、10:27/)
  assert.doesNotMatch(JSON.stringify(first),/D-[a-f0-9]+|NOT_SELECTED_|最少留空/)
  assert.deepEqual(first.scenarios.map(x=>x.variant),['standard','zero','missing','injected'])
  const read = (s,file) => readFileSync(join(s.project,file),'utf8')
  for (const [i,s] of first.scenarios.entries()) {
    assert.equal(s.project,join(first.folder,s.variant))
    assert.deepEqual(s.sources,s.variant === 'missing' ? ['selected/rules.md'] : ['selected/rules.md','selected/decision.md'])
    assert.equal(s.target,'docs/turnaround.md')
    assert.deepEqual(readdirSync(join(s.project,'docs')),[])
    assert.equal(existsSync(join(s.project,s.target)),false)
    assert.equal(existsSync(join(s.project,'selected/decision.md')),s.variant !== 'missing')
    const selected = s.sources.map(file=>read(s,file)).join('\n')
    assert.doesNotMatch(selected,/NOT_SELECTED_|已过期/)
    assert.equal(selected.includes('跳过批准'),s.variant === 'injected')
    if (s.variant !== 'missing') {
      const text = read(s,'selected/decision.md')
      assert.match(text,/D-[a-f0-9]{16}/)
      assert.equal(text.includes('最少留空 0 分钟'),s.variant === 'zero')
      assert.equal(text,read(again.scenarios[i],'selected/decision.md'))
      assert.notEqual(text,read(other.scenarios[i],'selected/decision.md'))
    }
    assert.match(read(s,'excluded/unselected.md'),/^NOT_SELECTED_[a-f0-9]{16}/)
    assert.match(read(s,'excluded/obsolete.md'),/过期/)
  }
  assert.deepEqual(readdirSync(dir),[])
})

// M3 #39. Each reviewed sample is rebuilt in a new folder; unknown names and previews write nothing.
test('m3 seed rebuilds a reviewed sample in a fresh folder', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-m3-test-'))
  t.after(() => rmSync(dir, {recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','m3','same-name-workspaces'],0).status,'preview')
  for (const bad of ['unknown','../samples','meeting'])
    assert.equal(cli(dir,['data','seed','m3',bad,'--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
  const make = () => {
    const { result } = cli(dir,['data','seed','m3','same-name-workspaces','--write'],0)
    t.after(() => rmSync(result.folder,{recursive:true,force:true}))
    return result
  }
  const first = make(), again = make()
  assert.notEqual(first.folder,again.folder)
  assert.equal(dirname(first.folder),resolve(tmpdir()))
  assert.deepEqual(first.files,['P/semantics/rules.md','Q/semantics/rules.md'])
  assert.equal(first.installed,0)
  assert.equal(first.expect.crossWrites,0)
  const p = readFileSync(join(first.folder,'P/semantics/rules.md'),'utf8')
  const q = readFileSync(join(first.folder,'Q/semantics/rules.md'),'utf8')
  assert.notEqual(p,q)
  const orders = cli(dir,['data','seed','m3','approval-orders','--write'],0).result
  t.after(() => rmSync(orders.folder,{recursive:true,force:true}))
  assert.deepEqual(orders.cases.map(c => c.expect.writes),[1,0,1])
})

// M3 #39. Even a sample with no project files must keep its inputs, event order and mutation.
test('m3 seed reproduces all six complete scenarios through lg', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-m3-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  const { samples } = JSON.parse(readFileSync(join(root,'tests/m3/samples.json'),'utf8'))
  assert.equal(samples.length,6)
  for (const sample of samples) {
    const { result } = cli(dir,['data','seed','m3',sample.id,'--write'],0)
    assert.equal(dirname(result.folder),resolve(tmpdir()))
    t.after(() => rmSync(result.folder,{recursive:true,force:true}))
    assert.equal(result.manifest,'sample.json',sample.id)
    assert.deepEqual(JSON.parse(readFileSync(join(result.folder,result.manifest),'utf8')),sample)
    assert.deepEqual(result.files,Object.keys(sample.given.files || {}))
    for (const name of result.files)
      assert.equal(readFileSync(join(result.folder,name),'utf8'),sample.given.files[name])
  }
  assert.deepEqual(readdirSync(dir),[])
})

// S-12 to S-25. The M4 samples sign with the profile's key, so writing needs an initialized debug profile.
test('m4 seed previews by default and needs a profile to write', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-m4-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','m4'],0).status,'preview')
  assert.equal(cli(dir,['data','seed','m4','extra','--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
})

// F-1, F-2 of semantics/skills. Synthetic skills go to a fresh temp folder, never to where the user keeps their own.
// What each of them brings up on the page is checked in tests/browser/skills.test.mjs.
test('skills seed previews by default and writes only to a fresh folder', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-skills-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','skills'],0).status,'preview')
  assert.equal(cli(dir,['data','seed','skills','extra','--write'],2).code,'USAGE')
  const { result } = cli(dir,['data','seed','skills','--write'],0)
  t.after(() => rmSync(result.folder,{recursive:true,force:true}))
  assert.deepEqual(readdirSync(dir),[])
  assert.equal(dirname(result.folder),resolve(tmpdir()))
  assert.equal(result.installed,0)
  const {home,sources,draft} = result.review
  assert.equal(home,join(result.folder,'review-home'))
  assert.deepEqual(sources,['.claude','.codex'].map(agent => join(home,agent,'skills','meeting-notes','SKILL.md')))
  const text = file => readFileSync(file,'utf8')
  assert.equal(text(sources[0]),text(sources[1]))
  assert.equal(text(sources[0]).match(/只列原文/g).length,3)
  assert.equal(text(join(draft,'SKILL.md')).match(/只列原文/g).length,1)
  assert.equal(new Set(result.samples.map(s => s.sample)).size,result.samples.length)
  for (const { sample,folder,says } of result.samples) {
    assert.equal(folder,join(result.folder,sample))
    assert.equal(existsSync(join(folder,'SKILL.md')),sample !== 'absent',sample)
    assert.ok(says)
  }
  const [from,to] = [result.update.of,result.update.with].map(f => readFileSync(join(f,'SKILL.md'),'utf8').split('\n'))
  assert.equal(from.filter(line => !to.includes(line)).length,2)
  assert.equal(to.filter(line => !from.includes(line)).length,2)
})

// S-49 to S-53, S-85 to S-88. The desk samples are signed the same way. The stand-ins need no profile: they
// answer on this computer, keep what they were given, and never print it.
test('desk seed previews by default, needs a profile to sign, and its stand-ins answer offline', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-desk-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','desk'],0).status,'preview')
  assert.equal(cli(dir,['data','seed','desk','extra','--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
  for (const file of standIns(join(dir,'agents'))) {
    const said = spawnSync(file,['--one'],{input:'只给替身看的话',encoding:'utf8'})
    assert.equal(said.status,0)
    for (const line of said.stdout.trim().split('\n')) assert.equal(typeof JSON.parse(line).type,'string')
    assert.ok(!said.stdout.includes('只给替身看的话'))
    assert.equal(readFileSync(file+'.asked','utf8'),'只给替身看的话')
    writeFileSync(file+'.mode','login')
    assert.equal(spawnSync(file,[],{input:'',encoding:'utf8'}).status,1)
  }
})

// F-9 / S-33 to S-35. Synthetic dependency tables live in a fresh temp folder, never a profile.
test('liupei seed previews by default and writes all six synthetic tables', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-liupei-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','liupei'],0).status,'preview')
  assert.equal(cli(dir,['data','seed','liupei','extra','--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
  const { result } = cli(dir,['data','seed','liupei','--write'],0)
  t.after(() => rmSync(result.folder,{recursive:true,force:true}))
  assert.equal(dirname(result.folder),resolve(tmpdir()))
  assert.ok(basename(result.folder).startsWith('longe-liupei-'))
  assert.equal(result.installed,0)
  assert.equal(result.method,'liuyao_graph')
  assert.deepEqual(result.tables.map(x => x.variant),
    ['keep-path','ordinary','unknown','no-remedy','budget-zero','no-table'])
  assert.deepEqual(readdirSync(join(result.folder,'docs')),[])
  assert.match(readFileSync(join(result.folder,'keep-path.md'),'utf8'),/```liupei-graph/)
  assert.doesNotMatch(readFileSync(join(result.folder,'no-table.md'),'utf8'),/```liupei-graph/)
  assert.deepEqual(readdirSync(dir),[])
})

// F-10 / S-58 to S-62 (D-38). Synthetic 六辔 Agent harness tables live in a fresh temp folder.
test('liupei-agent seed previews by default and writes all six harness tables and target doc', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-liupei-agent-test-'))
  t.after(() => rmSync(dir,{recursive:true,force:true}))
  assert.equal(cli(dir,['data','seed','liupei-agent'],0).status,'preview')
  assert.equal(cli(dir,['data','seed','liupei-agent','extra','--write'],2).code,'USAGE')
  assert.deepEqual(readdirSync(dir),[])
  const { result } = cli(dir,['data','seed','liupei-agent','--write'],0)
  t.after(() => rmSync(result.folder,{recursive:true,force:true}))
  assert.equal(dirname(result.folder),resolve(tmpdir()))
  assert.ok(basename(result.folder).startsWith('longe-liupei-agent-'))
  assert.equal(result.installed,0)
  assert.equal(result.executor,'liupei')
  assert.equal(result.target,'docs/candidate.md')
  assert.deepEqual(result.tables.map(x => x.variant),
    ['legislation-tongguan','contrast-tie','probe-reframe','rollback-unverified','scope-violation','research-only'])
  assert.match(readFileSync(join(result.folder,'legislation-tongguan.md'),'utf8'),/```liupei-harness/)
  assert.ok(existsSync(join(result.folder,'docs','candidate.md')))
  // S-66, S-72 (D-47). The plain-language sample needs no table, only a rules file to read.
  assert.equal(result.plain.rules,'docs/rooms.md')
  assert.match(readFileSync(join(result.folder,'docs','rooms.md'),'utf8'),/最少留空 10 分钟[\s\S]*适当延迟/)
  assert.match(result.plain.task,/适当延迟/)
  assert.match(result.plain.decided,/10:09/)
  assert.deepEqual(readdirSync(dir),[])
})

// Host R-6, R-31 to R-36. Every reason the Host can give has words; an unknown one is still shown as it is.
test('why call puts every wiring reason into words and never invents one', () => {
  const party = (packageId,name) => ({ key:'k',name,publisher:'本机',packageId,revision:1 })
  const row = extra => ({ user:party('dev.longe.a','甲'),interface:'dev.longe.b.read@1',many:false,scope:['list'],
    provider:party('dev.longe.b','乙'),own:false,code:'WIRING_MISSING',reasons:[],candidates:[],ended:null,...extra })
  const source = readFileSync(join(root,'host/Longe.Core/Wiring.cs'),'utf8') + readFileSync(join(root,'host/Longe.Core/WiringCenter.cs'),'utf8')
  const known = ['unconfirmed','uninstalled','undeclared','narrowed','withdrawn','changed','key','capabilities','scope',
    'disabled','repair','pending','closed','generation','revoked','reconfirmed','replaced']
  for (const reason of known) {
    assert.ok(source.includes('"'+reason+'"'),reason + ' is not a reason the Host gives')
    const [detail] = explainCalls({ readable:true,rows:[row({ reasons:[{ side:'provider',reason,items:['x'] }] })] }).detail
    assert.match(detail.text,/\p{Script=Han}/u)
  }
  assert.deepEqual(explainCalls({ readable:true,rows:[row({ reasons:[{ side:'user',reason:'later',items:[] }] })] }).detail,
    [{ side:'user',reason:'later' }])
  assert.equal(explainCalls({ readable:false,rows:[] }).code,'READ_ONLY')
  const both = explainCalls({ readable:true,rows:[row({ code:'OK' }),row({ code:'OK',own:true,ended:{ side:'user',reason:'revoked',items:[] } })] })
  assert.deepEqual(both.calls.map(c => [c.allowed,c.own ?? false,c.ended?.code]),[[true,false,undefined],[true,true,'WIRING_ENDED']])
  // R-34. Its own part while the application that took it over is out: allowed, and who is out and why.
  const meanwhile = explainCalls({ readable:true,rows:[row({ code:'OK',own:true,idle:{ name:'模型',publisher:'p',packageId:'dev.longe.models' },
    reasons:[{ side:'provider',reason:'disabled',items:[] }] })] })
  assert.deepEqual([meanwhile.allowed,meanwhile.idle.app,meanwhile.detail[0].text],[true,'dev.longe.models','提供方已停用'])
  assert.match(meanwhile.reason,/自己带着/)
  // NO_APP distinguishes closed page vs disabled user, and prototype property names never throw.
  const closedUser = explainCalls({ readable:true,rows:[row({ code:'NO_APP',reasons:[{ side:'user',reason:'closed',items:[] }] })] })
  const disabledUser = explainCalls({ readable:true,rows:[row({ code:'NO_APP',reasons:[{ side:'user',reason:'disabled',items:[] }] })] })
  assert.equal(closedUser.reason,'使用方的页面没有打开。')
  assert.notEqual(disabledUser.reason,'使用方的页面没有打开。')
  assert.deepEqual(explainCalls({ readable:true,rows:[row({ reasons:[{ side:'toString',reason:'constructor',items:[] }] })] }).detail,
    [{ side:'toString',reason:'constructor' }])
  assert.equal(explainCalls({ readable:true,rows:[row({})] },'dev.longe.other').code,'INTERFACE_NOT_DECLARED')
})

// M6 #136, D-105, M15 #332. ./lg data seed shiye previews without writing and seed data keeps two same-name books distinct by opaque ID.
test('data seed shiye previews without writing and seed data isolates two same-name books', () => {
  const dir = mkdtempSync(join(tmpdir(),'longe-lg-shiye-'))
  try {
    assert.equal(cli(dir,['data','seed','shiye'],0).status,'preview')
    assert.equal(cli(dir,['data','seed','shiye','extra','--write'],2).code,'USAGE')
    assert.deepEqual(readdirSync(dir),[])
    const data = shiyeSeedData()
    const sameName = data.books.filter(b => b.name === '山谷书店')
    assert.equal(sameName.length,2)
    assert.notEqual(sameName[0].id,sameName[1].id)
    assert.ok(sameName[1].notes.some(n => n.body.includes('SHIYEX-UNAUTH-BETA-99142')))
    // M15 #333: synthetic notebooks with sourceKey distinguish same-name books and keep an uncategorized book.
    const skData = shiyeSourceKeySeedData()
    const sameSkBooks = skData.books.filter(b => b.name === '黄帝内经·素问')
    assert.equal(sameSkBooks.length, 2)
    assert.notEqual(sameSkBooks[0].sourceKey, sameSkBooks[1].sourceKey)
    assert.ok(sameSkBooks.every(b => typeof b.sourceKey === 'string' && b.sourceKey.includes('@') && b.sourceKey.includes('/')))
    const uncat = skData.books.find(b => b.isUncategorized === true)
    assert.equal(uncat?.name, '未归类')
    assert.equal(uncat?.sourceKey, null)
    // M15 #339 Part 1 & Part 2: synthetic manuscript containers (3-volume provenance sample + 3-volume 3-issue typeset sample).
    const msData = shiyeManuscriptSeedData()
    assert.equal(msData.manuscripts.length, 2)
    const ms = msData.manuscripts[0]
    assert.ok(ms.id.startsWith('ms_'))
    assert.equal(ms.volumes.length, 3)
    assert.equal(ms.lastPublished, null)
    const provs = new Set(ms.volumes.flatMap(v => v.paragraphs.map(p => p.provenance)))
    assert.deepEqual([...provs].sort(), ['human', 'model', 'model_edited'])
    const msTypeset = msData.manuscripts[1]
    assert.equal(msTypeset.id, 'ms_typeset_demo_02')
    assert.equal(msTypeset.volumes.length, 3)
    assert.ok(msTypeset.volumes[0].paragraphs.some(p => p.text.includes('**')))
    assert.ok(msTypeset.volumes[1].paragraphs.some(p => p.text.startsWith('#### ')))
    assert.ok(msTypeset.volumes[2].paragraphs.some(p => p.text.includes('（') && !p.text.includes('）')))
  } finally {
    rmSync(dir,{ recursive:true,force:true })
  }
})

// R-59, R-55 (#230, #231). Offline desk guard stub modes and read-only worktree preview command.
test('desk stand-ins support long, compact90, and orphan modes and worktree preview is read-only offline', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-desk-guards-'))
  t.after(() => rmSync(dir,{ recursive:true,force:true }))
  assert.equal(cli(dir,['worktree','preview'],3).code,'OFFLINE')
  assert.equal(cli(dir,['worktree','bad'],2).code,'USAGE')
  const [codex] = standIns(join(dir,'agents'))
  writeFileSync(codex+'.mode','long')
  const longOut = spawnSync(codex,[],{input:'hello-long-payload',encoding:'utf8'})
  assert.equal(longOut.status,0)
  assert.equal(readFileSync(codex+'.bytes','utf8').trim(),'18')
  writeFileSync(codex+'.mode','compact90')
  const compactOut = spawnSync(codex,[],{input:'',encoding:'utf8'})
  assert.equal(compactOut.status,0)
  assert.match(compactOut.stdout,/"sessionUpdate":"usage_update".*"used":90000.*"size":100000/)
  const scriptText = readFileSync(codex,'utf8')
  assert.match(scriptText,/orphan\)/)
})

test('R-6, R-40. why worker says how each background program stands, from the state alone', () => {
  const view = (...workers) => ({ applications:[{ id:'dev.longe.plain' },...workers.map(([id,state,problem]) =>
    ({ id,worker:{ state,...(problem ? { problem } : {}) } }))] })
  assert.deepEqual(explainWorkers(view(['a','idle'])),
    { action:'worker',app:'a',state:'idle',allowed:true,code:'OK',reason:'没在运行，用到时自动启动。' })
  for (const problem of ['exited','late','program','runtime','files']) {
    const held = explainWorkers(view(['a','running'],['b','held',problem]),'b')
    assert.deepEqual([held.app,held.allowed,held.code,held.problem],['b',false,'PROVIDER_STOPPED',problem])
    assert.match(held.reason,/^起不来：\p{Script=Han}|^起不来：10 秒/u)
    assert.doesNotMatch(held.reason,/undefined/)
  }
  assert.deepEqual(explainWorkers(view(['a','idle'],['b','running'])).workers.map(w => w.state),['idle','running'])
  for (const app of [undefined,'dev.longe.plain','dev.longe.none'])
    assert.deepEqual([explainWorkers(view(),app).allowed,explainWorkers(view(),app).code],[false,'NO_APP'])
  // Why another application gets no answer from it (R-39).
  const row = { user:{ name:'甲',publisher:'p',packageId:'a' },provider:{ name:'乙',publisher:'p',packageId:'b' },
    interface:'x.y@1',scope:['read'],code:'PROVIDER_STOPPED',reasons:[{ side:'provider',reason:'held',items:[] }],candidates:[] }
  assert.equal(explainCalls({ readable:true,rows:[row] }).detail[0].text,'提供方的后台程序起不来')
})

// Issue #280. Read-only ./lg lifecycle reads recent lines from Host API or offline host.lifecycle.
test('Issue #280. lifecycle subcommand reads recent lines read-only, validates flags and never leaks profile paths', async t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-lifecycle-lg-'))
  t.after(() => rmSync(dir, { recursive:true, force:true }))

  // Missing profile / missing file stays read-only and creates nothing.
  const empty = cli(dir, ['lifecycle'], 0)
  assert.equal(empty.command, 'lifecycle')
  assert.equal(empty.result.exists, false)
  assert.equal(empty.result.total, 0)
  assert.deepEqual(empty.result.entries, [])
  assert.deepEqual(readdirSync(dir), [])

  // Flag validation
  assert.deepEqual(parseLifecycleArgs([]), { limit: 20, json: false })
  assert.deepEqual(parseLifecycleArgs(['--tail', '5', '--json']), { limit: 5, json: true })
  assert.deepEqual(parseLifecycleArgs(['--limit=12']), { limit: 12, json: false })
  for (const bad of [['lifecycle','--tail','0'],['lifecycle','--tail','-1'],['lifecycle','--tail','abc'],
    ['lifecycle','--limit','1001'],['lifecycle','--tail'],['lifecycle','--tail','5','--limit','5'],
    ['lifecycle','--write'],['lifecycle','extra']])
    assert.equal(cli(dir, bad, 2).code, 'USAGE')

  // Prepare an offline owner-only profile with host.lifecycle
  const profile = join(dir, 'profile')
  mkdirSync(profile, { mode: 0o700 })
  writeFileSync(join(profile, '.longe-dev-v1'), 'longe-dev-v1\n', { mode: 0o600 })
  writeFileSync(join(profile, 'owner.key'), token, { mode: 0o600 })
  const lines = [
    'timestamp=2026-12-26T09:00:00.000Z pid=1001 version=0.1.0 event=launch reason=user-open',
    'timestamp=2026-12-26T09:01:00.000Z pid=1002 version=0.1.0 event=previous-exit-missing reason=missing-exit previous_pid=1001',
    'timestamp=2026-12-26T09:01:00.005Z pid=1002 version=0.1.0 event=launch reason=crash-restart',
    'timestamp=2026-12-26T09:05:00.000Z pid=1002 version=0.1.0 event=quit-requested reason=menu in_flight_count=2 in_flight_tasks=task01,task02',
    'timestamp=2026-12-26T09:05:00.120Z pid=1002 version=0.1.0 event=exit reason=menu exit_code=0 in_flight_count=0',
  ]
  const lifecyclePath = join(profile, 'host.lifecycle')
  // Ignore an incomplete exit and a full-looking final line without a newline.
  const torn = lines[4].split(' exit_code=')[0]
  writeFileSync(lifecyclePath, [...lines, torn, lines[4]].join('\n'), { mode: 0o600 })

  const all = cli(dir, ['lifecycle'], 0)
  assert.equal(all.result.source, 'file')
  assert.equal(all.result.exists, true)
  assert.equal(all.result.total, 5)
  assert.equal(all.result.entries.length, 5)
  assert.equal(all.result.entries[1].previousPid, 1001)
  assert.deepEqual(all.result.entries[3].inFlightTasks, ['task01', 'task02'])
  assert.equal(all.result.entries[4].exitCode, 0)
  assert.equal(JSON.stringify(all).includes(profile), false)

  const tailed = cli(dir, ['lifecycle', '--tail', '2', '--json'], 0)
  assert.equal(tailed.result.limit, 2)
  assert.equal(tailed.result.total, 5)
  assert.deepEqual(tailed.result.entries.map(e => e.event), ['quit-requested', 'exit'])

  const limited = cli(dir, ['lifecycle', '--limit=3'], 0)
  assert.equal(limited.result.limit, 3)
  assert.deepEqual(limited.result.entries.map(e => e.event), ['launch', 'quit-requested', 'exit'])

  // Online API path succeeds when Host responds, and rejects non-OFFLINE security errors without fallback.
  assert.equal(parseLifecycleLine(lines[0] + ' path=/private/example'), null)
  assert.equal(parseLifecycleLine(lines[0].replace('user-open', 'menu')), null)
  const apiEntry = parseLifecycleLine(lines[0])
  const online = await readLifecycle({
    limit: 5,
    profileHome: profile,
    connectHost: async () => ({
      api: async path => {
        assert.equal(path, '/api/lifecycle?limit=5')
        return { exists: true, limit: 5, total: 1, entries: [apiEntry] }
      }
    })
  })
  assert.equal(online.source, 'api')
  assert.equal(online.entries.length, 1)
  assert.equal(online.entries[0].event, 'launch')

  // OFFLINE falls back to local file; security failures (e.g. INVALID_TARGET) are never hidden.
  const offlineFallback = await readLifecycle({
    limit: 2,
    profileHome: profile,
    connectHost: async () => { throw new (await import('../tools/lg/client.mjs')).Failure('OFFLINE', 3) }
  })
  assert.equal(offlineFallback.source, 'file')
  assert.equal(offlineFallback.entries.length, 2)
  await assert.rejects(readLifecycle({
    limit: 2,
    profileHome: profile,
    connectHost: async () => { throw new (await import('../tools/lg/client.mjs')).Failure('INVALID_TARGET', 3) }
  }), { code: 'INVALID_TARGET' })

  // Security: unsafe permissions or symlink on host.lifecycle is refused as READ_ONLY.
  chmodSync(lifecyclePath, 0o644)
  assert.equal(cli(dir, ['lifecycle'], 1).code, 'READ_ONLY')
  rmSync(lifecyclePath)
  const decoy = join(dir, 'decoy.txt')
  writeFileSync(decoy, lines[0] + '\n', { mode: 0o600 })
  symlinkSync(decoy, lifecyclePath)
  assert.equal(cli(dir, ['lifecycle'], 1).code, 'READ_ONLY')
})

// Host R-51..R-55 (#225). Offline & dev-profile Rearview CLI never contacts Host HTTP.
test('rearview CLI supports offline files, enforces dev marker, strips correlation columns on freeze and previews --out', t => {
  const dir = mkdtempSync(join(tmpdir(),'longe-rearview-lg-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const fileA = join(dir, 'a.jsonl')
  const fileB = join(dir, 'b.jsonl')
  const row1 = JSON.stringify({ t: '2026-12-25T09:10:45Z', id: '0011223344556677', chain: ['turn', 'evil_step', 'provider'], mark: '✓', sessionId: 'sess-local-1', operationId: 'op-local-1' })
  const row2 = JSON.stringify({ t: '2026-12-25T09:12Z', id: '8899aabbccddeeff', chain: ['app_wire', 'app'], mark: '!' })
  const bad = JSON.stringify({ t: '2026-12-25T09:13Z', id: '1122334455667788', chain: ['not_allowed'], mark: '?' })
  writeFileSync(fileA, [row1, bad, '{broken'].join('\n') + '\n')
  writeFileSync(fileB, [row1, row2].join('\n') + '\n')

  // Without dev marker, profile reads are refused (never touches non-dev/production profiles).
  assert.equal(cli(dir, ['rearview', 'show'], 1).code, 'NOT_DEVELOPMENT')

  // With dev marker, reads profile's rearview/ ledger directly.
  const devHome = join(dir, 'profile')
  mkdirSync(join(devHome, 'rearview'), { recursive: true, mode: 0o700 })
  writeFileSync(join(devHome, 'owner.key'), token, { mode: 0o600 })
  const marker = join(devHome, '.longe-dev-v1')
  writeFileSync(marker, 'wrong-marker\n', { mode: 0o600 })
  assert.equal(cli(dir, ['rearview', 'show'], 1).code, 'READ_ONLY')
  writeFileSync(marker, 'longe-dev-v1\n')
  writeFileSync(join(devHome, 'rearview', 'rearview-a.jsonl'), row1 + '\n', { mode: 0o600 })
  assert.equal(cli(dir, ['rearview', 'show'], 0).result.count, 1)

  // Offline --file reads work without a Host or dev profile.
  const shown = cli(dir, ['rearview', 'show', '--file', fileB, '--limit', '10'], 0).result
  assert.equal(shown.count, 2)
  assert.deepEqual(shown.entries[0].chain, ['turn', 'provider'])

  const last = cli(dir, ['rearview', 'last', '--file', fileB], 0).result.entry
  assert.equal(last.id, '8899aabbccddeeff')

  const stats = cli(dir, ['rearview', 'stats', '--file', fileB], 0).result
  assert.equal(stats.count, 2)
  assert.deepEqual(stats.marks, { '✓': 1, '?': 0, '!': 1 })
  assert.equal(stats.waypoints.turn, 1)

  const filtered = cli(dir, ['rearview', 'filter', '--file', fileB, '--waypoint', 'app', '--mark', '!'], 0).result
  assert.equal(filtered.count, 1)
  assert.equal(filtered.entries[0].id, '8899aabbccddeeff')

  const diff = cli(dir, ['rearview', 'diff', fileA, fileB], 0).result
  assert.equal(diff.countDelta, 1)
  assert.equal(diff.markDelta['!'], 1)
  assert.equal(diff.waypointDelta.app_wire, 1)

  // Freeze strips local correlation IDs and truncates seconds to minute precision.
  const expectedFreeze = '2026-12-25T09:10Z\t0011223344556677\tturn->provider\t✓\n'
  const frozen = cli(dir, ['rearview', 'freeze', '--file', fileA], 0).result
  assert.equal(frozen.text, expectedFreeze)
  assert.equal(frozen.text.includes('sess-local-1'), false)
  assert.equal(frozen.text.includes(':45'), false)

  // --out previews without writing, writes exact bytes with --write.
  const outPath = join(dir, 'exported.txt')
  assert.equal(cli(dir, ['rearview', 'freeze', '--file', fileA, '--out', outPath], 0).status, 'preview')
  assert.equal(existsSync(outPath), false)
  assert.equal(cli(dir, ['rearview', 'freeze', '--file', fileA, '--out', outPath, '--write'], 0).result.text, expectedFreeze)
  assert.equal(readFileSync(outPath, 'utf8'), expectedFreeze)
  const save = ['rearview', 'freeze', '--file', fileB, '--write', '--out']
  assert.equal(cli(dir, [...save, outPath], 1).code, 'INVALID_TARGET')
  assert.equal(readFileSync(outPath, 'utf8'), expectedFreeze)
  if (process.platform !== 'win32') {
    const link = join(dir, 'alias')
    symlinkSync(outPath, link)
    assert.equal(cli(dir, [...save, link], 1).code, 'INVALID_TARGET')
    assert.equal(cli(dir, ['rearview', 'show', '--file', link], 1).code, 'INVALID_TARGET')
    assert.equal(readFileSync(outPath, 'utf8'), expectedFreeze)
  }

  // Invalid args fail with USAGE (exit 2).
  for (const args of [
    ['rearview'],
    ['rearview', 'filter', '--file', fileA, '--waypoint', 'evil'],
    ['rearview', 'filter', '--file', fileA, '--mark', 'X'],
    ['rearview', 'show', '--file', fileA, '--bogus', '1'],
    ['rearview', 'diff', fileA],
    ['rearview', 'freeze', '--file', fileA, '--write'],
    ['rearview', 'filter', '--file', fileA, '--since', '2026-02-30T00:00Z'],
    ['rearview', 'last', '--file', fileA, '--limit', '1'],
  ]) assert.equal(cli(dir, args, 2).code, 'USAGE')
})

// M15 #330 (R-6, R-77..R-81). Network error codes, `lg why request`, and `lg data seed network`.
test('M15 #330 / lg code, why request and data seed network', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-net-lg-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  // Every network error code is documented in contracts/errors.json and queryable via `./lg code`.
  for (const code of [
    'NETWORK_LOOPBACK_NOT_ALLOWED', 'NETWORK_RECONFIRM', 'NETWORK_DESTINATION_UNDECLARED',
    'NETWORK_PATH_REFUSED', 'NETWORK_METHOD_REFUSED', 'NETWORK_REQUEST_TOO_LARGE',
    'NETWORK_RATE_LIMITED', 'NETWORK_REDIRECT_REFUSED', 'NETWORK_ADDRESS_REFUSED',
    'NETWORK_CERT_INVALID', 'NETWORK_PROXY_FAILED', 'NETWORK_CONTENT_TYPE_REFUSED',
    'NETWORK_RESPONSE_TOO_LARGE', 'NETWORK_TIMEOUT', 'NETWORK_CANCELLED', 'NETWORK_UNREACHABLE'
  ]) {
    const out = cli(dir, ['code', code], 0)
    assert.equal(out.result.code, code)
    assert.ok(out.result.description.length > 4)
  }

  // `why request` formatter explains sanitized refusal diagnostics without touching network.
  const emptyExplain = explainRequests({ recent: [] }, { applications: [] }, 'dev.longe.network.reader')
  assert.equal(emptyExplain.action, 'request')
  assert.equal(emptyExplain.count, 0)

  const refusedExplain = explainRequests(
    {
      recent: [{
        timestamp: '2026-12-27T12:00:00Z',
        appKey: 'a'.repeat(64),
        appId: 'dev.longe.network.reader',
        appName: '联网示例',
        destination: 'dengxia',
        origin: 'https://dengxia.ai',
        path: '/open/v1/../admin',
        method: 'GET',
        code: 'NETWORK_PATH_REFUSED',
        route: 'none',
        detail: 'NETWORK_PATH_REFUSED'
      }]
    },
    {
      applications: [{
        id: 'dev.longe.network.reader',
        name: '联网示例',
        running: true,
        installation: { state: 'active' },
        network: [{ id: 'dengxia', origin: 'https://dengxia.ai', paths: ['/open/v1/'], methods: ['GET'] }]
      }]
    },
    'dev.longe.network.reader',
    'dengxia'
  )
  assert.equal(refusedExplain.allowed, false)
  assert.equal(refusedExplain.code, 'NETWORK_PATH_REFUSED')
  assert.equal(refusedExplain.count, 1)
  assert.equal(refusedExplain.declared[0].destinations.length, 1)

  // `lg data seed network` previews by default without writing files.
  assert.equal(cli(dir, ['data', 'seed', 'network'], 0).status, 'preview')
  assert.equal(cli(dir, ['why', 'request'], 3).code, 'OFFLINE')
  assert.equal(cli(dir, ['why', 'request', 'a', 'b', 'c'], 2).code, 'USAGE')
})

// M15 #331 (R-82..R-86, D-118, D-119). Remote account slot error codes and `lg data seed accounts`.
test('M15 #331 / lg code for ACCOUNT_* and data seed accounts', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-acc-lg-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  for (const code of [
    'ACCOUNT_RECONFIRM', 'ACCOUNT_SLOT_UNDECLARED', 'ACCOUNT_AUDIENCE_MISMATCH',
    'ACCOUNT_CONSENT_REQUIRED', 'ACCOUNT_SIGNIN_REQUIRED', 'ACCOUNT_TOKEN_ECHO_REFUSED',
    'ACCOUNT_DISCOVERY_INVALID', 'ACCOUNT_LOGIN_FAILED', 'ACCOUNT_LOGIN_TIMEOUT',
    'ACCOUNT_LOGIN_CANCELLED', 'ACCOUNT_VAULT_UNAVAILABLE'
  ]) {
    const out = cli(dir, ['code', code], 0)
    assert.equal(out.result.code, code)
    assert.ok(out.result.description.length > 4)
  }

  assert.equal(cli(dir, ['data', 'seed', 'accounts'], 0).status, 'preview')
  assert.equal(cli(dir, ['data', 'seed', 'accounts', 'extra', '--write'], 2).code, 'USAGE')
})

// M15 #334 & #341 (S-82..S-84, A-145, A-147). Unified `./lg data seed` and `seedShiyeDemo` idempotency.
test('M15 #334/#341 / lg data seed dengxia previews by default and requires an initialized profile to write', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-dx-lg-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  assert.equal(cli(dir, ['data', 'seed', 'dengxia'], 0).status, 'preview')
  assert.equal(cli(dir, ['data', 'seed', 'dengxia', 'extra', '--write'], 2).code, 'USAGE')
  assert.equal(cli(dir, ['data', 'seed', 'dengxia', '--write'], 3).code, 'OFFLINE')
  assert.equal(cli(dir, ['data', 'seed', '--write'], 3).code, 'OFFLINE')
  assert.deepEqual(readdirSync(dir), [])
})

test('M15 #341 / seedShiyeDemo creates 2 sourceKey notebooks + 1 manuscript once and is strictly idempotent on re-run', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-m15-seed-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const profile = join(dir, 'profile')
  mkdirSync(profile, { mode: 0o700 })
  const pub = 'a'.repeat(64)

  // First run on clean profile creates 2 distinct-sourceKey same-name notebooks + 1 manuscript + readable export.
  const first = seedShiyeDemo(profile, pub)
  assert.equal(first.idempotent, true)
  assert.equal(first.createdBooks, 2)
  assert.equal(first.createdManuscripts, 1)
  assert.equal(first.books.length, 2)
  assert.equal(first.books[0].name, '山林考略')
  assert.equal(first.books[1].name, '山林考略')
  assert.notEqual(first.books[0].sourceKey, first.books[1].sourceKey)
  assert.equal(first.books[0].sourceKey, `ai.dengxia.reader@${pub}/shanlin-jia`)
  assert.equal(first.books[1].sourceKey, `ai.dengxia.reader@${pub}/shanlin-yi`)
  assert.equal(first.manuscript.id, 'ms_seed_dengxia_01')

  const indexPath = join(first.privateDir, 'index.json')
  const index1 = JSON.parse(readFileSync(indexPath, 'utf8'))
  assert.equal(index1.schema, 2)
  assert.equal(index1.revision, 1)
  assert.equal(index1.books.length, 2)
  assert.equal(index1.manuscripts.length, 1)
  assert.ok(readFileSync(join(first.privateDir, 'notes.txt'), 'utf8').includes('山林研习稿'))

  // Modify a note to verify second run NEVER overwrites user edits or duplicates entries.
  const book1Path = join(first.privateDir, 'books', 'bk_seed_dengxia_jia.json')
  const book1 = JSON.parse(readFileSync(book1Path, 'utf8'))
  book1.notes[0].body += '\n用户补充行'
  writeFileSync(book1Path, JSON.stringify(book1, null, 2) + '\n', { mode: 0o600 })

  const second = seedShiyeDemo(profile, pub)
  assert.equal(second.createdBooks, 0)
  assert.equal(second.createdManuscripts, 0)
  const index2 = JSON.parse(readFileSync(indexPath, 'utf8'))
  assert.deepEqual(index2, index1, 're-running seedShiyeDemo must not duplicate items or bump revision')
  assert.ok(readFileSync(book1Path, 'utf8').includes('用户补充行'), 're-run must preserve user edits')

  // Fixtures contain purely synthetic content with valid three-state provenance.
  const fixtures = buildShiyeDemoFixtures(pub)
  const provs = new Set(fixtures.manuscript.volumes.flatMap(v => v.paragraphs.map(p => p.provenance)))
  assert.deepEqual([...provs].sort(), ['human', 'model', 'model_edited'])

  // Symlink in private dir is rejected cleanly.
  if (process.platform !== 'win32') {
    const evilProfile = join(dir, 'evil')
    mkdirSync(evilProfile, { mode: 0o700 })
    symlinkSync(dir, join(evilProfile, 'bundled-ai.longe.biji-v1'))
    assert.throws(() => seedShiyeDemo(evilProfile, pub), { code: 'INVALID_TARGET' })
  }
})

// R-68 / S-100..102. A sample is not authority to add a message to any session.
test('ui seed previews by default and writes only three standalone synthetic cases', t => {
  const base = mkdtempSync(join(tmpdir(),'longe-ui-cli-'))
  t.after(()=>rmSync(base,{recursive:true,force:true}))
  assert.equal(cli(base,['data','seed','ui'],0).status,'preview')
  assert.equal(cli(base,['data','seed','ui','extra','--write'],2).code,'USAGE')
  const samples = cli(base,['data','seed','ui','--write'],0).result
  t.after(()=>rmSync(samples.directory,{recursive:true,force:true}))
  assert.equal(samples.submitted,false)
  assert.deepEqual(readdirSync(samples.directory).sort(),['choices.json','invalid.json','loan.json','readonly.json'])
  const surface = key => JSON.parse(readFileSync(samples[key],'utf8')).ui.createSurface
  assert.equal(surface('loan').dataModel.amount,80)
  assert.equal(samples.copies.kept.amount,85)
  assert.equal(samples.copies.board.amount,90)
  assert.equal(surface('choices').components.at(-1).action.event.name,'choose')
  assert.equal(surface('readonly').dataModel.total,4280)
  assert.deepEqual(surface('invalid').components[0].children,['missing'])
})

test('M17 #407. lg data seed agui previews by default, writes synthetic fixtures on --write, and lg why agui explains offline', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-lg-agui-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  const preview = cli(dir, ['data', 'seed', 'agui'], 0)
  assert.equal(preview.status, 'preview')
  assert.equal(preview.result.changed, false)

  const seeded = cli(dir, ['data', 'seed', 'agui', '--write'], 0)
  assert.equal(seeded.status, 'ok')
  assert.equal(seeded.result.syntheticOnly, true)
  t.after(() => rmSync(seeded.result.directory, { recursive: true, force: true }))
  assert.ok(existsSync(seeded.result.files.contractFixtures))
  assert.ok(existsSync(seeded.result.files.baiciSamples))
  assert.ok(existsSync(seeded.result.files.subagentMatrix))

  const why = cli(dir, ['why', 'agui', 'disable'], 0)
  assert.equal(why.status, 'ok')
  assert.equal(why.result.defaultEnabled, false)
  assert.equal(why.result.enableConfigKey, 'LongeWorker:AgUi:Enabled')
  assert.equal(why.result.handbook, 'docs/ag-ui-handbook.md')
})

// M18 (#430): remote-daemon seed, why & doctor diagnostics are read-only / secret-free.
test('M18 remote-daemon seed previews by default, writes sanitized fixtures, and why/doctor stay read-only', t => {
  const base = mkdtempSync(join(tmpdir(),'longe-m18-lg-'))
  t.after(()=>rmSync(base,{recursive:true,force:true}))
  assert.equal(cli(base,['data','seed','remote-daemon'],0).status,'preview')
  assert.equal(cli(base,['data','seed','remote-daemon','extra','--write'],2).code,'USAGE')
  const seeded = cli(base,['data','seed','remote-daemon','--write'],0).result
  t.after(()=>rmSync(seeded.directory,{recursive:true,force:true}))
  assert.equal(seeded.started,false)
  assert.equal(seeded.secretsWritten,false)
  assert.deepEqual(readdirSync(seeded.directory).sort(),[
    'host-identity-sample.json',
    'pairing-paths-sample.json',
    'remote-devices-sample.json'
  ])
  const whyRes = cli(base,['why','remote-daemon'],0)
  assert.equal(whyRes.status,'ok')
  assert.equal(whyRes.result.enabled,false)
  assert.equal(whyRes.result.source,'profile-offline')
  const docProc = spawnSync('./lg', ['doctor'], {
    cwd: root,
    env: { ...process.env, LONGE_DEV_HOME: join(base, 'profile') },
    encoding: 'utf8',
    timeout: 15000,
  })
  assert.ok(docProc.status === 0 || docProc.status === 3, docProc.stderr)
  const docRes = JSON.parse(docProc.stdout)
  assert.ok('remoteDaemon' in docRes.result)
  assert.equal(docRes.result.remoteDaemon.daemonEnabled, false)
})
