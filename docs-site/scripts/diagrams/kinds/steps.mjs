// steps：编号步骤管线（左侧轨道 + 卡片 + 结果分支 + 旁注栏）。

import { COLOR, MARGIN, SIZE, tone } from '../lib/theme.mjs';
import { Doc } from '../lib/svg.mjs';
import { EDGE_DRAW, ENTER_DURATION, introEnd, pulseCycle, pulseWindow, waveStep } from '../lib/anim.mjs';
import { measureMarkup, measureRuns, parseMarkup, wrapMarkup } from '../lib/text.mjs';
import { roundRect, wrapBlock } from './shared.mjs';
import { canvasTitle } from './title.mjs';

const PAD_X = 18;
const PAD_TOP = 12;
const PAD_BOTTOM = 12;
const CIRCLE_R = 14;

/**
 * 计算一张步骤卡片的图元（绝对坐标）。调用两次：先量高度（x/y 任意），再定位绘制。
 */
function layoutStep(step, index, { x, y, w, defaultTone, ownerBase = 's' }) {
  const t = tone(step.tone ?? defaultTone);
  const prims = [];
  const owner = `${ownerBase}${index}`;

  const tag = step.tag ?? null;
  const tagW = tag ? measureMarkup(tag, { size: 11.5 }) + 20 : 0;
  const titleAvail = w - PAD_X * 2 - (tag ? tagW + 10 : 0);
  const title = wrapMarkup(step.title, titleAvail, { size: SIZE.nodeTitle, lh: 18 });

  let cy = y + PAD_TOP;
  prims.push({
    t: 'text',
    x: x + PAD_X,
    y: cy,
    lines: title.lines,
    lh: 18,
    size: SIZE.nodeTitle,
    weight: 600,
    fill: t.text,
    avail: titleAvail,
    est: title.width,
    owner,
  });
  cy += title.lines.length * 18;

  if (step.lines?.length) {
    cy += 4;
    const block = wrapBlock(step.lines, w - PAD_X * 2, {
      x: x + PAD_X,
      y: cy,
      bullet: step.lines.length >= 2,
      tone: step.tone ?? defaultTone,
      owner,
    });
    prims.push(...block.prims);
    cy += block.height;
  }

  if (step.items?.length) {
    cy += 6;
    for (const item of step.items) {
      const itemTone = tone(item.tone ?? step.tone ?? defaultTone);
      prims.push({ t: 'circle', cx: x + PAD_X + 4, cy: cy + 9.5, r: 2.6, fill: 'none', stroke: itemTone.strong, sw: 1.2 });
      const block = wrapBlock([item.text], w - PAD_X * 2 - 16, {
        x: x + PAD_X + 16,
        y: cy,
        size: SIZE.body,
        lh: SIZE.bodyLh,
        owner,
      });
      prims.push(...block.prims);
      cy += block.height;
    }
  }

  if (step.branches?.length) {
    cy += 10;
    const avail = w - PAD_X * 2;
    let cx = x + PAD_X;
    let rowH = 0;
    for (const branch of step.branches) {
      const bt = tone(branch.tone ?? 'slate');
      const composed = `${branch.when} → ${branch.then}`;
      const coloredRuns = [
        ...parseMarkup(branch.when).map((run) => ({ ...run, bold: false, fill: COLOR.muted })),
        { text: ' → ', code: false, bold: false, fill: COLOR.muted },
        ...parseMarkup(branch.then).map((run) => ({ ...run, bold: true, fill: bt.text })),
      ];
      const singleLine = measureRuns(coloredRuns, { size: 12 });
      const usesRun = singleLine + 24 <= avail;
      const wrapped = usesRun
        ? { lines: [{ runs: coloredRuns, width: singleLine }], width: singleLine }
        : wrapMarkup(composed, avail - 24, { size: 12, lh: 16 });
      const pillW = Math.min(avail, wrapped.width + 24);
      const pillH = (usesRun ? 1 : wrapped.lines.length) * 16 + 12;
      if (cx > x + PAD_X && cx + pillW > x + PAD_X + avail) {
        cy += rowH + 6;
        cx = x + PAD_X;
        rowH = 0;
      }
      prims.push({ t: 'rect', x: cx, y: cy, w: pillW, h: pillH, rx: pillH / 2, fill: bt.soft });
      prims.push({
        t: 'text',
        x: cx + 12,
        y: cy + 6,
        lines: wrapped.lines,
        lh: 16,
        size: 12,
        fill: usesRun ? COLOR.muted : bt.text,
        avail: pillW - 24,
        est: wrapped.width,
        owner,
      });
      cx += pillW + 8;
      rowH = Math.max(rowH, pillH);
    }
    cy += rowH;
  }

  const h = cy + PAD_BOTTOM - y;

  const shape = [
    { t: 'rect', x, y, w, h, rx: 10, fill: COLOR.white },
    roundRect(x, y, 5, h, { tl: 10, bl: 10 }, { fill: t.strong }),
    roundRect(x, y, w, h, 10, { fill: 'none', stroke: COLOR.rail, sw: 1, strokeOpacity: 0.45 }),
  ];

  const extras = [];
  if (tag) {
    extras.push({ t: 'rect', x: x + w - PAD_X - tagW, y: y + PAD_TOP - 4, w: tagW, h: 20, rx: 10, fill: t.soft });
    extras.push({
      t: 'text',
      x: x + w - PAD_X - tagW / 2,
      y: y + PAD_TOP - 2,
      lines: [{ runs: parseMarkup(tag), width: measureMarkup(tag, { size: 11.5 }) }],
      lh: 16,
      size: 11.5,
      weight: 600,
      fill: t.text,
      anchor: 'middle',
      avail: tagW,
      est: measureMarkup(tag, { size: 11.5 }),
      owner,
    });
  }

  return { h, prims: [...shape, ...extras, ...prims], outlineIndex: 2, titleCenter: PAD_TOP + 9, tone: t };
}

