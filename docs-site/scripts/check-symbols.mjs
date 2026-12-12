#!/usr/bin/env node
// 符号核对：正文和图示规格里标记过的代码符号（类名、状态、错误码），必须在项目源码里找得到。
// 找不到就报错并以退出码 1 结束。另外检查正文里有没有写行号（行号会过时，不许写）。
//
// 用法（在站点目录下运行）：
//   node scripts/check-symbols.mjs           核对并报告
//   node scripts/check-symbols.mjs --list    另外列出每个符号在哪个源码文件里找到
//
// 标记写法、源码目录、扩展名都在 site.config.json 的 symbols 段配置；规则见 README.md「代码符号」。
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

import { listSpecs } from './diagrams/lib/specs.mjs'
import { SITE_ROOT, loadSiteConfig, relPath, walkFiles } from './lib/site-config.mjs'
import { collectStrings, createSourceIndex, extractLineRefs, extractSymbols } from './lib/symbols.mjs'

/** 读源码目录，建索引。目录不存在或一个源码文件都没有，都算配置错误（不能当成「没问题」）。 */
function loadSources(config, root) {
  const { sourceDirs, extensions, ignoreDirs = [] } = config.symbols
  const problems = []
  const sources = []
  for (const dir of sourceDirs) {
    const full = path.resolve(root, dir)
    if (!fs.existsSync(full) || !fs.statSync(full).isDirectory()) {
      problems.push(`源码目录不存在：${dir}（site.config.json 的 symbols.sourceDirs，相对站点根）`)
      continue
    }
    for (const file of walkFiles(full, { ignoreDirs })) {
      if (!extensions.includes(path.extname(file))) continue
      sources.push({ file: relPath(file, root), text: fs.readFileSync(file, 'utf8') })
    }
  }
  if (!problems.length && !sources.length) {
    problems.push(`源码目录里没有扩展名为 ${extensions.join(' ')} 的文件：${sourceDirs.join('、')}`)
  }
  return { sources, problems }
}

/** 收集要核对的文档：全部正文 + 全部图示规格。返回 [{ file, symbols, lineRefs }]。 */
function loadDocuments(config, root) {
  const { marker, extensions } = config.symbols
  const docs = []
  const problems = []

  for (const file of walkFiles(path.join(root, 'content'))) {
    if (!file.endsWith('.md')) continue
    const text = fs.readFileSync(file, 'utf8')
    docs.push({ file: relPath(file, root), symbols: extractSymbols(text, marker), lineRefs: extractLineRefs(text, extensions) })
  }

  const { specs } = listSpecs({ siteRoot: root, semanticsDir: path.resolve(root, config.semantics.dir) })
  for (const spec of specs) {
    let raw
    try {
      raw = JSON.parse(fs.readFileSync(spec.file, 'utf8'))
    } catch (error) {
      problems.push(`${spec.relFile}: JSON 解析失败：${error.message}`)
      continue
    }
    // 规格是 JSON，没有可靠的行号；逐个字符串取标记即可。
    const symbols = collectStrings(raw).flatMap((s) => extractSymbols(s, marker)).map(({ symbol }) => ({ symbol, line: null }))
    docs.push({ file: spec.relFile, symbols, lineRefs: [] })
  }
  return { docs, problems }
}

export function checkSymbols({ root = SITE_ROOT, list = false, log = console.log, error = console.error } = {}) {
  const config = loadSiteConfig(root)
  const { marker, sourceDirs } = config.symbols

  const { sources, problems: sourceProblems } = loadSources(config, root)
  const { docs, problems: docProblems } = loadDocuments(config, root)
  let errors = 0
  for (const problem of [...sourceProblems, ...docProblems]) {
    error(`error ${problem}`)
    errors += 1
  }
  if (sourceProblems.length) {
    log(`\n符号核对没有执行：源码目录有问题，${errors} 个错误`)
    return 1
  }

  const index = createSourceIndex(sources)
  const where = (file, line) => (line ? `${file}:${line}` : file)
  let total = 0
  const found = new Map()

  for (const doc of docs) {
    for (const { symbol, line } of doc.symbols) {
      total += 1
      const hit = index.find(symbol)
      if (hit) {
        found.set(symbol, hit)
        continue
      }
      error(`error ${where(doc.file, line)}: 代码符号 \`${symbol}\` 在源码里找不到（查了 ${sourceDirs.join('、')} 下 ${index.size} 个文件）`)
      errors += 1
    }
    for (const { ref, line } of doc.lineRefs) {
      error(`error ${where(doc.file, line)}: 正文不写行号（${ref}）；行号会过时，改成标记的符号名`)
      errors += 1
    }
  }

  if (list) {
    for (const [symbol, hit] of [...found].sort(([a], [b]) => (a < b ? -1 : 1))) {
      log(`  \`${symbol}\` → ${hit.file}${hit.how === 'segments' ? '（各段同在此文件）' : ''}`)
    }
  }
  log(`\n符号核对完成：${docs.length} 个文件，${total} 处标记（前缀 ${marker}），${found.size} 个不同的符号找到，${errors} 个错误`)
  return errors > 0 ? 1 : 0
}

const isEntry = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)
if (isEntry) {
  const args = process.argv.slice(2)
  const unknown = args.filter((a) => a !== '--list')
  if (unknown.length) {
    console.error(`未知参数 ${unknown.join(' ')}`)
    process.exit(1)
  }
  try {
    process.exit(checkSymbols({ list: args.includes('--list') }))
  } catch (error) {
    console.error(error.message)
    process.exit(1)
  }
}
