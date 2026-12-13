// 几何自检：端点贴边、容器内重叠、文字溢出、画布宽度（README §9）。

const TOL = 1.5;

function onBorder(point, box, tol = TOL) {
  const { x, y, w, h } = box;
  if (point.x < x - tol || point.x > x + w + tol) return false;
  if (point.y < y - tol || point.y > y + h + tol) return false;
  const nearV = Math.min(Math.abs(point.x - x), Math.abs(point.x - (x + w))) <= tol;
  const nearH = Math.min(Math.abs(point.y - y), Math.abs(point.y - (y + h))) <= tol;
  return nearV || nearH;
}

function overlapArea(a, b) {
  const dx = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
  const dy = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
  if (dx <= 0.5 || dy <= 0.5) return 0;
  return dx * dy;
}

/** 图元包围盒（path 用构造时登记的 bbox；文字按估算宽度与行数）。 */
function primBounds(prim) {
  if (prim.bbox) return prim.bbox;
  switch (prim.t) {
    case 'rect':
      return { x: prim.x, y: prim.y, w: prim.w, h: prim.h };
    case 'circle':
      return { x: prim.cx - prim.r, y: prim.cy - prim.r, w: prim.r * 2, h: prim.r * 2 };
    case 'line':
      return {
        x: Math.min(prim.x1, prim.x2),
        y: Math.min(prim.y1, prim.y2),
        w: Math.abs(prim.x2 - prim.x1),
        h: Math.abs(prim.y2 - prim.y1),
      };
    case 'text': {
      const lines = prim.lines ?? [];
      const width = prim.est ?? Math.max(0, ...lines.map((line) => line.width ?? 0));
      const anchor = prim.anchor ?? 'start';
      const x = anchor === 'middle' ? prim.x - width / 2 : anchor === 'end' ? prim.x - width : prim.x;
      return { x, y: prim.y, w: width, h: Math.max(1, lines.length * (prim.lh ?? 0)) };
    }
    default:
      return null;
  }
}

function describe(prim) {
  if (prim.t === 'text') return `text "${(prim.lines?.[0]?.runs ?? []).map((run) => run.text).join('').slice(0, 16)}"`;
  return prim.t;
}

export function checkDoc(doc) {
  const errors = [];
  const warnings = [];

  const boxes = new Map(doc.geo.boxes.map((box) => [box.id, box]));

  // 连线首尾端点必须落在源/目标矩形边框上。
  for (const edge of doc.geo.edges) {
    if (edge.geoCheck === false) continue;
    const source = boxes.get(edge.from);
    const target = boxes.get(edge.to);
    if (!source && !target) continue; // 轨道 / 装饰性连线，不对应节点盒子
    const first = edge.points[0];
    const last = edge.points[edge.points.length - 1];
    if (source && !onBorder(first, source)) {
      errors.push({
        message: `连线 ${edge.from} → ${edge.to} 起点脱边：(${first.x.toFixed(1)}, ${first.y.toFixed(1)}) 不在 ${edge.from} 边框上`,
      });
    }
    if (target && !onBorder(last, target)) {
      errors.push({
        message: `连线 ${edge.from} → ${edge.to} 终点脱边：(${last.x.toFixed(1)}, ${last.y.toFixed(1)}) 不在 ${edge.to} 边框上`,
      });
    }
  }

  // 每个节点内的图元必须落在该节点矩形内（防局部坐标未加偏移）。
  for (const box of doc.geo.boxes) {
    const prims = doc.geo.prims?.get(box.id);
    if (!prims) continue;
    for (const prim of prims) {
      if (prim.outside) continue;
      const bounds = primBounds(prim);
      if (!bounds) continue;
      const out =
        bounds.x < box.x - TOL ||
        bounds.y < box.y - TOL ||
        bounds.x + bounds.w > box.x + box.w + TOL ||
        bounds.y + bounds.h > box.y + box.h + TOL;
      if (out) {
        errors.push({
          message: `节点 ${box.id} 内 ${describe(prim)} 越界：(${bounds.x.toFixed(1)}, ${bounds.y.toFixed(1)}, ${bounds.w.toFixed(1)}×${bounds.h.toFixed(1)}) 超出节点矩形 (${box.x.toFixed(1)}, ${box.y.toFixed(1)}, ${box.w.toFixed(1)}×${box.h.toFixed(1)})`,
        });
      }
    }
  }

  // 同一容器内的节点不得重叠。
  const byContainer = new Map();
  for (const box of doc.geo.boxes) {
    const key = box.container ?? 'root';
    if (!byContainer.has(key)) byContainer.set(key, []);
    byContainer.get(key).push(box);
  }
  for (const [container, list] of byContainer) {
    for (let i = 0; i < list.length; i += 1) {
      for (let j = i + 1; j < list.length; j += 1) {
        const area = overlapArea(list[i], list[j]);
        if (area > 4) {
          errors.push({
            message: `容器 ${container} 内 ${list[i].id} 与 ${list[j].id} 重叠 ${area.toFixed(1)}px²`,
          });
        }
      }
    }
  }

  // 文字估算宽度不得超出所在容器。
  for (const item of doc.geo.texts) {
    if (item.est > item.avail + 0.6) {
      errors.push({
        message: `文字溢出：${item.owner} 内 "${item.sample}" 估算宽 ${item.est.toFixed(1)}px > 可用 ${item.avail.toFixed(1)}px`,
      });
    }
  }

  // 画布宽度。
  if (doc.kind === 'flow') {
    if (doc.width > 1000) errors.push({ message: `画布宽度 ${doc.width}px 超过 1000px 上限（flow 自动布局）` });
    else if (doc.width > 840) warnings.push({ message: `画布宽度 ${doc.width}px 超过 840px，建议收窄（flow）` });
  } else if (doc.width > 900) {
    errors.push({ message: `画布宽度 ${doc.width}px 超过 900px 上限` });
  }

  if (doc.height > 1800) warnings.push({ message: `画布高度 ${doc.height}px 偏大（> 1800px），考虑拆分` });

  // 连线标签压在节点盒子上。
  for (const label of doc.geo.labels) {
    for (const box of doc.geo.boxes) {
      if (overlapArea(label, box) > 8) {
        warnings.push({ message: `连线 ${label.from} → ${label.to} 的标签压住节点 ${box.id}` });
      }
    }
  }

  errors.push(...checkInlineMarkupArtifacts(doc));
  errors.push(...checkDarkPalette(doc));
  errors.push(...checkDarkRoleSplit(doc));
  const labelReport = checkEdgeLabels(doc);
  for (const issue of labelReport.errors) errors.push(issue);
  for (const issue of labelReport.warnings) warnings.push(issue);
  const tableReport = checkTableCells(doc);
  for (const issue of tableReport.errors) errors.push(issue);
  for (const issue of tableReport.warnings) warnings.push(issue);

  return { errors, warnings };
}


