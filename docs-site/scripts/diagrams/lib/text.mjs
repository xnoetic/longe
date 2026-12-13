// 构建期文字测宽、折行与行内标记（`code` / **粗体**）解析。
// 宽度模型见 diagrams/README.md §6：无浏览器，按字符类别估算，最后乘安全余量。

import { SIZE } from './theme.mjs';

const NARROW = new Set([...".'|!:;,il1"]);
const WIDE = new Set([...'mwMW@%&']);
const NO_LINE_START = new Set([...'，。、；：！？）」』】》〉…·,.;:!?)]}%']);
const NO_LINE_END = new Set([...'（「『【《〈$￥']);

const CJK_RE =
  /[\u2e80-\u9fff\uf900-\ufaff\uff00-\uffef\u3000-\u303f\u3040-\u30ff\uac00-\ud7af]/;

export function isCJK(ch) {
  return CJK_RE.test(ch);
}

export function charWidth(ch, mono = false) {
  if (isCJK(ch)) return 1;
  if (ch === '\u00b7') return 0.5;
  const code = ch.codePointAt(0);
  if (code < 0x20) return 0;
  if (ch === ' ') return 0.3;
  if (mono) {
    if (code < 0x80) return 0.62;
    return 1;
  }
  if (NARROW.has(ch)) return 0.3;
  if (WIDE.has(ch)) return 0.85;
  if (/[A-Z]/.test(ch)) return 0.66;
  if (/[a-z]/.test(ch)) return 0.55;
  if (/[0-9]/.test(ch)) return 0.58;
  return 0.45;
}

/** 纯字符串测宽（不含标记）。 */
export function measureString(str, { size = SIZE.body, mono = false, bold = false } = {}) {
  let w = 0;
  for (const ch of String(str)) w += charWidth(ch, mono);
  if (bold) w *= 1.05;
  return w * size * 1.04;
}

/**
 * 解析行内标记：`code` 与 **粗体**。返回 [{ text, code, bold }]。
 * 未配对的标记按普通文字保留。
 */
