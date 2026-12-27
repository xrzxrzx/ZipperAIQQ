/**
 * `protocol.ts` 的单测（`node --test`，不联网、不开浏览器）。
 *
 * 覆盖「最容易静默出错」的四块：
 *   ① 帧解析（畸形帧不许抛）
 *   ② 文本分段（代理对不许被切断）
 *   ③ 出站计划（降级必须被记下来，空消息必须失败）
 *   ④ 入站归一化（真实抓包的 content JSON；命令型事件必须丢）
 *
 * 夹具里的 `content` 字符串来自 2026-11-18 的真实抓包（`ws-016` 表情 / `ws-018` 文本）。
 */

import assert from "node:assert/strict";
import { test } from "node:test";

import {
  buildOutboundPlan,
  CAPABILITIES,
  chunkText,
  classifyFailure,
  IdLru,
  MESSAGE_TYPE,
  normalizePrivateMessage,
  OutboundError,
  parseFrame,
  parseSessionId,
  resolveThreadId,
  sessionIdFor,
  shareFromExt,
  toInboundFrame,
} from "../src/protocol.ts";

// ─────────────────────────── ① 帧解析 ───────────────────────────

test("parseFrame：正常帧往返", () => {
  const frame = parseFrame('{"type":"outbound","time":123,"data":{"session":"douyin:p1"}}');
  assert.ok(frame);
  assert.equal(frame.type, "outbound");
  assert.equal(frame.time, 123);
  assert.equal(frame.data?.session, "douyin:p1");
});

test("parseFrame：畸形帧一律返回 null，不抛", () => {
  for (const raw of ["", "not json", "[]", "{}", '{"data":{}}', "null"]) {
    assert.equal(parseFrame(raw), null, `应判为畸形：${raw}`);
  }
});

test("parseFrame：data 缺省时给空对象（省掉调用方判空）", () => {
  const frame = parseFrame('{"type":"ping"}');
  assert.ok(frame);
  assert.deepEqual(frame.data, {});
});

// ─────────────────────────── ② 会话与分段 ───────────────────────────

test("会话 ID 往返：私聊 / 群聊", () => {
  assert.equal(sessionIdFor("private", "888"), "douyin:p888");
  assert.equal(sessionIdFor("group", "99"), "douyin:g99");
  assert.deepEqual(parseSessionId("douyin:p888"), { chatType: "private", threadId: "888" });
  assert.deepEqual(parseSessionId("douyin:g99"), { chatType: "group", threadId: "99" });
  assert.equal(parseSessionId("qq:p1"), null);
});

test("chunkText：不切断代理对", () => {
  const emoji = "😀"; // 两个 code unit
  const text = emoji.repeat(4);
  const chunks = chunkText(text, 3);

  for (const chunk of chunks) {
    assert.ok(
      !/[\uD800-\uDBFF]$/.test(chunk) || /[\uDC00-\uDFFF]/.test(chunk),
      `切出了孤立的高代理：${chunk}`,
    );
  }

  assert.equal(chunks.join(""), text);
});

test("chunkText：上限大于长度时原样返回；空串返回空数组", () => {
  assert.deepEqual(chunkText("abc", 10), ["abc"]);
  assert.deepEqual(chunkText("", 10), []);
});

// ─────────────────────────── ③ 出站计划 ───────────────────────────

test("buildOutboundPlan：文本 + 图片 URL + 引用降级", () => {
  const plan = buildOutboundPlan({
    type: "outbound",
    data: {
      session: "douyin:p1234567890",
      requestId: "r1",
      replyTo: "7709523357389440570",
      segments: [
        { type: "text", text: "收到～" },
        { type: "image", url: "https://p3.douyinpic.com/a.jpg" },
      ],
    },
  });

  assert.equal(plan.chatType, "private");
  assert.equal(plan.threadId, "1234567890");
  assert.deepEqual(plan.chunks, ["收到～"]);
  assert.deepEqual(plan.imageUrls, ["https://p3.douyinpic.com/a.jpg"]);
  assert.equal(plan.replyTo, "7709523357389440570");
  assert.deepEqual(plan.degraded, ["reply_to"]);
});

