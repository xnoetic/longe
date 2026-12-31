import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'
import { pack } from './local.mjs'

// M5 #135, D-71 point 9. Test-only, zero-secret fixture packages for replaceable workbench modules.
// Never bundled into or preinstalled with the product.
const base = join(root, 'tests', 'applications', 'm5-models-alt')

const modelsIface = {
  interface: 'longe.workbench.models@1',
  operations: [
    { name: 'describeConfig', effect: 'read', input: [], output: ['title', 'summary', 'providers'] },
    { name: 'openPanel', effect: 'read', input: ['section'], output: ['heading', 'notice'] }
  ]
}
const usageIface = {
  interface: 'longe.workbench.usage@1',
  operations: [
    { name: 'describeOverview', effect: 'read', input: [], output: ['title', 'summary', 'items'] },
    { name: 'openPanel', effect: 'read', input: ['section'], output: ['heading', 'notice'] }
  ]
}
const terminalIface = {
  interface: 'longe.workbench.terminal@1',
  operations: [
    { name: 'describeTerminal', effect: 'read', input: [], output: ['title', 'notice'] }
  ]
}

function copy(folder, name, change, title) {
  const target = join(folder, name)
  cpSync(base, target, { recursive: true, errorOnExist: true, force: false })
  const metaPath = join(target, 'longe-plugin.json')
  const manifest = change(JSON.parse(readFileSync(metaPath, 'utf8')))
  writeFileSync(metaPath, JSON.stringify(manifest, null, 2) + '\n')
  const entryPath = join(target, manifest.entry)
  const html = readFileSync(entryPath, 'utf8').replaceAll('测试模型面板甲', title)
  writeFileSync(entryPath, html)
  return target
}

export function m5Seed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-m5-'))
  try {
    const packages = []
    const sign = (name, title, change, expect) => {
      const file = pack(copy(folder, name, change, title), join(folder, name + '.longe')).file
      packages.push({ name, file, ...expect })
    }
    sign('m5-models-taker-a', '测试模型面板甲', m => ({
      ...m, packageId: 'dev.longe.m5.models.a', name: '测试模型面板甲',
      provides: [modelsIface], supersedes: [modelsIface.interface]
    }), { action: 'install', module: 'models', takesOver: modelsIface.interface })
    const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
    sign('m5-models-taker-b', '测试模型面板乙', m => ({
      ...m, packageId: 'dev.longe.m5.models.b', name: '测试模型面板乙',
      provides: [modelsIface], supersedes: [modelsIface.interface]
    }), { action: 'install', module: 'models', takesOver: modelsIface.interface })
    sign('m5-models-unmarked', '测试模型面板未标', m => ({
      ...m, packageId: 'dev.longe.m5.models.unmarked', name: '测试模型面板未标',
      provides: [modelsIface], supersedes: undefined
    }), { action: 'install', module: 'models' })
    sign('m5-usage-taker', '测试用量面板', m => ({
      ...m, packageId: 'dev.longe.m5.usage.a', name: '测试用量面板',
      provides: [usageIface], supersedes: [usageIface.interface]
    }), { action: 'install', module: 'usage', takesOver: usageIface.interface })
    sign('m5-terminal-unmarked', '测试终端未标', m => ({
      ...m, packageId: 'dev.longe.m5.terminal.unmarked', name: '测试终端未标',
      provides: [terminalIface], supersedes: undefined
    }), { action: 'install', module: 'terminal' })

    const terminalTakerFolder = copy(folder, 'm5-terminal-taker', m => ({
      ...m, packageId: 'dev.longe.m5.terminal.bad', name: '测试终端接替',
      provides: [terminalIface], supersedes: [terminalIface.interface]
    }), '测试终端接替')

    return {
      folder,
      publisher,
      packages,
      sources: [{
        name: 'm5-terminal-taker',
        folder: terminalTakerFolder,
        refused: 'TERMINAL_TAKEOVER_FORBIDDEN',
        detail: [terminalIface.interface]
      }],
      installed: 0
    }
  } catch (error) {
    rmSync(folder, { recursive: true, force: true })
    throw error
  }
}
