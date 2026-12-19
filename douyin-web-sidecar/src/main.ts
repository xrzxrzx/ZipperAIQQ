#!/usr/bin/env node
/**
 * ZipperAIQQ 抖音 **Web sidecar**（浏览器底座）入口。
 *
 * 与已移除的 `douyin-sidecar`（`douyin-im` 底座）的区别：
 *   - 那边：`douyin-im` 管登录 + 收发事件；这边：Playwright 驱动真实 Chromium 走网页版
 *   - 为什么换：平台按客户端版本拒发（`status=3 check=10509`），`douyin-im` 无新版可升；
 *     而网页版能发私信、能读评论（PoC P-4/P-5 已实机验收）
 *
 * 分工（与本目录其它文件）：
 *   `protocol.ts` 纯函数翻译 · `browser.ts` Chromium 生命周期 · `login.ts` 登录编排
 *   `outbound.ts` 出站 · `inbound.ts` 入站旁听 · `site.ts` 站点知识
 *   **本文件只做编排**：配置 → 连 Server → 分发帧 → 定时体检
 *
 * 鉴权：`?token=` query（与既有 sidecar 同口径：Node 内置 WebSocket 不支持自定义头）。
 */

import { appendFileSync, existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import path from "node:path";
import process from "node:process";
import { fileURLToPath } from "node:url";
import type { Page } from "playwright";

import { DouyinBrowser, type BrowserLogger, type BrowserStateSnapshot } from "./browser.js";
import {
  collapse,
  hasAtPrefix,
  type ParsedComment,
  parseCommentBlocks,
  pickCommentTarget,
} from "./comment.js";
import { InboundListener } from "./inbound.js";
import { LoginFlow } from "./login.js";
import {
  captureFrames,
  downloadVideo,
  extractAudioWindow,
  MediaError,
  resolveVideo,
  type MediaToolOptions,
  VideoMediaCache,
} from "./media.js";
import { resolveFfmpegPath } from "./ffmpeg.js";
import { OutboundSender } from "./outbound.js";
import { ConversationRegistry, DouyinSendApi } from "./send-api.js";
import { DouyinImageUploader } from "./image-upload.js";
import {
  buildOutboundPlan,
  CAPABILITIES,
  classifyFailure,
  DRIVER,
  frame as makeFrame,
  num,
  parseFrame,
  PLATFORM,
  PROTOCOL_VERSION,
  str,
  type Frame,
} from "./protocol.js";
import {
  clickCommentReply,
  clickReplyByCommentId,
  ConversationNameCache,
  findCommentInput,
  listConversations,
  openChatPage,
  openCommentPanel,
  openMostRecentConversation,
  pageHealth,
  readCommentBlocks,
  readCommentInput,
  scrollCommentPanel,
  SITE,
  submitComment,
  waitForCommentInput,
  clearCommentInput,
} from "./site.js";

// ═══════════════════════════ 配置 ═══════════════════════════

interface SidecarConfig {
  serverUrl: string;
  token: string | null;
  profileDir: string;
  workDir: string;
  headless: boolean;
  recycleHours: number;
  maxJsHeapMb: number;
  maxTextLength: number;
  heartbeatIntervalMs: number;
  deadAfterMs: number;
  logLevel: "debug" | "info" | "warn" | "error";
  /** ffmpeg 可执行文件（`null` = 自动探测：`<sidecar>/../tools/ffmpeg` → PATH）。 */
  ffmpegPath: string | null;
}

const DEFAULT_SERVER_URL = "ws://127.0.0.1:5180/ws/channel";
const DEFAULT_PROFILE_DIR = "data/douyin-web-profile";
const DEFAULT_WORK_DIR = "data/tmp-media";
const DEFAULT_MAX_TEXT_LENGTH = 16_000;
const DEFAULT_HEARTBEAT_MS = 30_000;
const DEFAULT_DEAD_AFTER_MS = 90_000;
const DEFAULT_RECYCLE_HOURS = 6;
const DEFAULT_MAX_JS_HEAP_MB = 600;

/** WebSocket.OPEN 的字面值（不引 DOM lib）。 */
const SOCKET_OPEN = 1;

/** 重连退避：1s 起步翻倍，封顶 15s（与既有 sidecar 同口径）。 */
const RECONNECT_INITIAL_MS = 1_000;
const RECONNECT_MAX_MS = 15_000;

/** 体检周期：刷新会话名 + 播 `browser.state` + DOM 兜底。 */
const HEALTH_INTERVAL_MS = 60_000;

/**
 * 媒体抓取（B4）的**硬**上限。
 *
 * 服务端会在自己的配置里给更小的值（`douyin.video*`）并随请求传下来；
 * 这里只兜「绝不越过」的底线 —— sidecar 不信任请求里的数字，免得一条手写帧让它下 500 MB 的东西。
 */
const MEDIA_HARD_LIMITS = {
  /** 视频本体最多多大（超过就让人发短的，别把内存吃光）。 */
  maxVideoBytes: 96 * 1024 * 1024,
  /** 回传介质（帧图/音频窗口）的字节上限：`/ws/channel` 单帧 1 MiB，留出 JSON 余量。 */
  maxPayloadBytes: 900 * 1024,
  /** 抽帧的缩放上限（宽）。 */
  frameMaxWidth: 1080,
  /** 单次媒体请求的超时。 */
  timeoutMs: 60_000,
  /** 一次最多抽几张（服务端另有限制，这里只是天花板）。 */
  maxFrames: 24,
} as const;

/**
 * 评论读写（B5）的**硬**上限。
 *
 * 同样只兜底：分几页、读几条、要不要回，都是服务端随请求下发的策略；
 * 这里只保证「一条手写帧也不能让 sidecar 滚 100 页」。
 */
const COMMENT_HARD_LIMITS = {
  /** 一次最多翻几页评论。 */
  maxPages: 10,
  /** 一次最多回几条评论。 */
  maxComments: 100,
  /** 单次评论请求的超时。 */
  timeoutMs: 90_000,
} as const;

/** 回评论时找目标评论最多往下滚几轮（每轮 2 步，每步 900px；对齐 comment.list 的翻页上限）。 */
const REPLY_SEARCH_ROUNDS = 40;

async function loadConfig(log: Logger): Promise<SidecarConfig> {
  const fromEnv = str(process.env.ZIPPER_DOUYIN_WEB_CONFIG);
  const configPath = fromEnv ?? path.resolve(process.cwd(), "config.json");

  let fileConfig: Record<string, unknown> = {};
  if (existsSync(configPath)) {
    try {
      const parsed: unknown = JSON.parse(await readFile(configPath, "utf8"));
      fileConfig = (typeof parsed === "object" && parsed !== null ? parsed : {}) as Record<string, unknown>;
      log.debug(`已读取配置文件：${configPath}`);
    } catch (error) {
      throw new Error(`配置文件解析失败（${configPath}）：${error instanceof Error ? error.message : String(error)}`);
    }
  } else if (fromEnv) {
    throw new Error(`ZIPPER_DOUYIN_WEB_CONFIG 指向的文件不存在：${configPath}`);
  } else {
    log.warn(`未找到 ${configPath}，改用默认值 + 环境变量（详见 README「配置」）`);
  }

  if (fileConfig.maxHeapMb !== undefined) {
    // 改名不静默：旧键还在的机器上，阈值会悄悄回落到默认值（审查 N-5）
    log.warn("配置项 maxHeapMb 已更名为 maxJsHeapMb（语义是渲染进程 JS 堆），本次按新键/默认值处理");
  }

  return {
    serverUrl:
      str(process.env.ZIPPER_DOUYIN_WEB_SERVER_URL) ??
      str(fileConfig.serverUrl) ??
      DEFAULT_SERVER_URL,
    token: str(process.env.ZIPPER_DOUYIN_WEB_TOKEN) ?? str(fileConfig.token) ?? null,
    profileDir:
      str(process.env.ZIPPER_DOUYIN_WEB_PROFILE) ??
      str(fileConfig.profileDir) ??
      DEFAULT_PROFILE_DIR,
    workDir: str(fileConfig.workDir) ?? DEFAULT_WORK_DIR,
    headless: fileConfig.headless === undefined ? true : fileConfig.headless !== false,
    recycleHours: positiveInt(fileConfig.recycleHours, DEFAULT_RECYCLE_HOURS),
    maxJsHeapMb: positiveInt(fileConfig.maxJsHeapMb, DEFAULT_MAX_JS_HEAP_MB),
    maxTextLength: positiveInt(fileConfig.maxTextLength, DEFAULT_MAX_TEXT_LENGTH),
    heartbeatIntervalMs: positiveInt(fileConfig.heartbeatIntervalMs, DEFAULT_HEARTBEAT_MS),
    deadAfterMs: positiveInt(fileConfig.deadAfterMs, DEFAULT_DEAD_AFTER_MS),
    logLevel: parseLevel(process.env.ZIPPER_DOUYIN_WEB_LOG_LEVEL ?? fileConfig.logLevel),
    // 留空 = 自动探测（部署目录的 tools/ffmpeg，其次 PATH）。抽帧/抽音都靠它，
    // 配错了不会静默：启动日志会明说"没找到 ffmpeg，只能走页面解码"。
    ffmpegPath: str(process.env.ZIPPER_DOUYIN_WEB_FFMPEG) ?? str(fileConfig.ffmpegPath) ?? null,
  };
}

function positiveInt(value: unknown, fallback: number): number {
  const parsed = num(value);
  return parsed !== undefined && parsed > 0 ? Math.floor(parsed) : fallback;
}

// ═══════════════════════════ 日志 ═══════════════════════════

type Level = SidecarConfig["logLevel"];

const LEVEL_ORDER: Record<Level, number> = { debug: 10, info: 20, warn: 30, error: 40 };

class Logger implements BrowserLogger {
  private level: Level = "info";

  setLevel(level: Level): void {
    this.level = level;
  }

  debug(message: string): void {
    this.write("debug", message);
  }

  info(message: string): void {
    this.write("info", message);
  }

  warn(message: string): void {
    this.write("warn", message);
  }

  error(message: string): void {
    this.write("error", message);
  }

  private write(level: Level, message: string): void {
    if (LEVEL_ORDER[level] < LEVEL_ORDER[this.level]) {
      return;
    }

    const line = `${new Date().toISOString()} [${level.toUpperCase()}] ${message}`;
    if (level === "error") {
      process.stderr.write(`${line}\n`);
      return;
    }

    process.stdout.write(`${line}\n`);
  }
}

function parseLevel(value: unknown): Level {
  const raw = str(value)?.toLowerCase();
  return raw === "debug" || raw === "warn" || raw === "error" ? raw : "info";
}

// ═══════════════════════════ 连接（WS 反连） ═══════════════════════════

interface SocketLike {
  readyState: number;
  send(data: string): void;
  close(code?: number, reason?: string): void;
  addEventListener(type: string, listener: (event: unknown) => void): void;
}

interface LinkOptions {
  url: string;
  token: string | null;
  buildHello: () => Frame;
  heartbeatIntervalMs: number;
  deadAfterMs: number;
  log: Logger;
  onFrame: (frame: Frame) => void;
  onConnected: () => void;
}

/** `/ws/channel` 的客户端：连接 / 退避重连 / 心跳（与既有 sidecar `ChannelLink` 同构）。 */
class ChannelLink {
  private readonly options: LinkOptions;
  private socket: SocketLike | null = null;
  private stopped = false;
  private attempt = 0;
  private heartbeatTimer: ReturnType<typeof setInterval> | null = null;
  private lastInboundAt = 0;

  /**
   * 当前这次连接的「收尾函数」。
   *
   * 为什么需要它：服务端拒绝（驱动不符）后**直接 CloseAsync**，实测这条连接
   * 既不发 `close` 也不发 `error`（2026-11-20 真机：socket readyState 已经不是 OPEN，
   * 但 connectOnce 的 Promise 一直不 settle → 重连循环卡死，永远不再重连）。
   * 心跳里发现「不是 OPEN」就手动收尾，把这个 Promise 解开。
   */
  private finishCurrent: ((error?: unknown) => void) | null = null;

  constructor(options: LinkOptions) {
    this.options = options;
  }

  async start(): Promise<void> {
    while (!this.stopped) {
      if (this.attempt > 0) {
        const delay = this.backoffMs(this.attempt);
        this.options.log.info(`${delay}ms 后重连（第 ${this.attempt} 次）`);
        await sleep(delay);
        if (this.stopped) {
          return;
        }
      }

      try {
        await this.connectOnce();
        this.attempt = Math.max(this.attempt, 1);
      } catch (error) {
        this.attempt += 1;
        this.options.log.warn(
          `连接 /ws/channel 失败（第 ${this.attempt} 次）：${error instanceof Error ? error.message : String(error)}`,
        );
      }
    }
  }

  send(frame: Frame): void {
    const socket = this.socket;
    if (!socket || socket.readyState !== SOCKET_OPEN) {
      throw new Error("与 Server 的连接未就绪（sidecar 正在重连）");
    }

    socket.send(JSON.stringify(frame));
  }

  stop(): void {
    this.stopped = true;
    this.stopHeartbeat();
    const socket = this.socket;
    this.socket = null;
    try {
      socket?.close(1000, "sidecar shutdown");
    } catch {
      // 进程要退了，关不上也无所谓
    }
  }

  private backoffMs(attempt: number): number {
    const base = Math.min(RECONNECT_MAX_MS, RECONNECT_INITIAL_MS * 2 ** (attempt - 1));
    return Math.round(base * (0.8 + Math.random() * 0.4));
  }

  private connectOnce(): Promise<void> {
    return new Promise<void>((resolve, reject) => {
      const url = this.options.token
        ? `${this.options.url}${this.options.url.includes("?") ? "&" : "?"}token=${encodeURIComponent(this.options.token)}`
        : this.options.url;

      let settled = false;
      const finish = (error?: unknown): void => {
        if (settled) {
          return;
        }

        settled = true;
        this.finishCurrent = null;
        this.stopHeartbeat();
        if (this.socket === socket) {
          this.socket = null;
        }

        if (error === undefined) {
          resolve();
          return;
        }

        reject(error instanceof Error ? error : new Error(String(error)));
      };

      this.options.log.info(`正在连接 ${url.replace(/token=[^&]+/, "token=***")}`);

      let socket: SocketLike;
      try {
        socket = new WebSocket(url) as unknown as SocketLike;
      } catch (error) {
        reject(new Error(`创建 WebSocket 失败：${error instanceof Error ? error.message : String(error)}`));
        return;
      }

      this.socket = socket;
      this.finishCurrent = finish;

      socket.addEventListener("open", () => {
        this.attempt = 0;
        this.lastInboundAt = Date.now();
        this.startHeartbeat(socket);

        try {
          socket.send(JSON.stringify(this.options.buildHello()));
          this.options.log.info("已连上 Server，hello 已发送");
          this.options.onConnected();
        } catch (error) {
          this.options.log.error(`发送 hello 失败：${error instanceof Error ? error.message : String(error)}`);
          finish(error);
        }
      });

      socket.addEventListener("message", (event) => {
        this.lastInboundAt = Date.now();
        const raw = (event as { data?: unknown }).data;
        if (typeof raw !== "string") {
          this.options.log.warn("收到非文本帧（已忽略）");
          return;
        }

        const parsed = parseFrame(raw);
        if (!parsed) {
          this.options.log.warn(`收到无法解析的帧（已忽略）：${raw.slice(0, 160)}`);
          return;
        }

        try {
          this.options.onFrame(parsed);
        } catch (error) {
          this.options.log.error(
            `处理 Server 帧失败（type=${parsed.type}）：${error instanceof Error ? error.message : String(error)}`,
          );
        }
      });

      socket.addEventListener("error", (event) => {
        const message = (event as { message?: string }).message ?? "未知错误";
        this.options.log.warn(`WebSocket 出错：${message}`);
        // Node 的 WS 有时只发 error 不发 close：不 finish 的话这次 await 永不返回
        finish(new Error(message));
      });

      socket.addEventListener("close", (event) => {
        const code = (event as { code?: number }).code;
        this.options.log.warn(`与 Server 的连接已断开（code=${code ?? "?"}）`);
        finish();
      });
    });
  }

  private startHeartbeat(socket: SocketLike): void {
    this.stopHeartbeat();
    this.heartbeatTimer = setInterval(() => {
      if (this.stopped || this.socket !== socket) {
        return;
      }

      // 连接已经不是 OPEN（服务端关了 / 半死）：主动收尾，别让重连循环卡在一个永不 settle 的 Promise 上
      if (socket.readyState !== SOCKET_OPEN) {
        this.options.log.warn(`连接状态为 ${socket.readyState}（非 OPEN），强制重连`);
        this.options.log.debug("调用 finishCurrent 收尾");
        this.finishCurrent?.(new Error("socket not open"));
        return;
      }

      // 半死连接（拔网线 / NAT 超时）不会触发 close：靠"多久没收到帧"判死
      if (Date.now() - this.lastInboundAt > this.options.deadAfterMs) {
        this.options.log.warn(`${this.options.deadAfterMs}ms 没收到任何帧，判定连接已死，主动断开重连`);
        this.closeSocket(socket);
        return;
      }

      try {
        socket.send(JSON.stringify({ type: "ping", time: Date.now() }));
      } catch (error) {
        this.options.log.warn(`心跳发送失败：${error instanceof Error ? error.message : String(error)}`);
        this.closeSocket(socket);
      }
    }, this.options.heartbeatIntervalMs);
  }

  private stopHeartbeat(): void {
    if (this.heartbeatTimer) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = null;
    }
  }

  private closeSocket(socket: SocketLike): void {
    try {
      socket.close(4000, "heartbeat timeout");
    } catch {
      // 忽略
    }
  }
}

