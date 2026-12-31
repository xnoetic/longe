// 首屏以下：切下来的一块漆、马镫磨出来的花、几张不一样的台面，还有那根绳。
import { Lacquer, camera } from './lacquer.js';
import { word, phrase } from './title.js';
import { name } from './rope.js';
import { clamp, pacer } from './stage.js';

const $ = (id) => document.getElementById(id);
const still = document.documentElement.classList.contains('still');

// 浏览器不让存的时候，页面照常用，只是下次不记得
export const memory = {
  get(key) {
    try {
      return JSON.parse(localStorage.getItem(`longe.${key}`));
    } catch {
      return null;
    }
  },
  set(key, value) {
    try {
      if (value === null) localStorage.removeItem(`longe.${key}`);
      else localStorage.setItem(`longe.${key}`, JSON.stringify(value));
    } catch {}
  },
};
// 快滚到了才开工；画不出来就留个空，不碍着别处
const later = (section, work) => {
  const see = new IntersectionObserver(([e]) => {
    if (!e.isIntersecting) return;
    see.disconnect();
    try {
      work();
    } catch (error) {
      section.classList.add('plainly');
      console.warn(`${section.id} 没画出来：`, error?.message ?? error);
    }
  }, { rootMargin: '100% 0px' });
  see.observe(section);
};
const fit = (canvas, scale) => {
  const k = Math.min(devicePixelRatio || 1, 2) * scale;
  canvas.width = Math.round(canvas.clientWidth * k);
  canvas.height = Math.round(canvas.clientHeight * k);
};
// 看得见的时候每帧画一次，draw 返回 false 就歇着，等 wake
function loop(canvas, draw) {
  let on = false;
  let queued = false;
  let last = 0;
  let scale = 1;
  const pace = pacer((k) => fit(canvas, (scale = k)));
  const step = (now) => {
    queued = false;
    if (!on) return;
    if (last) pace(now - last);
    const dt = last ? Math.min(now - last, 60) / 1000 : 0.016;
    last = now;
    if (draw(dt) === false) last = 0;
    else wake();
  };
  const wake = () => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(step);
  };
  new IntersectionObserver(([e]) => {
    on = e.isIntersecting;
    last = 0;
    if (on) wake();
  }).observe(canvas);
  new ResizeObserver(() => {
    fit(canvas, scale);
    if (on) wake();
    else draw(0); // 还没滚到也先画好，免得露出来的时候是一块黑
  }).observe(canvas);
  canvas.addEventListener('webglcontextlost', () => (on = false));
  return wake;
}
const dice = (s) => () => (s = (s * 48271) % 2147483647) / 2147483647;

