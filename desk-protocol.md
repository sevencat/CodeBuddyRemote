# CodeBuddyDesk 协议说明

这份文档写的是 `codebuddy-desk`（也就是 CodeBuddy Desk 这个窗口）对外的两个边界：

- **左边界**：本机 CodeBuddy IDE 的命名管道协议（CodeBuddy 官方 TerminalBridgeServer 提供）；
- **右边界**：Octopus 远程协议（手机/桌面客户端 → 本机 host，局域网或中继）。

中间那层 `DeskModel` 只是内存聚合，但它决定了"两边看到的东西是否一致"（裁剪、截断、状态映射），所以单列一节。

> 与 `docs/octopus-host-proxy.md` 的区别：那篇讲的是旧的 Python/Node 代理（`octopus-proxy` + `ide-signal.mjs` + 本地 HTTP 控制口 + 600ms 轮询）。本篇讲的是 Desk 自己内嵌的 C# host，**直连管道**，没有本地 HTTP 中转。

---

## 0. 总览

```
CodeBuddy IDE (每个窗口一个实例)
    │  \\.\pipe\<socket>  · NDJSON · JSON-RPC 2.0
    ▼
IdeConnection  ──►  DeskModel（32 条/会话，Revision 递增）
                         │
                         ├─► Avalonia 界面（快照 + 按内容签名增量重建）
                         │
                         └─► DeskWorkspace (IHostWorkspace)
                                  │  SecureChannel（ECDH + AES-GCM）
                                  ▼
                       RemoteHostService（配对 / 方法分派）
                                  │
                    ┌─────────────┴──────────────┐
                    ▼                            ▼
            局域网 ws://ip:47800          RelayHostLink（octoterm.si 或自建）
                    ▲                            ▲
                    └──────── 手机 / Octopus 桌面客户端 ────────┘
```

- 一个 IDE 实例 = 一条 `IdeConnection`（多开窗口就是多条）。
- 一个 host 进程 = 一个 Octopus 设备（device id 稳定，由设备密钥派生）。
- 远程**看不到** IDE 的原始 JSON，只看到 Desk 归一化后的条目（文本已过滤、已截断）。

---

## 1. 与 CodeBuddy IDE

### 1.1 实例发现

路径：`%USERPROFILE%\.codebuddy\ide-acp\<pid>.json`，每个窗口一份。

| 字段 | 类型 | 用途 |
| --- | --- | --- |
| `socket` | string | 管道名，可能带 `\\.\pipe\` 前缀（连接前会剥掉） |
| `token` | string | 本次运行的令牌，写进 `bridge/initialize` |
| `pid` | int | 进程号；也用来做「实例 ↔ 项目」的 id |
| `cwd` | string | 工作区目录，界面上作为项目名/路径 |
| `updatedAt` | long | Unix 毫秒；缺失时退回文件修改时间 |

规则：

- 缺 `socket` 或 `token` 的文件直接跳过（写了一半的文件也会因此被忽略）。
- 解析异常一律静默跳过——这个目录随时在被 IDE 重写。
- 按 `updatedAt` 倒序；`ScanAlive()` 再按 `cwd` 去重（同名工作区可能有旧进程残留），只留存活的最新一个。
- 存活判定用 `Process.GetProcessById(pid)`，进程已退出即视为死实例。

### 1.2 传输与帧格式

- 命名管道客户端：`NamedPipeClientStream(".", <socket>, InOut, Asynchronous)`，连接超时 **5 秒**。
- 每行一个 JSON 对象（换行分隔），UTF-8 **无 BOM**，`NewLine = "\n"`，`AutoFlush = true`。
- 出站用 `UnsafeRelaxedJsonEscaping`：中文和 `<` 不写成 `\uXXXX`（协议等价，纯粹为了日志/抓包可读）。
- 请求 id 从 1 递增（`Interlocked`）；响应按 id 回填 `TaskCompletionSource`。
- 入站解析失败的行**直接丢弃**，不断连接。

### 1.3 握手

```json
→ {"jsonrpc":"2.0","id":1,"method":"bridge/initialize","params":{
     "token":"<文件里的 token>",
     "protocolVersion":1,
     "client":{"name":"CodeBuddyDesk","version":"1.0","kind":"standalone"}}}
