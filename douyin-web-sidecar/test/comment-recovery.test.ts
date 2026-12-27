/** #12 / #16：只用假事件和内存中的 DOM 替身，不启动浏览器。 */
import { test } from "node:test";
import assert from "node:assert/strict";
import type { ElementHandle, Page } from "playwright";
import {
  CommentFailure, CommentRequest, commentDeadline, commentRoute, runCommentRequest,
} from "../dist/comment-recovery.js";
import { clickReplyByCommentId, isBoundCommentInput, openCommentPanel, submitComment } from "../dist/site.js";

test("按钮只接受唯一当前评论标识，拒绝子串、重复和嵌套按钮", async () => {
  let clicks = 0;
  function item(id: string, nested = false) {
    const node: object = {
      getAttribute: (key: string) => key === "data-comment-id" ? id : null,
      querySelectorAll: () => [{
        closest: () => nested ? {} : node, children: [], textContent: "回复",
        getClientRects: () => [{}], click: () => { clicks++; },
      }],
    };
    return node;
  }
  const run = (items: object[]) => clickReplyByCommentId({
    locator: () => ({ evaluateAll: (fn: (nodes: object[], id: string) => boolean, id: string) => fn(items, id) }),
  } as unknown as Page, "11111111");
  assert.equal(await run([item("111111112")]), false);
  assert.equal(await run([item("11111111"), item("11111111")]), false);
  assert.equal(await run([item("11111111", true)]), false);
  assert.equal(await run([item("11111111")]), true);
  assert.equal(clicks, 1);
});

test("最小 5 秒评论预算不会被固定回执预留吃光", () => {
  const before = Date.now();
  const short = commentDeadline(5_000);
  const normal = commentDeadline();
  assert.ok(short - before >= 4_400 && short - before <= 4_600);
  assert.ok(new CommentRequest(short).remaining() > 0);
  assert.ok(normal - before >= 174_000 && normal - before <= 175_100);
});

test("顶层空框、错误绑定、失焦或冲突绑定一律不通过", async () => {
  function input(id: string | null, focus = true, other: string | null = null) {
    const node: object = {
      isConnected: true,
      get ownerDocument() { return { activeElement: focus ? node : {} }; },
      getAttribute: (key: string) => key === "data-reply-id" ? id : null,
      closest: () => null,
      parentElement: { getAttribute: () => other },
    };
    return { evaluate: (fn: (el: object, value: unknown) => boolean, arg: unknown) => fn(node, arg) } as unknown as ElementHandle<Element>;
  }
  for (const handle of [input(null), input("1234"), input("123", false), input("123", true, "999")]) {
    assert.equal(await isBoundCommentInput(handle, "123", true), false);
  }
  assert.equal(await isBoundCommentInput(input("123"), "123", true), true);
});

test("即使输入框已清，随后回读异常仍是 submit 未知，只执行一次提交", async () => {
  const request = new CommentRequest(commentDeadline());
  let actions = 0;
  const page = { keyboard: { press: async () => { actions++; } }, waitForTimeout: async () => {} } as unknown as Page;
  const input = { evaluate: async () => "" } as unknown as ElementHandle;
  await assert.rejects(runCommentRequest(request, browserStub(), async () => {
    request.beginSubmit();
    if (await submitComment(page, input)) throw new Error("Execution context was destroyed");
  }), (error: unknown) => error instanceof CommentFailure && error.code === "submit");
  assert.equal(actions, 1);
});

function browserStub() {
  return {
    generation: 0,
    rebuilds: 0,
    broken: false,
    async waitForRecycle() {},
    isBroken() { return this.broken; },
    async rebuild() { this.rebuilds++; this.generation++; this.broken = false; },
  };
}

test("共享重建未完成时不建页，失败不当成功", async () => {
  const browser = browserStub();
  let resume!: () => void;
  const gate = new Promise<void>((resolve) => { resume = resolve; });
  browser.waitForRecycle = () => gate;
  let opens = 0;
  const run = () => runCommentRequest(new CommentRequest(commentDeadline()), browser, async () => ++opens);
  const pending = run();
  await Promise.resolve();
  assert.equal(opens, 0);
  resume();
  assert.equal(await pending, 1);
  browser.waitForRecycle = async () => { throw new Error("初始化失败"); };
  await assert.rejects(run(), /初始化失败/);
  assert.equal(opens, 1);
});