// —— 切下来的一块：往下磨，看更早留下的 ——
const KIND = { notes: '笔记', memory: '记忆', skills: '技能', apps: '应用' };
const LOG = [
  ['12 月 28 日', 'apps', '周报', '做三回了，做成应用'],
  ['11 月 19 日', 'memory', '报价写含税价', '往后不用再交代'],
  ['10 月 8 日', 'notes', '合同第七条', '违约金没写上限'],
  ['8 月 27 日', 'skills', '审合同', '改到第四版'],
  ['7 月 2 日', 'apps', '课表', '换教室时自己改过'],
  ['5 月 16 日', 'memory', '给客户写信用全名', '说过一遍，记住了'],
  ['3 月 30 日', 'notes', '庖丁解牛那一段', '第三章用得上'],
  ['2 月 11 日', 'skills', '排课表', '从旧表格学来的'],
  ['1 月 5 日', 'notes', '想写的十个题目', '头一天留下的'],
];
later($('coats'), () => {
  const grind = $('grind');
  let told = -1;
  const tell = (k) => {
    const i = Math.round(k * (LOG.length - 1));
    if (i === told) return;
    told = i;
    const [day, kind, what, why] = LOG[i];
    $('day').textContent = day;
    const b = document.createElement('b');
    b.dataset.kind = kind;
    b.textContent = KIND[kind];
    $('what').replaceChildren(b, what);
    $('why').textContent = why;
    for (const li of document.querySelectorAll('.kinds li')) li.classList.toggle('on', li.dataset.kind === kind);
    grind.setAttribute('aria-valuetext', `${day}，${KIND[kind]}，${what}`);
  };
  tell(0);
  const canvas = $('block');
  const lac = new Lacquer(canvas);
  const half = [1, 0.46, 0.74];
  const rnd = dice(913);
  const bumps = [];
  for (let n = 0; n < 200 && bumps.length < 9; n++) {
    const x = (rnd() * 2 - 1) * half[0];
    const y = (rnd() * 2 - 1) * half[2];
    if (!bumps.some((b) => Math.hypot(b[0] - x, b[1] - y) < 0.44)) bumps.push([x, y, 14 + rnd() * 9, rnd() * 6.28]);
  }
  let cut = 0;
  let turn = 0;
  let to = 0;
  let auto = still ? 0 : 1; // 头一回看见，自己先磨下去一截
  let t = 0;
  const wake = loop(canvas, (dt) => {
    if (auto) {
      t += dt;
      const k = clamp((t - 0.5) / 4);
      grind.value = 430 * (k * k * (3 - 2 * k));
      if (k === 1) auto = 0;
    }
    const goal = grind.value / 1000;
    cut += (goal - cut) * (still ? 1 : 1 - Math.exp(-dt * 9));
    turn += (to - turn) * (1 - Math.exp(-dt * 4));
    tell(goal);
    const wide = canvas.clientWidth / canvas.clientHeight;
    lac.draw({
      cam: camera({ target: [0, -0.5, 0], dist: 6.1 * Math.max(1, 1.24 / wide), el: 27, az: -33 + turn * 24, fov: 26 }),
      half, bumps, cut: cut * 0.74, coat: 34, depth: 46, base: 11, seed: [5.2, 2.6, 0], room: 1, glow: 1.25, light: [-0.5 + turn * 0.3, -1.2],
    });
    return !!auto || Math.abs(goal - cut) > 0.0004 || Math.abs(to - turn) > 0.002;
  });
  grind.addEventListener('input', () => {
    auto = 0;
    tell(grind.value / 1000);
    wake();
  });
  for (const li of document.querySelectorAll('.kinds li')) {
    li.addEventListener('click', () => {
      auto = 0;
      const matches = LOG.map((row, idx) => (row[1] === li.dataset.kind ? idx : -1)).filter((idx) => idx >= 0);
      const next = matches.find((idx) => idx > told) ?? matches[0];
      grind.value = Math.round((next / (LOG.length - 1)) * 1000);
      tell(grind.value / 1000);
      wake();
    });
  }
  canvas.addEventListener('pointermove', (e) => {
    if (e.pointerType !== 'mouse') return;
    const r = canvas.getBoundingClientRect();
    to = ((e.clientX - r.left) / r.width - 0.5) * 2;
    wake();
  }, { passive: true });
  canvas.addEventListener('pointerleave', () => {
    to = 0;
    wake();
  });
});

