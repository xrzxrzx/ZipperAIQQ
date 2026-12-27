/**
 * Chromium 生命周期（**唯一**碰 Playwright 启动 / 关闭的地方）。
 *
 * 职责：
 *   ① 持久 profile 的启动与关闭（登录态就在 profile 里，不开新窗口就不能丢）
 *   ② 登录态判定（cookie 白名单）与自身 uid 探测
 *   ③ 二维码截图（复用 Server 已有的 `login.qr` 帧，客户端零改动）
 *   ④ 常驻回收（每 `recycleHours` 或渲染堆超阈值重建 context）与 crash 自愈
 *   ⑤ WebSocket 监听挂载点（入站旁听由 `inbound.ts` 注册）
 *
 * 为什么回收而不是重启进程：Server 侧只认 `/ws/channel` 连接，
 * 浏览器重建不影响那条连接 —— 重建期间 ack 会失败但不会把通道也带走（实施方案 T1.7）。
 *
 * **崩溃自愈（BUG-11，2026-12-13 真机证据）**：页面 crash / context 意外关闭之后
 * 原本只把状态标成 `crashed` 就结束了 —— `main.ts` 的体检又用
 * `if (!browser.isStarted) return` 早退（context 关闭时 `isStarted` 已经是 false），
 * 于是「crashed → 重建」那条分支永远走不到，sidecar 变成"进程活着、通道哑着"，
 * 只能等外部把它重新拉起来（真机：约 4 分钟后才被拉起）。
 * 现在改成**进程内自愈**：崩溃事件直接排一次重建（指数退避），
 * 连续失败 `MAX_REBUILD_FAILURES` 次才放弃并把决定交给调用方（`onFatal`）。
 */

import { readFileSync } from "node:fs";
import { chromium, type BrowserContext, type Page } from "playwright";
import { SITE } from "./site.js";
import type { QrBox } from "./site.js";

// 退避曲线与放弃阈值放在 backoff.ts：本文件 import 了 playwright，
// 留在本文件里 `node --test` 根本 import 不进来（Node 类型剥离不把 .js 解析成 .ts），
// 等于这条曲线没有单测。需要时直接从 backoff.ts 导入。
import { MAX_REBUILD_FAILURES, rebuildDelayMs } from "./backoff.js";

/** 浏览器运行参数（来自 sidecar `config.json` 的 `douyin.*`）。 */
export interface BrowserOptions {
  /** `storage-state.json` 路径（启动时恢复登录 cookie，profile 丢了也不怕）。 */
  storageStatePath?: string;
  /** Chromium 持久 profile 目录（登录态的唯一载体，**必须备份、绝不入库**）。 */
  profileDir: string;
  /** 无头模式。计划任务以 SYSTEM 身份运行，没有交互桌面 → 只能 true。 */
  headless: boolean;
  /** 视口（固定值：布局相关选择器依赖它，见 `site.ts`）。 */
  viewport: { width: number; height: number };
  /** 多久回收一次 context（小时）。0 = 不按时间回收。 */
  recycleHours: number;
  /**
   * **渲染进程 JS 堆**超过这个值就提前回收（MB）。0 = 不按内存回收。
   *
   * ⚠️ 这是 `Performance.getMetrics → JSHeapUsedSize`，**不是**进程总内存
   * （PoC 测的「单实例 ≈800 MB」是 5 个子进程的 RSS 之和）。
   * 两者量级不同，所以阈值不能照抄 800 —— 实测一个私信页的 JS 堆通常 100~300 MB。
   * 主守卫是 `recycleHours`（6h 定时），这个只是"某天页面吃爆了"的兜底。
   */
  maxJsHeapMb: number;
  /** 用户代理（默认伪装成常规桌面 Chrome；网页版对非常规 UA 更敏感）。 */
  userAgent: string;
}

/** 浏览器对外播报的状态（进 `browser.state` 帧）。 */
export interface BrowserStateSnapshot {
  /** `ok` 可用 / `recycling` 正在重建 / `crashed` 崩了 / `closed` 已关。 */
  page: "ok" | "recycling" | "crashed" | "closed" | "unknown";
  memoryMb: number;
  lastAction: string;
  /** 上次回收 / 崩溃的原因（排查用）。 */
  note?: string;
}

