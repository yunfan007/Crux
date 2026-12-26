using Crux.App;
using Crux.Core;
using Crux.Debug;
using Crux.Models;
using Crux.Ui;
using Crux.Ui.Overlays;

namespace Crux.Input;

/// <summary>
/// 调试模式专属的斜杠命令（/t …）。只在通过门禁、<see cref="TuiContext.Debug"/> 非空时注册，
/// 正常启动时这些命令根本不存在，输入 /t 会按未知命令处理。
/// </summary>
public static class DebugCommands
{
    public const string Category = "调试";
    private static bool _registered;
    private static readonly object Gate = new();

    /// <summary>幂等注册；宿主重复调用不会产生重复项。</summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (_registered) return;
            _registered = true;

            void Add(string name, string syntax, string summary, Action<TuiContext, string[]> run, bool persists = false) =>
                SlashCommands.All.Add(new SlashCommandDef(name, syntax, summary, Category, persists, run));

            Add("t", "/t", "打开调试工作台（用例与历史结果）", (ctx, a) => OpenWorkbench(ctx));
            Add("t.run", "/t run <用例文件> [--model X] [--tag T] [--concurrency N] [--timeout S] [--stop-on-fail] [--allow-tools a,b]",
                "批量执行用例并生成报告", (ctx, a) => Run(ctx, a));
            Add("t.list", "/t list", "列出可用用例文件", (ctx, a) => ListCases(ctx));
            Add("t.last", "/t last", "查看最近一次运行报告", (ctx, a) => ShowLastReport(ctx));
            Add("t.diff", "/t diff [基准运行] [本次运行]", "比较两次运行的差异", (ctx, a) => Diff(ctx, a));
            Add("t.stop", "/t stop", "取消正在进行的批量调试", (ctx, a) => Stop(ctx));
            Add("t.info", "/t info", "调试信息、目录与运行状态", (ctx, a) => ShowInfo(ctx));
            Add("t.new", "/t new [文件名]", "在用例目录生成一份可改写的模板", (ctx, a) => NewCaseTemplate(ctx, a));
            Add("t.sys", "/t sys", "环境与运行时快照", (ctx, a) => ShowEnvironment(ctx));
            Add("t.http", "/t http [--chat]", "探测端点：状态码、延迟、模型清单；--chat 再验一次补全", (ctx, a) => Probe(ctx, a));
            Add("t.prompt", "/t prompt <文本> [--system \"...\"] [--temp 0.2] [--model X] [--tools]", "影子请求：不写会话，直接看输出", (ctx, a) => Shadow(ctx, a));
            Add("t.sql", "/t sql <SELECT ...>", "只读查询投影库（白名单校验）", (ctx, a) => Sql(ctx, a));
            Add("t.tools", "/t tools", "工具风险矩阵（只判定不执行）", (ctx, a) => ShowToolMatrix(ctx));
            Add("t.check", "/t check", "数据体检：会话/事实/索引/设置", (ctx, a) => DataCheck(ctx));
            Add("t.trace", "/t trace [on|off|tail [n]]", "请求轨迹录制与查看", (ctx, a) => Trace(ctx, a));
            Add("t.baseline", "/t baseline [运行 Id|clear]", "设/清基线，/t diff 默认比它", (ctx, a) => Baseline(ctx, a));
        }
    }

    private static bool Guard(TuiContext ctx)
    {
        if (ctx.Debug != null) return true;
        ctx.ShowToast("调试模式未启用", ToastKind.Warn);
        return false;
    }

    private static void OpenWorkbench(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        ctx.Ui.Open(new TestWorkbenchOverlay());
    }

    private static void ListCases(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        var lines = new List<ReaderOverlay.Line>
        {
            new("用例文件", "Accent", true),
            new($"  目录  {ctx.Paths.DebugCasesDir}", "Faint"),
            new(string.Empty)
        };
        var files = DebugCaseFile.Discover(ctx.Paths.DebugCasesDir);
        if (files.Count == 0)
        {
            lines.Add(new("  （目录里还没有用例文件）", "Muted"));
            lines.Add(new("  用 /t new 生成模板，改好 prompt 后 /t run <文件名>", "Faint"));
        }
        foreach (var file in files)
        {
            string info;
            try
            {
                var set = DebugCaseFile.Load(file);
                var tags = set.Cases.SelectMany(c => c.Tags).Distinct().OrderBy(t => t).ToList();
                info = $"{set.Cases.Count} 条" + (tags.Count > 0 ? " · " + string.Join("/", tags.Take(6)) : string.Empty);
            }
            catch (TuiError te)
            {
                info = "无法解析：" + te.Message;
            }
            lines.Add(new($"  {TextWidth.Pad(Path.GetFileName(file), 30)} {info}", "TextDim"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("/t run <文件> 开始执行；工作台（/t）可直接选中运行", "Faint"));
        ctx.Ui.Open(new ReaderOverlay("调试用例", lines));
    }

    private static void Run(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        if (args.Length == 0)
        {
            OpenWorkbench(ctx);
            return;
        }

        string file = ResolveCaseFile(ctx, args[0]);
        if (file == null)
        {
            ctx.ShowToast($"未找到用例文件：{args[0]}", ToastKind.Warn);
            return;
        }

        DebugCaseSet set;
        try
        {
            set = DebugCaseFile.Load(file);
        }
        catch (TuiError te)
        {
            ctx.SystemMessage(te.Block());
            ctx.ShowToast(te.OneLine(), ToastKind.Error);
            return;
        }

        var options = ParseOptions(args.Skip(1).ToArray());
        if (ctx.Debug.Busy)
        {
            ctx.ShowToast("已有调试任务在运行，先 /t stop 或等待结束", ToastKind.Warn);
            return;
        }

        StartRun(ctx, set, options);
    }

    /// <summary>批量调试的统一入口：工作台与 /t run 都走这里，保证进度、审计与结果展示一致。</summary>
    public static void StartRun(TuiContext ctx, DebugCaseSet set, DebugRunOptions options)
    {
        if (ctx.Debug == null) return;
        if (!ctx.Debug.TryBegin($"执行 {set.DisplayName}（{set.Cases.Count} 条）", out var token, out string reason))
        {
            ctx.ShowToast(reason, ToastKind.Warn);
            return;
        }

        var progress = new Progress<DebugProgress>(p => ctx.Debug.ReportProgress(p));
        var runner = new DebugRunner(ctx);   // 在 UI 线程构造：内部快照连接/采样/默认模型，后台执行只读快照
        ctx.Ui.RunDetached(async c =>
        {
            DebugRunSummary summary = null;
            try
            {
                summary = await runner.RunAsync(set, options, progress, token);
                c.Ui.Post(() => Present(c, summary));
            }
            catch (TuiError te)
            {
                c.Debug.Audit("失败", te.OneLine());
                c.Ui.Post(() =>
                {
                    c.SystemMessage(te.Block());
                    c.ShowToast(te.OneLine(), ToastKind.Error);
                });
            }
            catch (Exception ex)
            {
                c.Log.Error(ex, "批量调试异常");
                c.Debug.Audit("异常", ex.Message);
                c.Ui.Post(() => c.ShowToast("批量调试失败：" + ex.Message, ToastKind.Error));
            }
            finally
            {
                c.Debug.EndRun(summary);
            }
        }, "批量调试开始…");
    }

    /// <summary>结果回执：通过率、失败项、落盘路径一次说清，详情交给报告文件。</summary>
    private static void Present(TuiContext ctx, DebugRunSummary summary)
    {
        var lines = new List<ReaderOverlay.Line>
        {
            new($"批量调试 · {(summary.Cancelled ? "已取消" : "完成")}", "Accent", true),
            new(string.Empty),
            new($"  结果    {summary.Passed}/{summary.Total} 通过（{summary.PassRate:0.0}%）", summary.Failed == 0 ? "Success" : "Warning"),
            new($"  模型    {summary.Model}"),
            new($"  用时    {summary.Duration.TotalSeconds:0.0}s · 平均 {summary.AvgLatencyMs:0}ms · p95 {summary.PercentileLatency(0.95)}ms"),
            new($"  用量    {summary.TotalTokens} token"),
            new($"  用例    {Path.GetFileName(summary.CaseFile)}"),
            new(string.Empty)
        };

        var failed = summary.Results.Where(r => !r.Ok).Take(8).ToList();
        if (failed.Count > 0)
        {
            lines.Add(new("失败用例", "Accent", true));
            foreach (var r in failed)
            {
                string why = r.Error ?? string.Join("；", r.Failures);
                lines.Add(new($"  {TextWidth.Pad(r.CaseId, 18)} {TextWidth.Trim(why, 52)}", "Warning"));
            }
            if (summary.Results.Count(r => !r.Ok) > failed.Count)
                lines.Add(new($"  … 另有 {summary.Results.Count(r => !r.Ok) - failed.Count} 条，见报告", "Faint"));
            lines.Add(new(string.Empty));
        }

        lines.Add(new("结果文件", "Accent", true));
        lines.Add(new("  " + summary.ResultsPath, "Faint"));
        lines.Add(new("  " + summary.ReportPath, "Faint"));
        lines.Add(new("  " + summary.TranscriptPath, "Faint"));
        if (summary.Warnings.Count > 0)
        {
            lines.Add(new(string.Empty));
            lines.Add(new("提示", "Accent", true));
            foreach (var w in summary.Warnings) lines.Add(new("  " + w, "Muted"));
        }

        ctx.SystemMessage($"批量调试完成：{summary.Passed}/{summary.Total} 通过 · {Path.GetFileName(summary.ReportPath)}", save: false);
        ctx.ShowToast($"批量调试：{summary.Passed}/{summary.Total} 通过", summary.Failed == 0 ? ToastKind.Ok : ToastKind.Warn);
        ctx.Ui.Open(new ReaderOverlay("批量调试结果", lines));
    }

    private static void ShowLastReport(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        string dir = ctx.Debug.LastRun?.Directory ?? DebugReport.LatestRun(ctx.Paths);
        var summary = DebugReport.TryLoad(dir);
        if (summary == null)
        {
            ctx.ShowToast("还没有运行记录，先执行 /t run", ToastKind.Warn);
            return;
        }
        var lines = new List<ReaderOverlay.Line> { new($"运行 {summary.RunId}", "Accent", true), new(string.Empty) };
        foreach (var r in summary.Results)
        {
            string mark = r.Ok ? "✓" : "✗";
            string tail = r.Ok ? $"{r.LatencyMs}ms · {r.Chars} 字" : (r.Error ?? string.Join("；", r.Failures));
            lines.Add(new($"  {mark} {TextWidth.Pad(r.CaseId, 18)} {TextWidth.Trim(tail, 56)}", r.Ok ? "Success" : "Warning"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("完整报告：" + (summary.ReportPath ?? "—"), "Faint"));
        lines.Add(new("对话记录：" + (summary.TranscriptPath ?? "—"), "Faint"));
        ctx.Ui.Open(new ReaderOverlay("最近一次运行", lines));
    }

    private static void Diff(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        var runs = DebugReport.RecentRuns(ctx.Paths, 24);
        var baseline = DebugOps.GetBaseline(ctx.Paths);
        if (runs.Count < 2 && args.Length < 2 && baseline == null)
        {
            ctx.ShowToast("至少需要两次运行（或先 /t baseline 固定一次）", ToastKind.Warn);
            return;
        }

        // 语法是 /t diff [基准运行] [本次运行]：第一个参数是基准（before），第二个是本次（after）。
        // 早期把 args[0] 当 after、args[1] 当 before，与帮助里的参数顺序正好相反。
        bool explicitAfter = args.Length >= 2;
        var after = explicitAfter ? MatchRun(ctx, args[1]) : runs.ElementAtOrDefault(0);
        var before = args.Length >= 1
            ? MatchRun(ctx, args[0])
            : baseline != null ? MatchRun(ctx, baseline.RunId) ?? runs.FirstOrDefault(d => !d.Equals(after, StringComparison.OrdinalIgnoreCase))
            : runs.ElementAtOrDefault(1);
        // 只给了基准没给本次、而当前又只有这一条记录时，不能让"自己和自己 diff"假装成功
        if (!explicitAfter && after != null && before != null && after.Equals(before, StringComparison.OrdinalIgnoreCase))
            after = runs.FirstOrDefault(d => !d.Equals(before, StringComparison.OrdinalIgnoreCase));
        if (after == null || before == null)
        {
            ctx.ShowToast(explicitAfter || args.Length == 0
                ? "找不到对应的运行记录，用 /t info 查看结果目录"
                : "只有一条运行记录，无法对比；先再跑一次或换一个基准", ToastKind.Warn);
            return;
        }

        var a = DebugReport.TryLoad(before);
        var b = DebugReport.TryLoad(after);
        if (a == null || b == null)
        {
            ctx.ShowToast("运行记录损坏或缺少 results.json", ToastKind.Error);
            return;
        }

        var lines = DebugReport.BuildDiff(a, b)
            .Split('\n')
            .Select(line => new ReaderOverlay.Line(line.TrimEnd('\r'), line.Contains("通过→失败") ? "Warning" : "TextDim"))
            .ToList();
        ctx.Ui.Open(new ReaderOverlay("运行差异", lines));
    }

    private static string MatchRun(TuiContext ctx, string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return null;
        var runs = DebugReport.RecentRuns(ctx.Paths, 100);
        return runs.FirstOrDefault(d => Path.GetFileName(d).Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static void Stop(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        ctx.ShowToast(ctx.Debug.Cancel() ? "已请求取消批量调试" : "当前没有运行中的调试任务",
            ctx.Debug.Busy ? ToastKind.Warn : ToastKind.Info);
    }

    private static void ShowInfo(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        var lines = new List<ReaderOverlay.Line> { new("调试模式", "Accent", true), new(string.Empty) };
        foreach (var line in ctx.Debug.StatusLines()) lines.Add(new(line, "TextDim"));
        lines.Add(new(string.Empty));
        lines.Add(new("批量调试默认只放行只读工具；中危工具需 --allow-tools 显式放行，高危一律跳过并留痕。", "Muted"));
        ctx.Ui.Open(new ReaderOverlay("调试模式信息", lines));
    }

    private static void NewCaseTemplate(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        string name = args.Length > 0 ? args[0] : "sample.json";
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name += ".json";
        string path = Path.Combine(ctx.Paths.DebugCasesDir, name);
        if (File.Exists(path))
        {
            ctx.ShowToast($"已存在：{name}，未覆盖", ToastKind.Warn);
            return;
        }
        try
        {
            Directory.CreateDirectory(ctx.Paths.DebugCasesDir);
            string model = ctx.State.Current?.ModelId ?? string.Empty;
            if (model.Equals("Auto", StringComparison.OrdinalIgnoreCase)) model = string.Empty;
            File.WriteAllText(path, DebugCaseFile.SampleJson(model), new System.Text.UTF8Encoding(false));
            ctx.Debug.Audit("生成模板", path);
            ctx.ShowToast($"已生成用例模板：{name}", ToastKind.Ok);
        }
        catch (Exception ex)
        {
            ctx.ShowToast("写入失败：" + ex.Message, ToastKind.Error);
        }
    }

    // ── 诊断类命令 ──────────────────────────────────────────────

    /// <summary>把纯文本报告铺进阅读器：标题行加粗，!! 开头标红，其余弱化。</summary>
    private static void OpenText(TuiContext ctx, string title, string text)
    {
        var lines = new List<ReaderOverlay.Line>();
        foreach (string raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            bool issue = line.StartsWith("!!", StringComparison.Ordinal);
            bool heading = !issue && line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith("-", StringComparison.Ordinal);
            string token = issue ? "Error" : heading ? "Accent" : "TextDim";
            lines.Add(new ReaderOverlay.Line(line, token, heading));
        }
        if (lines.Count == 0) lines.Add(new ReaderOverlay.Line("（无内容）", "Muted"));
        ctx.Ui.Open(new ReaderOverlay(title, lines));
    }

    private static void ShowEnvironment(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        ctx.Debug.Audit("环境快照", "查看");
        OpenText(ctx, "环境快照", DebugOps.EnvironmentReport(ctx));
    }

    private static void Probe(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        bool chat = args.Any(a => a.Equals("--chat", StringComparison.OrdinalIgnoreCase));
        ProbeTarget target;
        try { target = DebugOps.Snapshot(ctx); }   // UI 线程取快照，后台探测不再读可变的会话连接
        catch (TuiError te) { ctx.ShowToast(te.OneLine(), ToastKind.Error); return; }
        ctx.Debug.Audit("端点探针", chat ? "含补全" : "仅 /models");
        ctx.Ui.RunDetached(async c =>
        {
            var result = await DebugOps.ProbeAsync(c, chat, CancellationToken.None, target);
            c.Ui.Post(() => OpenText(c, "端点探针", BuildProbeText(result)));
        }, "探测端点…");
    }

    private static string BuildProbeText(ProbeResult r)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("探测结果");
        sb.AppendLine("  可达      " + (r.Reachable ? "是" : "否"));
        sb.AppendLine("  状态码    " + (r.Status > 0 ? r.Status.ToString() : "—"));
        sb.AppendLine("  延迟      " + r.LatencyMs + " ms");
        sb.AppendLine("  模型数    " + (r.Reachable ? r.ModelCount.ToString() : "—"));
        if (r.Models.Count > 0)
        {
            sb.AppendLine("  前几个    " + string.Join(", ", r.Models.Take(6)));
        }
        if (!string.IsNullOrEmpty(r.Error)) sb.AppendLine("!! " + r.Error);
        if (r.ChatLatencyMs > 0 || r.ChatOk || r.ChatError != null)
        {
            sb.AppendLine();
            sb.AppendLine("最小补全");
            sb.AppendLine("  结果      " + (r.ChatOk ? "成功" : "失败"));
            sb.AppendLine("  延迟      " + r.ChatLatencyMs + " ms");
            if (r.ChatOk) sb.AppendLine("  回复      " + (string.IsNullOrWhiteSpace(r.ChatText) ? "（空）" : r.ChatText));
            if (!string.IsNullOrEmpty(r.ChatError)) sb.AppendLine("!! " + r.ChatError);
        }
        sb.AppendLine();
        sb.AppendLine("（只读探测：不写设置缓存、不改模型清单）");
        return sb.ToString();
    }

    /// <summary>
    /// 影子请求：临时系统提示 + 临时采样跑一次，不写会话、不产生运行目录，
    /// 专门用来反复试提示词而不污染对话历史。
    /// </summary>
    private static void Shadow(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        var parsed = ParseShadowArgs(args);
        if (string.IsNullOrWhiteSpace(parsed.Prompt))
        {
            ctx.ShowToast("用法：/t prompt <文本> [--system \"...\"] [--temp 0.2] [--tools]", ToastKind.Warn);
            return;
        }
        var options = new DebugRunOptions { Persist = false, Concurrency = 1 };
        if (!string.IsNullOrWhiteSpace(parsed.Model)) options.Model = parsed.Model;
        if (parsed.TimeoutSec.HasValue) options.TimeoutSec = parsed.TimeoutSec.Value;

        RunShadow(ctx, parsed.Prompt.Trim(), parsed.System, parsed.Temp, parsed.Tools, options);
    }

    /// <summary>影子请求的参数解析结果。</summary>
    public sealed class ShadowArgs
    {
        public string Prompt { get; set; }
        public string System { get; set; }
        public double? Temp { get; set; }
        public bool Tools { get; set; }
        public string Model { get; set; }
        public int? TimeoutSec { get; set; }
    }

    /// <summary>
    /// 解析 /t prompt 的参数：位置词拼成提示词；--system / --temp / --model / --timeout 消费一个值；
    /// --tools 是布尔开关，只有显式写 true/false 才消费下一个词——否则
    /// “/t prompt --tools 写个笑话”会把提示词当成开关的值吞掉，只剩用法提示。
    /// </summary>
    public static ShadowArgs ParseShadowArgs(string[] args)
    {
        var parsed = new ShadowArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                parsed.Prompt = parsed.Prompt == null ? token : parsed.Prompt + " " + token;
                continue;
            }
            string key = token.Substring(2);
            string value = null;
            int eq = key.IndexOf('=');
            if (eq >= 0)
            {
                value = key.Substring(eq + 1);
                key = key.Substring(0, eq);
            }
            string lower = key.ToLowerInvariant();
            if (eq < 0)
            {
                if (lower == "tools")
                {
                    if (i + 1 < args.Length && IsBoolWord(args[i + 1])) value = args[++i];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    value = args[++i];
                }
            }
            switch (lower)
            {
                case "system": parsed.System = value; break;
                case "temp": if (NumberText.TryParseFinite(value, out double tv)) parsed.Temp = Math.Clamp(tv, 0, 2); break;
                case "model": parsed.Model = value; break;
                case "timeout": if (int.TryParse(value, out int to)) parsed.TimeoutSec = Math.Clamp(to, 5, 900); break;
                case "tools": parsed.Tools = value == null || !value.Equals("false", StringComparison.OrdinalIgnoreCase); break;
            }
        }
        return parsed;
    }

    private static bool IsBoolWord(string word) =>
        word.Equals("true", StringComparison.OrdinalIgnoreCase) || word.Equals("false", StringComparison.OrdinalIgnoreCase);

    /// <summary>影子请求的公开入口：工作台收集输入后也调这里。</summary>
    public static void RunShadow(TuiContext ctx, string prompt, string system, double? temp, bool tools,
        DebugRunOptions options = null)
    {
        if (!Guard(ctx) || string.IsNullOrWhiteSpace(prompt)) return;
        options ??= new DebugRunOptions();
        options.Persist = false;
        options.Concurrency = 1;

        var set = new DebugCaseSet { Path = "(shadow)" };
        set.Cases.Add(new DebugCase
        {
            Id = "shadow",
            Prompt = prompt.Trim(),
            System = system,
            Temperature = temp,
            Tools = tools
        });

        if (!ctx.Debug.TryBegin("影子请求", out var token2, out string reason))
        {
            ctx.ShowToast(reason, ToastKind.Warn);
            return;
        }
        ctx.Debug.Audit("影子请求", "model=" + (options.Model ?? "默认") + (system == null ? "" : " system=" + system.Length + "字"));

        var runner = new DebugRunner(ctx);   // 与 StartRun 一致：UI 线程拍连接/采样快照再交给后台
        ctx.Ui.RunDetached(async c =>
        {
            DebugRunSummary summary = null;
            try
            {
                summary = await runner.RunAsync(set, options, null, token2);
                var result = summary.Results.FirstOrDefault();
                c.Ui.Post(() => OpenText(c, "影子请求", BuildShadowText(result, system)));
            }
            catch (TuiError te)
            {
                c.Ui.Post(() => c.ShowToast(te.OneLine(), ToastKind.Error));
            }
            catch (Exception ex)
            {
                c.Log.Error(ex, "影子请求失败");
                c.Ui.Post(() => c.ShowToast("影子请求失败：" + ex.Message, ToastKind.Error));
            }
            finally
            {
                c.Debug.EndRun(summary);
            }
        }, "影子请求…");
    }

    private static string BuildShadowText(DebugCaseResult r, string system)
    {
        if (r == null) return "（没有结果）";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("影子请求");
        sb.AppendLine("  模型      " + r.Model);
        sb.AppendLine("  系统提示  " + (string.IsNullOrWhiteSpace(system) ? "（未设置）" : TextWidth.Trim(TextWidth.SingleLine(system), 60)));
        sb.AppendLine("  耗时      " + r.LatencyMs + " ms（首字 " + r.FirstTokenMs + " ms）");
        sb.AppendLine("  长度      " + r.Chars + " 字 · " + r.Tokens + " token");
        if (r.PromptTokens > 0 || r.CompletionTokens > 0)
            sb.AppendLine("  用量      " + r.PromptTokens + " / " + r.CompletionTokens + " token");
        if (r.ToolTrace.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("工具轨迹");
            foreach (var t in r.ToolTrace) sb.AppendLine("  " + t);
        }
        if (!string.IsNullOrEmpty(r.Error)) sb.AppendLine("!! " + r.Error);
        if (r.Failures.Count > 0)
            foreach (var f in r.Failures) sb.AppendLine("!! " + f);
        sb.AppendLine();
        sb.AppendLine("回答");
        foreach (var line in (r.Answer ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            sb.AppendLine("  " + line);
        if (!string.IsNullOrWhiteSpace(r.Reasoning))
        {
            sb.AppendLine();
            sb.AppendLine("思考（前 20 行）");
            foreach (var line in r.Reasoning.Replace("\r\n", "\n").Split('\n').Take(20))
                sb.AppendLine("  " + line);
        }
        sb.AppendLine();
        sb.AppendLine("（未写入会话，也未产生运行目录）");
        return sb.ToString();
    }

    private static void Sql(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        string sql = string.Join(" ", args).Trim();
        if (sql.Length == 0)
        {
            ctx.ShowToast("用法：/t sql SELECT ...", ToastKind.Warn);
            return;
        }
        RunSql(ctx, sql);
    }

    /// <summary>只读查询的公开入口（工作台也走这里）。</summary>
    public static void RunSql(TuiContext ctx, string sql)
    {
        if (!Guard(ctx) || string.IsNullOrWhiteSpace(sql)) return;
        ctx.Debug.Audit("SQL", TextWidth.Limit(sql, 80));
        OpenText(ctx, "只读查询", DebugOps.SqlReport(ctx, sql.Trim()));
    }

    private static void ShowToolMatrix(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        ctx.Debug.Audit("工具矩阵", "查看");
        OpenText(ctx, "工具风险矩阵", DebugOps.ToolMatrix(ctx));
    }

    private static void DataCheck(TuiContext ctx)
    {
        if (!Guard(ctx)) return;
        ctx.Debug.Audit("数据体检", "扫描");
        OpenText(ctx, "数据体检", DebugOps.DataCheck(ctx));
    }

    private static void Trace(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        string sub = (args.FirstOrDefault() ?? "tail").ToLowerInvariant();
        switch (sub)
        {
            case "on":
                string path = ctx.Debug.EnableTrace(ctx.Chat);
                ctx.ShowToast("轨迹已开启：" + Path.GetFileName(path), ToastKind.Ok);
                return;
            case "off":
                ctx.Debug.DisableTrace(ctx.Chat);
                ctx.ShowToast("轨迹已关闭", ToastKind.Info);
                return;
            default:
                string file = ctx.Debug.TracePath;
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) file = LatestTrace(ctx);
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    ctx.ShowToast("还没有轨迹文件，先执行 /t trace on 再发一次请求", ToastKind.Warn);
                    return;
                }
                int count = 40;
                // 两种写法都认：/t trace tail 100 与更顺手的 /t trace 100
                if (args.Length > 0 && int.TryParse(args[0], out int direct)) count = Math.Clamp(direct, 5, 500);
                else if (args.Length > 1 && int.TryParse(args[1], out int n)) count = Math.Clamp(n, 5, 500);
                string[] tail;
                try { tail = File.ReadAllLines(file); }
                catch (Exception ex)
                {
                    ctx.ShowToast("读取轨迹失败：" + ex.Message, ToastKind.Error);
                    return;
                }
                var text = string.Join("\n", tail.Skip(Math.Max(0, tail.Length - count)));
                OpenText(ctx, "请求轨迹 · " + Path.GetFileName(file), text + "\n\n（" + file + "）");
                return;
        }
    }

    private static string LatestTrace(TuiContext ctx)
    {
        try
        {
            if (!Directory.Exists(ctx.Paths.DebugTraceDir)) return null;
            return Directory.EnumerateFiles(ctx.Paths.DebugTraceDir, "*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static void Baseline(TuiContext ctx, string[] args)
    {
        if (!Guard(ctx)) return;
        string sub = args.FirstOrDefault();
        if (string.Equals(sub, "clear", StringComparison.OrdinalIgnoreCase))
        {
            DebugOps.ClearBaseline(ctx.Paths);
            ctx.Debug.Audit("基线", "清除");
            ctx.ShowToast("基线已清除", ToastKind.Ok);
            return;
        }

        string dir = sub != null ? MatchRun(ctx, sub) : ctx.Debug.LastRun?.Directory ?? DebugReport.LatestRun(ctx.Paths);
        var summary = DebugReport.TryLoad(dir);
        if (summary == null)
        {
            ctx.ShowToast("找不到运行记录，先跑一次 /t run", ToastKind.Warn);
            return;
        }

        DebugOps.SetBaseline(ctx.Paths, summary);
        ctx.Debug.Audit("基线", summary.RunId);
        var lines = new List<ReaderOverlay.Line>
        {
            new("基线已设定", "Accent", true),
            new(string.Empty),
            new($"  运行    {summary.RunId}"),
            new($"  用例    {Path.GetFileName(summary.CaseFile)}"),
            new($"  模型    {summary.Model}"),
            new($"  结果    {summary.Passed}/{summary.Total} 通过"),
            new(string.Empty),
            new("/t diff 不带参数时，会自动拿基线与最近一次运行比较。", "Faint")
        };
        ctx.Ui.Open(new ReaderOverlay("运行基线", lines));
    }

    /// <summary>供工作台等处按名字触发内置诊断（与 /t 子命令同一实现）。</summary>
    public static void RunBuiltin(TuiContext ctx, string key)
    {
        switch (key)
        {
            case "sys": ShowEnvironment(ctx); break;
            case "http": Probe(ctx, new[] { "--chat" }); break;
            case "prompt": ctx.ShowToast("影子请求请用 /t prompt <文本>", ToastKind.Info); break;
            case "sql": ctx.ShowToast("用法：/t sql SELECT ...", ToastKind.Info); break;
            case "tools": ShowToolMatrix(ctx); break;
            case "check": DataCheck(ctx); break;
            case "trace": Trace(ctx, new[] { ctx.Debug?.TraceEnabled == true ? "off" : "on" }); break;
            case "baseline": Baseline(ctx, Array.Empty<string>()); break;
        }
    }

    /// <summary>用例文件解析：先按传入路径，再在用例目录里按名字匹配。</summary>
    public static string ResolveCaseFile(TuiContext ctx, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string candidate = raw.Trim().Trim('"');
        if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        string inCases = Path.Combine(ctx.Paths.DebugCasesDir, candidate);
        if (File.Exists(inCases)) return inCases;
        if (!candidate.Contains('.')) 
        {
            string withJson = inCases + ".json";
            if (File.Exists(withJson)) return withJson;
        }
        return DebugCaseFile.Discover(ctx.Paths.DebugCasesDir)
            .FirstOrDefault(p => Path.GetFileName(p).Contains(candidate, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>解析 --key value / --key=value 形式的选项；未知选项忽略并记入备注。</summary>
    public static DebugRunOptions ParseOptions(string[] tokens)
    {
        var options = new DebugRunOptions();
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (!token.StartsWith("--")) continue;
            string key = token.Substring(2);
            string value = null;
            int eq = key.IndexOf('=');
            if (eq >= 0)
            {
                value = key.Substring(eq + 1);
                key = key.Substring(0, eq);
            }
            string lower = key.ToLowerInvariant();
            if (eq < 0)
            {
                if (lower == "stop-on-fail")
                {
                    // 布尔开关不吞后面的词：只有显式写 true/false 才当作它的值
                    if (i + 1 < tokens.Length && IsBoolWord(tokens[i + 1])) value = tokens[++i];
                }
                else if (i + 1 < tokens.Length && !tokens[i + 1].StartsWith("--"))
                {
                    value = tokens[++i];
                }
            }

            switch (lower)
            {
                case "model":
                case "m":
                    options.Model = value;
                    break;
                case "tag":
                case "t":
                    options.TagFilter = value;
                    break;
                case "concurrency":
                case "c":
                    if (int.TryParse(value, out int c)) options.Concurrency = Math.Clamp(c, 1, 8);
                    break;
                case "timeout":
                    if (int.TryParse(value, out int t)) options.TimeoutSec = Math.Clamp(t, 5, 900);
                    break;
                case "rounds":
                    if (int.TryParse(value, out int r)) options.ToolRounds = Math.Clamp(r, 0, 8);
                    break;
                case "stop-on-fail":
                    options.StopOnFail = value == null || !value.Equals("false", StringComparison.OrdinalIgnoreCase);
                    break;
                case "note":
                    options.Note = value;
                    break;
                case "system":
                    options.SystemOverride = value;
                    break;
                case "allow-tools":
                case "allowtools":
                case "allow":
                    AddAllowTools(options, value);
                    break;
            }
        }
        return options;
    }

    /// <summary>把逗号/分号/空格分隔的工具名并入放行名单（批量入口与命令行共用）。</summary>
    public static void AddAllowTools(DebugRunOptions options, string value)
    {
        if (options == null || string.IsNullOrWhiteSpace(value)) return;
        foreach (string part in value.Split(new[] { ',', ';', ' ', '，', '、' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string name = part.Trim();
            if (name.Length > 0) options.AllowTools.Add(name);
        }
    }
}
