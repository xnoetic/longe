// sequence：多参与方时序（参与方卡片 + 生命线 + 消息箭头 + 状态胶囊）。

import { COLOR, MARGIN, tone } from '../lib/theme.mjs';
import { Doc } from '../lib/svg.mjs';
import { EDGE_DRAW, ENTER_DURATION, introEnd, pulseCycle, pulseWindow, waveStep } from '../lib/anim.mjs';
import { measureMarkup, parseMarkup, wrapMarkup } from '../lib/text.mjs';
import { canvasTitle } from './title.mjs';

export function render(spec, meta) {
  const W = spec.width ?? 760;
  const M = MARGIN;
  const contentW = W - M * 2;
  const top = M + (spec.title ? 32 : 0);
  const actors = spec.actors;
  const laneW = contentW / actors.length;
  const cardW = laneW - 16;
  const centerOf = (id) => {
    const index = actors.findIndex((actor) => actor.id === id);
    return M + laneW * (index + 0.5);
  };

  const actorLayout = actors.map((actor, i) => {
    const t = tone(actor.tone ?? 'navy');
    const title = wrapMarkup(actor.title, cardW - 20, { size: 13, lh: 17 });
    const lines = (actor.lines ?? []).flatMap((line) => wrapMarkup(line, cardW - 20, { size: 11.5, lh: 16 }).lines);
    const h = Math.max(52, 10 + title.lines.length * 17 + (lines.length ? 4 + lines.length * 16 : 0) + 10);
    return { actor, t, title, lines, h, x: M + laneW * i + 8, cx: M + laneW * (i + 0.5) };
  });

  const cardH = Math.max(...actorLayout.map((item) => item.h));
  const messages = spec.messages;
  const step = waveStep(messages.length + 1);
  const cycle = pulseCycle(messages.length + 1);

  let y = top + cardH + 46;
  const placements = messages.map((message, index) => {
    const span = Math.abs(centerOf(message.to) - centerOf(message.from));
    const labelAvail = Math.max(140, span + 60);
    const label = wrapMarkup(message.label, labelAvail, { size: 12, lh: 16 });
    const lines = (message.lines ?? []).flatMap((line) => wrapMarkup(line, Math.max(160, span - 20), { size: 11.5, lh: 15 }).lines);
    const stateW = message.state ? measureMarkup(message.state, { size: 11 }) + 18 : 0;
    const labelH = label.lines.length * 16;
    const blockTop = y;
    const arrowY = blockTop + labelH + 8;
    const descTop = arrowY + 12;
    const toX = centerOf(message.to);
    const noteAvail = Math.max(140, toX - M - 12);
    const note = message.note ? wrapMarkup(message.note, noteAvail, { size: 11, lh: 15 }) : null;
    const noteTop = descTop + lines.length * 15 + (lines.length ? 4 : 2);
    const blockBottom = Math.max(descTop + lines.length * 15, note ? noteTop + note.lines.length * 15 : 0) + 8;
    const placement = { message, index, label, lines, stateW, arrowY, descTop, top: blockTop, bottom: blockBottom, note, noteTop, noteAvail, toX };
    y = blockBottom + 18;
    return placement;
  });

  const height = Math.round(y - 18 + M);
  const doc = new Doc({ id: meta.id, kind: 'sequence', alt: spec.alt, title: spec.title, width: W, height });
  if (spec.title) doc.setChrome(canvasTitle(spec.title, W));

  for (const [i, item] of actorLayout.entries()) {
    const prims = [
      { t: 'rect', x: item.x, y: top, w: cardW, h: cardH, rx: 10, fill: COLOR.white, stroke: item.t.strong, sw: 1.2, shadow: `${doc.id}-shadow` },
      {
        t: 'text',
        x: item.cx,
        y: top + 10 + (cardH - 20 - item.title.lines.length * 17 - (item.lines.length ? 4 + item.lines.length * 16 : 0)) / 2,
        lines: item.title.lines,
        lh: 17,
        size: 13,
        weight: 600,
        fill: item.t.text,
        anchor: 'middle',
        avail: cardW - 20,
        est: item.title.width,
        owner: `a${i}`,
      },
    ];
    if (item.lines.length) {
      prims.push({
        t: 'text',
        x: item.cx,
        y:
          top +
          10 +
          (cardH - 20 - item.title.lines.length * 17 - (item.lines.length ? 4 + item.lines.length * 16 : 0)) / 2 +
          item.title.lines.length * 17 +
          4,
        lines: item.lines,
        lh: 16,
        size: 11.5,
        fill: COLOR.muted,
        anchor: 'middle',
        avail: cardW - 20,
        est: Math.max(...item.lines.map((line) => line.width)),
        owner: `a${i}`,
      });
    }
    doc.addNode({ id: `a${i}`, delay: 0, prims });
    doc.geo.boxes.push({ id: `a${i}`, x: item.x, y: top, w: cardW, h: cardH, container: 'root' });
  }

  // 生命线：随入场节奏自上而下展开（虚线用 scaleY 生长的 dg-grow）。
  const lifeTop = top + cardH + 6;
  const lifeBottom = height - M / 2;
  const lifeDur = Math.max(480, Math.round(messages.length * step) + 400);
  actorLayout.forEach((item, i) => {
    doc.addEdge({
      from: `a${i}`,
      to: `a${i}`,
      points: [
        { x: item.cx, y: lifeTop },
        { x: item.cx, y: lifeBottom },
      ],
      delay: Math.round(i * step),
      draw: lifeDur,
      color: COLOR.rail,
      sw: 1.5,
      dash: '4 4',
      arrow: 'none',
      geoCheck: false,
      grow: true,
    });
  });

  const items = [{ delay: 0, duration: ENTER_DURATION }];
  for (const placement of placements) items.push({ delay: Math.round((placement.index + 1) * step), duration: ENTER_DURATION });

  const begin = (introEnd(items) + 300) / 1000;

  for (const placement of placements) {
    const { message, index: mi, arrowY } = placement;
    const t = message.tone ? tone(message.tone) : tone('slate');
    const fromX = centerOf(message.from);
    const toX = centerOf(message.to);
    const self = message.from === message.to;
    const points = self
      ? [
          { x: fromX, y: arrowY },
          { x: fromX + 42, y: arrowY },
          { x: fromX + 42, y: arrowY + 20 },
          { x: fromX, y: arrowY + 20 },
        ]
      : [
          { x: fromX, y: arrowY },
          { x: toX, y: arrowY },
        ];

    const labelHeight = placement.label.lines.length * 16 + 4;
    const labelAt = self
      ? { x: fromX + 50 + placement.label.width / 2 + 8, y: arrowY + 10 }
      : { x: (fromX + toX) / 2, y: arrowY - 8 - labelHeight / 2 };

    const length = points.reduce((sum, p, i) => (i === 0 ? 0 : sum + Math.hypot(p.x - points[i - 1].x, p.y - points[i - 1].y)), 0);
    const win = pulseWindow({ srcWave: mi + 1, waveCount: messages.length + 1, length, cycle });

    doc.addEdge({
      from: `a${actors.findIndex((actor) => actor.id === message.from)}`,
      to: `a${actors.findIndex((actor) => actor.id === message.to)}`,
      points,
      delay: Math.round((mi + 1) * step),
      draw: EDGE_DRAW,
      color: t.strong,
      sw: 1.8,
      dash: message.style === 'dashed' ? '5 4' : null,
      arrow: 'end',
      label: { ...placement.label, height: labelHeight, color: t.text },
      labelAt,
      geoCheck: false,
      pulse: { begin, cycle, ...win, color: t.strong },
    });

    const prims = [];
    if (placement.lines.length) {
      prims.push({
        t: 'text',
        x: self ? fromX + 50 : (fromX + toX) / 2,
        y: placement.descTop,
        lines: placement.lines,
        lh: 15,
        size: 11.5,
        fill: COLOR.muted,
        anchor: self ? 'start' : 'middle',
        avail: Math.max(160, Math.abs(centerOf(message.to) - centerOf(message.from)) - 20),
        est: Math.max(...placement.lines.map((line) => line.width)),
        owner: `m${mi}`,
      });
    }
    if (message.state) {
      const w = placement.stateW;
      const sx = toX + 12 + w <= W - 8 ? toX + 12 : Math.max(M, toX - 12 - w);
      prims.push({ t: 'rect', x: sx, y: arrowY - 9, w, h: 18, rx: 9, fill: t.soft });
      prims.push({
        t: 'text',
        x: sx + w / 2,
        y: arrowY - 8,
        lines: [{ runs: parseMarkup(message.state), width: measureMarkup(message.state, { size: 11 }) }],
        lh: 16,
        size: 11,
        weight: 500,
        fill: t.text,
        anchor: 'middle',
        avail: w,
        est: measureMarkup(message.state, { size: 11 }),
        owner: `m${mi}`,
      });
    }
    if (placement.note) {
      prims.push({
        t: 'text',
        x: placement.toX,
        y: placement.noteTop,
        lines: placement.note.lines,
        lh: 15,
        size: 11,
        fill: COLOR.muted,
        anchor: 'end',
        avail: placement.noteAvail,
        est: placement.note.width,
        owner: `m${mi}`,
      });
    }

    if (prims.length) {
      doc.addNode({ id: `m${mi}`, delay: Math.round((mi + 1) * step), prims });
    }
  }

  return doc;
}
