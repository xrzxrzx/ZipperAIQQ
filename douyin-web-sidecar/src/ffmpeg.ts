/**
 * **外部 ffmpeg 进程**：抽帧（JPEG）与抽音（16 kHz 单声道 PCM WAV）。
 *
 * 为什么这一层存在（v0.7.1 真机证据，2026-12-14）：
 *   Playwright 自带的 Chromium **不含 H.264/AAC 专有编解码器**，而抖音视频正是 H.264/AAC。
 *   于是页面里 `<video>` 报 `MediaError code=4`、`decodeAudioData` 报 `EncodingError` ——
 *   解析与下载全成功（35 MB 到手），死在浏览器内解码这一步。
 *   部署脚本现在会往服务器带一份 ffmpeg（`tools/ffmpeg`），所以改用它。
 *   页面解码路径保留在 `media.ts` 里**仅作回退**（那是 B4 的既有实现）。
 *
 * 本文件的边界：
 *   - 只管「构造参数 + 起子进程 + 读产出 + 少量媒体头解析」，不认识 Playwright、不认识 WS 帧；
 *   - 纯函数（`buildFrameArgs` / `buildAudioArgs` / `probeMp4DurationMs` / `readJpegSize` /
 *     `readWavInfo` / `patchWavSizes`）**不碰外部世界**，`node --test` 可以直接喂字节验证；
 *   - 唯一碰 `child_process` / `fs` 的是 `resolveFfmpegPath` 与 `runFfmpeg`。
 *
 * 为什么不抛 `media.ts` 的 `MediaError`：那会造成 `media.ts ↔ ffmpeg.ts` 循环导入。
 * 这里给一个**同形状**的 {@link FfmpegError}（`code` 给程序看、中文消息给人看），
 * 由 `media.ts` 决定是回退还是包成 `MediaError` 往上抛。
 */

