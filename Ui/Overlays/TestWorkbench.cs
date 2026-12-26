using Crux.App;
using Crux.Core;
using Crux.Debug;
using Crux.Input;
using Crux.Models;

namespace Crux.Ui.Overlays;

/// <summary>
/// 调试工作台：不用记命令也能完成"选用例 → 跑一遍 → 看结果"。
/// 左半部分是可用例文件与历史运行，Enter 直接执行或查看，R 刷新，O 打开结果目录。
/// 仅在调试模式下可达。
/// </summary>
public sealed class TestWorkbenchOverlay : Overlay
{
    private sealed class Row
    {
        public string Header;
        public string Label;
        public string Hint;
        public string Right;
        public string Token = "TextDim";
        public Action Run;
        public bool IsHeader => Header != null;
    }

    private readonly List<Row> _rows = new();
    private int _selected;
    private string _status = string.Empty;

    public override string Title => "调试工作台";
    public override string TitleRight => _rows.Count(r => !r.IsHeader) + " 项";
    public override string Hint => "Enter 运行/查看 · R 刷新 · O 打开目录 · N 新模板 · Esc 关闭";

    public override void OnOpen(TuiContext ctx)
    {
        if (ctx.Debug == null) return;
        Reload(ctx);
    }

    private void Reload(TuiContext ctx)
    {
        _rows.Clear();
        var files = DebugCaseFile.Discover(ctx.Paths.DebugCasesDir);
        var runs = DebugReport.RecentRuns(ctx.Paths, 8);
        var latestByFile = new Dictionary<string, DebugRunSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in runs)
        {
            var summary = DebugReport.TryLoad(dir);
            if (summary == null || string.IsNullOrWhiteSpace(summary.CaseFile)) continue;
            string key = Path.GetFileName(summary.CaseFile);
            if (!latestByFile.ContainsKey(key)) latestByFile[key] = summary;
        }

        _rows.Add(new Row { Header = "用例文件" });
        if (files.Count == 0)
            _rows.Add(new Row { Label = "（用例目录为空）", Hint = "按 N 生成模板，或把 JSON 用例放进 " + ctx.Paths.DebugCasesDir, Token = "Muted" });

        foreach (var file in files)
        {
            string label = Path.GetFileName(file);
            string hint;
            string right;
            string token = "TextDim";
            List<DebugCase> cases = null;
            try
            {
                var set = DebugCaseFile.Load(file);
                cases = set.Cases;
                var tags = cases.SelectMany(c => c.Tags).Distinct().OrderBy(t => t).Take(4).ToList();
                hint = tags.Count > 0 ? "标签 " + string.Join("/", tags) : (cases.FirstOrDefault()?.Prompt ?? string.Empty);
                right = cases.Count + " 条";
                if (latestByFile.TryGetValue(label, out var last))
                {
                    right = $"{last.Passed}/{last.Total}";
                    token = last.Failed == 0 ? "Success" : "Warning";
                }
            }
            catch (TuiError te)
            {
                hint = te.Message;
                right = "解析失败";
                token = "Error";
            }

            _rows.Add(new Row
            {
                Label = label,
                Hint = TextWidth.SingleLine(hint ?? string.Empty),
                Right = right,
                Token = token,
                Run = () => RunFile(ctx, file)
            });
        }

        _rows.Add(new Row { Header = "最近运行" });
        if (runs.Count == 0)
            _rows.Add(new Row { Label = "（暂无运行记录）", Hint = "跑一次用例后这里会出现结果", Token = "Muted" });
        foreach (var dir in runs)
        {
            var summary = DebugReport.TryLoad(dir);
            if (summary == null)
            {
                _rows.Add(new Row { Label = Path.GetFileName(dir), Hint = "结果文件缺失", Token = "Error" });
                continue;
            }
            _rows.Add(new Row
            {
                Label = summary.RunId,
                Hint = $"{Path.GetFileName(summary.CaseFile)} · {summary.Model} · 平均 {summary.AvgLatencyMs:0}ms",
                Right = $"{summary.Passed}/{summary.Total}",
                Token = summary.Failed == 0 ? "Success" : "Warning",
                Run = () => ShowRun(ctx, summary)
            });
        }