// —— 马镫来回荡，磨出底下的颜色 ——
later($('tack'), () => {
  const box = $('pad');
  const canvas = box.querySelector('canvas');
  const iron = $('stirrup');
  const lac = new Lacquer(canvas, { order: 'honey 1.5 ink .13 ember .45 red 1.5 gold .1 ink .9 amber .3 red .9 ink .14 honey .25 ink .7 red .8 moss .22 ink 1.1 amber .3 red .7 gold .1 ink .9' });
  let angle = still ? 0.2 : 0.5;
  let speed = 0;
  let miles = still ? 1200 : 160;
  let held = null;
  let drawn = '';
  const wake = loop(canvas, (dt) => {
    const was = angle;
    if (held !== null) {
      speed = (held - angle) * 14;
      angle += speed * dt;
    } else if (!still) {
      // 荡秋千，慢慢地还会自己加一把劲
      speed += (-7.4 * angle - 0.12 * speed + (Math.abs(angle) < 0.12 && Math.abs(speed) < 1.32 ? Math.sign(speed || 1) * 1.6 : 0)) * dt;
      angle = clamp(angle + speed * dt, -0.62, 0.62);
    }
    miles += Math.abs(angle - was) * 30;
    iron.style.transform = `translateX(-50%) rotate(${(-angle * 180) / Math.PI}deg)`;
    const n = Math.round(miles).toLocaleString('en-US');
    if (n !== drawn) $('miles').textContent = drawn = n;
    lac.draw({ flat: 2, zoom: 0.92, wear: 21 * (1 - Math.exp(-miles / 420)), seed: [3, 7, 0], glow: 1.05, shade: 0.95, light: [-0.25 + angle * 0.12, 0] });
    return !still || held !== null;
  });
  const point = (e) => {
    const r = canvas.getBoundingClientRect();
    const x = ((e.clientX - r.left) / r.width - 0.5) * 2;
    const y = ((e.clientY - r.top) / r.height) * 2 - 0.31;
    return clamp(Math.atan2(x, Math.max(0.3, y)), -0.62, 0.62);
  };
  box.addEventListener('pointerdown', (e) => {
    if (e.button) return;
    held = point(e);
    box.setPointerCapture(e.pointerId);
    wake();
  });
  box.addEventListener('pointermove', (e) => held !== null && (held = point(e)));
  for (const end of ['pointerup', 'pointercancel']) box.addEventListener(end, () => (held = null));
});