test("buildOutboundPlan：内联 base64 图走 imageData（服务端自己生成的图）", () => {
  const plan = buildOutboundPlan({
    type: "outbound",
    data: {
      session: "douyin:p1",
      segments: [{ type: "image", data: "iVBORw0KGgo=" }],
    },
  });

  assert.deepEqual(plan.imageData, ["iVBORw0KGgo="]);
  assert.deepEqual(plan.imageUrls, []);
  assert.deepEqual(plan.degraded, []);
});

test("buildOutboundPlan：空内容 / 只有引用 → bad_request", () => {
  for (const data of [
    { session: "douyin:p1", segments: [{ type: "reply", messageId: "1" }] },
    { session: "douyin:p1", segments: [] },
  ]) {
    assert.throws(
      () => buildOutboundPlan({ type: "outbound", data }),
      (error: unknown) => error instanceof OutboundError && error.code === "bad_request",
    );
  }
});

test("buildOutboundPlan：缺 session / 非抖音会话 → bad_request", () => {
  assert.throws(
    () => buildOutboundPlan({ type: "outbound", data: { segments: [] } }),
    (error: unknown) => error instanceof OutboundError && error.code === "bad_request",
  );

  assert.throws(
    () => buildOutboundPlan({ type: "outbound", data: { session: "qq:p1", segments: [] } }),
    (error: unknown) => error instanceof OutboundError && error.code === "bad_request",
  );
});

test("buildOutboundPlan：超长文本按上限切多块", () => {
  const plan = buildOutboundPlan(
    { type: "outbound", data: { session: "douyin:p1", segments: [{ type: "text", text: "a".repeat(25) }] } },
    { maxTextLength: 10 },
  );

  assert.deepEqual(plan.chunks.map((chunk) => chunk.length), [10, 10, 5]);
});

// ─────────────────────────── ④ 入站归一化 ───────────────────────────

const TEXT_CONTENT =
  '{"type":0,"instruction_type":0,"item_type_local":-1,"text":"舅舅家","createdAt":0,"is_card":false,"msgHint":"","aweType":700}';

const EMOJI_CONTENT =
  '{"aweType":507,"display_name":"比心","emoji_type":"lite_emoji",' +
  '"url":{"uri":"https://p26-sign.douyinpic.com/obj/im-resource/x.png",' +
  '"url_list":["https://p11-sign.douyinpic.com/obj/im-resource/x.png"]},"width":100,"height":100}';

const SELF = "1000000000";
const PEER = "1234567890";
const CONVERSATION = `0:1:${SELF}:${PEER}`;

test("normalizePrivateMessage：文本消息（真实抓包形状）", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      serverMessageId: "7709523357389440570",
      messageType: MESSAGE_TYPE.legacyText,
      sender: SELF,
      content: TEXT_CONTENT,
      createTime: "1795013288293",
    },
    SELF,
  );

  assert.ok(event);
  assert.equal(event.chatType, "private");
  assert.equal(event.threadId, PEER);
  assert.equal(event.text, "舅舅家");
  assert.equal(event.messageId, "7709523357389440570");
  assert.equal(event.timeFromPlatform, true);
  assert.equal(event.occurredAtMs, 1795013288293);
});

test("normalizePrivateMessage：表情包降级成占位（不丢事件）", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      serverMessageId: "7709523343171569189",
      messageType: MESSAGE_TYPE.legacyEmoji,
      sender: PEER,
      content: EMOJI_CONTENT,
    },
    SELF,
  );

  assert.ok(event);
  assert.equal(event.threadId, PEER);
  assert.deepEqual(event.placeholders, ["[表情:比心]"]);
  assert.equal(event.text, undefined);
});