        // 诊断区：与 /t 子命令同一实现，省得记参数。
        _rows.Add(new Row { Header = "诊断" });
        var baseline = DebugOps.GetBaseline(ctx.Paths);
        _rows.Add(new Row
        {
            Label = "环境与运行时",
            Hint = "版本 / 进程 / 终端能力 / 连接 / 磁盘",
            Right = "sys",
            Token = "Info",
            Run = () => RunBuiltin(ctx, "sys")
        });
        _rows.Add(new Row
        {
            Label = "端点探针",
            Hint = "状态码、延迟、模型清单，并验一次最小补全",
            Right = "http",
            Token = "Info",
            Run = () => RunBuiltin(ctx, "http")
        });
        _rows.Add(new Row
        {
            Label = "工具风险矩阵",
            Hint = ToolsHint(ctx.Tools.All.Count),
            Right = "tools",
            Run = () => RunBuiltin(ctx, "tools")
        });
        _rows.Add(new Row
        {
            Label = "数据体检",
            Hint = "会话文件、事实双份、索引计数、配置可解析性",
            Right = "check",
            Run = () => RunBuiltin(ctx, "check")
        });
        _rows.Add(new Row
        {
            Label = "请求轨迹",
            Hint = ctx.Debug.TraceEnabled ? "正在录制，Enter 关闭" : "Enter 开始录制（只记请求结构）",
            Right = ctx.Debug.TraceEnabled ? "开" : "关",
            Token = ctx.Debug.TraceEnabled ? "Success" : "TextDim",
            Run = () => RunBuiltin(ctx, "trace")
        });
        _rows.Add(new Row
        {
            Label = "运行基线",
            Hint = baseline == null ? "把最近一次运行设为基线，diff 默认比它" : $"当前基线 {baseline.RunId} · {baseline.Model}",
            Right = baseline == null ? "未设" : "已设",
            Token = baseline == null ? "TextDim" : "Success",
            Run = () => RunBuiltin(ctx, "baseline")
        });
        _rows.Add(new Row
        {
            Label = "只读 SQL",
            Hint = "查投影库：把 /t sql 填进输入框",
            Right = "sql",
            Run = () => FillInput(ctx, "/t sql ")
        });
        _rows.Add(new Row
        {
            Label = "影子请求",
            Hint = "试提示词：把 /t prompt 填进输入框，不写会话",
            Right = "prompt",
            Run = () => FillInput(ctx, "/t prompt ")
        });

