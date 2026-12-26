using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Crux.Api;
using Crux.Core;
using Crux.App;
using Crux.Models;
using Crux.Tools;

namespace Crux.Debug;

/// <summary>一次批量调试的运行参数。模型与并发都可以在命令行或工作台里临时指定。</summary>
public sealed class DebugRunOptions
{
    public string Model { get; set; }
    public int Concurrency { get; set; } = 1;
    public int TimeoutSec { get; set; } = 120;
    public int ToolRounds { get; set; } = 3;
    public bool StopOnFail { get; set; }
    public string TagFilter { get; set; }
    public string Note { get; set; }
    /// <summary>用例没有自带 system 时，用这个全局系统提示覆盖（A/B 对比提示词用）。</summary>
    public string SystemOverride { get; set; }
    /// <summary>
    /// 显式放行的中危工具名（默认空 = 只跑常规工具）。高危永不执行，名单对它无效。
    /// 名单是"操作员已知情"的凭据：放行后执行时 Approved 置 true，与交互审批链语义一致。
    /// </summary>
    public HashSet<string> AllowTools { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>是否把结果落盘。影子请求（/t prompt）置 false，只回显不产生运行目录。</summary>
    public bool Persist { get; set; } = true;
}

/// <summary>单条用例的执行结果（含断言失败原因与工具轨迹）。</summary>
public sealed class DebugCaseResult
{
    public string CaseId { get; set; }
    public string Title { get; set; }
    public string Model { get; set; }
    public string Tags { get; set; }
    public int Index { get; set; }
    public int Repeat { get; set; } = 1;
    public bool Ok { get; set; }
    public string Answer { get; set; } = string.Empty;
    public string Reasoning { get; set; } = string.Empty;
    public string Error { get; set; }
    public int LatencyMs { get; set; }
    public int FirstTokenMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int Chars { get; set; }
    public int Tokens { get; set; }
    public List<string> Failures { get; set; } = new();
    public List<string> ToolTrace { get; set; } = new();