/** 日志口子（与既有 sidecar 同风格：`info/warn/debug/error`）。 */
export interface BrowserLogger {
  info(message: string): void;
  warn(message: string): void;
  debug(message: string): void;
  error(message: string): void;
}

/** 登录态 cookie（**只用这三个判**：`passport_csrf_token` 匿名也有，判它会误判已登录）。 */
export const SESSION_COOKIES = ["sessionid", "sessionid_ss", "sid_tt"] as const;

/** 浏览器封装的构造参数。 */
export interface DouyinBrowserOptions {
  options: BrowserOptions;
  log: BrowserLogger;
  /** 状态变化回调（`browser.state` 帧的来源）。 */
  onState: (state: BrowserStateSnapshot) => void;
  /**
   * 自愈成功之后的通知（调用方据此把"私信会话"重新点开：
   * 停在列表页时抖音不往 WS 推消息，重建 context 会让订阅一起丢）。
   */
  onRebuilt?: (page: Page) => void | Promise<void>;
  /**
   * 自愈彻底失败（连续 `MAX_REBUILD_FAILURES` 次重建都没成）时的通知。
   *
   * 退出与否**由调用方决定**：这里只报"我放弃了 + 为什么"，
   * 不在生命周期模块里直接 `process.exit`（否则单测也会被带走）。
   */
  onFatal?: (message: string) => void;
}

/** Chromium 生命周期管理器。 */
export class DouyinBrowser {
  private readonly options: BrowserOptions;
  private readonly log: BrowserLogger;
  private readonly onState: (state: BrowserStateSnapshot) => void;
  private readonly onRebuilt: ((page: Page) => void | Promise<void>) | undefined;
  private readonly onFatal: ((message: string) => void) | undefined;

  private context: BrowserContext | null = null;
  /** 关闭未确认的实例仍可能占用 profile，隔离保存直到 close 成功或收到关闭事件。 */
  private retiring: BrowserContext | null = null;
  private closing: Promise<void> | null = null;
  private chatPage: Page | null = null;
  private startedAt = 0;
  private state: BrowserStateSnapshot = { page: "unknown", memoryMb: 0, lastAction: "启动中" };

  /** 页面创建回调（入站监听要往每个新页面上挂 WebSocket 钩子）。 */
  private pageHooks: ((page: Page) => void)[] = [];

  private recycleTimer: ReturnType<typeof setInterval> | null = null;
  private starting: Promise<void> | null = null;
  private recycling: Promise<void> | null = null;
  private readyGeneration = 0;

  /** 崩溃自愈：连续失败计数（成功一次立刻归零）。 */
  private rebuildFailures = 0;

  /** 已排期的重建定时器（同一时刻只允许一个在等）。 */
  private rebuildTimer: ReturnType<typeof setTimeout> | null = null;

  /** 重建时要打开的页面（最近一次 `ensureChatPage` 的目标）。 */
  private rebuildUrl: string = SITE.chatUrl;

  /** 正在 `stop()`：此后任何"意外关闭"都不再排重建。 */
  private stopping = false;

  constructor(params: DouyinBrowserOptions) {
    this.options = params.options;
    this.log = params.log;
    this.onState = params.onState;
    this.onRebuilt = params.onRebuilt;
    this.onFatal = params.onFatal;
  }

  /** 当前私信页；没有就抛错（调用方会转成 `page` 类失败）。 */
  get page(): Page {
    if (!this.chatPage || this.chatPage.isClosed()) {
      throw new Error("浏览器页面不可用（尚未启动或已崩溃）");
    }

    return this.chatPage;
  }

  /**
   * 当前浏览器 context（出站 HTTP API 要用它的 `request`：共享 cookie、不受页面 CORS 限制）。
   *
   * 为什么要绕开页面：页面内 `fetch`/`XHR` 到 imapi 会被安全 SDK 拦成 `Failed to fetch`，
   * 而 `context.request` 走的是 Playwright 自己的网络栈（同一份 cookie），实测 200。
   */
  get browserContext(): BrowserContext {
    if (!this.context) {
      throw new Error("浏览器 context 不可用（尚未启动或已崩溃）");
    }

    return this.context;
  }

