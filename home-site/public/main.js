// 首屏：一张犀皮漆的台面。字先浮出来，花一朵朵开；往下滚，镜头拉远，看见它是一张工作台。
import { Lacquer, height } from './lacquer.js';
import { aim, clamp, mix, out, pacer, plan, scene } from './stage.js';
import { title } from './title.js';
import { memory } from './page.js';

const $ = (id) => document.getElementById(id);
const still = document.documentElement.classList.contains('still');
const top = $('top');
const pin = $('pin');
const canvas = $('scene');
const age = $('age');
const YEAR = 7; // 开场几秒走完一年

// 干成的事，一件一朵
const DONE = ['第三章写完了', '老周的报价', '审完合同', '下学期课表', '年会场地', '周报', '一月的账', '第二课', '搬家清单', '面试题', '退税材料', '外婆菜谱', '验收单', '旅行路线', '发言稿', '投标书'];

let lac = null;
let layout = null;
let ratio = 1;
let scale = 1;
let clock = 0;
let grown = still ? 1 : 0; // 这一年走到哪儿
let playing = !still;
let goal = null;
let seen = true;
let last = 0;
let touched = 0;
let skip = false;
let pointer = null;
const press = [0, 0, 0.34, 0];
const look = [0, 0];
let mine = (memory.get('flowers') ?? []).filter?.((f) => Array.isArray(f) && f.length === 5 && f.every(Number.isFinite)).map((f) => ({ x: f[0], y: f[1], h: f[2], turn: f[3], say: f[4], born: -9 })) ?? [];
const before = mine.length;
let said = mine.length;

// —— 台面多大、字放哪、花开在哪，看窗口的长宽 ——
function arrange() {
  const aspect = canvas.clientWidth / canvas.clientHeight;
  if (layout && Math.abs(layout.aspect - aspect) < 0.01) return;
  layout = plan(aspect, DONE.length);
}

function size() {
  const w = canvas.clientWidth;
  const h = canvas.clientHeight;
  if (!w || !h) return;
  arrange();
  ratio = Math.min(devicePixelRatio || 1, 2, Math.sqrt(4.2e6 / (w * h))) * scale;
  canvas.width = Math.round(w * ratio);
  canvas.height = Math.round(h * ratio);
  if (still) paint();
}

const pace = pacer((k) => {
  scale = k;
  size();
});
const scrolled = () => (still ? 0 : clamp(-top.getBoundingClientRect().top / Math.max(1, top.offsetHeight - innerHeight)));
let shot = null;
// 屏幕上的一点落在台面哪儿；反过来，台面上的一点在屏幕哪儿
function toPlane(x, y) {
  const { cam, shift } = shot;
  const a = [(x * 2 - 1) * layout.aspect - shift[0], 1 - y * 2 - shift[1]];
  const b = cam.basis;
  const d = [0, 1, 2].map((i) => b[i] * a[0] / cam.lens + b[3 + i] * a[1] / cam.lens + b[6 + i]);
  const t = -cam.eye[1] / d[1];
  return t > 0 ? [cam.eye[0] + d[0] * t, -(cam.eye[2] + d[2] * t)] : null;
}
function toScreen(x, y) {
  const { cam, shift } = shot;
  const v = [x - cam.eye[0], -cam.eye[1], -y - cam.eye[2]];
  const b = cam.basis;
  const [r, u, f] = [0, 3, 6].map((o) => b[o] * v[0] + b[o + 1] * v[1] + b[o + 2] * v[2]);
  return [((r / f * cam.lens + shift[0]) / layout.aspect + 1) / 2, (1 - (u / f * cam.lens + shift[1])) / 2];
}

const state = () => scene(layout, grown, clock, mine);

// —— 花开的时候，旁边浮出那件事 ——
const notes = new Map();
function note(key, f, text) {
  const s = document.createElement('span');
  s.textContent = text;
  $('says').append(s);
  notes.set(key, { s, f, from: clock });
  if (notes.size > 3) drop(notes.keys().next().value);
}
function drop(key) {
  notes.get(key)?.s.remove();
  notes.delete(key);
}
let passed = 0;
function overlay(q) {
  const w = canvas.clientWidth;
  const h = canvas.clientHeight;
  if (!still) for (const f of layout.flowers) if (f.say >= 0 && f.at > passed && f.at <= grown && grown - passed < 0.2) note(f, f, DONE[f.say]);
  passed = grown;
  for (const [key, { s, f, from }] of notes) {
    const t = clock - from;
    if (t > 2.1) {
      drop(key);
      continue;
    }
    const [x, y] = toScreen(f.x, f.y);
    s.style.opacity = clamp(t / 0.25) * clamp((2.1 - t) / 0.6);
    s.style.transform = `translate(${clamp(x * w, 70, w - 70)}px,${y * h - 16 - out(clamp(t / 0.8)) * 14}px) translate(-50%,-100%)`;
  }
  $('says').style.opacity = clamp(1 - q * 5);
  pin.classList.toggle('far', q > 0.2);
  pin.classList.toggle('told', q > 0.45);
  if (goal === null && document.activeElement !== age) age.value = grown * 1000;
  age.style.setProperty('--at', grown);
}