test("normalizePrivateMessage：命令型事件必须丢弃", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.command,
      sender: PEER,
      content: "{}",
    },
    SELF,
  );

  assert.equal(event, null);
});

test("normalizePrivateMessage：图片消息取出 CDN 直链", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.image,
      sender: PEER,
      content: JSON.stringify({ url_list: ["https://p3.douyinpic.com/a.webp"], width: 10 }),
    },
    SELF,
  );

  assert.ok(event);
  assert.deepEqual(event.imageUrls, ["https://p3.douyinpic.com/a.webp"]);
  assert.deepEqual(event.placeholders, []);
});

// BUG-02：抖音私信图片的真实 content 形状仍待真机样本定形。取不到 url 时不许抛，
// 但必须留一条**只含键名 + 类型**的 warn —— 那就是下一次定形的依据。
const SIGNED_IMAGE_URL = "https://p3.douyinpic.com/obj/x.jpeg?x-signature=SECRETSIG&from=999";

test("normalizePrivateMessage：图片消息取不到 url → [图片] 占位且不抛，warn 只打键名", () => {
  const warnings: string[] = [];

  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.image,
      sender: PEER,
      content: JSON.stringify({
        uri: SIGNED_IMAGE_URL,
        url_list: [],
        preview: [{ uri: SIGNED_IMAGE_URL }],
        width: 10,
      }),
    },
    SELF,
    () => 1_795_013_288_293,
    (message) => {
      warnings.push(message);
    },
  );

  assert.ok(event);
  assert.deepEqual(event.imageUrls, []);
  assert.deepEqual(event.placeholders, ["[图片]"]);

  assert.equal(warnings.length, 1);
  const warning = warnings[0] ?? "";
  // 键名 + 类型 + 数组长度：够用来定形
  assert.ok(warning.includes("图片消息无法提取 url"), warning);
  assert.ok(warning.includes("preview:array(1) of object{uri}"), warning);
  assert.ok(warning.includes("url_list:array(0)"), warning);
  assert.ok(warning.includes("uri:string"), warning);
  assert.ok(warning.includes("width:number"), warning);
  // 值本体一律不许出现在日志里（URL 带 x-signature 与 from=<uid>）
  assert.ok(!warning.includes("x-signature"), warning);
  assert.ok(!warning.includes("SECRETSIG"), warning);
  assert.ok(!warning.includes("douyinpic"), warning);
  assert.ok(!warning.includes("from=999"), warning);
});

test("normalizePrivateMessage：legacyImage 取不到 url 同口径（占位 + warn，不抛）", () => {
  const warnings: string[] = [];

  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.legacyImage,
      sender: PEER,
      content: JSON.stringify({ image_url: SIGNED_IMAGE_URL }),
    },
    SELF,
    () => 1_795_013_288_293,
    (message) => {
      warnings.push(message);
    },
  );

  assert.ok(event);
  assert.deepEqual(event.placeholders, ["[图片]"]);
  assert.equal(warnings.length, 1);
  const warning = warnings[0] ?? "";
  assert.ok(warning.includes("image_url:string"), warning);
  assert.ok(!warning.includes("SECRETSIG"), warning);
});

