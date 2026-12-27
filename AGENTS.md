# ZipperAIQQ 项目规则

> 本文件是本项目的最高优先级约定，**优先于任何通用工作规范**。
> 冲突时以本文件为准。

---

## 一、⚠️ 分工：代码由 AI 助手主开发（2026-10-20 起）

**本项目当前由 AI 助手承担主要实现工作。**

| | 职责 |
|---|---|
| ✅ **AI 主开发** | 编写、修改实现代码 |
| ✅ **AI** | 写设计文档、架构方案、接口契约、数据模型设计 |
| ✅ **AI** | 提交并推送自己编写的代码（见 §6.1） |
| ✅ **AI** | 运行验证命令、跑测试、看日志、排查 bug |
| ✅ **用户** | 需求决策、S1/S2 批准、**关键改动抽查**、最终验收 |
| ⛔ **用户不再承担** | 日常实现编码 |

**三条硬边界（不变）**：

1. **改动前先说明方案并获批准** —— 未经批准不得产生任何代码变更
2. **触碰权限 / 金额 / 状态机 / 数据模型 / 对外契约**的改动，**即使极小也要请用户抽查**
3. **阶段成果收尾即提交**，不等验收通过

**代码审查**：AI 的产出由**独立上下文的审查者**（审查者 ≠ 作者）复核，用户抽查关键 diff。

> 变更理由：用户于 **2026-10-20** 明确不再负责主开发。此前「所有实现代码由用户本人编写」的约定随之废止。

---

## 二、技术基线（已定，变更须记录）

| 项 | 结论 |
|---|---|
| 语言 / 运行时 | **C# / .NET 10**（`net10.0`，LTS）。用户既定：**新项目一律 .NET 10** |
| 服务端 | 跨平台（Windows + Linux），`Microsoft.Extensions.Hosting` + ASP.NET Core (Kestrel) |
| 客户端 | **WinUI3**（Windows App SDK；Windows-only，仅表现层；服务端必须保持跨平台） |
| **MVVM 框架** | **`CommunityToolkit.Mvvm`**（微软官方，Source Generator 驱动；WinUI3 下同样适用） |
| **IoC 容器** | **`Microsoft.Extensions.DependencyInjection`**（服务端由 `Microsoft.Extensions.Hosting` 提供，客户端手工建 `ServiceCollection`） |
| **公共基础设施** | **`ZipperAIQQ.Core`** —— **横切关注点**基础设施项目：配置 / 日志 / 进程内事件总线。**准入规则两条都要满足**：① 能说出第二个消费者 ② 它是横切关注点而非运行时能力（判据：「把所有业务模块删光，这东西还需要吗？」⇒ `Transport` / `Storage` **因此不进 Core**）。详见 `docs/03-设计/配置与日志设计.md` §1.3 |
| **配置** | `Microsoft.Extensions.Configuration` + `IOptions<T>`；**Options 类型跟着消费者模块走**（不集中在 Core）；**主密钥**只走环境变量 / `appsettings.Local.json`；**LLM API key 由客户端配置并加密落库** |
| **日志** | **Serilog** —— 容器里注册 `Serilog.ILogger` 直接注入（`ForContext<T>()` 取上下文）；**写盘前脱敏** |
| 客户端通信 | **HTTP 单端点（非 REST）+ WebSocket**；**不引 gRPC** |
| QQ 通道 | **QQ 官方机器人平台**（v2 API + 官方网关，`qq.driver=official` 为唯一可用值），抽象为 **`IMessageChannel`**（平台无关；`qqbot` 与 `douyin` 两个实现）。<br>NapCat / OneBot 11 已于 **2026-12-12（B6）归档下线**：留档在 tag `archive/napcat-onebot-2026-12` / 分支 `archive/napcat`，取回步骤见 [`docs/99-归档/NapCat-OneBot通道归档.md`](docs/99-归档/NapCat-OneBot通道归档.md)；`qq.driver=napcat` 现在**启动即失败**（不静默回落） |
| AI | **MEAI（`Microsoft.Extensions.AI`）打底 + 部分自研** —— 自动工具循环用 MEAI 的 `FunctionInvokingChatClient`，OpenAI 兼容端点（DeepSeek）用 `Microsoft.Extensions.AI.OpenAI`；**自研**会话隔离 / 上下文压缩策略 / 工具注册与权限门禁 / `AgentEvent` 事件流。**不引 MAF**（理由见 `docs/07-记忆/决策记录.md`）<br>**接入走 Responses API**（`GetResponsesClient`），**不用 `previous_response_id`**（上下文自管理） |
| **JSON 库** | **`System.Text.Json`（全项目统一）** —— 契约 DTO、OneBot 事件、LLM 报文、配置一律用它（**与 MEAI 同栈，避免双轨**） |
| 存储 | SQLite |

