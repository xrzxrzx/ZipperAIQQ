/**
 * `ConversationRegistry` 落盘（2026-12-19）：sidecar 重启后私聊坐标不丢。
 *
 * 坐标只在入站帧里学得到；以前内存表一重启就空，私聊出站全报「还没有这个会话的坐标」。
 */

import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { ConversationRegistry } from "../dist/send-api.js";

test("落盘 → 新实例读回（模拟 sidecar 重启后照样能发私聊）", () => {
  const dir = mkdtempSync(join(tmpdir(), "zipper-conv-"));
  try {
    const file = join(dir, "conversations.json");
    const first = new ConversationRegistry(file);
    first.remember("88892527967", { conversationId: "conv-abc", conversationType: 1, lastText: "hi" });

    const second = new ConversationRegistry(file);
    assert.equal(second.get("88892527967")?.conversationId, "conv-abc");
    assert.equal(second.get("88892527967")?.conversationType, 1);
    assert.equal(second.size, 1);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test("noteSent 也落盘（多段发送靠 lastSent 定位会话行）", () => {
  const dir = mkdtempSync(join(tmpdir(), "zipper-conv-"));
  try {
    const file = join(dir, "conversations.json");
    const first = new ConversationRegistry(file);
    first.remember("10001", { conversationId: "c1", conversationType: 1 });
    first.noteSent("10001", "你好喵");

    const second = new ConversationRegistry(file);
    assert.equal(second.get("10001")?.lastSent, "你好喵");
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test("文件损坏 / 不存在的入口不抛，当空表", () => {
  const dir = mkdtempSync(join(tmpdir(), "zipper-conv-"));
  try {
    const bad = join(dir, "bad.json");
    writeFileSync(bad, "{ this is not json", "utf8");
    assert.equal(new ConversationRegistry(bad).size, 0);
    assert.equal(new ConversationRegistry(join(dir, "missing.json")).size, 0);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