← {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1, ...}}
```

- 超时 **8 秒**；`result.protocolVersion` 缺失即判定握手失败。
- 读循环必须在发请求**之前**启动，否则自己的回包没人读。
- 成功后 `IsConnected = true`，界面状态行跟着变。

### 1.4 会话列表与订阅

```json
→ {"method":"conversation/list","params":{"limit":20}}
← {"result":{"conversations":[{"conversationId":"…","title":"…"}]}}

→ {"method":"conversation/attach","params":{"conversationId":"…"}}
← {"result":{"snapshot":{"messages":[…],"state":{…}}}}
```

- `conversation/list` 超时 8 秒，`limit` 固定 20。
- 一条连接**最多订阅 8 个会话**（IDE 侧限制），多出的不订阅，用到时再 `attach`。
- `conversation/attach` 超时 10 秒，返回的 `snapshot.messages` 是历史（IDE 只给最近几条），逐条按消息处理；`snapshot.state` 按状态处理。
- 没有 `snapshot.messages` 时会记一行日志（通常意味着连接被拒或会话已关）。
- 发命令前若该会话没订阅过，会先自动 `attach`（`EnsureAttachedAsync`）。

### 1.5 IDE 推送

```json
{"jsonrpc":"2.0","method":"conversation/messages","params":{
   "conversationId":"…",
   "reset":false,
   "ops":[{"type":"upsert","message":{…}}, {"type":"remove","id":"…"}],
   "state":{…}}}

{"jsonrpc":"2.0","method":"conversation/state","params":{"conversationId":"…","state":{…}}}
```

- 推送必须带 `params.conversationId`，否则整条忽略。
- `reset = true`：IDE 认为 epoch 变了，先清空该会话所有消息，再按 `ops` 重放。
- `ops[].type`：`upsert`（带 `message`）、`remove`（带 `id`）；其他类型忽略。
- `state` 可以挂在 `conversation/messages` 上，也可以单独走 `conversation/state`。

### 1.6 命令

| 方法 | 参数 | 超时 | 说明 |
| --- | --- | --- | --- |
| `prompt/submit` | `conversationId`, `prompt` | 15s | 发提示词，等同在 IDE 输入框里回车 |
| `prompt/cancel` | `conversationId` | 10s | 停止当前回合 |
| `permission/respond` | `conversationId`, `requestId`, `optionId` | 15s | 审批：回选项 id |
| `question/respond` | `conversationId`, `requestId`, `answers` | 15s | 提问：回答案对象 |

### 1.7 `state` 对象

```json
{
  "activityState": "running",
  "hasInflight": true,
  "pendingPermissions": [
    {"requestId":"…","title":"需要确认","options":[
      {"id":"allow_once","label":"允许一次","kind":"allow_once"}]}
  ],
  "pendingQuestion": {
    "requestId":"…","title":"需要选择",
    "questions":[{"id":"q0","question":"用哪种实现？","options":["A","B"],"multiSelect":false}]
  }
}
```

解析规则：

- `activityState` 默认 `unknown`；`hasInflight` 默认 `false`。
- 审批项缺 `requestId` 直接丢掉；`title` 缺省「需要确认」；选项缺 `id` 丢掉，`label` 缺省用 id。
- **提问卡片**只有一张，挂在 `pendingQuestion`。`questions[].options` 是**纯字符串数组**（IDE 侧就是这么过滤的），不是 `{id,label}` 对象；回答时原样回这些字符串。
- 问题缺 `id` 时按位置补 `q-{index}`，否则答案对不回去；`question` 为空的跳过；`options` 为空表示自由输入。
- 一张卡片里一个有效问题都没有时整卡忽略。
- 审批与提问是**两套机制**：审批回 `optionId`，提问回 `answers`。

### 1.8 `message` 对象与 `content`

```json
{"id":"…","messageType":"assistant","pending":true,
 "content":[
   {"type":"reasoning","text":"…"},
   {"type":"text","text":"先看渲染逻辑。"},
   {"type":"tool-call","tool":{"name":"Read","status":"executed","args":{"file_path":"…","offset":565,"limit":30}}}
 ]}