/* ------------------------------------------------------------------ 追加检查 */
// 以下两个函数由 flow 生成器驱动，独立于上面的通用检查，便于分别演进。

/** 矩形的边框带（厚度 t）是否被 label 压住；label 完全落在内部不算压边。 */
function rectCrossesRing(rect, box, t = 5) {
  if (overlapArea(rect, box) === 0) return false;
  const inner = { x: box.x + t, y: box.y + t, w: box.w - t * 2, h: box.h - t * 2 };
  const inside =
    rect.x >= inner.x - 0.5 &&
    rect.y >= inner.y - 0.5 &&
    rect.x + rect.w <= inner.x + inner.w + 0.5 &&
    rect.y + rect.h <= inner.y + inner.h + 0.5;
  return !inside;
}

/** 连线标签：不得超出画布、不得互相重叠、不得压住节点或分组边框。 */
export function checkEdgeLabels(doc) {
  const errors = [];
  const warnings = [];
  const labels = (doc.geo.labels ?? []).map((label) => ({ ...label }));
  const nodes = doc.geo.boxes ?? [];
  const groups = doc.geo.groupBoxes ?? [];

  const name = (label) => `连线 ${label.from} → ${label.to} 的标签`;

  for (const label of labels) {
    if (label.x < 0 || label.y < 0 || label.x + label.w > doc.width || label.y + label.h > doc.height) {
      errors.push({
        message: `${name(label)}超出画布：(${label.x.toFixed(1)}, ${label.y.toFixed(1)}, ${label.w.toFixed(0)}×${label.h.toFixed(0)})，画布 ${doc.width}×${doc.height}`,
      });
    }
    for (const box of nodes) {
      if (overlapArea(label, box) > 8) {
        errors.push({ message: `${name(label)}压住节点 ${box.id}` });
      }
    }
    for (const group of groups) {
      if (rectCrossesRing(label, group, 5)) {
        errors.push({ message: `${name(label)}压住分组 ${group.id} 的边框` });
      }
    }
  }

  for (let i = 0; i < labels.length; i += 1) {
    for (let j = i + 1; j < labels.length; j += 1) {
      if (overlapArea(labels[i], labels[j]) > 1) {
        errors.push({
          message: `${name(labels[i])}与${name(labels[j])}重叠`,
        });
      }
    }
  }

  return { errors, warnings };
}

