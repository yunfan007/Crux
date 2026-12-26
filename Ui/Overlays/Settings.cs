using System.Diagnostics;
using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Intel;
using Crux.Models;
using Crux.Services;

namespace Crux.Ui.Overlays;

/// <summary>
/// 设置中心：5 个一级分类 / 37 个叶子，指针 + 20 宽标签 + 右侧当前值，
/// 末行显示当前节点说明。叶子若打开子面板则关闭时返回 $true 触发背景重铺。
/// </summary>
public sealed class SettingsOverlay : Overlay
{
    private sealed class Node
    {
        public string Id;
        public string Label;
        public string Hint;
        public List<Node> Children = new();
    }

    private readonly List<Node> _roots;
    private readonly Stack<(List<Node> Nodes, int Index)> _stack = new();
    private Rect _content;

    public SettingsOverlay()
    {
        _roots = BuildTree();
        _stack.Push((_roots, 0));
    }

    public override bool DimBackdrop => false;
    public override string Title => _stack.Count == 1 ? "设置中心" : "设置中心 · " + GroupLabel();
    public override string TitleRight => _stack.Count == 1 ? $"{_roots.Count} 组 · {CountLeaves(_roots)} 项" : "↑↓ 选择 · Enter 进入 · Esc 返回";
    public override string Hint => _stack.Count == 1 ? "↑↓ 选择 · Enter 进入 · Esc 关闭 · 改动即时生效" : "Enter 进入/执行 · Esc 返回上级";

    private List<Node> Current => _stack.Peek().Nodes;
    private int Selected { get => _stack.Peek().Index; set { var top = _stack.Pop(); _stack.Push((top.Nodes, value)); } }

    private string GroupLabel() => _roots.FirstOrDefault(r => r.Children == Current)?.Label ?? "分组";

    private static int CountLeaves(IEnumerable<Node> nodes) =>
        nodes.Sum(n => n.Children.Count == 0 ? 1 : CountLeaves(n.Children));

    private static List<Node> BuildTree()
    {
        Node Leaf(string id, string label, string hint) => new() { Id = id, Label = label, Hint = hint };
        Node Group(string id, string label, string hint, params Node[] children) => new()
        {
            Id = id,
            Label = label,
            Hint = hint,
            Children = children.ToList()
        };

        return new List<Node>
        {
            Group("g-model", "模型与推理", "采样、系统提示词、当前模型、小模型阈值与自动路由",
                Leaf("model-settings", "采样与参数", "预设、温度/Top-P/Top-K/Min-P/重复惩罚/最大 Token"),
                Leaf("sysprompt", "系统提示词", "AI 的角色与行为准则"),
                Leaf("prompt-presets", "提示词模板", "工具教学、简洁助手、代码助手、翻译、讲解老师"),
                Leaf("model-current", "当前模型", "从模型清单选一个；可设 Auto"),
                Leaf("modelsize", "小模型思考阈值", "严格小于该参数量(B)的模型强制开启思考，等于阈值不触发"),
                Leaf("toolhint", "工具调用提示", "注入示例，教小模型用工具而不是反问"),
                Leaf("silent", "多步静默执行", "工具内部串联，只出最终结果"),
                Leaf("auto-enabled", "自动路由", "开启后由任务信号选择模型"),
                Leaf("auto-latency-budget", "延迟预算", "500–30000ms"),
                Leaf("auto-cost-weight", "成本权重", "0–2"),
                Leaf("auto-local-first", "本地优先", "同分时优先内置端点"),
                Leaf("auto-exclude", "排除模型", "逗号分隔 Id 列表"),
                Leaf("auto-classifier", "意图分类方式", "rules 或 model")),
            Group("g-conn", "连接与工具", "端点、工具集、确认策略与本会话白名单",
                Leaf("connection", "连接与 API", "端点/地址/密钥/思考模式/超时"),
                Leaf("toolset", "工具集", "关闭 / 全集两态，默认全集；Auto 不会替你降级"),
                Leaf("toolpolicy", "工具确认策略", "会改动本机的工具先询问 / 全部自动执行（高危始终询问）"),
                Leaf("toolwhitelist", "本会话工具白名单", "Enter 清空；高危工具永不进入白名单")),
            Group("g-ui", "界面与显示", "主题、侧栏、状态栏、输出方式与耗时显示",
                Leaf("theme", "界面主题", "切换配色，移动光标即时预览"),
                Leaf("sidebar", "左侧导航栏", "宽屏固定显示会话与模型列表"),
                Leaf("rail", "右侧状态栏", "宽屏显示模型状态、主机负载与 Token 消耗"),
                Leaf("typewriter", "打字机输出", "逐帧显示流式输出，可随时中断"),
                Leaf("showtime", "响应时间显示", "切换是否在消息头显示耗时与首字延迟")),
            Group("g-retrieval", "检索与事实", "RAG 索引与事实锚定的参数",
                Leaf("rag-enabled", "RAG 开关", "开启后索引长期数据"),
                Leaf("rag-embedding", "嵌入模型", "按回退链解析"),
                Leaf("rag-dim", "向量维度", "默认 1024"),
                Leaf("rag-chunk", "分块大小", "128–2048"),
                Leaf("rag-overlap", "重叠 token", "0–256"),
                Leaf("rag-topk", "检索条数", "1–20"),
                Leaf("rag-threshold", "相似度阈值", "0–1"),
                Leaf("rag-budget", "注入 token 上限", "256–8192；事实块固定 1024"),
                Leaf("ground-enabled", "事实锚定", "两路事实约束回答"),
                Leaf("ground-sql", "SQL 通道", "精确事实查表"),
                Leaf("ground-rag", "向量通道", "依赖 RAG 开关"),
                Leaf("ground-fusion", "融合策略", "sql-first/rag-first/weighted"),
                Leaf("ground-confidence", "置信阈值", "0–1"),
                Leaf("ground-verify", "回答校验", "比对数字/日期/专名")),
            Group("g-sys", "系统与帮助", "版本、构建号、快捷键与运行信息",
                Leaf("about", "关于", "版本、构建号与简介"),
                Leaf("help", "快捷键帮助", "全部按键与用法"))
        };
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int count = Current.Count;
        int h = Math.Min(ctx.Term.Height - 2, count + 6);
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 80, h);
        _content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        int row = _content.Top;
        bool atRoot = _stack.Count == 1;
        int visible = Math.Max(1, _content.Height - 2);

