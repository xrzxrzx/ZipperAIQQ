/**
 * 评论发布**接口路线**（2026-12-19 逆向得出）。
 *
 * 真相来自网页自己：在探针里点「回复」→ 输入 → 回车，`page.on("request")` 抓到
 *   POST https://www.douyin.com/aweme/v1/web/comment/publish?…（查询串里的 a_bogus / msToken 不是必须）
 *   form: aweme_id, text, reply_id, text_extra=[]（外加若干客户端计时字段，可省）
 *   headers: 普通 aweme 请求的 bd-ticket-guard-* 一组 + 两枚额外头
 *            x-secsdk-csrf-token、x-tt-session-dtrait
 *
 * 实验（探针，2026-12-19）：
 *   - 只带 referer/UA/content-type → 403；
 *   - comment/list 的头（只有 bd-ticket-guard-*）→ 403；
 *   - 再加上那两枚额外头 → 200，业务层通过（无效 aweme_id 回 status_code=3220）；
 *   - 用这套头对真实评论发了一条 → `status_code=0`，返回 comment.cid 与被回复的原评论。
 *
 * 所以 sidecar 不需要自己造签名：**旁听页面自己的请求**，攒齐「一组 aweme 头 + 两枚额外头」就能发。
 * 这与私信 `send-api.ts` 的「旁听页面请求拿模板」同一个思路。
 */
import type { BrowserContext, Request } from "playwright";

/** 发一条评论回复需要的输入。 */
export interface CommentPublishInput {
  /** 作品 id。 */
  awemeId: string;
  /** 回复正文。 */
  text: string;
  /** 被回复的那条评论的 id（互动事件里的 commentId）。 */
  replyId: string;
}

/** 接口发布的结果。 */
export interface CommentPublishOutcome {
  ok: boolean;
  /** 平台业务码（0 = 成功）；没拿到 JSON 时为 null。 */
  statusCode: number | null;
  /** 新评论的 cid（成功时有）。 */
  cid: string | null;
  /** 失败原因（人话）；成功为 null。 */
  error: string | null;
}

/** 发布用的 URL：只要设备/应用两个公共参数 + aweme_id；a_bogus/msToken 实测非必须。 */
export function buildCommentPublishUrl(awemeId: string): string {
  return `https://www.douyin.com/aweme/v1/web/comment/publish?device_platform=webapp&aid=6383&aweme_id=${encodeURIComponent(awemeId)}`;
}

/** 发布用的表单（与网页自己发的一致的最小子集）。 */
export function buildCommentPublishForm(input: CommentPublishInput): Record<string, string> {
  return {
    aweme_id: input.awemeId,
    text: input.text,
    reply_id: input.replyId,
    text_extra: "[]",
  };
}

/** 解析 `comment/publish` 的响应（HTTP 状态 + body 文本）→ 统一结果。 */
export function parseCommentPublishResponse(status: number, bodyText: string): CommentPublishOutcome {
  let data: unknown = null;
  try {
    data = JSON.parse(bodyText);
  } catch {
    data = null;
  }

  const obj = (data ?? {}) as { status_code?: unknown; comment?: { cid?: unknown } | null; status_msg?: unknown };
  const statusCode = typeof obj.status_code === "number" ? obj.status_code : null;
  const cid = typeof obj.comment?.cid === "string" && obj.comment.cid.length > 0 ? obj.comment.cid : null;

  if (status === 200 && statusCode === 0) {
    return { ok: true, statusCode, cid, error: null };
  }

  const detail = statusCode !== null
    ? `status_code=${statusCode}${typeof obj.status_msg === "string" && obj.status_msg ? `（${obj.status_msg.slice(0, 60)}）` : ""}`
    : `HTTP ${status} ${bodyText.slice(0, 80).replace(/\s+/g, " ")}`;
  return { ok: false, statusCode, cid: null, error: `评论发布接口拒绝：${detail}` };
}

/** 生产里不该带的头（伪头 / 逐请求 / 敏感）。 */
const DROP_HEADERS = new Set([
  "content-length", "host", "cookie", "accept-encoding", "connection", "te", "content-type",
]);

