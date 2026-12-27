/** BUG-12：替换 Chromium 启动入口，真实走生命周期；不启动浏览器、不联网。 */
import assert from "node:assert/strict";
import { test, type TestContext } from "node:test";
import { chromium, type BrowserContext } from "playwright";
import { DouyinBrowser } from "../dist/browser.js";

const CHAT = "https://example.invalid/chat";

function gate() {
  let release!: () => void;
  const pending = new Promise<void>((resolve) => { release = resolve; });
  return { pending, release };
}

function fixture(t: TestContext, initialUrl = "about:blank") {
  const noop = (): void => {};
  const calls = { launch: 0, close: 0, ready: 0, rebuilt: 0 };
  const stages = {
    launch: async (): Promise<void> => {},
    close: async (): Promise<void> => {},
    ready: async (): Promise<void> => {},
  };
  t.mock.method(chromium, "launchPersistentContext", async () => {
    calls.launch += 1;
    await stages.launch();
    let closed = false;
    let url = initialUrl;
    const page = {
      on: noop,
      isClosed: () => closed,
      url: () => url,
      goto: async (target: string) => {
        assert.notEqual(url, target, "恢复同址标签不应重新导航");
        url = target;
      },
      waitForFunction: async () => {
        calls.ready += 1;
        await stages.ready();
      },
      bringToFront: async () => {},
    };
    return {
      on: noop,
      pages: () => [page],
      close: async () => {
        calls.close += 1;
        await stages.close();
        closed = true;
      },
    } as unknown as BrowserContext;
  });
  const browser = new DouyinBrowser({
    options: {
      profileDir: "unused", headless: true, viewport: { width: 800, height: 600 },
      recycleHours: 0, maxJsHeapMb: 0, userAgent: "test",
    },
    log: { info: noop, warn: noop, error: noop, debug: noop },
    onState: noop,
    onRebuilt: () => { calls.rebuilt += 1; },
  });
  t.after(() => browser.stop());
  return { browser, calls, stages };
}

test("关闭旧页和初始化新页期间共享一轮回收，普通建页也必须等到就绪", async (t) => {
  const { browser, calls, stages } = fixture(t);
  await browser.start();
  const closing = gate();
  const closed = gate();
  const opening = gate();
  const ready = gate();
  stages.close = async () => { closing.release(); await closed.pending; };
  stages.ready = async () => { opening.release(); await ready.pending; };
  const first = browser.recycle("甲", CHAT);
  await closing.pending;
  const second = browser.recycle("乙", CHAT);
  assert.equal(first, second);
  const completed: string[] = [];
  const results = Promise.all([
    first.then(() => completed.push("甲")),
    second.then(() => completed.push("乙")),
    browser.waitForRecycle().then(() => completed.push("等待")),
    browser.ensureChatPage(CHAT).then(() => completed.push("建页")),
  ]);
  assert.equal(calls.launch, 1);
  closed.release();
  await opening.pending;
  assert.equal(browser.recycle("丙", CHAT), first);
  assert.equal(browser.current.page, "recycling");
  assert.equal(browser.generation, 0);
  assert.deepEqual(completed, []);
  // 模拟短请求独自结束等待；其余请求仍应成功。
  assert.equal(await Promise.race([browser.waitForRecycle(), Promise.resolve("超时")]), "超时");
  ready.release();
  await results;
  assert.equal(completed.length, 4);
  assert.equal(browser.current.page, "ok");
  assert.equal(browser.generation, 1);
  assert.deepEqual(calls, { launch: 2, close: 1, ready: 1, rebuilt: 1 });
});

test("关闭失败且旧实例仍活时，先重试关闭再启动，普通启动也不能抢占 profile", async (t) => {
  const { browser, calls, stages } = fixture(t);
  await browser.start();
  const oldPage = browser.page;
  stages.close = async () => { throw new Error("旧实例仍活"); };
  await assert.rejects(browser.recycle("首次", CHAT), /旧实例仍活/);
  await assert.rejects(browser.start(), /尚未确认关闭/);
  await assert.rejects(browser.ensureChatPage(CHAT), /尚未确认关闭/);
  await assert.rejects(browser.recycle("重试", CHAT), /旧实例仍活/);
  assert.equal(oldPage.isClosed(), false);
  assert.equal(calls.launch, 1);
  assert.equal(calls.close, 2);
  stages.close = async () => {};
  stages.launch = async () => { assert.equal(oldPage.isClosed(), true); };
  await browser.recycle("释放后重建", CHAT);
  assert.equal(calls.close, 3);
  assert.equal(calls.launch, 2);
  assert.equal(browser.generation, 1);
});

test("恢复页 URL 已匹配但 DOM 未就绪时拒绝发布新代，下一轮就绪后才通知", async (t) => {
  const { browser, calls, stages } = fixture(t, CHAT);
  stages.ready = async () => { throw new Error("页面就绪超时"); };
  await assert.rejects(browser.recycle("同址恢复", CHAT), /页面就绪超时/);
  assert.equal(browser.current.page, "crashed");
  assert.equal(browser.generation, 0);
  assert.equal(calls.rebuilt, 0);
  assert.equal(calls.ready, 1);
  stages.ready = async () => {};
  await browser.recycle("恢复成功", CHAT);
  assert.equal(browser.generation, 1);
  assert.equal(calls.rebuilt, 1);
  assert.equal(calls.ready, 2);
});

for (const stage of ["close", "launch", "ready"] as const) {
  test(`${stage} 失败同传，清除占位后能重新回收`, async (t) => {
    const { browser, calls, stages } = fixture(t);
    await browser.start();
    const failure = new Error(`模拟失败：${stage}`);
    stages[stage] = async () => { throw failure; };
    const results = await Promise.allSettled([
      browser.recycle("甲", CHAT), browser.recycle("乙", CHAT), browser.waitForRecycle(),
    ]);
    for (const result of results) {
      assert.equal(result.status, "rejected");
      assert.equal(result.reason, failure);
    }
    assert.equal(browser.current.page, "crashed");
    assert.equal(browser.generation, 0);
    assert.equal(browser.isStarted, false);
    stages[stage] = async () => {};
    await browser.recycle("恢复", CHAT);
    assert.equal(browser.generation, 1);
    assert.equal(calls.rebuilt, 1);
  });
}

for (const stage of ["close", "launch", "ready"] as const) {
  test(`${stage} 期间停机，迟到的回收结果不复活浏览器`, async (t) => {
    const { browser, calls, stages } = fixture(t);
    await browser.start();
    const entered = gate();
    const resume = gate();
    stages[stage] = async () => { entered.release(); await resume.pending; };
    const task = browser.recycle("停机测试", CHAT);
    await entered.pending;
    const stopped = browser.stop();
    resume.release();
    await assert.rejects(task, /已停止/);
    await stopped;
    assert.equal(browser.current.page, "closed");
    assert.equal(browser.isStarted, false);
    assert.equal(browser.generation, 0);
    assert.equal(calls.rebuilt, 0);
    assert.equal(calls.launch, calls.close);
    await assert.rejects(browser.waitForRecycle(), /已停止/);
    await assert.rejects(browser.recycle("迟到", CHAT), /已停止/);
    await assert.rejects(browser.start(), /已停止/);
  });
}
