/**
 * `douyin-web-sidecar` 的**协议层（纯函数）**。
 *
 * 定位与已移除的 `douyin-sidecar/src/bridge.ts`「① 翻译层」一致：不碰网络、不碰浏览器、不碰 Playwright，
 * 只做「帧 ↔ 平台无关模型」的翻译与校验，便于 `node --test` 直接喂假数据（实施方案 §7 单测层）。
 *
 * 分五块：
 *   ① 帧外壳与解析（`{type, time, data}`）
 *   ② 会话 ID、分段、出站计划（含失败分类）
 *   ③ 入站归一化（私信 / 表情 / 图片 / 视频占位）与 `inbound` 帧
 *   ④ 幂等 LRU（平台消息 id 去重）
 *   ⑤ 互动通知（评论 / @）归一化与 `comment.notice` 帧（BUG-07）
 *
 * ⚠️ 本文件**不只被自己用**：Server 侧 `DouyinProtocol` 也要能解这里吐出的帧。
 * 改字段名 = 改契约，必须两边一起改（实施方案 §6.2）。
 */

// ═══════════════════════════ 常量 ═══════════════════════════

/** 协议版本（`hello` 帧声明；与 Server 侧 `DouyinProtocol.Version` 对齐）。 */
export const PROTOCOL_VERSION = "1";

/** 平台标识（Server 侧 `ChatRef.Platform` / 会话前缀都用它）。 */
export const PLATFORM = "douyin";

/** 驱动标识：本 sidecar 走浏览器底座（Server 用它在 `douyin.driver` 上做闸门）。 */
export const DRIVER = "web";

/**
 * 能力集（`hello` 帧里对服务端声明的「能原样还原」的能力）。
 *
 * ⚠️ **只声明真的做得到的**：网页版按 id 引用消息、按 uid 精确 @ 都不稳定（要跟 DOM 与风控缠），
 * 所以 `mention` / `reply` **不声明**；收到这两类段一律降级并写进 `degraded`（见 `buildOutboundPlan`）。
 * 声明一套做不到的能力，只会让模型以为 @ 成功了。
 */
export const CAPABILITIES = ["text", "image"] as const;

/** 私信单条文本上限：网页版输入框没有硬截断，这里按服务端同一口径切段，保证两边一致。 */
export const DEFAULT_MAX_TEXT_LENGTH = 16_000;

// ═══════════════════════════ ① 帧外壳 ═══════════════════════════

/** 帧外壳：`{type, time, data}`（与既有 `/ws/channel` 完全同构）。 */
export interface Frame {
  type: string;
  time?: number;
  data?: Record<string, unknown>;
}

/** 把一帧文本解析成 {@link Frame}；畸形（非 JSON / 非对象 / 缺 type）返回 `null`。 */
export function parseFrame(text: string): Frame | null {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch {
    return null;
  }

  const record = asRecord(parsed);
  if (!record) {
    return null;
  }

  const type = str(record.type);
  if (!type) {
    return null;
  }

  const data = asRecord(record.data);
  const time = num(record.time);
  return time === undefined ? { type, data: data ?? {} } : { type, time, data: data ?? {} };
}

/** 拼一帧（带 `time`）。 */
export function frame(type: string, data: Record<string, unknown>): Frame {
  return { type, time: Date.now(), data };
}

// ═══════════════════════════ ② 会话与出站 ═══════════════════════════

export type ChatType = "private" | "group";

/** 会话 ID：`douyin:p<uid>` / `douyin:g<gid>`（与既有一致，换底座不改会话键）。 */
export function sessionIdFor(chatType: ChatType, threadId: string): string {
  return `${PLATFORM}:${chatType === "group" ? "g" : "p"}${threadId}`;
}

/** 反解会话 ID；认不出返回 `null`（不猜）。 */
export function parseSessionId(session: string): { chatType: ChatType; threadId: string } | null {
  const m = /^douyin:([pg])(.+)$/.exec(session.trim());
  if (!m) {
    return null;
  }

  const [, kind, id] = m;
  if (!kind || !id) {
    return null;
  }

  return { chatType: kind === "g" ? "group" : "private", threadId: id };
}

/** 出站计划：翻译层把一帧 `outbound` 拆成「发到哪、发什么、哪些能力降级」。 */
export interface OutboundPlan {
  session: string;
  chatType: ChatType;
  threadId: string;
  /** 已按 `maxTextLength` 切好的文本块。 */
  chunks: string[];
  imageUrls: string[];
  /** 服务端内联的 base64 图（`/status` 这类服务端自己生成的图）。 */
  imageData: string[];
  mentions: { userId: string; label: string }[];
  replyTo: string | null;
  /** 降级说明：写进 `ack.degraded`，让服务端与模型知道「这条不是原样发出去的」。 */
  degraded: string[];
}

/** 出站计划失败（带可机器识别的 `code`，服务端原样回填给模型）。 */
export class OutboundError extends Error {
  readonly code: FailureCode;

  constructor(code: FailureCode, message: string) {
    super(message);
    this.name = "OutboundError";
    this.code = code;
  }
}