function paint() {
  if (!lac) return;
  const q = scrolled();
  shot = aim(layout, q, look);
  const s = state();
  lac.draw({ ...s, ...shot, room: shot.k, glow: mix(1, 1.08, shot.k), press, light: [-0.16 + look[0] * 0.1 + Math.sin(clock * 0.13) * 0.1, look[1] * 0.1] });
  overlay(q);
}

function frame(now) {
  requestAnimationFrame(frame);
  if (!lac || !seen) {
    last = 0;
    return;
  }
  // 放完以后很久没人碰：隔一帧画一次，省电
  const busy = playing || goal !== null || now - touched < 5000;
  if (!busy && (skip = !skip)) return;
  const dt = last ? Math.min(now - last, 100) / 1000 : 0.016;
  if (last && busy) pace(now - last);
  last = now;
  clock += dt;
  if (playing) {
    grown = clamp(grown + dt / YEAR);
    if (grown > 0.16) top.classList.add('said');
    if (grown === 1) playing = false;
  } else if (goal !== null) {
    const step = Math.sign(goal - grown) * dt / (goal ? YEAR * 0.7 : 1.3);
    grown = Math.abs(goal - grown) <= Math.abs(step) ? goal : grown + step;
    if (grown === goal) goal = null;
  }
  const ease = (k) => 1 - Math.exp(-dt * k);
  const to = pointer ?? [0.5, 0.5];
  look[0] += ((to[0] - 0.5) * 2 - look[0]) * ease(3);
  look[1] += ((0.5 - to[1]) * 2 - look[1]) * ease(3);
  const p = pointer && shot && toPlane(...pointer);
  if (p && press[3] < 0.05) [press[0], press[1]] = p;
  if (p) {
    press[0] += (p[0] - press[0]) * ease(7);
    press[1] += (p[1] - press[1]) * ease(7);
  }
  press[3] += ((p ? 4.2 : 0) - press[3]) * ease(p ? 5 : 2.5);
  paint();
}

// —— 点一下，开一朵 ——
function plant(x, y) {
  const p = toPlane(x, y);
  if (!p || Math.abs(p[0]) > layout.half[0] || Math.abs(p[1]) > layout.half[2]) return;
  const from = Math.max(0, height(p, state()) - 1);
  const f = { x: p[0], y: p[1], from, h: from + 13 + (said % 3) * 2, turn: (said * 2.4) % 6.28, say: said % DONE.length, born: clock };
  mine.push(f);
  mine = mine.slice(-14);
  said++;
  memory.set('flowers', mine.map((m) => [m.x, m.y, m.h, m.turn, m.say].map((v) => +v.toFixed(3))));
  note(f, f, DONE[f.say]);
  tally();
  if (still) {
    f.born = -9;
    paint();
  }
}
function tally() {
  $('mine').textContent = mine.length ? (before && mine.length === before ? `上回开的 ${mine.length} 朵还在` : `开了 ${mine.length} 朵`) : '点一下，开一朵';
  $('wipe').hidden = !mine.length;
}
$('wipe').addEventListener('click', () => {
  mine = [];
  memory.set('flowers', null);
  tally();
  if (still) paint();
});

const spot = (e) => {
  const r = canvas.getBoundingClientRect();
  return [(e.clientX - r.left) / r.width, (e.clientY - r.top) / r.height];
};
pin.addEventListener('pointermove', (e) => {
  touched = performance.now();
  if (e.pointerType === 'mouse') pointer = spot(e);
}, { passive: true });
pin.addEventListener('pointerleave', () => (pointer = null));
pin.addEventListener('click', (e) => {
  if (!lac || e.target.closest('a,button,input,label')) return;
  touched = performance.now();
  if (playing) {
    playing = false;
    grown = Math.max(grown, 0.9);
    goal = 1;
    top.classList.add('said');
  }
  plant(...spot(e));
});
age.addEventListener('input', () => {
  touched = performance.now();
  playing = false;
  goal = null;
  grown = age.value / 1000;
  if (still) paint();
});
for (const [id, to] of [['fresh', 0], ['worn', 1]]) {
  $(id).addEventListener('click', () => {
    touched = performance.now();
    playing = false;
    if (still) {
      grown = to;
      age.value = to * 1000;
      paint();
    } else goal = to;
  });
}
addEventListener('scroll', () => (touched = performance.now()), { passive: true });
new IntersectionObserver(([e]) => (seen = e.isIntersecting)).observe(pin);
new ResizeObserver(size).observe(canvas);

function start() {
  try {
    lac = new Lacquer(canvas);
    lac.write(title(320), 320);
    size();
  } catch (e) {
    console.warn('首屏改用静态图：', e?.message ?? e);
    lac = null;
    top.classList.add('flat', 'said');
    canvas.replaceWith(canvas.cloneNode()); // 换一块没用过的，底下垫的图才露得出来
    return;
  }
  if (still) paint();
}
canvas.addEventListener('webglcontextlost', (e) => {
  e.preventDefault();
  lac = null;
});
canvas.addEventListener('webglcontextrestored', start);

// 从别处回来，或者刷新时停在下面：不重放开场
if (scrollY > innerHeight * 0.4) {
  playing = false;
  grown = 1;
}
if (still) top.classList.add('said');
tally();
start();
requestAnimationFrame(frame);
