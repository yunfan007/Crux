<p align="center">
  <img src="docs/banner.jpg" alt="Crux" width="100%" />
</p>

<h1 align="center">Crux</h1>

<p align="center">
  <b>终端里的本地 AI 工作台</b><br/>
  <sub>不打开浏览器，不来回切窗口。模型、会话、检索、工具，全在同一块终端里。</sub>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white" />
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0078D4" />
  <img src="https://img.shields.io/badge/UI-TUI-4FD1C5" />
  <img src="https://img.shields.io/github/v/release/yunfan007/Crux?color=4FD1C5&label=release" />
  <img src="https://img.shields.io/badge/license-DOCA%20v1.0-9C6ADE" />
</p>

---

## 看一眼

<p align="center">
  <img src="docs/screenshot.png" alt="Crux 界面" width="880" />
</p>

> 这张图不是设计稿：它是程序 `-Demo -Dump 100 30` 的真实输出，逐字符渲染成 PNG，没有重绘、没有补字。

---

## 这是什么

Crux 是一个**跑在终端里的 AI 工作台**。不是"给 API 套个聊天框"，而是把日常真正会用到的几件事做进同一个界面：

| | |
| --- | --- |
| **接得上** | llama.cpp、Ollama、vLLM、LM Studio，或任何 OpenAI 兼容端点。本地跑不用联网，远程跑只填地址和 Key。 |
| **看得见** | 流式回答逐字上屏，状态栏实时显示首字延迟、token 消耗、上下文占用和 CPU/内存。 |
| **记得住** | 会话、记忆、事实都落在本地 `Data/` 下；回答里的 `[记忆1]`、`[事实2]` 是可追溯的来源标签，不是黑盒。 |
| **管得住** | 工具调用按风险分级：查询类直接跑，写文件要许可，高危动作必须逐次确认。 |
| **扛得住** | 端点断了、模型挂了、上下文爆了，都有明确错误码和退路，不会把界面一起带走。 |

一句话：**给长期在终端里干活的人，一个不用离开键盘的 AI 入口。**

---

## 亮点

- **单工程、单入口、单依赖**：一个 `TUI.exe`，源码只有一个 `Microsoft.Data.Sqlite` 包。没有 Electron，没有本地服务，没有后台常驻进程。
- **真流式**：SSE 逐帧解析，思考内容与正文分开渲染；工具调用后的续写同样逐字上屏，不用等整轮结束；流中途断开按"流中断"处理并回退候选模型，不会静默截断。
- **Auto 路由**：按任务类型给模型打分，自动挑一个；失败按候选顺序回退，最多 3 个。
- **上下文有预算**：历史从最新往回累加 token，超出就裁旧消息并告知，不会把请求撑爆；`/compact` 还能把旧历史压成一段摘要，长对话不必从头开新会话。
- **看得清用量**：`/stats` 给出会话与本次运行的请求数、token、费用估算和模型健康分；`/models list` 一家一家列出来源、能力与延迟。
- **输入历史跨启动保留**：↑ 翻到的内容会写进 `input-history.json`，关掉重开还在；`/key` 等带密钥的命令不会进入历史。
- **外部编辑器回填不乱码**：按 `F2` 用熟悉的编辑器写长文，UTF-8 / GBK / UTF-16 / UTF-32 保存都能正确读回并统一换行；回填绑定发起会话，切会话也不串写；临时文件异常残留自动清理。
- **手写 JSON 不乱码**：会话、设置、`router.config.json`、`model-meta.json` 与调试用例统一按 BOM → 严格 UTF-8 → GB18030 识别编码，用老版记事本保存成 GBK 或 UTF-16 也能正常载入中文。
- **检索是增量的，文本不乱码**：会话消息、附件和指定目录都可增量向量化；消息向量块按 MessageId 隔离，同内容消息不会互相覆盖，正文变化时整套替换旧块；附件、目录文件以及 AI 的 `read_file`/`search_files` 都自动识别 UTF-8 / GBK（GB18030）/ UTF-16 / UTF-32，二进制文件直接拒收；只重算变化的块，删除与清空同步清理，不会越用越"记错"。
- **两套协议方言**：内置端点发 llama.cpp 扩展参数，远程端点只发标准 OpenAI 字段——避免被 `400 unknown parameter` 拒掉。
- **零遥测**：不发统计、不打电话回家。日志、会话、索引全部在你自己的磁盘上。

---

## 快速开始

### 方式一：下载即用