/** 解析一帧 `outbound` 成出站计划。 */
export function buildOutboundPlan(
  frame: Frame,
  options: { maxTextLength?: number } = {},
): OutboundPlan {
  const data = frame.data ?? {};
  const session = str(data.session);
  if (!session) {
    throw new OutboundError("bad_request", "outbound 帧缺少 session");
  }

  const target = parseSessionId(session);
  if (!target) {
    throw new OutboundError("bad_request", `session 不是抖音会话 ID：${session}`);
  }

  const maxTextLength = options.maxTextLength && options.maxTextLength > 0
    ? options.maxTextLength
    : DEFAULT_MAX_TEXT_LENGTH;

  const degraded: string[] = [];
  const chunks: string[] = [];
  const imageUrls: string[] = [];
  const imageData: string[] = [];
  const mentions: { userId: string; label: string }[] = [];

  const segments = Array.isArray(data.segments) ? data.segments : [];
  for (const raw of segments) {
    const segment = asRecord(raw);
    if (!segment) {
      continue;
    }

    switch (str(segment.type)) {
      case "text": {
        const text = str(segment.text);
        if (text) {
          chunks.push(...chunkText(text, maxTextLength));
        }
        break;
      }

      case "mention": {
        const userId = str(segment.userId) ?? str(segment.uid);
        if (!userId) {
          break;
        }

        // 网页版的「@」是在输入框里敲 @ 再从弹出列表选人，**按 uid 精确 @ 做不到**
        // （选人列表里没有稳定可编程的 uid 入口）。这里只保留记录 + 降级留痕：
        // 谁也不许在"少了一个 @"的情况下回 ack.ok=true 而不说一声。
        mentions.push({ userId, label: `@${userId}` });
        degraded.push("mention");
        break;
      }

      case "image": {
        const url = str(segment.url);
        const inline = str(segment.data);
        if (url) {
          imageUrls.push(url);
        } else if (inline) {
          imageData.push(inline);
        } else {
          degraded.push("image");
        }
        break;
      }

      case "reply": {
        // 引用由帧级 replyTo 承载（与既有 sidecar 一致），段本身不用再发。
        break;
      }

      default: {
        const label = str(segment.type) ?? "未知";
        degraded.push(`segment:${label}`);
        break;
      }
    }
  }

  const replyTo = str(data.replyTo) ?? null;
  if (replyTo) {
    // 网页版「引用」要先定位到那条消息再点「回复」；按 id 定位不稳，
    // 一律**降级成普通消息 + 明确标注**（实施方案 B1 关键设计：不得伪装成功）。
    degraded.push("reply_to");
  }

  if (chunks.length === 0 && imageUrls.length === 0 && imageData.length === 0) {
    throw new OutboundError("bad_request", "消息没有可发送的内容（只有引用 / 被降级的段）");
  }

  return {
    session,
    chatType: target.chatType,
    threadId: target.threadId,
    chunks,
    imageUrls,
    imageData,
    mentions,
    replyTo,
    degraded: dedupe(degraded),
  };
}

/** 按上限切文本，**不切断代理对**（半个 emoji 会变成乱码或直接发送失败）。 */
export function chunkText(text: string, maxLength: number): string[] {
  if (!text) {
    return [];
  }

  if (maxLength <= 0 || text.length <= maxLength) {
    return [text];
  }

  const out: string[] = [];
  let start = 0;

  while (start < text.length) {
    let length = Math.min(maxLength, text.length - start);

    if (
      start + length < text.length &&
      isHighSurrogate(text.charCodeAt(start + length - 1)) &&
      isLowSurrogate(text.charCodeAt(start + length))
    ) {
      length -= 1;
    }

    if (length <= 0) {
      length = 1; // maxLength == 1 且首字符就是高代理：躲不开，硬切（否则死循环）
    }

    out.push(text.slice(start, start + length));
    start += length;
  }

  return out;
}

// ═══════════════════════════ ③ 入站归一化 ═══════════════════════════

/** 平台消息类型（数值来自 `im.proto` 的 `MessageType`，只列本 sidecar 认识的）。 */
export const MESSAGE_TYPE = {
  /** 文本（新协议）。 */
  text: 10001,
  sticker: 10002,
  image: 10003,
  /** 2026-12-21 私信图片（#14）；资源标识不等于可下载地址。 */
  imageAlt: 27,
  video: 10004,
  file: 10005,
  audio: 10006,
  /** 文本（旧协议，实测仍在用）。 */
  legacyText: 7,
  legacyImage: 2,
  legacyAudio: 3,
  legacyVideo: 4,
  legacyEmoji: 5,
  legacyFile: 6,
  /** 分享卡片（视频 / 作品），content 里带 `itemId`（`im.proto` 文档码）。 */
  shareCard: 105,
  /**
   * 实测 2026-11-26：主人在私信里分享视频，入站是 **8**（不是文档里的 105），
   * content 与 105 同构、同样带 `itemId`。不认它的话这条消息只会变成 `[消息类型:8]`，
   * 模型既看不到标题也拿不到 id —— B4 的工具就彻底没抓手了。
   */
  shareCardAlt: 8,
  /**
   * 图文（note）分享卡片：2026-12-22 真机主人在私信里分享图文，入站 messageType=77
   * （不是 105/8）→ 不认它只会显示 `[消息类型:77]`。字段名待抓包定形：按分享卡片解析，
   * 并用 {@link noteShareId} 校验作品字段 / 作品链接；取不到会打键名形状 warn。
   */
  noteShare: 77,
  /** 命令型事件（已读回执等）：**必须丢弃**，否则会被当成消息回给用户。 */
  command: 50001,
} as const;

/** `im_proto.MessageBody` 里本 sidecar 用得到的字段（数值一律字符串化，避免 JS 精度丢失）。 */
export interface ProtoMessageBody {
  conversationId?: string;
  conversationType?: number;
  serverMessageId?: string;
  conversationShortId?: string;
  messageType?: number;
  sender?: string;
  content?: string;
  /** MessageBody 字段 9，仅用于本条消息，不能用会话里上一条卡片兜底。 */
  ext?: Record<string, string>;
  createTime?: string;
  secSender?: string;
  referenceInfo?: { referencedMessageId?: string };
}