/**
 * 旁听页面自己的请求，攒发布所需的头：
 *   - `bd-ticket-guard-*` 一组：取任意一条 `www.douyin.com/aweme/...` 请求的；
 *   - `x-secsdk-csrf-token`、`x-tt-session-dtrait`：页面正常浏览时的其它 POST（passport / stats …）就带，见谁收谁。
 */
export class CommentPublishHeaders {
  private readonly attached = new WeakSet<BrowserContext>();
  private base: Record<string, string> | null = null;
  private csrf: string | null = null;
  private dtrait: string | null = null;

  attach(context: BrowserContext): void {
    if (this.attached.has(context)) {
      return;
    }

    this.attached.add(context);
    context.on("request", (request) => {
      void this.observe(request);
    });
  }

  /** 是否已经攒齐三样头。 */
  get ready(): boolean {
    return this.base !== null && this.csrf !== null && this.dtrait !== null;
  }

  /** 缺什么（日志/人话）。 */
  get missing(): string[] {
    const gaps: string[] = [];
    if (!this.base) gaps.push("bd-ticket-guard-*（任意 aweme 请求）");
    if (!this.csrf) gaps.push("x-secsdk-csrf-token");
    if (!this.dtrait) gaps.push("x-tt-session-dtrait");
    return gaps;
  }

  private async observe(request: Request): Promise<void> {
    try {
      const url = request.url();
      if (!url.startsWith("https://www.douyin.com/")) {
        return;
      }

      const all = await request.allHeaders();
      const lower: Record<string, string> = {};
      for (const [key, value] of Object.entries(all)) {
        lower[key.toLowerCase()] = value;
      }

      if (lower["x-secsdk-csrf-token"]) this.csrf = lower["x-secsdk-csrf-token"];
      if (lower["x-tt-session-dtrait"]) this.dtrait = lower["x-tt-session-dtrait"];
      if (lower["bd-ticket-guard-client-data"] && /\/aweme\/v\d+\/web\//.test(url)) {
        const base: Record<string, string> = {};
        for (const [key, value] of Object.entries(lower)) {
          if (key.startsWith(":") || DROP_HEADERS.has(key)) continue;
          base[key] = value;
        }
        this.base = base;
      }
    } catch {
      // 旁听失败不影响任何事：头不全时调用方会退回 DOM 路径
    }
  }

  /** 组出一次 publish 要带的头；没攒齐返回 null。 */
  buildHeaders(videoUrl: string): Record<string, string> | null {
    if (!this.base || !this.csrf || !this.dtrait) {
      return null;
    }

    return {
      ...this.base,
      "content-type": "application/x-www-form-urlencoded",
      origin: "https://www.douyin.com",
      referer: videoUrl,
      "x-secsdk-csrf-token": this.csrf,
      "x-tt-session-dtrait": this.dtrait,
    };
  }
}

/**
 * 用页面旁听来的头调用评论发布接口，真正发出一条回复。
 *
 * @throws 不抛：网络/解析问题都折成 `{ ok:false, error }`，让调用方决定是否退回 DOM。
 */
export async function publishCommentReply(
  context: BrowserContext,
  headers: CommentPublishHeaders,
  input: CommentPublishInput,
  timeoutMs = 30_000,
): Promise<CommentPublishOutcome> {
  const videoUrl = `https://www.douyin.com/video/${input.awemeId}`;
  const built = headers.buildHeaders(videoUrl);
  if (!built) {
    return {
      ok: false, statusCode: null, cid: null,
      error: `页面请求头还没攒齐（缺：${headers.missing.join("、")}）`,
    };
  }

  try {
    const response = await context.request.post(buildCommentPublishUrl(input.awemeId), {
      headers: built,
      form: buildCommentPublishForm(input),
      timeout: Math.min(Math.max(timeoutMs, 5_000), 60_000),
      failOnStatusCode: false,
    });
    return parseCommentPublishResponse(response.status(), await response.text());
  } catch (error) {
    return {
      ok: false, statusCode: null, cid: null,
      error: `评论发布接口请求失败：${error instanceof Error ? error.message : String(error)}`,
    };
  }
}