### 通信契约（详见 `docs/02-架构/架构方案.md` §3.5）

- **HTTP 只发命令**：`POST /api`，body `{action, payload}`，响应 `{code, message, data}`
- **WebSocket 只收事件**：`WS /events`，帧 `{type, seq, time, data}`
- **鉴权**：loopback 免验；**非 loopback 强制 token，且启动时校验未配即拒绝启动**

---

## 三、架构约束（改代码前先读）

完整方案见 `docs/02-架构/架构方案.md`（架构方案，单一事实来源）。三个**不可破坏**的接缝：

| 接缝 | 约束 |
|---|---|
| **A. 表现层 ↔ 编排层** | 必须走 HTTP/WS，**不得进程内直连**——这是「本机单体」与「服务器分离」共用一套代码的前提 |
| **B. 平台通道 ↔ 编排层** | 必须经**平台无关的消息通道抽象**，**上层不得直接依赖任何平台类型**（QQ 实现为 `QqBotChannel`，接口是 `IMessageChannel`） |
| **C. 工具执行 → 权限门禁** | 危险操作（执行命令、写/删文件、访问外部服务）**默认仅管理员**；门禁放在**服务端** |

---

## 四、开发流程

本项目遵循**四阶段门控**：`S1 需求 → S2 技术方案 → S3 开发 → S4 测试`。

- **S1、S2 必须经用户批准**才能进入下一阶段
- S3 阶段**由 AI 编码**（见 §一）；每阶段结束需用户**抽查关键改动**
- 设计文档必须包含：**改动点清单（= 已声明文件）、接口定义、验收标准、测试策略**
- **不得跳过文档直接实现**

### 遇到模糊需求时
给出 2–3 个选项 + 各自代价与收益，**由用户拍板**，不替用户决定。

---

## 五、文档与记忆

### 5.1 文档统一放在 `docs/`（2026-10-20 起）

| 位置 | 用途 |
|---|---|
| [`docs/02-架构/架构方案.md`](docs/02-架构/架构方案.md) | **架构方案（单一事实来源）** |
| [`docs/02-架构/架构说明-新人版.md`](docs/02-架构/架构说明-新人版.md) | 架构说明（面向新人，较浅，先读它） |
| [`docs/03-设计/`](docs/03-设计) | 详细设计 —— **索引见 [`docs/03-设计/README.md`](docs/03-设计/README.md)** |
| [`docs/05-契约/`](docs/05-契约) | 通信契约样例（测试要跑它） |
| [`docs/04-规范/`](docs/04-规范) | 编码规范 |
| [`docs/06-调研/`](docs/06-调研) | 调研报告 |
| [`docs/07-记忆/`](docs/07-记忆) | **项目本地记忆**：决策、进度、踩坑、教训 |
| [`docs/08-上手/新人上手.md`](docs/08-上手/新人上手.md) | 新人上手 |

- **决策一旦改变**，必须同步更新架构文档 + 记忆，**不得只在对话里说**
- 记忆写入规则：项目内的事写 `docs/07-记忆/`；跨项目通用的结论另写全局记忆库

### 5.2 仓库可见性

- 本仓库为**私有**（2026-10-20 起）。文档与代码同仓，**文档之间可自由互链**。
- ⚠️ **转私密不解除机密禁令**：仓库里永不出现机密**明文**。**主密钥**走环境变量或 `appsettings.Local.json`（已在 `.gitignore`）；**LLM API key** 由客户端配置并**加密落库**。
- 历史：2026-09-22 ~ 2026-10-20 文档曾放在独立的私有仓库 `ai-docs/`（用 `.git/info/exclude` 隔离）；
  2026-10-20 统一进 `docs/` 并删除该目录（其远端仓库仍保留）。

---

## 六、Git 约定

- 提交信息用**约定式提交**格式（`feat:` / `fix:` / `docs:` / `chore:` 等）
- **禁止** `rebase` / `force-push` 改写已推送历史；**合并用真实 Merge（`--no-ff`），不要 Squash** ——
  squash 会让 main 的提交与 dev 失去父子关系，SourceTree 里出现两条互不相连的线（2026-11-06 实测）
- **阶段成果收尾即提交**，不等"验收通过"

### 6.1 推送权限：**分类常设许可**（2026-09-22 定，取代原"一律要先问"）

| 改动类型 | AI 能否**直接提交并推送** |
|---|---|
| **AI 编写的代码**（`src/`、`tests/`、`.cs` / `.csproj` / `.slnx`） | ✅ **可以** |
| **文档 / CI / 基础设施**（`docs/`、`.github/`、`AGENTS.md`、`README.md`、`.gitignore` …） | ✅ **可以** |
| **用户手写、或用户正在编辑的文件** | ❌ **永不代推** —— 必须由用户明确要求 |
| **判断不了属于哪类** | 🛑 **问** |

