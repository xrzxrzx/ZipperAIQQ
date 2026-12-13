/**
 * 崩溃自愈的退避曲线（BUG-11）。
 *
 * 为什么单独一个文件：`browser.ts` 会 import `playwright` 与 `./site.js`（真浏览器模块），
 * 在 `node --test`（Node 类型剥离、不把 `.js` 解析成 `.ts`）下根本 import 不进来 ——
 * 曲线留在那儿就等于没有单测，而这条曲线决定的正是「崩了多久能自己回来」。
 */

/** 重建退避的起点（毫秒）。 */
const REBUILD_INITIAL_DELAY_MS = 5_000;

/** 重建退避的上限（毫秒）：别让一次重建排到几分钟之后。 */
const REBUILD_MAX_DELAY_MS = 60_000;

/**
 * 连续重建失败多少次才放弃（放弃 = 交给调用方决定退出）。
 *
 * 为什么是 5：真机上「profile 被上一只 Chromium 短暂锁住」是最常见的失败原因，
 * 前几次失败往往下一次就成功了；5 次（合计 ≈ 2.5 分钟）还没起来，就不是抢锁问题了。
 */
export const MAX_REBUILD_FAILURES = 5;

/**
 * 第 `consecutiveFailures` 次（从 0 计）重建前要等多久。
 *
 * 5s → 10s → 20s → 40s → 60s（封顶）。
 */
export function rebuildDelayMs(consecutiveFailures: number): number {
  // 非数字 / 负数一律按「第一次」算：定时器拿到 NaN 会变成 1ms 疯狂重建，比退避失效更糟
  const level = Number.isFinite(consecutiveFailures) ? Math.max(0, Math.floor(consecutiveFailures)) : 0;
  return Math.min(REBUILD_MAX_DELAY_MS, REBUILD_INITIAL_DELAY_MS * 2 ** level);
}