```

- `id` 必填，缺失即忽略（助手消息是流式的，同一个 id 会被反复 upsert）。
- `messageType` 缺省按 `assistant`；`"user"` 为右对齐的用户消息。
- `pending == true` **且** role 是 `assistant` 才算"输出中"（流式光标）。
- `content` 是字符串时整条就是正文；是数组时按片段解析。

### 1.9 片段规范化（`MessageParts`）

原始的 `content` 数组会被压成三种片段，**工具参数一律不显示**（以前满屏 `file_path: … limit: 30` 的噪音、`\u003C` 转义残留都是这么来的）：

| 片段 | 来源 | 结果 |
| --- | --- | --- |
| `text` | `type=text` | 原样保留（去掉首尾空白） |
| `thinking` | `type=reasoning` | 只留一行「深度思考」，正文丢弃 |
| `tool` | `type=tool-call` | 一行摘要，见下表 |

工具摘要（`DescribeTool`）：

| 工具 | 摘要 |
| --- | --- |
| `Read` | `已读取 a\…\x.cs  L565-594`（offset 是 1 起、limit 是行数） |
| `Edit` / `MultiEdit` | `编辑 x.cs  +4 -2`（按新/旧文本的行数计） |
| `Write` | `写入 x.cs  +34` |
| `Grep` / `Search` / `Glob` | `搜索 xxx  (路径)` / `查找 …` |
| `PowerShell` / `Bash` / `Shell` | `运行 …`（只取第一行，并跳过 `chcp`/`OutputEncoding` 样板段） |
| `Task*` / `Browser*` / `WebFetch` / `Skill` / `ReadLints` | 固定的短句 |
| 其他 | 工具名本身 |

补充规则：

- 路径超过 46 字符压成「开头…文件名」；搜索词/命令超过 44 字符加 `…`。
- 摘要强制单行（命令或路径里的换行会撑乱列表）。
- 状态是 `failed`/`error`/`rejected` 时追加「（失败）」。
- 相邻的同类同文本片段去重（`TaskCreate`、`深度思考` 常常连发好几遍）。
- `Flatten()` 把片段拼回纯文本存进 `MessageSnapshot.Text`——**远程侧拿到的就是这份已过滤的文本**。

### 1.10 断线与重连

- 读循环返回（IDE 关窗、进程退出）→ 抛 `IOException("IDE 关闭了连接")`。
- 任何异常都会：`IsConnected = false`、`MarkConnected(false, error)`、把所有挂起的请求以 `IOException("连接已断开")` 失败掉、清空订阅集合。
- 之后固定 **3 秒**重试，无限循环；只有主动 `DisposeAsync` 才退出（靠 `CancellationToken` 与"连接超时"区分）。

---

## 2. 中间层语义（DeskModel）

这些规则直接决定右边界看到什么，改动时两边必须一起想。

| 规则 | 值/行为 | 影响 |
| --- | --- | --- |
| 每会话消息上限 | 32 条（`MaxMessagesPerConversation`） | 更早的直接丢弃，远程端同步收到 `Removed` |
| 审批/提问是否参与裁剪 | **否** | 未处理的卡片永远不会被消息挤掉 |
| 消息时间 | `At` 记**首次出现** | 流式更新不会刷新时间显示 |
| 消息更新去重 | 文本、`Streaming`、片段列表全等则不动 | 避免无意义的 `Revision++` 与重绘 |
| 状态变化去重 | `activity` + `hasInflight` + 审批 `requestId` 序列 + 提问 `requestId` 序列 | 只比 id，不比对答案文本（用户正在输入） |
| 变更通知 | `Revision` 单调递增 | 界面 250ms 轮询，`Revision` 没变就跳过 |
| 实例复用 | pid 相同、令牌变了 → 覆盖 `Instance` | IDE 重启后 pid 复用也能接上 |

---

## 3. 与远程（Octopus）

### 3.1 两个入口

| 入口 | 地址 | 适用 |
| --- | --- | --- |
| 局域网 | `ws://<本机私网 IP>:47800`（`StartLan(47800, IPAddress.Any)`） | 同一网络，延迟最低；以 `host.LanPort` 为准（端口实际绑定结果可能不是 47800），界面显示的是它 |
| 中继 | `wss://octoterm.si`（或自建） | 跨网络；中继只搬密文 |

