// 首屏那张台面怎么摆：多大、字放哪、花开在哪、镜头在哪。只算数，不碰页面，封面图也用它。
import { camera } from './lacquer.js';

export const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
export const mix = (a, b, k) => a + (b - a) * k;
export const smooth = (x) => x * x * (3 - 2 * x);
export const out = (x) => 1 - (1 - x) ** 3;

// 画得慢就少画一点像素。少画了也不见快，说明卡的不是显卡，还原回去不再动
export function pacer(apply) {
  const gaps = [];
  let scale = 1;
  let was = 1;
  let tried = 0;
  return (ms) => {
    if (tried < 0 || ms > 400) return;
    gaps.push(ms);
    if (gaps.length < 12) return;
    const mid = gaps.sort((a, b) => a - b)[6];
    gaps.length = 0;
    if (tried && mid > tried * 0.85) {
      tried = -1;
      apply((scale = was));
    } else if (mid > 23 && scale > 0.35) {
      tried = mid;
      was = scale;
      apply((scale = Math.max(0.35, scale * clamp(Math.sqrt(13 / mid), 0.5, 0.85))));
    } else tried = 0;
  };
}

// 看窗口的长宽定摆法
export function plan(aspect, lines) {
  const wide = aspect > 0.95;
  const half = [Math.max(wide ? 2.05 : 1.12, aspect * 1.1 + 0.08), 0.17, 1.14];
  const size = wide ? Math.min(0.74, aspect * 0.42) : Math.min(0.62, aspect * 0.92);
  const chars = [0, 1, 2, 3].map((i) => (wide ? [(i - 1.5) * size * 0.99, 0.05] : [(i % 2 - 0.5) * size, (0.5 - (i >> 1)) * size + 0.08]));
  const keep = wide ? [size * 2.02, size * 0.5] : [size, size * 0.98];
  let s = 20261;
  const rnd = () => (s = (s * 48271) % 2147483647) / 2147483647;
  const flowers = [];
  for (let tries = 0; tries < 900 && flowers.length < (wide ? 13 : 9); tries++) {
    const x = (rnd() * 2 - 1) * half[0] * 0.97;
    const y = (rnd() * 2 - 1) * half[2] * 0.96;
    if (Math.abs(x) < keep[0] && Math.abs(y - (wide ? 0.05 : 0.08)) < keep[1]) continue;
    if (flowers.some((f) => Math.hypot(f.x - x, f.y - y) < (wide ? 0.5 : 0.42))) continue;
    flowers.push({ x, y, h: 13 + rnd() * 8, turn: rnd() * 6.28 });
  }
  // 离正中近的先开
  flowers.sort((a, b) => Math.hypot(a.x / half[0], a.y) - Math.hypot(b.x / half[0], b.y));
  flowers.forEach((f, i) => {
    f.at = 0.2 + 0.56 * (i / flowers.length) ** 0.8;
    f.say = Math.abs(f.x) < aspect * 0.8 && Math.abs(f.y) < 0.8 ? i % lines : -1;
  });
  return { aspect, wide, half, size, chars, flowers };
}

// q 是滚到哪儿了：0 从正上方贴着看，1 退到屋里看整张桌子。look 是跟着指针偏一点
export function aim({ aspect, wide, half }, q, look = [0, 0]) {
  const k = smooth(clamp(q / 0.72));
  const near = 1 / Math.tan(14 * Math.PI / 180);
  const low = smooth(clamp((aspect - 1.8) / 0.35)); // 又宽又矮的窗口：桌子再靠右、再小一点，给字让地方
  const far = wide ? half[0] * 2 / (0.56 * 2 * aspect) * near * mix(1.16, 1.26, low) : half[0] * 2 / (0.63 * 2 * aspect) * near;
  return {
    k,
    cam: camera({
      target: [0, -0.62 * k, 0],
      dist: near * (far / near) ** k,
      el: mix(90, wide ? 25 : 30, k) + look[1] * mix(1.6, 2.4, k),
      az: mix(0, wide ? -24 : -30, k) + look[0] * mix(0, 5, k),
    }),
    shift: [k * (wide ? aspect * mix(0.25, 0.4, low) : 0), k * (wide ? mix(-0.26, -0.14, low) : -0.38)],
  };
}

const DUR = 0.23;
// grown 是这一年走到哪儿，0 到 1；mine 是访客自己开的花
export function scene({ chars, flowers, size: em, half }, grown, clock = 0, mine = []) {
  const lift = (at) => out(clamp((grown - at) / DUR));
  const base = 22 * smooth(clamp((grown - 0.22) / 0.76));
  const bumps = flowers.map((f) => [f.x, f.y, f.h * lift(f.at) - 1.7, f.turn]);
  const late = smooth(clamp((grown - 0.9) / 0.1));
  for (const f of mine) {
    const g = f.born < 0 ? 1 : out(clamp((clock - f.born) / 1.7));
    bumps.push([f.x, f.y, mix(f.from ?? 0, f.h, g) * late - 1.7, f.turn]);
  }
  return {
    bumps,
    base,
    bare: 13,
    coat: 40,
    depth: 46,
    seed: [3, 7, 0],
    phase: clock * 0.035,
    chars: chars.map(([x, y], i) => ({ box: [x, y, em, out(clamp((grown - 0.03 - i * 0.032) / 0.12))], rise: 16 * lift(0.035 + i * 0.032) - 0.6 })),
    half: [half[0], 0.06 + 0.115 * smooth(grown), half[2]],
    coats: 0.03 + 0.23 * smooth(grown),
    leg: 1.12,
  };
}