/** 归一化后的入站事件（翻译层的输出，也是单测的输入）。 */
export interface NormalizedInbound {
  chatType: ChatType;
  threadId: string;
  conversationShortId?: string;
  messageId: string;
  senderUid: string;
  senderNickname?: string;
  text?: string;
  /** 视频 / 表情 / 文件等降级占位（与既有 sidecar 同口径，AI 至少知道"发了个视频"）。 */
  placeholders: string[];
  imageUrls: string[];
  /**
   * 语音地址（BUG-03）。
   *
   * 为什么必须递出去：以前 audio 分支只 push 一句 `[语音]`，服务端拿不到任何地址，
   * 于是模型永远只看到两个字 `[语音]`、什么内容都读不到。
   * 取不到地址时**仍然退回 `[语音]` 占位**（不静默丢事件）。
   */
  audioUrls: string[];
  mentions: { uid: string; name?: string }[];
  replyTo?: string;
  occurredAtMs: number;
  /** `false` = 平台没给时间戳，用了本地兜底（会记 warn 便于排查）。 */
  timeFromPlatform: boolean;
  /** 分享卡片的视频 id（B4 取媒体用；B1 只是留字段）。 */
  sharedItemId?: string;
  /** 从会话 ID 反推出的「自己」（学习用；`null` = 这次学不到）。 */
  selfCandidate?: string | null;
}

/**
 * 诊断日志出口（当前只服务「图片消息取不到 url」那一条 warn）。
 *
 * 为什么是参数而不是 import 一个 logger：本文件是**纯函数翻译层**（规范 §2 禁止 import
 * 有副作用的模块），而 sidecar 的日志通道 `Logger` 在 `main.ts` 里、经 `options.log` 注入，
 * 翻译层拿不到它。留成参数还有一个好处 —— 单测能把输出抓下来，
 * 把「只许打键名、不许打 URL」这条约束钉死。
 */
export type ProtocolWarn = (message: string) => void;

/** 独立调用时退回控制台；生产旁听器显式传入业务日志。 */
const warnToConsole: ProtocolWarn = (message) => {
  console.warn(message);
};

/**
 * 私信消息 → 归一化事件。
 *
 * @param body `im_proto.MessageBody`
 * @param selfUid 自己的 uid（用于从 `conversationId` 里推出「对方」是谁）
 * @param now 当前时间（平台没给时间戳时兜底；单测可注入）
 * @param warn 诊断日志出口（默认写控制台；单测可注入回收）
 * @returns 无法处理（命令型事件 / 缺会话）返回 `null`
 */
export function normalizePrivateMessage(
  body: ProtoMessageBody,
  selfUid: string | null,
  now: () => number = Date.now,
  warn: ProtocolWarn = warnToConsole,
): NormalizedInbound | null {
  const messageType = body.messageType ?? 0;
  if (messageType === MESSAGE_TYPE.command) {
    // 已读回执 / 撤回等命令：不是人发的消息，转发出去会被 AI 当话回（T0.9 实测踩到）
    return null;
  }

  const conversationId = body.conversationId ?? "";
  const conversationType = body.conversationType ?? 0;
  const chatType: ChatType = conversationType === 2 ? "group" : "private";

  const resolution = resolveThreadId(conversationId, body.sender ?? "", selfUid, chatType);
  if (!resolution) {
    return null;
  }

  const peer = resolution.peer;

  const media = messageType === MESSAGE_TYPE.noteShare || messageType === MESSAGE_TYPE.imageAlt
    ? parseMediaEnvelope(body.content)
    : undefined;
  const content = media?.content ?? parseContentJson(body.content);
  const describe = (): string => media
    ? `${describeContentShape(content)} envelope=${media.shape}`
    : describeContentShape(content);
  const placeholders: string[] = [];
  const imageUrls: string[] = [];
  const audioUrls: string[] = [];
  const mentions: { uid: string; name?: string }[] = [];
  let text: string | undefined;
  let sharedItemId: string | undefined;

  switch (messageType) {
    case MESSAGE_TYPE.text:
    case MESSAGE_TYPE.legacyText: {
      text = firstNonEmpty(str(content.text), str(content.msgHint));
      if (!text) {
        placeholders.push("[文本]");
      }
      break;
    }

    case MESSAGE_TYPE.image:
    case MESSAGE_TYPE.imageAlt:
    case MESSAGE_TYPE.legacyImage: {
      const candidates = collectMediaUrls(content);
      const urls = messageType === MESSAGE_TYPE.imageAlt ? candidates.filter(isImageAddress) : candidates;
      if (urls.length > 0) {
        imageUrls.push(...urls);
      } else {
        // BUG-02：抖音私信图片的真实 content 形状至今没有抓包样本，`collectMediaUrls`
        // 只认四种形状，认不出就退化成 `[图片]` 占位 —— 模型端只看到一个占位符，
        // 这就是「抖音通道读不到图片」的另一半（服务端侧的批段合并丢失已在 BatchSegments 修）。
        // 这条 warn 只打**键名 + 类型 + 数组长度**：真实 URL 带 `x-signature` 与 `from=<uid>`，
        // 打出来就是敏感信息泄漏（项目 CI 有真实账号守卫）。
        warn(`图片消息无法提取 url：type=${messageType} ${describe()}`);
        placeholders.push("[图片]");
      }
      break;
    }

    case MESSAGE_TYPE.legacyEmoji:
    case MESSAGE_TYPE.sticker: {
      const name = firstNonEmpty(str(content.display_name), str(content.display));
      placeholders.push(name ? `[表情:${name}]` : "[表情]");
      break;
    }

    case MESSAGE_TYPE.video:
    case MESSAGE_TYPE.legacyVideo: {
      // B4：把作品 id 一起递出去。模型手里没有 id 就没法让 `douyin_video` / `douyin_transcript`
      // 去取这一条 —— 而占位符是它唯一能看见的"这条消息里有什么"。
      const videoId = firstNonEmpty(
        str(content.itemId),
        str(content.item_id),
        str(content.videoId),
        str(content.video_id),
        str(content.awemeId),
        str(content.aweme_id),
      );
      placeholders.push(videoId ? `[视频 id=${videoId}]` : "[视频]");
      break;
    }

    case MESSAGE_TYPE.audio:
    case MESSAGE_TYPE.legacyAudio: {
      // BUG-03：语音既不走 CDN 直链下载也不在 sidecar 侧转码 —— 这里只负责**把地址递到服务端**，
      // 转写由服务端通道层做（FR-1.5：上层只读 RecordSegment.Text）。
      const urls = collectMediaUrls(content);
      if (urls.length > 0) {
        audioUrls.push(...urls);
      } else {
        // 取不到地址时形状同样是未知的：只打**键名 + 类型 + 数组长度**（真实 URL 带签名参数，
        // 仓库 CI 有真实账号守卫），这条 warn 就是下次真机抓包时的定形依据。
        warn(`语音消息无法提取 url：type=${messageType} ${describeContentShape(content)}`);
        placeholders.push("[语音]");
      }
      break;
    }

    case MESSAGE_TYPE.file:
    case MESSAGE_TYPE.legacyFile: {
      placeholders.push("[文件]");
      break;
    }

    case MESSAGE_TYPE.shareCard:
    case MESSAGE_TYPE.shareCardAlt:
    case MESSAGE_TYPE.noteShare: {
      const extra = messageType === MESSAGE_TYPE.noteShare && !body.content ? shareFromExt(body.ext) : undefined;
      sharedItemId = messageType === MESSAGE_TYPE.noteShare
        ? extra ? extra.itemId : noteShareId(content)
        : firstNonEmpty(str(content.itemId), str(content.item_id), findAwemeIdDeep(content));
      const title = firstNonEmpty(
        str(content.title),
        str(content.desc),
        str(content.text),
        str(content.aweme_title),
        str(content.aweme_desc),
      );
      // 同 `[视频 id=…]`：id 是 B4 取媒体/转写的唯一抓手，跟着占位符一起给模型
      if (sharedItemId) {
        placeholders.push(title ? `[分享:${title}（id=${sharedItemId}）]` : `[分享卡片（id=${sharedItemId}）]`);
      } else {
        // 2026-12-22：新卡片类型（如 77）字段名未知，取不到 id 时把 content 的键名形状写进日志（不含值）
        const extInfo = extra ? ` ext=${extra.shape} conflict=${extra.conflict}` : "";
        warn(`分享卡片无法提取 itemId：type=${messageType} ${describe()}${extInfo}`);
        placeholders.push(title ? `[分享:${title}]` : "[分享卡片]");
      }
      break;
    }

    default: {
      placeholders.push(`[消息类型:${messageType}]`);
      break;
    }
  }

  const createTime = toNumber(body.createTime);
  const occurredAtMs = createTime && createTime > 0 ? normalizeEpochMs(createTime) : now();

  return {
    chatType,
    threadId: peer,
    conversationShortId: body.conversationShortId || undefined,
    messageId: body.serverMessageId || `${peer}:${occurredAtMs}`,
    senderUid: body.sender || "unknown",
    senderNickname: senderNicknameOf(content),
    text,
    placeholders,
    imageUrls,
    audioUrls,
    mentions,
    replyTo: body.referenceInfo?.referencedMessageId || undefined,
    occurredAtMs,
    timeFromPlatform: Boolean(createTime && createTime > 0),
    sharedItemId,
    selfCandidate: resolution.selfCandidate,
  };
}

