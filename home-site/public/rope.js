// 一根红绳写成 longe，绳上打着结。
const still = document.documentElement.classList.contains('still');
const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));

// 折线按等距重新取点，step 是两点之间的距离
function resample(points, step) {
  const out = [points[0]];
  let left = step;
  for (let i = 1; i < points.length; i++) {
    let [x0, y0] = points[i - 1];
    const [x1, y1] = points[i];
    let d = Math.hypot(x1 - x0, y1 - y0);
    while (d >= left) {
      x0 += ((x1 - x0) * left) / d;
      y0 += ((y1 - y0) * left) / d;
      out.push([x0, y0]);
      d -= left;
      left = step;
    }
    left -= d;
  }
  return out;
}
// 过每个点的平滑曲线
function curve(points, per = 14) {
  const out = [];
  for (let i = 0; i < points.length - 1; i++) {
    const p = [points[Math.max(0, i - 1)], points[i], points[i + 1], points[Math.min(points.length - 1, i + 2)]];
    const t = [0];
    for (let k = 1; k < 4; k++) t.push(t[k - 1] + Math.max(1e-4, Math.hypot(p[k][0] - p[k - 1][0], p[k][1] - p[k - 1][1])) ** 0.5);
    for (let s = 0; s < per; s++) {
      const u = t[1] + ((t[2] - t[1]) * s) / per;
      const lerp = (a, b, ta, tb) => [0, 1].map((d) => (tb === ta ? a[d] : (a[d] * (tb - u) + b[d] * (u - ta)) / (tb - ta)));
      const a1 = lerp(p[0], p[1], t[0], t[1]);
      const a2 = lerp(p[1], p[2], t[1], t[2]);
      const a3 = lerp(p[2], p[3], t[2], t[3]);
      out.push(lerp(lerp(a1, a2, t[0], t[2]), lerp(a2, a3, t[1], t[3]), t[1], t[2]));
    }
  }
  out.push(points.at(-1));
  return out;
}

// 两股拧成的绳。points 要先等距取过点，from 是第一个点在整根绳上排第几，花纹才接得上
function twist(c, points, w, from = 0) {
  const n = points.length;
  if (n < 2) return;
  const step = Math.hypot(points[1][0] - points[0][0], points[1][1] - points[0][1]) || 1;
  const path = () => {
    c.beginPath();
    c.moveTo(...points[0]);
    for (let i = 1; i < n; i++) c.lineTo(...points[i]);
  };
  c.lineCap = 'butt';
  c.lineJoin = 'round';
  path();
  c.lineWidth = w;
  c.strokeStyle = '#6d1a10';
  c.stroke();
  const every = Math.max(1, Math.round((w * 0.62) / step));
  const lean = Math.round(every * 0.95);
  const across = (off, reach) => {
    c.beginPath();
    for (let i = (every - (from % every)) % every; i + lean < n; i += every) {
      const a = points[i];
      const b = points[i + lean];
      const m = points[i + (lean >> 1)];
      const dx = b[0] - a[0];
      const dy = b[1] - a[1];
      const l = Math.hypot(dx, dy) || 1;
      const nx = (-dy / l) * w * reach;
      const ny = (dx / l) * w * reach;
      const sx = (dx / l) * off;
      const sy = (dy / l) * off;
      c.moveTo(a[0] + nx + sx, a[1] + ny + sy);
      c.quadraticCurveTo(m[0] + nx * 0.15 + sx, m[1] + ny * 0.15 + sy, b[0] - nx + sx, b[1] - ny + sy);
    }
  };
  c.lineCap = 'round';
  across(0, 0.36);
  c.lineWidth = w * 0.36;
  c.strokeStyle = '#b83a26';
  c.stroke();
  across(-w * 0.07, 0.27);
  c.lineWidth = w * 0.12;
  c.strokeStyle = 'rgb(255 176 146 / .62)';
  c.stroke();
}

