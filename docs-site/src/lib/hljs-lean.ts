import type { LanguageFn } from 'highlight.js'

/**
 * 最小 Lean 4 语法定义（只为本站文档里的 15 个 `lean` 代码块服务）。
 *
 * 覆盖范围刻意保持窄：关键字、常用策略、内建类型、`--` 与可嵌套的 `/- … -/` 注释、
 * 字符串、数字与逻辑符号。不做标识符着色与语法分析——文档里的 Lean 片段是证明与
 * 定义的可读摘录，过度着色反而干扰阅读。
 */
const KEYWORDS = [
  'theorem',
  'lemma',
  'def',
  'abbrev',
  'structure',
  'inductive',
  'class',
  'instance',
  'where',
  'by',
  'fun',
  'match',
  'with',
  'if',
  'then',
  'else',
  'let',
  'have',
  'show',
  'calc',
  'namespace',
  'section',
  'end',
  'open',
  'import',
  'variable',
  'universe',
  'deriving',
  'example',
  'axiom',
  'noncomputable',
  'private',
  'protected',
  'partial',
  'mutual',
  'set_option',
  'attribute',
  'local',
  'scoped',
  'in',
  'do',
  'return',
  'at',
  'from',
  'export',
].join(' ')

const TACTICS = [
  'simp',
  'rfl',
  'omega',
  'decide',
  'cases',
  'induction',
  'intro',
  'intros',
  'exact',
  'apply',
  'constructor',
  'unfold',
  'rw',
  'trivial',
  'left',
  'right',
  'exfalso',
  'contradiction',
  'specialize',
  'obtain',
  'refine',
  'norm_num',
  'ring',
  'linarith',
].join(' ')

const TYPES = [
  'Nat',
  'Int',
  'Bool',
  'Prop',
  'Type',
  'List',
  'Option',
  'String',
  'Unit',
  'Char',
  'Array',
  'Fin',
  'Prod',
  'True',
  'False',
].join(' ')

const lean: LanguageFn = () => ({
  name: 'Lean',
  aliases: ['lean4'],
  keywords: {
    keyword: KEYWORDS,
    built_in: TACTICS,
    type: TYPES,
    literal: 'true false',
  },
  contains: [
    // 可嵌套的块注释（含 `/-- … -/` 文档注释）
    { className: 'comment', begin: /\/-/, end: /-\//, contains: ['self'] },
    { className: 'comment', begin: /--/, end: /$/ },
    {
      className: 'string',
      begin: /"/,
      end: /"/,
      illegal: /\n/,
      contains: [{ className: 'subst', begin: /\\./ }],
    },
    { className: 'number', begin: /\b(0x[\da-fA-F]+|\d+(\.\d+)?)\b/ },
    // 逻辑与类型符号：↔ → ∧ ∨ ¬ ∀ ∃ λ ⟨ ⟩
    { className: 'symbol', begin: /[↔→∧∨¬∀∃λ⟨⟩]/ },
    { className: 'operator', begin: /:=|=>|::|≠|≤|≥|∈|∉|\|-/ },
  ],
})

export default lean