test("normalizePrivateMessage：视频 / 分享卡片降级成占位（B4：带 itemId 时把 id 一起递出去）", () => {
  const video = normalizePrivateMessage(
    { conversationId: CONVERSATION, conversationType: 1, messageType: MESSAGE_TYPE.video, sender: PEER, content: "{}" },
    SELF,
  );
  assert.deepEqual(video?.placeholders, ["[视频]"]);

  // 有 id 就给模型 id：否则 `douyin_video` 没有任何抓手去取这一条
  const videoWithId = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.video,
      sender: PEER,
      content: JSON.stringify({ videoId: "7706296015465071715" }),
    },
    SELF,
  );
  assert.deepEqual(videoWithId?.placeholders, ["[视频 id=7706296015465071715]"]);

  const share = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.shareCard,
      sender: PEER,
      content: JSON.stringify({ itemId: "7706296015465071715", title: "戒网瘾" }),
    },
    SELF,
  );

  assert.deepEqual(share?.placeholders, ["[分享:戒网瘾（id=7706296015465071715）]"]);

  // 2026-11-26 真机：私信里的分享卡片实际是 messageType=8（不是文档里的 105），
  // 认不出来就只剩 [消息类型:8] —— 模型既拿不到标题也拿不到 id
  const shareByType8 = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.shareCardAlt,
      sender: PEER,
      content: JSON.stringify({ itemId: "7709503373430574362" }),
    },
    SELF,
  );

  assert.deepEqual(shareByType8?.placeholders, ["[分享卡片（id=7709503373430574362）]"]);
  assert.equal(shareByType8?.sharedItemId, "7709503373430574362");
  assert.equal(share?.sharedItemId, "7706296015465071715");

  // 8/105 只接受原有顶层明确字段；嵌套标题、推荐或任意链接中的 19 位数字不能当作品号。
  for (const content of [
    { title: "7706296015465071715" },
    { recommendations: [{ itemId: "7706296015465071715" }] },
    { url: "https://example.invalid/note/7706296015465071715" },
  ]) {
    for (const type of [MESSAGE_TYPE.shareCard, MESSAGE_TYPE.shareCardAlt]) {
      const event = normalizePrivateMessage({
        conversationId: CONVERSATION, conversationType: 1, messageType: type, sender: PEER,
        content: JSON.stringify(content),
      }, SELF);
      assert.equal(event?.sharedItemId, undefined);
    }
  }
});

// ─────────────────── BUG-03：语音只发占位、取不到内容 ───────────────────

test("normalizePrivateMessage：语音消息取出音频地址（不再只发 [语音] 占位）", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.audio,
      sender: PEER,
      content: JSON.stringify({
        url: { url_list: ["https://v3-web.douyinvod.com/voice.m4a"], uri: "voice-uri" },
        duration: 3,
      }),
    },
    SELF,
  );

  assert.ok(event);
  assert.deepEqual(event.audioUrls, ["https://v3-web.douyinvod.com/voice.m4a"]);
  assert.deepEqual(event.placeholders, [], "拿到地址就不该再有 [语音] 占位");
  assert.deepEqual(event.imageUrls, []);

  // 递到帧里：`{type:"audio", url}` —— 服务端按 `case "audio"` 解析成 RecordSegment
  const frame = toInboundFrame(event);
  assert.deepEqual(frame.data?.segments, [
    { type: "audio", url: "https://v3-web.douyinvod.com/voice.m4a" },
  ]);
});

test("normalizePrivateMessage：legacyAudio 同一套 shape 识别（url_list 直接挂在 content 上）", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.legacyAudio,
      sender: PEER,
      content: JSON.stringify({ url_list: ["https://v3-web.douyinvod.com/legacy.amr"] }),
    },
    SELF,
  );

  assert.deepEqual(event?.audioUrls, ["https://v3-web.douyinvod.com/legacy.amr"]);
  assert.deepEqual(event?.placeholders, []);
});

