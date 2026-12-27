/** 2026-12-26 type=77 空正文；以下 DOM 全为合成夹具，不代表线上已有这些属性。 */
import assert from "node:assert/strict";
import test from "node:test";
import type { Page } from "playwright";
import { resolveShareCard, SITE } from "../dist/site.js";

const CONVERSATION = "0:1:101:202";
const MESSAGE = "7100000000000000001";
const ITEM = "7200000000000000002";
const OTHER = "7300000000000000003";

// 仅模拟只读的 DOM 属性、父链与链接；没有读取正文或点击的接口。
class Fixture {
  readonly ownerDocument = { location: new URL(SITE.chatUrl) };
  readonly links: Fixture[] = [];
  visible = true;
  readonly attrs: Record<string, string>;
  readonly parentElement: Fixture | null;

  constructor(attrs: Record<string, string>, parentElement: Fixture | null = null) {
    this.attrs = attrs;
    this.parentElement = parentElement;
  }

  getAttribute(key: string): string | null { return this.attrs[key] ?? null; }
  getClientRects(): number[] { return this.visible ? [1] : []; }
  querySelectorAll(selector: string): Fixture[] {
    assert.equal(selector, "a[href]");
    return this.links;
  }

  closest(selector: string): Fixture | null {
    for (const [key, value] of Object.entries(this.attrs)) {
      if (selector.includes(`[${key}]`) || selector.includes(`[${key}*="${value}" i]`)) return this;
    }
    return this.parentElement?.closest(selector) ?? null;
  }
}

function bubble(href = `/note/${ITEM}`, conversation = CONVERSATION, id = MESSAGE): Fixture {
  const group = new Fixture({ "data-conversation-id": conversation });
  const message = new Fixture({ "data-message-id": id }, group);
  message.links.push(new Fixture({ href }, message));
  return message;
}

function pageWith(...snapshots: Fixture[][]): Page {
  let index = 0;
  return {
    locator: () => ({
      evaluateAll: async (fn: (nodes: Fixture[], args: unknown) => unknown, args: unknown) =>
        fn(snapshots[Math.min(index++, snapshots.length - 1)] ?? [], args),
    }),
    waitForTimeout: async () => {},
  } as unknown as Page;
}

test("同会话连续分享：只补指定气泡，允许同作品的重复直链与延迟挂载", async () => {
  const target = bubble(`https://www.douyin.com/note/${ITEM}?from=fixture`);
  target.links.push(new Fixture({ href: `/video/${ITEM}` }, target));
  const neighbor = bubble(`/note/${OTHER}`, CONVERSATION, `${MESSAGE}0`);
  assert.equal(await resolveShareCard(pageWith([neighbor], [target, neighbor]), CONVERSATION, MESSAGE), ITEM);
});

test("会话、消息、页面、可见性及唯一性任一不满足均不补", async () => {
  const hidden = bubble();
  hidden.visible = false;
  const outside = bubble();
  outside.ownerDocument.location = new URL(SITE.homeUrl);
  const conflict = bubble();
  conflict.attrs["data-msg-id"] = OTHER;
  for (const nodes of [[], [hidden], [outside], [conflict], [bubble(), bubble()],
    [bubble(undefined, `${CONVERSATION}0`)], [bubble(undefined, CONVERSATION, `${MESSAGE}0`)]]) {
    assert.equal(await resolveShareCard(pageWith(nodes), CONVERSATION, MESSAGE), undefined);
  }
});

test("不取引用、推荐及嵌套消息中的链接；同气泡不同作品拒绝补全", async () => {
  const wrappers: Record<string, string>[] = [
    { class: "quote" }, { "data-e2e": "recommend" }, { "data-message-id": OTHER }, { "data-conversation-id": "other" },
  ];
  for (const attrs of wrappers) {
    const message = bubble();
    message.links[0] = new Fixture({ href: `/note/${ITEM}` }, new Fixture(attrs, message));
    assert.equal(await resolveShareCard(pageWith([message]), CONVERSATION, MESSAGE), undefined);
  }
  const message = bubble();
  message.links.push(new Fixture({ href: `/video/${OTHER}` }, message));
  assert.equal(await resolveShareCard(pageWith([message], [bubble()]), CONVERSATION, MESSAGE), undefined);
});

test("不从跨域、跳转参数、非作品路径或过长编号提取作品", async () => {
  for (const href of [`https://www.douyin.com.example.invalid/note/${ITEM}`, `/user/${ITEM}`,
    `/note/${ITEM}0`, `/redirect?next=/note/${ITEM}`, `/note/${ITEM}/more`, `//example.invalid/video/${ITEM}`]) {
    assert.equal(await resolveShareCard(pageWith([bubble(href)]), CONVERSATION, MESSAGE), undefined);
  }
});

test("页面关闭时不影响原始消息入站", async () => {
  const closed = { locator: () => { throw new Error("closed"); } } as unknown as Page;
  assert.equal(await resolveShareCard(closed, CONVERSATION, MESSAGE), undefined);
});
