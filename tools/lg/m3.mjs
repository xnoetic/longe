import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

// M3 #39. Rebuild one reviewed synthetic sample in a fresh temporary folder. Never reads a user
// project, never installs or starts anything, and never writes back to tests/m3/samples.json.
const samples = resolve(dirname(fileURLToPath(import.meta.url)), '../../tests/m3/samples.json')

export function m3Ids() {
  return JSON.parse(readFileSync(samples, 'utf8')).samples.map(s => s.id)
}

export function m3Seed(id) {
  const item = JSON.parse(readFileSync(samples, 'utf8')).samples.find(s => s.id === id)
  if (!item) return null
  const folder = mkdtempSync(join(tmpdir(), 'longe-m3-'))
  const files = { ...(item.given?.files || {}) }
  const written = []
  for (const [name, text] of Object.entries(files)) {
    const target = resolve(folder, name)
    if (!target.startsWith(folder + sep)) throw new Error('sample path escapes its folder')
    mkdirSync(dirname(target), { recursive: true, mode: 0o700 })
    writeFileSync(target, text, { flag: 'wx', mode: 0o600 })
    written.push(name)
  }
  return { sample: id, folder, files: written, source: item.source, expect: item.expect ?? null,
    cases: item.cases?.map(c => ({ example: c.example, expect: c.expect })) ?? null, installed: 0 }
}
