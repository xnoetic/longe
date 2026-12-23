import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'
import { pack } from './local.mjs'

// S-12 to S-25. Synthetic M4 samples in a fresh temp folder, never installed. Signed packages show a
// dependency, a same-version reinstall and an upgrade past a dependent's range. The unsigned folders
// are refused by packing with an itemized reason. S-28 to S-39: two applications that can be wired, a third
// that takes over, and versions that change what was agreed. Signing needs developer mode, like lg pack (R-24).
const sample = name => join(root,'tests','applications',name)

function copy(folder, from, name, change, html = text => text) {
  const target = join(folder,name)
  cpSync(sample(from),target,{ recursive:true,errorOnExist:true,force:false })
  const meta = join(target,'longe-plugin.json')
  const manifest = change(JSON.parse(readFileSync(meta,'utf8')))
  writeFileSync(meta,JSON.stringify(manifest,null,2) + '\n')
  const entry = join(target,manifest.entry)
  writeFileSync(entry,html(readFileSync(entry,'utf8')))
  return target
}

export function m4Seed() {
  const folder = mkdtempSync(join(tmpdir(),'longe-m4-'))
  try {
    const packages = []
    const sign = (name, from, change, expect, html) => {
      const file = pack(copy(folder,from,name,change,html),join(folder,name + '.longe')).file
      packages.push({ name,file,...expect })
    }
    // S-15. Install notes first. The first pack creates the profile's local development key (T-34).
    sign('notes-1.0.0','notebook',m => m,{ action:'install' })
    const publisher = createHash('sha256').update(readFileSync(join(home,'author.spki'))).digest('hex')
    // S-15, S-16. Tasks requires notes 1.x from the same publisher: unmet until notes is enabled.
    sign('tasks-needs-notes','tasks',m => ({ ...m,
      dependencies:[{ packageId:'dev.longe.notes',publisher,versions:'>=1.0.0 <2.0.0' }] }),
    { action:'install',refusedUntilNotesEnabled:'DEPENDENCY_UNMET' })
    // S-20. Same version, other content: a reinstall of the same version while developer mode is on.
    sign('notes-1.0.0-again','notebook',m => m,{ action:'replace',refusedWhenModeClosed:'VERSION_CONFLICT' },
      text => text + '\n<!-- M4 sample: same version, other content -->\n')
    // S-17. A newer notes leaves the range tasks accepts: refused while tasks is enabled.
    sign('notes-2.0.0','notebook',m => ({ ...m,version:'2.0.0' }),
      { action:'upgrade',refusedWhileTasksEnabled:'DEPENDED_ON' })
    // S-28, S-39. One opens an interface, the other wants it. Nothing works until the owner confirms.
    const lines = 'dev.longe.wired.notes.lines@1'
    sign('wired-notes','wired-notes',m => m,{ action:'install',opens:lines })
    sign('wired-tasks','wired-tasks',m => m,{ action:'install',wants:lines,refusedUntilConfirmed:'WIRING_MISSING' })
    // S-35. A third one with the same structure takes over whoever is wired to the first.
    const memo = m => ({ ...m,packageId:'dev.longe.wired.memo',name:'接线便签',supersedes:[lines] })
    sign('wired-memo','wired-notes',memo,{ action:'install',takesOver:lines },text => text.replaceAll('接线随记','接线便签'))
    // S-31, S-32. Wider than what was agreed, and an interface that is withdrawn.
    sign('wired-tasks-wider','wired-tasks',m => ({ ...m,version:'1.1.0',consumes:[{ ...m.consumes[0],scope:['find','count'] }] }),
      { action:'upgrade',refusedAfterwards:'WIRING_RECONFIRM' })
    sign('wired-notes-withdrawn','wired-notes',({ provides,...m }) => ({ ...m,version:'2.0.0' }),
      { action:'upgrade',refusedAfterwards:'WIRING_MISSING' })
    // S-12 to S-14. Packing refuses these folders, signs nothing and says why.
    const sources = [
      ['themed',m => ({ ...m,themes:[] }),{ refused:'UNSUPPORTED_DECLARATION',detail:['themes'] }],
      ['outdated',({ contract,...m }) => ({ ...m,api:1,data:1 }),{ refused:'OUTDATED_MANIFEST' }],
      ['future-contract',m => ({ ...m,contract:'>=3.0.0 <4.0.0' }),{ refused:'INCOMPATIBLE' }]
    ].map(([name,change,expect]) => ({ name,folder:copy(folder,'notebook',name,change),...expect }))
    return { folder,publisher,packages,sources,installed:0 }
  } catch (error) {
    rmSync(folder,{ recursive:true,force:true })
    throw error
  }
}
