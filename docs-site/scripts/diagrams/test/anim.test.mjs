import test from 'node:test';
import assert from 'node:assert/strict';

import {
  assignWaves,
  introEnd,
  keyTimesFor,
  pulseCycle,
  pulseWindow,
  waveStep,
} from '../lib/anim.mjs';

test('按主轴坐标分波：相差 < 24px 同波', () => {
  const { wave, count } = assignWaves([0, 12, 40, 300, 310]);
  assert.equal(count, 3);
  assert.deepEqual(wave, [0, 0, 1, 2, 2]);
});

test('波次间隔 clamp 到 90–180ms', () => {
  assert.equal(waveStep(100), 90);
  assert.equal(waveStep(1), 90);
  assert.equal(waveStep(8), 180);
});

test('入场总时长取「延迟 + 时长」最大值并归整到 10ms', () => {
  assert.equal(introEnd([{ delay: 0, duration: 560 }, { delay: 300, duration: 480 }]), 780);
});

test('脉冲 keyTimes 严格递增、首 0 尾 1', () => {
  const cycle = pulseCycle(6);
  const { t0, t1 } = pulseWindow({ srcWave: 0, waveCount: 6, length: 500, cycle });
  const keys = keyTimesFor(t0, t1, cycle);
  assert.equal(keys.length, 4);
  assert.equal(keys[0], '0.000');
  assert.equal(keys[3], '1.000');
  const nums = keys.map(Number);
  for (let i = 1; i < nums.length; i += 1) {
    assert.ok(nums[i] > nums[i - 1], `keyTimes 未严格递增：${keys.join(';')}`);
  }
});

test('脉冲窗口对所有源波次都严格递增且落在周期内', () => {
  for (const waveCount of [1, 2, 5, 9]) {
    const cycle = pulseCycle(waveCount);
    for (let srcWave = 0; srcWave < waveCount; srcWave += 1) {
      const { t0, t1 } = pulseWindow({ srcWave, waveCount, length: 120, cycle });
      assert.ok(t0 > 0 && t1 > t0 && t1 < cycle, `wave=${srcWave} t0=${t0} t1=${t1} C=${cycle}`);
      const keys = keyTimesFor(t0, t1, cycle).map(Number);
      assert.ok(keys[1] > keys[0] && keys[2] > keys[1] && keys[3] > keys[2]);
    }
  }
});

test('循环周期 clamp 到 3.2–9s', () => {
  assert.equal(pulseCycle(1), 3.2);
  assert.equal(pulseCycle(50), 9);
});