局域网地址枚举：只收 IPv4 私有段（`10/8`、`172.16-31`、`192.168/16`、`169.254/16`、`100.64/10`），有默认网关的排前面，最多 4 个；一个都没有就退回 `ws://127.0.0.1:<port>`。

### 3.2 身份、配对与二维码

- 设备身份：`<状态目录>\device-key.json`（P-256 密钥对）；设备 id = `base32(SHA-256(pubkey)[0..16])`，固定 **26 个小写字符**。
- 已授权设备列表：`<状态目录>\devices.json`（`PairedPeerStore`）。
- 配对窗口：`host.OpenPairing(TimeSpan.FromHours(8))`——窗口开着才允许新设备配对，握手到 `Pending` 时生成**六位 SAS**。
- 界面每 1 秒扫一次 `host.PairingRequests`：显示 SAS，用户点「允许」→ `AllowPairing(deviceId)`（下一次扫描把它 `Allow()`）；`AutoAllow = true` 时（自检）直接放行。
- 配对链接：`host.CreatePairingLink(addresses)`，形如 `octopus://pair?…`；地址列表 = [中继地址（若在线）] + 局域网地址。
  - 返回 `null` 只有两种可能：配对窗口没开，或令牌已被某台设备用掉。处理方式：窗口没开就 `OpenPairing` 再试，仍失败就 `RefreshPairingToken()` 后重建。
  - 二维码用库自带 `QrCodeEncoder`（Medium 纠错）编码同一条链接，位图由 `QrImage` 生成。
- 设备名：`DeviceDescription(_settings.DisplayName, DeviceKind.Desktop)`，**每次握手现取**，所以界面改名后下一次连接就生效；名字按 64 个 UTF-8 字节截断（不切碎字符），缺省 `cbd-<机器名>`。

### 3.3 中继

| 步骤 | 实现 | 状态文案 |
| --- | --- | --- |
| 登录态探测 | `RelaySession.IsUsableAsync()`（`relay-session.json`） | 未登录（点「连中继」登录后即可自动连） |
| 自建中继 | 有 `relayAccessKey` → `SignInWithKeyAsync` | 用访问密钥登录… |
| 官方中继 | `BeginSignInAsync` 拿 `verificationUriComplete` + `userCode` → `CompleteSignInAsync` 轮询 | 等待登录确认：<code> |
| 注册 | `RelayHostLink.Start()`（challenge → register → registered） | 注册中… → 已上线，手机可连 |
| 续期 | `KeepFreshAsync(12h)` | — |

- 唤醒点：`RelayOnline` 变 true 时**重新生成一次配对链接**（此时链接里才会带 `octopus-relay://`）。
- 跨网地址：`octopus-relay://<device id>`，仅在线且设备 id 长度 26 时给出。
- 自动启动（`autoStart`）只走"无需人工"路径：`autoOnly = true` 时没有登录态就安静退出，**绝不**弹设备码登录等待。
- 连接前会先 `StopRelayAsync()`：两个 `RelayHostLink` 同时注册同一设备 id，服务端会把先到的判成"被顶替"。
- 失败归类：`not signed in` / `Unauthorized` / `RelayFailure.Unauthorized` 在自动模式下视为"预期未登录"，不写 ERROR。

