# NapCat / OneBot 11 通道 —— 归档说明

> **归档日期**：2026-12-09
> **归档方式**：**A（Git tag + 归档分支）** —— 方案依据 [`QQ官方通道迁移-实现方案.md`](../待办/QQ官方通道迁移-实现方案.md) §3 G6
> **代码基线**：`9df5e9d`（2026-11-28，`dev` 分支）
> **tag**：`archive/napcat-onebot-2026-12`（annotated）
> **分支**：`archive/napcat`（与 tag 同一提交）
> **本文状态**：**已入库**（`docs/99-归档/` 是正式文档目录，与 `docs/待办/` 不同）

---

## 一、为什么归档

| 原因 | 说明 |
|---|---|
| **QQ 通道全面转向官方平台** | 决定见用户 2026-12-09；评估见 [`QQ官方平台迁移-影响评估.md`](../待办/QQ官方平台迁移-影响评估.md) |
| **NapCat 已停止更新**，现靠自有 fork | 协议要自己扛，长期不可持续 |
| **机器人 QQ 号曾因外挂插件被封一次** | 账号资产随时可能再没 |
| **删代码前必须先有可取回的副本** | 迁移方案 B6 会删除 `ZipperAIQQ.Channel/NapCat/`，本归档是那之前的唯一副本 |

> **这不是"备而不用"**：归档的目的只有一个 —— **迁移做砸了能一行命令退回去**。

---

## 二、留档清单（五项）

> 全部在 `9df5e9d` 这个提交里，**没有额外拷贝**：tag / 分支指向该提交，取回即完整。

### 1. 通道实现本体（4 文件）

| 文件 | 行数 | 职责 |
|---|---|---|
| `ZipperAIQQ.Channel/NapCat/NapCatChannel.cs` | 845 | 唯一认识 OneBot 的地方：事件映射、API 调用、echo 配对、发送、联系人目录、语音转写、重连恢复 |
| `ZipperAIQQ.Channel/NapCat/OneBotEventMapper.cs` | 320 | OneBot 报文 → `InboundEvent` |
| `ZipperAIQQ.Channel/NapCat/NapCatPttTextTranscriber.cs` | 210 | 语音转写（`fetch_ptt_text`） |
| `ZipperAIQQ.Channel/NapCat/NapCatOptions.cs` | 19 | `WebSocketUrl` / `AccessToken` / `ApiTimeoutSeconds` |

### 2. 挂在它上面的工具与服务

| 文件 | 与 NapCat 的关系 |
|---|---|
| `ZipperAIQQ.Agent/Tools/ProfileTools.cs` | `set_my_signature`（`set_self_longnick`）、`poke_someone`（`send_poke`） |
| `ZipperAIQQ.Agent/Tools/ContactTools.cs` | `query_qq_api`（NapCat 只读 action 白名单） |
| `ZipperAIQQ.Channel/Apis/ChannelApiCatalog.cs` | 白名单与客户端管理页的唯一清单（OneBot action 名） |
| `ZipperAIQQ.Channel/Models/NoticeType.cs` | 21 类通知里绝大多数是 OneBot 语义（戳一戳 / 群文件 / 群精华 / 灰条 / 点赞 / 输入状态…） |
| `ZipperAIQQ.Server/Ai/{AsrSpeechTranscriber,NodeSilkDecoder,FfmpegAudioTranscoder}.cs` | 语音转写的**回落链**（NapCat 自转失败时才走），其中 silk / ffmpeg 件跟着 NapCat 的 `record` 段形态走 |

### 3. 配置键

| 键 / 环境变量 | 位置 |
|---|---|
| `ZIPPER_NAPCAT_WS` / `napcat.wsUrl` | `ZipperAIQQ.Server/Configuration/ServerOptions.cs:22,241,306-308` |
| `ZIPPER_NAPCAT_TOKEN` | 同上 `:23,242` |
| 启动校验（缺 wsUrl 拒绝启动） | 同上 `:306-308` |

### 4. 契约样例

- `docs/05-契约/event-qq-state.json`（QQ 通道状态事件样例）

### 5. 相关文档

- `docs/06-调研/NapCat语音能力实测.md`（`fetch_ptt_text` / `get_record` 实测契约）
- `docs/06-调研/QQ图片链接实测.md`（QQ 图片 rkey 过期实测）
- `docs/99-归档/NapCat服务器可行性.md`（更早的可行性评估）

---

## 三、怎么取回

