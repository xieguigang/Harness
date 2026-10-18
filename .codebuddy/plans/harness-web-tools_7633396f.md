---
name: harness-web-tools
overview: 在 g:/LLMs/src/Harness 中新增两个联网工具：search_web（DeepSeek /v1/tools/search 网页搜索）与 web_fetch（/v1/tools/fetch 网页正文抓取），代码放在 Tools/Web/ 文件夹，沿用现有工具的 Sandbox 构造 + ExportAPI/Argument 属性 + ToolRegistry 注册模式，并附离线自测。
todos:
  - id: deepseek-web-client
    content: 新增 Tools/Web/DeepSeekWebClient.vb 共享 HTTP 客户端（鉴权、重试、错误映射）
    status: completed
  - id: search-web-tool
    content: 新增 Tools/Web/SearchWebTool.vb 实现 search_web 工具与结果渲染
    status: completed
    dependencies:
      - deepseek-web-client
  - id: web-fetch-tool
    content: 新增 Tools/Web/WebFetchTool.vb 实现 web_fetch 工具与正文溢出落盘
    status: completed
    dependencies:
      - deepseek-web-client
  - id: register-web-tools
    content: 在 Sandbox.vb 注册两个工具并添加 WebApiKey/WebApiBaseUrl 属性
    status: completed
    dependencies:
      - search-web-tool
      - web-fetch-tool
  - id: web-tools-selftest
    content: 新增 test/WebToolsSelfTest.vb 离线自测并接入 Program.vb 分派
    status: completed
    dependencies:
      - register-web-tools
---

## Product Overview

在 g:/LLMs/src/Harness（VB.NET 智能体沙箱，net10.0）中新增两个联网工具 `search_web` 与 `web_fetch`，代码放置于 `src/Harness/Tools/Web/`，完全沿用 `src/Harness/Tools` 既有工具的编码模式（Sandbox 绑定构造 + ExportAPI/Argument 属性导出 + ToolRegistry 表驱动注册），使 LLM 智能体具备联网搜索与网页正文抓取能力。

## Core Features

- **search_web 网页搜索**：调用 DeepSeek `POST https://api.deepseek.com/v1/tools/search`，参数含 query（1–128 字符、不可全空白、支持 site:/lang:/after: 等搜索语法）、count（1–50，默认 10）、ori_question、localization、need_content（默认 false）；将 results 数组渲染为含标题/URL/摘要/站点/日期/权威分的文本报告，超长 content 截断并附注。
- **web_fetch 网页抓取**：调用 `POST /v1/tools/fetch`，参数 url（≤8192 字符、必须为含 host 的 HTTP/HTTPS、禁止携带用户名密码）；返回页面 title 与 Markdown 正文，正文超过上限时截断，并把完整正文溢出保存到工作区 `.harness/webfetch/` 产物文件（沿用 grep 的 ArtifactPath + Authorize 写入模式，写不进去时仅报告不报错）。
- **鉴权与配置**：API Key 解析顺序为显式传入（Sandbox 新属性 `WebApiKey`）→ 环境变量 `DEEPSEEK_API_KEY`；Base URL 为 Sandbox 属性 `WebApiBaseUrl` → 环境变量 `DEEPSEEK_BASE_URL` → 默认 `https://api.deepseek.com`；缺 key 时返回友好错误提示而非崩溃。
- **错误处理与重试**：OpenAI 兼容错误体解析为可读消息（402 提示充值、429 提示 QPS 限速等）；仅对 408/429/5xx 指数退避重试（最多 3 次，1s/2s/4s），其它 4xx 直接返回错误。
- **离线自测**：新增 `test/WebToolsSelfTest.vb`，用桩 HttpMessageHandler 驱动，覆盖渲染格式、参数校验、越界截断溢出、429 重试后成功、401 错误映射、缺 key 提示等断言，并在 `test/Program.vb` 增加 `--webtools` 分派与全量套件接入。

## Tech Stack Selection

