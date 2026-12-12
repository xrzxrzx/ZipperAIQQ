# ZipperAIQQ

把 QQ 变成**一个有记忆、有人设的 AI 角色扮演搭子**。

QQ 侧接 **QQ 官方机器人平台**（v2 API + 官方网关，`QqBotChannel`）；AI 侧基于 **MEAI（`Microsoft.Extensions.AI`）打底 + 部分自研** —— 自动工具循环交给 MEAI，**会话隔离 / 上下文压缩 / 记忆检索 / 工具权限门禁 / 人设防漂移** 全部自己实现。

---

## 🎯 项目宗旨

> **不接入任何复杂的 agent 应用/框架，仅用自身实现的简单 agent 架构，专门适配 AI 角色扮演。**

这不是"不喜欢框架"，而是**判定标准**：

| 如果引入一个依赖，是为了… | 那就不引 |
|---|---|
| 多 agent 协作、复杂编排、工作流可视化 | 我们只需要「一个有记忆、有人设、会发消息的聊天搭子」 |
| 通用 agent 抽象（如 MAF / LangChain / AutoGen 那类） | 它们解决的问题比我们的大，代价（体积、抽象层、调试难度）也跟着来 |
| "以后可能会用到"的能力 | 现阶段用不到的一律不预埋 |

**反过来说**：只要某件事是**角色扮演真正需要的**（上下文压缩、跨会话记忆、人设稳定、工具权限），我们就**自己写清楚**，而不是找一个通用框架来配。

---

## 技术栈

| 项 | 选择 |
|---|---|
| 语言 / 运行时 | **C# / .NET 10**（`net10.0`，LTS） |
| 服务端宿主 | `Microsoft.Extensions.Hosting` + ASP.NET Core (Kestrel) |
| 客户端 | **WinUI3**（Windows App SDK）+ `CommunityToolkit.Mvvm`（仅表现层；服务端保持跨平台） |
| IoC | `Microsoft.Extensions.DependencyInjection` |
| 客户端通信 | **HTTP 单端点（非 REST）+ WebSocket**（不引 gRPC） |
| QQ 通道 | **QQ 官方机器人平台**（v2 API + 官方网关；`qq.driver=official`） |
| AI | **MEAI 打底 + 部分自研**；接入走 **Responses API** |
| 本地向量 | `bge-small-zh-v1.5` + ONNX Runtime（**本地推理，零 API 成本**） |
| 配置 | **YAML 优先**（`config/server.yaml`），环境变量兜底 |
| JSON | **`System.Text.Json`**（全项目统一） |
| 存储 | SQLite |

### 🔗 外部项目依赖

QQ 侧**不需要任何第三方协议端**（直连官方平台），抖音侧需要一个第三方浏览器底座；两者都**不随本仓库分发**：