```powershell
# ① 只想看一眼某几个文件（不切分支）
git show archive/napcat-onebot-2026-12:ZipperAIQQ.Channel/NapCat/NapCatChannel.cs

# ② 在临时目录里完整编译验证（推荐：不污染当前工作树）
git worktree add ../zipper-napcat-archive archive/napcat
cd ../zipper-napcat-archive
dotnet build ZipperAIQQ.slnx
# 验证完删掉：
cd ../ZipperAIQQ
git worktree remove ../zipper-napcat-archive

# ③ 真的要从这里接着开发（新建分支，不要直接改归档分支）
git switch -c restore/napcat-channel archive/napcat
```

> ⚠️ **不要**在 `archive/napcat` 上直接提交 —— 它是"只读快照"。要改就从它拉新分支。

---

## 四、取回后要改哪几行才能跑

取回的代码是**迁移前**的状态，直接跑要恢复四处接线（迁移过程中这些会被改掉）：

| # | 位置 | 要做什么 |
|---|---|---|
| 1 | `ZipperAIQQ.Server/Composition/ServiceRegistration.Channels.cs:80-124,246-273` | 恢复 `NapCatChannel` 注册 + 复合通道列表 + `IContactDirectory` / `IRecoverableChannel` / `ISpeechTranscriber` 三处注册 |
| 2 | `ZipperAIQQ.Agent/Security/ToolPlatform.cs` | 确认 `Qq` 位的 `Parse` 分支还在（迁移时若改名为 `OneBot`，这里要对应改回去或改工具标注） |
| 3 | `ZipperAIQQ.Agent/Tools/ToolCatalog.cs:48-50` | 三个工具的 `ToolPlatform` 标注要指回 `Qq` |
| 4 | `ZipperAIQQ.Server/Access/AccessKeys.cs` | 默认平台若已改成 `qqbot`，要改回 `qq`（或显式配置平台） |

> 另有一步**不在代码里**：NapCat 本体要能跑（外部进程 + 一个可登录的 QQ 号），且 `napcat.wsUrl` / token 要配好。

---

## 五、校验记录（2026-12-09）

| 项 | 结果 |
|---|---|
| tag 类型 | **annotated**（`git cat-file -t` → `tag`），带归档说明与取回方式 |
| tag → 提交 | `9df5e9d8f27006b5c18d9ef1454e4dee29c5ee2a` |
| 分支 → 提交 | 同上（与 tag 同一提交） |
| `ZipperAIQQ.Channel/NapCat/` 树内容 | 4 文件齐全（见 §二.1） |
| `NapCatChannel.cs` 行数 | 845（与方案 §1.1 记录一致） |
| 配置键 / 契约样例 | `ServerOptions.cs` 三处 + `event-qq-state.json` 均存在 |
| 工作区状态 | 打 tag 时 `git status --porcelain -uall` **干净**（无借归档夹带未提交内容） |
| 已推送远端 | `refs/heads/archive/napcat` → `9df5e9d`；`refs/tags/archive/napcat-onebot-2026-12` → tag 对象 `e7a92ee`（2026-12-09 推送成功） |
| **归档点可编译（A-26 提前做）** | `git worktree add <临时目录> archive/napcat` → `dotnet build ZipperAIQQ.slnx` → **9 个项目全部生成，0 警告 0 错误，49.97 s**；验证后 worktree 已删除 |

> **A-26 已提前完成**（原计划排在 B6，编号随 B5 新增验收项顺延）：归档点不是"能 checkout"，而是"checkout 出来能编译"。
> B6 删代码之前**再跑一次同样的两条命令**作为最终门禁（那时 HEAD 会变，值得复核）。

---

## 六、明确**没有**归档的东西

| 项 | 为什么不归档 |
|---|---|
| NapCat 本体（外部程序 / 容器镜像） | 不随本仓库分发；需要时从上游或其 fork 取 |
| 机器人 QQ 号与登录态 | **凭据，绝不入库** |
| `napcat.*` 的真实取值（token） | 同上；`scripts/*.local.ps1` 一直在 `.gitignore` 里 |
| `Messages` / `Sessions` 等运行数据 | 与通道实现无关；会话 ID 在迁移后本来也不通用 |
| NapCat 的计划任务 / 容器定义 | 属部署侧；B6 停用时按当时实际部署形态处理 |

---

## 七、与迁移方案的关系

- 本归档 = 迁移方案 [`§3 G6`](../待办/QQ官方通道迁移-实现方案.md) 的 **A 方案落地产物**（Q-1 已按用户 2026-12-09 拍板：走 A）。
- **B6 之前**：`qq.driver` 默认仍是 `napcat`，官方通道并行验证，本归档是"保险"。
- **B6 之时**：删除 `ZipperAIQQ.Channel/NapCat/`、清掉 NapCat 专属分支 → 本归档变成**唯一副本**。
- **B6 之后**：如需复活 NapCat，按 §三 取回 + §四 恢复四处接线。