> **理由**：作品归作者。自 2026-10-20 起主开发由 AI 承担，因此 AI 的代码可以自行提交推送。
> **但「作者」的界线仍然存在**：用户手写或正在编辑的文件，AI 一律不碰、不推。

### 6.2 ⚠️ 提交前的工作区检查（**血的教训，2026-09-22**）

```powershell
git status --porcelain -uall      # ← -uall 不能省
```

- **`-uall` 不能省**：不加时，未跟踪的**新目录只显示成 `?? 某目录/`**，**看不出里面有什么**。
- **禁止 `git add -A` / `git add .`** —— 除非**确定**这个工作区里**只有**自己该提交的东西。
  默认**用显式路径**：`git add <具体文件>`。
- **发现工作区里有用户的未跟踪文件 → 停下问，不要顺手带上。**

> 背景：2026-09-22 助手用 `git add -A` 把用户正在写、**尚未提交**的 `ZipperAIQQ.Core/`
> 一并提交并推送到了公开仓库（提交信息还写着 `docs:`）。因为已推送，**无法 amend**，只能用新提交说明。
> 完整复盘见 `docs/07-记忆/教训.md`。

### 6.3 分支约定（2026-10-20 定）

- **AI 编写的代码只提交到 `dev` 分支**；`main` 由用户合并（**真实 Merge `--no-ff`**，不要 Squash）。
- 提交前**必须**确认当前分支：

  ```powershell
  git branch --show-current      # ← 必须是 dev
  ```

- 若当前不在 `dev`：**停下问**，不要自行切换分支或新建分支。
- `docs/`、`.github/`、`README.md` 等文档改动同样走 `dev`。
### 6.4 提交要求（每次提交都照此）

- **约定式提交**：`feat(scope): …` / `fix(scope): …` / `docs: …` / `chore: …` / `refactor: …` / `test: …`；标题一句话说清「改了什么、为什么」。
- **一次提交只做一件事**：代码提交与记忆/文档提交分开；功能与回退分开（例如加功能一个提交、回退该功能另起一个 `fix:` 提交）。
- **先自测再提交**：提交/推送前跑本地 CI（`pwsh -NoProfile -File tmp/ci-local.ps1`，六道门含 C# 测试 / sidecar 类型检查 + 单测 / 客户端构建），**全绿才提交**；提交信息里写清测试结果（如 `C# 1495 / sidecar 108`）。
- **显式 `git add <文件…>`**：禁止 `git add -A` / `git add .`；提交后 `git status --porcelain -uall` 应为空（临时文件、探针、日志不入库）。
- **禁止改写历史**：不 `--amend` / `rebase` / `force-push` 已推送到远端的提交；要修正就新增提交。
- **不直接推 `main`**：AI 的代码与文档只进 `dev`；`main` 只能通过 `dev → main` 的 PR 由用户（或用户明确批准）合并。
- **机密不入库**：服务器 IP / 账号 / token / 真实抓包里的 cookie 与签名头一律不写进提交（见 §七）。

### 6.5 修 Bug 的分支规矩

- **小修 / 热修**：直接在 `dev` 上改、跑 CI、写 `fix(scope): …` 提交并推送（本项目当前的实际做法）。
- **需要独立分支修时**：先从最新 `dev` 切 `fix/<简短英文描述>`（如 `fix/comment-reply-note`）；**不得从 `main` 切修复分支**，不得把修复直接推到 `main`。
- 修完：推 `fix/…` 分支 → 开 PR 合回 `dev`（真实 merge，不 rebase、不 squash）→ 合完删除分支；由 `dev` 再按发布流程进入 `main`。
- 修复若对应已发布版本的回归：同样先合 `dev`；是否发补丁版（`vX.Y.Z+1`）由用户决定，AI 不自行改版本号/打 tag。
- 切分支 / 新建分支前若当前不在 `dev`，按 §6.3 停下问，不擅自切换。


---

## 七、安全约定

- **机密明文绝不进仓库**：仓库里永不出现 token / 密码 / API key 的明文
- **主密钥**（加密根）走环境变量或 `appsettings.Local.json`（已在 `.gitignore` 中），**必须可备份**
- **LLM API key** 由客户端 UI 配置、服务端**加密落库**；**非 loopback 传输强制 HTTPS**；**明文永不回显**
- **⚠️ 敏感信息不入库**：**服务器 IP / 内网地址 / 域名 / 主机别名 / 账号** —— 文档里需要引用时**一律用占位符**（如 `<server-ip-redacted>`），不得写真实值
- **⚠️ 模型文件不入库**：`*.onnx` 等大文件（体积可达百 MB）通过部署流程单独获取，已在 `.gitignore` 排除
- **QQ 密码不落盘**：优先扫码登录
- 服务端监听非 loopback 时**必须**配 token（见 §二）