    public string Display => string.IsNullOrWhiteSpace(Title) ? CaseId : $"{CaseId} · {Title}";
}

/// <summary>一次运行的汇总：元信息 + 全部结果 + 落盘路径。</summary>
public sealed class DebugRunSummary
{
    public string RunId { get; set; }
    public string Directory { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public string Operator { get; set; }
    public string CaseFile { get; set; }
    public string Model { get; set; }
    public string Note { get; set; }
    public bool Cancelled { get; set; }
    public List<DebugCaseResult> Results { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string ResultsPath { get; set; }
    public string ReportPath { get; set; }
    public string TranscriptPath { get; set; }

    public int Total => Results.Count;
    public int Passed => Results.Count(r => r.Ok);
    public int Failed => Results.Count(r => !r.Ok);
    public int TotalTokens => Results.Sum(r => r.Tokens);
    public double AvgLatencyMs => Results.Count == 0 ? 0 : Results.Average(r => r.LatencyMs);
    public TimeSpan Duration => FinishedAt - StartedAt;
    public double PassRate => Total == 0 ? 0 : Passed * 100.0 / Total;

    /// <summary>延迟分布：平均值会被长尾拉偏，批量调优更该看 p50 / p95。</summary>
    public int PercentileLatency(double p) => Percentile(Results.Select(r => r.LatencyMs), p);
    public int PercentileFirstToken(double p) => Percentile(Results.Where(r => r.FirstTokenMs > 0).Select(r => r.FirstTokenMs), p);
    public int MaxLatencyMs => Results.Count == 0 ? 0 : Results.Max(r => r.LatencyMs);

    /// <summary>最近邻法取分位数：样本很少时也不会给出"平均值冒充 p95"的结果。</summary>
    public static int Percentile(IEnumerable<int> values, double p)
    {
        var sorted = values.Where(v => v >= 0).OrderBy(v => v).ToList();
        if (sorted.Count == 0) return 0;
        double rank = Math.Clamp(p, 0, 1) * (sorted.Count - 1);
        int index = (int)Math.Round(rank, MidpointRounding.AwayFromZero);
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    /// <summary>按标签聚合的通过率，用来定位"哪一类用例被改坏了"。</summary>
    public List<(string Tag, int Total, int Passed)> ByTag()
    {
        var rows = new List<(string, int, int)>();
        var tags = Results.SelectMany(TagsOf).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            var subset = Results.Where(r => TagsOf(r).Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
            rows.Add((tag, subset.Count, subset.Count(r => r.Ok)));
        }
        var untagged = Results.Where(r => TagsOf(r).Length == 0).ToList();
        if (untagged.Count > 0) rows.Add(("(无标签)", untagged.Count, untagged.Count(r => r.Ok)));
        return rows;
    }

    private static string[] TagsOf(DebugCaseResult r) =>
        (r.Tags ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToArray();
}

public sealed class DebugProgress
{
    public int Done { get; init; }
    public int Total { get; init; }
    public DebugCaseResult Last { get; init; }

    public string Text =>
        Last == null
            ? $"批量调试 0/{Total}"
            : $"{Done}/{Total} · {(Last.Ok ? "通过" : "失败")} · {Last.CaseId}";
}

/// <summary>
/// <summary>
/// 批量内容调试执行器：逐条（或按并发）把用例发给模型，收集正文、耗时与用量，
/// 按用例断言判定通过与否，最后落盘 JSON / Markdown / 完整对话三份结果。
/// 运行在后台线程，不触碰当前会话，也不写会话 JSON。
/// </summary>
public sealed class DebugRunner
{
    private readonly TuiContext _ctx;
    // 构造发生在 UI 线程：把随会话变化、可能被设置面板原地修改的连接与采样先克隆成快照，
    // 后台批量执行只读快照，避免运行途中改配置造成同一批用例读到前后不一致的端点/参数。
    private readonly ConnectionSettings _conn;
    private readonly SamplingSettings _baseSampling;
    private readonly string _defaultModel;
    private readonly string _fallbackModel;

    public DebugRunner(TuiContext ctx)
    {
        _ctx = ctx;
        _conn = Clone(ctx.Connection) ?? ctx.Connection;
        _baseSampling = ctx.State.Current?.Sampling?.Clone() ?? new SamplingSettings();
        string current = ctx.State.Current?.ModelId;
        _defaultModel = !string.IsNullOrWhiteSpace(current) && !current.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? current : null;
        _fallbackModel = ctx.Models.Entries.FirstOrDefault(m => m.Enabled && !m.IsEmbedding)?.Id;
    }

    private static ConnectionSettings Clone(ConnectionSettings source)
    {
        if (source == null) return null;
        try
        {
            return JsonSerializer.Deserialize<ConnectionSettings>(
                JsonSerializer.Serialize(source, JsonConfig.Options), JsonConfig.Options);
        }
        catch
        {
            return null;   // 快照失败退回实时连接，不影响执行
        }
    }

    public async Task<DebugRunSummary> RunAsync(DebugCaseSet set, DebugRunOptions options,
        IProgress<DebugProgress> progress, CancellationToken ct)
    {
        options ??= new DebugRunOptions();
        var cases = Expand(set, options, out int repeatCount);
        if (cases.Count == 0)
            throw new TuiError("E7002", "没有可执行的用例", "标签筛选后为空", "去掉 tag 过滤或换一个用例文件");

        var summary = new DebugRunSummary
        {
            RunId = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss"),
            StartedAt = DateTimeOffset.Now,
            Operator = _ctx.Debug?.OperatorLabel ?? Environment.UserName,
            CaseFile = set.Path,
            Model = string.IsNullOrWhiteSpace(options.Model) ? _defaultModel : options.Model,
            Note = options.Note,
            Warnings = new List<string>(set.Warnings)
        };
        if (repeatCount > 1) summary.Warnings.Add($"用例含重复执行，共 {cases.Count} 次请求（单条最多 {repeatCount} 次）");
        if (!string.IsNullOrWhiteSpace(options.SystemOverride))
            summary.Warnings.Add($"系统提示被外部参数覆盖（{options.SystemOverride.Length} 字），用例自带的 system 优先");
        if (options.AllowTools.Count > 0)
        {
            var known = new HashSet<string>(_ctx.Tools.All.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            foreach (string name in options.AllowTools.Where(x => !known.Contains(x)).ToList())
                summary.Warnings.Add($"放行名单里的 {name} 不是已注册工具，已忽略");
            var applied = options.AllowTools.Where(known.Contains).ToList();
            if (applied.Count > 0)
                summary.Warnings.Add("显式放行中危工具：" + string.Join("、", applied) + "（高危仍禁止执行）");
        }

        string model = ResolveModel(options.Model);
        summary.Model = model;
        summary.Directory = options.Persist
            ? DebugReport.CreateRunDirectory(_ctx.Paths, summary.RunId, model)
            : null;

        var results = new DebugCaseResult[cases.Count];
        int done = 0;
        using var gate = new SemaphoreSlim(Math.Clamp(options.Concurrency, 1, 8));
        // 多线程读写：用 Interlocked 而不是裸 bool，否则 --stop-on-fail 在并发下可能漏判。
        int stopFlag = 0;
        bool Stopped() => Volatile.Read(ref stopFlag) != 0;

        var tasks = new List<Task>();
        for (int i = 0; i < cases.Count; i++)
        {
            int index = i;
            var (testCase, repeat) = cases[i];
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Stopped() || ct.IsCancellationRequested) return;
                    var result = await RunOneAsync(testCase, repeat, index, model, options, ct).ConfigureAwait(false);
                    results[index] = result;
                    int current = Interlocked.Increment(ref done);
                    progress?.Report(new DebugProgress { Done = current, Total = cases.Count, Last = result });
                    if (options.StopOnFail && !result.Ok) Interlocked.Exchange(ref stopFlag, 1);
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None));
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            summary.Cancelled = true;
        }

        summary.Results = results.Where(r => r != null).ToList();
        summary.FinishedAt = DateTimeOffset.Now;
        summary.Cancelled |= ct.IsCancellationRequested;

        if (options.Persist) DebugReport.WriteAll(_ctx.Paths, summary);
        return summary;
    }

    /// <summary>把用例按 repeat 展开成待执行队列，并按标签过滤。</summary>
    private static List<(DebugCase Case, int Repeat)> Expand(DebugCaseSet set, DebugRunOptions options, out int repeatCount)
    {
        repeatCount = 1;
        var list = new List<(DebugCase, int)>();
        var tag = (options.TagFilter ?? string.Empty).Trim();
        foreach (var c in set.Cases)
        {
            if (tag.Length > 0 && !c.Tags.Any(t => t.Contains(tag, StringComparison.OrdinalIgnoreCase))) continue;
            repeatCount = Math.Max(repeatCount, c.Repeat);
            for (int i = 1; i <= c.Repeat; i++) list.Add((c, i));
        }
        return list;
    }

    private string ResolveModel(string requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && !requested.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return requested;

        if (!string.IsNullOrWhiteSpace(_defaultModel))
            return _defaultModel;

        var fallback = _fallbackModel;
        if (string.IsNullOrWhiteSpace(fallback))
            throw new TuiError("E4001", "没有可用模型", "模型清单为空，无法执行批量调试", "先在连接面板刷新模型，或用 --model 指定模型 Id");
        return fallback;
    }

    private async Task<DebugCaseResult> RunOneAsync(DebugCase testCase, int repeat, int index, string defaultModel,
        DebugRunOptions options, CancellationToken ct)
    {
        var result = new DebugCaseResult
        {
            CaseId = testCase.Id,
            Title = testCase.Title,
            Index = index,
            Repeat = repeat,
            Tags = string.Join(",", testCase.Tags),
            Model = string.IsNullOrWhiteSpace(testCase.Model) ? defaultModel : testCase.Model
        };

        string answer = string.Empty;
        string reasoning = string.Empty;
        var sw = Stopwatch.StartNew();
        int firstTokenMs = 0;
        int promptTokens = 0, completionTokens = 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSec, 5, 900)));