// —— 几张不一样的台面，和你自己的那一张 ——
const TASTE = [
  'honey 1.5 ink .13 amber .9 gold .1 ink .3 honey .5 ink .13 red .35 ink .15 amber 1.3 ink .5 honey .22 ink .13 rust .45 gold .1 ink .8 amber .7 honey .3 ink .16 moss .2 amber .5 ink .13',
  'red 1.8 gold .1 ink .2 gold .08 rust .4 ink .14 amber .26 ink .12 rust .7 ink .5 gold .1 rust .3 red 1.9 ink .14 honey .16 ink .7 red .8 ember .4 ink .13 gold .1 ink .8 red 1.2 ink .14',
  'moss 1.5 gold .1 ink .2 moss .7 ink .14 honey .16 ink .8 moss 1.2 gold .1 red .25 ink .14 moss .45 ink .9 amber .2 moss .9 ink .13 gold .1 rust .3 ink .5 honey .14 moss .6 ink .13',
  'ink 2.1 gold .11 ink .5 red .35 ink .9 gold .1 rust .4 ink 1.7 amber .22 ink .3 gold .09 ink .9 red .6 gold .1 ink 1.2 moss .22 ink .5 gold .1',
];
later($('yours'), () => {
  const bench = document.createElement('canvas');
  const lac = new Lacquer(bench, { keep: true });
  function press(canvas, { taste, seed, chars = [], px }) {
    const rnd = dice(seed + 77);
    for (let i = 0; i < 6; i++) rnd();
    const bumps = [];
    const want = chars.length ? 9 : 13;
    for (let n = 0; n < 400 && bumps.length < want; n++) {
      const a = rnd() * 6.283;
      const r = Math.sqrt(rnd()) * 0.98;
      const [x, y] = [Math.cos(a) * r, Math.sin(a) * r];
      if (chars.length && r < 0.62) continue;
      if (!bumps.some((b) => Math.hypot(b[0] - x, b[1] - y) < 0.4)) bumps.push([x, y, 12 + rnd() * 9, rnd() * 6.28]);
    }
    bench.width = bench.height = px;
    lac.coat(TASTE[taste]);
    lac.draw({ flat: 1, zoom: 0.84, bumps, chars, coat: 27, base: 12, seed: [rnd() * 40, rnd() * 40, 0], glow: 1.1, shade: 0.62, light: [-0.3, 0] });
    canvas.width = canvas.height = px;
    canvas.getContext('2d').drawImage(bench, 0, 0);
  }
  const sharp = (canvas) => Math.round(clamp(canvas.clientWidth * Math.min(2, devicePixelRatio || 1), 200, 1100));
  const four = [...document.querySelectorAll('#plates canvas')];
  const all = () => four.forEach((c, i) => press(c, { taste: i, seed: [41, 7, 23, 88][i], px: sharp(c) }));

  const sign = $('sign');
  const plate = $('plate');
  const kept = memory.get('plate');
  let turn = Number.isInteger(kept?.turn) ? kept.turn : 0;
  sign.value = typeof kept?.word === 'string' ? kept.word.slice(0, 12) : '';
  let carved = null;
  let made = [];
  function carve(text) {
    if (carved === text) return;
    carved = text;
    const letters = [...new Intl.Segmenter('zh', { granularity: 'grapheme' }).segment(text)].map((s) => s.segment);
    // 汉字一个一个刻；拼音、英文整个刻成一行
    if (/^[\p{Script=Han}]+$/u.test(text)) {
      const list = letters.slice(0, 4);
      const n = list.length;
      const px = [560, 420, 360, 360][n - 1];
      lac.write(list.map((ch) => word(ch, px)), px);
      const em = [1.24, 0.8, 0.62, 0.66][n - 1];
      const at = [[[0, 0]], [[0, 0.4], [0, -0.4]], [[0, 0.56], [0, 0], [0, -0.56]], [[0.33, 0.33], [0.33, -0.33], [-0.33, 0.33], [-0.33, -0.33]]][n - 1];
      made = at.map((p) => ({ box: [...p, em, 1], rise: 17 }));
    } else {
      lac.write([phrase(text.slice(0, 12), 640)], 640);
      made = [{ box: [0, 0, 1.3, 1], rise: 17 }];
    }
  }
  const hash = (s) => [...s].reduce((h, c) => (Math.imul(h, 31) + c.codePointAt(0)) >>> 0, 7);
  function mine(px = sharp(plate), canvas = plate) {
    const text = sign.value.trim() || '你';
    carve(text);
    const h = hash(text) + turn * 1009;
    press(canvas, { taste: (hash(text) + turn) % 4, seed: h % 99991, chars: made, px });
  }
  const keep = () => memory.set('plate', sign.value.trim() || turn ? { word: sign.value.trim(), turn } : null);
  let typing = false;
  sign.addEventListener('compositionstart', () => (typing = true));
  sign.addEventListener('compositionend', () => {
    typing = false;
    mine();
    keep();
  });
  sign.addEventListener('input', () => {
    if (typing) return;
    mine();
    keep();
  });
  $('again').addEventListener('click', () => {
    turn++;
    mine();
    keep();
    if (!still) plate.animate([{ transform: 'rotate(-14deg) scale(.97)' }, { transform: 'none' }], { duration: 700, easing: 'cubic-bezier(.2,.9,.2,1)' });
  });
  $('save').addEventListener('click', () => {
    const card = document.createElement('canvas');
    mine(1080, card);
    const g = card.getContext('2d');
    g.fillStyle = '#a89a87';
    g.font = '500 26px -apple-system, "PingFang SC", sans-serif';
    g.textAlign = 'center';
    g.fillText('longe.io', 540, 1058);
    card.toBlob((blob) => {
      const a = document.createElement('a');
      a.href = URL.createObjectURL(blob);
      a.download = `${sign.value.trim() || '台面'}-longe.png`;
      a.click();
      setTimeout(() => URL.revokeObjectURL(a.href), 5000);
    }, 'image/png');
    mine();
  });
  all();
  mine();
  let width = innerWidth;
  addEventListener('resize', () => {
    if (innerWidth === width) return;
    width = innerWidth;
    clearTimeout(later.wait);
    later.wait = setTimeout(() => {
      all();
      mine();
    }, 250);
  });
});

later($('name'), () => name($('rope')));