test("normalizePrivateMessage：语音取不到 url → [语音] 占位且不抛，warn 只打键名", () => {
  const warnings: string[] = [];

  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.audio,
      sender: PEER,
      content: JSON.stringify({
        resource_url: SIGNED_IMAGE_URL,
        url_list: [],
        duration: 3,
      }),
    },
    SELF,
    () => 1_795_013_288_293,
    (message) => {
      warnings.push(message);
    },
  );

  // 不许抛、不许丢事件：取不到地址就退回占位（与今天的行为一致）
  assert.ok(event);
  assert.deepEqual(event.audioUrls, []);
  assert.deepEqual(event.placeholders, ["[语音]"]);

  assert.equal(warnings.length, 1);
  const warning = warnings[0] ?? "";
  assert.ok(warning.includes("语音消息无法提取 url"), warning);
  // 键名 + 类型 + 数组长度：够用来定形
  assert.ok(warning.includes("resource_url:string"), warning);
  assert.ok(warning.includes("url_list:array(0)"), warning);
  assert.ok(warning.includes("duration:number"), warning);
  // 值本体一律不许出现在日志里（URL 带 x-signature 与 from=<uid>）
  assert.ok(!warning.includes("x-signature"), warning);
  assert.ok(!warning.includes("SECRETSIG"), warning);
  assert.ok(!warning.includes("douyinpic"), warning);
});

test("resolveThreadId：私聊取「不是自己」的那个 uid；群聊取最后一段", () => {
  assert.equal(resolveThreadId(CONVERSATION, SELF, SELF, "private")?.peer, PEER);
  assert.equal(resolveThreadId(CONVERSATION, PEER, SELF, "private")?.peer, PEER);
  assert.equal(resolveThreadId("0:2:555:777", PEER, SELF, "group")?.peer, "777");
  assert.equal(resolveThreadId("", PEER, SELF, "private"), null);
});

test("toInboundFrame：吐出的帧符合服务端解析口径", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      serverMessageId: "7709523357389440570",
      messageType: MESSAGE_TYPE.legacyText,
      sender: PEER,
      content: TEXT_CONTENT,
      createTime: "1795013288293",
      referenceInfo: { referencedMessageId: "7709523343171569189" },
    },
    SELF,
  );

  assert.ok(event);
  const frame = toInboundFrame(event);

  assert.equal(frame.type, "inbound");
  assert.equal(frame.data?.type, "private");
  assert.equal(frame.data?.threadId, PEER);
  assert.equal(frame.data?.session, `douyin:p${PEER}`);
  assert.equal(frame.data?.serverMessageId, "7709523357389440570");
  assert.deepEqual(frame.data?.sender, { userId: PEER, nickname: undefined });
  assert.deepEqual(frame.data?.segments, [
    { type: "reply", messageId: "7709523343171569189" },
    { type: "text", text: "舅舅家" },
  ]);
  assert.equal(frame.data?.time, 1795013288293);
});

// ─────────────────────────── ⑤ 幂等 LRU ───────────────────────────

test("IdLru：重复 id 第二次返回 false，超出容量淘汰最旧", () => {
  const lru = new IdLru(2);

  assert.equal(lru.admit("a"), true);
  assert.equal(lru.admit("a"), false);
  assert.equal(lru.admit("b"), true);
  assert.equal(lru.admit("c"), true); // 挤掉 a
  assert.equal(lru.size, 2);
  assert.equal(lru.admit("a"), true); // a 已被淘汰，可以再进来
  assert.equal(lru.admit(""), true); // 空 id 不去重
});

test("IdLru：容量必须为正", () => {
  assert.throws(() => new IdLru(0), /容量必须为正数/);
});

// ─────────────────────────── ⑥ 失败分类 ───────────────────────────

test("CAPABILITIES：只声明真的能原样还原的能力（mention / reply 不声明）", () => {
  assert.deepEqual([...CAPABILITIES], ["text", "image"]);
});

test("buildOutboundPlan：@ 段一律降级留痕（网页版按 uid 精确 @ 做不到）", () => {
  const plan = buildOutboundPlan({
    type: "outbound",
    data: {
      session: "douyin:g777",
      segments: [
        { type: "text", text: "在吗" },
        { type: "mention", userId: "1234567890" },
      ],
    },
  });

  assert.deepEqual(plan.chunks, ["在吗"]);
  assert.equal(plan.mentions.length, 1);
  assert.ok(plan.degraded.includes("mention"), "少了一个 @ 必须留痕，不能假装成功");
});