import { spawn, type ChildProcess } from "node:child_process";
import { statSync } from "node:fs";
import { mkdir, unlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

/** 抽音的目标格式：ASR 只认 16 kHz 单声道 PCM（与页面路径产出一致，下游不用改）。 */
export const AUDIO_SAMPLE_RATE = 16_000;
export const AUDIO_CHANNELS = 1;

/** 本文件所在目录（`src/` 或 `dist/`）；sidecar 根目录是它的上一级 —— 两个位置都成立。 */
const MODULE_DIR = path.dirname(fileURLToPath(import.meta.url));
const SIDECAR_DIR = path.resolve(MODULE_DIR, "..");

/** 部署脚本带上来的 ffmpeg 位置：`<sidecar 目录>/../tools/ffmpeg/`（Linux 上不带 `.exe`）。 */
const DEFAULT_FFMPEG_DIR = path.resolve(SIDECAR_DIR, "..", "tools", "ffmpeg");
const DEFAULT_FFMPEG_NAMES = ["ffmpeg.exe", "ffmpeg"] as const;

/** `-q:v` 是 mjpeg 的量化档（2 最好、31 最差）。4 ≈ 页面路径的 JPEG quality 0.8。 */
const MJPEG_QUALITY = 4;

/** stdout / stderr 的硬上限：子进程失控时不许把内存吃光（stderr 只留开头一段够报错）。 */
const MAX_STDOUT_BYTES = 64 * 1024 * 1024;
const MAX_STDERR_BYTES = 8 * 1024;

/** 报错时带上的参数摘要长度上限（参数里有完整路径，别把日志刷爆）。 */
const ARG_SNIPPET_MAX = 200;

/** ffmpeg 调用失败（启动不了 / 退出码非 0 / 超时 / 输出过大）。 */
export class FfmpegError extends Error {
  public readonly code: "spawn" | "exit" | "timeout" | "too_large";

  public constructor(code: FfmpegError["code"], message: string) {
    super(message);
    this.name = "FfmpegError";
    this.code = code;
  }
}

// ═══════════════════════════ ① 找 ffmpeg ═══════════════════════════

/**
 * 解析 ffmpeg 可执行文件。
 *
 * 顺序：**显式配置** → `<sidecar>/../tools/ffmpeg/ffmpeg`（部署目录）→ PATH 上的 `ffmpeg`。
 *
 * @param configured `config.json` 的 `ffmpegPath`。空 / 未给 = 自动探测。
 *   给了但指不到（路径不存在、PATH 里也没有）就返回 `null` —— **不抛**：
 *   找不到 ffmpeg 不是致命错误，调用方要能安静地落回页面解码。
 */
export function resolveFfmpegPath(configured?: string | null): string | null {
  const wanted = configured?.trim();
  if (wanted && wanted.length > 0) {
    // 裸命令名（`ffmpeg` / `ffmpeg.exe`）：交给 PATH
    if (!wanted.includes("/") && !wanted.includes(path.sep)) {
      return searchPath(wanted);
    }

    // 带路径：绝对路径照用；相对路径按「当前工作目录」和「sidecar 目录」各试一次
    // （服务端以部署根目录为 cwd 启动，两种写法在真实部署里都见过）
    const candidates = path.isAbsolute(wanted)
      ? [wanted]
      : [path.resolve(wanted), path.resolve(SIDECAR_DIR, wanted)];
    for (const candidate of candidates) {
      if (isFile(candidate)) {
        return candidate;
      }
    }

    return null;
  }

  for (const name of DEFAULT_FFMPEG_NAMES) {
    const candidate = path.join(DEFAULT_FFMPEG_DIR, name);
    if (isFile(candidate)) {
      return candidate;
    }
  }

  return searchPath("ffmpeg");
}

function isFile(candidate: string): boolean {
  try {
    return statSync(candidate).isFile();
  } catch {
    return false;
  }
}

/** 在 PATH 里找命令（Windows 上按 `PATHEXT` 补扩展名，`ffmpeg` → `ffmpeg.exe`）。 */
function searchPath(command: string): string | null {
  const raw = process.env.PATH;
  if (!raw) {
    return null;
  }

  const hasExtension = path.extname(command).length > 0;
  const extensions =
    process.platform === "win32"
      ? (process.env.PATHEXT ?? ".EXE;.CMD;.BAT").split(";").filter((ext) => ext.trim().length > 0)
      : [""];

  const names = new Set<string>([command]);
  if (!hasExtension) {
    for (const ext of extensions) {
      names.add(`${command}${ext.toLowerCase()}`);
      names.add(`${command}${ext.toUpperCase()}`);
    }
  }

  for (const dir of raw.split(path.delimiter)) {
    if (dir.trim().length === 0) {
      continue;
    }

    for (const name of names) {
      const candidate = path.join(dir, name);
      if (isFile(candidate)) {
        return candidate;
      }
    }
  }

  return null;
}

// ═══════════════════════════ ② 参数（纯函数） ═══════════════════════════

/**
 * 取**单个时间点的一帧 JPEG**到 stdout。
 *
 * 两个要点：
 *   ① `-ss` 放在 `-i` **前面** —— 输入侧 seek 只解到最近关键帧，比输出侧 seek 快一个数量级
 *      （ffmpeg 默认开 `-accurate_seek`，所以快的同时仍会精确到目标帧）；
 *   ② `-frames:v 1` 让它在第一帧就收工，否则会把整条视频解一遍。
 *
 * @param file 本地视频文件（ffmpeg 直接读文件，比走管道喂 35 MB 快得多）
 * @param atMs 时间点（毫秒，负数按 0 算）
 * @param maxWidth 输出宽度上限；高度按 `-2` 自适应（保持宽高比且为偶数）
 */
export function buildFrameArgs(file: string, atMs: number, maxWidth: number): string[] {
  const seconds = Math.max(0, Number.isFinite(atMs) ? atMs : 0) / 1000;
  const width = Math.max(2, Math.round(Number.isFinite(maxWidth) ? maxWidth : 0));

  return [
    "-hide_banner",
    "-loglevel",
    "error",
    "-nostdin",
    "-ss",
    seconds.toFixed(3),
    "-i",
    file,
    "-frames:v",
    "1",
    // 单引号是给 ffmpeg 的**滤镜解析器**看的（参数数组不经过 shell）：把表达式里的逗号包住
    "-vf",
    `scale='min(${width},iw)':-2`,
    "-q:v",
    String(MJPEG_QUALITY),
    "-f",
    "image2pipe",
    "-vcodec",
    "mjpeg",
    "pipe:1",
  ];
}

/**
 * 取一段音频窗口，输出 **16 kHz 单声道 PCM16 WAV** 到 stdout。
 *
 * `-t` 放在 `-i` 之后（= 输出侧限长），`-ss` 仍在前面走快速定位。
 *
 * @param file 本地视频文件
 * @param startMs 窗口起点（毫秒）
 * @param durationMs 窗口长度（毫秒，至少 1 毫秒）
 */
export function buildAudioArgs(file: string, startMs: number, durationMs: number): string[] {
  const from = Math.max(0, Number.isFinite(startMs) ? startMs : 0) / 1000;
  const length = Math.max(1, Number.isFinite(durationMs) ? durationMs : 0) / 1000;

  return [
    "-hide_banner",
    "-loglevel",
    "error",
    "-nostdin",
    "-ss",
    from.toFixed(3),
    "-i",
    file,
    "-vn",
    "-t",
    length.toFixed(3),
    "-ac",
    String(AUDIO_CHANNELS),
    "-ar",
    String(AUDIO_SAMPLE_RATE),
    "-acodec",
    "pcm_s16le",
    "-f",
    "wav",
    "pipe:1",
  ];
}

// ═══════════════════════════ ③ 跑子进程 ═══════════════════════════

/**
 * 跑一次 ffmpeg，把 stdout 全收下。
 *
 * 纪律（`docs/04-规范/TypeScript编码规范.md` §6）：设超时、stdout/stderr 都要有上限、
 * 非 0 退出即失败、超时 `kill` 掉 —— 不许留僵尸子进程。
 *
 * @throws FfmpegError `spawn`（起不来）/ `timeout` / `exit`（退出码非 0 或没有输出）/ `too_large`
 */
export function runFfmpeg(execPath: string, args: readonly string[], timeoutMs: number): Promise<Buffer> {
  return new Promise<Buffer>((resolve, reject) => {
    let settled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const out: Buffer[] = [];
    const err: Buffer[] = [];
    let outBytes = 0;
    let errBytes = 0;

    let child: ChildProcess;
    try {
      child = spawn(execPath, [...args], { stdio: ["ignore", "pipe", "pipe"], windowsHide: true });
    } catch (error) {
      // spawn 对「文件不存在」也可能不同步抛（Windows 下走 'error' 事件），两条路都兜
      reject(new FfmpegError("spawn", `ffmpeg 启动失败（${execPath}）：${describe(error)}`));
      return;
    }

    const settle = (failure: FfmpegError | null, value?: Buffer): void => {
      if (settled) {
        return;
      }

      settled = true;
      if (timer !== null) {
        clearTimeout(timer);
        timer = null;
      }

      try {
        if (!child.killed && child.exitCode === null) {
          child.kill("SIGKILL");
        }
      } catch {
        // 已经退出了：没什么可杀的
      }

      if (failure) {
        reject(failure);
        return;
      }

      resolve(value ?? Buffer.alloc(0));
    };

    timer = setTimeout(
      () => settle(new FfmpegError("timeout", `ffmpeg 超时（${timeoutMs} 毫秒）已终止：${snippetArgs(args)}`)),
      Math.max(1, timeoutMs),
    );

    child.once("error", (error: Error) => {
      settle(new FfmpegError("spawn", `ffmpeg 启动失败（${execPath}）：${describe(error)}`));
    });

    child.stdout?.on("data", (chunk: Buffer) => {
      outBytes += chunk.length;
      if (outBytes > MAX_STDOUT_BYTES) {
        settle(new FfmpegError("too_large", `ffmpeg 输出超过 ${Math.round(MAX_STDOUT_BYTES / 1024 / 1024)} MiB，已终止`));
        return;
      }

      out.push(chunk);
    });

    // stderr 必须读走：管道写满会把子进程卡死；只留开头一段够定位问题
    child.stderr?.on("data", (chunk: Buffer) => {
      if (errBytes >= MAX_STDERR_BYTES) {
        return;
      }

      errBytes += chunk.length;
      err.push(chunk);
    });

    child.once("close", (code: number | null, signal: string | null) => {
      if (settled) {
        return;
      }

      const errorText = snippet(Buffer.concat(err).toString("utf8"), 300);
      if (code !== 0) {
        settle(new FfmpegError("exit", `ffmpeg 退出码 ${code ?? `信号 ${signal ?? "?"}`}：${errorText}`));
        return;
      }

      const output = Buffer.concat(out);
      if (output.length === 0) {
        settle(new FfmpegError("exit", `ffmpeg 没有输出任何数据：${errorText}`));
        return;
      }

      settle(null, output);
    });
  });
}

// ═══════════════════════════ ④ 媒体头解析（纯函数） ═══════════════════════════

/** `moov/mvhd` 里的时长（毫秒）。解析不出来返回 0（调用方按「不知道时长」处理）。 */
export function probeMp4DurationMs(mp4: Buffer): number {
  if (mp4.length < 16) {
    return 0;
  }

  try {
    const moov = findBox(mp4, 0, mp4.length, "moov");
    if (!moov) {
      return 0;
    }

    const mvhd = findBox(mp4, moov.start, moov.end, "mvhd");
    if (!mvhd) {
      return 0;
    }

    const base = mvhd.start;
    const version = mp4[base] ?? 0;

    // v0：creation(4) modification(4) timescale(4) duration(4)
    // v1：creation(8) modification(8) timescale(4) duration(8)
    const timescale = version === 1 ? safeUInt32(mp4, base + 20) : safeUInt32(mp4, base + 12);
    const duration = version === 1 ? safeUInt64(mp4, base + 24) : safeUInt32(mp4, base + 16);
    if (timescale === null || duration === null || timescale <= 0) {
      return 0;
    }

    return Math.round((duration / timescale) * 1000);
  } catch {
    // 结构不合流派（碎片 mp4 / 损坏）：当不知道时长，绝不抛
    return 0;
  }
}

/** 从 JPEG 头里读画面尺寸（`SOF0..SOF15`，排除 DHT/JPG/DAC）。 */
export function readJpegSize(jpeg: Buffer): { width: number; height: number } | null {
  if (jpeg.length < 4 || jpeg[0] !== 0xff || jpeg[1] !== 0xd8) {
    return null;
  }

  let offset = 2;
  while (offset + 9 < jpeg.length) {
    if (jpeg[offset] !== 0xff) {
      offset += 1;
      continue;
    }

    const marker = jpeg[offset + 1] ?? 0;

    // 无长度字段的标记：填充 / 复位 / RSTn
    if (marker === 0xff || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd9)) {
      offset += 2;
      continue;
    }

    const segmentLength = jpeg.readUInt16BE(offset + 2);
    if (segmentLength < 2) {
      return null;
    }

    const isStartOfFrame =
      marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc;
    if (isStartOfFrame) {
      const height = jpeg.readUInt16BE(offset + 5);
      const width = jpeg.readUInt16BE(offset + 7);
      return width > 0 && height > 0 ? { width, height } : null;
    }

    offset += 2 + segmentLength;
  }

  return null;
}