/** 归一化事件 → `inbound` 帧（形状与既有 sidecar **同构**，Server 侧解析不用改）。 */
export function toInboundFrame(event: NormalizedInbound): Frame {
  const segments: Record<string, unknown>[] = [];

  if (event.replyTo) {
    segments.push({ type: "reply", messageId: event.replyTo });
  }

  if (event.text) {
    segments.push({ type: "text", text: event.text });
  }

  for (const placeholder of event.placeholders) {
    segments.push({ type: "text", text: placeholder });
  }

  for (const url of event.imageUrls) {
    segments.push({ type: "image", url });
  }

  // 语音与图片同一种走法：地址进段，转写交给服务端通道层（BUG-03）
  for (const url of event.audioUrls) {
    segments.push({ type: "audio", url });
  }

  for (const mention of event.mentions) {
    segments.push({ type: "mention", userId: mention.uid, nickname: mention.name });
  }

  return frame("inbound", {
    type: event.chatType,
    chatType: event.chatType,
    threadId: event.threadId,
    session: sessionIdFor(event.chatType, event.threadId),
    conversationShortId: event.conversationShortId,
    serverMessageId: event.messageId,
    sender: {
      userId: event.senderUid,
      nickname: event.senderNickname,
    },
    segments,
    time: event.occurredAtMs,
  });
}

/**
 * 从 `conversationId`（形如 `0:1:<uidA>:<uidB>`）里推出「对方」的 id。
 *
 * 私聊取「不是自己的那个 uid」；群聊取最后一段（群 id）。
 * 拿不到就返回 `null` —— 宁可丢一条，也不要凭空编一个会话出来。
 */
export interface ThreadResolution {
  /** 会话里「对方」的 id。 */
  peer: string;
  /**
   * 顺手学到的「自己」的 id（`null` = 这次学不到）。
   *
   * 为什么需要它：web 侧拿到的 uid 与 IM 侧的 uid 可能不是同一个值
   * （2026-11-20 真机：self-profile 接口给 `472138`，而会话里的 IM uid 是 16 位），
   * 直接用错的 uid 去反推「对方」，会把消息挂到错误的会话上。
   * 所以这里**从会话 ID 反推**：入站消息的发送者一定是对方，另一个就是自己。
   */
  selfCandidate: string | null;
}

