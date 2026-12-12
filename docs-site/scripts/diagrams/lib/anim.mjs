// 动效时间线计算（README §7）：波次、延迟、入场总时长、脉冲窗口与循环周期。

export const ENTER_DURATION = 560; // dg-in 动画时长
export const EDGE_DRAW = 480; // 连线绘制时长
export const EDGE_LABEL_DELAY = 420; // 箭头/标签相对连线的延迟
export const EDGE_DELAY = 260; // 连线相对源元素的延迟

const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));

/** 按主轴坐标分波：与当前波首个元素相差 < tolerance 视为同一波。 */
export function assignWaves(positions, tolerance = 24) {
  const count = positions.length;
  const order = positions.map((_, i) => i).sort((a, b) => positions[a] - positions[b] || a - b);
  const wave = new Array(count).fill(0);
  let current = -1;
  let anchor = Number.NEGATIVE_INFINITY;
  for (const i of order) {
    if (current < 0 || positions[i] - anchor >= tolerance) {
      current += 1;
      anchor = positions[i];
    }
    wave[i] = current;
  }
  return { wave, count: current + 1 };
}

/** 波次数 → 波次间隔（ms）。 */
export function waveStep(waveCount) {
  if (waveCount <= 1) return 90;
  return clamp(2400 / waveCount, 90, 180);
}

export function delaysFor(count, positions) {
  const { wave, count: waves } = assignWaves(positions);
  const step = waveStep(waves);
  return { delays: wave.map((w) => round(Math.max(0, w) * step)), waves, step, wave };
}

export function round(ms, unit = 10) {
  return Math.round(ms / unit) * unit;
}

/** 入场总时长 E：所有元素（延迟 + 时长）的最大值。 */
export function introEnd(items) {
  let max = 0;
  for (const item of items) {
    const end = (item.delay ?? 0) + (item.duration ?? ENTER_DURATION);
    if (end > max) max = end;
  }
  return round(max);
}

/** 脉冲循环周期 C。 */
export function pulseCycle(waveCount) {
  return round(clamp(waveCount * 0.55 + 1.2, 3.2, 9) * 1000) / 1000;
}

/**
 * 单条连线的脉冲窗口（秒）：t0 随源波次依次发出，travel 按连线长度。
 * 结束时保证 t0 < t1 < C，首尾留 0.02s 余量，供 keyTimes 严格递增。
 */
export function pulseWindow({ srcWave, waveCount, length, cycle }) {
  const travel = clamp(length / 260, 0.6, 1.6);
  const span = cycle - travel - 0.4;
  const ratio = waveCount <= 1 ? 0 : clamp(srcWave / waveCount, 0, 1);
  const t0 = Math.max(0.02, ratio * Math.max(0, span));
  const t1 = Math.min(cycle - 0.02, t0 + travel);
  const t0ms = Math.round(t0 * 1000);
  const t1ms = Math.max(t0ms + 50, Math.round(t1 * 1000));
  return { t0: t0ms / 1000, t1: t1ms / 1000, travel };
}

/** 归一化 keyTimes：0;t0/C;t1/C;1，保留 3 位小数并保证严格递增。 */
export function keyTimesFor(t0, t1, cycle) {
  const k = [0, t0 / cycle, t1 / cycle, 1].map((v) => Math.round(v * 1000) / 1000);
  if (!(k[1] > k[0] && k[2] > k[1] && k[3] > k[2])) {
    throw new Error(`keyTimes 未严格递增: ${k.join(';')}`);
  }
  return k.map((v) => v.toFixed(3));
}
