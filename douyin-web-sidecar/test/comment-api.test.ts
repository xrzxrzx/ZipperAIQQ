/**
 * `comment-api.ts` 的纯函数部分（2026-12-19）：接口路线的 URL / 表单 / 响应解析。
 *
 * 不联网、不开浏览器：真实发评论是探针真机验证过的事；这里钉住形状，防止有人把
 * reply_id / aweme_id 写错位（会回错人或回成顶层评论）。
 */

import { test } from "node:test";
import assert from "node:assert/strict";

import {
  buildCommentPublishForm,
  buildCommentPublishUrl,
  parseCommentPublishResponse,
} from "../dist/comment-api.js";

const INPUT = { awemeId: "7498930946688027962", text: "收到啦喵", replyId: "7720878559887278885" };

test("URL 带 device_platform / aid / aweme_id（a_bogus / msToken 实测非必须）", () => {
  const url = new URL(buildCommentPublishUrl(INPUT.awemeId));
  assert.equal(url.origin + url.pathname, "https://www.douyin.com/aweme/v1/web/comment/publish");
  assert.equal(url.searchParams.get("device_platform"), "webapp");
  assert.equal(url.searchParams.get("aid"), "6383");
  assert.equal(url.searchParams.get("aweme_id"), INPUT.awemeId);
});

test("表单：回复用 reply_id = 事件里的 commentId，正文原样，text_extra=[]", () => {
  assert.deepEqual(buildCommentPublishForm(INPUT), {
    aweme_id: INPUT.awemeId,
    text: INPUT.text,
    reply_id: INPUT.replyId,
    text_extra: "[]",
  });
});

test("响应解析：status_code=0 + comment.cid → 成功并带回新评论 id", () => {
  const body = JSON.stringify({ status_code: 0, comment: { cid: "7720879917822739227", text: "收到啦喵" } });
  const outcome = parseCommentPublishResponse(200, body);
  assert.equal(outcome.ok, true);
  assert.equal(outcome.statusCode, 0);
  assert.equal(outcome.cid, "7720879917822739227");
  assert.equal(outcome.error, null);
});

test("响应解析：业务拒绝（如 3220 / 2500）→ 失败且带平台码", () => {
  const out = parseCommentPublishResponse(200, JSON.stringify({ status_code: 3220, comment: null }));
  assert.equal(out.ok, false);
  assert.equal(out.statusCode, 3220);
  assert.equal(out.cid, null);
  assert.match(out.error ?? "", /3220/);
});

test("响应解析：403 空 body / 非 JSON → 失败，不抛", () => {
  const out = parseCommentPublishResponse(403, "");
  assert.equal(out.ok, false);
  assert.equal(out.statusCode, null);
  assert.match(out.error ?? "", /HTTP 403/);
});
