# 评论回复：为什么不用 `comment/publish` API，改用 DOM 直发

> 日期：2026-12-19 · 状态：**已拍板**（用户决定：评论回复走 DOM；API 路线停用）
> 相关代码：`douyin-web-sidecar/src/main.ts` `handleCommentReply`、`douyin-web-sidecar/src/comment-api.ts`（保留为研究模块，生产不调用）、`douyin-web-sidecar/src/site.ts`

## 结论

- **评论回复（`comment.reply`）走浏览器原生 DOM 流程**：独立标签页打开作品 → 点「回复」→ 输入 → 回车/点「发送」。页面自己产生全部指纹（`a_bogus`、`msToken`、`bd-ticket-guard-*`、表单计时字段等），与真人操作同路径。
- **不再调用 `/aweme/v1/web/comment/publish` 接口发回复**；`comment-api.ts` 的纯函数与单测保留，仅作研究记录，`main.ts` 已移除接口优先分支与相关接线。
- 评论**读取**（`comment.list`）仍走页面 DOM 抽取，没有改为接口。

## 怎么发现的（时间线）

1. 旧 DOM 流程失败 → 逆向 `comment/publish`，发现用「旁听来的请求头 + 手拼 URL」就能拿到 `status_code: 0` 与 `cid` → 上线 API 优先路径。
2. 主人反馈：**自己账号看不到回复、也没有通知**；机器人账号在手机上看得到回复 → 说明帖子发出去了，但被风控（对方不可见/不触达）。
3. 尝试给正文自动加 `@作者` 前缀 → 补发的那条接口返回 `status=7`，**仍被风控**（`@` 前缀方案撤回）。
4. 之后系统对比了「API 直发」与「DOM 直发（页面真实提交抓包）」的差别（见下表），并做了下面 4 组实验。

## 抓包对照：DOM 直发 vs 我们的 API 直发

| 维度 | DOM 直发（页面点回复提交） | `ctx.request.post` 手拼 API（生产曾用） | 页内 `fetch`（实验） |
|---|---|---|---|
| URL 环境参数 | ~35 个：`app_name, enter_from, previous_page, channel, version_code/name, screen_width/height, browser_*, engine_*, os_*, cpu_core_num, device_memory, webid, uifid, uid, verifyFp, fp, msToken, a_bogus …` | 只有 `device_platform=webapp&aid=6383&aweme_id=…` | 基础 3 个 + secsdk 自动补的 `msToken, a_bogus, verifyFp, fp` |
| 表单 | `aweme_id, text, reply_id, text_extra` + `comment_send_celltime, comment_video_celltime, one_level_comment_rank, paste_edit_method` | 仅前 4 个 | 试过只前 4 个，也试过补上 4 个计时字段 |
| 请求头 | 同页 XHR 当次签的 `bd-ticket-guard-*`、当次 `x-secsdk-csrf-token`、`x-tt-session-dtrait` | 旁听别的请求攒的头 | 页面原生 fetch，浏览器自己带 |
| 结果 | 原生提交（真人/页面走这条路） | `status_code:0` 拿到 cid，**但被风控**：对方看不到、无通知 | `status_code:2055` 或 `200` 空 body；从未成功 |

## 实验记录（2026-12-19 真机探针）

| # | 做法 | 结果 |
|---|---|---|
| 1 | `ctx.request.post` 最小 URL + 旁听头（`bd-ticket-guard-*` + `x-secsdk-csrf-token` + `x-tt-session-dtrait`） | `200`，`status_code:0`，返回 `comment.cid`。回复确实出现（回复列表可查到），**但机器人账号可见、被回复人账号不可见且无通知 → 风控** |
| 2 | 同上 + 正文前置 `@作者 ` | 接口 `status=7`，**仍被风控**；`@` 前缀方案撤回 |
| 3 | 页内 `fetch('/aweme/v1/web/comment/publish?device_platform=webapp&aid=6383&aweme_id=…')`，只带 4 个基础表单字段 | 旁听到实际请求 URL 被 secsdk 自动补上 `msToken, a_bogus, verifyFp, fp`（说明 **`a_bogus` 能由底座算**）；但响应一次 `status_code:2055`,`comment:null`，一次 `200` 空 body |
| 4 | 页内 `fetch` + 照抓包值补上 4 个计时字段（`comment_send_celltime=2847`, `comment_video_celltime=-125`, `one_level_comment_rank=1`, `paste_edit_method=non_paste`），且评论面板已渲染（items 19） | 仍 `200`，`status_code:2055`，`comment:null`，未成功 |

补充：`window.byted_acrawler.frontierSign(url)` 只返回 `{"X-Bogus": "…"}`（不是 `a_bogus`）；`window` 上没有可直接调用的 `a_bogus` 生成函数，`a_bogus` 是 secsdk 在网络层自动加的。

## 弃用原因总结

1. **能“发出去” ≠ 能“送达”**：`ctx.request.post` 手拼 API 虽然能拿 `status_code:0` 和 cid，但被抖音风控——被回复人看不到、收不到通知，等于没回。
2. **页内 `fetch` 虽解决了签名（自动带 `a_bogus/msToken/verifyFp/fp`），但业务层回 `2055` / 空 body**；即便补上 DOM 抓包里的 4 个计时字段仍是 `2055`。剩下未验证的只有「把 ~35 个环境参数也拼进 URL」，风险高、成本大、没有把握。
3. **DOM 直发是页面原生提交**，指纹/签名/计时/头部全部由浏览器自己生成，没有做不到的字段，是最可靠的路径。评论操作已改在**独立标签页**执行（`withCommentPage` → `browserContext.newPage()`），不影响 `/chat` 私信页的入站 WS；`openCommentPanel` 对偶发不渲染评论块加了 `reload` 重试。

## 现行 DOM 流程（`comment.reply`）

1. `handleCommentReply` → `withCommentPage(itemId, …)`：新开标签页 → `openCommentPanel(page, itemId)`（`/video/<id>`，图文会 302 到 `/note/<id>`；60s 等不到评论块则 `reload` 再等 45s）。
2. 在评论区边滚边找目标评论：`readCommentBlocks` + `pickCommentTarget`，最多 `REPLY_SEARCH_ROUNDS = 40` 轮 × `scrollCommentPanel(page, 2)`。
3. 命中后 `clickCommentReply` → `findCommentInput`（最靠下的可编辑框，`box.width>=80 && box.height>=10`）→ 清空/输入 → `submitComment`（回车；没生效再点「发送/发布」）。
4. 提交后读评论回显确认（`readback`），关闭独立标签页。

## 遗留 / 后续可做

- `comment-api.ts` 保留但不再被 `main.ts` 引用；若确认长期不用可删或归档。
- 图文适配：`parseVideoDetail` 的 `isNote/images`、`douyin_video` 下载图片字节以 `DataContent` 给模型（`822ceb7` 已部署）；端到端识图效果待真机验证。
