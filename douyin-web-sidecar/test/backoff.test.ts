import { test } from "node:test";
import assert from "node:assert/strict";

import { MAX_REBUILD_FAILURES, rebuildDelayMs } from "../src/backoff.ts";

test("退避曲线 5s 起步、逐次翻倍、60s 封顶", () => {
  assert.equal(rebuildDelayMs(0), 5_000);
  assert.equal(rebuildDelayMs(1), 10_000);
  assert.equal(rebuildDelayMs(2), 20_000);
  assert.equal(rebuildDelayMs(3), 40_000);
  assert.equal(rebuildDelayMs(4), 60_000);
  assert.equal(rebuildDelayMs(9), 60_000);
});

test("非法输入按第一次算，不会退化成 1ms 疯狂重建", () => {
  assert.equal(rebuildDelayMs(Number.NaN), 5_000);
  assert.equal(rebuildDelayMs(Number.POSITIVE_INFINITY), 5_000);
  assert.equal(rebuildDelayMs(-3), 5_000);
  assert.equal(rebuildDelayMs(1.9), 10_000);
});

test("放弃阈值是 5 次（约 2.5 分钟还没起来就不再自愈）", () => {
  assert.equal(MAX_REBUILD_FAILURES, 5);
});