/** WAV 里我们关心的几个字段（服务端 `WavSlicer` 要的也是这几个）。 */
export interface WavInfo {
  sampleRate: number;
  channels: number;
  bitsPerSample: number;
  dataOffset: number;
  dataLength: number;
}

/** 读标准 RIFF/WAVE 头；不是合法 WAV 就 `null`。 */
export function readWavInfo(wav: Buffer): WavInfo | null {
  if (wav.length < 12 || wav.toString("latin1", 0, 4) !== "RIFF" || wav.toString("latin1", 8, 12) !== "WAVE") {
    return null;
  }

  let sampleRate = 0;
  let channels = 0;
  let bitsPerSample = 0;

  for (const chunk of listChunks(wav)) {
    if (chunk.id === "fmt " && chunk.size >= 16 && chunk.payload + 16 <= wav.length) {
      channels = wav.readUInt16LE(chunk.payload + 2);
      sampleRate = wav.readUInt32LE(chunk.payload + 4);
      bitsPerSample = wav.readUInt16LE(chunk.payload + 14);
    }

    if (chunk.id === "data") {
      const declared = chunk.size;
      const available = wav.length - chunk.payload;
      const dataLength = declared > 0 && declared !== 0xffffffff && declared <= available ? declared : available;
      if (sampleRate <= 0 || channels <= 0) {
        return null;
      }

      return { sampleRate, channels, bitsPerSample, dataOffset: chunk.payload, dataLength };
    }
  }

  return null;
}