export function resolveThreadId(
  conversationId: string,
  sender: string,
  selfUid: string | null,
  chatType: ChatType,
): ThreadResolution | null {
  const parts = conversationId.split(":").filter((part) => part.length > 0);
  if (parts.length === 0) {
    return null;
  }

  if (chatType === "group") {
    const groupId = parts[parts.length - 1] ?? null;
    return groupId ? { peer: groupId, selfCandidate: null } : null;
  }

  const uids = parts.slice(2);
  if (uids.length === 0) {
    return null;
  }

  // 已知自己是谁：对方 = 「不是我」的那个
  if (selfUid && uids.includes(selfUid)) {
    const other = uids.find((uid) => uid !== selfUid);
    return other ? { peer: other, selfCandidate: null } : null;
  }

  // 不知道自己是谁（或探测到的 uid 与 IM 侧不一致）：
  // 入站消息的发送者**就是对方**，另一个 id 就是自己 —— 直接用它，并把这个"自己"带回去学习。
  if (sender && uids.includes(sender)) {
    const other = uids.find((uid) => uid !== sender);
    return { peer: sender, selfCandidate: other ?? null };
  }

  // 连发送者都对不上：不猜，宁可丢这条
  return null;
}

// ═══════════════════════════ ④ 幂等 LRU ═══════════════════════════

/**
 * 有上限的「见过的 id」集合（LRU）。
 *
 * 为什么需要：WS 帧在重连 / 重放时会重复投递；服务端也有唯一索引兜底，
 * 但在这里挡掉能省一次往返，也避免「同一句话被回两次」这种最难解释的现象。
 */
export class IdLru {
  private readonly order: string[] = [];
  private readonly seen = new Set<string>();

  private readonly capacity: number;

  constructor(capacity: number = 500) {
    if (capacity <= 0) {
      throw new Error("IdLru 的容量必须为正数");
    }

    this.capacity = capacity;
  }

  /** 见过就返回 `false`（= 应当丢弃），没见过则记下并返回 `true`。 */
  admit(id: string): boolean {
    if (!id) {
      return true; // 没有 id 时不去重（去重靠 id，不能靠猜）
    }

    if (this.seen.has(id)) {
      return false;
    }

    this.seen.add(id);
    this.order.push(id);

    while (this.order.length > this.capacity) {
      const evicted = this.order.shift();
      if (evicted !== undefined) {
        this.seen.delete(evicted);
      }
    }

    return true;
  }

  get size(): number {
    return this.seen.size;
  }
}

// ═══════════════════════════ ⑤ 互动通知（评论 / @） ═══════════════════════════

/**
 * `comment.notice` 帧类型（与 Server 侧 `DouyinFrameTypes.CommentNotice` 一字不差）。
 *
 * 为什么要有这一帧：`service=20003` 一直在到达，但以前只 `stats.interactions += 1` 就扔了，
 * 于是"有人在评论区 @ 了机器人"这件事**从来没有进过服务端**（BUG-07 的根因）。
 */
export const COMMENT_NOTICE_FRAME_TYPE = "comment.notice";

/**
 * `service=20003` 的 `notice_type`（真机实测：`docs/06-调研/抖音网页版底座实测.md` §5.3.2）。
 */
export const INTERACTION_NOTICE_TYPE = {
  /** 45：在评论里提到了你（`label=comment_at`）。 */
  mention: 45,
  /** 31：评论了你。 */
  comment: 31,
} as const;

/** 互动通知的语义（`comment.notice` 的 `data.kind`）。 */
export type InteractionNoticeKind = "at" | "comment" | "other";

/** 一条互动通知（归一化后的形状，也是单测的输入）。 */
export interface InteractionNotice {
  /** `at` = 提到了你（45）/ `comment` = 评论了你（31）/ `other` = 不认识的 notice_type。 */
  kind: InteractionNoticeKind;
  /** 评论 id：回评论要靠它定位那一条。 */
  commentId: string;
  /** 作品 id：读 / 回评论区都要它。 */
  itemId: string;
  /** 触发者 uid（**是不是自己交给上层判**：sidecar 不替服务端做这个决定）。 */
  fromUid?: string;
  /** 触发者昵称（实测字段名是 `title`）。 */
  title?: string;
  /** 已剥掉 `<b>` 等标签的正文。 */
  text: string;
  /** `notice_id_str`：有它就用它去重（比 comment_id 更精确）。 */
  noticeId?: string;
}

/**
 * `service=20003` 的 payload → 互动通知。
 *
 * @param raw 帧体：JSON 文本或已 `JSON.parse` 过的对象（两种都收，单测好写）
 * @returns 缺 `comment_id` 或缺 `item_id` 时返回 `null` —— 帧里缺 id 就是**不可用**：
 *   回不了评论、也定位不到作品，产出去只会让服务端拿着一串没用的字段
 */
export function parseInteractionNotice(raw: unknown): InteractionNotice | null {
  const record = typeof raw === "string" ? parseJsonRecord(raw) : asRecord(raw);
  if (!record) {
    return null;
  }

  // 平台字段是 snake_case；camelCase 一并收（与既有 media / comment 的容错口径一致）
  const commentId = str(record.comment_id) ?? str(record.commentId);
  const itemId = str(record.item_id) ?? str(record.itemId);
  if (!commentId || !itemId) {
    return null;
  }

  const noticeType = num(record.notice_type) ?? num(record.noticeType);
  const kind: InteractionNoticeKind =
    noticeType === INTERACTION_NOTICE_TYPE.mention
      ? "at"
      : noticeType === INTERACTION_NOTICE_TYPE.comment
        ? "comment"
        : "other";

  return {
    kind,
    commentId,
    itemId,
    fromUid: str(record.from_uid) ?? str(record.fromUid),
    title: str(record.title),
    // 实测 content 形如 `<b>提到了你：</b>@某人 测试`：标签必须在入库 / 进上下文前剥掉
    text: stripTags(str(record.content) ?? ""),
    noticeId: str(record.notice_id_str) ?? str(record.notice_id) ?? str(record.noticeId),
  };
}