| 依赖 | 作用 | 与本项目的关系 | 怎么获取 |
|---|---|---|---|
| **QQ 开放平台**（官方） | QQ 官方机器人平台（v2 API + 官方网关） | 服务端凭 `AppID` / `AppSecret` 换 access_token，再连官方 WS 网关（`QqBotChannel`）；QQ 是 `IMessageChannel` 的第一个实现 | 在 QQ 开放平台建机器人拿凭据；**不需要装协议端、不需要 QQ 客户端** |
| **Playwright（自带 Chromium）**（[microsoft/playwright](https://github.com/microsoft/playwright)，Apache-2.0） | 浏览器底座（抖音网页版） | `douyin-web-sidecar/` 以 npm 依赖引入，跨进程桥接；**不 vendor、不用 submodule** | 见 [`douyin-web-sidecar/README.md`](douyin-web-sidecar/README.md) |

> - 上游项目**各自独立维护**：它们的问题请提到各自仓库，本仓库只维护适配代码。
> - **NapCat / OneBot 11 已于 2026-12-12 归档下线**（留档在 tag `archive/napcat-onebot-2026-12` / 分支 `archive/napcat`，取回步骤见 [`docs/99-归档/NapCat-OneBot通道归档.md`](docs/99-归档/NapCat-OneBot通道归档.md)）。所以不再需要 NapCat、LinuxQQ、Xvfb。
> - 不用抖音时**不需要** Playwright / Node；**QQ 部署只需要一套官方机器人凭据**。
> - 抖音原 `douyin-im` 底座已于 2026-11-21 从仓库移除（出站被平台按版本拒，改用浏览器底座）。

### 通信契约

- **HTTP 只发命令**：`POST /api`，body `{action, payload}`，响应 `{code, message, data}`
- **WebSocket 只收事件**：`WS /events`，帧 `{type, seq, time, data}`
- **鉴权**：loopback 免验；**非 loopback 强制 token，且启动时校验未配即拒绝启动**

---

## 🚀 部署

> 服务端可跑在 **Windows 或 Linux**；客户端是 WinUI3（仅 Windows）。
> 两者可以同机，也可以分开 —— 客户端始终通过 HTTP/WS 连服务端。

### 前置条件

| 需要什么 | 说明 |
|---|---|
| **QQ 机器人凭据** | QQ 开放平台的 **`AppID`** + **`AppSecret`**（后者**只走环境变量** `ZIPPER_QQBOT_SECRET`，不写进配置文件）。另外群里需要**群主**开两个开关：**接收全部消息**（否则只有 @ 机器人的消息能收到）与**主动发言**（否则主动推送被拒，错误码 `40034105`） |
| **Node.js ≥ 22.5 + Playwright Chromium**（仅抖音） | `douyin-web-sidecar` 的运行时依赖；不用抖音可跳过，安装见 [`douyin-web-sidecar/README.md`](douyin-web-sidecar/README.md) |
| **LLM API** | 任意 OpenAI 兼容端点（DeepSeek / 兼容 Responses 或 Chat 接口） |
| **.NET 10 SDK** | **仅构建时需要**；运行时若用 self-contained 发布则目标机无需安装 |

### 1. 发布

```bash
# Windows
dotnet publish ZipperAIQQ.Server/ZipperAIQQ.Server.csproj \
  -c Release -o out -r win-x64 --self-contained true

# Linux
dotnet publish ZipperAIQQ.Server/ZipperAIQQ.Server.csproj \
  -c Release -o out -r linux-x64 --self-contained true
```

> 目标机已装 .NET 10 运行时可把 `--self-contained true` 换成 `false`，体积小很多。

### 2. 补上 publish 产物里没有的文件

| 文件 / 目录 | 用途 | 缺了会怎样 |
|---|---|---|
| `temp/bge-small-zh-v1.5/` | 本地向量模型（约 24MB，**不入库**） | **启动直接崩**（`找不到 embedding 模型`） |
| `config/faces.qq.json` | 表情表 | 表情发不出去（变成方括号文字） |
| `config/persona.md` | 全局人设 | 用兜底人设 |

#### 向量模型怎么来

模型是 [**BAAI/bge-small-zh-v1.5**](https://huggingface.co/BAAI/bge-small-zh-v1.5)（**MIT 许可**，可商用可分发），
但要的是 **ONNX INT8 量化版**，所以不直接随仓库分发（二进制会永久留在 git 历史）：

```bash
# 一行生成（需要 Python 3.10+；会装 optimum + onnxruntime，首次几百 MB）
pip install "optimum[onnxruntime]" transformers
optimum-cli export onnx --model BAAI/bge-small-zh-v1.5 --task feature-extraction --quantize temp/bge-small-zh-v1.5
```

或者用仓库里的脚本（多一层环境检查）：

```powershell
.\scripts\build-embedding-model.ps1
```

产物里必须包含 `model_quantized.onnx`（约 24MB）+ 三个 tokenizer/config 文件。
访问不了 HuggingFace 时，可从 [ModelScope](https://www.modelscope.cn/models/AI-ModelScope/bge-small-zh-v1.5) 获取原始模型后再导出。

### 3. 写配置

服务端读 **`config/server.yaml`**（优先级 **YAML > 环境变量 > 默认值**）。
没有该文件时退回环境变量，两种方式都支持：

```yaml
server:
  httpAddress: 127.0.0.1:5180      # 局域网访问改成 0.0.0.0:5180
  httpToken: "<http-token>"         # 非 loopback 时必填
  database: ./data/zipperaiqq.db
  dataProtectionKeys: ./data/keys   # ⚠️ 必须备份：丢了已存的 LLM key 全解不开

qq:
  driver: official                  # 唯一可用值；写 napcat 会「启动即失败」（该通道已归档）

qqbot:
  appId: "<appid>"                  # QQ 开放平台的机器人 AppID
  apiBase: "https://api.bot.qq.com" # 默认值，一般不用写
  wsUrl: ""                         # 留空 = 自动取 GET /gateway/bot 返回的网关地址
  # ⚠️ appSecret **不写在这里**：只走环境变量 ZIPPER_QQBOT_SECRET

llm:
  apiKey: "<llm-api-key>"
  baseUrl: "https://api.deepseek.com"
  model: "deepseek-flash"
  apiKind: Responses                # Responses | Chat

limits:
  sendIntervalMs: 300               # 会话级最小发送间隔
  maxConsecutive: 10
  cooldownMs: 10000
  fileMaxBytes: 262144
  hotWindowMessages: 20

access:
  admins: ["<admin-openid>"]        # 官方平台的 openid（不是 QQ 号）
  toolWhitelist: []
  whitelist: []

paths:
  faces: ./config/faces.qq.json
  persona: ./config/persona.md
  workspace: ./workspace
  embeddingModel: ./temp/bge-small-zh-v1.5
```

环境变量等价写法（前缀 `ZIPPER_`）：
`ZIPPER_QQ_DRIVER` / `ZIPPER_QQBOT_APPID` / `ZIPPER_QQBOT_SECRET` / `ZIPPER_LLM_APIKEY` / `ZIPPER_LLM_BASEURL` /
`ZIPPER_LLM_MODEL` / `ZIPPER_DB` / `ZIPPER_HTTP_ADDR` / `ZIPPER_HTTP_TOKEN` / `ZIPPER_ADMINS` 等。

### 4. 启动

```bash
# 最简单：前台直接跑（日志同时写 logs/）
./ZipperAIQQ.Server            # Windows: ZipperAIQQ.Server.exe
```

要**常驻**，按平台选一种：

| 平台 | 方式 |
|---|---|
| **Linux** | systemd unit：`WorkingDirectory=/opt/zipper`、`ExecStart=/opt/zipper/ZipperAIQQ.Server`、`Restart=always` |
| **Windows** | **计划任务**：`schtasks /create /sc onstart /ru SYSTEM /tn <name> /tr "<path>\ZipperAIQQ.Server.exe"`<br>⚠️ **别用 `sc create` 注册成服务** —— exe 是控制台程序、不实现 SCM 协议，会报 **1053** |

> Windows 上还有两个坑：作为计划任务运行时**工作目录是 `System32`**（要在包装脚本里自己 `cd`），
> 且**环境变量不继承** —— 用 `config/server.yaml` 最省事。

### 5. 验证

```bash
curl -X POST http://127.0.0.1:5180/api \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer <http-token>" \
  -d '{"action":"getStatus"}'
# → {"code":0, ..., "channelConnected":true, ...}
```

日志里出现 **`消息路由已启动`** 才算真正起来了 —— **进程活着不等于初始化成功**。

### 6. 客户端

客户端启动后填「服务器地址 + token」（loopback 可留空 token）即可。左侧导航：

- **概览**：状态（模型 / 通道 / 运行时长 / 会话数，0.5 秒心跳、约 1 秒刷新一次）、数据统计（Token 用量 / 检索命中率 / 工具与会话维度）、
  审计（配置变更记录）、服务端日志（检索 / 高亮）
- **对话**：会话列表 → 消息（增量追加、自动滚到底；支持昵称 / 搜索 / 区间导出 / 高亮）
- **配置**：模型配置（端点 + 角色映射 + 加密 key）、运行与行为（运行参数 / 回复模式 / 通知开关）、
  人设（形象 + 性格分开）、人员与名单（主人 / 管理员 / 黑白名单，按平台）、
  工具管理（开关 + 最低角色）、外部接口（正向 / 反向 WS 配置）
- **第三方平台**：邮件（IMAP 账号、立即同步、启用开关）、抖音（sidecar 登录 / 二维码 / 发送超时）

---

## 架构要点：三个不可破坏的接缝

| 接缝 | 约束 |
|---|---|
| **A. 表现层 ↔ 编排层** | 必须走 HTTP/WS，**不得进程内直连** —— 这是「本机单体」与「服务器分离」共用一套代码的前提 |
| **B. 平台通道 ↔ 编排层** | 必须经**平台无关的消息通道抽象**，**上层不得直接依赖任何平台类型**（QQ 只是第一个实现） |
| **C. 工具执行 → 权限门禁** | 危险操作（执行命令、写/删文件、访问外部服务）**默认仅管理员**；门禁在服务端 |

---

## 🧪 本地构建与测试

```bash
# 构建（Windows；解决方案里含 WinUI3 客户端）
dotnet build ZipperAIQQ.slnx -warnaserror

# 只构建服务端链路（Linux / macOS 也能过）
dotnet build ZipperAIQQ.Server/ZipperAIQQ.Server.csproj

# 测试（xUnit）
dotnet test ZipperAIQQ.Tests/ZipperAIQQ.Tests.csproj
```

> `ZipperAIQQ.Client`（WinUI3）只能在 Windows 构建；服务端 / 存储 / 通道 / Agent 都不依赖 Windows。

---

## 排障速查

| 现象 | 先看什么 |
|---|---|
| 启动就崩：找不到 `model_quantized.onnx` | 没传 embedding 模型（见「部署 第 2 步」） |
| 启动报缺 `AppID` / `AppSecret` | `qq.driver=official` 时两项必需（见「部署 第 3 步」）；`AppSecret` 只能从环境变量来 |
| 启动报 **`qq.driver=napcat` 已不可用** | NapCat 通道已归档下线；改成 `official` 或直接删掉这个键（默认就是 official） |
| 连上了但群里没反应 | ① 群主没开「**接收全部消息**」→ 非 @ 消息收不到（`GET /v2/groups/{gid}/bot_state` 看 `recv_msg_setting`）；② 回复模式没命中，见下一行 |
| 局域网连不上 | `httpAddress` 还写着 `127.0.0.1` |
| 起来了但群里没反应 | 回复模式：`mention` 模式没被 @ 就不回；名单模式：白名单 + 空名单 = **全部拒绝** |
| 改配置不生效 | YAML 是否真被加载（日志里找 `已加载配置文件`） |

---

## ⚠️ 关于 AI 与本项目的关系

**本项目的实现代码由 AI 助手编写**，人类作者负责需求决策、方案批准与关键改动抽查。

**对贡献者没有 AI 使用限制** —— 你用不用、怎么用，由你自己决定。

---

## 文档索引

| 文档 | 内容 |
|---|---|
| 🚀 [`docs/08-上手/新人上手.md`](docs/08-上手/新人上手.md) | **新人上手** —— 克隆、环境、第一个任务 |
| [`docs/01-需求/角色扮演助手-需求.md`](docs/01-需求/角色扮演助手-需求.md) | **需求（源头）** —— 这产品到底要做什么 |
| [`docs/02-架构/架构说明-新人版.md`](docs/02-架构/架构说明-新人版.md) | **架构说明（新人版）** —— 分层、三个接缝、依赖约束 |
| [`docs/02-架构/架构方案.md`](docs/02-架构/架构方案.md) | **架构方案**（单一事实来源） |
| [`docs/03-设计/`](docs/03-设计) | **详细设计** —— 按模块查 |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | **贡献指南** —— 分支、PR 流程、危险区、安全约定 |
| [`docs/04-规范/CSharp编码规范.md`](docs/04-规范/CSharp编码规范.md) | C# 编码规范（提交前必读） |
| [`docs/05-契约/`](docs/05-契约) | **契约样例** —— 两端 DTO 一致性的安全网 |

完整的文档导航见 [`docs/README.md`](docs/README.md)。

---

## ⚠️ 使用风险（务必先读）

1. **走官方渠道也不等于零风险** —— 机器人账号可能因违规内容或平台风控被限制，额度与能力（表情包 / 撤回事件等）本身也有限，请按官方条款使用
2. **消息内容会发给第三方 LLM** —— 涉及隐私的内容**不要**经过它
3. **群聊里 AI 说的话是"以你的机器人账号发的"** —— 它说错话，后果由账号承担
4. **默认配置不是安全边界** —— 工具权限门禁默认仅管理员，但对外提供服务前请自己审一遍
5. **不要把服务暴露到公网** —— 非 loopback 监听必须配 token（本项目会强制校验），但 token 不解决所有问题
6. **凭据等同于账号** —— **`AppSecret` / access_token 等于机器人身份**，提 issue 时**不要**贴凭据、openid 或未脱敏的日志

---

## 许可

[MIT](LICENSE)