test("classifyFailure：把常见抛出物映射成可重试性判据", () => {
  assert.equal(classifyFailure(new Error("Target page, context or browser has been closed")).code, "page");
  // 自家 browser.page 抛的是中文：漏了它 → 判成 unknown → 自愈不触发（审查 P1-8）
  assert.equal(classifyFailure(new Error("浏览器页面不可用（尚未启动或已崩溃）")).code, "page");
  assert.equal(classifyFailure(new Error("Timeout 15000ms exceeded")).code, "timeout");
  assert.equal(classifyFailure(new Error("出现验证码，请完成校验")).code, "risk");
  assert.equal(classifyFailure(new Error("未能进入私信页：可能未登录")).code, "auth");
  assert.equal(classifyFailure(new Error("找不到会话（threadId=1）")).code, "not_found");
  assert.equal(classifyFailure(new Error("图片上传入口没命中 upload failed")).code, "upload");
  assert.equal(
    classifyFailure(new OutboundError("readback", "回读不一致")).code,
    "readback",
  );
});

test("normalizePrivateMessage：type=77 图文分享卡片（顶层 itemId / title）", () => {
  const event = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: 77,
      sender: PEER,
      content: JSON.stringify({ itemId: "7721422520934468915", title: "某条图文" }),
    },
    SELF,
  );

  assert.equal(event?.sharedItemId, "7721422520934468915");
  assert.deepEqual(event?.placeholders, ["[分享:某条图文（id=7721422520934468915）]"]);
});

test("normalizePrivateMessage：type=77 识别 note_card 作品号 / 顶层作品链接", () => {
  const nested = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.noteShare,
      sender: PEER,
      content: JSON.stringify({ note_card: { aweme_id_str: "7721422520934468915" } }),
    },
    SELF,
  );
  assert.equal(nested?.sharedItemId, "7721422520934468915");
  assert.deepEqual(nested?.placeholders, ["[分享卡片（id=7721422520934468915）]"]);

  const linked = normalizePrivateMessage(
    {
      conversationId: CONVERSATION,
      conversationType: 1,
      messageType: MESSAGE_TYPE.noteShare,
      sender: PEER,
      content: JSON.stringify({ jump_url: "https://www.douyin.com/note/7721422520934468915?from=share" }),
    },
    SELF,
  );
  assert.equal(linked?.sharedItemId, "7721422520934468915");
});

// 2026-12-26 现场确认为 77 + 空串；ext 的字段名用合成数据验证，不代表已取得真实卡片。
test("77 空正文：同帧作品字段、可信直链与语义卡片可独立补全；重复相同编号不算冲突", () => {
  const id = "7000000000000000001";
  const link = `https://www.douyin.com/note/${id}?secret=SENTINEL`;
  const card = JSON.stringify({ note_card: { aweme_id_str: id } });
  const samples: Record<string, string>[] = [
    { "a:share_item_id": id }, { "s:aweme_id": id }, { share_url: link }, { share_card: card },
    { itemId: id, "a:share_url": link, note_card: card },
  ];
  for (const ext of samples) {
    const hit = shareFromExt(ext);
    assert.equal(hit.itemId, id);
    assert.equal(hit.conflict, false);
    assert.doesNotMatch(hit.shape, /700000|SENTINEL|https:/);
    const event = normalizePrivateMessage({
      conversationId: CONVERSATION, conversationType: 1, sender: PEER, messageType: 77, content: "", ext,
    }, SELF, Date.now, () => assert.fail("不应出现空卡片告警"));
    assert.equal(event?.sharedItemId, id);
    assert.deepEqual(event?.placeholders, [`[分享卡片（id=${id}）]`]);
  }
});

