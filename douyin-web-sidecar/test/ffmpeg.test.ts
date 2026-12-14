/**
 * `ffmpeg.ts` 的纯函数 + 子进程封装（v0.7.1：抽帧/抽音改走外部 ffmpeg）。
 *
 * **不碰真的 ffmpeg 二进制**（CI 在 Linux 上跑，路径与名字都不同）：
 *   - 参数与媒体头解析全部喂构造出来的字节；
 *   - `runFfmpeg` 那几条用 `process.execPath` 顶替 ffmpeg —— 验的是「收 stdout / 非 0 退出 / 超时」这套管道纪律。
 */

import { test } from "node:test";
import assert from "node:assert/strict";
import path from "node:path";
import process from "node:process";
import os from "node:os";
import { fileURLToPath } from "node:url";

import {
  AUDIO_CHANNELS,
  AUDIO_SAMPLE_RATE,
  buildAudioArgs,
  buildFrameArgs,
  FfmpegError,
  patchWavSizes,
  probeMp4DurationMs,
  readJpegSize,
  readWavInfo,
  resolveFfmpegPath,
  runFfmpeg,
} from "../dist/ffmpeg.js";

// ═══════════════════════════ 参数构造 ═══════════════════════════

test("buildFrameArgs：`-ss` 在 `-i` 前（快速 seek）、`-frames:v 1`、mjpeg 到 stdout", () => {
  const args = buildFrameArgs("/tmp/a b.mp4", 1500, 600);

  const seek = args.indexOf("-ss");
  const input = args.indexOf("-i");
  assert.ok(seek >= 0 && input >= 0);
  assert.ok(seek < input, "`-ss` 必须在 `-i` 之前，否则要先把整条视频解一遍");
  assert.equal(args[seek + 1], "1.500", "毫秒要换算成秒（3 位小数）");
  assert.equal(args[input + 1], "/tmp/a b.mp4", "路径带空格也必须原样是一个参数（参数数组不过 shell）");

  const frames = args.indexOf("-frames:v");
  assert.ok(frames > input, "`-frames:v` 是输出选项，必须在 `-i` 之后");
  assert.equal(args[frames + 1], "1");

  assert.equal(args[args.indexOf("-f") + 1], "image2pipe");
  assert.equal(args[args.indexOf("-vcodec") + 1], "mjpeg");
  assert.equal(args[args.length - 1], "pipe:1");
  assert.ok(args.includes("-nostdin"), "不许让 ffmpeg 抢 stdin");
});

test("buildFrameArgs：宽度按 maxWidth 等比缩（`-2` 保偶数高度），负数/非法值不产生非法滤镜", () => {
  const normal = buildFrameArgs("v.mp4", 0, 720);
  assert.equal(normal[normal.indexOf("-vf") + 1], "scale='min(720,iw)':-2");

  const negative = buildFrameArgs("v.mp4", -500, -10);
  assert.equal(negative[negative.indexOf("-ss") + 1], "0.000", "负时间点按 0 算");
  assert.equal(negative[negative.indexOf("-vf") + 1], "scale='min(2,iw)':-2");

  const broken = buildFrameArgs("v.mp4", Number.NaN, Number.NaN);
  assert.equal(broken[broken.indexOf("-ss") + 1], "0.000");
  assert.equal(broken[broken.indexOf("-vf") + 1], "scale='min(2,iw)':-2");
});

test("buildAudioArgs：16 kHz 单声道 PCM16 WAV，`-ss` 在 `-i` 前、`-t` 在之后", () => {
  const args = buildAudioArgs("v.mp4", 2000, 3500);

  assert.equal(args[args.indexOf("-ar") + 1], "16000");
  assert.equal(args[args.indexOf("-ac") + 1], "1");
  assert.equal(args[args.indexOf("-acodec") + 1], "pcm_s16le");
  assert.equal(args[args.indexOf("-f") + 1], "wav");
  assert.ok(args.includes("-vn"), "只要音轨，别让它去解画面");

  const seek = args.indexOf("-ss");
  const input = args.indexOf("-i");
  const length = args.indexOf("-t");
  assert.ok(seek < input, "`-ss` 要在 `-i` 前");
  assert.ok(length > input, "`-t` 是输出侧限长，要在 `-i` 后");
  assert.equal(args[seek + 1], "2.000");
  assert.equal(args[length + 1], "3.500");

  // 与常量对得上：下游 ASR 只认这个口径，改了这里就该红
  assert.equal(AUDIO_SAMPLE_RATE, 16_000);
  assert.equal(AUDIO_CHANNELS, 1);
});

test("buildAudioArgs：0 / 负长度也要给 ffmpeg 一个合法数（至少 1 毫秒）", () => {
  const args = buildAudioArgs("v.mp4", 0, 0);
  assert.equal(args[args.indexOf("-t") + 1], "0.001");
  assert.equal(args[args.indexOf("-ss") + 1], "0.000");
});