export function parseMarkup(input) {
  const src = String(input ?? '');
  const runs = [];
  const re = /\*\*([^*]+)\*\*|`([^`]+)`/g;
  let last = 0;
  let m;
  while ((m = re.exec(src)) !== null) {
    if (m.index > last) runs.push({ text: src.slice(last, m.index), code: false, bold: false });
    if (m[1] !== undefined) runs.push({ text: m[1], code: false, bold: true });
    else runs.push({ text: m[2], code: true, bold: false });
    last = m.index + m[0].length;
  }
  if (last < src.length) runs.push({ text: src.slice(last), code: false, bold: false });
  return runs.filter((r) => r.text.length > 0);
}

export function measureRuns(runs, { size = SIZE.body } = {}) {
  let w = 0;
  for (const run of runs) {
    for (const ch of run.text) w += charWidth(ch, run.code);
    if (run.bold) w *= 1.05;
  }
  return w * size * 1.04;
}

/** 单行（不折行）测宽，支持行内标记。 */
export function measureMarkup(str, opts = {}) {
  return measureRuns(parseMarkup(str), opts);
}

// ICU 中文分词：折行优先在词边界断开（「逾期罚款金额」按 逾期|罚款|金额）。
// 分词结果随 ICU 版本变化，见 diagrams/README.md「生成环境」。
export const SEGMENTER =
  typeof Intl !== 'undefined' && typeof Intl.Segmenter === 'function'
    ? new Intl.Segmenter('zh-Hans', { granularity: 'word' })
    : null;

// 不可断的最小单元：CJK 单字、ASCII 整词、`code` 片段。
// ws=true 表示这个单元是一个词的起点（折行时优先退回最近的词边界）。
function splitRun(text) {
  const units = [];
  let buf = '';
  const flush = () => {
    if (buf) {
      units.push({ unit: buf, ws: true });
      buf = '';
    }
  };
  const pushChars = (chunk) => {
    let first = true;
    for (const ch of chunk) {
      units.push({ unit: ch, ws: first });
      first = false;
    }
  };
  if (!SEGMENTER) {
    for (const ch of text) {
      if (/\s/.test(ch)) {
        flush();
        units.push({ unit: ' ', ws: true });
      } else if (isCJK(ch)) {
        flush();
        pushChars(ch);
      } else {
        buf += ch;
      }
    }
    flush();
    return units;
  }
  for (const segment of SEGMENTER.segment(text)) {
    const chunk = segment.segment;
    if (/^\s+$/.test(chunk)) {
      flush();
      units.push({ unit: ' ', ws: true });
      continue;
    }
    if (isCJK(chunk)) {
      flush();
      pushChars(chunk);
      continue;
    }
    // ASCII 词、数字与标点仍拼成整段（与旧行为一致，避免把标识符拆开）。
    buf += chunk;
  }
  flush();
  return units;
}

function measUnit(unit, runOpts, size) {
  let w = 0;
  for (const ch of unit) w += charWidth(ch, runOpts.code);
  if (runOpts.bold) w *= 1.05;
  return w * size * 1.04;
}

function toAtoms(markup, size) {
  const atoms = [];
  for (const run of parseMarkup(markup)) {
    for (const piece of splitRun(run.text)) {
      // 收尾标点不能起头，所以它不能当词边界（否则会在它前面断行）。
      const startsClosed = NO_LINE_START.has(piece.unit[0]);
      atoms.push({
        unit: piece.unit,
        ws: piece.ws && !startsClosed,
        code: run.code,
        bold: run.bold,
        w: measUnit(piece.unit, run, size),
      });
    }
  }
  return mergeSeparators(atoms);
}

/**
 * 分隔符「·」：不能出现在行首，前后的空格「不可在前断、可在后断」。
 * 做法是把「词 + 空格 + · + 空格」合成一个以空格结尾的原子，
 * 断行只能发生在它之后（行尾留「Catalog ·」），不会出现行首「·」。
 */
function mergeSeparators(atoms) {
  const out = [];
  for (let i = 0; i < atoms.length; i += 1) {
    const atom = atoms[i];
    const prev = out[out.length - 1];
    const next = atoms[i + 1];
    const isDot = atom.unit === '·' || atom.unit === '・';
    if (isDot && prev && prev.unit === ' ' && next && next.unit === ' ' && out.length >= 2) {
      const space = out.pop();
      const word = out.pop();
      const merged = {
        ...word,
        unit: `${word.unit}${space.unit}${atom.unit}`,
        w: word.w + space.w + atom.w,
      };
      out.push(merged);
      out.push({ ...next, ws: false, mergedTail: true });
      i += 1;
      continue;
    }
    out.push(atom);
  }
  return out;
}

/** 行内原子序列的可视宽度合计。 */
function atomsWidth(atoms) {
  let w = 0;
  for (const atom of atoms) w += atom.w;
  return w;
}

function lastSpaceIndex(atoms) {
  for (let i = atoms.length - 1; i >= 0; i -= 1) if (atoms[i].unit === ' ') return i;
  return -1;
}

function visibleAtomCount(atoms) {
  let count = 0;
  for (const atom of atoms) if (atom.unit !== ' ') count += 1;
  return count;
}

/**
 * 贪心折行：中文逐字可断、英文整词与 `code` 片段不拆（超长才硬断），
 * 遵守行首/行尾禁则，并优先在空格处断行（该行仍 ≥60% 满时不在汉字中间断）。
 */
function greedyWrap(flow, avail) {
  const lines = [];
  let cur = [];
  let curW = 0;
  const push = () => {
    while (cur.length && cur[cur.length - 1].unit === ' ') cur.pop();
    lines.push(cur);
    cur = [];
    curW = 0;
  };

  for (const atom of flow) {
    if (atom.nl) {
      push();
      continue;
    }
    if (atom.unit === ' ') {
      if (cur.length === 0) continue;
      cur.push(atom);
      curW += atom.w;
      continue;
    }
    if (cur.length > 0 && curW + atom.w > avail) {
      // 空格优先：最后一段空格之前已 ≥60% 满时，在该空格断行，避免把中文词拆开。
      const spaceAt = lastSpaceIndex(cur);
      if (spaceAt > 0) {
        const head = cur.slice(0, spaceAt);
        const headW = atomsWidth(head);
        if (headW >= avail * 0.6) {
          const tail = cur.slice(spaceAt + 1).filter((a) => a.unit !== ' ');
          lines.push(head);
          cur = tail;
          curW = atomsWidth(tail);
        }
      }
      if (cur.length > 0 && curW + atom.w > avail) {
        // 词边界优先：退回到行内最近的词起点，避免把中文词拆开（如「核/心」「纯函/数」）。
        let wordAt = -1;
        for (let i = cur.length - 1; i > 0; i -= 1) {
          if (cur[i].ws && !NO_LINE_START.has(cur[i].unit[0])) {
            wordAt = i;
            break;
          }
        }
        if (wordAt > 0) {
          const head = cur.slice(0, wordAt);
          if (atomsWidth(head) >= avail * 0.6) {
            const tail = cur.slice(wordAt).filter((a) => a.unit !== ' ');
            lines.push(head);
            cur = tail;
            curW = atomsWidth(tail);
          }
        }
      }
      if (cur.length > 0 && curW + atom.w > avail) {
        if (NO_LINE_START.has(atom.unit)) {
          // 标点悬挂：允许标点跨出行尾，测量宽度按可用余量截断，避免行首出现标点。
          const hang = Math.max(0, Math.min(atom.w, avail - curW));
          cur.push({ ...atom, w: hang });
          curW += hang;
          push();
          continue;
        }
        if (NO_LINE_END.has(cur[cur.length - 1].unit) && cur.length > 1) {
          const moved = cur.pop();
          curW -= moved.w;
          push();
          cur.push(moved);
          curW = moved.w;
          cur.push(atom);
          curW += atom.w;
          continue;
        }
        push();
      }
    }
    cur.push(atom);
    curW += atom.w;
  }
  push();
  return lines;
}

/**
 * 末行是否需要平衡：末行只剩 ≤2 个字，或宽度不到最宽行的 25%（且总行数 ≥2）。
 */
export function shouldBalanceLines(lines) {
  if (lines.length < 2) return false;
  const widths = lines.map(atomsWidth);
  const maxW = Math.max(...widths);
  const last = lines[lines.length - 1];
  if (visibleAtomCount(last) <= 2) return true;
  return widths[widths.length - 1] < maxW * 0.25;
}

/**
 * 平衡折行（等同 CSS text-wrap: balance）：在不增加行数的前提下二分找最小行宽重排。
 * 只改断行位置，不改节点宽度（每行都不超过 avail）。
 */
function balancedWrap(flow, greedy, avail) {
  const target = greedy.length;
  const widest = Math.max(...greedy.map(atomsWidth));
  let lo = Math.max(40, Math.floor(widest * 0.4));
  let hi = Math.floor(avail);
  let best = null;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    const candidate = greedyWrap(flow, mid);
    if (candidate.length <= target) {
      best = candidate;
      hi = mid - 1;
    } else {
      lo = mid + 1;
    }
  }
  return best && best.length ? best : greedy;
}

/**
 * 折行。中文逐字可断、英文整词不断、`code` 片段不拆（超长才硬断），
 * 并遵守行首/行尾禁则；末行孤字时改做平衡换行。
 */
export function wrapMarkup(markup, avail, { size = SIZE.body, lh = SIZE.bodyLh, balance = true } = {}) {
  const source = String(markup ?? '');
  if (source === '') return { lines: [], width: 0 };
  let atoms = [];
  for (const part of source.split('\n')) {
    if (atoms.length) atoms.push({ nl: true });
    atoms.push(...toAtoms(part, size));
  }

  // 超长片段：优先在 . / _ - : 与 camelCase 边界后断开，只有单段仍超宽才按字符硬断。
  const hardBreak = (atom) => {
    if (atom.unit === ' ' || atom.w <= avail || [...atom.unit].length < 2) return [atom];
    const text = atom.unit;
    const parts = [];
    let buf = '';
    for (let i = 0; i < text.length; i += 1) {
      buf += text[i];
      const next = text[i + 1];
      if (!next) break;
      const boundary =
        '._-/:'.includes(text[i]) ||
        (/[a-z0-9]/.test(text[i]) && /[A-Z]/.test(next)) ||
        (/[A-Z]/.test(text[i]) && /[A-Z]/.test(next) && /[a-z]/.test(text[i + 2] ?? ''));
      if (boundary) {
        parts.push(buf);
        buf = '';
      }
    }
    if (buf) parts.push(buf);
    const atoms = parts.map((part) => ({ unit: part, code: atom.code, bold: atom.bold, w: measUnit(part, atom, size) }));
    return atoms.flatMap((part) =>
      [...part.unit].length > 1 && part.w > avail
        ? [...part.unit].map((ch) => ({ unit: ch, code: atom.code, bold: atom.bold, w: measUnit(ch, atom, size) }))
        : [part],
    );
  };

  const flow = [];
  for (const atom of atoms) {
    if (atom.nl) flow.push({ nl: true });
    else flow.push(...hardBreak(atom));
  }

  const greedy = greedyWrap(flow, avail);
  const balanced = balance && shouldBalanceLines(greedy) ? balancedWrap(flow, greedy, avail) : greedy;

  const out = balanced
    .filter((line, i) => line.length > 0 || i === 0 || balanced.length === 1)
    .map((line) => {
      const runs = [];
      let width = 0;
      for (const atom of line) {
        width += atom.w;
        const prev = runs[runs.length - 1];
        if (prev && prev.code === atom.code && prev.bold === atom.bold) prev.text += atom.unit;
        else runs.push({ text: atom.unit, code: atom.code, bold: atom.bold });
      }
      return { runs, width };
    });
  return { lines: out.length ? out : [{ runs: [], width: 0 }], width: Math.max(0, ...out.map((l) => l.width)) };
}

/** 文本里出现的 ASCII 框线字符（规格禁止）。 */
export function findBoxChars(str) {
  const hits = [];
  for (const ch of String(str)) {
    if (BOX_CHAR_RE.test(ch)) hits.push(ch);
  }
  return hits;
}

export const BOX_CHAR_RE = /[\u2500-\u257f\u25a0-\u25ff]/;

export { NO_LINE_START, NO_LINE_END };