        for (int i = 0; i < Math.Min(count, visible); i++)
        {
            var node = Current[i];
            bool sel = i == Selected;
            string value = atRoot ? $"{node.Children.Count} 项" : ValueOf(node.Id, ctx);
            string suffix = atRoot ? "›" : null;
            string label = atRoot ? $"{i + 1}. {node.Label}" : node.Label;
            PanelPainter.DrawListRow(canvas, Bounds, row + i, sel, label, value, 20, t, ctx.Glyphs, suffix);
        }

        string hint = atRoot
            ? (Current[Math.Clamp(Selected, 0, count - 1)].Hint ?? "选择分组进入；改动立即生效并落盘")
            : Current[Math.Clamp(Selected, 0, count - 1)].Hint;
        canvas.Text(_content.Top + _content.Height - 3, _content.Left + 1, TextWidth.Trim(hint, _content.Width - 2), t["Faint"], t["PanelBg"], false, _content.Width - 2);
    }

    /// <summary>叶子当前值。</summary>
    public static string ValueOf(string id, TuiContext ctx)
    {
        var s = ctx.State;
        var session = s.Current;
        var conn = ctx.Connection;
        switch (id)
        {
            case "model-settings": return $"{SamplingPresets.LabelOf(session?.SamplingName ?? "balanced")} · 温度 {session?.Sampling.Temp ?? 0.7:0.00}";
            case "sysprompt":
                string sp = session?.SystemPrompt ?? string.Empty;
                return string.IsNullOrWhiteSpace(sp) ? "（空）" : TextWidth.Trim(TextWidth.SingleLine(sp), 22);
            case "model-current": return session?.ModelId ?? "Auto";
            case "connection": return $"{conn.ModeLabel} · {ctx.DisplayAddress()}";
            case "toolset": return ToolSets.Label(ctx.EffectiveToolSet());
            case "toolpolicy": return ToolPolicies.Label(conn.ToolPolicy);
            case "toolwhitelist":
                int wl = session?.ToolAllowlist?.Count ?? 0;
                return wl == 0 ? "（空）" : $"{wl} 个：{TextWidth.Trim(string.Join(",", session.ToolAllowlist), 20)}";
            case "theme": return ctx.Theme.Label;
            case "sidebar": return s.ShowSidebar ? "开启" : "关闭";
            case "rail": return s.ShowRightRail ? "开启" : "关闭";
            case "typewriter": return s.Typewriter ? "开启" : "关闭";
            case "toolhint": return s.ToolHintOnSession ? "开启" : "关闭";
            case "silent": return s.SilentToolExec ? "开启" : "关闭";
            case "modelsize": return $"< {ParamSize.Format(s.SmallThinkThresholdB)} B 强制思考";
            case "about": return StaticContent.BuildId;
            case "help": return "F1";
            case "showtime": return s.ShowResponseTime ? "显示" : "隐藏";
            case "auto-enabled": return ctx.Auto.Enabled ? "开启" : "关闭";
            case "auto-latency-budget": return $"{ctx.Auto.Preferences.LatencyBudgetMs} ms";
            case "auto-cost-weight": return $"{ctx.Auto.Preferences.CostWeight:0.0}";
            case "auto-local-first": return ctx.Auto.Preferences.LocalFirst ? "开启" : "关闭";
            case "auto-exclude": return ctx.Auto.Preferences.ExcludeIds.Count == 0 ? "（无）" : $"{ctx.Auto.Preferences.ExcludeIds.Count} 个";
            case "auto-classifier": return ctx.Auto.Preferences.Classifier;
            case "rag-enabled": return ctx.Rag.State.Enabled ? "开启" : "关闭";
            case "rag-embedding": return ctx.Rag.EmbeddingDisplay();
            case "rag-dim": return $"{ctx.Rag.State.Dim} 维";
            case "rag-chunk": return $"{ctx.Rag.State.ChunkSize} token";
            case "rag-overlap": return $"{ctx.Rag.State.Overlap} token";
            case "rag-topk": return $"{ctx.Rag.State.TopK} 条";
            case "rag-threshold": return $"{ctx.Rag.State.Threshold:0.00}";
            case "rag-budget": return $"{ctx.Rag.State.Budget} token";
            case "ground-enabled": return ctx.Ground.State.Enabled ? "开启" : "关闭";
            case "ground-sql": return ctx.Ground.State.SqlEnabled ? "开启" : "关闭";
            case "ground-rag":
                if (!ctx.Rag.State.Enabled) return "依赖 RAG";
                return ctx.Ground.State.RagEnabled ? "开启" : "关闭";
            case "ground-fusion": return ctx.Ground.State.FusionMode;
            case "ground-confidence": return $"{ctx.Ground.State.ConfidenceThreshold:0.00}";
            case "ground-verify": return ctx.Ground.State.VerifyEnabled ? "开启" : "关闭";
        }
        return string.Empty;
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        var list = Current;
        int index = Selected;
        if (HandleListKey(key, ref index, list.Count, Math.Max(1, _content.Height - 4)))
        {
            Selected = index;
            return OverlayResult.None;
        }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (_stack.Count == 1)
                {
                    _stack.Push((list[Selected].Children, 0));
                    return OverlayResult.None;
                }
                return Activate(Current[Selected].Id, ctx);
            case ConsoleKey.Escape:
                if (_stack.Count > 1)
                {
                    _stack.Pop();
                    return OverlayResult.None;
                }
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }

    /// <summary>叶子执行体。</summary>
    private OverlayResult Activate(string id, TuiContext ctx)
    {
        var s = ctx.State;
        var session = s.Current;
        var conn = ctx.Connection;
        void SaveSettings() => ctx.SettingsService.Save();
        void SaveSession() { if (session != null) ctx.SessionSvc.Save(session); }

        switch (id)
        {
            case "model-settings":
                ctx.Ui.Open(new SamplingOverlay());
                return OverlayResult.None;
            case "sysprompt":
                ctx.Ui.Open(new PromptOverlay("系统提示词", "系统提示词", session?.SystemPrompt ?? string.Empty,
                    "留空表示不设置；回车保存", text =>
                    {
                        if (session == null || text == null) return;
                        session.SystemPrompt = text;
                        SaveSession();
                        ctx.ShowToast("系统提示词已保存", ToastKind.Ok);
                    }));
                return OverlayResult.None;
            case "prompt-presets":
                ctx.Ui.Open(new PromptPresetOverlay());
                return OverlayResult.None;
            case "model-current":
                ctx.Ui.Open(new ModelPickerOverlay(ctx));
                return OverlayResult.None;
            case "connection":
                ctx.Ui.Open(new ConnectionOverlay());
                return OverlayResult.None;
            case "toolset":
                conn.ToolSet = ToolSets.Next(conn.ToolSet);
                if (session != null) session.ToolSet = conn.ToolSet;
                SaveSession();
                ctx.ShowToast($"工具集：{ToolSets.Label(conn.ToolSet)}", ToastKind.Ok);
                return OverlayResult.None;
            case "toolpolicy":
                conn.ToolPolicy = ToolPolicies.Next(conn.ToolPolicy);
                SaveSession();
                ctx.ShowToast($"工具确认：{ToolPolicies.Label(conn.ToolPolicy)}", ToastKind.Ok);
                return OverlayResult.None;
            case "toolwhitelist":
                if (session == null) return OverlayResult.None;
                int cleared = session.ToolAllowlist?.Count ?? 0;
                session.ToolAllowlist = new List<string>();
                SaveSession();
                ctx.ShowToast(cleared == 0 ? "白名单本来就是空的" : $"已清空 {cleared} 个白名单工具", cleared == 0 ? ToastKind.Info : ToastKind.Ok);
                return OverlayResult.None;
            case "theme":
                ctx.Ui.Open(new ThemePickerOverlay(ctx));
                return OverlayResult.None;
            case "sidebar":
                s.ShowSidebar = !s.ShowSidebar;
                if (!s.ShowSidebar) s.Focus = "input";
                ctx.Settings.ShowSidebar = s.ShowSidebar;
                SaveSettings();
                return OverlayResult.None;
            case "rail":
                s.ShowRightRail = !s.ShowRightRail;
                ctx.Settings.ShowRightRail = s.ShowRightRail;
                SaveSettings();
                return OverlayResult.None;
            case "typewriter":
                s.Typewriter = !s.Typewriter;
                ctx.Settings.Typewriter = s.Typewriter;
                SaveSettings();
                ctx.ShowToast($"打字机：{(s.Typewriter ? "开启" : "关闭")}", ToastKind.Ok);
                return OverlayResult.None;
            case "toolhint":
                ToggleToolHint(ctx);
                return OverlayResult.None;
            case "silent":
                s.SilentToolExec = !s.SilentToolExec;
                ctx.Settings.SilentToolExec = s.SilentToolExec;
                SaveSettings();
                ctx.ShowToast($"静默执行：{(s.SilentToolExec ? "开启" : "关闭")}", ToastKind.Ok);
                return OverlayResult.None;
            case "modelsize":
                ctx.Ui.Open(new PromptOverlay("小模型思考阈值", "阈值 (B)", ParamSize.Format(s.SmallThinkThresholdB),
                    "严格小于该参数量才强制思考；空或 ≤0 回默认 2", text =>
                    {
                        double v = NumberText.TryParseFinite(text, out double parsed) && parsed > 0 ? parsed : 2;
                        s.SmallThinkThresholdB = v;
                        ctx.Settings.SmallThinkThresholdB = v;
                        SaveSettings();
                        ctx.ShowToast($"阈值：{ParamSize.Format(v)} B", ToastKind.Ok);
                    }, numeric: true));
                return OverlayResult.None;
            case "about":
                ctx.Ui.Open(new ReaderOverlay("关于", StaticContent.About()));
                return OverlayResult.None;
            case "help":
                ctx.Ui.Open(new ReaderOverlay("快捷键帮助", StaticContent.Help(ctx.Debug)));
                return OverlayResult.None;
            case "showtime":
                s.ShowResponseTime = !s.ShowResponseTime;
                ctx.Settings.ShowResponseTime = s.ShowResponseTime;
                SaveSettings();
                return OverlayResult.None;
            case "auto-enabled":
                ctx.Auto.Enabled = !ctx.Auto.Enabled;
                SaveSettings();
                ctx.ShowToast($"自动路由：{(ctx.Auto.Enabled ? "开启" : "关闭")}", ToastKind.Ok);
                return OverlayResult.None;
            case "auto-latency-budget":
                ctx.Ui.Open(new PromptOverlay("延迟预算", "毫秒 (500–30000)", ctx.Auto.Preferences.LatencyBudgetMs.ToString(),
                    "超出预算的模型在评分中降权", text =>
                    {
                        if (!NumberText.TryParseInt(text, out int v)) return;
                        ctx.Auto.Preferences.LatencyBudgetMs = Math.Clamp(v, 500, 30000);
                        ctx.Settings.Auto = ctx.Auto.Preferences;
                        SaveSettings();
                    }, numeric: true));
                return OverlayResult.None;
            case "auto-cost-weight":
                ctx.Ui.Open(new PromptOverlay("成本权重", "0–2", NumberText.Format(ctx.Auto.Preferences.CostWeight, "0.0"),
                    "成本权重越高越倾向低价模型", text =>
                    {
                        if (!NumberText.TryParseFinite(text, out double v)) return;
                        ctx.Auto.Preferences.CostWeight = Math.Clamp(v, 0, 2);
                        ctx.Settings.Auto = ctx.Auto.Preferences;
                        SaveSettings();
                    }, numeric: true));
                return OverlayResult.None;
            case "auto-local-first":
                ctx.Auto.Preferences.LocalFirst = !ctx.Auto.Preferences.LocalFirst;
                ctx.Settings.Auto = ctx.Auto.Preferences;
                SaveSettings();
                return OverlayResult.None;
            case "auto-exclude":
                ctx.Ui.Open(new PromptOverlay("排除模型", "逗号分隔的模型 Id", string.Join(",", ctx.Auto.Preferences.ExcludeIds),
                    "被排除的模型仍显示在选择器中，但不参与路由评分", text =>
                    {
                        if (text == null) return;
                        ctx.Auto.Preferences.ExcludeIds = text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
                        ctx.Settings.Auto = ctx.Auto.Preferences;
                        SaveSettings();
                    }));
                return OverlayResult.None;
            case "auto-classifier":
                ctx.Auto.Preferences.Classifier = ctx.Auto.Preferences.Classifier == "rules" ? "model" : "rules";
                ctx.Settings.Auto = ctx.Auto.Preferences;
                SaveSettings();
                return OverlayResult.None;
            case "rag-enabled":
                if (ctx.Rag.State.Enabled)
                {
                    ctx.Rag.State.Enabled = false;
                    ctx.ShowToast("RAG：关闭", ToastKind.Info);
                }
                else if (ctx.Rag.TryEnable(out string reason))
                {
                    ctx.ShowToast("RAG：开启", ToastKind.Ok);
                }
                else
                {
                    ctx.ShowToast(reason, ToastKind.Warn);
                }
                SaveSettings();
                return OverlayResult.None;
            case "rag-embedding":
                ctx.Ui.Open(new PromptOverlay("嵌入模型", "模型 Id", ctx.Rag.State.EmbeddingModel,
                    "内置端点已提供嵌入模型时，此处填写不生效（显示 内置端点：<Id>）", text =>
                    {
                        if (text == null) return;
                        ctx.Rag.State.EmbeddingModel = text.Trim();
                        SaveSettings();
                    }));
                return OverlayResult.None;
            case "rag-dim":
                PromptNumber(ctx, "向量维度", "维度", ctx.Rag.State.Dim, 64, 4096, v =>
                {
                    if (ctx.Rag.State.Dim == v) return;
                    ctx.Rag.State.Dim = v;
                    SaveSettings();
                    ctx.ShowToast("维度已变更，需重建索引（/rag index）", ToastKind.Warn);
                });
                return OverlayResult.None;
            case "rag-chunk":
                PromptNumber(ctx, "分块大小", "128–2048", ctx.Rag.State.ChunkSize, 128, 2048, v =>
                {
                    if (ctx.Rag.State.Overlap >= v) ctx.Rag.State.Overlap = Math.Max(0, v - 1);
                    ctx.Rag.State.ChunkSize = v;
                    SaveSettings();
                });
                return OverlayResult.None;
            case "rag-overlap":
                PromptNumber(ctx, "重叠 token", "0–256，须小于分块", ctx.Rag.State.Overlap, 0, Math.Min(256, ctx.Rag.State.ChunkSize - 1), v =>
                {
                    ctx.Rag.State.Overlap = v;
                    SaveSettings();
                });
                return OverlayResult.None;
            case "rag-topk":
                PromptNumber(ctx, "检索条数", "1–20", ctx.Rag.State.TopK, 1, 20, v => { ctx.Rag.State.TopK = v; SaveSettings(); });
                return OverlayResult.None;
            case "rag-threshold":
                PromptDouble(ctx, "相似度阈值", "0–1", ctx.Rag.State.Threshold, 0, 1, v => { ctx.Rag.State.Threshold = v; SaveSettings(); });
                return OverlayResult.None;
            case "rag-budget":
                PromptNumber(ctx, "注入 token 上限", "256–8192", ctx.Rag.State.Budget, 256, 8192, v => { ctx.Rag.State.Budget = v; SaveSettings(); });
                return OverlayResult.None;
            case "ground-enabled":
                ctx.Ground.State.Enabled = !ctx.Ground.State.Enabled;
                SaveSettings();
                ctx.ShowToast($"事实锚定：{(ctx.Ground.State.Enabled ? "开启" : "关闭")}", ToastKind.Ok);
                return OverlayResult.None;
            case "ground-sql":
                ctx.Ground.State.SqlEnabled = !ctx.Ground.State.SqlEnabled;
                SaveSettings();
                return OverlayResult.None;
            case "ground-rag":
                if (!ctx.Rag.State.Enabled)
                {
                    ctx.ShowToast("向量通道依赖 RAG 开关，请先开启 RAG", ToastKind.Warn);
                    return OverlayResult.None;
                }
                ctx.Ground.State.RagEnabled = !ctx.Ground.State.RagEnabled;
                SaveSettings();
                return OverlayResult.None;
            case "ground-fusion":
                ctx.Ground.State.FusionMode = FusionModes.Next(ctx.Ground.State.FusionMode);
                SaveSettings();
                ctx.ShowToast($"融合策略：{ctx.Ground.State.FusionMode}", ToastKind.Ok);
                return OverlayResult.None;
            case "ground-confidence":
                PromptDouble(ctx, "置信阈值", "0–1", ctx.Ground.State.ConfidenceThreshold, 0, 1, v => { ctx.Ground.State.ConfidenceThreshold = v; SaveSettings(); });
                return OverlayResult.None;
            case "ground-verify":
                ctx.Ground.State.VerifyEnabled = !ctx.Ground.State.VerifyEnabled;
                SaveSettings();
                return OverlayResult.None;
        }
        return OverlayResult.None;
    }

    private static void PromptNumber(TuiContext ctx, string title, string hint, int value, int min, int max, Action<int> apply)
    {
        ctx.Ui.Open(new PromptOverlay(title, title, value.ToString(), hint, text =>
        {
            if (!NumberText.TryParseInt(text, out int v)) return;
            apply(Math.Clamp(v, min, max));
        }, numeric: true));
    }

    private static void PromptDouble(TuiContext ctx, string title, string hint, double value, double min, double max, Action<double> apply)
    {
        ctx.Ui.Open(new PromptOverlay(title, title, NumberText.Format(value), hint, text =>
        {
            if (!NumberText.TryParseFinite(text, out double v)) return;
            apply(Math.Clamp(v, min, max));
        }, numeric: true));
    }

    /// <summary>工具提示注入/摘除：开启时写入约定段落，关闭时按标记截除。</summary>
    public static void ToggleToolHint(TuiContext ctx)
    {
        var s = ctx.State;
        var session = s.Current;
        s.ToolHintOnSession = !s.ToolHintOnSession;
        ctx.Settings.ToolHintOnSession = s.ToolHintOnSession;
        if (session != null)
        {
            session.SystemPrompt = s.ToolHintOnSession
                ? (session.SystemPrompt ?? string.Empty).TrimEnd() + "\n\n" + PromptTemplates.ToolHintZh
                : PromptTemplates.StripToolHint(session.SystemPrompt);
            ctx.SessionSvc.Save(session);
        }
        ctx.SettingsService.Save();
        ctx.ShowToast($"工具调用提示：{(s.ToolHintOnSession ? "开" : "关")}", ToastKind.Ok);
    }
}