- 语言/框架：VB.NET（net10.0，Option Strict On 风格），与现有 Harness 工程完全一致；无需新增 PackageReference——`System.Net.Http` 与 `System.Text.Json` 均为 SDK 内置，`Harness.vbproj` 为 SDK 风格自动 glob，新增 .vb 自动编译（仅需保证不放 test 目录）。
- HTTP：`System.Net.Http.HttpClient` + `StringContent(Encoding.UTF8, "application/json")` + `AuthenticationHeaderValue("Bearer", key)`，与 `MCP/McpHttpTransport.vb` 既有做法一致。
- JSON：仅 `System.Text.Json`（工具文件自行控制 Imports，不与 sciBASIC 的 JsonElement 冲突）。
- 测试：复用 `test/`（HarnessSelfTest）控制台自测范式（RunAll/RunTest/Check 断言），桩处理器注入实现零网络离线验证。

## Implementation Approach

- **策略**：抽出一个共享 HTTP 客户端类 `DeepSeekWebClient`（封装 URL/鉴权/序列化/重试/错误映射），两个工具类 `SearchWebTool`/`WebFetchTool` 只做参数校验、结果渲染与溢出落盘，各自极薄；Sandbox.vb 只加两条 ToolRegistry 记录和两个可写属性。这样 SoC 清晰、DRY（HTTP 逻辑一份）、可单测（客户端可注入 HttpMessageHandler）。
- **同步约定**：FunctionCaller 注册表是 `Func(Of FunctionCall, String)`，导出方法必须同步；工具方法内用 `Task.Run(Function() ...).GetAwaiter().GetResult()` 包裹异步调用，把等待放到无 SynchronizationContext 的线程池线程，避免 WinForms 宿主 UI 线程上死锁。
- **重试策略**：仅 408/429/5xx 重试，指数退避 1s→2s→4s，最多 3 次尝试；每次尝试独立超时（客户端 60s）。QPS 5 的账号级限流由服务端 429 + 退避自然吸收，不在客户端做令牌桶（避免过度设计）。
- **结果体积控制**：search_web 每条 content 截断（约 4000 字符）、整体条数上限提示；web_fetch 正文上限约 50000 字符，超出部分按 grep 模式溢出到 `.harness/webfetch/fetch-yyyyMMdd-HHmmss.md`，先 `Authorize(Write, insideWorkspace:=True)` 再建目录写盘，被拒时返回说明文本（与 GrepTool.BuildOverflowNote 一致）。
- **日志**：工具经 `RegisterTool(Of T)` 自动进入 wsLog 结构化日志，零额外代码。

## Architecture Design

数据流：LLM 函数调用 → FunctionCaller（同步分发）→ 工具方法（校验参数 → Task.Run 包裹客户端）→ DeepSeekWebClient（重试 + 错误映射）→ api.deepseek.com；超大产物经 Sandbox.Authorize → 工作区 `.harness` 落盘。

```mermaid
flowchart LR
    LLM[LLM FunctionCall] --> FC[FunctionCaller 同步分发]
    FC --> ST[SearchWebTool.search_web]
    FC --> WF[WebFetchTool.web_fetch]
    ST --> CL[DeepSeekWebClient]
    WF --> CL
    CL -->|Bearer + JSON, 408/429/5xx 退避重试| DS[api.deepseek.com /v1/tools/search|fetch]
    WF --> SB[Sandbox.ArtifactPath + Authorize]
    SB --> FS[.harness/webfetch 产物文件]
    SB -.WebApiKey/WebApiBaseUrl.-> ST
    SB -.WebApiKey/WebApiBaseUrl.-> WF
```

## Directory Structure