        try
        {
            var conn = _conn;
            var sampling = BuildSampling(testCase);
            var messages = new List<object>();
            string system = !string.IsNullOrWhiteSpace(testCase.System) ? testCase.System : options.SystemOverride;
            if (!string.IsNullOrWhiteSpace(system))
                messages.Add(new Dictionary<string, object> { ["role"] = "system", ["content"] = system });
            messages.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = testCase.Prompt });

            var tools = testCase.Tools ? _ctx.Tools.BuildNativeSchema(ToolSets.All) : null;
            int rounds = 0;
            var native = new List<ToolCall>();

            while (true)
            {
                var request = new ChatClient.ChatRequest
                {
                    ApiRoot = _ctx.ApiRoot(conn),
                    ApiKey = _ctx.ApiKey(conn),
                    Model = result.Model,
                    Messages = messages,
                    Sampling = sampling,
                    Thinking = conn.Thinking,
                    ExtraJson = conn.ExtraJson,
                    Tools = tools,
                    TimeoutMin = Math.Max(1, options.TimeoutSec / 60),
                    Protocol = ApiProtocols.For(conn)
                };

                var raw = new StringBuilder();
                var calls = new List<ToolCall>();
                int roundPrompt = 0, roundCompletion = 0;
                await _ctx.Chat.StreamAsync(request, ev =>
                {
                    switch (ev)
                    {
                        case ChatClient.DeltaEvent d:
                            if (firstTokenMs == 0) firstTokenMs = (int)sw.ElapsedMilliseconds;
                            raw.Append(d.Text);
                            break;
                        case ChatClient.ReasoningEvent r:
                            // 思考模型的首个输出往往是 reasoning 增量而不是正文增量：
                            // 只盯 DeltaEvent 会把首字延迟记成 0 或被前面的思考时间撑大。
                            if (firstTokenMs == 0) firstTokenMs = (int)sw.ElapsedMilliseconds;
                            reasoning += r.Text;
                            break;
                        case ChatClient.ToolCallEvent tc:
                            calls.Add(new ToolCall(tc.Id, tc.Name, tc.Arguments));
                            break;
                        case ChatClient.UsageEvent u:
                            // 每轮先记本轮 usage（同一轮重复上报以最后一次为准），轮末再累加进总用量
                            roundPrompt = u.PromptTokens;
                            roundCompletion = u.CompletionTokens;
                            break;
                    }
                }, timeout.Token).ConfigureAwait(false);
                promptTokens += roundPrompt;
                completionTokens += roundCompletion;

                string text = raw.ToString();
                // 用例开了 tools 才有工具轮；默认只放行只读（Low）工具，中危需 --allow-tools 名单，高危一律跳过并留痕。
                bool toolRound = testCase.Tools && rounds < options.ToolRounds;
                var pending = toolRound ? (calls.Count > 0 ? calls : ToolCallParser.Parse(text)) : new List<ToolCall>();
                if (pending.Count == 0)
                {
                    // 只有最终回答轮计入正文：工具调用轮里的原始调用标记与过渡说明不混进 Answer，
                    // 否则会污染 ExpectJson / 字符数断言，字数与 token 也虚高。
                    answer = string.IsNullOrEmpty(answer) ? text : answer + "\n\n" + text;
                    break;
                }
                rounds++;

                messages.Add(new Dictionary<string, object>
                {
                    ["role"] = "assistant",
                    ["content"] = ToolCallParser.StripTags(text),
                    ["tool_calls"] = pending.Select(c => new Dictionary<string, object>
                    {
                        ["id"] = c.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object> { ["name"] = c.Name, ["arguments"] = c.Arguments ?? "{}" }
                    }).ToList()
                });

                foreach (var call in pending)
                {
                    string output = ExecuteTool(call, result, options);
                    messages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = call.Id,
                        ["name"] = call.Name,
                        ["content"] = output
                    });
                }
            }

            sw.Stop();
            result.Answer = ToolCallParser.StripTags(answer).Trim();
            result.Reasoning = reasoning.Trim();
            result.Chars = CountChars(result.Answer);
            result.Tokens = Services.TokenEstimator.Estimate(result.Answer);
            result.PromptTokens = promptTokens;
            result.CompletionTokens = completionTokens;
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.FirstTokenMs = firstTokenMs;

            Evaluate(testCase, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = "运行被取消";
            result.Ok = false;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = $"超时（>{options.TimeoutSec}s）";
            result.Ok = false;
        }
        catch (TuiError te)
        {
            sw.Stop();
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = te.OneLine();
            result.Ok = false;
            _ctx.Log.Warn($"调试用例 {testCase.Id} 失败：{te.OneLine()}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = ex.GetType().Name + "：" + ex.Message;
            result.Ok = false;
            _ctx.Log.Error(ex, $"调试用例 {testCase.Id} 异常");
        }

        return result;
    }

    /// <summary>
    /// 批量调试的工具策略：常规工具直接放行；中危只在显式名单里放行；高危一律不执行。
    /// 判定用"生效风险"而非工具固有档位——read_file 读系统目录这类会被规则抬到高危，同样拦下。
    /// </summary>
    public static bool AllowsTool(string name, RiskLevel level, IEnumerable<string> allowList)
    {
        if (level <= RiskLevel.Low) return true;
        if (level >= RiskLevel.High) return false;
        return allowList != null && allowList.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>批量运行无人值守：只执行常规工具与显式放行的中危工具，其余跳过并留痕。</summary>
    private string ExecuteTool(ToolCall call, DebugCaseResult result, DebugRunOptions options)
    {
        string args = call.Arguments ?? "{}";
        var risk = _ctx.ToolExec.EvaluateRisk(call.Name, args);
        if (!AllowsTool(call.Name, risk.Level, options.AllowTools))
        {
            string why = risk.Level >= RiskLevel.High
                ? $"{risk.Badge}，调试模式不执行高危工具"
                : $"{risk.Badge}，未在放行名单 --allow-tools";
            result.ToolTrace.Add($"{call.Name} 已跳过（{why}）");
            return $"（调试模式跳过 {call.Name}：{why}，未产生副作用）";
        }

        // 走到这里的只可能是常规工具，或名单里的中危工具；后者视为已获操作员许可。
        bool approved = risk.Level > RiskLevel.Low;
        var output = _ctx.ToolExec.Execute(call.Name, args, new ToolContext { ToolRoot = _ctx.Tools.ToolRoot, Approved = approved });
        result.ToolTrace.Add($"{call.Name} → {(output.Ok ? "ok" : "fail")} {TextWidth.Limit(TextWidth.SingleLine(output.Text), 80)}");
        return output.Text;
    }

    private SamplingSettings BuildSampling(DebugCase testCase)
    {
        var baseSet = _baseSampling;
        var sampling = baseSet.Clone();
        if (testCase.Temperature.HasValue) sampling.Temp = Math.Clamp(testCase.Temperature.Value, 0, 2);
        if (testCase.TopP.HasValue) sampling.TopP = Math.Clamp(testCase.TopP.Value, 0, 1);
        if (testCase.MaxTokens.HasValue) sampling.MaxTokens = Math.Max(1, testCase.MaxTokens.Value);
        return sampling;
    }

    /// <summary>断言判定：全部条件都要满足，失败原因逐条累积，方便在报告里定位。</summary>
    public static void Evaluate(DebugCase testCase, DebugCaseResult result)
    {
        if (string.IsNullOrWhiteSpace(result.Answer))
        {
            result.Failures.Add("回答为空");
            result.Ok = false;
            return;
        }

        foreach (var needle in testCase.ExpectContains)
        {
            if (!result.Answer.Contains(needle, StringComparison.OrdinalIgnoreCase))
                result.Failures.Add($"缺少必含内容：{needle}");
        }
        if (testCase.ExpectAny.Count > 0 &&
            !testCase.ExpectAny.Any(x => result.Answer.Contains(x, StringComparison.OrdinalIgnoreCase)))
            result.Failures.Add("未命中任一可选内容：" + string.Join(" / ", testCase.ExpectAny));

        // 负向断言：模型最容易犯的错不是"没说到"，而是"多说了不该说的"。
        foreach (var needle in testCase.ExpectNotContains)
        {
            if (result.Answer.Contains(needle, StringComparison.OrdinalIgnoreCase))
                result.Failures.Add($"包含禁止内容：{needle}");
        }

        if (testCase.ExpectJson && !ContainsJsonObject(result.Answer))
            result.Failures.Add("回答中没有可解析的 JSON 对象");

        // 工具断言只看"真的执行过"：被风险闸门跳过的调用会在轨迹里留「已跳过」，不能算通过。
        foreach (var tool in testCase.ExpectTools)
        {
            bool used = result.ToolTrace.Any(t => t.StartsWith(tool + " →", StringComparison.OrdinalIgnoreCase));
            if (!used) result.Failures.Add($"未执行工具：{tool}");
        }

        if (!string.IsNullOrWhiteSpace(testCase.ExpectRegex))
        {
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(result.Answer, testCase.ExpectRegex))
                    result.Failures.Add("正则未匹配：" + testCase.ExpectRegex);
            }
            catch (Exception ex)
            {
                result.Failures.Add("正则执行失败：" + ex.Message);
            }
        }
        if (testCase.ExpectMinChars.HasValue && result.Chars < testCase.ExpectMinChars.Value)
            result.Failures.Add($"长度不足：{result.Chars} < {testCase.ExpectMinChars.Value}");
        if (testCase.ExpectMaxChars.HasValue && result.Chars > testCase.ExpectMaxChars.Value)
            result.Failures.Add($"长度超限：{result.Chars} > {testCase.ExpectMaxChars.Value}");
        if (testCase.ExpectMaxLatencyMs.HasValue && result.LatencyMs > testCase.ExpectMaxLatencyMs.Value)
            result.Failures.Add($"耗时超限：{result.LatencyMs}ms > {testCase.ExpectMaxLatencyMs.Value}ms");
        if (testCase.ExpectMaxFirstTokenMs.HasValue && result.FirstTokenMs > testCase.ExpectMaxFirstTokenMs.Value)
            result.Failures.Add($"首字超限：{result.FirstTokenMs}ms > {testCase.ExpectMaxFirstTokenMs.Value}ms");

        result.Ok = result.Failures.Count == 0;
    }

    /// <summary>
    /// 从回答里找一段可解析的 JSON 对象：按花括号配对（跳过字符串里的引号与转义）切出候选再尝试解析，
    /// 允许前后带说明文字、说明里带零散花括号，或同时出现多个对象——只要有一个顶层对象合法就算通过。
    /// 以前简单取“第一个 { 到最后一个 }”，说明文字里带花括号或有两个对象时会整段解析失败。
    /// </summary>
    /// <summary>
    /// 按 Unicode 码点计数：string.Length 按 UTF-16 单元算，一个 emoji/增补平面字符会算成 2 字，
    /// 导致 maxChars/minChars 断言在含表情或生僻字时误判。
    /// </summary>
    public static int CountChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            count++;
        }
        return count;
    }

    public static bool ContainsJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int i = 0;
        while (i < text.Length)
        {
            int start = text.IndexOf('{', i);
            if (start < 0) return false;
            int end = MatchBrace(text, start);
            if (end < 0) return false;   // 从这个 { 起没有闭合，后面不会再有完整对象
            if (end > start)
            {
                try
                {
                    using var doc = JsonDocument.Parse(text.Substring(start, end - start + 1));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object) return true;
                }
                catch (JsonException)
                {
                    // 外层不是合法 JSON：继续从下一个 { 找（可能是说明里的花括号，内层或后面另有真对象）
                }
            }
            i = start + 1;
        }
        return false;
    }

    /// <summary>返回与 open 处 { 配对的 } 下标；未闭合返回 -1。</summary>
    private static int MatchBrace(string text, int open)
    {
        int depth = 0;
        bool inString = false, escape = false;
        for (int i = open; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
}
