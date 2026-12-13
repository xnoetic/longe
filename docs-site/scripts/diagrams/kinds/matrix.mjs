// matrix：矩阵 / 表格 / 字节帧（列宽按 weight，span 表达跨列）。

import { COLOR, MARGIN, tone } from '../lib/theme.mjs';
import { Doc } from '../lib/svg.mjs';
import { waveStep } from '../lib/anim.mjs';
import { wrapMarkup } from '../lib/text.mjs';
import { roundRect } from './shared.mjs';
import { canvasTitle } from './title.mjs';

const PAD = 12;
const PAD_Y = 10;

function cellContent(cell, avail) {
  const out = { title: null, lines: null, text: null, height: 0 };
  if (cell.title) {
    out.title = wrapMarkup(cell.title, avail, { size: 12.5, lh: 18 });
    out.height += out.title.lines.length * 18;
  }
  if (cell.lines?.length) {
    const wrapped = cell.lines.map((line) => wrapMarkup(line, avail, { size: 12, lh: 18 }));
    out.lines = wrapped;
    out.height += (out.title ? 3 : 0) + wrapped.reduce((sum, item) => sum + item.lines.length * 18, 0);
  }
  if (cell.text && cell.text.length > 0) {
    out.text = wrapMarkup(cell.text, avail, { size: 12.5, lh: 19 });
    out.height += out.text.lines.length * 19;
  }
  return out;
}

