// 流转页的固定结构：五个二级标题按顺序出现，每节有它必须有的东西。
// 模板在 templates/flow-page.md；正文测试（scripts/content.test.mjs）对流转集合的每一页调用这里。
import { extractSymbols, maskFences } from './symbols.mjs'

export const FLOW_SECTIONS = ['这条主线解决什么', '流转图', '步骤', '对应的规则', '实现入口']
export const STEP_COLUMNS = ['步骤', '谁', '输入与动作', '结果', '失败与恢复']

/** 模板里没填的位置用这个记号标出来；留在正文里即视为没写完。 */
export const PLACEHOLDER = '【待填'

/** 按二级标题切开正文：[{ title, text }]。围栏代码块里的 `##` 不算标题。 */
export function splitSections(body) {
  const sections = []
  for (const line of maskFences(body).split('\n')) {
    const m = /^##\s+(.+?)\s*$/.exec(line)
    if (m) sections.push({ title: m[1], lines: [] })
    else if (sections.length) sections.at(-1).lines.push(line)
  }
  return sections.map(({ title, lines }) => ({ title, text: lines.join('\n').trim() }))
}

const cells = (row) => row.trim().replace(/^\||\|$/g, '').split('|').map((cell) => cell.trim())

/** 一节里的第一张表：{ header, rows }；没有表时返回 null。 */
export function firstTable(text) {
  const lines = text.split('\n')
  for (let i = 0; i + 1 < lines.length; i++) {
    if (!/^\s*\|/.test(lines[i]) || !/^\s*\|?\s*:?-{2,}/.test(lines[i + 1])) continue
    const rows = []
    for (let j = i + 2; j < lines.length && /^\s*\|/.test(lines[j]); j++) rows.push(cells(lines[j]))
    return { header: cells(lines[i]), rows }
  }
  return null
}

/** 检查一篇流转页的正文（已去掉 front matter），返回问题列表；空数组即通过。 */
export function checkFlowPage(body, { marker }) {
  const problems = []
  if (body.includes(PLACEHOLDER)) problems.push(`还留着模板里的「${PLACEHOLDER}…】」，没写完`)

  const sections = splitSections(body)
  const titles = sections.slice(0, FLOW_SECTIONS.length).map((s) => s.title)
  if (titles.join('\n') !== FLOW_SECTIONS.join('\n')) {
    problems.push(`前 ${FLOW_SECTIONS.length} 个二级标题必须依次是：${FLOW_SECTIONS.join(' → ')}；现在是：${titles.join(' → ') || '（没有二级标题）'}`)
    return problems
  }
  const [purpose, diagram, steps, rules, entry] = sections

  if (!purpose.text) problems.push(`「${purpose.title}」一节是空的`)

  if (!/!\[[^\]]*\]\(assets\/diagrams\/[a-z0-9-]+\.svg/.test(diagram.text)) {
    problems.push(`「${diagram.title}」一节要有至少一张由规格生成的图（![…](assets/diagrams/<图 ID>.svg)）`)
  }

  const table = firstTable(steps.text)
  if (!table) {
    problems.push(`「${steps.title}」一节要有步骤表`)
  } else {
    if (table.header.join('|') !== STEP_COLUMNS.join('|')) {
      problems.push(`步骤表的列必须依次是：${STEP_COLUMNS.join('、')}；现在是：${table.header.join('、')}`)
    }
    if (!table.rows.length) problems.push('步骤表一行都没有')
  }

  if (!/(?<![\w-])R-\d+/.test(rules.text)) {
    problems.push(`「${rules.title}」一节要写出语义包第 ③ 层的规则编号（R-<序号>）`)
  }

  if (!extractSymbols(entry.text, marker).length) {
    problems.push(`「${entry.title}」一节要有至少一个标记过的代码符号（\`${marker}类名.方法\`），由符号核对脚本核对`)
  }

  return problems
}