/**
 * 互动通知的幂等键（页面重连 / 多次回调会把同一条重推一遍）。
 *
 * 优先级 `notice_id` → `comment_id` → `from_uid + 正文前 8 字`：
 * 前两个是平台自己的唯一 id，最后那条只是"别把明显重复的两条都转发"，
 * **宁可少去一次重**，也不要因为正文开头相同就把两条不同通知吃掉。
 */
export function noticeDedupeKey(notice: InteractionNotice): string {
  if (notice.noticeId) {
    return `n:${notice.noticeId}`;
  }

  if (notice.commentId) {
    return `c:${notice.commentId}`;
  }

  return `f:${notice.fromUid ?? "-"}:${notice.text.slice(0, 8)}`;
}

/** 互动通知 → `comment.notice` 帧（Server 侧 `DouyinProtocol.ParseCommentNotice` 解它）。 */
export function toCommentNoticeFrame(notice: InteractionNotice): Frame {
  return frame(COMMENT_NOTICE_FRAME_TYPE, {
    kind: notice.kind,
    commentId: notice.commentId,
    itemId: notice.itemId,
    fromUid: notice.fromUid,
    fromNickname: notice.title,
    text: notice.text,
    noticeId: notice.noticeId,
  });
}

/**
 * 剥掉正文里的 HTML 标签（实测只有 `<b>`，但改成 `<em>` / `<span>` 同样会来）。
 *
 * 同时把连续空白压成一个空格：标签被替换掉之后常留下多余空格。
 */
function stripTags(text: string): string {
  if (!text) {
    return "";
  }

  return decodeEntities(text.replace(/<[^>]*>/g, ""))
    .replace(/\s+/g, " ")
    .trim();
}

/** 少数几个实体会出现在平台文案里；认不出的原样留着（不猜）。 */
const HTML_ENTITIES: Record<string, string> = {
  "&nbsp;": " ",
  "&amp;": "&",
  "&lt;": "<",
  "&gt;": ">",
  "&quot;": '"',
  "&#39;": "'",
};

