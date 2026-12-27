/** #14 / #15 合成私信：验证业务日志和入站帧，免浏览器、免网络。 */
import assert from "node:assert/strict";
import { test } from "node:test";
import { InboundListener } from "../dist/inbound.js";
import type { Frame } from "../dist/protocol.js";
import { ConversationRegistry } from "../dist/send-api.js";
import { ConversationNameCache } from "../dist/site.js";

test("私信：同形状告警限频，不吞不同消息，正常图片与分享沿用原帧", () => {
  const frames: Frame[] = [];
  const warnings: string[] = [];
  const listener = new InboundListener({
    log: {
      info: () => undefined, debug: () => undefined, error: () => undefined,
      warn: (message) => warnings.push(message),
    },
    protoPath: "unused.proto",
    emit: (frame) => frames.push(frame),
    names: new ConversationNameCache(),
    conversations: new ConversationRegistry(),
    selfUid: () => "1000000000",
  });
  const send = (messageType: number, content: unknown, serverMessageId: string): void => {
    listener.publishPrivateMessage({
      conversationId: "0:1:1000000000:1234567890", conversationType: 1, sender: "1234567890",
      messageType, serverMessageId, content: JSON.stringify(content),
    });
  };
  send(27, { resource_url: { oid: "SENTINEL" } }, "1");
  send(27, { resource_url: { oid: "OTHER" } }, "2");
  send(77, {}, "3");
  send(77, {}, "3");
  send(77, [], "4");
  const url = "https://p3-sign.douyinpic.com/test.jpg";
  send(27, { url }, "5");
  send(77, { itemId: "7000000000000000001" }, "6");
  assert.equal(warnings.length, 3);
  assert.match(warnings[0] ?? "", /type=27/);
  assert.match(warnings[1] ?? "", /type=77.*empty-object/);
  assert.match(warnings[2] ?? "", /type=77.*array/);
  assert.doesNotMatch(warnings.join(), /SENTINEL|OTHER/);
  assert.equal(frames.length, 6);
  assert.deepEqual(frames[4]?.data?.segments, [{ type: "image", url }]);
  assert.deepEqual(frames[5]?.data?.segments, [{ type: "text", text: "[分享卡片（id=7000000000000000001）]" }]);
});

function listenerFor(frames: Frame[], warnings: string[] = []): InboundListener {
  return new InboundListener({
    log: {
      info: () => undefined, debug: () => undefined, error: () => undefined,
      warn: (message) => warnings.push(message),
    },
    protoPath: "unused.proto",
    emit: (frame) => frames.push(frame),
    names: new ConversationNameCache(),
    conversations: new ConversationRegistry(),
    selfUid: () => "1000000000",
  });
}

test("空正文 77：同帧 ext 精确补全，冲突不猜，不触发 DOM，沿用全局消息幂等", () => {
  const frames: Frame[] = [];
  const warnings: string[] = [];
  const listener = listenerFor(frames, warnings);
  const id = "7000000000000000011";
  let lookups = 0;
  const lookup = async () => { lookups += 1; return "7000000000000000099"; };
  const publish = (serverMessageId: string, ext?: Record<string, string>, content = "", conversationId = "0:1:1000000000:1234567890") =>
    listener.publishPrivateMessage({ conversationId, conversationType: 1, sender: "1234567890", messageType: 77, serverMessageId, content, ext }, undefined, lookup);
  publish("101", { "a:share_item_id": id, "s:title": "SENTINEL" });
  publish("101", { "a:share_item_id": id });
  publish("101", { "a:share_item_id": id }, "", "0:1:1000000000:9876543210");
  publish("103", { "a:share_item_id": id, "a:noteId": "7000000000000000022" });
  publish("104", { "a:share_item_id": id }, JSON.stringify({ title: "已有正文" }));
  assert.equal(frames.length, 3);
  assert.equal(lookups, 0);
  assert.deepEqual(frames[0]?.data?.segments, [{ type: "text", text: `[分享卡片（id=${id}）]` }]);
  assert.deepEqual(frames[1]?.data?.segments, [{ type: "text", text: "[分享卡片]" }]);
  assert.match(warnings.join("\n"), /conflict=true/);
  assert.doesNotMatch(warnings.join("\n"), new RegExp(id));
});

test("空正文 77：DOM 补齐有界并按会话有序投递，失败保留原始消息", async () => {
  const frames: Frame[] = [];
  const listener = listenerFor(frames);
  const pending: ((id: string | undefined) => void)[] = [];
  const lookup = () => new Promise<string | undefined>((resolve) => pending.push(resolve));
  const publish = (serverMessageId: string) => listener.publishPrivateMessage({
    conversationId: "0:1:1000000000:1234567890", conversationType: 1, sender: "1234567890",
    messageType: 77, serverMessageId, content: "",
  }, undefined, lookup);
  publish("201");
  publish("202");
  assert.equal(pending.length, 2);
  pending[1]! ("7000000000000000202");
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(frames.length, 0);
  pending[0]! ("7000000000000000201");
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(frames.length, 2);
  assert.deepEqual(frames.map((frame) => frame.data?.segments), [
    [{ type: "text", text: "[分享卡片（id=7000000000000000201）]" }],
    [{ type: "text", text: "[分享卡片（id=7000000000000000202）]" }],
  ]);
});

test("空正文 77：ext 无号且页面不可读时仍发出占位", async () => {
  const frames: Frame[] = [];
  const listener = listenerFor(frames);
  listener.publishPrivateMessage({
    conversationId: "0:1:1000000000:1234567890", conversationType: 1, sender: "1234567890",
    messageType: 77, serverMessageId: "301", content: "",
  }, undefined, async () => { throw new Error("page sentinel"); });
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(frames.length, 1);
  assert.deepEqual(frames[0]?.data?.segments, [{ type: "text", text: "[分享卡片]" }]);
});
