# ZipperAIQQ

基于 .NET 的 AI 助手。以 **QQ** 为主，可接入其他平台 —— 目前已直接支持 **抖音** 与 **邮箱**。

---

## 功能

- **记忆**：热窗保留最近对话，更早的内容自动摘要压缩；再由本地向量模型做检索，问到「我们之前聊过什么」时按需召回，不靠模型现编。
- **人设**：全局人设 + 单聊人设两层，锚点重注入防漂移；形象与性格分开配置。
- **平台**：通道抽象为「消息通道」，QQ（官方机器人平台）是第一个实现；抖音（浏览器底座）与邮箱（IMAP 收信）走同一套上层逻辑，加平台不用改编排。
- **工具**：模型可自行调用工具（发消息 / 查历史 / 定时提醒 / 视频与语音 / 邮件 / 联系人…），危险操作受**服务端权限门禁**限制，默认仅管理员。
- **可观测**：客户端提供状态、用量、审计、日志与会话浏览；配置改动都留痕。

## 架构

**客户端 + 服务端** 两层，进程分离、协议通信 —— 同机跑是「本机单体」，分开跑就是「服务器 + 前端」，代码一份。

```
客户端（WinUI3） ──HTTP POST /api──▶ 服务端
                ◀──WS /events────
```

- **HTTP 只发命令**：`POST /api`，body `{action, payload}`，响应 `{code, message, data}`
- **WS 只收事件**：`WS /events`，帧 `{type, seq, time, data}`
- **鉴权**：loopback 免验；非 loopback 强制 token，启动时未配即拒绝启动

服务端内部分层，三个接缝不可破坏：

| 接缝 | 约束 |
|---|---|
| 表现层 ↔ 编排层 | 只走 HTTP/WS，不得进程内直连 |
| 平台通道 ↔ 编排层 | 只经平台无关的消息通道抽象，上层不依赖任何平台类型 |
| 工具执行 → 权限门禁 | 危险操作默认仅管理员，门禁在服务端 |

## 技术栈

| 项 | 选择 |
|---|---|
| 语言 / 运行时 | C# / **.NET 10**（LTS） |
| 服务端 | `Microsoft.Extensions.Hosting` + ASP.NET Core (Kestrel)，跨平台 |
| 客户端 | **WinUI3**（Windows App SDK）+ `CommunityToolkit.Mvvm`，仅表现层 |
| AI | **MEAI**（`Microsoft.Extensions.AI`）打底 + 自研会话隔离 / 压缩 / 记忆 / 门禁；接入走 Responses API |
| 本地向量 | `bge-small-zh-v1.5` + ONNX Runtime，本地推理零 API 成本 |
| 存储 | SQLite |
| 配置 / 日志 | YAML 优先（环境变量兜底）/ Serilog（写盘前脱敏） |
| JSON | `System.Text.Json`（全项目统一） |
| IoC | `Microsoft.Extensions.DependencyInjection` |

外部依赖只有两处，且都不随本仓库分发：**QQ 开放平台**（凭 AppID / AppSecret 直连官方网关，不需要协议端）、**Playwright / Chromium**（抖音浏览器底座，见 [`douyin-web-sidecar/README.md`](douyin-web-sidecar/README.md)）。不用抖音就不需要 Node。

---

## 部署

服务端可跑 Windows 或 Linux，客户端仅 Windows。

### 1. 前置

| 需要 | 说明 |
|---|---|
| QQ 机器人凭据 | 开放平台的 `AppID` + `AppSecret`（`AppSecret` 只走环境变量 `ZIPPER_QQBOT_SECRET`）。群里还需**群主**开「接收全部消息」与「主动发言」 |
| LLM API | 任意 OpenAI 兼容端点 |
| .NET 10 SDK | 仅构建需要；self-contained 发布后目标机不用装 |
| Node ≥ 22.5 + Chromium | 仅抖音需要 |

### 2. 发布

一条命令出包（`-r` 换 `linux-x64` 即 Linux；目标机已装 .NET 10 运行时可把 `--self-contained` 改 `false`，体积小很多）：

```bash
dotnet publish ZipperAIQQ.Server/ZipperAIQQ.Server.csproj \
  -c Release -o out -r win-x64 --self-contained true
```

产物**自带程序集与依赖**，但有两样东西 publish 不会带，属运行期资产：

| 资产 | 是否必需 | 说明 |
|---|---|---|
| `temp/bge-small-zh-v1.5/` | **必需** | 本地向量模型（约 24MB）。缺了**启动直接崩**，不是降级 |
| `config/server.yaml` | 必需（或改用环境变量） | 配置见下一节 |
| `config/persona.md` | 可选 | 人设。**默认没有这个文件**，缺失/为空就用服务端内置兜底人设；要人设就在客户端写，或直接放一个非空文件 |