export function render(spec, meta) {
  const W = spec.width ?? 760;
  const M = MARGIN;
  const top = M + (spec.title ? 32 : 0);
  const railX = M + 16;
  const cardX = railX + CIRCLE_R + 16;
  const hasAside = (spec.steps ?? []).some((step) => step.aside);
  const asideW = hasAside ? 168 : 0;
  const cardW = W - M - (hasAside ? asideW + 18 : 0) - cardX;
  const defaultTone = spec.tone ?? 'navy';
  const numbered = spec.numbered !== false;

  const measures = spec.steps.map((step, index) => layoutStep(step, index, { x: 0, y: 0, w: cardW, defaultTone }));

  const placements = [];
  let y = top;

  let startPill = null;
  if (spec.start) {
    const t = tone(spec.start.tone ?? 'blue');
    const wrapped = wrapMarkup(spec.start.title, W - M * 2 - 30, { size: SIZE.terminal, lh: 21 });
    startPill = { t, w: wrapped.width + 40, h: 39, y, lines: wrapped.lines };
    y += 39 + 18;
  }

  measures.forEach((measure, index) => {
    placements.push({ y, h: measure.h, index });
    y += measure.h;
    if (index < measures.length - 1) y += spec.steps[index].connector ? 44 : 18;
  });

  let endPill = null;
  if (spec.end) {
    y += 18;
    const t = tone(spec.end.tone ?? 'green');
    const wrapped = wrapMarkup(spec.end.title, W - M * 2 - 30, { size: SIZE.terminal, lh: 21 });
    endPill = { t, w: wrapped.width + 40, h: 39, y, lines: wrapped.lines };
    y += 39;
  }

  const height = Math.round(y + M);
  const doc = new Doc({ id: meta.id, kind: 'steps', alt: spec.alt, title: spec.title, width: W, height });
  if (spec.title) doc.setChrome(canvasTitle(spec.title, W));

  const waveCount = Math.max(1, spec.steps.length);
  const step = waveStep(waveCount);
  const delayOf = (index) => Math.round(index * step);

  const trackTop = startPill ? startPill.y + startPill.h - 4 : placements[0].y + 12;
  const trackBottom = endPill ? endPill.y + 2 : placements[placements.length - 1].y + placements[placements.length - 1].h - 12;
  const railLength = trackBottom - trackTop;
  const cycle = pulseCycle(waveCount);

  const lastDelay = delayOf(placements.length - 1);
  const railDraw = Math.max(EDGE_DRAW, lastDelay + 400);
  const items = [{ delay: 0, duration: railDraw }];
  for (const placement of placements) items.push({ delay: delayOf(placement.index), duration: ENTER_DURATION });
  const begin = (introEnd(items) + 300) / 1000;
  const win = pulseWindow({ srcWave: 0, waveCount, length: railLength, cycle });

  doc.addEdge({
    from: 'rail',
    to: 'rail',
    points: [
      { x: railX, y: trackTop },
      { x: railX, y: trackBottom },
    ],
    delay: 0,
    draw: railDraw,
    color: COLOR.rail,
    sw: 2,
    arrow: 'none',
    geoCheck: false,
    linear: true,
    pulse: { begin, cycle, ...win, color: tone(defaultTone).strong },
  });

  if (startPill) {
    doc.addNode({
      id: 'start',
      delay: 0,
      prims: [
        { t: 'rect', x: railX - CIRCLE_R, y: startPill.y, w: startPill.w, h: startPill.h, rx: startPill.h / 2, fill: startPill.t.strong, shadow: `${doc.id}-shadow` },
        { t: 'text', x: railX - CIRCLE_R + 20, y: startPill.y + 9, lines: startPill.lines, lh: 21, size: SIZE.terminal, weight: 600, fill: COLOR.white },
      ],
    });
  }

  for (const placement of placements) {
    const stepSpec = spec.steps[placement.index];
    const card = layoutStep(stepSpec, placement.index, { x: cardX, y: placement.y, w: cardW, defaultTone });
    const t = card.tone;
    const prims = [...card.prims];
    const cy = placement.y + card.titleCenter;
    prims.push({ t: 'circle', cx: railX, cy, r: CIRCLE_R, fill: t.strong });
    const badge = stepSpec.badge ?? (numbered ? String(placement.index + 1) : '');
    if (badge) {
      prims.push({
        t: 'text',
        x: railX,
        y: cy - 9,
        lines: [{ runs: parseMarkup(badge), width: measureMarkup(badge, { size: SIZE.badge }) }],
        lh: 18,
        size: SIZE.badge,
        weight: 700,
        fill: COLOR.white,
        anchor: 'middle',
      });
    }

    // 卡片描边随光点经过点亮
    const cardWin = pulseWindow({ srcWave: placement.index, waveCount, length: railLength, cycle });
    prims[card.outlineIndex] = {
      ...prims[card.outlineIndex],
      animate: [
        `<animate attributeName="stroke-opacity" dur="${cycle.toFixed(1)}s" begin="${begin.toFixed(2)}s" repeatCount="indefinite" values="0.45;1;0.45" keyTimes="${(cardWin.t0 / cycle).toFixed(3)};${(cardWin.t1 / cycle).toFixed(3)};1.000"/>`,
      ],
    };

    if (stepSpec.aside) {
      const asideX = W - M - asideW;
      const wrapped = wrapMarkup(stepSpec.aside, asideW, { size: 12, lh: 17 });
      prims.push({
        t: 'line',
        x1: asideX - 10,
        y1: placement.y + 6,
        x2: asideX - 10,
        y2: placement.y + 6 + wrapped.lines.length * 17,
        stroke: COLOR.rail,
        sw: 1,
        dash: '3 3',
      });
      prims.push({
        t: 'text',
        x: asideX,
        y: placement.y + 6,
        lines: wrapped.lines,
        lh: 17,
        size: 12,
        fill: COLOR.muted,
        avail: asideW,
        est: wrapped.width,
        owner: `s${placement.index}`,
      });
    }

    doc.addNode({ id: `s${placement.index}`, delay: delayOf(placement.index), prims });
    doc.geo.boxes.push({
      id: `s${placement.index}`,
      x: railX - CIRCLE_R,
      y: placement.y,
      w: (hasAside ? W - M : cardX + cardW) - (railX - CIRCLE_R),
      h: placement.h,
      container: 'root',
    });

    if (stepSpec.connector && placement.index < placements.length - 1) {
      const label = measureMarkup(stepSpec.connector, { size: 11.5 });
      const mid = placement.y + placement.h + 22;
      doc.addNode({
        id: `c${placement.index}`,
        delay: delayOf(placement.index + 1),
        prims: [
          { t: 'rect', x: railX + 12, y: mid - 10, w: label + 16, h: 20, rx: 10, fill: COLOR.white, stroke: COLOR.labelBorder, sw: 1 },
          {
            t: 'text',
            x: railX + 20,
            y: mid - 8,
            lines: [{ runs: parseMarkup(stepSpec.connector), width: label }],
            lh: 16,
            size: 11.5,
            weight: 500,
            fill: COLOR.labelText,
            avail: label,
            est: label,
          },
        ],
      });
    }
  }

  if (endPill) {
    doc.addNode({
      id: 'end',
      delay: delayOf(placements.length - 1),
      prims: [
        { t: 'rect', x: railX - CIRCLE_R, y: endPill.y, w: endPill.w, h: endPill.h, rx: endPill.h / 2, fill: endPill.t.strong, shadow: `${doc.id}-shadow` },
        { t: 'text', x: railX - CIRCLE_R + 20, y: endPill.y + 9, lines: endPill.lines, lh: 21, size: SIZE.terminal, weight: 600, fill: COLOR.white },
      ],
    });
  }

  return doc;
}
