/**
 * 互动通知（`service=20003` → `comment.notice` 帧）：BUG-07。
 *
 * 为什么这些用例值得写：`20003` 的帧一直在到达，但以前的处理是
 * `stats.interactions += 1; log.debug(); return;` —— **「有人在评论区 @ 了机器人」
 * 从来没进过服务端**。上面这条链断了不会有任何报错，只会表现成"没响应"，最难查。
 *
 * 夹具来自真机抓包（`docs/06-调研/抖音网页版底座实测.md` §5.3.2 的两条样本，
 * 2026-11 记录）：字段名与 `notice_type` 取值照抄，只把昵称 / id 换成占位值。
 */

import assert from "node:assert/strict";
import { test } from "node:test";

// 走 `dist/`：`src/inbound.ts` 有相对导入，Node 的类型剥离解析不了 `./protocol.js` 这种写法；
// 而 `dist/` 是 `npm test` 先编译出来的产物（与 `media.test.ts` / `send-api.test.ts` 同一条路）。
import type { BrowserLogger } from "../dist/browser.js";
import { InboundListener } from "../dist/inbound.js";
import {
  COMMENT_NOTICE_FRAME_TYPE,
  parseInteractionNotice,
  toCommentNoticeFrame,
  type Frame,
} from "../dist/protocol.js";
import { ConversationRegistry } from "../dist/send-api.js";
import { ConversationNameCache } from "../dist/site.js";

/** 「在评论中提到了你」的原始 payload（notice_type=45）。 */
const MENTION_RAW = JSON.stringify({
  notice_id_str: "7500000000000000001",
  title: "小红",
  title_en: "",
  from_uid: "1234567890123456",
  from_sec_uid: "MS4wLjABAAAAtest",
  content: "<b>提到了你：</b>@机器人 测试",
  content_en: "",
  open_url: "sslocal://notification?label=comment_at&item_id=7400000000000000001",
  comment_id: "7300000000000000001",
  item_id: "7400000000000000001",
  notice_type: 45,
  push_type: 7,
  inapp_push_type: 4,
  available_in_activity: false,
});

/** 「评论了你」的原始 payload（notice_type=31）。 */
const COMMENT_RAW = JSON.stringify({
  notice_id_str: "7500000000000000002",
  title: "小红",
  from_uid: "1234567890123456",
  content: "<b>评论了你：</b>测试",
  comment_id: "7300000000000000002",
  item_id: "7400000000000000002",
  notice_type: 31,
  push_type: 5,
  inapp_push_type: 2,
});

// ─────────────────────────── 解析 ───────────────────────────

test("parseInteractionNotice：notice_type=45 → kind=at，正文里的 <b> 被剥掉", () => {
  const notice = parseInteractionNotice(MENTION_RAW);

  assert.ok(notice);
  assert.equal(notice.kind, "at");
  assert.equal(notice.commentId, "7300000000000000001");
  assert.equal(notice.itemId, "7400000000000000001");
  assert.equal(notice.fromUid, "1234567890123456");
  assert.equal(notice.title, "小红");

  // `<b>提到了你：</b>@机器人 测试` → 纯文本（标签不能进库、也不能进上下文）
  assert.equal(notice.text, "提到了你：@机器人 测试");
  assert.equal(notice.noticeId, "7500000000000000001");
});

test("parseInteractionNotice：notice_type=31 → kind=comment", () => {
  const notice = parseInteractionNotice(COMMENT_RAW);

  assert.ok(notice);
  assert.equal(notice.kind, "comment");
  assert.equal(notice.text, "评论了你：测试");
});

test("parseInteractionNotice：不认识的 notice_type 仍产帧，kind=other", () => {
  const notice = parseInteractionNotice({
    notice_type: 99,
    comment_id: "c-1",
    item_id: "i-1",
    content: "别的互动",
  });

  assert.ok(notice);
  assert.equal(notice.kind, "other");
});

test("parseInteractionNotice：notice_type 是字符串也能认（平台偶发数字串）", () => {
  const notice = parseInteractionNotice({ notice_type: "45", comment_id: "c-1", item_id: "i-1" });

  assert.ok(notice);
  assert.equal(notice.kind, "at");
});