/**
 * 把 WAV 头里「未知」的长度字段改对。
 *
 * 为什么要这一步：ffmpeg 输出到**管道**时无法回填头部，`RIFF` 总长与 `data` 长度会写成
 * `0xFFFFFFFF`。页面路径自己封的 WAV 是真长度，下游 ASR / 服务端 `WavSlicer` 也按真长度读 ——
 * 所以这里补一次，保证两条路径产出的字节**同格式**。
 *
 * @returns 头本来就对时**原样返回**（不改字节，幂等）
 */
export function patchWavSizes(wav: Buffer): Buffer {
  const info = readWavInfo(wav);
  if (!info) {
    return wav;
  }

  for (const chunk of listChunks(wav)) {
    if (chunk.id !== "data") {
      continue;
    }

    const declared = chunk.size;
    if (declared === info.dataLength && wav.readUInt32LE(4) === wav.length - 8) {
      return wav;
    }

    const patched = Buffer.from(wav);
    patched.writeUInt32LE(Math.min(info.dataLength, 0xfffffffe), chunk.payload - 4);
    patched.writeUInt32LE(Math.min(wav.length - 8, 0xfffffffe), 4);
    return patched;
  }

  return wav;
}

/** RIFF 里的一个块（只走「8 字节头」的常见情形，够 WAV 用）。 */
interface RiffChunk {
  id: string;
  /** 头（id + size）之后的内容起点。 */
  payload: number;
  /** 头里声明的长度（可能是 `0xFFFFFFFF` 这种"未知"）。 */
  size: number;
}

