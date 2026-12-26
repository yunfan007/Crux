using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Crux.Core;
using Crux.Models;
using Crux.Storage;

namespace Crux.Api;

/// <summary>
/// 请求方言。内置端点（llama.cpp）认 top_k/min_p/repeat_penalty/think；
/// 远程 OpenAI 兼容端点收到未知字段会直接 400，所以两边不能共用同一份请求体。
/// </summary>
public static class ApiProtocols
{
    public const string Local = "local";
    public const string OpenAi = "openai";

    public static string For(ConnectionSettings conn) =>
        conn != null && conn.Mode == "remote" ? OpenAi : Local;

    public static bool IsLocal(string protocol) => !string.Equals(protocol, OpenAi, StringComparison.OrdinalIgnoreCase);
}

/// <summary>端点解析与请求头构造。</summary>
public sealed class EndpointResolver
{
    private readonly TuiProjectConfig _config;

    public EndpointResolver(TuiProjectConfig config)
    {
        _config = config;
    }

    public string Host => _config.Host;

    /// <summary>内置端点端口优先级：LocalPort &gt; 命令行 Port &gt; 配置 port &gt; 8080。</summary>
    public int ResolvePort(ConnectionSettings conn, int launchPort)
    {
        if (conn != null && conn.LocalPort > 0) return conn.LocalPort;
        if (launchPort > 0) return launchPort;
        if (_config.Port > 0) return _config.Port;
        return 8080;
    }

    /// <summary>返回不带尾部斜杠的 API 根（含 /v1）。</summary>
    public string ApiRoot(ConnectionSettings conn, int launchPort)
    {
        conn ??= new ConnectionSettings();
        if (conn.Mode == "remote")
        {
            string url = (conn.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            // 用户常填 https://api.deepseek.com 这类根地址；按 OpenAI 惯例补 /v1（已含则不重复）。
            if (url.Length > 0 && !url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                && !url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                url += "/v1";
            return url;
        }
        int port = ResolvePort(conn, launchPort);
        return $"http://{_config.Host}:{port}/v1";
    }

    public string DisplayAddress(ConnectionSettings conn, int launchPort)
    {
        if (conn != null && conn.Mode == "remote" && !string.IsNullOrWhiteSpace(conn.BaseUrl))
            return conn.BaseUrl.TrimEnd('/');
        return $"http://{_config.Host}:{ResolvePort(conn, launchPort)}";
    }

    /// <summary>密钥来源：远程用连接里的 Key，空则读环境变量。</summary>
    public string ResolveKey(ConnectionSettings conn)
    {
        if (conn == null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(conn.ApiKey)) return conn.ApiKey.Trim();
        if (conn.Mode != "remote") return string.Empty;
        return Environment.GetEnvironmentVariable("LLAMA_TUI_API_KEY")
               ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
               ?? string.Empty;
    }

    /// <summary>密钥掩码：(空) / **** / 前4…后4。</summary>
    public static string MaskKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return "(空)";
        if (key.Length <= 8) return "****";
        return key.Substring(0, 4) + "…" + key.Substring(key.Length - 4);
    }

    public static void ApplyAuth(HttpRequestMessage req, string key)
    {
        if (!string.IsNullOrEmpty(key))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>
    /// 由 API 根拼出 /models 地址。用户把完整补全地址（…/chat/completions）填进 API 地址时，
    /// 先剥掉这一段再拼 /models，否则会请求成 …/chat/completions/models 而 404。
    /// </summary>
    public static string ModelsUrl(string apiRoot)
    {
        string root = (apiRoot ?? string.Empty).Trim().TrimEnd('/');
        const string completions = "/chat/completions";
        if (root.EndsWith(completions, StringComparison.OrdinalIgnoreCase))
            root = root.Substring(0, root.Length - completions.Length).TrimEnd('/');
        return root + "/models";
    }
}

/// <summary>
/// 统一的 HTTP 客户端工厂：禁用默认超时，改由取消令牌控制（流式请求可长期挂起）。
/// 连接池与解压在这里一次配好，避免每个请求各自协商、各自开连接。
/// </summary>
public static class HttpFactory
{
    public static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            // /models 这类 JSON 响应体不小，开解压能省一半流量；SSE 本身一般不压缩，无副作用。
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            // 连接建不起来时尽快失败，不要把 30 分钟的整体超时耗在握手阶段。
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // 版本从程序集读，避免又出现写死的 1.0 与服务端日志对不上。
        string version = typeof(ChatClient).Assembly.GetName().Version?.ToString(3) ?? "dev";
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Crux-TUI/" + version);
        return client;
    }
}

/// <summary>
/// 聊天 API 客户端：SSE 解析、工具调用聚合、错误码映射。
/// </summary>
public sealed class ChatClient
{
    private readonly HttpClient _http;
    private readonly EndpointResolver _endpoints;
    private readonly LogService _log;