  /** 是否已启动。 */
  get isStarted(): boolean {
    return this.context !== null;
  }

  /** 初始代次为 0；只在新 context 的目标页就绪后递增。 */
  get generation(): number {
    return this.readyGeneration;
  }

  /** 等待正在执行的回收；不发起新回收，也不取消其他等待者的任务。 */
  async waitForRecycle(): Promise<void> {
    this.assertRunning();
    while (this.recycling) {
      await this.recycling;
      this.assertRunning();
    }
  }

  private assertRunning(): void {
    if (this.stopping) {
      throw new Error("浏览器已停止，取消启动或重建");
    }
  }

  private isPageUsable(page: Page): boolean {
    return this.page === page && this.current.page !== "crashed" && !page.isClosed();
  }

  /**
   * 请求一次自愈重建（幂等：已有排期 / 正在重建 / 已停服时什么都不做）。
   *
   * 给调用方的两个入口用：启动失败（`main.ts` 的 catch）与体检发现"浏览器不在"。
   * 为什么不让调用方自己 `recycle`：重建要有**指数退避 + 连续失败上限**，
   * 那套状态只在这里维护一份，两个入口各自 recycle 会叠着重建。
   */
  requestRebuild(reason: string): void {
    if (this.stopping) {
      return;
    }

    this.scheduleRebuild(reason);
  }

  /** 当前状态快照。 */
  get current(): BrowserStateSnapshot {
    return this.state;
  }

  /** 注册「新页面创建」钩子（在每次启动 / 重建后依然有效）。 */
  onPage(handler: (page: Page) => void): void {
    this.pageHooks.push(handler);
  }

  /** 启动（幂等：已启动则直接返回）。 */
  async start(): Promise<void> {
    while (this.recycling) {
      await this.waitForRecycle();
    }
    await this.ensureStarted();
  }

  private ensureStarted(): Promise<void> {
    this.assertRunning();
    if (this.retiring || this.closing) {
      throw new Error("旧浏览器尚未确认关闭，暂停启动新实例");
    }
    if (this.starting) {
      return this.starting;
    }
    if (this.context) {
      return Promise.resolve();
    }
    this.starting = this.launch().finally(() => {
      this.starting = null;
    });
    return this.starting;
  }

  private async launch(): Promise<void> {
    this.log.info(`启动 Chromium（profile=${this.options.profileDir} headless=${this.options.headless}）`);

    const context = await chromium.launchPersistentContext(this.options.profileDir, {
      headless: this.options.headless,
      viewport: this.options.viewport,
      locale: "zh-CN",
      userAgent: this.options.userAgent,
      // 关掉最明显的自动化特征（不追求"完美隐身"，只是别一眼被认出来）
      // 另外三条是**入站可靠性**的关键：后台/不可见页面会被 Chromium 节流，
      // 页面被节流后抖音可能退成 HTTP 轮询、不往 WS 推消息（入站就哑了）。
      args: [
        "--disable-blink-features=AutomationControlled",
        "--no-first-run",
        "--disable-background-timer-throttling",
        "--disable-renderer-backgrounding",
        "--disable-backgrounding-occluded-windows",
      ],
      timeout: 60_000,
    });

    if (this.stopping) {
      await context.close();
      this.assertRunning();
    }
    this.context = context;
    context.on("close", () => {
      if (this.retiring === context) {
        this.retiring = null;
        return;
      }
      // 主动 stop() 时也会走到这里：只在 unexpected 时标 crashed
      if (this.context === context) {
        this.log.warn("浏览器 context 意外关闭");
        this.context = null;
        this.chatPage = null;
        this.handleUnexpectedLoss("context 关闭", "context 意外关闭");
      }
    });

    // 用落盘的 storage-state 恢复登录态：profile 的 cookie 库在硬杀/重建后经常丢
    // （2026-11-22 真机：重建后页面回到扫码弹窗，入站 WS 从此不建立，消息全收不到）。
    await this.restoreStorageState();

    const page = context.pages()[0] ?? (await context.newPage());
    this.assertRunning();
    if (this.context !== context || page.isClosed()) {
      throw new Error("浏览器初始化期间页面已关闭");
    }
    this.attachPage(page);
    this.chatPage = page;
    this.startedAt = Date.now();

    if (!this.recycling) {
      this.update({ page: "ok", lastAction: "已启动" });
    }
    this.startRecycleTimer();
  }