export function render(spec, meta) {
  const W = spec.width ?? 760;
  const M = MARGIN;
  const contentW = W - M * 2;
  const top = M + (spec.title ? 32 : 0);
  const columns = spec.columns;
  const weights = columns.map((column) => column.weight ?? 1);
  const total = weights.reduce((sum, value) => sum + value, 0);
  const widths = weights.map((weight) => (contentW * weight) / total);
  const xs = [];
  let acc = M;
  for (const width of widths) {
    xs.push(acc);
    acc += width;
  }

  const headerOn = spec.header !== false;
  const header = columns.map((column, i) => {
    const title = wrapMarkup(column.title, widths[i] - PAD * 2, { size: 13, lh: 18 });
    const lines = (column.lines ?? []).flatMap((line) => wrapMarkup(line, widths[i] - PAD * 2, { size: 11.5, lh: 16 }).lines);
    const h = Math.max(40, PAD_Y + title.lines.length * 18 + (lines.length ? 4 + lines.length * 16 : 0) + PAD_Y);
    return { title, lines, h, tone: tone(column.tone ?? 'navy') };
  });
  const headerH = headerOn ? Math.max(...header.map((item) => item.h)) : 0;

  const rows = (spec.rows ?? []).map((row, r) => {
    let column = 0;
    const cells = row.cells.map((cell, ci) => {
      const span = cell.span ?? 1;
      const width = widths.slice(column, column + span).reduce((sum, value) => sum + value, 0);
      const x = xs[column];
      const content = cellContent(cell, width - PAD * 2);
      const isHeaderCol = spec.rowHeader && ci === 0;
      column += span;
      return {
        cell,
        span,
        width,
        x,
        content,
        isHeaderCol,
        h: Math.max(40, content.height + PAD_Y * 2),
        tone: cell.tone ? tone(cell.tone) : null,
      };
    });
    return { cells, r, h: Math.max(...cells.map((cell) => cell.h)) };
  });

  const bodyH = rows.reduce((sum, row) => sum + row.h, 0);
  const height = Math.round(top + headerH + bodyH + M);
  const doc = new Doc({ id: meta.id, kind: 'matrix', alt: spec.alt, title: spec.title, width: W, height });
  if (spec.title) doc.setChrome(canvasTitle(spec.title, W));

  // 表头
  if (headerOn) {
    header.forEach((item, i) => {
      const x = xs[i];
      const w = widths[i];
      const radii = { tl: i === 0 ? 12 : 0, tr: i === columns.length - 1 ? 12 : 0, br: 0, bl: 0 };
      doc.addGroup({
        id: `h${i}`,
        delay: 0,
        prims: [
          roundRect(x, top, w, headerH, radii, { fill: item.tone.strong }),
          {
            t: 'text',
            x: x + PAD,
            y: top + PAD_Y,
            lines: item.title.lines,
            lh: 18,
            size: 13,
            weight: 600,
            fill: COLOR.white,
            avail: w - PAD * 2,
            est: item.title.width,
            owner: `h${i}`,
          },
          ...(item.lines.length
            ? [
                {
                  t: 'text',
                  x: x + PAD,
                  y: top + PAD_Y + item.title.lines.length * 18 + 4,
                  lines: item.lines,
                  lh: 16,
                  size: 11.5,
                  fill: COLOR.white,
                  opacity: 0.8,
                  avail: w - PAD * 2,
                  est: Math.max(...item.lines.map((line) => line.width)),
                  owner: `h${i}`,
                },
              ]
            : []),
        ],
      });
    });
  }

  const step = waveStep(Math.max(1, rows.length));
  let y = top + headerH;

  rows.forEach((row) => {
    const delay = Math.round(row.r * step);
    row.cells.forEach((cell, ci) => {
      const prims = [];
      const fill = cell.tone ? cell.tone.soft : cell.isHeaderCol ? tone('slate').soft : row.r % 2 === 1 ? COLOR.zebra : COLOR.white;
      prims.push({ t: 'rect', x: cell.x, y, w: cell.width, h: row.h, fill });
      let ty = y + PAD_Y;

      if (cell.content.title) {
        prims.push({
          t: 'text',
          x: cell.x + PAD,
          y: ty,
          lines: cell.content.title.lines,
          lh: 18,
          size: 12.5,
          weight: 600,
          fill: cell.tone ? cell.tone.text : cell.isHeaderCol ? tone('slate').text : COLOR.title,
          avail: cell.width - PAD * 2,
          est: cell.content.title.width,
          owner: `r${row.r}c${ci}`,
        });
        ty += cell.content.title.lines.length * 18 + (cell.content.lines ? 3 : 0);
      }
      if (cell.content.lines) {
        for (const wrapped of cell.content.lines) {
          prims.push({
            t: 'text',
            x: cell.x + PAD,
            y: ty,
            lines: wrapped.lines,
            lh: 18,
            size: 12,
            fill: cell.tone ? cell.tone.text : COLOR.body,
            avail: cell.width - PAD * 2,
            est: wrapped.width,
            owner: `r${row.r}c${ci}`,
          });
          ty += wrapped.lines.length * 18;
        }
      }
      if (cell.content.text) {
        prims.push({
          t: 'text',
          x: cell.x + PAD,
          y: ty,
          lines: cell.content.text.lines,
          lh: 19,
          size: 12.5,
          fill: cell.tone ? cell.tone.text : COLOR.body,
          avail: cell.width - PAD * 2,
          est: cell.content.text.width,
          owner: `r${row.r}c${ci}`,
        });
      }
      doc.addNode({ id: `r${row.r}c${ci}`, delay, prims });
      doc.geo.boxes.push({ id: `r${row.r}c${ci}`, x: cell.x, y, w: cell.width, h: row.h, container: `row${row.r}` });
    });
    y += row.h;
  });

  // 网格线 + 外框
  const gridPrims = [];
  let gy = top + headerH;
  for (let r = 0; r < rows.length - 1; r += 1) {
    gy += rows[r].h;
    gridPrims.push({ t: 'line', x1: M, y1: gy, x2: W - M, y2: gy, stroke: COLOR.grid, sw: 1 });
  }
  if (headerOn && rows.length) {
    gridPrims.push({ t: 'line', x1: M, y1: top + headerH, x2: W - M, y2: top + headerH, stroke: COLOR.grid, sw: 1 });
  }
  for (let c = 1; c < columns.length; c += 1) {
    gridPrims.push({ t: 'line', x1: xs[c], y1: top, x2: xs[c], y2: y, stroke: COLOR.grid, sw: 1 });
  }
  gridPrims.push(roundRect(M, top, contentW, y - top, 12, { fill: 'none', stroke: COLOR.grid, sw: 1.2 }));
  doc.addGroup({ id: 'grid', delay: Math.round((rows.length - 1) * step), prims: gridPrims });

  return doc;
}