test("parseInteractionNotice：缺 comment_id → null", () => {
  assert.equal(
    parseInteractionNotice({ notice_type: 45, item_id: "i-1", content: "提到了你" }),
    null,
  );
});

test("parseInteractionNotice：缺 item_id → null", () => {
  assert.equal(
    parseInteractionNotice({ notice_type: 45, comment_id: "c-1", content: "提到了你" }),
    null,
  );
});

test("parseInteractionNotice：畸形 JSON / 非对象 → null", () => {
  assert.equal(parseInteractionNotice("{这不是 JSON"), null);
  assert.equal(parseInteractionNotice("[]"), null);
  assert.equal(parseInteractionNotice(null), null);
});

test("parseInteractionNotice：from_uid 是自己时**仍然产帧**（是不是自己交给上层判）", () => {
  // sidecar 不知道服务端认的「自己」是谁（web 探测值可能与 IM uid 不一致），
  // 在这里过滤等于用错的 id 去猜 —— 所以一律递上去，由服务端按 selfId 判（NoticeSelfPolicy）。
  const notice = parseInteractionNotice({
    notice_type: 45,
    comment_id: "c-1",
    item_id: "i-1",
    from_uid: "1234567890123456",
    content: "提到了你",
  });

  assert.ok(notice);
  assert.equal(notice.fromUid, "1234567890123456");
});

// ─────────────────────────── 帧形状 ───────────────────────────

test("toCommentNoticeFrame：帧类型与字段名是服务端契约（改这里就等于改协议）", () => {
  const notice = parseInteractionNotice(MENTION_RAW);
  assert.ok(notice);

  const frame = toCommentNoticeFrame(notice);

  assert.equal(frame.type, COMMENT_NOTICE_FRAME_TYPE);
  assert.equal(frame.type, "comment.notice");

  const data = frame.data ?? {};
  assert.equal(data.kind, "at");
  assert.equal(data.commentId, "7300000000000000001");
  assert.equal(data.itemId, "7400000000000000001");
  assert.equal(data.fromUid, "1234567890123456");
  assert.equal(data.fromNickname, "小红");
  assert.equal(data.text, "提到了你：@机器人 测试");
  assert.equal(data.noticeId, "7500000000000000001");
});

// ─────────────────────────── 去重 ───────────────────────────

test("去重：同一条通知喂两次 → 第二次不产帧", () => {
  const { listener, frames } = CreateListener();

  const notice = parseInteractionNotice(MENTION_RAW);
  assert.ok(notice);

  assert.equal(listener.publishInteractionNotice(notice), true);
  // 页面重连 / 多次回调会把同一条重推：第二次必须被吃掉
  assert.equal(listener.publishInteractionNotice(notice), false);

  assert.equal(frames.length, 1);
  assert.equal(frames[0]?.type, COMMENT_NOTICE_FRAME_TYPE);
});

test("去重：notice_id 不同 → 两条都产（不能把不同评论吃掉）", () => {
  const { listener, frames } = CreateListener();

  const first = parseInteractionNotice(MENTION_RAW);
  const second = parseInteractionNotice({ ...JSON.parse(COMMENT_RAW), notice_id_str: "7500000000000000003" });
  assert.ok(first);
  assert.ok(second);

  assert.equal(listener.publishInteractionNotice(first), true);
  assert.equal(listener.publishInteractionNotice(second), true);
  assert.equal(frames.length, 2);
});

/** 一个**不碰浏览器也不编 protobuf** 的入站旁听器：只用来喂解析结果。 */
function CreateListener(): { listener: InboundListener; frames: Frame[] } {
  const frames: Frame[] = [];
  const log: BrowserLogger = {
    info: () => undefined,
    warn: () => undefined,
    debug: () => undefined,
    error: () => undefined,
  };

  const listener = new InboundListener({
    log,
    // 用例不触发 load()，路径只是构造参数
    protoPath: "unused.proto",
    emit: (frame) => frames.push(frame),
    names: new ConversationNameCache(),
    conversations: new ConversationRegistry(),
    selfUid: () => null,
  });

  return { listener, frames };
}