function sleep(ms: number): Promise<void> {
  return new Promise<void>((resolve) => {
    setTimeout(resolve, ms);
  });
}

// ═══════════════════════════ 入口 ═══════════════════════════

async function main(): Promise<void> {
  const log = new Logger();
  const config = await loadConfig(log);
  log.setLevel(config.logLevel);

  // 抽帧/抽音的主路是外部 ffmpeg（页面解码只作回退）：找不到必须在启动时就看得见
  const ffmpegPath = resolveFfmpegPath(config.ffmpegPath);
  log.info(
    ffmpegPath
      ? `抽帧/抽音使用 ffmpeg：${ffmpegPath}`
      : "没找到 ffmpeg：抽帧/抽音只能走页面解码（Chromium 不含 H.264/AAC，大概率失败）",
  );

  log.info(
    `抖音 Web sidecar 启动：server=${config.serverUrl} profile=${config.profileDir} ` +
      `headless=${config.headless} token=${config.token ? "已配置（不外显）" : "未配置（loopback 免验）"} node=${process.version}`,
  );

  const names = new ConversationNameCache();
  let selfUid: string | null = null;
  let selfUidProbeAt = 0;
  let link: ChannelLink | null = null;

  /** 拿自己的 uid；没有就顺手起一次探测（每 60 秒最多一次，别把页面打爆）。 */
  const currentSelfUid = (): string | null => {
    if (selfUid) {
      return selfUid;
    }

    if (Date.now() - selfUidProbeAt > 60_000) {
      selfUidProbeAt = Date.now();
      void browser
        .selfUid()
        .then((value) => {
          if (value) {
            selfUid = value;
            log.info(`自身 uid 补探测成功：${value}`);
          }
        })
        .catch(() => undefined);
    }

    return null;
  };

  // 发帧失败计数：偶发一次是断线重连的正常噪声，连着失败就是"通道不可用"（要响亮）
  let sendFailures = 0;
  const send = (outFrame: Frame): void => {
    try {
      link?.send(outFrame);
      sendFailures = 0;
    } catch (error) {
      sendFailures += 1;
      const message = error instanceof Error ? error.message : String(error);
      if (sendFailures >= 3) {
        log.warn(`帧发送连续失败 ${sendFailures} 次（type=${outFrame.type}）：${message}`);
      } else {
        log.debug(`帧发送失败（连接可能已断，type=${outFrame.type}）：${message}`);
      }
    }
  };

  // ── 浏览器 ──
  /** 打开私信页 + 点开最近会话（入站订阅就绪）。启动后与每次自愈重建后都要走一遍。 */
  const prepareInboundSubscription = async (label: string): Promise<void> => {
    try {
      let opened: string | null = null;
      // 列表渲染有延迟：重试几次，别一次没看到就放弃（真机上首屏常要 5–15 秒）
      for (let attempt = 1; attempt <= 6 && !opened; attempt += 1) {
        const page = await browser.ensureChatPage(SITE.chatUrl);
        opened = await openMostRecentConversation(page).catch(() => null);
        if (!opened) {
          await page.waitForTimeout(3_000);
        }
      }

      log.info(opened ? `${label}：已打开最近会话（${opened}），入站订阅就绪` : `${label}：连续 6 次都没打开最近会话（列表一直为空）`);
    } catch (error) {
      log.warn(`${label}：打开最近会话失败：${error instanceof Error ? error.message : String(error)}`);
    }
  };

  const browser = new DouyinBrowser({
    options: {
      profileDir: config.profileDir,
      headless: config.headless,
      viewport: { width: 1400, height: 950 },
      recycleHours: config.recycleHours,
      storageStatePath: path.join(config.profileDir, "..", "storage-state.json"),
      maxJsHeapMb: config.maxJsHeapMb,
      userAgent:
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36",
    },
    log,
    onState: (state: BrowserStateSnapshot) => {
      send(makeFrame("browser.state", { ...state }));
    },
    // 自愈重建成功之后：重建 context 会把入站订阅一起丢（页面回到列表页，
    // 抖音就不再推帧）。不重新点开会话，通道就是"活着但收不到消息"。
    onRebuilt: () => {
      void prepareInboundSubscription("崩溃自愈后");
    },
    // 连续多次重建都失败：放弃自愈，退出让外部兜底（计划任务看护 / 服务端重启命令）重新拉起。
    // 退出前先断开 WS，让服务端的"断开"判据立刻成立，别等它 5 分钟静默阈值。
    onFatal: (message) => {
      log.error(`[FATAL] ${message}；进程即将退出，交由外部看护重新拉起`);
      link?.stop();
      process.exit(1);
    },
  });

  // ── 登录 ──
  const login = new LoginFlow({
    browser,
    log,
    emit: send,
    onOnline: (uid) => {
      selfUid = uid;
      log.info(`自身 uid 已确认：${uid ?? "(未探测到)"}`);

      // 登录是在首页扫码完成的：不回到 /chat 的话入站 WS 根本没挂上
      // （页面不在私信页 → 没有 frontier-im 连接 → 一条消息也收不到）
      void browser.ensureChatPage(SITE.chatUrl).catch((error: unknown) => {
        log.warn(`登录后打开私信页失败：${error instanceof Error ? error.message : String(error)}`);
      });
    },
  });

  // ── 会话坐标（入站帧里学，出站 API 用）──
  // 坐标落盘（data/conversations.json）：sidecar 重启后私聊照样发得出去，不用等对方先发一条。
  const conversations = new ConversationRegistry(path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "data", "conversations.json"));

  // 评论发布接口路线（2026-12-19）：旁听页面自己的请求，攒 bd-ticket-guard-* / csrf / dtrait 头。

  // ── 出站 API（页面上下文里 fetch）──
  const protoPath = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "proto", "im.proto");
  const sendApi = new DouyinSendApi({
    log,
    protoPath,
    seedPath: path.join(path.dirname(protoPath), "..", "data", "session-seed.json"),
  });

  // 出站要「会话凭证模板」：尽早挂上旁听，页面第一次轮询私信就能采到
  try {
    if (browser.isStarted) {
      sendApi.attach(browser.browserContext);
    }
  } catch (error) {
    log.warn(`会话模板采集未能提前挂上（会在首次发送时再挂）：${error instanceof Error ? error.message : String(error)}`);
  }

  // ── 入站 ──
  const inbound = new InboundListener({
    log,
    protoPath,
    emit: send,
    names,
    conversations,
    selfUid: currentSelfUid,
    onSelfLearned: (learned) => {
      // 探测值（如 self-profile 的短 uid）与 IM uid 不一致时，以会话反推的为准
      if (selfUid !== learned) {
        log.warn(`自身 uid 以会话反推值为准：${learned}（原探测值 ${selfUid ?? "无"}）`);
        selfUid = learned;

        // 补发一次 hello：服务端只在 hello 里读 selfId，不补的话状态页一直显示错的那个
        send(
          makeFrame("hello", {
            version: PROTOCOL_VERSION,
            platform: PLATFORM,
            driver: DRIVER,
            selfId: selfUid,
            capabilities: [...CAPABILITIES],
          }),
        );
      }
    },
  });

  browser.onPage((page) => {
    void inbound.attach(page);
  });

  // [研究 2026-12-19] 评论发布接口侦察：旁听网页自己发出去的评论发布请求（只读，不拦截不改写）。
  // 仅当 URL 命中 /aweme/v1/web/comment/publish 时把请求与响应摘要追加到服务器本地文件
  // data/comment-publish-capture.jsonl（不入库）；Cookie 头不落盘。
  const commentPublishCapturePath = path.join(path.dirname(protoPath), "..", "data", "comment-publish-capture.jsonl");
  const captureCommentPublish = (record: Record<string, unknown>): void => {
    try {
      appendFileSync(commentPublishCapturePath, JSON.stringify(record) + "\\n", "utf8");
    } catch (error) {
      log.warn(`评论发布请求旁听落盘失败（忽略）：${error instanceof Error ? error.message : String(error)}`);
    }
  };
  browser.onPage((page) => {
    page.on("request", (request) => {
      const url = request.url();
      if (!url.includes("/aweme/v1/web/comment/publish")) {
        return;
      }
      const headers: Record<string, string> = {};
      for (const [k, v] of Object.entries(request.headers())) {
        if (k.toLowerCase() !== "cookie") headers[k] = v;
      }
      captureCommentPublish({
        at: new Date().toISOString(), kind: "request", method: request.method(), url, headers,
        postData: request.postData(),
      });
      log.info("评论发布请求已旁听（data/comment-publish-capture.jsonl）");
    });
    page.on("response", (response) => {
      if (!response.url().includes("/aweme/v1/web/comment/publish")) {
        return;
      }
      const status = response.status();
      void response.text().then((body) => {
        captureCommentPublish({ at: new Date().toISOString(), kind: "response", status, url: response.url(), body: body.slice(0, 2000) });
      }).catch(() => undefined);
    });
  });

  // ── 出站 ──
  const uploader = new DouyinImageUploader({ log, selfUid: () => currentSelfUid() });

  const outbound = new OutboundSender({
    browser,
    log,
    names,
    conversations,
    api: sendApi,
    uploader,
    workDir: config.workDir,
  });

  // ── 帧分发 ──
  const handleServerFrame = (inFrame: Frame): void => {
    switch (inFrame.type) {
      case "login.start":
        void login.startLogin().catch((error: unknown) => {
          log.error(`发起登录失败：${error instanceof Error ? error.message : String(error)}`);
        });
        return;

      case "login.logout":
        void login.logout().catch((error: unknown) => {
          log.error(`退出登录失败：${error instanceof Error ? error.message : String(error)}`);
        });
        return;

      case "login.challenge.answer": {
        const kind = str(inFrame.data?.kind);
        const value = str(inFrame.data?.value);
        if ((kind !== "sms" && kind !== "slider") || !value) {
          log.warn(`login.challenge.answer 帧不合法（kind=${kind ?? "-"} value=${value ?? "-"}），已忽略`);
          return;
        }

        void login.submitAnswer(kind, value).catch((error: unknown) => {
          log.warn(`回填挑战失败：${error instanceof Error ? error.message : String(error)}`);
        });
        return;
      }

      case "outbound":
        void handleOutbound(inFrame);
        return;

      case "query.contacts":
        void handleContacts(inFrame);
        return;

      case "media.video":
        void handleMediaVideo(inFrame);
        return;

      case "media.frames":
        void handleMediaFrames(inFrame);
        return;

      case "media.audio":
        void handleMediaAudio(inFrame);
        return;

      case "comment.list":
        void handleCommentList(inFrame);
        return;

      case "comment.reply":
        void handleCommentReply(inFrame);
        return;

      case "query.groups":
        // 网页版私信页没有"群列表"入口（当前账号群列表本来就是 0 个）；
        // 明确回空 + 说明，不假装查到了（与既有 sidecar「取不到不阻塞」同口径）
        reply(inFrame, { ok: true, error: null, groups: [] });
        return;

      case "ping":
        send(makeFrame("pong", {}));
        return;

      case "heartbeat":
      case "pong":
        return;

      default:
        log.warn(`未知帧类型「${inFrame.type}」（已忽略）`);
    }
  };

  const reply = (inFrame: Frame, data: Record<string, unknown>): void => {
    const requestId = str(inFrame.data?.requestId);
    if (!requestId) {
      log.warn(`${inFrame.type} 缺少 requestId，结果无法配对（已忽略）`);
      return;
    }

    send(makeFrame("result", { requestId, ...data }));
  };

  const handleOutbound = async (inFrame: Frame): Promise<void> => {
    const requestId = str(inFrame.data?.requestId);
    if (!requestId) {
      log.warn("outbound 帧缺少 requestId：仍会尝试发送，但无法回 ack");
    }

    try {
      const plan = buildOutboundPlan(inFrame, { maxTextLength: config.maxTextLength });
      const result = await outbound.send(plan);

      log.info(
        `出站成功：session=${plan.session} 文本=${result.chunks} 图片=${result.images} ` +
          `通道=${result.via} status=${result.status ?? "-"} ` +
          `降级=${result.degraded.join(",") || "无"} requestId=${requestId ?? "(无)"}`,
      );

      if (requestId) {
        send(
          makeFrame("ack", {
            requestId,
            ok: true,
            error: null,
            degraded: result.degraded.length > 0 ? result.degraded.join(",") : null,
            // 让服务端/模型看到「这条是怎么发出去的」：api=HTTP 接口，dom=页面操作
            via: result.via,
            status: result.status,
            images: result.images,
          }),
        );
      }
    } catch (error) {
      const failure = classifyFailure(error);
      log.warn(`出站失败：requestId=${requestId ?? "(无)"} code=${failure.code} 原因=${failure.message}`);

      // 页面崩了：重建一次，下次发送就恢复正常（不在这里重试本条，避免重复发送）
      if (failure.code === "page") {
        void browser.recycle("出站遇到页面不可用", SITE.chatUrl).catch(() => undefined);
      }

      if (!requestId) {
        return;
      }

      send(makeFrame("ack", { requestId, ok: false, error: failure.message, code: failure.code }));
    }
  };

  const handleContacts = async (inFrame: Frame): Promise<void> => {
    try {
      const page = await browser.ensureChatPage(SITE.chatUrl);
      await openChatPage(page).catch((error: unknown) => {
        log.warn(`刷新私信页失败（继续用当前页）：${error instanceof Error ? error.message : String(error)}`);
      });

      const health = await pageHealth(page);
      const rows = await listConversations(page);
      log.info(
        `query.contacts 扫描：url=${health.url} rows=${rows.length} ` +
          `names=${rows.map((row) => row.name).join("|") || "(空)"} 输入框=${health.hasInput}`,
      );
      names.refreshFromRows(rows);

      const contacts = rows
        .filter((row) => row.ids.length > 0 && !row.name.includes("系统"))
        .map((row) => ({ userId: row.ids[row.ids.length - 1], nickname: row.name, remark: null }));

      log.info(`query.contacts 返回 ${contacts.length} 个会话候选（来源=私信列表）`);
      reply(inFrame, { ok: true, error: null, contacts });
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      log.warn(`query.contacts 失败：${message}`);
      reply(inFrame, { ok: false, error: message, contacts: [] });
    }
  };

  // ── 视频媒体（B4）：详情 / 抽帧 / 抽音 ──
  //
  // 抽帧/抽音的主路是**外部 ffmpeg**（v0.7.1 起：Playwright 的 Chromium 没有 H.264/AAC，
  // 页面解码只能当回退，见 media.ts 顶部说明）。ffmpeg 路径 / 临时目录 / 日志在这里装配一次。
  // 视频本体按 itemId 缓存 10 分钟：一条 5 分钟的视频抽音要 15 个窗口，
  // 每个窗口都重新下载 2.5 MB 是纯浪费。

  const mediaCache = new VideoMediaCache();

  /** 媒体层的外部能力：ffmpeg 路径（`null` = 自动探测）、临时落点（配置的 `workDir`）、日志。 */
  const mediaTools: MediaToolOptions = {
    ffmpegPath: config.ffmpegPath,
    tempDir: path.resolve(config.workDir),
    log,
  };

  /** 媒体请求的超时：请求里给的值要夹到 [5s, 硬上限] 之间。 */
  const mediaTimeout = (inFrame: Frame): number => {
    const wanted = num(inFrame.data?.timeoutMs) ?? MEDIA_HARD_LIMITS.timeoutMs;
    return Math.min(Math.max(wanted, 5_000), MEDIA_HARD_LIMITS.timeoutMs);
  };

  /** 媒体请求的字节上限：只往下夹，不往上抬。 */
  const mediaBudget = (inFrame: Frame): number => {
    const wanted = num(inFrame.data?.maxPayloadBytes) ?? MEDIA_HARD_LIMITS.maxPayloadBytes;
    return Math.min(Math.max(wanted, 64 * 1024), MEDIA_HARD_LIMITS.maxPayloadBytes);
  };

  /** 视频本体上限：服务端的 `douyin.videoMaxVideoMb` 只会往下夹（硬顶 96 MiB）。 */
  const mediaVideoBudget = (inFrame: Frame): number => {
    const wanted = num(inFrame.data?.maxVideoBytes) ?? MEDIA_HARD_LIMITS.maxVideoBytes;
    return Math.min(Math.max(wanted, 1024 * 1024), MEDIA_HARD_LIMITS.maxVideoBytes);
  };

  /** 媒体要的页面：和入站/出站共用同一个（登录态、cookie 都在这上面）。 */
  const mediaPage = async (): Promise<Page> => browser.ensureChatPage(SITE.chatUrl);

  /** 回一条失败的结果（**必须带回人话原因**：服务端会原样递给模型）。 */
  const failMedia = (inFrame: Frame, label: string, error: unknown, extra: Record<string, unknown> = {}): void => {
    const code = error instanceof MediaError ? error.code : "unknown";
    const message = error instanceof Error ? error.message : String(error);
    log.warn(`${label} 失败（code=${code}）：${message}`);
    reply(inFrame, { ok: false, error: message, code, ...extra });
  };

  /** 取视频本体（内存缓存优先）。 */
  const mediaVideoBytes = async (
    itemId: string,
    page: Page,
    timeoutMs: number,
    maxBytes: number,
  ): Promise<Buffer> => {
    const cached = mediaCache.get(itemId);
    if (cached) {
      return cached;
    }

    const detail = await resolveVideo(page, itemId, timeoutMs);
    const downloaded = await downloadVideo(page, detail, maxBytes, timeoutMs);
    mediaCache.set(itemId, downloaded.bytes);
    log.info(
      `视频已下载：id=${detail.itemId} 时长=${detail.durationMs}ms ` +
        `字节=${downloaded.bytes.length} 来源=${downloaded.url.slice(0, 60)}`,
    );
    return downloaded.bytes;
  };

  const handleMediaVideo = async (inFrame: Frame): Promise<void> => {
    const itemId = str(inFrame.data?.itemId);
    if (!itemId) {
      reply(inFrame, { ok: false, error: "media.video 缺少 itemId", code: "args", video: null });
      return;
    }

    try {
      const page = await mediaPage();
      const detail = await resolveVideo(page, itemId, mediaTimeout(inFrame));
      log.info(
        `media.video 成功：id=${detail.itemId} 时长=${detail.durationMs}ms ` +
          `地址=${detail.playUrls.length} 个 标题=${detail.title.slice(0, 30) || "(空)"}`,
      );
      reply(inFrame, { ok: true, error: null, video: { ...detail } });
    } catch (error) {
      failMedia(inFrame, `media.video(${itemId})`, error, { video: null });
    }
  };

  const handleMediaFrames = async (inFrame: Frame): Promise<void> => {
    const itemId = str(inFrame.data?.itemId);
    const rawTimes = inFrame.data?.timesMs;
    const timesMs = Array.isArray(rawTimes)
      ? rawTimes.map((value) => num(value)).filter((value): value is number => value !== undefined)
      : [];

    if (!itemId || timesMs.length === 0) {
      reply(inFrame, { ok: false, error: "media.frames 缺少 itemId 或 timesMs", code: "args", frames: [] });
      return;
    }

    if (timesMs.length > MEDIA_HARD_LIMITS.maxFrames) {
      reply(inFrame, {
        ok: false,
        error: `一次最多抽 ${MEDIA_HARD_LIMITS.maxFrames} 张（这次要了 ${timesMs.length} 张）`,
        code: "args",
        frames: [],
      });
      return;
    }

    const wantedWidth = num(inFrame.data?.maxWidth) ?? 720;
    const maxWidth = Math.min(Math.max(Math.round(wantedWidth), 120), MEDIA_HARD_LIMITS.frameMaxWidth);
    const timeoutMs = mediaTimeout(inFrame);

    try {
      const page = await mediaPage();
      const mp4 = await mediaVideoBytes(itemId, page, timeoutMs, mediaVideoBudget(inFrame));
      const capture = await captureFrames(page, mp4, timesMs, {
        ...mediaTools,
        itemId,
        maxWidth,
        maxPayloadChars: mediaBudget(inFrame),
        timeoutMs,
      });

      log.info(
        `media.frames 成功：id=${itemId} 张数=${capture.shots.length} ` +
          `尺寸=${capture.width}x${capture.height} 时长=${capture.durationMs}ms ` +
          `合计=${capture.shots.reduce((sum, shot) => sum + shot.bytes, 0)} 字节`,
      );

      reply(inFrame, {
        ok: true,
        error: null,
        durationMs: capture.durationMs,
        width: capture.width,
        height: capture.height,
        frames: capture.shots,
      });
    } catch (error) {
      failMedia(inFrame, `media.frames(${itemId})`, error, { frames: [] });
    }
  };

  const handleMediaAudio = async (inFrame: Frame): Promise<void> => {
    const itemId = str(inFrame.data?.itemId);
    const startMs = num(inFrame.data?.startMs) ?? 0;
    const endMs = num(inFrame.data?.endMs) ?? 0;

    if (!itemId || endMs <= startMs) {
      reply(inFrame, { ok: false, error: "media.audio 缺少 itemId 或时间区间不合法", code: "args" });
      return;
    }

    const timeoutMs = mediaTimeout(inFrame);

    try {
      const page = await mediaPage();
      const mp4 = await mediaVideoBytes(itemId, page, timeoutMs, mediaVideoBudget(inFrame));
      const window = await extractAudioWindow(page, itemId, mp4, startMs, endMs, timeoutMs, mediaTools);

      // 服务端回传上限（1 MiB 单帧）：窗口切多小由**服务端**决定，这里只判它有没有按约给。
      // 文案要**可行动**：模型手里有 start/end，没有窗口长度这个参数（独立审查 P1-5）。
      if (window.wavBase64.length > mediaBudget(inFrame)) {
        throw new MediaError(
          "too_large",
          `这个音频窗口编码后 ${window.wavBase64.length} 字符，超出回传上限；` +
            "请缩短转写区间（start/end）再试。",
        );
      }

      log.info(
        `media.audio 成功：id=${itemId} 区间=${window.startMs}-${window.endMs}ms ` +
          `总时长=${window.durationMs}ms 字节=${window.bytes}`,
      );

      reply(inFrame, {
        ok: true,
        error: null,
        wav: window.wavBase64,
        bytes: window.bytes,
        sampleRate: window.sampleRate,
        startMs: window.startMs,
        endMs: window.endMs,
        durationMs: window.durationMs,
      });
    } catch (error) {
      failMedia(inFrame, `media.audio(${itemId})`, error);
    }
  };

  // ── 评论区（B5）：读 / 回 ──
  //
  // 两条都是**页面动作**：作品页右侧面板里读 DOM、点「回复」、追加输入、提交后回读。
  // 评论动作会离开 `/chat`，而网页版只在私信页挂着 `frontier-im` 的 WS ——
  // 所以每次做完（无论成败）都要回到私信页并重新打开最近会话（见 `withCommentPage` 的 finally）。

  const commentPages = (inFrame: Frame): number => {
    const wanted = num(inFrame.data?.maxPages) ?? 3;
    return Math.min(Math.max(Math.round(wanted), 1), COMMENT_HARD_LIMITS.maxPages);
  };

  const commentCount = (inFrame: Frame): number => {
    const wanted = num(inFrame.data?.maxComments) ?? 30;
    return Math.min(Math.max(Math.round(wanted), 1), COMMENT_HARD_LIMITS.maxComments);
  };

  /** 进作品页 → 做事 → **一定**回到私信页（读评论不能把入站订阅弄哑）。 */
  /** 评论区异常时的现场快照（写进 sidecar 日志：下次再失败能直接看清是验证页 / 空面板 / 导航打断）。 */
  const commentDiag = async (page: Page, label: string): Promise<void> => {
    try {
      const diag = await page.evaluate(() => {
        const t = document.body?.innerText ?? "";
        return {
          href: location.href,
          title: document.title,
          textLen: t.length,
          hasVerify: /验证|captcha|滑块/.test(t),
          dataE2e: [...new Set([...document.querySelectorAll("[data-e2e]")].map((e) => e.getAttribute("data-e2e") ?? ""))].slice(0, 24),
          tail: t.replace(/\s+/g, " ").slice(-180),
        };
      });
      log.warn(`${label} 现场快照：${JSON.stringify(diag)}`);
    } catch (error) {
      log.warn(`${label} 现场快照失败：${error instanceof Error ? error.message : String(error)}`);
    }
  };

  const withCommentPage = async <T>(
    itemId: string,
    label: string,
    action: (page: Page) => Promise<T>,
  ): Promise<T> => {
    // 2026-12-19：评论操作改在**独立标签页**里做 —— 不再把 /chat 私信页导航走。
    // 原因：网页版只在私信页挂 frontier-im WS；共用一页时切到作品页会让 WS 断几秒，
    // 那几秒里到达的 @ / 互动通知会丢。独立标签页让私信页的 WS 一直在线。
    await browser.ensureChatPage(SITE.chatUrl);

    const runOnce = async (): Promise<T> => {
      const page = await browser.browserContext.newPage();
      try {
        await openCommentPanel(page, itemId);
        return await action(page);
      } catch (error) {
        await commentDiag(page, label);
        throw error;
      } finally {
        await page.close().catch((error: unknown) => {
          log.warn(`${label} 之后关闭评论页失败：${error instanceof Error ? error.message : String(error)}`);
        });
      }
    };

    try {
      return await runOnce();
    } catch (firstError) {
      const reason = firstError instanceof Error ? firstError.message : String(firstError);
      // 只对「页面级」失败自愈（读不到评论块 / 上下文被导航打断 / 页面被关）；业务错误照原样抛
      const panelBroken =
        /评论区没能打开|读不到任何评论块|Execution context was destroyed|Target page, context or browser has been closed|frame was detached/i.test(reason);
      if (!panelBroken) {
        throw firstError;
      }

      // 2026-12-19 真机：同一条图文探针 8 秒出 4~40 个评论块，生产常驻页却 105 秒 0 块、第二次还报
      // Execution context destroyed —— 判断是常驻页面反复做评论/媒体操作后不稳。关页不够，直接重建浏览器再试一次。
      log.warn(`${label} 第一次失败（${reason}）→ 关页并直接重建浏览器（await recycle）后重试一次`);

      // 2026-12-19 晚：原来用 requestRebuild（延迟调度）+ 轮询 isStarted 会过早返回 —— context 刚建、
      // ensureChatPage 还没完成时就重试，撞上 ERR_ABORTED；随后排期的重建又把并发请求打断。
      // 现在直接 await browser.recycle：它内部 await ensureChatPage，成功才返回、失败会 throw，我们自己最多再试一次。
      let rebuilt = false;
      for (let attempt = 1; attempt <= 2 && !rebuilt; attempt += 1) {
        try {
          await browser.recycle(`${label} 评论页异常（第${attempt}次）`, SITE.chatUrl);
          rebuilt = true;
        } catch (error) {
          const msg = error instanceof Error ? error.message : String(error);
          log.warn(`${label} 浏览器重建第 ${attempt} 次失败：${msg}`);
          if (attempt < 2) {
            await new Promise((resolve) => setTimeout(resolve, 1500));
          }
        }
      }
      if (!rebuilt) {
        throw new Error(`${label} 失败：${reason}；随后浏览器重建两次都没成功`);
      }
      log.warn(`${label} 浏览器重建完成，重试一次`);
      return await runOnce();
    }
  };
  /** 回一条失败的结果（**必须带人话原因**：服务端会原样递给模型）。 */
  const failComment = (
    inFrame: Frame,
    label: string,
    error: unknown,
    extra: Record<string, unknown> = {},
  ): void => {
    const message = error instanceof Error ? error.message : String(error);
    log.warn(`${label} 失败：${message}`);
    reply(inFrame, { ok: false, error: message, code: "page", ...extra });
  };

  const handleCommentList = async (inFrame: Frame): Promise<void> => {
    const itemId = str(inFrame.data?.itemId);
    if (!itemId) {
      reply(inFrame, { ok: false, error: "comment.list 缺少 itemId", code: "args", comments: [] });
      return;
    }

    const maxPages = commentPages(inFrame);
    const maxComments = commentCount(inFrame);

    try {
      const collected = await withCommentPage(itemId, "comment.list", async (page) => {
        const seen = new Set<string>();
        const comments: ParsedComment[] = [];
        let pages = 0;

        for (let i = 0; i < maxPages; i += 1) {
          const parsed = parseCommentBlocks(await readCommentBlocks(page));
          let added = 0;
          for (const comment of parsed) {
            if (seen.has(comment.key)) {
              continue;
            }

            seen.add(comment.key);
            comments.push(comment);
            added += 1;
          }

          pages += 1;
          if (comments.length >= maxComments) {
            break;
          }

          // 一页都没新增 ⇒ 已经滚不动了（评论区到底 / 懒加载结束），别空转到页数上限
          if (added === 0 && i > 0) {
            break;
          }

          await scrollCommentPanel(page, 2);
        }

        return { comments, pages };
      });

      const sliced = collected.comments.slice(0, maxComments);
      const truncated = collected.comments.length > maxComments;

      log.info(
        `comment.list 成功：id=${itemId} 页数=${collected.pages} 条数=${sliced.length} ` +
          `置顶=${sliced.filter((comment) => comment.pinned).length}`,
      );

      reply(inFrame, {
        ok: true,
        error: null,
        itemId,
        pages: collected.pages,
        truncated,
        comments: sliced,
        note: truncated ? `只回了前 ${maxComments} 条（后面还有）` : null,
      });
    } catch (error) {
      failComment(inFrame, `comment.list(${itemId})`, error, { comments: [] });
    }
  };

  const handleCommentReply = async (inFrame: Frame): Promise<void> => {
    const itemId = str(inFrame.data?.itemId);
    const text = str(inFrame.data?.text);
    const commit = inFrame.data?.commit !== false;
    const target = {
      commentId: str(inFrame.data?.commentId) ?? null,
      author: str(inFrame.data?.author) ?? null,
      text: str(inFrame.data?.textMatch) ?? null,
    };

    if (!itemId || !text) {
      reply(inFrame, { ok: false, error: "comment.reply 缺少 itemId 或 text", code: "args" });
      return;
    }

    try {
      const outcome = await withCommentPage(itemId, "comment.reply", async (page) => {
        // 找目标评论：评论区是懒加载 + 虚拟滚动，目标可能排在很后面。
        // 2026-12-19 真机：主人的 @ 是第 66 条，旧逻辑只往下滚 3 步就报「找不到这条评论」；
        // 现在像 comment.list 一样边滚边找（最多 REPLY_SEARCH_ROUNDS 轮 × 每轮 2 步）。
        let blocks = await readCommentBlocks(page);
        let hit = pickCommentTarget(blocks, target);

        for (let round = 0; hit.index < 0 && round < REPLY_SEARCH_ROUNDS; round += 1) {
          await scrollCommentPanel(page, 2);
          blocks = await readCommentBlocks(page);
          hit = pickCommentTarget(blocks, target);
        }

        if (hit.index < 0) {
          return { ok: false as const, code: "target", error: hit.problem };
        }

        const block = blocks[hit.index];
        if (!block) {
          return {
            ok: false as const,
            code: "target",
            error: "挑中的评论块在下一次快照里消失了（页面重排），请重试。",
          };
        }

        await clickCommentReply(page, block);
        let input: Awaited<ReturnType<typeof findCommentInput>>;
        try {
          input = await waitForCommentInput(page, 4_000);
        } catch (inputError) {
          // 2026-12-19 晚真机：坐标点 replyBox 后评论面板整个消失（快照 dataE2e 里没有 comment-item）
          // → 改用 DOM 在带目标 commentId 的评论块里点「回复」按钮兜底，再等编辑器出现。
          let domClicked = false;
          if (target.commentId) {
            domClicked = await clickReplyByCommentId(page, target.commentId).catch(() => false);
          }
          log.warn(
            `comment.reply 点回复后输入框没出现（${inputError instanceof Error ? inputError.message : String(inputError)}），` +
              `DOM 兜底点击：${domClicked ? "已点" : "没点到（评论面板可能已被关掉）"}`,
          );
          if (!domClicked) {
            throw inputError;
          }
          input = await waitForCommentInput(page, 6_000);
        }
        await input.click({ timeout: 5_000 }).catch(() => undefined);
        await page.waitForTimeout(300);

        // ⚠️ 实测踩过的坑：点「回复」后输入框自带 `@某人`，覆盖式写入会把它冲掉 ⇒ 变成顶层评论
        const prefix = await readCommentInput(input);
        // 2026-12-19 晚真机：新版回复编辑器（Draft 的 div[contenteditable]）点「回复」后本来就是空的（"\n"），
        // 不再自动塞 `@某人` 前缀 —— 回复关系由「点了哪条评论的回复」+ reply_id 维持。
        // 旧版 textarea 才会带 @ 前缀。所以：带 @ 前缀 → 照旧保留；空 → 放行（不强行要 @）；其他内容 → 还是停。
        const hadAtPrefix = hasAtPrefix(prefix);
        if (!hadAtPrefix && collapse(prefix).length > 0) {
          return {
            ok: false as const,
            code: "no_at_prefix",
            error: `点「回复」后输入框里有意外内容（不是 @ 前缀也不是空）：「${collapse(prefix).slice(0, 40)}」——已停止，什么都没发。`,
          };
        }

        // 只在已有内容后**追加**：End 把光标放到末尾，再逐字打（不用 fill）
        await page.keyboard.press("End");
        await page.keyboard.type(text, { delay: 12 });
        await page.waitForTimeout(300);

        const filled = await readCommentInput(input);
        const bodyOk = collapse(filled).includes(collapse(text).slice(0, 6));
        const prefixOk = !hadAtPrefix || hasAtPrefix(filled);
        if (!prefixOk || !bodyOk) {
          return {
            ok: false as const,
            code: "input",
            error: `输入框内容不对（正文丢了/前缀变了），已停止：当前是「${collapse(filled).slice(0, 60)}」`,
          };
        }
        if (!commit) {
          await clearCommentInput(page);
          await page.keyboard.press("Escape");
          return {
            ok: true as const,
            dryRun: true,
            matchedBy: hit.matchedBy,
            filled: collapse(filled),
            note: "干跑：已点开回复、写入并校验正文（带 @ 前缀的布局会保留前缀），但没有提交（对方看不到任何东西）",
          };
        }

        const submitted = await submitComment(page, input);
        if (!submitted) {
          return {
            ok: false as const,
            code: "submit",
            error: "回车与「发送」都没提交成功（输入框里还留着内容）。别当成发出去了。",
          };
        }

        // 回读：滚到底找自己那条（提交成功 ≠ 页面上看得到）
        await scrollCommentPanel(page, 3);
        const probe = collapse(text).slice(0, 10);
        const echo = parseCommentBlocks(await readCommentBlocks(page)).find((comment) =>
          collapse(comment.text).includes(probe),
        );

        return {
          ok: true as const,
          dryRun: false,
          matchedBy: hit.matchedBy,
          readback: echo !== null,
          echoId: echo?.id ?? null,
          note: echo
            ? "已回读确认：这条回复出现在评论区"
            : "已提交，但没在页面上回读到（可能还在加载）：别断言对方一定看到了",
        };
      });

      if (!outcome.ok) {
        log.warn(`comment.reply 失败（code=${outcome.code}）：${outcome.error}`);
        reply(inFrame, { ok: false, error: outcome.error, code: outcome.code, itemId });
        return;
      }

      log.info(
        `comment.reply 成功：id=${itemId} matchedBy=${outcome.matchedBy} dryRun=${outcome.dryRun} ` +
          `readback=${outcome.dryRun ? "-" : String(outcome.readback)}`,
      );

      reply(inFrame, { error: null, itemId, ...outcome });
    } catch (error) {
      failComment(inFrame, `comment.reply(${itemId})`, error);
    }
  };

  // ── 连接 ──
  link = new ChannelLink({
    url: config.serverUrl,
    token: config.token,
    heartbeatIntervalMs: config.heartbeatIntervalMs,
    deadAfterMs: config.deadAfterMs,
    log,
    buildHello: () =>
      makeFrame("hello", {
        version: PROTOCOL_VERSION,
        platform: PLATFORM,
        driver: DRIVER,
        selfId: selfUid,
        capabilities: [...CAPABILITIES],
      }),
    onFrame: handleServerFrame,
    onConnected: () => {
      // 登录事件往往早于连接建立：连上就补报一次，否则服务端一直显示 unknown
      login.emitState();
      send(makeFrame("browser.state", { ...browser.current }));
    },
  });

  // ── 定时体检：刷新会话名（入站补昵称用）+ 播状态 + DOM 兜底 ──
  let lastKeepAliveAt = 0;

  const healthTimer = setInterval(() => {
    void (async () => {
      try {
        // 自愈入口（幂等）：浏览器不在 / 页面崩了都排一次重建。
        // ⚠️ 这里以前是 `if (!browser.isStarted) return;` —— context 关闭时 isStarted 已经是
        // false，于是下面「crashed → 重建」那条分支**永远走不到**，崩溃后只能等外部拉起（BUG-11）。
        if (!browser.isStarted) {
          browser.requestRebuild("体检发现浏览器不在");
        } else if (browser.current.page === "crashed") {
          browser.requestRebuild("体检发现页面崩溃");
        }

        // 每 60 秒必播一次 browser.state（**崩溃 / 未启动时也播**）：
        // 服务端拿它当「sidecar 还活着」的活性证据，以及「页面是不是 crashed/closed」的判据。
        const memoryMb = await browser.heapMb();
        send(
          makeFrame("browser.state", {
            ...browser.current,
            memoryMb,
            lastAction: browser.isStarted ? "体检" : "体检（浏览器不可用）",
          }),
        );

        if (!browser.isStarted) {
          return;
        }

        const page = browser.page;
        const health = await pageHealth(page);
        if (!health.url.includes("/chat")) {
          return;
        }

        const rows = await listConversations(page).catch(() => []);
        if (rows.length > 0) {
          names.refreshFromRows(rows);
        }

        // ── 会话保活（对齐旧基座的长连语义）───────────────────────────
        // 旧基座 douyin-im 自己维护协议长连，不存在「没人订阅」的问题；
        // 浏览器底座是蹭页面会话：页面掉回列表页后抖音就不再推帧。
        // 这里在「入站静默超过 3 分钟」时重新打开最近会话，把订阅接回来。
        if (inbound.silenceMs > 3 * 60 * 1000) {
          const now = Date.now();
          if (now - lastKeepAliveAt > 2 * 60 * 1000) {
            lastKeepAliveAt = now;
            log.warn(
              `入站已静默 ${Math.round(inbound.silenceMs / 1000)}s，尝试重新打开最近会话（保活）`,
            );
            const reopened = await openMostRecentConversation(page).catch(() => null);
            if (reopened) {
              log.info(`保活：已重新打开会话 ${reopened}`);
              await page.bringToFront().catch(() => undefined);
            } else {
              log.warn("保活：没能打开会话（列表为空？稍后重试）");
            }
          }
        }

        await inbound.scanDom(page);
      } catch (error) {
        log.debug(`体检失败（忽略）：${error instanceof Error ? error.message : String(error)}`);
      }
    })();
  }, HEALTH_INTERVAL_MS);

  const shutdown = (signal: string): void => {
    log.info(`收到 ${signal}，正在退出`);
    clearInterval(healthTimer);
    link?.stop();
    void browser.stop().finally(() => {
      log.info("抖音 Web sidecar 已退出");
      process.exit(0);
    });
  };

  process.once("SIGINT", () => shutdown("SIGINT"));
  process.once("SIGTERM", () => shutdown("SIGTERM"));
  process.on("unhandledRejection", (reason) => {
    log.error(`未处理的 Promise 拒绝：${reason instanceof Error ? reason.message : String(reason)}`);
  });
  // BUG-11：浏览器崩了之后，Playwright 的事件回调 / 在飞的协议调用会把异常直接甩到事件循环上。
  // 只接 unhandledRejection 不够 —— 同步抛出的那条走的是 uncaughtException，Node 默认行为是
  // **打印栈并退出**（真机现象：context 关闭后进程直接没了，4 分钟后才被外部拉起）。
  // 所以这里兜住：记日志、进程继续跑（自愈重建 + 服务端看护都还需要它活着）。
  process.on("uncaughtException", (error) => {
    const detail = error instanceof Error ? `${error.message}\n${error.stack ?? ""}` : String(error);

    // 唯一"继续不了"的一类：内存耗尽。记完 FATAL 就退出，别让半死的进程继续骗人
    if (isUnrecoverable(error)) {
      log.error(`[FATAL] 未捕获异常且无法继续（内存耗尽），进程退出：${detail}`);
      process.exit(1);
      return;
    }

    log.error(`未捕获异常（已兜住，进程继续运行）：${detail}`);
  });

  // 先起浏览器（登录/收发都要它），再连 Server（Server 没起来也不致命，会一直退避重连）
  try {
    await browser.start();
  } catch (error) {
    log.error(`浏览器启动失败：${error instanceof Error ? error.message : String(error)}`);
    // 起不来也要自愈：开机那一刻的失败（profile 被锁 / 上一只 Chromium 还没退干净）往往是暂时的，
    // 排一次带退避的重建，比留一个"进程活着、浏览器永远没有"的僵尸进程强
    browser.requestRebuild("启动失败");
  }

  // 浏览器一起来就挂上「会话模板采集」——必须**早于**打开私信页，
  // 否则页面的 get_message_by_init / 轮询请求会在挂载前跑掉，首次发送就没模板（2026-11-21 实测）
  try {
    if (browser.isStarted) {
      sendApi.attach(browser.browserContext);
    }
  } catch (error) {
    log.warn(`会话模板采集未挂上：${error instanceof Error ? error.message : String(error)}`);
  }

  // 已有 profile（登录态还在）就顺手把 selfId 探出来
  if (await browser.isLoggedIn().catch(() => false)) {
    selfUid = await browser.selfUid().catch(() => null);
    log.info(`检测到已有登录态：selfId=${selfUid ?? "(未探测到)"}`);

    // 走 startLogin：它发现已登录 → markOnline（上报 login.state=online）+ 打开 /chat。
    // 之前这里只 emitState()，状态还是 unknown —— 服务端/客户端一直显示"未知"（2026-11-20 真机发现）。
    void login
      .startLogin()
      .then(async () => {
        // 启动/重建后**必须点开一个会话**：停在列表页时抖音不往 WS 推新消息
        //（2026-11-22 真机：重启后入站全哑，点开会话立刻恢复）
        await prepareInboundSubscription("启动后");
      })
      .catch((error: unknown) => {
        log.warn(`补报登录态失败：${error instanceof Error ? error.message : String(error)}`);
      });
  }

  await link.start();
}

/**
 * 这个异常是不是"继续跑也没意义"的那一类。
 *
 * 只有内存耗尽算：其余的（Playwright 的 Target closed、页面不可用…）都能靠自愈重建恢复，
 * 一律退出反而会把"本来能自己回来"的场景变成一次真实停服。
 */
function isUnrecoverable(error: unknown): boolean {
  const text = error instanceof Error ? `${error.name} ${error.message}` : String(error);
  return /heap out of memory|ERR_MEMORY_ALLOCATION_FAILED|Cannot allocate memory|ENOMEM|out of memory/i.test(
    text,
  );
}

main().catch((error: unknown) => {
  process.stderr.write(`[FATAL] 抖音 Web sidecar 启动失败：${error instanceof Error ? error.message : String(error)}\n`);
  process.exitCode = 1;
});