  /**
   * 打开（或复用）某个页面。
   *
   * ⚠️ 判据是「当前页 **是不是目标页**」，不是「当前页是不是 /chat」：
   * 后者会让"页面停在 /chat、票据过期需要重新扫码"这个**主场景**永远去不了首页，
   * 而登录二维码只存在于首页的登录弹窗里（审查 T-2）。
   */
  async ensureChatPage(url: string): Promise<Page> {
    while (this.recycling) {
      await this.waitForRecycle();
    }
    return this.openPage(url, false);
  }

  // 重建内部不能走公共入口，否则会等待自己。
  private async openPage(url: string, rebuilding: boolean): Promise<Page> {
    await this.ensureStarted();
    if (!rebuilding && this.recycling) {
      return this.ensureChatPage(url);
    }

    // 记住目标页：崩溃自愈时要回到同一个页面（否则重建后停在 about:blank）
    this.rebuildUrl = url;

    const page = this.page;
    const needsNavigation = !samePage(page.url(), url);
    if (needsNavigation) {
      await page.goto(url, { waitUntil: "domcontentloaded", timeout: 60_000 });
    }
    // 持久 profile 恢复的标签可能 URL 已匹配但 DOM 仍是空白；同址只免导航，不免重建验收。
    if (rebuilding || needsNavigation) {
      // 等"能用的证据"而不是死等 5 秒：输入框 / 二维码画布 / 首屏内容任一出现即算就绪。
      // 固定 sleep 会把 A-1 的「2 秒出码」直接顶掉（审查 P1-7）。
      await page
        .waitForFunction(
          () =>
            document.readyState === "complete" &&
            (Boolean(document.querySelector('textarea, [contenteditable="true"]')) ||
              Boolean(document.querySelector("canvas, img"))),
          undefined,
          { timeout: 20_000 },
        )
        .catch((error: unknown) => {
          if (rebuilding) {
            throw error;
          }
          // 等不到就绪证据不能静默：慢加载会在后面以"找不到元素"的形式炸，排查绕一大圈
          this.log.warn(`页面 ${targetPathOf(url)} 20 秒内没有就绪证据，继续尝试`);
        });
    }

    // 把页面提到前台：隐藏页面会收不到 WS 推送（实测入站哑掉时加这一条）
    await page.bringToFront().catch(() => undefined);

    this.assertRunning();
    if (this.page !== page || this.state.page === "crashed") {
      throw new Error("打开目标页期间浏览器页面失效");
    }
    if (!this.recycling) {
      this.update({ page: "ok", lastAction: `打开 ${targetPathOf(url)}` });
    }
    return page;
  }

  /** 重建 context（profile 保留，登录态不丢）。 */
  recycle(reason: string, url: string): Promise<void> {
    return this.beginRecycle(reason, url, false);
  }

  private beginRecycle(reason: string, url: string, fromWatchdog: boolean): Promise<void> {
    if (this.stopping) {
      return Promise.reject(new Error("浏览器已停止，取消重建"));
    }
    if (this.recycling) {
      return this.recycling;
    }
    this.clearRebuildTimer();
    // 先登记再触发状态回调，防止回调同步重入时开第二轮。
    const task = Promise.resolve().then(() => this.recycleOnce(reason, url)).finally(() => {
      if (this.recycling === task) {
        this.recycling = null;
      }
    });
    this.recycling = task;
    // 定时器自愈自行计数并排期；手动回收失败也要把恢复交还看护。
    if (!fromWatchdog) {
      void task.catch(() => this.scheduleRebuild("主动回收失败"));
    }
    return task;
  }