    public ChatClient(HttpClient http, EndpointResolver endpoints, LogService log)
    {
        _http = http;
        _endpoints = endpoints;
        _log = log;
    }

    /// <summary>
    /// 请求轨迹钩子：只在调试模式打开时非空，由 DebugSession 接管写入。
    /// 只记模型、消息条数、状态码、首帧与结束原因，不记密钥、不记正文。
    /// </summary>
    public Action<string> Trace { get; set; }

    private void Note(string text)
    {
        try { Trace?.Invoke(text); }
        catch { /* 轨迹写入失败不影响请求 */ }
    }

    public sealed class ChatRequest
    {
        public string ApiRoot { get; set; }
        public string ApiKey { get; set; }
        public string Model { get; set; }
        public List<object> Messages { get; set; } = new();
        public SamplingSettings Sampling { get; set; } = new();
        public string Thinking { get; set; } = ThinkingModes.Auto;
        public string ExtraJson { get; set; }
        public List<object> Tools { get; set; }
        public int TimeoutMin { get; set; } = 30;

        /// <summary>请求方言，见 <see cref="ApiProtocols"/>。默认按内置端点处理，保持旧行为。</summary>
        public string Protocol { get; set; } = ApiProtocols.Local;

        /// <summary>连接失败与 429/5xx 的自动重试次数（不含首次）。只重试还没产出任何内容的请求。</summary>
        public int MaxRetries { get; set; } = 2;
    }

    public abstract record StreamEvent;
    public sealed record DeltaEvent(string Text) : StreamEvent;
    public sealed record ReasoningEvent(string Text) : StreamEvent;
    public sealed record ToolCallEvent(string Id, string Name, string Arguments) : StreamEvent;
    public sealed record UsageEvent(int PromptTokens, int CompletionTokens) : StreamEvent;
    public sealed record DoneEvent(string FinishReason) : StreamEvent;

    /// <summary>
    /// 发起流式请求并按事件回调。异常统一映射为 TuiError：不可达 E1001、非 2xx E1002、
    /// 流解析异常 E3001（调用方保留已收内容）。
    /// </summary>
    public async Task StreamAsync(ChatRequest req, Action<StreamEvent> onEvent, CancellationToken ct)
    {
        string url = BuildEndpoint(req.ApiRoot);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(req.TimeoutMin, 1, 240)));

        string bodyJson = BuildBody(req);
        Note($"→ POST {url} model={req.Model} msgs={req.Messages?.Count ?? 0} body={bodyJson.Length}B " +
             $"tools={(req.Tools?.Count ?? 0)} think={req.Thinking} proto={req.Protocol} timeout={req.TimeoutMin}min");

        // 连接失败与 429/5xx 在这里重试：此时一个字节都还没吐给界面，重试不会造成内容重复。
        using var resp = await SendWithRetryAsync(url, req, bodyJson, HttpCompletionOption.ResponseHeadersRead,
            "text/event-stream", timeout.Token, ct).ConfigureAwait(false);
        Note($"← {(int)resp.StatusCode} {resp.StatusCode} {resp.Content.Headers.ContentType?.MediaType}");