1. 到 [Releases](https://github.com/yunfan007/Crux/releases) 下载 `Crux-<版本>-win-x64.zip`；
2. 解压到任意目录，双击 `TUI.exe`（或在终端里运行）；
3. 首次启动会进向导：填端点地址即可。

> Release 里的包是 **self-contained** 的，目标机不需要预装 .NET。

### 方式二：从源码跑

```bash
git clone https://github.com/yunfan007/Crux.git
cd Crux
dotnet run -c Release
```

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download) 或更高版本（项目开启了 `RollForward=LatestMajor`）。

### 接一个本地模型

以 llama.cpp 为例：

```bash
llama-server -m qwen2.5-7b-instruct-q4_k_m.gguf --port 8080 -c 32768 --jinja
```

回到 Crux，`Ctrl+G` 打开连接面板，地址填 `http://127.0.0.1:8080`，刷新模型，选中即可开聊。

用 Ollama 的话，端点填 `http://127.0.0.1:11434/v1`；用 OpenAI 兼容云服务，填服务商给的 Base URL 和 Key。

---

## 键盘速查

| 按键 | 作用 | 按键 | 作用 |
| --- | --- | --- | --- |
| `Enter` | 发送 | `Alt+Enter` | 换行（最多 4 行） |
| `/` | 斜杠命令菜单 | `Ctrl+K` | 命令面板 |
| `Ctrl+G` | 连接与模型 | `Ctrl+E` | 设置中心 |
| `Ctrl+N` | 新建会话 | `Ctrl+R` | 历史检索（文本 / 语义） |
| `Ctrl+B` / `Tab` | 焦点切换 | `F2` | 外部编辑器写长文 |
| `Esc` / `Ctrl+C` | 中断生成 | `Ctrl+Q` | 退出并保存 |

完整说明见 [使用说明书.md](使用说明书.md)。

---

## 它是怎么跑的

```text
键盘输入 ──▶ 斜杠命令 / 普通提问
                 │
                 ▼
         编排器（路由 · 裁剪 · 系统提示 · 工具集）
                 │
        ┌────────┴────────┐
        ▼                 ▼
   SSE 流式端点       工具执行（风险分级 → 审批 → 执行）
        │                 │
        └────────┬────────┘
                 ▼
        界面渲染（定宽画布 · 差异重绘）
                 │
                 ▼
   会话 JSON（事实源） ──▶ SQLite 投影库 ──▶ 检索 / 记忆 / 事实
```

几条自定的规矩，写代码时一直守着：

- **JSON 是唯一事实源**，SQLite 只是投影，坏了可以整库重建。
- **UI 单线程**，后台任务只能通过队列把结果回投，不允许跨线程摸界面状态。
- **所有宽度计算走同一套 `TextWidth`**，中文、emoji、框线在等宽字体下不会错位。
- **错误有码、有提示、有退路**：`E1001` 连接失败、`E3001` 流中断、`E4001` 模型缺失……每一条都能在界面上看到该怎么办。

---

## 自己构建

```bash
dotnet build TUI.csproj -c Release

# 发布成单文件（Windows x64）
dotnet publish TUI.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o dist/win-x64
```

跑一遍内置自检（不需要端点）：

```bash
./bin/Release/net8.0/TUI.exe -SelfTest
```

---

## 数据放在哪

| 路径 | 内容 |
| --- | --- |
| `Data/CSharp/sessions/` | 会话 JSON，一问一答都在这里 |
| `Data/CSharp/vectorstore/` | 检索索引：向量与元数据 |
| `Data/CSharp/facts.json` · `facts.sqlite` | 你维护的事实条目，以及它的 SQLite 只读投影 |
| `Data/CSharp/input-history.json` | ↑ 翻到的输入历史（最多 200 条；不含 `/key` 等密钥命令） |
| `Data/CSharp/llama-tui.log` | 运行日志 |

删掉 `Data/` 等于恢复出厂设置；换机器时把它一起拷走就能接着用。

---

## 状态与边界

- 主战场是 **Windows Terminal / PowerShell 7**，Linux 下可编译运行，但没有做像素级适配。
- 工具调用依赖模型本身支持 function calling；纯文本模型会退化成解析 `<tool_call>` 标签，成功率取决于模型听话程度。
- 目前只做了单用户本地工作台，没有多租户、没有服务端。这是刻意的：**它是一把随身工具，不是一个平台。**

---

## License

[Dfrisc Open Content Agreement (DOCA) v1.0](LICENSE.md)（中文名「Dfrisc 开放内容协议」）：可免费、永久地使用、修改、再许可与分发（含商业用途），保留版权与许可声明即可。中文文本为唯一正式版本。 © 2026 Dfrisc Club
