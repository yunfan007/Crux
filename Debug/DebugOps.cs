using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Intel;
using Crux.Models;
using Crux.Storage;
using Crux.Tools;

namespace Crux.Debug;

/// <summary>端点探针结果：只读探测，不修改任何缓存与设置。</summary>
public sealed class ProbeResult
{
    public bool Reachable { get; set; }
    public int Status { get; set; }
    public int LatencyMs { get; set; }
    public int ModelCount { get; set; }
    public List<string> Models { get; } = new();
    public string Error { get; set; }
    public bool ChatOk { get; set; }
    public string ChatText { get; set; }
    public int ChatLatencyMs { get; set; }
    public string ChatError { get; set; }
}

/// <summary>端点探针用的连接快照：在 UI 线程先取好，后台探测只读快照，不直接读可变的会话连接。</summary>
public sealed class ProbeTarget
{
    public string ApiRoot { get; init; }
    public string ApiKey { get; init; }
    public string Protocol { get; init; }
    public string Model { get; init; }
}

/// <summary>运行基线：把某次运行钉住，后续 /t diff 默认拿它当基准。</summary>
public sealed class DebugBaseline
{
    public string RunId { get; set; } = string.Empty;
    public string CaseFile { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// 调试模式的诊断能力：环境快照、端点探针、SQL 只读查询、工具风险矩阵、数据体检、基线管理。
/// 这里只收集与格式化，不渲染界面、不改实际数据（除基线与轨迹两个显式的调试文件）。
/// </summary>
public static class DebugOps
{
    private static string SqlCell(string[] row, int index) =>
        row != null && index >= 0 && index < row.Length ? row[index] ?? string.Empty : string.Empty;

    // ── 环境 / 运行时 ────────────────────────────────────────────

    public static string EnvironmentReport(TuiContext ctx)
    {
        var sb = new StringBuilder();
        var proc = Process.GetCurrentProcess();
        var term = ctx.Term;
        string version = typeof(DebugOps).Assembly.GetName().Version?.ToString(3) ?? "?";

        sb.AppendLine("程序");
        Kv(sb, "版本", $"Crux TUI {version}");
        Kv(sb, "运行时", System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        Kv(sb, "架构", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString());
        Kv(sb, "操作系统", Environment.OSVersion.VersionString);
        Kv(sb, "工作目录", Environment.CurrentDirectory);
        Kv(sb, "数据根", ctx.Paths.DataRoot);
        Kv(sb, "工具根", ctx.Tools.ToolRoot);
        Kv(sb, "命令根", ctx.Paths.ProjectDir);

        sb.AppendLine();
        sb.AppendLine("进程");
        Kv(sb, "启动", $"{ctx.State.StartTime:yyyy-MM-dd HH:mm:ss}（已运行 {FmtSpan(DateTimeOffset.Now - ctx.State.StartTime)}）");
        Kv(sb, "工作集", $"{proc.WorkingSet64 / 1024 / 1024} MB");
        Kv(sb, "托管堆", $"{GC.GetTotalMemory(false) / 1024 / 1024} MB");
        Kv(sb, "线程句柄", $"{proc.Threads.Count} / {SafeHandleCount(proc)}");
        Kv(sb, "GC 次数", $"{GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        Kv(sb, "CPU 时间", $"{SafeCpu(proc):0.0}s");

        sb.AppendLine();
        sb.AppendLine("终端");
        Kv(sb, "尺寸", $"{term.Width}x{term.Height}");
        Kv(sb, "能力", $"{term.Note} · VT={(term.Vt ? "开" : "关")} · 斜体={(term.Italic ? "支持" : "不支持")} · ASCII={(term.Glyphs.Ascii ? "是" : "否")}");

        sb.AppendLine();
        sb.AppendLine("连接与模型");
        var conn = ctx.Connection;
        Kv(sb, "模式", conn.ModeLabel);
        Kv(sb, "地址", ctx.DisplayAddress());
        Kv(sb, "API 根", SafeRoot(ctx));
        Kv(sb, "密钥", EndpointResolver.MaskKey(ctx.ApiKey()));
        Kv(sb, "在线", ctx.State.Online ? $"是（最近 {ctx.State.LatencyMs}ms）" : "否");
        Kv(sb, "模型数", $"{ctx.Models.Entries.Count(m => !m.IsEmbedding)} 个（嵌入模型 {ctx.Models.Entries.Count(m => m.IsEmbedding)} 个）");
        Kv(sb, "刷新", ctx.Models.LastRefreshedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "尚未刷新");

        sb.AppendLine();
        sb.AppendLine("数据");
        Kv(sb, "会话", $"{ctx.State.Sessions.Count} 个，当前 {ctx.State.Current?.Messages.Count ?? 0} 条");
        Kv(sb, "检索", ctx.Rag.StatusSummary());
        Kv(sb, "向量块", $"{ctx.Vectors.Count} 个{(ctx.Vectors.Invalid ? "（索引失效）" : string.Empty)}");
        Kv(sb, "锚定", ctx.Ground.StatusSummary());
        Kv(sb, "磁盘剩余", FreeSpace(ctx.Paths.DataRoot));

        sb.AppendLine();
        sb.AppendLine("调试");
        Kv(sb, "操作员", ctx.Debug?.OperatorLabel ?? "—");
        Kv(sb, "授权文件", ctx.Debug?.SourcePath ?? "—");
        Kv(sb, "轨迹", ctx.Debug?.TraceEnabled == true ? $"开（{ctx.Debug.TracePath}）" : "关");
        Kv(sb, "审计", ctx.Paths.DebugAuditPath);
        return sb.ToString().TrimEnd();
    }

    private static string SafeHandleCount(Process p)
    {
        try { return p.HandleCount.ToString(); } catch { return "—"; }
    }

    private static double SafeCpu(Process p)
    {
        try { return p.TotalProcessorTime.TotalSeconds; } catch { return 0; }
    }

    private static string SafeRoot(TuiContext ctx)
    {
        try { return ctx.ApiRoot(); } catch (TuiError te) { return "（" + te.Message + "）"; }
    }

    private static string FreeSpace(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? "/");
            return $"{drive.AvailableFreeSpace / 1024 / 1024 / 1024} GB / {drive.TotalSize / 1024 / 1024 / 1024} GB";
        }
        catch
        {
            return "—";
        }
    }

    private static string FmtSpan(TimeSpan span)
    {
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h{span.Minutes:00}m";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m{span.Seconds:00}s";
        return $"{(int)span.TotalSeconds}s";
    }

    // ── 端点探针 ────────────────────────────────────────────────

    /// <summary>在调用线程（UI 线程）拍一份探针快照；远程端点缺配置时由 ApiRoot 抛 TuiError，由调用方提示。</summary>
    public static ProbeTarget Snapshot(TuiContext ctx)
    {
        var conn = ctx.Connection;
        return new ProbeTarget
        {
            ApiRoot = ctx.ApiRoot(conn),
            ApiKey = ctx.ApiKey(conn),
            Protocol = ApiProtocols.For(conn),
            // 当前会话已经选定了具体模型时优先探它：旧实现无条件取目录里第一个启用模型，
            // 用户选了别的模型（或 Auto 路由选了本地模型）却去探另一个，结果与真实体验脱节。
            Model = PickProbeModel(ctx.State.Current?.ModelId, ctx.Models.Entries
                        .Where(m => m.Enabled && !m.IsEmbedding)
                        .Select(m => m.Id))
                    ?? "test"
        };
    }

    /// <summary>探针模型选择：会话已选定具体模型（非空且非 Auto）直接用，否则退回目录里第一个启用的对话模型。</summary>
    public static string PickProbeModel(string currentModelId, IEnumerable<string> enabledCatalogIds)
    {
        string current = (currentModelId ?? string.Empty).Trim();
        if (current.Length > 0 && !current.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return current;
        return enabledCatalogIds?.FirstOrDefault();
    }

    /// <summary>
    /// 直接打一次 /v1/models 并计时；chat=true 时再发一条最小补全请求，验证整条链路。
    /// 不走 ModelCatalogService，避免把探针结果写进设置缓存。
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(TuiContext ctx, bool chat, CancellationToken ct, ProbeTarget target = null)
    {
        var result = new ProbeResult();
        if (target == null)
        {
            try { target = Snapshot(ctx); }
            catch (TuiError te) { result.Error = te.OneLine(); return result; }
        }
        string root = target.ApiRoot;

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, EndpointResolver.ModelsUrl(root));
            EndpointResolver.ApplyAuth(req, target.ApiKey);
            using var resp = await ctx.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            result.Status = (int)resp.StatusCode;
            result.Reachable = resp.IsSuccessStatusCode;
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            if (result.Reachable) ReadModelIds(body, result);
            else result.Error = $"HTTP {result.Status} {TextWidth.Limit(TextWidth.SingleLine(body), 120)}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方主动取消：按取消向上传播，不伪装成"探测超时"
        }
        catch (OperationCanceledException)
        {
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = "探测超时（10s）";
        }
        catch (Exception ex)
        {
            result.LatencyMs = (int)sw.ElapsedMilliseconds;
            result.Error = ex.GetType().Name + "：" + ex.Message;
        }

        if (!chat) return result;

        // 补全探测单独给 15 秒预算：旧实现沿用 /models 的同一个 CTS，
        // 模型清单慢一点就会把剩余时间挤没，补全还没发出去就报"探测超时"。
        using var chatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        chatCts.CancelAfter(TimeSpan.FromSeconds(15));
        var chatSw = Stopwatch.StartNew();
        try
        {
            var request = new ChatClient.ChatRequest
            {
                ApiRoot = root,
                ApiKey = target.ApiKey,
                Model = target.Model,
                Messages = new List<object>
                {
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = "ping" }
                },
                Sampling = new SamplingSettings { Temp = 0, MaxTokens = 16 },
                Thinking = ThinkingModes.Off,
                TimeoutMin = 1,
                Protocol = target.Protocol
            };
            string text = await ctx.Chat.CompleteAsync(request, chatCts.Token).ConfigureAwait(false);
            chatSw.Stop();
            result.ChatOk = true;
            result.ChatLatencyMs = (int)chatSw.ElapsedMilliseconds;
            result.ChatText = TextWidth.Limit(TextWidth.SingleLine(text), 120);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            chatSw.Stop();
            result.ChatLatencyMs = (int)chatSw.ElapsedMilliseconds;
            result.ChatError = "补全探测超时（15s）";
        }
        catch (Exception ex)
        {
            chatSw.Stop();
            result.ChatLatencyMs = (int)chatSw.ElapsedMilliseconds;
            result.ChatError = ex is TuiError te ? te.OneLine() : ex.Message;
        }
        return result;
    }