// ═══════════════════════════ 找 ffmpeg ═══════════════════════════

test("resolveFfmpegPath：显式配置优先，指到已存在的文件就原样给绝对路径", () => {
  // 随便一个**确实存在**的文件顶替（本函数只判「是不是文件」，不检查是不是真 ffmpeg）
  const existing = fileURLToPath(new URL("./ffmpeg.test.ts", import.meta.url));
  assert.equal(resolveFfmpegPath(existing), existing);
});

test("resolveFfmpegPath：配置指不到就返回 null（不抛），也不偷偷换别的路径", () => {
  const missing = path.join(os.tmpdir(), "zipper-no-such-ffmpeg-xyz", "ffmpeg");
  assert.equal(resolveFfmpegPath(missing), null);

  // 相对路径同样：cwd 与 sidecar 目录都没有它就 null
  assert.equal(resolveFfmpegPath("no-such-dir/ffmpeg"), null);

  // 裸命令名走 PATH：这个名字不可能存在
  assert.equal(resolveFfmpegPath("zipper-no-such-command-xyz"), null);

  // 空串 / 纯空格 = 当成"没配置"（走自动探测），这里只要求不抛
  assert.doesNotThrow(() => resolveFfmpegPath("   "));
});

test("resolveFfmpegPath：不给配置时自动探测 —— 要么 null，要么给一个真实存在的文件", () => {
  const found = resolveFfmpegPath(undefined);
  if (found !== null) {
    assert.ok(path.isAbsolute(found), "自动探测到的一定是绝对路径");
  }

  assert.doesNotThrow(() => resolveFfmpegPath(null));
});

// ═══════════════════════════ MP4 时长 ═══════════════════════════

/** 造一个 box：`[size(4)][type(4)][payload]`。 */
function box(type: string, payload: Buffer): Buffer {
  const header = Buffer.alloc(8);
  header.writeUInt32BE(payload.length + 8, 0);
  header.write(type, 4, "latin1");
  return Buffer.concat([header, payload]);
}

function mvhd(version: 0 | 1, timescale: number, duration: number): Buffer {
  const payload = Buffer.alloc(version === 1 ? 120 : 100);
  payload.writeUInt8(version, 0);

  if (version === 1) {
    payload.writeUInt32BE(timescale, 20);
    payload.writeBigUInt64BE(BigInt(duration), 24);
  } else {
    payload.writeUInt32BE(timescale, 12);
    payload.writeUInt32BE(duration, 16);
  }

  return box("mvhd", payload);
}

function mp4With(mvhdBox: Buffer): Buffer {
  return Buffer.concat([
    box("ftyp", Buffer.from("isomiso2mp41", "latin1")),
    box("moov", Buffer.concat([mvhdBox, box("free", Buffer.alloc(4))])),
    box("mdat", Buffer.alloc(64)),
  ]);
}

test("probeMp4DurationMs：读 moov/mvhd 的 timescale 与 duration（v0 / v1 都认）", () => {
  // 真机那条：时长 268967ms、units_per_second=1000 的常见形状
  assert.equal(probeMp4DurationMs(mp4With(mvhd(0, 1000, 268_967))), 268_967);
  assert.equal(probeMp4DurationMs(mp4With(mvhd(1, 1000, 28_666))), 28_666);
  // timescale != 1000 时要做除法
  assert.equal(probeMp4DurationMs(mp4With(mvhd(0, 600, 9_000))), 15_000);
});

test("probeMp4DurationMs：结构不合流派一律 0，绝不抛", () => {
  assert.equal(probeMp4DurationMs(Buffer.alloc(0)), 0);
  assert.equal(probeMp4DurationMs(Buffer.alloc(4)), 0);
  assert.equal(probeMp4DurationMs(Buffer.from("not an mp4 at all", "latin1")), 0);
  assert.equal(probeMp4DurationMs(mp4With(mvhd(0, 0, 5_000))), 0, "timescale=0 不能除出 Infinity");
  // 盒子声明长度越界（被截断的文件）
  assert.equal(probeMp4DurationMs(mp4With(mvhd(0, 1000, 1000)).subarray(0, 40)), 0);
});

// ═══════════════════════════ JPEG 尺寸 ═══════════════════════════

/** 最小 JPEG 头：SOI + APP0 + SOF0(高 568、宽 720) + EOI。 */
function jpegHeader(): Buffer {
  return Buffer.from([
    0xff, 0xd8, // SOI
    0xff, 0xe0, 0x00, 0x10, // APP0，长度 16
    0x4a, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
    0xff, 0xc0, 0x00, 0x11, 0x08, // SOF0，长度 17，精度 8
    0x02, 0x38, // 高 568
    0x02, 0xd0, // 宽 720
    0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
    0xff, 0xd9, // EOI
  ]);
}