function decodeEntities(text: string): string {
  return text.replace(/&(nbsp|amp|lt|gt|quot|#39);/g, (entity) => HTML_ENTITIES[entity] ?? entity);
}

function parseJsonRecord(text: string): Record<string, unknown> | null {
  try {
    return asRecord(JSON.parse(text));
  } catch {
    return null;
  }
}

// ═══════════════════════════ 失败分类 ═══════════════════════════

/**
 * 失败码：服务端把它原样回填给模型（`ack.code`），便于「模型知道该不该重试」。
 *
 * - `auth`：登录态失效 / 被踢下线 —— 重试无用，要人扫码
 * - `risk`：风控拦截（滑块 / 频繁操作）—— 要冷却，不能立刻重试
 * - `not_found`：找不到会话 / 找不到输入框 —— 选择器或会话名不匹配
 * - `timeout`：页面动作超时
 * - `readback`：发出去但回读不一致（**不算成功**）
 * - `upload`：图片上传失败
 * - `bad_request`：帧本身不合法（session / 段）
 * - `page`：页面崩了 / 被关掉（会触发重建）
 */
export type FailureCode =
  | "auth"
  | "risk"
  | "not_found"
  | "timeout"
  | "readback"
  | "upload"
  | "bad_request"
  | "page"
  | "unknown";

export interface FailureInfo {
  code: FailureCode;
  message: string;
}

/** 把任意抛出物翻译成「码 + 一句人话」（中文，直接进日志与 ack）。 */
export function classifyFailure(error: unknown): FailureInfo {
  if (error instanceof OutboundError) {
    return { code: error.code, message: error.message };
  }

  const raw = error instanceof Error ? error.message : String(error);
  const message = raw.length > 400 ? `${raw.slice(0, 400)}…` : raw;

  const lower = message.toLowerCase();

  // ⚠️ 中文分支不能少：本 sidecar 自己的 `DouyinBrowser.page` 抛的就是中文
  // （「浏览器页面不可用（尚未启动或已崩溃）」）—— 漏了它，页面死了会被判成 unknown，
  // 自愈（只认 code=page）就永远不触发。
  if (
    /target (page|closed)|browser has been closed|has been closed|crash/i.test(lower) ||
    /页面不可用|页面被关闭|浏览器.*(不可用|已关闭|崩溃)|context 关闭/i.test(message)
  ) {
    return { code: "page", message: `页面不可用：${message}` };
  }

  if (/timeout|timed out|超时/i.test(lower)) {
    return { code: "timeout", message: `页面动作超时：${message}` };
  }

  if (/验证码|滑块|captcha|verify|风控|风险|频繁/i.test(message)) {
    return { code: "risk", message: `疑似风控拦截：${message}` };
  }

  if (/登录|扫码|未登录|login|session expired/i.test(message)) {
    return { code: "auth", message: `登录态异常：${message}` };
  }

  if (/找不到|未找到|no such|not found/i.test(message)) {
    return { code: "not_found", message };
  }

  if (/上传|upload/i.test(lower)) {
    return { code: "upload", message };
  }

  return { code: "unknown", message };
}

// ═══════════════════════════ 小工具 ═══════════════════════════

export function asRecord(value: unknown): Record<string, unknown> | null {
  return typeof value === "object" && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

export function str(value: unknown): string | undefined {
  if (typeof value === "string") {
    return value.length > 0 ? value : undefined;
  }

  if (typeof value === "number" && Number.isFinite(value)) {
    return String(value);
  }

  return undefined;
}

export function num(value: unknown): number | undefined {
  if (typeof value === "number" && Number.isFinite(value)) {
    return value;
  }

  if (typeof value === "string" && value.trim().length > 0) {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : undefined;
  }

  return undefined;
}

function toNumber(value: unknown): number | undefined {
  return num(value);
}

function firstNonEmpty(...values: (string | undefined)[]): string | undefined {
  for (const value of values) {
    if (value !== undefined && value.length > 0) {
      return value;
    }
  }

  return undefined;
}

function dedupe(values: string[]): string[] {
  return [...new Set(values)];
}

function isHighSurrogate(code: number): boolean {
  return code >= 0xd800 && code <= 0xdbff;
}

function isLowSurrogate(code: number): boolean {
  return code >= 0xdc00 && code <= 0xdfff;
}

/** 平台时间戳：毫秒 / 秒都见得到，按量级判（>= 1e11 视为毫秒）。 */
function normalizeEpochMs(raw: number): number {
  return raw >= 100_000_000_000 ? raw : raw * 1000;
}

function parseContentJson(raw: string | undefined): Record<string, unknown> {
  if (!raw) {
    return {};
  }

  try {
    return asRecord(JSON.parse(raw)) ?? {};
  } catch {
    // 不是 JSON：当成纯文本（旧协议里有直接放正文的情况）
    return { text: raw };
  }
}

/**
 * 媒体 URL（图片 / 语音共用）：`content.url.url_list` / `content.url_list` /
 * `content.url.uri` / `content.url` 四种形状都试一遍。
 *
 * 为什么合成一个：BUG-03 的修法就是"语音照图片那样把地址递出去"，
 * 复制一份一模一样的提取逻辑等于给以后留一个"只改了一边"的坑。
 * 抖音语音的真实 content 形状同样没有抓包样本，所以两边共用同一套形状猜测。
 */
function collectMediaUrls(content: Record<string, unknown>): string[] {
  const urls: string[] = [];

  const pushList = (value: unknown): void => {
    if (Array.isArray(value)) {
      for (const item of value) {
        const url = str(item);
        if (url && url.startsWith("http")) {
          urls.push(url);
        }
      }
    }
  };

  pushList(content.url_list);

  const url = asRecord(content.url);
  if (url) {
    pushList(url.url_list);
    const uri = str(url.uri);
    if (uri && uri.startsWith("http")) {
      urls.push(uri);
    }
  }

  const direct = str(content.url);
  if (direct && direct.startsWith("http")) {
    urls.push(direct);
  }

  return dedupe(urls);
}

/** #15：旧解析把缺字段、空对象和合法 JSON 标量全折成 {}。只限层解开 content 本身，不解析标题等自由文本。 */
function parseMediaEnvelope(raw: string | undefined): { content: Record<string, unknown>; shape: string } {
  if (raw === undefined || raw === "") {
    return { content: {}, shape: raw === undefined ? "missing" : "empty-string" };
  }
  let text = raw;
  for (let layer = 1; layer <= 3; layer += 1) {
    if (text.length > 256 * 1024) {
      return { content: {}, shape: `oversize@${layer}` };
    }
    let value: unknown;
    try {
      value = JSON.parse(text);
    } catch {
      return { content: {}, shape: layer === 1 ? "invalid-json" : `string@${layer - 1}` };
    }
    if (typeof value === "string") {
      text = value;
      continue;
    }
    const content = asRecord(value);
    if (content) {
      return { content, shape: `${Object.keys(content).length === 0 ? "empty-object" : "object"}@${layer}` };
    }
    const kind = Array.isArray(value) ? `array(${value.length})` : value === null ? "null" : typeof value;
    return { content: {}, shape: `${kind}@${layer}` };
  }
  return { content: {}, shape: "string-depth-limit" };
}

function isImageAddress(value: string): boolean {
  if (!/^https?:\/\/[^/\s]/.test(value) || !URL.canParse(value)) {
    return false;
  }
  const url = new URL(value);
  return !url.username && !url.password;
}

const WORK_ID_KEYS = new Set([
  "itemId", "item_id", "awemeId", "aweme_id", "awemeIdStr", "aweme_id_str", "noteId", "note_id", "videoId", "video_id",
]);
const SKIP_SHARE_KEYS = new Set(["user", "author", "sender", "avatar", "avatar_url", "sec_uid", "uid"]);

/** #15：只读卡片本身和 note_card 的直接字段；推荐作品、历史消息等子树既不参与取号也不参与冲突判定。 */
function collectNoteIds(content: Record<string, unknown>, ids: Set<string>): boolean {
  for (const card of [content, asRecord(content.note_card)]) {
    if (!card) {
      continue;
    }
    for (const key of WORK_ID_KEYS) {
      const value = card[key];
      if (typeof value === "number" && !Number.isSafeInteger(value)) {
        return false;
      }
      if (typeof value === "string" && /^\d{19}$/.test(value.trim())) {
        ids.add(value.trim());
      }
    }
    for (const value of [card.jump_url, card.url, card.share_url, card.shareUrl]) {
      if (typeof value !== "string") {
        continue;
      }
      const id = /^https?:\/\/(?:www\.)?douyin\.com\/(?:video|note)\/(\d{19})\/?(?:[?#]|$)/i.exec(value.trim())?.[1];
      if (id) {
        ids.add(id);
      }
    }
  }
  return ids.size <= 1;
}

function noteShareId(content: Record<string, unknown>): string | undefined {
  const ids = new Set<string>();
  return collectNoteIds(content, ids) ? ids.values().next().value : undefined;
}

const EXT_CARD_KEYS = new Set(["note_card", "share_card", "share_info", "aweme_info", "item_info", "card_info", "share_content"]);
const EXT_LINK_KEYS = new Set(["url", "jump_url", "share_url", "shareUrl", "aweme_url", "item_url"]);

/** 空正文图文分享：只信同帧明确作品字段，拒绝消息号、作者号及相互矛盾的卡片。 */
export function shareFromExt(ext: Record<string, string> | undefined): {
  itemId?: string;
  shape: string;
  conflict: boolean;
} {
  if (!ext) return { shape: "missing", conflict: false };

  const ids = new Set<string>();
  const fields: string[] = [];
  const keys: string[] = [];
  let otherKeys = 0;
  let count = 0;
  let remaining = 256 * 1024;
  for (const rawKey in ext) {
    if (!Object.hasOwn(ext, rawKey)) continue;
    // 扫描无法完成时不返回先遇到的候选，避免漏掉后面的冲突。
    if (++count > 128 || rawKey.length > 256) return { shape: "limit", conflict: true };
    const key = rawKey.replace(/^[as]:/, "");
    if (WORK_ID_KEYS.has(key) || EXT_CARD_KEYS.has(key) || EXT_LINK_KEYS.has(key) ||
      ["title", "desc", "text", "aweme_title", "aweme_desc", "uri", "oid", "skey", "md5", "data_size"].includes(key)) {
      if (keys.length < 12) keys.push(key);
    } else {
      otherKeys += 1;
    }
    const isCard = EXT_CARD_KEYS.has(key);
    const isLink = EXT_LINK_KEYS.has(key);
    if (!isCard && !isLink && !WORK_ID_KEYS.has(key)) continue;

    const raw = ext[rawKey];
    if (typeof raw !== "string" || (remaining -= raw.length) < 0) return { shape: "limit", conflict: true };
    const card = isCard ? parseMediaEnvelope(raw) : undefined;
    if (fields.length < 8) fields.push(`${key}:${card?.shape ?? "string"}`);
    if (!collectNoteIds(card?.content ?? { [isLink ? "url" : key]: raw }, ids)) {
      return { shape: `count=${count} [${fields.join(",")}]`, conflict: true };
    }
  }
  const shape = `count=${count} keys=[${keys.join(",")}] other=${otherKeys} [${fields.join(",")}]`;
  const itemId = ids.values().next().value;
  return itemId ? { itemId, shape, conflict: false } : { shape, conflict: false };
}

/**
 * 在 content 里深度找一个作品 id（19 位纯数字，或形如 `https://www.douyin.com/video|note/<19位>` 的链接）。
 *
 * 仅保留 105/8 的旧兼容逻辑，77 走 noteShareId 的限定路径。
 * 先按已知键名（itemId/item_id/...）找，找不到再递归（最多 4 层）兜底；只认 19 位纯数字 / 作品链接，
 * 不会把 10 位的用户 uid 或签名 URL 参数当成作品 id。
 */
function findAwemeIdDeep(value: unknown, depth = 0): string | undefined {
  if (depth > 4 || value === null || value === undefined) {
    return undefined;
  }

  if (typeof value === "string") {
    const trimmed = value.trim();
    if (/^\d{19}$/.test(trimmed)) {
      return trimmed;
    }
    const fromUrl = trimmed.match(/\/(?:video|note)\/(\d{19})/);
    return fromUrl?.[1];
  }

  if (Array.isArray(value)) {
    for (const item of value.slice(0, 8)) {
      const hit = findAwemeIdDeep(item, depth + 1);
      if (hit) {
        return hit;
      }
    }
    return undefined;
  }

  const rec = asRecord(value);
  if (!rec) {
    return undefined;
  }

  for (const key of WORK_ID_KEYS) {
    const hit = str(rec[key])?.trim();
    if (hit && /^\d{19}$/.test(hit)) {
      return hit;
    }
  }

  // 用户/作者/头像这些子树里没有作品 id，跳过省得误取
  for (const [key, child] of Object.entries(rec)) {
    if (SKIP_SHARE_KEYS.has(key)) {
      continue;
    }
    const hit = findAwemeIdDeep(child, depth + 1);
    if (hit) {
      return hit;
    }
  }
  return undefined;
}
// JSON 的键也可能是用户标识或完整 URL。只展示已知结构名，不输出任意动态键。
const SHAPE_KEYS = new Set([
  ...WORK_ID_KEYS, "url", "uri", "url_list", "preview", "image_url", "resource_url", "width", "height", "duration",
  "oid", "skey", "data_size", "md5", "cover_width", "cover_height", "from_gallery", "aweType", "jump_url", "note_card",
  "title", "desc", "text", "aweme_title", "aweme_desc",
]);

function shapeKeys(record: Record<string, unknown>): string[] {
  const keys: string[] = [];
  for (const key in record) {
    if (Object.hasOwn(record, key)) {
      keys.push(key);
      if (keys.length === 16) {
        break;
      }
    }
  }
  return keys.sort();
}

function shapeKey(key: string): string {
  return SHAPE_KEYS.has(key) ? key : "?";
}

function describeContentShape(content: Record<string, unknown>): string {
  const keys = shapeKeys(content);
  if (keys.length === 0) {
    return "keys=(empty)";
  }

  const parts = keys.map((key) => `${shapeKey(key)}:${describeValueType(content[key])}`);
  return `keys=${parts.join(", ")}`.slice(0, 512);
}

/** 单个值的类型描述（数组带上长度与元素类型；对象只列键名）。 */
function describeValueType(value: unknown, depth = 0): string {
  if (Array.isArray(value)) {
    const items: unknown[] = value;
    return items.length === 0 || depth >= 2
      ? `array(${items.length})`
      : `array(${items.length}) of ${describeValueType(items[0], depth + 1)}`;
  }

  const inner = asRecord(value);
  if (inner) {
    const keys = shapeKeys(inner).map(shapeKey);
    return keys.length > 0 ? `object{${keys.join(",")}}` : "object";
  }

  if (value === null) {
    return "null";
  }

  return typeof value;
}

/** 昵称：私信 content 里没有，靠 `display_name` / `nickname` 兜（多数情况为空，靠会话标题补）。 */
function senderNicknameOf(content: Record<string, unknown>): string | undefined {
  return firstNonEmpty(str(content.nickname), str(content.user_name));
}