```
g:/LLMs/src/Harness/
├── Tools/Web/
│   ├── DeepSeekWebClient.vb   # [NEW] 共享 HTTP 客户端。常量默认 BaseUrl 与环境变量名；构造 New(apiKey, baseUrl, Optional handler As HttpMessageHandler)；SearchAsync/FetchAsync 返回原始 JSON 字符串；非 2xx 抛 DeepSeekWebException(StatusCode, Message)；仅对 408/429/5xx 指数退避重试；实例持有 HttpClient（可注入 handler 供测试），Async 方法全程 ConfigureAwait(False)。
│   ├── SearchWebTool.vb       # [NEW] search_web 工具。Public Class SearchWebTool，构造 New(sandbox) 与 New(sandbox, client)（后者供测试/宿主注入客户端）；入口 Public Function search_web(query, count As Double=10, ori_question, localization, need_content As Boolean=False) As String，带 Description/ExportAPI/Argument 属性；校验 query 1-128 非空白、count 夹取 1-50；解析 results 渲染文本报告（标题/URL/站点/日期/权威分/摘要，need_content 时附截断的 content）；无 key、HTTP 错误均以 Error: 前缀文本返回。
│   └── WebFetchTool.vb        # [NEW] web_fetch 工具。Public Class WebFetchTool，同样双构造；入口 Public Function web_fetch(url) As String；校验 url ≤8192、http/https scheme、有 host、无 userinfo；解析 title/content 返回 Markdown；正文超 MaxFetchChars 时截断并溢出到 .harness/webfetch/（ArtifactPath+Authorize 模式）。
├── Sandbox.vb                 # [MODIFY] ToolRegistry 增加 ("search_web", GetType(Tools.Web.SearchWebTool)) 与 ("web_fetch", GetType(Tools.Web.WebFetchTool)) 两条；新增 Public Property WebApiKey As String 与 WebApiBaseUrl As String（可写、默认 Nothing，留空即走环境变量），供宿主注入 DeepSeek 凭据。
└── test/
    ├── WebToolsSelfTest.vb    # [NEW] 离线自测（Friend Module WebToolsSelfTest + RunAll）。桩 HttpMessageHandler 脚本化返回：正常搜索结果/空结果/need_content 正文、fetch Markdown/超长正文溢出落盘、429 后成功、401 错误映射、缺 key 提示、参数与 URL 校验错误；用真实 Sandbox(FullControls) 驱动，HARNESS_KEEP_WEBTOOLS=1 保留目录。
    └── Program.vb             # [MODIFY] Main 的 Select Case 增加 Case "--webtools" 返回 WebToolsSelfTest.RunAll()；默认全量套件追加 webTools 结果与汇总行；--help 用法文本补充说明。
```

## Key Code Structures

仅列最关键的公开契约（VB 签名，接口级）：

```
' Tools/Web/DeepSeekWebClient.vb
Public Class DeepSeekWebClient
    Public Const DefaultBaseUrl As String = "https://api.deepseek.com"

    Public Sub New(apiKey As String, baseUrl As String,
                   Optional handler As System.Net.Http.HttpMessageHandler = Nothing)

    Public Function SearchAsync(query As String, count As Integer,
                                oriQuestion As String, localization As String,
                                needContent As Boolean) As Task(Of String)

    Public Function FetchAsync(url As String) As Task(Of String)
End Class

Public Class DeepSeekWebException : Inherits Exception
    Public ReadOnly Property StatusCode As Integer
End Class
```

```
' Tools/Web/SearchWebTool.vb 与 Tools/Web/WebFetchTool.vb（同构双构造）
Public Class SearchWebTool
    Public Sub New(sandbox As Sandbox)
    Public Sub New(sandbox As Sandbox, client As DeepSeekWebClient)

    <Description("...")>
    <ExportAPI("search_web")>
    Public Function search_web(query As String,
                               Optional count As Double = 10,
                               Optional ori_question As String = Nothing,
                               Optional localization As String = Nothing,
                               Optional need_content As Boolean = False) As String
End Class
```

## Implementation Notes

- **VB 陷阱**：`next/Step/Call/error/Index/Failure` 不得作标识符；XML 注释不得含 `--`；局部变量避开 `file/path/error`；数字参数用 Double（与现有工具一致，模型侧传整数亦可）；字符串插值用 `$"..."`。
- **防止回归**：Sandbox.vb 仅追加两条注册记录与两个属性，不改动既有逻辑；`Activator.CreateInstance(GetType(T), New Object(){Me})` 按参数个数匹配单参构造，双构造不影响注册。
- **安全**：API Key 不写入任何日志/产物；错误信息不回显完整响应体（截断到约 500 字符）；URL 校验拒绝非 http(s) 与携带凭据的 URL，降低 SSRF 面。
- **性能**：客户端实例随工具实例创建（每沙箱一个 HttpClient），避免 per-call 新建导致套接字耗尽；重试仅限可重试状态码；search 结果条数与 content 长度上限防止撑爆模型上下文。
- **日志规范**：复用 wsLog 自动包装，不新增日志代码；网络异常消息可直接作为工具结果返回（Error: 前缀），不打印堆栈到控制台。