/** 表格单元格：文字不得溢出单元格，键 / 值 / 徽标三列不得互相重叠。 */
export function checkTableCells(doc) {
  const errors = [];
  const warnings = [];
  const cells = doc.geo.tableCells ?? [];

  for (const cell of cells) {
    const row = `表格 ${cell.owner} 的行 ${cell.row}`;
    for (const [column, key] of [['键列', 'key'], ['值列', 'value'], ['徽标列', 'tag']]) {
      const part = cell[key];
      if (!part) continue;
      if (part.est > part.w + 0.6) {
        errors.push({
          message: `${row} ${column}文字溢出：估算宽 ${part.est.toFixed(1)}px > 单元格 ${part.w.toFixed(1)}px`,
        });
      }
    }
    if (cell.value && cell.key && cell.key.x + cell.key.w > cell.value.x + 0.5) {
      errors.push({ message: `${row} 键列与值列重叠` });
    }
    if (cell.tag && cell.value && cell.value.x + cell.value.w > cell.tag.x + 0.5) {
      errors.push({ message: `${row} 值列与徽标列重叠` });
    }
    if (cell.tag && cell.key && cell.key.x + cell.key.w > cell.tag.x + 0.5) {
      errors.push({ message: `${row} 键列与徽标列重叠` });
    }
  }

  for (let i = 1; i < cells.length; i += 1) {
    const prev = cells[i - 1];
    const cur = cells[i];
    if (prev.owner !== cur.owner) continue;
    if (prev.y + prev.h > cur.y + 0.5) {
      errors.push({ message: `表格 ${cur.owner} 的行 ${prev.row} 与 ${cur.row} 重叠` });
    }
  }

  return { errors, warnings };
}

/**
 * 行内代码必须被解析成等宽 tspan：任何渲染出的 <text> 里还留着反引号即报错
 * （README §6「行内标记」；覆盖所有图类型的每个文字字段）。
 */
export function checkInlineMarkupArtifacts(doc) {
  const errors = [];
  const chunks = [
    ...(doc.groups ?? []).map((item) => item.svg),
    ...(doc.nodes ?? []).map((item) => item.svg),
    ...(doc.edges ?? []).map((item) => item.svg),
  ];
  for (const chunk of chunks) {
    if (!chunk || !chunk.includes('`')) continue;
    for (const match of chunk.matchAll(/<text\b[\s\S]*?<\/text>/g)) {
      if (!match[0].includes('`')) continue;
      const plain = match[0].replace(/<[^>]+>/g, '').trim().slice(0, 40);
      errors.push({ message: `文字里出现未解析的反引号：${plain}` });
    }
  }
  return errors;
}

/**
 * 深色配色自检（README §8）：渲出的每个颜色都必须在 DARK_MAP 里有对应项，
 * 漏一个就会在深色里露出浅色块。
 */
export function checkDarkPalette(doc) {
  const errors = [];
  const colors = collectDocColors(doc);
  for (const hex of [...colors.textFill, ...colors.shapeFill, ...colors.stroke]) {
    if (!DARK_MAP[hex]) errors.push({ message: `深色配色缺少对应项：${hex}` });
  }
  return errors;
}

/** 图上实际用到的颜色，按用法分组（文字填充 / 图形填充 / 描边）。 */
function collectDocColors(doc) {
  const merged = { textFill: [], shapeFill: [], stroke: [] };
  for (const chunk of [
    ...(doc.groups ?? []).map((item) => item.svg),
    ...(doc.nodes ?? []).map((item) => item.svg),
    ...(doc.edges ?? []).map((item) => item.svg),
  ]) {
    if (!chunk) continue;
    const roles = collectColors(chunk);
    for (const bucket of Object.keys(merged)) {
      for (const hex of roles[bucket]) if (!merged[bucket].includes(hex)) merged[bucket].push(hex);
    }
  }
  return merged;
}

/**
 * 文字与图形必须分开映射（README §8）：同一颜色值既当底色又当文字、
 * 两种深色去向又不同时，生成的选择器必须按元素区分（text[fill] / :not(text)[fill]），
 * 否则色块上的白字会在深色下变成深色字。
 */
export function checkDarkRoleSplit(doc) {
  const errors = [];
  const colors = collectDocColors(doc);
  const css = buildDarkCss(colors);
  for (const hex of colors.textFill) {
    if (!isRoleSplit(colors, hex)) continue;
    const textRule = `text[fill="${hex}"]{fill:${darkFor(hex, 'text')}}`;
    const shapeRule = `:not(text):not(tspan)[fill="${hex}"]{fill:${darkFor(hex, 'shape')}}`;
    if (!css.includes(textRule) || !css.includes(shapeRule)) {
      errors.push({ message: `颜色 ${hex} 既是文字又是底色，深色规则未按元素区分` });
    }
  }
  return errors;
}

// 追加在末尾，方便合并（ESM 的 import 提升到模块顶部）。
import { DARK_MAP, darkFor } from './theme.mjs';
import { buildDarkCss, collectColors, isRoleSplit } from './svg.mjs';