// 自己跟自己相交的地方，一上一下轮着来，绳才像真的绕过去
function crossings(points) {
  const hits = [];
  const n = points.length;
  for (let i = 0; i < n - 1; i++) {
    const [ax, ay] = points[i];
    const [bx, by] = points[i + 1];
    for (let j = i + 3; j < n - 1; j++) {
      const [cx, cy] = points[j];
      if (Math.abs(cx - ax) > 40 || Math.abs(cy - ay) > 40) continue;
      const [dx, dy] = points[j + 1];
      const den = (bx - ax) * (dy - cy) - (by - ay) * (dx - cx);
      if (!den) continue;
      const s = ((cx - ax) * (dy - cy) - (cy - ay) * (dx - cx)) / den;
      const u = ((cx - ax) * (by - ay) - (cy - ay) * (bx - ax)) / den;
      if (s >= 0 && s < 1 && u >= 0 && u < 1) hits.push([i, j]);
    }
  }
  const visits = hits.flatMap(([i, j], k) => [[i, k], [j, k]]).sort((a, b) => a[0] - b[0]);
  const over = new Array(hits.length);
  visits.forEach(([at, k], turn) => {
    if (turn % 2 === 0) over[k] = at;
  });
  return hits.map(([, j], k) => ({ after: j, over: over[k] ?? hits[k][0] }));
}

function fit(canvas) {
  const ratio = Math.min(2, devicePixelRatio || 1);
  const w = canvas.clientWidth;
  const h = canvas.clientHeight;
  canvas.width = Math.round(w * ratio);
  canvas.height = Math.round(h * ratio);
  return ratio;
}