test("旧代次错误和同页导航只重开页面，真正崩溃最多重建一次", async () => {
  for (const cause of ["old", "navigation", "crash"]) {
    const browser = browserStub();
    let opens = 0;
    await assert.rejects(runCommentRequest(new CommentRequest(commentDeadline()), browser, async () => {
      opens++;
      if (cause === "old") browser.generation++;
      browser.broken = cause !== "navigation";
      throw new Error("Execution context was destroyed");
    }), /destroyed/);
    assert.equal(opens, 2);
    assert.equal(browser.rebuilds, cause === "crash" ? 1 : 0);
  }
});

test("短调用超时退出；同请求只刷新一次，过期不得开始提交", async () => {
  const request = new CommentRequest(commentDeadline());
  assert.equal(request.takeReload(), true);
  assert.equal(request.takeReload(), false);
  const expired = new CommentRequest(Date.now() - 1);
  assert.throws(() => expired.beginSubmit(), /时限/);
  const waiting = new CommentRequest(Date.now() + 15);
  await assert.rejects(waiting.within(() => new Promise<void>(() => {})), /时限/);
});

test("回车后断页或读框抛错，不重放 action 也不补点发送", async () => {
  const browser = browserStub();
  const request = new CommentRequest(commentDeadline());
  let presses = 0;
  const page = {
    keyboard: { press: async () => { presses++; } },
    waitForTimeout: async () => {},
  } as unknown as Page;
  const input = { evaluate: async () => { throw new Error("Execution context was destroyed"); } } as unknown as ElementHandle;
  await assert.rejects(runCommentRequest(request, browser, async () => {
    request.beginSubmit();
    return submitComment(page, input);
  }), (error: unknown) => error instanceof CommentFailure && error.code === "submit" && /不要自动重发/.test(error.message));
  assert.equal(presses, 1);
  assert.equal(browser.rebuilds, 0);
  assert.throws(() => request.beginSubmit(), /不要自动重发/);
});

test("精确核对 video、note、modal，拒绝相同前缀和错误背景作品", () => {
  assert.equal(commentRoute("https://www.douyin.com/video/12", "12"), "video");
  assert.equal(commentRoute("https://www.douyin.com/note/12/", "12"), "note");
  assert.equal(commentRoute("https://www.douyin.com/?modal_id=12", "12"), "modal");
  assert.equal(commentRoute("https://www.douyin.com/video/123", "12"), null);
  assert.equal(commentRoute("https://www.douyin.com/video/12?modal_id=13", "12"), null);
  for (const url of ["https://example.invalid/video/12", "https://www.douyin.com.example.invalid/note/12", "http://www.douyin.com/video/12"]) {
    assert.equal(commentRoute(url, "12"), null);
  }
});

test("video 跳转 note 时短暂销毁执行环境；加载中不算真空态", async () => {
  let route = "about:blank";
  let reads = 0;
  const page = {
    url: () => route,
    goto: async () => { route = "https://www.douyin.com/video/12"; },
    evaluate: async () => {
      reads++;
      if (reads === 1) {
        route = "https://www.douyin.com/note/12";
        throw new Error("Execution context was destroyed");
      }
      if (reads === 2) return [];
      if (reads === 3) return "暂无评论\n加载中";
      return [1];
    },
    getByText: () => ({ first: () => ({ count: async () => 0 }) }),
    viewportSize: () => null,
    mouse: { move: async () => {}, wheel: async () => {} },
    waitForTimeout: async () => {},
  } as unknown as Page;
  assert.equal(await openCommentPanel(page, "12", new CommentRequest(commentDeadline())), 1);
  assert.equal(reads, 4);
  let readingBody = false;
  const empty = { ...page, evaluate: async () => {
    readingBody = !readingBody;
    return readingBody ? [] : "暂无评论";
  } } as unknown as Page;
  assert.equal(await openCommentPanel(empty, "12", new CommentRequest(commentDeadline())), 0);
});