function listChunks(wav: Buffer): RiffChunk[] {
  const chunks: RiffChunk[] = [];
  let offset = 12;

  while (offset + 8 <= wav.length) {
    const id = wav.toString("latin1", offset, offset + 4);
    const size = wav.readUInt32LE(offset + 4);
    chunks.push({ id, payload: offset + 8, size });

    if (id === "data") {
      // data 之后（含被截断的情形）不再有我们能用的块
      break;
    }

    const step = offset + 8 + size + (size % 2);
    if (size < 0 || step <= offset || step > wav.length) {
      break;
    }

    offset = step;
  }

  return chunks;
}

/** 盒子（box）的**内容**区间：`start` 是头之后，`end` 是盒子末尾。 */
interface BoxRange {
  start: number;
  end: number;
}

/** 在一段盒子里找第一层同名盒子；大小字段为 1（64 位）/ 0（到末尾）都处理。 */
function findBox(buffer: Buffer, start: number, end: number, type: string): BoxRange | null {
  let offset = start;
  while (offset + 8 <= end) {
    const declaredSize = buffer.readUInt32BE(offset);
    const kind = buffer.toString("latin1", offset + 4, offset + 8);
    let header = 8;
    let size = declaredSize;

    if (declaredSize === 1) {
      if (offset + 16 > end) {
        return null;
      }

      size = safeUInt64(buffer, offset + 8) ?? 0;
      header = 16;
    } else if (declaredSize === 0) {
      size = end - offset;
    }

    if (size < header || offset + size > end) {
      return null;
    }

    if (kind === type) {
      return { start: offset + header, end: offset + size };
    }

    offset += size;
  }

  return null;
}

function safeUInt32(buffer: Buffer, offset: number): number | null {
  return offset + 4 <= buffer.length ? buffer.readUInt32BE(offset) : null;
}

function safeUInt64(buffer: Buffer, offset: number): number | null {
  if (offset + 8 > buffer.length) {
    return null;
  }

  const value = buffer.readBigUInt64BE(offset);
  // 超过 2^53 的时长没有任何意义（那是一条几百年的视频），直接当不知道
  return value > BigInt(Number.MAX_SAFE_INTEGER) ? null : Number(value);
}

// ═══════════════════════════ ⑤ 临时视频文件 ═══════════════════════════

let tempSequence = 0;

/**
 * 把视频字节写成一个临时文件（ffmpeg 从文件读比从管道读 35 MB 快得多）。
 *
 * @param tempDir 落点目录；不给就用 `os.tmpdir()`（`main.ts` 会传配置里的 `workDir`）
 */
export async function writeTempVideo(mp4: Buffer, tempDir?: string): Promise<string> {
  const dir = tempDir !== undefined && tempDir.trim().length > 0 ? tempDir : os.tmpdir();
  await mkdir(dir, { recursive: true });

  tempSequence += 1;
  const file = path.join(dir, `zipper-media-${process.pid}-${Date.now()}-${tempSequence}.mp4`);
  await writeFile(file, mp4);
  return file;
}

/** 删临时文件：删不掉也不影响功能（残留一份 mp4 而已，不值得把请求弄挂）。 */
export async function removeTempFile(file: string | null): Promise<void> {
  if (!file) {
    return;
  }

  await unlink(file).catch(() => undefined);
}

// ═══════════════════════════ ⑥ 小工具 ═══════════════════════════

function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function snippet(text: string, max = 120): string {
  const flat = text.replace(/\s+/g, " ").trim();
  return flat.length <= max ? flat : `${flat.slice(0, max)}…`;
}

/** 报错时带上参数摘要（参数里只有本地临时路径与滤镜，不含 URL / 密钥）。 */
function snippetArgs(args: readonly string[]): string {
  const text = args.join(" ");
  return text.length <= ARG_SNIPPET_MAX ? text : `${text.slice(0, ARG_SNIPPET_MAX)}…`;
}
