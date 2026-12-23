import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'
import { pack } from './local.mjs'

// S-12 to S-25. Synthetic M4 samples in a fresh temp folder, never installed. Signed packages show a
// dependency, a same-version reinstall and an upgrade past a dependent's range. The unsigned folders
// are refused by packing with an itemized reason. S-28 to S-39: applications that can be wired, some that
// take over, versions that change what was agreed, and one that carries a part of its own. Signing needs
// developer mode, like lg pack (R-24).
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
    const renamed = name => text => text.replaceAll('接线随记',name).replaceAll('接线待办',name)
    sign('wired-memo','wired-notes',memo,{ action:'install',takesOver:lines },renamed('接线便签'))
    // S-35, D-93, D-95. Its page fails before it is ready, so it is never installed: trying again still takes over.
    sign('wired-memo-broken','wired-notes',memo,{ action:'install',takesOver:lines,trial:'fails' },
      text => renamed('接线便签')(text).replace('<script>','<script>\nthrow new Error("M4 sample: fails before it is ready")\n'))
    // S-36. The same interface without saying it takes over: nothing changes until the owner picks it.
    sign('wired-memo-unmarked','wired-notes',m => ({ ...memo(m),supersedes:undefined }),
      { action:'install' },renamed('接线便签'))
    // S-35, S-34. A second user of the same interface.
    sign('wired-reader','wired-tasks',m => ({ ...m,packageId:'dev.longe.wired.reader',name:'接线读书笔记' }),
      { action:'install',wants:lines },renamed('接线读书笔记'))
    // S-35, R-34. One that can be wired to several at once. It is never taken over.
    sign('wired-digest','wired-tasks',m => ({ ...m,packageId:'dev.longe.wired.digest',name:'接线摘要',
      consumes:[{ ...m.consumes[0],providers:'many' }] }),{ action:'install',wants:lines,several:true },renamed('接线摘要'))
    // S-30. A newer version that asks for nothing more.
    sign('wired-notes-1.1.0','wired-notes',m => ({ ...m,version:'1.1.0' }),{ action:'upgrade' })
    // S-37, D-71 second point. One that carries this part itself, and one that takes the part over.
    const own = 'dev.longe.wired.desk.lines@1'
    const opened = m => m.provides ?? JSON.parse(readFileSync(join(sample('wired-notes'),'longe-plugin.json'),'utf8')).provides
    const lends = m => opened(m).map(p => ({ ...p,interface:own }))
    sign('wired-desk','wired-tasks',m => ({ ...m,packageId:'dev.longe.wired.desk',name:'接线书桌',provides:lends(m),
      consumes:[{ ...m.consumes[0],interface:own }] }),{ action:'install',carries:own },text => renamed('接线书桌')(text).replaceAll(lines,own)
      .replace('  window.Longe.ready()',"  window.Longe.provide({ '" + own + "':{ find:async () => ({ lines:['书桌自己的一行'] }),count:async () => ({ total:1 }) } })\n  window.Longe.ready()"))
    sign('wired-shelf','wired-notes',m => ({ ...m,packageId:'dev.longe.wired.shelf',name:'接线书架',provides:lends(m),supersedes:[own] }),
      { action:'install',takesOver:own },text => renamed('接线书架')(text).replaceAll(lines,own))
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