test("77 ext：不猜无关编号，不读推荐子树，拒绝伪域名、无语义 JSON 和任意键名泄漏", () => {
  const id = "7000000000000000001";
  const hit = shareFromExt({
    "s:client_message_id": id, user_id: id, arbitrary: JSON.stringify({ itemId: id }),
    url: `https://www.douyin.com.example.invalid/note/${id}`,
    share_card: JSON.stringify({ recommendations: [{ itemId: id }], author: { item_id: id } }),
    share_info: "SENTINEL", item_id: "123",
  });
  assert.equal(hit.itemId, undefined);
  assert.equal(hit.conflict, false);
  assert.doesNotMatch(hit.shape, /700000|https:|SENTINEL/);
  assert.match(hit.shape, /s:client_message_id=19/);
  assert.match(hit.shape, /share_info=8/);
  assert.equal(shareFromExt(undefined).itemId, undefined);
});

test("77 ext：多来源冲突、数值精度丢失、超限均不采用先到候选，告警不含值", () => {
  const id = "7000000000000000001";
  const variants: Record<string, string>[] = [
    { item_id: id, share_card: JSON.stringify({ item_id: "7000000000000000002" }) },
    { item_id: id, share_url: "https://www.douyin.com/video/7000000000000000002" },
    { item_id: id, note_card: JSON.stringify({ aweme_id: Number(id) }) },
    { item_id: id, share_card: "x".repeat(262145) },
  ];
  for (const ext of variants) {
    const warnings: string[] = [];
    assert.equal(shareFromExt(ext).conflict, true);
    const event = normalizePrivateMessage({
      conversationId: CONVERSATION, conversationType: 1, sender: PEER, messageType: 77, content: "", ext,
    }, SELF, Date.now, (message) => warnings.push(message));
    assert.equal(event?.sharedItemId, undefined);
    assert.deepEqual(event?.placeholders, ["[分享卡片]"]);
    assert.match(warnings.join(), /ext=.*conflict=true/);
    assert.doesNotMatch(warnings.join(), /700000|https:/);
  }
});

// #14 / #15：2026-12-21、22 确认类型，77 现场仅有 keys=(empty)；以下均为合成边界，不冒充现场字段。
function mediaMessage(messageType: number, content?: string) {
  const warnings: string[] = [];
  const event = normalizePrivateMessage(
    { conversationId: CONVERSATION, conversationType: 1, sender: PEER, messageType, content },
    SELF, Date.now, (message) => warnings.push(message),
  );
  assert.ok(event);
  return { event, warnings };
}

test("27：现有图片路径去重保序，忽略资源标识和非地址，不改旧类型", () => {
  assert.equal(MESSAGE_TYPE.imageAlt, 27);
  const first = "https://p3-sign.douyinpic.com/one";
  const second = "https://p3-sign.douyinpic.com/two";
  for (const type of [27, 2, 10003]) {
    const { event, warnings } = mediaMessage(type, JSON.stringify({
      url_list: [first], url: { url_list: [first, second], uri: second }, avatar: { url: first },
    }));
    assert.deepEqual(event.imageUrls, [first, second]);
    assert.deepEqual(warnings, []);
    assert.deepEqual(toInboundFrame(event).data?.segments, [{ type: "image", url: first }, { type: "image", url: second }]);
  }
  const { event, warnings } = mediaMessage(27, JSON.stringify({
    url: "http-not-a-url", resource_url: { oid: "SENTINEL", skey: "SENTINEL" }, avatar: { url: first },
  }));
  assert.deepEqual(event.imageUrls, []);
  assert.deepEqual(event.placeholders, ["[图片]"]);
  assert.match(warnings[0] ?? "", /resource_url:object\{oid,skey\}/);
  assert.doesNotMatch(warnings.join(), /SENTINEL|example/);

  for (const hostile of ["http://p3-sign.douyinpic.com/one", "https://127.0.0.1/a.jpg", "https://p3-sign.douyinpic.com.example.invalid/a.jpg"]) {
    const rejected = mediaMessage(27, JSON.stringify({ url_list: [hostile] }));
    assert.deepEqual(rejected.event.imageUrls, []);
    assert.deepEqual(rejected.event.placeholders, ["[图片]"]);
  }
});