### 3.4 `hello`

```json
{"protocol":1, "appVersion":"1.0",
 "capabilities":["workspace","files","acp.gui","fs.browse"]}
```

- `protocol` 用 `RemoteProtocol.Version`（=1，基础版本；对端最高支持 2）。
- 没有声明 `acp.v2` / `acp.history` / `snapshot.native` 等，所以客户端只用 v1 的条目流与全量快照。

### 3.5 id 与状态映射

| Octopus 概念 | Desk 侧 | 形式 |
| --- | --- | --- |
| 项目 | 一个已连接的 IDE 实例 | `ide:<pid>`，`Path` = IDE 的 cwd，`Name` = 目录名 |
| 会话 item | 一个对话 | `<pid>:<conversationId>`，`Kind=agent`，`Surface=gui`，`AgentId=codebuddy` |
| 智能体 | CodeBuddy 本体 | `{id:"codebuddy", name:"CodeBuddy", takesPrompt:true, supportsAcp:true, isDefault:true}` |
| 审批条目 | `pendingPermissions[]` 一项 | entry id = `perm:<requestId>` |

状态映射（`StateOf`）：

| Desk | ACP state |
| --- | --- |
| 有待审批**或有待回答提问**（`Waiting`） | `waiting` |
| `activityState` ∈ {`running`,`working`} | `working` |
| `activityState` = `error` | `error` |
| 其他 | `ready` |

`acp/respond` 收到 `entryId` 时去掉 `perm:` 前缀还原成 `requestId`（没有前缀也照用），再调 IDE 的 `permission/respond`。

### 3.6 方法支持情况

支持：

| 方法 | 落到哪 |
| --- | --- |
| `host/info` | `DeskWorkspace.Info`（名字、系统、版本、家目录） |
| `project/list` | 遍历已连接实例（离线实例不出现） |
| `item/list` | 该实例的会话列表（Activity 见上表） |
| `agent/catalog` | 固定一个 `codebuddy` |
| `acp/attach` | 返回快照（state + entries），并开启 400ms 推送 |
| `acp/history` | 从当前内存条目里翻页，`limit` 默认 50、上限 200 |
| `acp/prompt` | → `prompt/submit` |
| `acp/cancel` | → `prompt/cancel` |
| `acp/respond` | → `permission/respond` |
| `acp/pendingApprovals` | 汇总所有实例所有会话的待审批 |
| `fs/resolve`、`fs/list`、`fs/exists`、`fs/read`、`fs/watch` | 真实文件系统，**只读**，且必须落在某个 IDE 项目目录内 |
| `fs/browse`、`fs/browseCreateDirectory` | 目录浏览/新建（用于手机端选目录） |

明确拒绝（`NotAllowed` / `MethodNotFound`，都带中文理由）：

- 建/删/改名项目与会话（"请直接在 IDE 里新建对话"）；
- 终端 `attach`、`restart`（CodeBuddy 的对话在 IDE 界面里跑，没有可附加的终端）；
- 写文件、建文件/目录、改名、删除（"这个 host 只读文件"）；
- `git/call` 等 Git 转发。

### 3.7 推送：`acp/update`

`acp/attach` 之后，每个订阅每 **400ms** 比对一次 `DeskModel` 里的这条对话：

```json
{"method":"acp/update","params":{
  "itemId":"1234:abc",
  "upserts":[{"id":"…","kind":"assistant","afterId":"…","text":"…","isStreaming":true}],
  "removed":["…"],
  "state":"working"}}
```

