import { chmodSync, cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { delimiter, join } from 'node:path'
import { root } from './client.mjs'
import { pack } from './local.mjs'

// Host S-49 to S-53, workbench S-85 to S-88 (D-101). Synthetic samples in a fresh temp folder, never installed.
// Signing needs developer mode, like lg pack (R-24).

// A stand-in for a local Agent program. It answers here: no account, no network. What it was given is kept
// beside it, and a file named <program>.mode sets how its next start goes: login, old, slow, or empty.
const script = lines => `#!/bin/bash
here=$(cd "$(dirname "$0")" && pwd); me=$(basename "$0")
printf '%s\\n' "$@" > "$here/$me.args"; env > "$here/$me.env"; pwd > "$here/$me.cwd"; cat > "$here/$me.asked"
echo started >> "$here/$me.starts"
case "$(cat "$here/$me.mode" 2>/dev/null)" in
  login) echo 'Not logged in. Run codex login. PRIVATE-WORDS' >&2; exit 1;;
  old) echo "error: unexpected argument '--ignore-rules' found PRIVATE-WORDS" >&2; exit 2;;
  slow) sleep 300 & echo $! > "$here/$me.child"; wait;;
esac
${lines.map(line => `echo '${JSON.stringify(line)}'`).join('\n')}
`
const says = {
  codex:[{ type:'thread.started',thread_id:'sample' },
    { type:'item.started',item:{ type:'command_execution',command:'rg --files' } },
    { type:'item.completed',item:{ type:'agent_message',text:'看完了，改法写在这里。' } },
    { type:'turn.completed',usage:{ input_tokens:1200,cached_input_tokens:300,output_tokens:80 } }],
  claude:[{ type:'system',subtype:'init' },
    { type:'assistant',message:{ content:[{ type:'text',text:'换我来看，结论在这里。' }] } },
    { type:'result',subtype:'success',is_error:false,result:'换我来看，结论在这里。',usage:{ input_tokens:900,output_tokens:40 } }]
}
export function standIns(folder) {
  mkdirSync(folder,{ recursive:true,mode:0o700 })
  return Object.entries(says).map(([program,lines]) => {
    const file = join(folder,program)
    writeFileSync(file,script(lines))
    chmodSync(file,0o700)
    return file
  })
}

export function deskSeed() {
  const folder = mkdtempSync(join(tmpdir(),'longe-desk-'))
  try {
    const sign = (name,version,expect,html = text => text) => {
      const target = join(folder,name), meta = join(target,'longe-plugin.json'), entry = join(target,'tasks.html')
      cpSync(join(root,'web','shelf','tasks'),target,{ recursive:true,errorOnExist:true,force:false })
      writeFileSync(meta,JSON.stringify({ ...JSON.parse(readFileSync(meta,'utf8')),version },null,2) + '\n')
      writeFileSync(entry,html(readFileSync(entry,'utf8')))
      return { name,file:pack(target,join(folder,name + '.longe')).file,...expect }
    }
    const packages = [
      // S-50. Older than the one that comes with Longe, so the shelf offers an update.
      sign('tasks-0.9.0','0.9.0',{ action:'install',shelf:'更新' }),
      // S-51. What a change made in 「拆开看看」 looks like, and one that cannot start.
      sign('tasks-1.0.1','1.0.1',{ action:'upgrade',shelf:'已装上' },text => text.replaceAll('尚未添加','还没添加')),
      sign('tasks-1.0.2-broken','1.0.2',{ action:'upgrade',trial:'fails' },
        text => text.replace('<script>','<script>\nthrow new Error("Desk sample: fails before it is ready")\n'))
    ]
    const agents = join(folder,'agents')
    return { folder,packages,agents:standIns(agents),
      // S-85 to S-88. Start with the stand-ins in front, so no real program and no account is used.
      start:{ PATH:agents + delimiter + '$PATH',command:'./lg up --open --write' },
      // S-53. One conversation for each. The third one brings the reminder.
      say:['写周报，12月10日','写周报，12月17日','写周报，12月24日'],installed:0 }
  } catch (error) {
    rmSync(folder,{ recursive:true,force:true })
    throw error
  }
}