test("readJpegSize：从 SOF0 读宽高（不认 DHT/JPG/DAC 那几个伪 SOF）", () => {
  assert.deepEqual(readJpegSize(jpegHeader()), { width: 720, height: 568 });

  // 不是 JPEG
  assert.equal(readJpegSize(Buffer.from("PNG?", "latin1")), null);
  assert.equal(readJpegSize(Buffer.alloc(0)), null);

  // 只有 SOI，没有 SOF
  assert.equal(readJpegSize(Buffer.from([0xff, 0xd8, 0xff, 0xd9])), null);
});

// ═══════════════════════════ WAV 头 ═══════════════════════════

/**
 * 造一条「管道版」WAV：ffmpeg 往 stdout 写时无法回填长度，`RIFF` 与 `data` 段都会写 `0xFFFFFFFF`。
 */
function streamedWav(pcm: Buffer): Buffer {
  const header = Buffer.alloc(44);
  header.write("RIFF", 0, "latin1");
  header.writeUInt32LE(0xffffffff, 4); // 未知总长
  header.write("WAVE", 8, "latin1");
  header.write("fmt ", 12, "latin1");
  header.writeUInt32LE(16, 16);
  header.writeUInt16LE(1, 20); // PCM
  header.writeUInt16LE(1, 22); // 单声道
  header.writeUInt32LE(16_000, 24);
  header.writeUInt32LE(32_000, 28); // byteRate
  header.writeUInt16LE(2, 32); // blockAlign
  header.writeUInt16LE(16, 34); // bits
  header.write("data", 36, "latin1");
  header.writeUInt32LE(0xffffffff, 40); // 未知数据长
  return Buffer.concat([header, pcm]);
}

test("readWavInfo：读采样率 / 声道 / 位深 / 数据长度（长度写 0xFFFFFFFF 时按实际剩余算）", () => {
  const info = readWavInfo(streamedWav(Buffer.alloc(3200)));
  assert.ok(info);
  assert.equal(info.sampleRate, 16_000);
  assert.equal(info.channels, 1);
  assert.equal(info.bitsPerSample, 16);
  assert.equal(info.dataLength, 3200);
  assert.equal(info.dataOffset, 44);

  assert.equal(readWavInfo(Buffer.from("not a wav", "latin1")), null);
  assert.equal(readWavInfo(Buffer.alloc(0)), null);
});

test("patchWavSizes：把管道写不回去的长度补对；已经对了就原样返回（幂等）", () => {
  const pcm = Buffer.alloc(3200, 7);
  const patched = patchWavSizes(streamedWav(pcm));

  assert.equal(patched.readUInt32LE(4), patched.length - 8, "RIFF 总长 = 文件长 - 8");
  assert.equal(patched.readUInt32LE(40), 3200, "data 段长度 = 实际 PCM 字节数");
  assert.ok(patched.subarray(44).equals(pcm), "PCM 数据一个字节都不许动");

  const again = patchWavSizes(patched);
  assert.ok(again.equals(patched), "第二次调用不该再改字节");

  // 不是 WAV 就原样吐回（不抛）
  const junk = Buffer.from("hello", "latin1");
  assert.ok(patchWavSizes(junk).equals(junk));
});

// ═══════════════════════════ 子进程封装 ═══════════════════════════

test("runFfmpeg：收 stdout、不把子进程当常驻（真 spawn 一次，但跑的是 node 不是 ffmpeg）", async () => {
  const output = await runFfmpeg(process.execPath, ["-e", "process.stdout.write('hello')"], 20_000);
  assert.equal(output.toString("utf8"), "hello");
});

test("runFfmpeg：退出码非 0 抛 FfmpegError(exit)，消息里带 stderr", async () => {
  await assert.rejects(
    () => runFfmpeg(process.execPath, ["-e", "process.stderr.write('boom-boom'); process.exit(3)"], 20_000),
    (error: unknown) =>
      error instanceof FfmpegError && error.code === "exit" && error.message.includes("boom-boom"),
  );
});

test("runFfmpeg：没有输出也算失败（不许把空 Buffer 当成功交上去）", async () => {
  await assert.rejects(
    () => runFfmpeg(process.execPath, ["-e", ""], 20_000),
    (error: unknown) => error instanceof FfmpegError && error.code === "exit",
  );
});

test("runFfmpeg：超时就 kill 掉并抛 FfmpegError(timeout)", async () => {
  const startedAt = Date.now();
  await assert.rejects(
    () => runFfmpeg(process.execPath, ["-e", "setTimeout(() => undefined, 10_000)"], 200),
    (error: unknown) => error instanceof FfmpegError && error.code === "timeout" && error.message.includes("200"),
  );
  assert.ok(Date.now() - startedAt < 8_000, "超时后要立刻返回，不能等子进程自己结束");
});

test("runFfmpeg：命令根本不存在抛 FfmpegError(spawn)", async () => {
  await assert.rejects(
    () => runFfmpeg(path.join(os.tmpdir(), "zipper-no-such-binary-xyz"), [], 5_000),
    (error: unknown) => error instanceof FfmpegError && error.code === "spawn",
  );
});