    private static void ReadModelIds(string body, ProbeResult result)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return;
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
                string text = id.GetString();
                if (!string.IsNullOrWhiteSpace(text)) result.Models.Add(text);
            }
            result.ModelCount = result.Models.Count;
        }
        catch (JsonException)
        {
            // 非 OpenAI 兼容的 /models 返回：只要 2xx 就算可达，不深究
        }
    }

    // ── 工具风险矩阵 ─────────────────────────────────────────────

    /// <summary>
    /// 对注册表里的每个工具各喂一组"探针参数"，只算风险档位与原因，绝不执行。
    /// 用来确认规则改动后哪些工具会开始弹许可框。
    /// </summary>
    public static string ToolMatrix(TuiContext ctx)
    {
        var sb = new StringBuilder();
        sb.AppendLine("工具 / 固有档位 / 探针参数下的判定");
        sb.AppendLine(new string('-', 62));
        foreach (var tool in ctx.Tools.All.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var risk = ctx.ToolExec.EvaluateRisk(tool.Name, ProbeJson(tool.Name));
            string reason = risk.Reasons.Count == 0 ? "—" : string.Join("；", risk.Reasons);
            sb.AppendLine($"{TextWidth.Pad(tool.Name, 13)} {TextWidth.Pad(RiskWord(tool.BaseRisk), 4)} → {TextWidth.Pad(RiskWord(risk.Level), 4)} {TextWidth.Trim(reason, 46)}");

            // 会升级的工具再跑一组危险参数，确认规则真的会触发（同样只判定不执行）
            string escalation = EscalationProbe(tool.Name);
            if (escalation == null) continue;
            var high = ctx.ToolExec.EvaluateRisk(tool.Name, escalation);
            string highReason = high.Reasons.Count == 0 ? "—" : string.Join("；", high.Reasons);
            sb.AppendLine($"  └ 危险参数 → {TextWidth.Pad(RiskWord(high.Level), 4)} {TextWidth.Trim(highReason, 56)}");
        }
        sb.AppendLine(new string('-', 62));
        sb.AppendLine("说明：只做判定，不执行；探针参数固定，不代表真实调用。");
        sb.AppendLine("高危工具在批量调试里一律跳过，普通会话里必须逐次确认。");
        return sb.ToString().TrimEnd();
    }

    private static string RiskWord(RiskLevel level) => level switch
    {
        RiskLevel.High => "高危",
        RiskLevel.Medium => "中危",
        _ => "常规"
    };

    /// <summary>会命中破坏性/敏感路径规则的工具，用一组危险参数再判一次，用来验证规则没被改坏。</summary>
    private static string EscalationProbe(string tool) => tool switch
    {
        "run_command" => "{\"command\":\"Remove-Item -Recurse -Force .\\\\obj\"}",
        "write_file" => "{\"path\":\"C:\\\\Windows\\\\System32\\\\drivers\\\\etc\\\\hosts\",\"content\":\"x\"}",
        "read_file" => "{\"path\":\"/etc/shadow\"}",
        "open_path" => "{\"target\":\"C:\\\\Windows\\\\System32\"}",
        _ => null
    };

    /// <summary>每个工具的固定探针参数：覆盖"读路径 / 写路径 / 执行命令"三类判定的典型输入。</summary>
    private static string ProbeJson(string tool) => tool switch
    {
        "read_file" or "list_files" => "{\"path\":\".\"}",
        "search_files" => "{\"pattern\":\"a\",\"path\":\".\"}",
        "write_file" => "{\"path\":\"probe.txt\",\"content\":\"x\"}",
        "run_command" => "{\"command\":\"echo probe\"}",
        "open_path" => "{\"target\":\".\"}",
        "web_fetch" => "{\"url\":\"https://example.com\"}",
        "clipboard" => "{\"action\":\"get\"}",
        "memory_note" => "{\"content\":\"probe\"}",
        "calc" => "{\"expression\":\"1+1\"}",
        _ => "{}"
    };

    // ── 只读 SQL ────────────────────────────────────────────────

    /// <summary>校验（白名单 / 只读 / 单语句）后执行，最多 60 行。</summary>
    public static string SqlReport(TuiContext ctx, string sql)
    {
        string rejected = Text2Sql.Validate(sql);
        if (rejected != null) return "!! 语句被拒绝：" + rejected;

        var result = ctx.Db.Query(sql, 60);
        if (!result.Ok) return "!! 查询失败：" + result.Error;

        var sb = new StringBuilder();
        sb.AppendLine(TextWidth.Limit(TextWidth.SingleLine(sql), 120));
        sb.AppendLine(new string('-', 62));
        if (result.Rows.Count == 0)
        {
            sb.AppendLine("（无数据）");
            return sb.ToString().TrimEnd();
        }

        int cols = result.Columns.Count;
        var widths = new int[cols];
        for (int i = 0; i < cols; i++) widths[i] = TextWidth.Of(result.Columns[i]);
        foreach (var row in result.Rows)
            for (int i = 0; i < cols; i++)
                widths[i] = Math.Max(widths[i], TextWidth.Of(TextWidth.Trim(SqlCell(row, i), 24)));

        var head = new StringBuilder();
        for (int i = 0; i < cols; i++) head.Append(TextWidth.Pad(result.Columns[i], widths[i])).Append("  ");
        sb.AppendLine(head.ToString().TrimEnd());
        sb.AppendLine(string.Join("  ", widths.Select(w => new string('-', w))));

        foreach (var row in result.Rows)
        {
            var line = new StringBuilder();
            for (int i = 0; i < cols; i++) line.Append(TextWidth.Pad(TextWidth.Trim(SqlCell(row, i), 24), widths[i])).Append("  ");
            sb.AppendLine(line.ToString().TrimEnd());
        }
        sb.AppendLine($"（{result.Rows.Count} 行{(result.Rows.Count >= 60 ? "，已截到 60 行上限" : string.Empty)}）");
        return sb.ToString().TrimEnd();
    }

    // ── 数据体检 ────────────────────────────────────────────────

    /// <summary>只读扫描：会话文件可解析性、事实双份一致性、索引计数、设置文件、孤立会话。</summary>
    public static string DataCheck(TuiContext ctx)
    {
        var sb = new StringBuilder();
        var issues = new List<string>();

        // 会话文件
        int files = 0, bad = 0, future = 0, messages = 0;
        var fileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string path in Directory.EnumerateFiles(ctx.Paths.SessionsDir, "*.json"))
            {
                files++;
                string name = Path.GetFileNameWithoutExtension(path);
                fileIds.Add(name);
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("schemaVersion", out var ver) && SchemaVersionOf(ver) is int v && v > 1) future++;
                    if (root.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
                        messages += msgs.GetArrayLength();
                }
                catch (Exception ex)
                {
                    bad++;
                    issues.Add($"会话文件损坏：{name}（{ex.GetType().Name}）");
                }
            }
        }
        catch (Exception ex)
        {
            issues.Add("会话目录无法读取：" + ex.Message);
        }

        sb.AppendLine("会话文件");
        Kv(sb, "文件", $"{files} 个 / {messages} 条消息");
        Kv(sb, "内存中", $"{ctx.State.Sessions.Count} 个会话");
        Kv(sb, "损坏", bad == 0 ? "无" : bad + " 个");
        if (future > 0) issues.Add($"{future} 个会话的 schemaVersion 高于本版本，可能载入失败");
        var orphans = ctx.State.Sessions.Where(s => !string.IsNullOrEmpty(s.Id) && !fileIds.Contains(s.Id)).ToList();
        if (orphans.Count > 0) issues.Add($"内存中有 {orphans.Count} 个会话没有对应文件（如 {orphans[0].DisplayName}）");

        // 事实：facts.json 与投影库（直接 COUNT(*)：按行抓 key 再数行数在超过行上限时会误报不一致）
        int jsonFacts = ctx.Facts.All.Count;
        var dbFacts = ctx.Db.Query("SELECT COUNT(*) FROM facts", 1);
        int dbCount = -1;
        if (dbFacts.Ok && dbFacts.Rows.Count > 0 && dbFacts.Rows[0].Length > 0) int.TryParse(dbFacts.Rows[0][0], out dbCount);
        sb.AppendLine();
        sb.AppendLine("事实与投影库");
        Kv(sb, "facts.json", $"{jsonFacts} 条");
        Kv(sb, "facts 表", dbFacts.Ok ? (dbCount >= 0 ? $"{dbCount} 条" : "无法解析计数") : "查询失败：" + dbFacts.Error);
        if (dbFacts.Ok && dbCount >= 0 && dbCount != jsonFacts)
            issues.Add($"事实数量不一致（JSON {jsonFacts} / 库 {dbCount}），投影库需重建（重启或删 facts.sqlite）");

        foreach (string table in new[] { "sessions", "messages", "route_decisions" })
        {
            var q = ctx.Db.Query($"SELECT COUNT(*) FROM {table}", 1);
            string value = q.Ok && q.Rows.Count > 0 ? q.Rows[0][0] : "?";
            Kv(sb, "表 " + table, value);
        }

        // 向量索引
        sb.AppendLine();
        sb.AppendLine("向量索引");
        Kv(sb, "块数", ctx.Vectors.Count.ToString());
        Kv(sb, "索引计数", ctx.Rag.IndexedCount.ToString());
        Kv(sb, "状态", ctx.Vectors.Invalid ? "失效：" + (ctx.Vectors.LastError ?? "—") : "可用");
        Kv(sb, "维度", ctx.Vectors.Dim.ToString());
        if (ctx.Vectors.Invalid) issues.Add("向量索引已失效，/rag index 重建");
        if (ctx.Vectors.Count != ctx.Rag.IndexedCount)
            issues.Add($"向量块数与缓存计数不一致（{ctx.Vectors.Count} / {ctx.Rag.IndexedCount}），重启可校正");

        // 设置与文件
        sb.AppendLine();
        sb.AppendLine("配置文件");
        foreach (var (label, path) in new[]
                 {
                     ("settings", ctx.Paths.SettingsPath),
                     ("facts.json", ctx.Paths.FactStorePath),
                     ("model-meta", ctx.Paths.ModelMetaPath)
                 })
        {
            if (!File.Exists(path))
            {
                Kv(sb, label, "不存在");
                continue;
            }
            try
            {
                using var _ = JsonDocument.Parse(File.ReadAllText(path));
                Kv(sb, label, $"可解析（{new FileInfo(path).Length / 1024.0:0.0} KB）");
            }
            catch (Exception ex)
            {
                Kv(sb, label, "解析失败");
                issues.Add($"{label} 解析失败：{ex.Message}");
            }
        }

        sb.AppendLine();
        if (issues.Count == 0)
        {
            sb.AppendLine("结论：未发现异常。");
        }
        else
        {
            sb.AppendLine($"发现 {issues.Count} 个问题：");
            foreach (var issue in issues) sb.AppendLine("!! " + issue);
        }
        sb.AppendLine("（只读检查，未修改任何文件）");
        return sb.ToString().TrimEnd();
    }

    // ── 基线 ────────────────────────────────────────────────────

    public static DebugBaseline GetBaseline(PathService paths)
    {
        try
        {
            if (!File.Exists(paths.DebugBaselinePath)) return null;
            return JsonSerializer.Deserialize<DebugBaseline>(File.ReadAllText(paths.DebugBaselinePath), JsonConfig.Options);
        }
        catch
        {
            return null;
        }
    }

    public static void SetBaseline(PathService paths, DebugRunSummary summary)
    {
        var baseline = new DebugBaseline
        {
            RunId = summary.RunId,
            CaseFile = summary.CaseFile,
            Model = summary.Model,
            At = DateTimeOffset.Now
        };
        Directory.CreateDirectory(paths.DebugRoot);
        AtomicFile.Write(paths.DebugBaselinePath, JsonSerializer.Serialize(baseline, JsonConfig.Options));
    }

    public static void ClearBaseline(PathService paths)
    {
        try
        {
            if (File.Exists(paths.DebugBaselinePath)) File.Delete(paths.DebugBaselinePath);
        }
        catch
        {
            // 删不掉就留着，下次覆盖
        }
    }

    // ── 小工具 ──────────────────────────────────────────────────

    /// <summary>schemaVersion 容错：数字或字符串数字都认（与 SessionStore.LoadFile 口径一致）。</summary>
    private static int? SchemaVersionOf(JsonElement ver)
    {
        if (ver.ValueKind == JsonValueKind.Number && ver.TryGetInt32(out int n)) return n;
        if (ver.ValueKind == JsonValueKind.String && int.TryParse(ver.GetString(), out int s)) return s;
        return null;
    }

    private static void Kv(StringBuilder sb, string key, string value)
    {
        // 标签比栏宽时也要留一个空格，避免 "表 route_decisions0" 这种粘连
        string label = TextWidth.Of(key) >= 12 ? key + " " : TextWidth.Pad(key, 12);
        sb.AppendLine("  " + label + value);
    }
}