        // 部分网关忽略 stream:true，直接回 200 + application/json 的完整补全。照常按 SSE 读时
        // 每一行都不以 data: 开头，会被静默当成空回答；这里识别内容类型并把 JSON 转成同样的事件序列。
        string mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            string bodyText;
            try
            {
                bodyText = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw new TuiError("E3001", "流中断", "读取超时");
            }
            catch (IOException ex)
            {
                throw new TuiError("E3001", "流中断", ex.Message);
            }
            Note("… 非流式 JSON 响应");
            foreach (var ev in ParseNonStreamingEvents(bodyText)) onEvent(ev);
            return;
        }

        using (var stream = await OpenStreamAsync(resp, timeout.Token, ct).ConfigureAwait(false))
        using (var reader = new StreamReader(stream, Encoding.UTF8, false, 8192))
        {
            var pending = new Dictionary<int, ToolCall>();
            bool gotFinish = false;
            bool firstFrame = true;
            var think = new ThinkTagFilter();
            void EmitContent(string text)
            {
                var split = think.Feed(text);
                if (split.Visible.Length > 0) onEvent(new DeltaEvent(split.Visible));
                if (split.Reasoning.Length > 0) onEvent(new ReasoningEvent(split.Reasoning));
            }
            void FlushContent()
            {
                var split = think.Flush();
                if (split.Visible.Length > 0) onEvent(new DeltaEvent(split.Visible));
                if (split.Reasoning.Length > 0) onEvent(new ReasoningEvent(split.Reasoning));
            }
            try
            {
                string line;
                // 传 timeout.Token：用户中断或超时都能立刻打断阻塞中的读取，避免“停止生成”卡死。
                while ((line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false)) != null)
                {
                    if (line.Length == 0) continue;
                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        // 漏标 Content-Type 又忽略 stream:true 的网关：首行就是一整段 JSON，按非流式补全解析。
                        if (line.TrimStart().StartsWith("{", StringComparison.Ordinal))
                        {
                            string rest = await reader.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                            Note("… 非流式 JSON 响应（未标 Content-Type）");
                            foreach (var ev in ParseNonStreamingEvents(line + rest)) onEvent(ev);
                            gotFinish = true;
                            break;
                        }
                        continue;
                    }
                    string payload = line.Substring(5).Trim();
                    if (payload.Length == 0) continue;
                    if (firstFrame)
                    {
                        firstFrame = false;
                        Note("… 首帧 " + DescribeFrame(payload));
                    }
                    if (payload == "[DONE]")
                    {
                        // 有些兼容实现只发 [DONE] 不发 finish_reason，这里也要冲刷未提交的工具调用。
                        FlushContent();
                        FlushToolCalls(pending, onEvent);
                        Note("… 结束 [DONE]");
                        onEvent(new DoneEvent("stop"));
                        gotFinish = true;
                        break;
                    }

                    JsonDocument doc;
                    try
                    {
                        doc = JsonDocument.Parse(payload);
                    }
                    catch (JsonException)
                    {
                        throw new TuiError("E3001", "流中断", "非法的流式 JSON");
                    }

                    using (doc)
                    {
                        var root = doc.RootElement;
                        // 部分网关/服务端在 SSE 中单独下发 {"error":{...}}（如上下文超限、限流、模型不存在）。
                        // 早期实现只找 choices，会把它当空帧忽略，最后表现为“模型返回了空回答”，掩盖真实原因。
                        ThrowIfError(root);
                        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        {
                            onEvent(new UsageEvent(
                                ReadUsage(usage, "prompt_tokens", "input_tokens"),
                                ReadUsage(usage, "completion_tokens", "output_tokens")));
                        }
                        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) continue;
                        var choice = choices[0];
                        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                        {
                            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                            {
                                string text = content.GetString();
                                if (!string.IsNullOrEmpty(text)) EmitContent(text);
                            }
                            // 推理模型的思考过程：优先 reasoning_content，缺失时才用 reasoning，
                            // 避免同一帧两个字段都存在时思考内容翻倍。
                            string reasoningKey =
                                delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String ? "reasoning_content"
                                : delta.TryGetProperty("reasoning", out var rr) && rr.ValueKind == JsonValueKind.String ? "reasoning"
                                : null;
                            if (reasoningKey != null && delta.TryGetProperty(reasoningKey, out var reason))
                            {
                                string rtext = reason.GetString();
                                if (!string.IsNullOrEmpty(rtext)) onEvent(new ReasoningEvent(rtext));
                            }
                            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                            {
                                int position = 0;
                                foreach (var call in calls.EnumerateArray())
                                {
                                    // 有些兼容端点不下发 index，此时按数组顺序编号，避免多个调用都挤进 0 号槽。
                                    int index = call.TryGetProperty("index", out _) ? ReadInt(call, "index") : position;
                                    position++;
                                    if (!pending.TryGetValue(index, out var acc))
                                    {
                                        acc = new ToolCall();
                                        pending[index] = acc;
                                    }
                                    if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                                        acc.Id = id.GetString();
                                    if (call.TryGetProperty("function", out var fn))
                                    {
                                        if (fn.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String)
                                            acc.Name = nm.GetString();
                                        if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                                            acc.Arguments = (acc.Arguments ?? string.Empty) + args.GetString();
                                    }
                                }
                            }
                        }
                        if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                        {
                            FlushContent();
                            FlushToolCalls(pending, onEvent);
                            Note("… 结束 finish=" + (fr.GetString() ?? "stop"));
                            onEvent(new DoneEvent(fr.GetString() ?? "stop"));
                            gotFinish = true;
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // 用户主动中断，交回上层标记 interrupted
            }
            catch (OperationCanceledException)
            {
                throw new TuiError("E3001", "流中断", "读取超时");
            }
            catch (IOException ex)
            {
                // 网络在流中途断开：按"流中断"上报，让上层按候选模型回退。
                throw new TuiError("E3001", "流中断", ex.Message);
            }

            // 流正常结束但未收到 finish_reason/[DONE] 时兜底冲刷思考尾巴与工具调用。
            // 同时补发 DoneEvent：部分自建网关只关连接不写 [DONE]，不补发会让上层拿不到正常结束信号。
            if (!gotFinish)
            {
                FlushContent();
                FlushToolCalls(pending, onEvent);
                Note("… 连接关闭，按 stop 结束");
                onEvent(new DoneEvent("stop"));
            }
        }
    }

    /// <summary>
    /// 打开响应流：响应头已到、正文流建立前仍可能超时或被取消，这里统一映射成 E3001，
    /// 避免裸 OperationCanceledException 冒到最外层变成 E9001。
    /// </summary>
    private static async Task<Stream> OpenStreamAsync(HttpResponseMessage resp, CancellationToken token, CancellationToken userToken)
    {
        try
        {
            return await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new TuiError("E3001", "流中断", "读取超时");
        }
        catch (IOException ex)
        {
            throw new TuiError("E3001", "流中断", ex.Message);
        }
    }

    /// <summary>
    /// 发送请求并按需退避重试。只处理"还没开始流式输出"的失败：
    /// 连接失败、超时前的握手错误、429/5xx。成功响应原样返回，由调用方负责释放。
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(string url, ChatRequest req, string bodyJson,
        HttpCompletionOption completion, string accept, CancellationToken token, CancellationToken userToken)
    {
        int retries = Math.Clamp(req.MaxRetries, 0, 3);
        for (int attempt = 0; ; attempt++)
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, url);
            EndpointResolver.ApplyAuth(msg, req.ApiKey);
            msg.Headers.Accept.Clear();
            msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            msg.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(msg, completion, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (userToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // 这里的 token 是带整体期限的链接令牌：一旦超时触发就已永久取消，
                // 继续重试只会立刻再抛一次，所以直接映射成超时错误。
                _ = ex;
                throw new TuiError("E1001", "连接失败", "请求超时", "检查端点与网络后重试", transient: true);
            }
            catch (HttpRequestException ex)
            {
                Note("!! 连接失败 " + ex.Message);
                // "连接被拒绝"意味着端点根本没起来，再试两次只是把 2 秒的拒绝拖成 7 秒。
                if (attempt < retries && !token.IsCancellationRequested && IsRetryableTransport(ex))
                {
                    Note($"!! 重试 {attempt + 1}/{retries}");
                    await BackoffAsync(attempt, null, token).ConfigureAwait(false);
                    continue;
                }
                throw new TuiError("E1001", "连接失败", ex.Message, "检查连接配置（Ctrl+G）后重连", transient: IsRetryableTransport(ex));
            }

            if (resp.IsSuccessStatusCode) return resp;

            string body = string.Empty;
            try { body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false); }
            catch { /* 读取错误响应体失败时用状态码兜底 */ }
            var retryAfter = resp.Headers.RetryAfter;
            int status = (int)resp.StatusCode;
            resp.Dispose();

            if (TuiError.IsTransientStatus(status) && attempt < retries && !token.IsCancellationRequested)
            {
                Note($"!! HTTP {status}，重试 {attempt + 1}/{retries}");
                await BackoffAsync(attempt, retryAfter, token).ConfigureAwait(false);
                continue;
            }

            Note($"!! HTTP {status} " + Truncate(body, 120));
            throw TuiError.Http(status, $"HTTP {status} {Truncate(body, 160)}");
        }
    }

    /// <summary>
    /// 判断传输层失败值不值得重试。连接被拒绝 / 主机不存在 / 网络不可达属于"配置或环境问题"，
    /// 立刻重试只会拖长失败时间；连接被重置、TLS 握手失败这类才可能是瞬时的。
    /// </summary>
    private static bool IsRetryableTransport(HttpRequestException ex)
    {
        if (ex.InnerException is System.Net.Sockets.SocketException se)
            return se.SocketErrorCode is not (
                System.Net.Sockets.SocketError.ConnectionRefused or
                System.Net.Sockets.SocketError.HostNotFound or
                System.Net.Sockets.SocketError.HostUnreachable or
                System.Net.Sockets.SocketError.NetworkUnreachable or
                System.Net.Sockets.SocketError.NoData or
                System.Net.Sockets.SocketError.AddressNotAvailable);
        return true;
    }

    /// <summary>
    /// 指数退避 + 抖动；服务端给了 Retry-After 且不超过 10 秒就照办。
    /// 取消时不抛异常：调用方循环头会重新检查取消状态。
    /// </summary>
    private async Task BackoffAsync(int attempt, RetryConditionHeaderValue retryAfter, CancellationToken ct)
    {
        TimeSpan delay = TimeSpan.Zero;
        if (retryAfter?.Delta is { } delta) delay = delta;
        else if (retryAfter?.Date is { } date) delay = date - DateTimeOffset.Now;
        if (delay <= TimeSpan.Zero || delay > TimeSpan.FromSeconds(10))
            delay = TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt) + Random.Shared.Next(0, 250));
        Note($"… 退避 {delay.TotalMilliseconds:0}ms");
        try { await Task.Delay(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* 调用方继续检查取消状态 */ }
    }

    /// <summary>首帧只记字段名，避免把回答内容写进轨迹文件。</summary>
    private static string DescribeFrame(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "（非对象）";
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name).Take(6);
            return "keys=" + string.Join(",", names);
        }
        catch (JsonException)
        {
            return $"（非 JSON，{payload.Length}B）";
        }
    }

    private static void FlushToolCalls(Dictionary<int, ToolCall> pending, Action<StreamEvent> onEvent)
    {
        if (pending.Count == 0) return;
        foreach (var kv in pending.OrderBy(k => k.Key))
        {
            onEvent(new ToolCallEvent(
                string.IsNullOrEmpty(kv.Value.Id) ? $"call_{kv.Key}" : kv.Value.Id,
                kv.Value.Name ?? "unknown",
                kv.Value.Arguments ?? "{}"));
        }
        pending.Clear();
    }

    /// <summary>
    /// 把非流式的 OpenAI 兼容补全响应（choices[0].message）转成与 SSE 相同的事件序列，
    /// 供忽略 stream:true 的网关使用。error 对象转成 E1002，非法 JSON 转成 E3001。
    /// </summary>
    public static List<StreamEvent> ParseNonStreamingEvents(string body)
    {
        var events = new List<StreamEvent>();
        if (string.IsNullOrWhiteSpace(body)) return events;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new TuiError("E3001", "流中断", "端点未返回 SSE 流，且正文不是合法 JSON");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return events;
            ThrowIfError(root);
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                events.Add(new UsageEvent(
                    ReadUsage(usage, "prompt_tokens", "input_tokens"),
                    ReadUsage(usage, "completion_tokens", "output_tokens")));
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return events;

            var choice = choices[0];
            string finish = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString() ?? "stop" : "stop";
            if (choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                string reasoning = null;
                if (message.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String) reasoning = rc.GetString();
                else if (message.TryGetProperty("reasoning", out var rr) && rr.ValueKind == JsonValueKind.String) reasoning = rr.GetString();
                string content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var split = ThinkTags.Split(content ?? string.Empty, reasoning);
                if (!string.IsNullOrEmpty(split.Reasoning)) events.Add(new ReasoningEvent(split.Reasoning));
                if (!string.IsNullOrEmpty(split.Content)) events.Add(new DeltaEvent(split.Content));
                if (message.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    int position = 0;
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object) { position++; continue; }
                        string id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idEl.GetString())
                            ? idEl.GetString() : "call_" + position;
                        string name = "unknown", args = "{}";
                        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            if (fn.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nm.GetString()))
                                name = nm.GetString();
                            if (fn.TryGetProperty("arguments", out var ar))
                                args = ar.ValueKind == JsonValueKind.String ? (ar.GetString() ?? "{}") : ar.GetRawText();
                        }
                        events.Add(new ToolCallEvent(id, name, args));
                        position++;
                    }
                }
            }
            events.Add(new DoneEvent(finish));
            return events;
        }
    }

    /// <summary>若响应体带 error 对象/字符串则抛出 E1002，供 SSE 帧、非流式与 CompleteAsync 共用。</summary>
    private static void ThrowIfError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (!root.TryGetProperty("error", out var err) || err.ValueKind == JsonValueKind.Null) return;
        string detail = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String
            ? em.GetString()
            : err.ValueKind == JsonValueKind.String ? err.GetString() : err.GetRawText();
        throw new TuiError("E1002", "HTTP 错误", "端点返回错误：" + (detail ?? "未知错误"), "检查端点地址与模型（Ctrl+K 面板·刷新模型）");
    }

    private static int ReadInt(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s)) return s;
        }
        return 0;
    }

    /// <summary>读取用量字段，兼容 OpenAI 的 prompt/completion_tokens 与 input/output_tokens 两种命名。</summary>
    private static int ReadUsage(JsonElement usage, string primary, string fallback)
    {
        int n = ReadInt(usage, primary);
        return n > 0 ? n : ReadInt(usage, fallback);
    }

    /// <summary>非流式补全，供 model 分类与回答校验等内部调用。</summary>
    public async Task<string> CompleteAsync(ChatRequest req, CancellationToken ct)
    {
        string url = BuildEndpoint(req.ApiRoot);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(req.TimeoutMin, 1, 240)));

        string body = BuildBody(req, stream: false);
        Note($"→ POST {url} model={req.Model} msgs={req.Messages?.Count ?? 0} body={body.Length}B stream=off proto={req.Protocol}");

        using var resp = await SendWithRetryAsync(url, req, body, HttpCompletionOption.ResponseContentRead,
            "application/json", timeout.Token, ct).ConfigureAwait(false);

        try
        {
            // 读正文同样受整体超时约束，必须包在 try 里：早期版本放在 try 外，
            // 超时/取消会以裸 OperationCanceledException 抛出，被最外层当成 E9001 未知错误。
            string text = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            // 有些网关把鉴权/额度/模型错误以 HTTP 200 + {"error":{...}} 返回；不检查会被当成空回答。
            ThrowIfError(root);
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return string.Empty;
            if (!choices[0].TryGetProperty("message", out var message)) return string.Empty;
            return message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 用户主动取消，不能伪装成超时
        }
        catch (OperationCanceledException)
        {
            throw new TuiError("E1001", "连接失败", "请求超时", "检查端点与网络后重试", transient: true);
        }
        catch (JsonException)
        {
            throw new TuiError("E3001", "响应解析失败", "服务端返回了非预期的 JSON 结构");
        }
        catch (IOException ex)
        {
            // 响应头已到、读正文时连接被重置会抛 IOException，不包住会冒成 E9001 未知错误
            throw new TuiError("E3001", "响应中断", ex.Message, "检查网络后重试");
        }
    }

    /// <summary>
    /// 请求体构造：采样参数按 OpenAI 兼容字段名输出，思考参数与 ExtraJson 合并。
    /// llama.cpp 专有字段（top_k/min_p/repeat_penalty/think）只在本地方言下发送，
    /// 远程 OpenAI 兼容端点收到未知字段会直接 400——那不是"兼容"，是请求被拒。
    /// </summary>
    public static string BuildBody(ChatRequest req, bool stream = true)
    {
        bool local = ApiProtocols.IsLocal(req.Protocol);
        var body = new Dictionary<string, object>
        {
            ["model"] = req.Model,
            ["messages"] = req.Messages,
            ["stream"] = stream
        };
        var s = req.Sampling ?? new SamplingSettings();
        body["temperature"] = Math.Round(s.Temp, 3);
        body["top_p"] = Math.Round(s.TopP, 3);
        if (local)
        {
            body["top_k"] = s.TopK;
            body["min_p"] = Math.Round(s.MinP, 3);
            body["repeat_penalty"] = Math.Round(s.RepeatPenalty, 3);
        }
        if (s.MaxTokens > 0) body["max_tokens"] = s.MaxTokens;

        if (req.Tools is { Count: > 0 })
        {
            body["tools"] = req.Tools;
            body["tool_choice"] = "auto";
        }

        // 思考参数由 Thinking 模式决定，优先级高于 ExtraJson（防止 think:false 静默关掉强制思考）。
        if (local)
        {
            if (req.Thinking == ThinkingModes.On)
            {
                body["reasoning_effort"] = "medium";
                body["think"] = true;
            }
            else if (req.Thinking == ThinkingModes.Off)
            {
                body["think"] = false;
            }
        }

        var extra = ParseExtra(req.ExtraJson);
        // 核心字段由程序控制，禁止 ExtraJson 覆盖（否则 stream:false 会让 SSE 拿不到数据）。
        var reserved = new List<string>
        {
            "model", "messages", "stream", "tools", "tool_choice", "temperature", "top_p", "max_tokens"
        };
        // 本地方言下这些字段已经由程序写死；远程方言反而不发，留给 ExtraJson 按端点能力补。
        if (local) reserved.AddRange(new[] { "top_k", "min_p", "repeat_penalty", "think", "reasoning_effort" });
        foreach (var kv in extra)
            if (!reserved.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) body[kv.Key] = kv.Value;
        return JsonSerializer.Serialize(body, JsonConfig.Compact);
    }

    internal static Dictionary<string, object> ParseExtra(string extraJson)
    {
        var result = new Dictionary<string, object>();
        if (string.IsNullOrWhiteSpace(extraJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(extraJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var p in doc.RootElement.EnumerateObject())
                result[p.Name] = JsonSerializer.Deserialize<object>(p.Value.GetRawText(), JsonConfig.Compact);
        }
        catch (JsonException)
        {
            // 非法 JSON 已在连接面板拦截；此处静默忽略，保证请求不因此中断
        }
        return result;
    }

    public static bool IsValidJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 拼接 chat/completions 地址。地址为空或不是 http/https 时直接给可执行的提示，
    /// 而不是让 HttpClient 抛一句"无效的 URI"。
    /// </summary>
    private static string BuildEndpoint(string apiRoot)
    {
        string root = (apiRoot ?? string.Empty).Trim().TrimEnd('/');
        if (root.Length == 0)
            throw TuiError.Connect("未配置端点地址：内置端点未启动，或远程地址为空");
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw TuiError.Connect($"端点地址无效：{root}（需要以 http:// 或 https:// 开头）");
        // 用户直接粘贴完整补全地址时不要再拼一次，否则会变成 …/chat/completions/chat/completions。
        if (root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return root;
        return root + "/chat/completions";
    }

    /// <summary>轻量连通性探测：GET /models，返回是否 2xx。用于状态栏与低频轮询。</summary>
    public async Task<bool> HttpProbeAsync(string apiRoot, string apiKey, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, EndpointResolver.ModelsUrl(apiRoot));
        EndpointResolver.ApplyAuth(msg, apiKey);
        using var resp = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    private static string Truncate(string text, int max) => TextWidth.Limit(text, max);
}
