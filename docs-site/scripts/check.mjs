#!/usr/bin/env node
// 文档检查：一条命令跑完下面四步，全部通过才算通过。项目的「一条命令验证」调用它（npm run check）。
//   1. 图示规格校验  规格合法、几何自检、生成物与规格逐字节一致、正文引用的图都有规格
//   2. 术语页核对    术语页与语义包的词表一致
//   3. 符号核对      正文和规格里标记的代码符号在源码里存在；正文不写行号
//   4. 正文测试      每篇可加载、流转页按固定结构写、站内链接不断
// 一步失败不挡后面的步骤：四步都跑完再汇总。退出码 0 = 通过，1 = 不通过。
//
// 用法（在站点目录下运行）：
//   node scripts/check.mjs                      检查并打印汇总
//   node scripts/check.mjs --report <文件>       另把结果写成 JSON：{ ok, steps: [{ name, ok }] }，
//                                               供验证脚本从结果文件判定，不只看退出码
import { spawnSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'

import { SITE_ROOT } from './lib/site-config.mjs'

const STEPS = [
  { name: '图示规格校验', args: ['scripts/diagrams/build.mjs', '--check', '--quiet'] },
  { name: '术语页核对', args: ['scripts/build-glossary.mjs', '--check'] },
  { name: '符号核对', args: ['scripts/check-symbols.mjs'] },
  { name: '正文测试', args: ['--test', 'scripts/content.test.mjs'] },
]

const args = process.argv.slice(2)
let report = null
for (let i = 0; i < args.length; i++) {
  if (args[i] === '--report' && args[i + 1]) report = path.resolve(args[++i])
  else {
    console.error(`未知参数 ${args[i]}；用法：node scripts/check.mjs [--report <文件>]`)
    process.exit(1)
  }
}

const steps = STEPS.map((step, i) => {
  console.log(`\n── ${i + 1}/${STEPS.length} ${step.name} ──`)
  const run = spawnSync(process.execPath, step.args, { cwd: SITE_ROOT, stdio: 'inherit' })
  if (run.error) console.error(`${step.name}没有跑起来：${run.error.message}`)
  return { name: step.name, ok: run.status === 0 }
})

const ok = steps.every((step) => step.ok)
console.log(`\n── 文档检查：${ok ? '通过' : '不通过'} ──`)
for (const step of steps) console.log(`  ${step.ok ? '✓' : '✗'} ${step.name}`)
if (report) {
  try {
    fs.mkdirSync(path.dirname(report), { recursive: true })
    fs.writeFileSync(report, `${JSON.stringify({ ok, steps }, null, 2)}\n`, 'utf8')
  } catch (error) {
    // 结果文件写不出来，验证脚本就无从判定：按不通过处理
    console.error(`结果文件写不了（${report}）：${error.message}`)
    process.exit(1)
  }
}
process.exit(ok ? 0 : 1)
