import { mkdirSync, mkdtempSync, rmSync, symlinkSync, truncateSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'

// F-1, F-2 of semantics/skills. Synthetic skills in a new temporary folder. It never reads or writes the folders where
// Claude Code, Codex and the others keep the user's own, so they are taken in by pasting a path.
export const skill = (name, description, body, more = '') => `---\nname: ${name}\ndescription: ${description}\n${more}---\n\n${body}\n`
export const weekly = version => skill('写周报','把这周的提交整理成一页周报。',
  '# 写周报\n\n1. 先读这周的提交记录，按项目分节。\n2. 每节只写三句：做成了什么、还差什么、下周做什么。\n3. 数字要能对上，不知道的写「未统计」。\n\n```sh\ngit log --since="last monday"\n```\n\n不要写形容词。',`version: ${version}\n`)
const fine = skill('好的','说明。','# 好')

// A-1, A-13, A-16. What it says when it is pasted, in the words of the page.
const accepted = {
  'weekly-report': { files:{ 'SKILL.md':weekly('1.0'),'scripts/collect.sh':'#!/bin/sh\ngit log\n','scripts/format.py':'print("ok")\n' },
    says:'另有 2 个文件' },
  // The same skill later on: two lines are different, one script is gone, one reference has come.
  'weekly-report-1.1': { files:{ 'SKILL.md':weekly('1.1').replace('每节只写三句：做成了什么、还差什么、下周做什么。','每节只写两句：做成了什么、还差什么。'),
    'scripts/collect.sh':'#!/bin/sh\ngit log\n','references/style.md':'说人话。\n' },says:'另有 2 个文件' },
  // The same name as the first one. It comes in as long as that one is not kept.
  'weekly-report-copy': { files:{ 'SKILL.md':skill('写周报','另一份同名的。','# 另一份') },says:'只有 SKILL.md',
    after:{ 'weekly-report':'库里已经有一份同名的' } },
  'review-list': { files:{ 'SKILL.md':skill('评审清单','合并之前照着看一遍。','# 评审清单\n\n- 边界\n- 错误') },says:'只有 SKILL.md' }
}
// A-2, A-3, A-14. None of these comes in, each for a reason of its own.
const refused = {
  'taken-id': ['名称和 Longe 自带的技能一样。',skill('longe-define-requirements','和自带的重名。','# 一')],
  'taken-name': ['名称和 Longe 自带的技能一样。',skill('定需求','和自带的重名。','# 二')],
  link: ['文件夹里有链接或特殊文件，整份都不收。',fine,(folder,outside) => symlinkSync(outside,join(folder,'keys'))],
  // Holes, not bytes: nothing of this takes room on the disk.
  size: ['文件太大或太多。',fine,folder => {
    for (let i = 0; i < 9; i++) { writeFileSync(join(folder,'big' + i),''); truncateSync(join(folder,'big' + i),8 * 1024 * 1024) }
  }],
  absent: ['这个文件夹里没有 SKILL.md。',null],
  undeclared: ['SKILL.md 的开头没有写名称或说明。','---\nname: 只有名称\n---\n# x\n'],
  malformed: ['SKILL.md 读不懂。','---\nname: [oops\n---\n# x\n'],
  encoding: ['SKILL.md 读不懂。',Buffer.concat([Buffer.from(fine),Buffer.from([0xff,0xfe,0x00])])],
  long: ['SKILL.md 超过 128 KiB。',fine + '字'.repeat(44000)],
  name: ['名称超过 64 个字，或里面有看不见的字符。',skill('长'.repeat(65),'说明。','# x')],
  unseen: ['名称超过 64 个字，或里面有看不见的字符。',skill('看着\u200b正常','说明。','# x')]
}

export function skillsSeed() {
  const folder = mkdtempSync(join(tmpdir(),'longe-skills-'))
  try {
    const put = (path, content) => {
      const file = join(folder,path)
      mkdirSync(dirname(file),{ recursive:true,mode:0o700 })
      writeFileSync(file,content,{ flag:'wx',mode:0o600 })
    }
    put('outside/id','synthetic\n')
    const samples = Object.entries(accepted).map(([sample,{ files,...expect }]) => {
      for (const [path,content] of Object.entries(files)) put(join(sample,path),content)
      return { sample,folder:join(folder,sample),import:true,...expect }
    })
    for (const [sample,[says,document,more]] of Object.entries(refused)) {
      if (document === null) put(join(sample,'README.md'),'# 只有别的文件\n')
      else put(join(sample,'SKILL.md'),document)
      more?.(join(folder,sample),join(folder,'outside'))
      samples.push({ sample,folder:join(folder,sample),import:false,says })
    }
    // S-7 to S-9. An isolated profile for local review, plus a draft that can be compared
    // with both originals. No application, global directory, or remote model is touched.
    const home = join(folder,'review-home')
    const notes = skill('meeting-notes','汇总会议。','# 整理会议\n' + '只列原文中有依据的结论。\n'.repeat(3))
    const sources = ['.claude','.codex'].map(agent => {
      const file = join('review-home',agent,'skills','meeting-notes','SKILL.md')
      put(file,notes)
      return join(folder,file)
    })
    put('concise-notes/SKILL.md',skill('concise-notes','汇总会议。','# 整理会议\n只列原文中有依据的结论。'))
    return { folder,samples,review:{ home,sources,draft:join(folder,'concise-notes') },
      update:{ of:join(folder,'weekly-report'),with:join(folder,'weekly-report-1.1'),says:'加 2 行，删 2 行' },installed:0 }
  } catch (error) {
    rmSync(folder,{ recursive:true,force:true })
    throw error
  }
}
