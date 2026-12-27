/** 评论请求的时间预算、重试边界和回读判据。只依赖注入的操作，不操作浏览器。 */
import { collapse, parseCommentBlock, pickCommentTarget, type CommentBlockSnapshot, type CommentTarget } from "./comment.js";

/** 帧到达时计算一次，给服务端回执留余量。 */
export function commentDeadline(timeoutMs?: number): number {
  const budget = timeoutMs !== undefined && Number.isFinite(timeoutMs) && timeoutMs > 0 ? timeoutMs : 180_000;
  // 正常预算给回执留 5 秒；配置允许的最小 5 秒预算只留 10%，避免起始即过期。
  return Date.now() + budget - Math.min(5_000, Math.floor(budget * 0.1));
}

/** 已经过提交边界时，超时也不能误报为未提交。 */
export class CommentFailure extends Error {
  constructor(readonly code: "timeout" | "submit" | "page", message: string) {
    super(message);
  }
}

/** 每个请求独占一个对象，重开标签页时也不重置提交标志或刷新次数。 */
export class CommentRequest {
  private started = false;
  private refreshed = false;

  constructor(readonly deadlineAt: number) {}

  get submitStarted(): boolean {
    return this.started;
  }

  /** 不把 0 传给 Playwright（0 表示无限等待）。 */
  remaining(cap = Number.MAX_SAFE_INTEGER): number {
    const ms = Math.min(cap, this.deadlineAt - Date.now());
    if (ms <= 0) {
      throw new CommentFailure("timeout", "评论操作已超过等待时限。");
    }
    return ms;
  }

  takeReload(): boolean {
    if (this.refreshed || this.remaining() < 5_000) return false;
    this.refreshed = true;
    return true;
  }

  /** 在派发唯一一次发送动作前同步调用，之后所有异常都只能核实，不能再发。 */
  beginSubmit(): void {
    this.remaining();
    if (this.started) throw this.uncertain();
    this.started = true;
  }

  uncertain(): CommentFailure {
    return new CommentFailure("submit", "已尝试提交，结果不确定。请先核实原评论，不要自动重发。");
  }

  /** 仅结束本请求的等待，不能取消其他调用者共享的重建。 */
  async within<T>(operation: () => Promise<T>): Promise<T> {
    let timer: ReturnType<typeof setTimeout> | undefined;
    try {
      const ms = this.remaining();
      const timeout = new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new CommentFailure("timeout", "评论操作已超过等待时限。")), ms);
      });
      return await Promise.race([operation(), timeout]);
    } finally {
      clearTimeout(timer);
    }
  }
}

/** 页面跳转会短暂销毁执行环境，不等于整个 context 已坏。 */
export function isCommentNavigation(error: unknown): boolean {
  return error instanceof Error && /Execution context was destroyed|frame was detached|ERR_ABORTED|interrupted by another navigation/i.test(error.message);
}

/** 旧代次错误只重开独立标签页，不回收已就绪的新浏览器。 */
export async function runCommentRequest<T>(
  request: CommentRequest,
  browser: {
    readonly generation: number;
    waitForRecycle(): Promise<void>;
    isBroken(): boolean;
    rebuild(): Promise<void>;
  },
  run: () => Promise<T>,
): Promise<T> {
  for (let attempt = 0; ; attempt += 1) {
    await request.within(() => browser.waitForRecycle());
    const generation = browser.generation;
    try {
      return await request.within(run);
    } catch (error) {
      if (request.submitStarted) throw request.uncertain();
      if (attempt > 0 || error instanceof CommentFailure) throw error;
      const closed = error instanceof Error && /Target .*closed|context .*closed|browser .*closed|page crashed|浏览器 context 不可用/i.test(error.message);
      if (!closed && !isCommentNavigation(error) && !browser.isBroken()) throw error;
      await request.within(() => browser.waitForRecycle());
      if (generation === browser.generation && browser.isBroken()) {
        await request.within(() => browser.rebuild());
      }
    }
  }
}

/** 评论 DOM 动作只允许在抖音官方站点执行，路径相同不算同源。 */
export const COMMENT_ORIGIN = "https://www.douyin.com";

/** modal 的作品号优先于背景页；禁止 URL 子串误命中别的作品，也拒绝其它源的同路径页面。 */
export function commentRoute(url: string, itemId: string): "video" | "note" | "modal" | null {
  const route = new URL(url);
  if (route.origin !== COMMENT_ORIGIN) return null;
  if (route.searchParams.has("modal_id")) return route.searchParams.get("modal_id") === itemId ? "modal" : null;
  const path = route.pathname.replace(/\/$/, "");
  if (path === `/video/${itemId}`) return "video";
  return path === `/note/${itemId}` ? "note" : null;
}

/** 传了 id 就只按 id 查；避免回退到相同文案的另一条评论。 */
export function strictCommentTarget(blocks: readonly (CommentBlockSnapshot & { parentId?: string | null })[], target: CommentTarget) {
  if (!target.commentId) {
    const result = pickCommentTarget(blocks, target);
    return { ...result, canSearch: result.index < 0 && result.notFound === true };
  }
  const id = target.commentId;
  const matches = blocks.filter((block) => block.ids.length === 1 && block.ids[0] === id && block.authorId !== id && block.parentId !== id);
  if (matches.length !== 1) {
    return { index: -1, matchedBy: null, canSearch: !matches.length, problem: matches.length ? "目标评论不唯一，已停止。" : "未找到指定评论，请先重新读取。" };
  }
  return { index: blocks.indexOf(matches[0]!), matchedBy: "id" as const, problem: null, canSearch: false };
}

/** 仅接受新增、同一父评论、自己发出且全文相符的回读记录。 */
export function confirmedEcho(
  blocks: readonly (CommentBlockSnapshot & { parentId?: string | null })[],
  before: ReadonlySet<string>,
  parentId: string | null,
  selfId: string | null,
  text: string,
): string | null {
  if (!selfId || !parentId) return null;
  for (const block of blocks) {
    if (block.parentId !== parentId || block.authorId !== selfId) continue;
    const comment = parseCommentBlock(block);
    if (comment?.id && comment.id !== parentId && !before.has(comment.id) && collapse(comment.text) === collapse(text)) {
      return comment.id;
    }
  }
  return null;
}