- `upserts`：新消息或文本变了（比较的是**截断后**的文本，否则超长消息会被判成"变了"反复重推）。
- `removed`：被 32 条上限裁掉的老消息 + 处理掉的审批条目（否则手机端会一直留着自己那份）。
- `state`：只有变化时才带，否则为 null。
- 三个都空就直接不发。
- 每轮有重入保护（`Interlocked`），异常只记日志不中断。

**注意**：`DeskWorkspace.Changed` / `ItemChanged` 事件从不触发，host 完全靠这层轮询驱动；`workspace/changed`、`item/changed` 事件实际不会发出，客户端需要自己重新拉列表。

### 3.8 限额

| 限制 | 值 | 处理 |
| --- | --- | --- |
| 快照条目 | 40（`AcpLimits.SnapshotEntries`） | 只取最近 40 条消息；审批条目额外追加，不占名额 |
| 单条文本 | 32K 字符（`AcpLimits.TextChars`） | 超出截断并追加 `\n…（已截断）` |
| 单帧 | 1 MB | 超过会被底层拒整帧，所以上面两条必须自己守住 |

### 3.9 条目形状

```json
{"id":"msg-id" | "perm:<requestId>",
 "kind":"user" | "assistant" | "permission",
 "afterId":"前一条目 id",
 "text":"…",
 "isStreaming":false,
 "permission":{"title":"…","options":[{"id":"allow_once","label":"允许一次","detail":"allow_once"}]}}
```

- `text` 来自 `Flatten(parts)`，即**已经过滤过工具参数**的文本。
- `permission.detail` 直接放 IDE 给的 `kind`（`allow_once` / `allow_always` / `reject_once` / `reject_always` 等），客户端据此配色/文案。
- `afterId` 只保证"相对顺序"，客户端按它拼接即可。

---

## 4. 今天（2026-12-07，afae8e1）改了什么

| 改动 | 涉及文件 | 协议影响 |
| --- | --- | --- |
| 消息改按片段解析，工具参数不再倾倒 | `MessageParts.cs`（新）、`IdeConnection.ApplyMessage`、`DeskModel.UpsertMessage`、`Snapshots.MessageSnapshot.Parts` | `content` 数组现在被拆成 text/thinking/tool 三类；`MessageSnapshot.Text` 变成 `Flatten` 结果。**右边界随之变化**：远程条目里的工具调用只剩一行摘要 |
| 提问卡片全链路 | `IdeConnection.ParseQuestions`、`Snapshots.Question*`、`DeskModel.Questions`、`DeskWindow.QuestionView`、`question/respond` | 新增对 `state.pendingQuestion` 的解析与回答；`Waiting` 现在包含提问。**远程未映射**（见 §6） |
| 审批卡片结构化 | `IdeConnection.ApplyState`、`Snapshots.ApprovalSnapshot` | `pendingPermissions[].options` 从字符串列表改为 `{id,label,kind}`，远程的 `detail` 才有值可填 |
| 出站 JSON 不转义 | `IdeConnection.OutboundJson` | 线上等价，只是抓包/日志能看到中文原文；`--filtercheck` 另校验片段里没有 `\u00` 残留 |
| `attach` 历史条数留痕 | `IdeConnection.AttachAsync` | 日志 `attach … history=N`；没有 `snapshot.messages` 时也留一行，便于排查"只能看到几条" |
| 空闲自动继续 | `AutoContinue.cs`（新）、`BeadsReady.cs`（新）、`DeskSettings.AutoContinue` | 新增一个 `prompt/submit` 的调用方：空闲 20s + `bd ready` 有任务 + 45s 冷却 + 每小时 10 次 + 同批最多催 3 次，提示词以「继续：bd ready 里还有 N 个可认领的任务…」开头 |
| 消息正文改 Markdown 渲染 | `DeskWindow.MarkdownView`、`DeskApp`（加载 `MarkdownTheme.axaml`）、`CodeBuddyDesk.csproj`（MarkView.Avalonia 12.2.0） | **不影响协议**：渲染的是 `MessageSnapshot.Text`（即 `Flatten(parts)` 的结果），所以远程与桌面看到的文本同源 |
| 界面迁到 Avalonia | `DeskApp.cs`、`Ui.cs`、`IconBuilder.cs`、`QrImage.cs`、`DeskWindow.cs` | **不影响协议**；但界面从"每帧重画"改成"按内容签名增量重建"，`Revision` 轮询频率仍为 250ms |