  private async recycleOnce(reason: string, url: string): Promise<void> {
    this.assertRunning();
    this.log.warn(`回收浏览器：${reason}`);
    this.update({ page: "recycling", lastAction: "回收重建", note: reason });
    try {
      await this.starting;
      await this.closeContext();
      this.assertRunning();
      const page = await this.openPage(url, true);
      this.assertRunning();
      if (!this.isPageUsable(page)) {
        throw new Error("重建期间浏览器页面失效");
      }
      // 恢复私信订阅是重建的一部分：要等它完成（失败则整轮回调失败），调用方才能继续。
      await this.onRebuilt?.(page);
      this.assertRunning();
      if (!this.isPageUsable(page)) {
        throw new Error("恢复入站订阅期间浏览器页面失效");
      }
      this.readyGeneration += 1;
      this.log.info("浏览器已重建");
      this.update({ page: "ok", lastAction: "已重建", note: reason });
      this.rebuildFailures = 0;
    } catch (error) {
      if (this.context) {
        await this.closeContext().catch(() => this.log.warn("重建失败后清理浏览器失败"));
      }
      if (this.stopping) {
        throw error;
      }
      const message = error instanceof Error ? error.message : String(error);
      this.log.error(`浏览器重建失败：${message}`);
      this.update({ page: "crashed", lastAction: "重建失败", note: message });
      throw error;
    }
  }

  /** 抓登录二维码（返回 PNG 字节；找不到返回 `null`，不抛 —— 二维码还没渲染是常态）。 */
  async captureQrPng(box: QrBox): Promise<Buffer | null> {
    const page = this.page;
    try {
      return await page.screenshot({
        clip: {
          x: Math.max(0, box.x - 6),
          y: Math.max(0, box.y - 6),
          width: box.width + 12,
          height: box.height + 12,
        },
        type: "png",
      });
    } catch (error) {
      this.log.debug(`二维码截图失败：${error instanceof Error ? error.message : String(error)}`);
      return null;
    }
  }

  /** 当前已有的登录 cookie 名（空数组 = 未登录）。 */
  async sessionCookieNames(): Promise<string[]> {
    if (!this.context) {
      return [];
    }

    const cookies = await this.context.cookies("https://www.douyin.com");
    return cookies
      .filter(
        (cookie) =>
          (SESSION_COOKIES as readonly string[]).includes(cookie.name) &&
          Boolean(cookie.value) &&
          cookie.value.length > 10,
      )
      .map((cookie) => cookie.name);
  }

  /** 是否已登录。 */
  async isLoggedIn(): Promise<boolean> {
    return (await this.sessionCookieNames()).length > 0;
  }

  /**
   * 探测自己的 uid。
   *
   * 两条路：① 页面上下文直接 fetch `/aweme/v1/web/user/profile/self/`（带着登录 cookie）；
   * ② 退到 cookie（`uid_tt` / `uid_tt_ss` 里就是登录用户的数字 uid）。
   * 都拿不到返回 `null` —— 服务端会保留 `unknown`，**不编一个假 uid**。
   */
  async selfUid(): Promise<string | null> {
    if (!this.context) {
      return null;
    }

    try {
      const fromApi = await this.page.evaluate(async () => {
        try {
          const response = await fetch(`${location.origin}/aweme/v1/web/user/profile/self/`, {
            credentials: "include",
          });
          const text = await response.text();
          const data = JSON.parse(text) as { user?: { uid?: string }; user_uid?: string };
          return data.user?.uid ?? data.user_uid ?? null;
        } catch {
          return null;
        }
      });

      if (fromApi) {
        return String(fromApi);
      }
    } catch (error) {
      this.log.debug(`探测 selfUid 的接口调用失败：${error instanceof Error ? error.message : String(error)}`);
    }

    const cookies = await this.context.cookies("https://www.douyin.com");
    for (const name of ["uid_tt", "uid_tt_ss"]) {
      const hit = cookies.find((cookie) => cookie.name === name && cookie.value);
      if (hit) {
        const digits = hit.value.match(/\d{6,}/);
        if (digits) {
          return digits[0] ?? null;
        }
      }
    }

    return null;
  }