test("77：区分空形状原因，有限解包顶层字符串，不输出内容", () => {
  assert.equal(MESSAGE_TYPE.noteShare, 77);
  const cases: [string | undefined, string][] = [
    [undefined, "missing"], ["", "empty-string"], ["{}", "empty-object@1"], ["null", "null@1"],
    ["[1]", "array(1)@1"], ["123", "number@1"], ["SENTINEL", "invalid-json"],
    [JSON.stringify("SENTINEL"), "string@1"], [JSON.stringify("{}"), "empty-object@2"],
    [JSON.stringify(JSON.stringify(JSON.stringify("{}"))), "string-depth-limit"], ["X".repeat(262145), "oversize@1"],
  ];
  for (const [raw, kind] of cases) {
    const { event, warnings } = mediaMessage(77, raw);
    assert.deepEqual(event.placeholders, ["[分享卡片]"]);
    assert.ok(warnings[0]?.includes(`keys=(empty) envelope=${kind}`), kind);
    assert.doesNotMatch(warnings.join(), /SENTINEL/);
  }
  const raw = JSON.stringify(JSON.stringify({ note_card: { aweme_id_str: "7000000000000000001" } }));
  const { event, warnings } = mediaMessage(77, raw);
  assert.equal(event.sharedItemId, "7000000000000000001");
  assert.deepEqual(warnings, []);
});

test("77：作者号、消息号、冲突、精度丢失、错域、超长链接编号和过深结构均不取号", () => {
  const id = "7000000000000000001";
  for (const content of [
    { author: { itemId: id }, message_id: id }, { itemId: Number(id) }, { itemId: "short" },
    { itemId: id, note_card: { aweme_id_str: "7000000000000000002" } },
    { jump_url: `https://example.invalid/note/${id}` }, { jump_url: `https://www.douyin.com/note/${id}0` },
    { title: `https://www.douyin.com/note/${id}` }, { a: { b: { c: { d: { e: { itemId: id } } } } } },
  ]) {
    const { event, warnings } = mediaMessage(77, JSON.stringify(content));
    assert.equal(event.sharedItemId, undefined);
    assert.equal(warnings.length, 1);
    assert.doesNotMatch(warnings.join(), /700000|https:/);
  }
});

test("77：推荐、关联作品和长数组不提供作品号，也不干扰卡片本身", () => {
  const other = "7000000000000000002";
  const id = "7000000000000000001";
  const unrelated = {
    recommendations: [{ itemId: other }],
    history: { note_card: { aweme_id_str: other }, jump_url: `https://www.douyin.com/note/${other}` },
    note_card: { recommendations: [{ item_id: other }] },
  };
  const missing = mediaMessage(77, JSON.stringify(unrelated));
  assert.equal(missing.event.sharedItemId, undefined);
  assert.equal(missing.warnings.length, 1);
  for (const card of [
    { ...unrelated, itemId: id },
    { ...unrelated, note_card: { ...unrelated.note_card, aweme_id_str: id } },
    { images: Array.from({ length: 150 }, () => ({ itemId: other })), itemId: id },
  ]) {
    const { event, warnings } = mediaMessage(77, JSON.stringify(card));
    assert.equal(event.sharedItemId, id);
    assert.deepEqual(warnings, []);
  }
});

test("诊断：动态键与值均脱敏，限制数组深度及输出长度", () => {
  const fields = Object.fromEntries(Array.from({ length: 100 }, (_, index) => [
    `SENTINEL${index}`, [[[{ SENTINEL: "SENTINEL" }]]],
  ]));
  const { warnings } = mediaMessage(77, JSON.stringify(fields));
  assert.equal(warnings.length, 1);
  assert.doesNotMatch(warnings.join(), /SENTINEL/);
  assert.ok(warnings.join().length < 600);
});