        if (_selected < 0 || _selected >= _rows.Count || _rows[_selected].IsHeader)
            _selected = Math.Max(0, _rows.FindIndex(r => !r.IsHeader));
    }

    /// <summary>工作台里跑内置诊断：先关工作台，避免结果面板压在工作台上面。</summary>
    private static void RunBuiltin(TuiContext ctx, string key)
    {
        ctx.Ui.CloseTop();
        DebugCommands.RunBuiltin(ctx, key);
    }

    /// <summary>需要长参数的项：关掉工作台，把命令前缀填进输入框让用户接着写。</summary>
    private static void FillInput(TuiContext ctx, string prefix)
    {
        ctx.Ui.CloseTop();
        ctx.State.SetInput(prefix);
    }

    private static void RunFile(TuiContext ctx, string file)
    {
        DebugCaseSet set;
        try
        {
            set = DebugCaseFile.Load(file);
        }
        catch (TuiError te)
        {
            ctx.ShowToast(te.OneLine(), ToastKind.Error);
            return;
        }
        ctx.Ui.CloseTop();
        DebugCommands.StartRun(ctx, set, new DebugRunOptions());
    }

    private static void ShowRun(TuiContext ctx, DebugRunSummary summary)
    {
        var lines = new List<ReaderOverlay.Line>
        {
            new($"运行 {summary.RunId}", "Accent", true),
            new(string.Empty),
            new($"  结果  {summary.Passed}/{summary.Total} 通过 · 平均 {summary.AvgLatencyMs:0}ms · {summary.TotalTokens} token"),
            new($"  模型  {summary.Model}"),
            new($"  用例  {summary.CaseFile}", "Muted"),
            new(string.Empty)
        };
        foreach (var r in summary.Results)
        {
            string tail = r.Ok ? $"{r.LatencyMs}ms · {r.Chars} 字" : (r.Error ?? string.Join("；", r.Failures));
            lines.Add(new($"  {(r.Ok ? "✓" : "✗")} {TextWidth.Pad(r.CaseId, 18)} {TextWidth.Trim(tail, 56)}", r.Ok ? "Success" : "Warning"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("报告：" + (summary.ReportPath ?? "—"), "Faint"));
        ctx.Ui.Open(new ReaderOverlay("运行结果", lines));
    }

    private static void OpenFolder(TuiContext ctx)
    {
        try
        {
            Directory.CreateDirectory(ctx.Paths.DebugRunsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ctx.Paths.DebugRoot) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ctx.ShowToast("打开目录失败：" + ex.Message, ToastKind.Error);
        }
    }

    /// <summary>工具风险矩阵那一行的说明：数量跟注册表走，不写死（旧版固定写 12 个，新增工具后立刻过时）。</summary>
    public static string ToolsHint(int count) => $"{count} 个工具的固有档位与探针判定（不执行）";

    private static void NewTemplate(TuiContext ctx)
    {
        try
        {
            Directory.CreateDirectory(ctx.Paths.DebugCasesDir);
            string path = DebugCaseFile.UniqueTemplatePath(ctx.Paths.DebugCasesDir, DateTimeOffset.Now);
            string name = Path.GetFileName(path);
            string model = ctx.State.Current?.ModelId ?? string.Empty;
            if (model.Equals("Auto", StringComparison.OrdinalIgnoreCase)) model = string.Empty;
            File.WriteAllText(path, DebugCaseFile.SampleJson(model), new System.Text.UTF8Encoding(false));
            ctx.ShowToast($"已生成：{name}", ToastKind.Ok);
        }
        catch (Exception ex)
        {
            ctx.ShowToast("生成失败：" + ex.Message, ToastKind.Error);
        }
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        var debug = ctx.Debug;
        if (debug == null) return;

        int height = Math.Clamp(_rows.Count + 9, 12, Math.Max(12, ctx.Term.Height - 2));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 84, height);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        // 顶部：模式 + 操作员 + 进入时间，进面板第一眼就能确认"这是内部调试，不是正常使用"。
        canvas.FillRect(content.Left, content.Top, content.Width, 1, t["Text"], t["PanelAlt"]);
        var head = new LineBuilder(content.Width, t["PanelAlt"]);
        head.Add(" 内部调试 ", t["AppBg"], true, t["Error"]);
        head.Add("  " + debug.OperatorLabel, t["Text"]);
        head.Add("  ·  进入 " + debug.StartedAt.ToString("MM-dd HH:mm"), t["Muted"]);
        if (debug.Busy)
            head.Add("  ·  运行中", t["Warning"], true);
        head.Close();
        canvas.DrawRow(content.Top, content.Left, head);

        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 3);
        var window = ListWindow.Compute(_selected, _rows.Count, Math.Max(1, listRect.Height));
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _rows.Count) break;
            var row = _rows[idx];
            int screenRow = listRect.Top + i;

            if (row.IsHeader)
            {
                var hb = new LineBuilder(listRect.Width, t["PanelBg"]);
                hb.Add(" " + row.Header, t["Accent"], true);
                hb.Add(new string('─', Math.Max(0, listRect.Width - hb.Used - 1)), t["BorderSoft"]);
                hb.Close();
                canvas.DrawRow(screenRow, listRect.Left, hb);
                continue;
            }

            bool sel = idx == _selected && row.Run != null;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(TextWidth.Pad(TextWidth.Trim(row.Label, 28), 28), sel ? t["Text"] : t[row.Token], sel);
            int rightW = string.IsNullOrEmpty(row.Right) ? 0 : TextWidth.Of(row.Right) + 2;
            int hintRoom = listRect.Width - lb.Used - rightW - 2;
            if (hintRoom > 6) lb.Add(TextWidth.Trim(row.Hint ?? string.Empty, hintRoom), t["Muted"]);
            if (rightW > 0) lb.Add(" " + row.Right + " ", t[row.Token]);
            lb.Close();
            canvas.DrawRow(screenRow, listRect.Left, lb);
        }

        string footer = string.IsNullOrEmpty(_status) ? debug.LastStatus : _status;
        canvas.Text(Bounds.Bottom - 3, content.Left + 1, TextWidth.Trim(footer, content.Width - 2), t["Faint"], t["PanelBg"], false, content.Width - 2);
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        var debug = ctx.Debug;
        if (debug == null) return OverlayResult.Close;

        if (HandleListKey(key, ref _selected, _rows.Count, Math.Max(1, Bounds.Height - 9)))
        {
            SkipHeader();
            return OverlayResult.None;
        }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (_selected >= 0 && _selected < _rows.Count && _rows[_selected].Run != null)
                {
                    _rows[_selected].Run();
                    return OverlayResult.None;
                }
                return OverlayResult.None;
            case ConsoleKey.R:
                Reload(ctx);
                _status = "已刷新";
                return OverlayResult.None;
            case ConsoleKey.O:
                OpenFolder(ctx);
                return OverlayResult.None;
            case ConsoleKey.N:
                NewTemplate(ctx);
                Reload(ctx);
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }

    /// <summary>上下移动时跳过分类标题，避免焦点停在不可执行的行上。</summary>
    private void SkipHeader()
    {
        if (_rows.Count == 0) return;
        if (!_rows[_selected].IsHeader) return;
        for (int i = _selected + 1; i < _rows.Count; i++)
        {
            if (_rows[i].IsHeader) continue;
            _selected = i;
            return;
        }
        for (int i = _selected - 1; i >= 0; i--)
        {
            if (_rows[i].IsHeader) continue;
            _selected = i;
            return;
        }
    }
}