  /** 渲染堆占用（MB）。拿不到返回 0（调用方按"未知"处理，不据此回收）。 */
  async heapMb(): Promise<number> {
    const page = this.chatPage;
    if (!page || page.isClosed()) {
      return 0;
    }

    try {
      const session = await page.context().newCDPSession(page);
      const metrics = (await session.send("Performance.getMetrics")) as {
        metrics: { name: string; value: number }[];
      };
      await session.detach();

      const used = metrics.metrics.find((metric) => metric.name === "JSHeapUsedSize")?.value ?? 0;
      return Math.round(used / 1024 / 1024);
    } catch {
      return 0;
    }
  }

  /**
   * 把 `storage-state.json` 里的 cookie 灌回 context。
   *
   * 为什么要它：登录态存在两处 —— Chromium profile 的 Cookies 库、以及我们另存的 JSON。
   * profile 库在进程被硬杀或 context 重建时容易丢，JSON 是兜底；谁新谁赢（这里直接覆盖）。
   * 文件不存在/读坏都只记一条 warn，不影响启动。
   */
  private async restoreStorageState(): Promise<void> {
    const path = this.options.storageStatePath;
    if (!path || !this.context) {
      return;
    }

    try {
      const raw = readFileSync(path, "utf8");
      const parsed = JSON.parse(raw) as { cookies?: unknown[] };
      const cookies = Array.isArray(parsed.cookies) ? parsed.cookies : [];
      if (cookies.length === 0) {
        return;
      }

      await this.context.addCookies(cookies as Parameters<BrowserContext["addCookies"]>[0]);
      this.log.info(`已从 storage-state 恢复登录 cookie（${cookies.length} 条）`);
    } catch (error) {
      this.log.warn(
        `storage-state 不可用（${path}）：${error instanceof Error ? error.message : String(error)}`,
      );
    }
  }

  /** 停止（关进程，不改 profile）。 */
  async stop(): Promise<void> {
    // 先立旗：停止过程中的 context / page 关闭事件不许再排重建（否则会边关边起）
    this.stopping = true;
    this.clearRebuildTimer();
    this.stopRecycleTimer();
    await this.closeContext().catch(() => this.log.warn("停机时关闭浏览器失败"));
    await Promise.allSettled([this.recycling, this.starting]);
    this.update({ page: "closed", lastAction: "已停止" });
  }

  // ─────────────────────────── 内部 ───────────────────────────

  private attachPage(page: Page): void {
    for (const hook of this.pageHooks) {
      try {
        hook(page);
      } catch (error) {
        this.log.warn(`挂载页面钩子失败：${error instanceof Error ? error.message : String(error)}`);
      }
    }

    page.on("crash", () => {
      if (this.chatPage !== page) {
        return;
      }
      this.log.error("页面崩溃（crash）");
      this.handleUnexpectedLoss("页面崩溃", "page crash");
    });

    page.on("close", () => {
      if (this.chatPage === page) {
        this.chatPage = null;
        this.log.warn("私信页被关闭");
        this.handleUnexpectedLoss("页面被关闭", "page closed");
      }
    });
  }

  /**
   * 页面 / context 意外消失的统一入口（crash、页面被关、context 被关）。
   *
   * 三件事：标状态（`browser.state` 帧会把它带回服务端）→ 排一次重建 → 不退出进程。
   */
  private handleUnexpectedLoss(action: string, note: string): void {
    this.update({ page: "crashed", lastAction: action, note });
    this.scheduleRebuild(note);
  }

  /** 排一次重建（指数退避；已有排期 / 正在重建 / 已停服时什么都不做）。 */
  private scheduleRebuild(reason: string): void {
    if (this.stopping || this.rebuildTimer !== null || this.recycling) {
      return;
    }

    if (this.rebuildFailures >= MAX_REBUILD_FAILURES) {
      // 已经放弃过了：不再排期，也不再刷日志（上一条 FATAL 已经把原因说清楚了）
      return;
    }

    const delayMs = rebuildDelayMs(this.rebuildFailures);
    this.log.warn(
      `将在 ${Math.round(delayMs / 1000)} 秒后重建浏览器（原因：${reason}；已连续失败 ${this.rebuildFailures} 次）`,
    );

    this.rebuildTimer = setTimeout(() => {
      this.rebuildTimer = null;
      void this.rebuildNow(reason);
    }, delayMs);
  }