向量模型是 [BAAI/bge-small-zh-v1.5](https://huggingface.co/BAAI/bge-small-zh-v1.5)（MIT）的 **ONNX INT8 量化版**。二进制不入库，用脚本一条命令生成（需要 Python 3.10+，首次会装几百 MB 依赖）：

```powershell
.\scripts\build-embedding-model.ps1
```

不想用脚本就手动导出，产物目录需含 `model_quantized.onnx` + 三个 tokenizer/config 文件：

```bash
pip install "optimum[onnxruntime]" transformers
optimum-cli export onnx --model BAAI/bge-small-zh-v1.5 \
  --task feature-extraction --quantize temp/bge-small-zh-v1.5
```

> 访问不了 HuggingFace 时，可从 [ModelScope](https://www.modelscope.cn/models/AI-ModelScope/bge-small-zh-v1.5) 取原始模型后再导出。

图库目录（`workspace/gallery/`）与数据库（`data/`）都是**运行时自动创建**的，不用预先准备。

### 3. 配置

读 `config/server.yaml`（优先级 **YAML > 环境变量 > 默认值**），没有该文件时走环境变量：

```yaml
server:
  httpAddress: 127.0.0.1:5180     # 局域网访问改 0.0.0.0:5180
  httpToken: "<http-token>"        # 非 loopback 必填
  database: ./data/zipperaiqq.db
  dataProtectionKeys: ./data/keys  # ⚠️ 必须备份：丢了已存的 LLM key 全解不开

qq:
  driver: official                 # 唯一可用值

qqbot:
  appId: "<appid>"
  # appSecret 不写这里，只走环境变量 ZIPPER_QQBOT_SECRET

llm:
  apiKey: "<llm-api-key>"
  baseUrl: "https://api.deepseek.com"
  model: "deepseek-flash"
  apiKind: Responses               # Responses | Chat

access:
  admins: ["<admin-openid>"]       # 官方平台的 openid（不是 QQ 号）
```

环境变量前缀 `ZIPPER_`：`ZIPPER_QQBOT_APPID` / `ZIPPER_QQBOT_SECRET` / `ZIPPER_LLM_APIKEY` / `ZIPPER_LLM_BASEURL` / `ZIPPER_LLM_MODEL` / `ZIPPER_DB` / `ZIPPER_HTTP_ADDR` / `ZIPPER_HTTP_TOKEN` / `ZIPPER_ADMINS` 等。

### 4. 启动

```bash
./ZipperAIQQ.Server      # Windows: ZipperAIQQ.Server.exe
```

常驻：Linux 用 systemd（`Restart=always`）；Windows 用**计划任务** `schtasks /sc onstart /ru SYSTEM`。
⚠️ Windows 上**别用 `sc create` 注册成服务** —— 控制台程序不实现 SCM，会报 1053；而且计划任务下工作目录是 `System32`、环境变量不继承，用 `config/server.yaml` 最省事。

### 5. 验证

```bash
curl -X POST http://127.0.0.1:5180/api \
  -H "Content-Type: application/json" -H "Authorization: Bearer <http-token>" \
  -d '{"action":"getStatus"}'
```

日志里出现 **`消息路由已启动`** 才算真起来 —— 进程活着不等于初始化成功。

### 6. 客户端

启动后填「服务器地址 + token」（loopback 可留空 token）。左侧导航：**概览**（状态 / 用量 / 审计 / 日志）、**对话**（会话与消息，支持搜索与导出）、**配置**（模型 / 运行参数 / 人设 / 人员名单 / 工具权限 / 外部接口）、**第三方平台**（邮件账号、抖音登录）。

---

## 构建与测试

```bash
dotnet build ZipperAIQQ.slnx -warnaserror                  # Windows（含 WinUI3 客户端）
dotnet build ZipperAIQQ.Server/ZipperAIQQ.Server.csproj     # 服务端链路，Linux/macOS 也能过
dotnet test ZipperAIQQ.Tests/ZipperAIQQ.Tests.csproj        # xUnit
```

服务端 / 存储 / 通道 / Agent 都不依赖 Windows，只有客户端依赖。

## 排障

| 现象 | 先看什么 |
|---|---|
| 启动崩：找不到 `model_quantized.onnx` | 没传向量模型（见「部署 2」） |
| 启动报缺 `AppID` / `AppSecret` | 两项必需，且 `AppSecret` 只能从环境变量来 |
| 连上了但群里没反应 | ① 群主没开「接收全部消息」→ 非 @ 消息收不到；② 回复模式没命中（`mention` 模式没 @ 就不回）；③ 白名单为空 = 全部拒绝 |
| 局域网连不上 | `httpAddress` 还写着 `127.0.0.1` |
| 改配置不生效 | 日志里找有没有加载到配置文件 |

## 风险提示

1. **消息内容会发给第三方 LLM** —— 隐私内容不要经过它
2. **群聊里 AI 说的话是以你的机器人账号发出的** —— 后果由账号承担
3. **凭据等同账号身份**：提 issue 时不要贴 `AppSecret` / token / openid 或未脱敏日志
4. **默认配置不是安全边界**：对外提供服务前请自己审一遍工具权限；非 loopback 监听必须配 token（本项目会强制校验），但 token 不解决所有问题

## 文档

| 文档 | 内容 |
|---|---|
| [`docs/08-上手/新人上手.md`](docs/08-上手/新人上手.md) | 克隆、环境、第一个任务 |
| [`docs/02-架构/架构说明-新人版.md`](docs/02-架构/架构说明-新人版.md) | 分层、接缝、依赖约束 |
| [`docs/02-架构/架构方案.md`](docs/02-架构/架构方案.md) | 架构方案（单一事实来源） |
| [`docs/03-设计/README.md`](docs/03-设计/README.md) | 详细设计索引 |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | 分支与提交流程、危险区、安全约定 |
| [`docs/04-规范/CSharp编码规范.md`](docs/04-规范/CSharp编码规范.md) | 编码规范 |
| [`docs/05-契约/README.md`](docs/05-契约/README.md) | 契约样例（两端 DTO 一致性） |

全部文档见 [`docs/README.md`](docs/README.md)。

## 关于 AI 与本项目

实现代码由 AI 助手编写，人类作者负责需求决策、方案批准与关键改动抽查。对贡献者没有 AI 使用限制。

## 许可

[MIT](LICENSE)