一处需要留意的连带变化：以前远程条目里的助手消息会带完整工具参数（虽然难看但信息全），现在只剩摘要；如果哪天需要在手机上看到完整命令，要改的是 `MessageParts`，而不是远程映射。

---

## 5. 怎么验证

全部自检都以 `--参数` 启动 exe，把结果写进状态目录（默认是 exe 同目录）的 `*.log`：

| 参数 | 验证什么 | 看什么 |
| --- | --- | --- |
| `--hostcheck` | host 起得来、端口/设备 id/配对链接 | `hostcheck.log` 的 `port=` `device=` |
| `--qrcheck` | 配对链接能被官方 `PairingLink.TryParse` 读回、二维码编码正常 | `[parse] ok=True` `[qr] version=…` |
| `--relaycheck` | 中继登录与上线（需人工在浏览器确认一次） | `relaycheck.log` 的 `online=True` |
| `--autorelaycheck` | 有访问密钥时判定为可自动连，且不发起设备码登录 | 结束后自动还原 `settings.json` |
| `--questioncheck` | `pendingQuestion` 解析成 A/B/C，回答组装成 `answers` | `questioncheck.log` |
| `--approvalcheck` | `pendingPermissions` → 审批卡片按钮与 `optionId` | `approvalcheck.log` |
| `--filtercheck` | 片段过滤：无 `file_path`/`old_string`、无 `\u00`、无 `args` | 一行一个 `true` |
| `--bdcheck` | 自动继续的 `bd ready` 读取（无 `.beads`、目录不存在时安静返回空） | `bdcheck.log` |
| `--uicheck` / `--tabcheck` | 界面是否真的渲染出数据（消息数、分隔线、滚动区） | `uicheck.log` `tabcheck.log` |
| `--dumpcheck` | 所有消息文本有无转义残留 | `dumpcheck.log` |

远程侧端到端可以配 `octopus-proxy\ProxyProbe`（用官方客户端栈当设备）连 `ws://127.0.0.1:47800`。

---

## 6. 已知偏差与限制

1. **远程看不到提问卡片**：`pendingQuestion` 只进 `DeskModel.Questions` 供桌面界面渲染，`BuildEntries` 只把 `Pending`（审批）映射成条目。结果是手机上状态显示 `waiting`，却没有可点的东西——需要先在 ACP 侧造一种 `question` 条目类型，或在 `acp/respond` 里扩展语义。
2. **没有事件推送**：`Changed` / `ItemChanged` 从未 `Raise`，项目/会话列表的增删改不会主动通知设备；对话内容靠 400ms 轮询。
3. **订阅上限 8**：一条 `IdeConnection` 最多 attach 8 个会话，`conversation/list` 只取 20 条；对话更多的实例，界面上也只是这 20 条里的前 8 个有实时内容。
4. **历史很短**：`attach` 只拿 IDE 给的那几条，`acp/history` 翻的也是内存里这 32 条，不是 IDE 的完整记录。
5. **32 条硬裁剪**：桌面与远程同源（好事），但意味着早于 32 条的内容两边都看不到了。
6. **文件只读且限项目内**：路径必须落在某个 IDE 实例的 cwd 下，写操作一律 `NotAllowed`。
7. **配对授权是"内存承诺 + 落盘列表"**：`OpenPairing` 窗口 8 小时，`devices.json` 记录已配对设备；`AutoAllow` 仅供自检，会跳过人工确认。
8. **中继登录态与设备密钥都在本地明文文件**（`device-key.json`、`relay-session.json`、`devices.json`），机器被拿到就等于设备被拿到。