  private clearRebuildTimer(): void {
    if (this.rebuildTimer !== null) {
      clearTimeout(this.rebuildTimer);
      this.rebuildTimer = null;
    }
  }

  /** 真正重建一次：成功就归零并通知调用方，失败就累加计数、继续排下一轮。 */
  private async rebuildNow(reason: string): Promise<void> {
    if (this.stopping) {
      return;
    }

    try {
      await this.beginRecycle(`自愈：${reason}`, this.rebuildUrl, true);
      this.log.info(`崩溃自愈完成（${reason}），浏览器已重建并打开私信页`);
    } catch (error) {
      if (this.stopping) {
        return;
      }
      const message = error instanceof Error ? error.message : String(error);
      this.rebuildFailures += 1;
      this.log.error(`浏览器自愈第 ${this.rebuildFailures} 次失败：${message}`);

      if (this.rebuildFailures >= MAX_REBUILD_FAILURES) {
        // 放弃自愈：这里不 exit（单测也会被带走），把决定权交给调用方
        const fatal =
          `浏览器连续 ${MAX_REBUILD_FAILURES} 次重建失败，放弃自愈（最后一次原因：${message}）`;
        this.log.error(`[FATAL] ${fatal}`);
        this.onFatal?.(fatal);
        return;
      }

      this.scheduleRebuild(reason);
    }
  }

  private closeContext(): Promise<void> {
    if (this.closing) {
      return this.closing;
    }
    const context = this.retiring ?? this.context;
    if (!context) {
      return Promise.resolve();
    }
    this.retiring = context;
    this.context = null;
    this.chatPage = null;
    this.closing = Promise.resolve()
      .then(() => context.close())
      .then(() => {
        if (this.retiring === context) {
          this.retiring = null;
        }
      })
      .finally(() => { this.closing = null; });
    return this.closing;
  }

  private startRecycleTimer(): void {
    this.stopRecycleTimer();

    const hours = this.options.recycleHours;
    const maxHeap = this.options.maxJsHeapMb;
    if (hours <= 0 && maxHeap <= 0) {
      return;
    }

    // 每 15 分钟检查一次：时间到 / 内存超阈值就重建 context
    this.recycleTimer = setInterval(() => {
      void this.checkRecycle();
    }, 15 * 60 * 1000);
  }

  private stopRecycleTimer(): void {
    if (this.recycleTimer) {
      clearInterval(this.recycleTimer);
      this.recycleTimer = null;
    }
  }

  private async checkRecycle(): Promise<void> {
    if (!this.context || this.recycling || this.stopping) {
      return;
    }

    const context = this.context;
    const hours = this.options.recycleHours;
    const maxHeap = this.options.maxJsHeapMb;
    const ageHours = (Date.now() - this.startedAt) / 3_600_000;
    const heap = maxHeap > 0 ? await this.heapMb() : 0;
    if (this.context !== context || this.recycling || this.stopping) {
      return;
    }

    this.update({ memoryMb: heap });

    if (hours > 0 && ageHours >= hours) {
      await this.recycle(`运行 ${ageHours.toFixed(1)}h 达到 ${hours}h`, SITE.chatUrl).catch(
        () => undefined,
      );
      return;
    }

    if (maxHeap > 0 && heap >= maxHeap) {
      await this.recycle(`渲染堆 ${heap}MB 达到 ${maxHeap}MB`, SITE.chatUrl).catch(
        () => undefined,
      );
    }
  }

  private update(patch: Partial<BrowserStateSnapshot>): void {
    this.state = { ...this.state, ...patch };
    try {
      this.onState(this.state);
    } catch (error) {
      this.log.debug(`播报 browser.state 失败：${error instanceof Error ? error.message : String(error)}`);
    }
  }
}

/** 两个 URL 是否同一个页面（同源 + 同路径；忽略 query / hash）。 */
function samePage(current: string, target: string): boolean {
  try {
    const a = new URL(current);
    const b = new URL(target);
    return a.origin === b.origin && a.pathname === b.pathname;
  } catch {
    return false;
  }
}

/** 路径部分（日志用；`/` 显示成 `/`）。 */
function targetPathOf(url: string): string {
  try {
    return new URL(url).pathname || "/";
  } catch {
    return url;
  }
}