---

## 八、发布流程（发版清单，缺一不可）

> **「先部署」≠「发布」**。用户只说先部署/先上线时：只在 `dev` 提交 + 全量部署，**不改版本号、不写 CHANGELOG、不打 tag、不建 GitHub Release**；只有用户明确说「发版 / 发布 vX.Y.Z」才走下面全流程。

1. **版本号 + CHANGELOG + 发布说明**：改服务端版本号（`PingAction.ServerVersion`，全仓一致；发版前用 `git grep` 确认没有遗漏的旧版本号）；更新 `CHANGELOG.md`（新增 `## [vX.Y.Z] - 日期` 段）；新建 `docs/发布/vX.Y.Z.md`（主题、修了什么、升级注意、验收口径）。发版提交信息写清版本号变更与本地 CI 结果（例 `release: v0.7.3 · <主题>`）。
2. **本地 CI 六道门全绿**：`pwsh -NoProfile -File tmp/ci-local.ps1`（输出重定向到文件再读尾，避免截断）。
3. **推 `dev` → 开 PR（`dev → main`）**。**合并之前必须先「看一眼」**：
   - 看 PR 的 diff 概要 / `git log origin/main..dev` 与 `git diff --stat`，确认没有夹带无关或未完成的改动；
   - 等 **GitHub CI 三关（文档 / 构建测试 / 客户端）全绿**；
   - 等 **GitHub Copilot 的 PR 评审反馈**（它可能需要几分钟才出现，用 `gh pr view <n> --json reviews,comments` / `gh api repos/{owner}/{repo}/pulls/<n>/comments` 轮询；用户也明确要求看它有没有报 bug）；
   - **逐条核实 Copilot 的反馈**：属实的问题（bug / 回归）修掉并重新走 CI；不属实的也要在 PR 里回复说明原因，不得无视。
   - **改完必须显式「重新请求评审」（Re-request review）**：Copilot 不会因为你 push 了新提交就自动复评。做完修改后要在 PR 的 Reviewers 里点 Copilot 旁边的「↻ Re-request review」（网页 UI），或者调用 API：
     `gh api -X POST repos/<owner>/<repo>/pulls/<n>/requested_reviewers -f 'reviewers[]=copilot-pull-request-reviewer[bot]'`
     （不要用 `gh pr edit --add-reviewer copilot-pull-request-reviewer[bot]`，GraphQL 解析不到这个 bot）。然后**再等一轮** Copilot 的新评审反馈，新反馈同样逐条核实处理；要再改就再显式请求，直到新一轮没有新 bug 为止。
   - ⚠️ **必须在 PR 打开、未合并时做重新请求评审**：PR 一旦 merged，re-request 不再生效（API 返回的 `requested_reviewers` 仍为空），只能错失复评。
   - 以上都过了（CI 绿 + Copilot 复评结果已看并处理完）才合并。
4. **真实 Merge，不 Squash**：走 PR 用 `gh pr merge --merge`（`--merge` 是 `gh` 的参数，不是 `git merge` 的）；本地等价 `git merge --no-ff`。
5. **打附注标签并推**：`git tag -a vX.Y.Z <merge-commit> -m "ZipperAIQQ vX.Y.Z"` → `git push origin vX.Y.Z`。
6. **建 GitHub Release（历史上漏过一次，别漏）**：`gh release create vX.Y.Z --title "ZipperAIQQ vX.Y.Z · <主题>" --notes-file docs/发布/vX.Y.Z.md --latest`。
7. **全量部署**：`pwsh -NoProfile -File scripts/deploy-server.local.ps1`。⚠️ 不要用 `-SkipBody`：本体不停会占着 SQLite，备份校验失败会让脚本中途退出（sidecar 已被停）。记下脚本输出的备份目录（`bak-…`）与回滚命令。
8. **发布后验收**：`POST /api` 的 `ping` 核对 `serverVersion` 为新版本号；`getPlatforms` 核对通道在线（`qqbot`、`douyin online`）；看服务端与 sidecar 日志无异常后向用户汇报（版本、提交/merge、tag、Release、备份目录、验收结果）。
9. **发布后发现问题的修复**：按 §6.5 在 `dev` 上 `fix(…)` 提交 → 需要对外发补丁版时重复本清单（版本号 `+1`、重新走 PR/CI/tag/Release/部署）；不改写已推送的 tag 或历史。
