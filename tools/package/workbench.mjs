// Development fixtures only. No release key, external package, network or input URL.
import { createHash, createPublicKey, generateKeyPairSync, sign, verify } from 'node:crypto'
import { readFileSync, mkdirSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'

const root = fileURLToPath(new URL('../../', import.meta.url))
const dist = 'tests/fixtures/workbench/dist'
const fixture = 'tests/fixtures'
const pin = 'tests/Longe.Host.Tests/DevelopmentTrust.g.cs'
const read = p => readFileSync(join(root, p), 'utf8')
const source = p => read('tests/fixtures/workbench/src/' + p).trim()
function write(file, content) { writeFileSync(join(root, file), content) }
const digest = s => createHash('sha256').update(s,'utf8').digest('hex')
const mode = process.argv[2]
if (!['--check','--rotate-development-key'].includes(mode)) {
  console.error('Usage: node tools/package/workbench.mjs --check | --rotate-development-key')
  process.exit(2)
}

let privateKey, publicKey
if (mode === '--rotate-development-key') {
  // Never serialize the private component. Existing profiles must NOT trust this new publisher implicitly.
  const keys = generateKeyPairSync('ec', { namedCurve: 'prime256v1' })
  privateKey = keys.privateKey
  publicKey = keys.publicKey
  mkdirSync(join(root, dist), { recursive: true })
  mkdirSync(join(root, fixture), { recursive: true })
  const spki = publicKey.export({format:'der',type:'spki'}).toString('base64')
  write(pin, [
    '// Generated public development pin only. Rotate intentionally with tools/package/workbench.mjs.',
    'namespace Longe.Core;',
    'internal static class DevelopmentTrust',
    '{',
    '    public const string PublicKey = "' + spki + '";',
    '}',
    '',
  ].join('\n'))
} else {
  const spki = read(pin).match(/PublicKey = "([^"]+)"/)?.[1]
  assert.ok(spki)
  publicKey = createPublicKey({ key:Buffer.from(spki,'base64'), type:'spki', format:'der' })
}

function build(file, version, override = {}) {
  const runtime = override.runtime ?? source('runtime.mjs')
  const html = override.html ?? source('index.html')
    .replace('/* style */', () => source('workbench.css'))
    .replace('<!-- mark -->', () => source('mark.svg'))
    .replace('<!-- ridge -->', () => source('ridge.svg'))
    .replace('/* runtime */', () => runtime)
    .replace('/* ui */', () => source('ui.mjs'))
    .replace('<title>我的工作台 · Longe</title>', '<title>工作台 ' + version + ' · Longe</title>')
  assert.ok(!runtime.includes('\0') && !html.includes('\0'))
  const manifest = JSON.stringify({
    format:1, id:'com.xnoetic.longe.workbench', publisher:'Longe Development',
    version, api:1, data:override.data ?? 1, entry:'index.html', digest:digest(runtime + '\0' + html),
  })
  const bytes = Buffer.from(manifest)
  const opts = { dsaEncoding:'ieee-p1363' }
  if (privateKey) {
    const signature = sign('sha256', bytes, { ...opts, key:privateKey }).toString('base64')
    write(file, JSON.stringify({ manifest, signature, runtime, html }, null, 2) + '\n')
  }
  const actual = JSON.parse(read(file))
  assert.deepEqual(Object.keys(actual).sort(), ['html','manifest','runtime','signature'])
  assert.ok(actual.manifest === manifest && actual.runtime === runtime && actual.html === html,
    'Signed source and package differ: ' + file)
  assert.ok(verify('sha256', bytes, { ...opts, key:publicKey }, Buffer.from(actual.signature,'base64')))
  console.log(file, JSON.parse(manifest).digest)
}

build(dist + '/bundled.json', '1.0')
build(dist + '/candidate.json', '2.0')
build(fixture + '/exits-before-ready.json', '2.0', {
  runtime:"export function openWorkbench() { throw new Error('BEFORE_READY') }",
  html:'<!doctype html><title>Fixture only</title>',
})
build(fixture + '/cannot-migrate.json', '2.0', {
  data:2, html:'<!doctype html><title>Schema 2 fixture only</title>',
})
