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
  const url = "https://example.invalid/test.jpg";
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