// —— 一根绳写成 longe ——
// 一个反手结：x = t³−3t，y = t⁴−4t²。接在绳子上，两头朝上
const knot = (x, y, k, flip = 1) => {
  const out = [];
  for (let i = 0; i <= 26; i++) {
    const t = -2.04 + (4.08 * i) / 26;
    out.push([x + flip * (t ** 3 - 3 * t) * k, y - (t ** 4 - 4 * t * t) * k * 0.8 - 0.8 * k]);
  }
  return out;
};
const WORD = [
  [-30, -6], [22, -42], [70, -120], [92, -196], [78, -240], [50, -238], [34, -190], [36, -104], [54, -24], [92, 0],
  [130, -18], [158, -62], [196, -98], [176, -100], [142, -72], [136, -28], [166, 0], [204, -14], [222, -56], [210, -92], [196, -98],
  [226, -76], [262, -84], [288, -98], [300, -62], [302, -6], [310, -44], [336, -88], [368, -96], [386, -62], [390, -20], [414, 0],
  [446, -22], [472, -62], [506, -84], [531, -99], [516, -112], [486, -102], [461, -70], [457, -26], [486, 0], [524, -20], [545, -72], [553, -100],
  [552, -30], [548, 54], [522, 112], [484, 108], [488, 60], [540, 14], [600, -22],
  [646, -54], [664, -86], [642, -106], [614, -84], [608, -38], [634, -2], [678, 0], [722, -22],
];
const TAGS = ['报价写含税价', '审合同', '周报'];
function layout(tall) {
  if (tall) {
    // 窄屏：写完字，绳子折回来，结打在字的下面
    const ks = [[560, 214], [360, 222], [150, 214]];
    return {
      view: [-58, -290, 860, 890],
      tags: ks,
      points: [[-600, 24], [-300, 20], [-120, 12], [-70, 6], ...WORD, [764, -30], [790, 20], [776, 96], [716, 160], [640, 186], ...ks.flatMap(([x, y]) => [...knot(x, y, 17, -1)]), [70, 190], [-20, 206], [-140, 196], [-600, 204]],
    };
  }
  const ks = [[846, -44], [988, -34], [1130, -44]];
  return {
    view: [-60, -290, 1300, 520],
    tags: ks,
    points: [[-2400, 40], [-1200, 26], [-500, 30], [-160, 14], [-90, 8], ...WORD, [768, -46], ...ks.flatMap(([x, y]) => knot(x, y, 15)), [1196, -64], [1270, -76], [1420, -58], [1800, -72], [2800, -60]],
  };
}
export function name(canvas) {
  const c = canvas.getContext('2d');
  let line = [];
  let over = [];
  let plan;
  let k = 1;
  let w = 10;
  let shown = -1;
  let ratio = 1;
  let head = 0;
  let at;
  function lay() {
    ratio = fit(canvas);
    plan = layout(canvas.clientWidth < 760);
    k = Math.min(canvas.clientWidth / plan.view[2], canvas.clientHeight / plan.view[3]);
    w = 17 * k;
    const left = (canvas.clientWidth - plan.view[2] * k) / 2 - plan.view[0] * k;
    at = ([x, y]) => [left + x * k, (y - plan.view[1]) * k];
    line = resample(curve(plan.points.map(at), 16), Math.max(1.2, w * 0.12));
    // 从露在屏幕里的那一点写起
    head = Math.max(0, line.findIndex(([x]) => x > -w) - 1);
    over = crossings(line);
    shown = -1;
    tell();
  }
  function draw(f) {
    const n = Math.round(head + (line.length - head) * f);
    if (n === shown) return;
    shown = n;
    c.setTransform(ratio, 0, 0, ratio, 0, 0);
    c.clearRect(0, 0, canvas.width, canvas.height);
    if (n < 3) return;
    const now = line.slice(0, n);
    c.save();
    c.shadowColor = 'rgb(0 0 0 / .75)';
    c.shadowBlur = 16 * k * ratio;
    c.shadowOffsetY = 12 * k * ratio;
    c.beginPath();
    now.forEach(([x, y], i) => (i ? c.lineTo(x, y) : c.moveTo(x, y)));
    c.lineWidth = w * 0.9;
    c.lineJoin = 'round';
    c.strokeStyle = '#4a120b';
    c.stroke();
    c.restore();
    // 签挂在结上，绳子走到哪儿挂到哪儿
    plan.tags.forEach((spot, i) => {
      const [x, y] = at(spot);
      const near = line.findIndex(([px, py]) => Math.hypot(px - x, py - y - 4 * k) < w * 1.4);
      const a = clamp((n - near) / 60 - 0.6);
      if (near < 0 || a <= 0) return;
      tag(TAGS[i], x, y + 34 * k, a, i);
    });
    twist(c, now, w);
    // 压在上面的那一段再描一遍，只描交叉口那一小圈
    const reach = Math.round((w * 2.6) / (Math.hypot(line[1][0] - line[0][0], line[1][1] - line[0][1]) || 1));
    for (const o of over) {
      if (o.after >= n) continue;
      const from = Math.max(0, o.over - reach);
      const part = line.slice(from, Math.min(n, o.over + reach));
      c.save();
      c.beginPath();
      c.arc(...line[o.over], w * 0.98, 0, 7);
      c.clip();
      c.beginPath();
      part.forEach(([x, y], i) => (i ? c.lineTo(x, y) : c.moveTo(x, y)));
      c.lineCap = 'butt';
      c.lineWidth = w * 1.3;
      c.strokeStyle = 'rgb(28 10 6 / .8)';
      c.stroke();
      twist(c, part, w, from);
      c.restore();
    }
  }
  function tag(word, x, y, a, i) {
    const s = clamp(k, 0.52, 1.1) * (canvas.clientWidth < 760 ? 1.5 : 1);
    const size = 21 * s;
    const h = word.length * size * 1.18 + size * 1.5;
    const width = size * 1.85;
    c.save();
    c.translate(x, y);
    c.rotate([0.03, -0.035, 0.05][i] + (1 - a) * 0.5);
    c.globalAlpha = a;
    c.strokeStyle = '#8f2417';
    c.lineWidth = 1.6 * s;
    c.beginPath();
    c.moveTo(0, -18 * k);
    c.lineTo(0, size * 0.5);
    c.stroke();
    c.shadowColor = 'rgb(0 0 0 / .6)';
    c.shadowBlur = 14 * ratio;
    c.shadowOffsetY = 8 * ratio;
    c.fillStyle = '#f5eedf';
    c.fillRect(-width / 2, 0, width, h);
    c.shadowColor = 'transparent';
    c.fillStyle = '#a8321f';
    c.fillRect(-width / 2, 0, width, 3.5 * s);
    c.beginPath();
    c.arc(0, size * 0.52, size * 0.14, 0, 7);
    c.fillStyle = '#140d0b';
    c.fill();
    c.fillStyle = '#26241f';
    c.font = `400 ${size}px Zhuque,"Songti SC",STSong,serif`;
    c.textAlign = 'center';
    c.textBaseline = 'middle';
    Array.from(word).forEach((ch, j) => c.fillText(ch, 0, size * 1.45 + j * size * 1.18));
    c.restore();
  }
  // 从画布露头开始写，画布走到屏幕上半截时写完
  function tell() {
    if (still) return draw(1);
    const b = canvas.getBoundingClientRect();
    draw(clamp((innerHeight * 0.9 - b.top) / (innerHeight * 0.45 + b.height * 0.45)));
  }
  let queued = false;
  addEventListener('scroll', () => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => {
      queued = false;
      const b = canvas.getBoundingClientRect();
      if (b.bottom > -100 && b.top < innerHeight + 100) tell();
    });
  }, { passive: true });
  new ResizeObserver(lay).observe(canvas);
  document.fonts.load('20px Zhuque', TAGS.join('')).then(lay, () => {});
}
