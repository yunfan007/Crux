using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Intel;
using Crux.Models;
using Crux.Services;
using Crux.Ui.Overlays;

namespace Crux.Ui;

/// <summary>
/// 阅读器内容装配。所有 /status /log /route info /rag status /ground status
/// 复用同一阅读器浮层，内容在此集中生成，保证文案与规格一致。
/// </summary>
public static class Reports
{
    public static List<ReaderOverlay.Line> Status(TuiContext ctx)
    {
        var s = ctx.State;
        var session = s.Current;
        var conn = ctx.Connection;
        var lines = new List<ReaderOverlay.Line>
        {
            new("服务", "Accent", true),
            new($"  地址      {ctx.DisplayAddress()}"),
            new($"  状态      {(s.Online ? "✓ 在线" : "✗ 离线")}", s.Online ? "Success" : "Error"),
            new($"  延迟      {(s.LatencyMs > 0 ? s.LatencyMs + " ms" : "—")}"),
            new($"  上下文    {s.ContextUsed}/{s.ContextLimit} token（{(s.ContextLimit > 0 ? s.ContextUsed * 100 / s.ContextLimit : 0)}%）"),
            new($"  日志      {ctx.Paths.LogPath}", "Faint"),
            new(string.Empty),
            new("当前会话", "Accent", true)
        };
        if (session != null)
        {
            lines.Add(new($"  名称      {session.DisplayName}"));
            lines.Add(new($"  模型      {(string.IsNullOrEmpty(session.ModelId) ? "Auto" : session.ModelId)}"));
            lines.Add(new($"  消息数    {session.Messages.Count}"));
            lines.Add(new($"  采样      {session.Sampling.Summary()} · {SamplingPresets.LabelOf(session.SamplingName)}"));
            lines.Add(new($"  最大 Token {(session.Sampling.MaxTokens <= 0 ? "不限" : session.Sampling.MaxTokens.ToString())}"));
            lines.Add(new($"  系统提示  {(string.IsNullOrWhiteSpace(session.SystemPrompt) ? "（空）" : TextWidth.Trim(TextWidth.SingleLine(session.SystemPrompt), 52))}"));
        }
        else
        {
            lines.Add(new("  （无会话）", "Muted"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("智能", "Accent", true));
        string route = ctx.Auto.Enabled
            ? $"Auto · {ctx.Auto.Preferences.Classifier} · 最近: {(ctx.Auto.LastDecision == null ? "无" : ctx.Auto.LastDecision.Summary())}"
            : "关闭";
        lines.Add(new($"  路由      {route}"));
        lines.Add(new($"  RAG       {ctx.Rag.StatusSummary()}"));
        lines.Add(new($"  锚定      {ctx.Ground.StatusSummary()}"));
        if (ctx.DebugActive)
        {
            lines.Add(new(string.Empty));
            lines.Add(new("内部调试", "Error", true));
            lines.Add(new($"  操作员    {ctx.Debug.OperatorLabel}"));
            lines.Add(new($"  本次进入  {ctx.Debug.StartedAt:yyyy-MM-dd HH:mm}"));
            lines.Add(new($"  当前状态  {ctx.Debug.LastStatus}"));
            lines.Add(new($"  结果目录  {ctx.Paths.DebugRunsDir}", "Faint"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("路径", "Accent", true));
        lines.Add(new($"  数据根    {ctx.Paths.DataRoot}", "Faint"));
        lines.Add(new($"  会话目录  {ctx.Paths.SessionsDir}", "Faint"));
        lines.Add(new($"  向量库    {ctx.Paths.VectorDir}", "Faint"));
        lines.Add(new($"  投影库    {ctx.Paths.ProjectionDbPath}", "Faint"));
        return lines;
    }

    public static List<ReaderOverlay.Line> Log(TuiContext ctx)
    {
        var lines = new List<ReaderOverlay.Line> { new("运行日志（最近 60 条）", "Accent", true), new(string.Empty) };
        foreach (var l in ctx.Log.Recent(60)) lines.Add(new(l, "TextDim"));
        if (lines.Count <= 2) lines.Add(new("（暂无日志）", "Muted"));
        lines.Add(new(string.Empty));
        lines.Add(new("错误日志：" + ctx.Paths.ErrorLogPath, "Faint"));
        return lines;
    }

    public static List<ReaderOverlay.Line> RouteInfo(TuiContext ctx)
    {
        var d = ctx.Auto.LastDecision;
        var lines = new List<ReaderOverlay.Line>
        {
            new("路由决策", "Accent", true),
            new(string.Empty)
        };
        if (d == null)
        {
            lines.Add(new("（尚无决策记录）", "Muted"));
            return lines;
        }
        lines.Add(new($"  决策 Id    {d.Id}"));
        lines.Add(new($"  任务类型   {d.TaskType}"));
        lines.Add(new($"  选中模型   {d.ChosenModelId}"));
        lines.Add(new($"  得分       {d.Score:0.###}"));
        lines.Add(new($"  原因码     {d.ReasonCode}"));
        lines.Add(new($"  端点       {d.AutoConfig?.Endpoint}"));
        lines.Add(new($"  思考       {ThinkingModes.Label(d.AutoConfig?.Thinking ?? ThinkingModes.Auto)}"));
        lines.Add(new($"  采样       {d.AutoConfig?.Sampling}"));
        lines.Add(new($"  时间       {d.At:yyyy-MM-dd HH:mm:ss}"));
        lines.Add(new(string.Empty));
        lines.Add(new("信号", "Accent", true));
        lines.Add(new($"  contextTokens {d.Signals?.ContextTokens} · needTool {d.Signals?.NeedTool} · think {d.Signals?.ExplicitThink} · fast {d.Signals?.ExplicitFast}"));
        if (d.FallbackTrail.Count > 0)
        {
            lines.Add(new(string.Empty));
            lines.Add(new("回退链", "Accent", true));
            foreach (var f in d.FallbackTrail) lines.Add(new("  " + f, "Warning"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("按 Enter 关闭；/route unlock 解除锁定", "Faint"));
        return lines;
    }

    public static List<ReaderOverlay.Line> RagStatus(TuiContext ctx)
    {
        var r = ctx.Rag.State;
        var lines = new List<ReaderOverlay.Line>
        {
            new("检索增强状态", "Accent", true),
            new(string.Empty),
            new($"  开关      {(r.Enabled ? "开" : "关")}", r.Enabled ? "Success" : "Muted"),
            new($"  嵌入模型  {ctx.Rag.EmbeddingDisplay()}"),
            new($"  维度      {r.Dim}"),
            new($"  分块      {r.ChunkSize} token · 重叠 {r.Overlap}"),
            new($"  检索      topK {r.TopK} · 阈值 {r.Threshold:0.00} · 预算 {r.Budget}"),
            new($"  已索引    {ctx.Rag.IndexedCount} 块"),
            new($"  最近索引  {(r.LastIndexAt.HasValue ? r.LastIndexAt.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—")}")
        };
        if (!string.IsNullOrEmpty(r.LastError)) lines.Add(new("  错误      " + r.LastError, "Error"));
        lines.Add(new(string.Empty));
        lines.Add(new("/rag index 建立索引 · /rag query <文本> 检索测试 · /rag clear 清空", "Faint"));
        return lines;
    }

    public static List<ReaderOverlay.Line> GroundStatus(TuiContext ctx)
    {
        var g = ctx.Ground.State;
        var lines = new List<ReaderOverlay.Line>
        {
            new("事实锚定状态", "Accent", true),
            new(string.Empty),
            new($"  开关      {(g.Enabled ? "开" : "关")}", g.Enabled ? "Success" : "Muted"),
            new($"  SQL 通道  {(g.SqlEnabled ? "开" : "关")}"),
            new($"  向量通道  {(g.RagEnabled ? (ctx.Rag.State.Enabled ? "开" : "依赖 RAG") : "关")}"),
            new($"  融合策略  {g.FusionMode}"),
            new($"  置信阈值  {g.ConfidenceThreshold:0.00}"),
            new($"  回答校验  {(g.VerifyEnabled ? "开" : "关")}"),
            new(string.Empty),
            new("最近事实块", "Accent", true)
        };
        if (g.LastFacts.Count == 0) lines.Add(new("  （无）", "Muted"));
        foreach (var f in g.LastFacts.Take(12))
            lines.Add(new($"  [{f.Kind}] {f.Key} = {TextWidth.Trim(f.Value, 60)}  ({f.SourceLabel})", f.Kind == "SQL" ? "Info" : "Gold"));
        if (g.LastWarnings.Count > 0)
        {
            lines.Add(new(string.Empty));
            lines.Add(new("降级记录", "Accent", true));
            foreach (var w in g.LastWarnings) lines.Add(new("  " + w, "Warning"));
        }
        lines.Add(new(string.Empty));
        lines.Add(new("用户事实：/fact set <key> <value> · /fact list", "Faint"));
        return lines;
    }

    /// <summary>连接测试报告。</summary>
    public static List<ReaderOverlay.Line> ConnectionReport(TuiContext ctx, bool ok, int latencyMs, IReadOnlyList<string> models, string error)
    {
        var conn = ctx.Connection;
        var lines = new List<ReaderOverlay.Line>
        {
            new("连接测试报告", "Accent", true),
            new(string.Empty),
            new($"  模式      {conn.ModeLabel}"),
            new($"  地址      {ctx.DisplayAddress()}"),
            new($"  API 根    {ctx.ApiRoot()}"),
            new($"  密钥      {EndpointResolver.MaskKey(ctx.ApiKey())}"),
            new($"  模型      {(string.IsNullOrEmpty(conn.Model) ? "（未选）" : conn.Model)}"),
            new($"  结果      {(ok ? "✓ 连接成功" : "✗ " + (error ?? "连接失败"))}", ok ? "Success" : "Error"),
            new($"  延迟      {(latencyMs > 0 ? latencyMs + " ms" : "—")}"),
            new(string.Empty),
            new($"模型清单（{models.Count}）", "Accent", true)
        };
        foreach (var m in models.Take(20)) lines.Add(new("  " + m, "TextDim"));
        if (models.Count == 0) lines.Add(new("  （端点未返回模型清单）", "Muted"));
        if (!ok)
        {
            lines.Add(new(string.Empty));
            lines.Add(new(conn.Mode == "remote"
                ? "检查地址是否带 /v1、密钥是否正确、网络是否可达。"
                : "检查地址配置与本地端点是否已启动（/serve 查看提示）。", "Warning"));
        }
        return lines;
    }
}

/// <summary>基于列表的选择浮层（仅用于提示词模板等复用场景，属阅读器骨架变体，不新增模态种类）。</summary>
public sealed class ChoiceOverlay : Overlay
{
    public sealed record Item(string Label, string Hint, Action OnPick);

    private readonly List<Item> _items;
    private readonly string _title;
    private int _selected;

    public ChoiceOverlay(string title, IEnumerable<Item> items)
    {
        _title = title;
        _items = items?.ToList() ?? new List<Item>();
    }

    public override string Title => _title;
    public override string TitleRight => $"{_items.Count} 项";
    public override string Hint => "↑↓ 选择 · Enter 确认 · Esc 返回";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(ctx.Term.Height - 2, _items.Count + 7);
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 68, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        var window = ListWindow.Compute(_selected, _items.Count, content.Height - 2);
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _items.Count) break;
            bool sel = idx == _selected;
            var lb = new LineBuilder(content.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(TextWidth.Pad(TextWidth.Trim(_items[idx].Label, 24), 24), sel ? t["Text"] : t["TextDim"], sel);
            lb.Add(" " + TextWidth.Trim(_items[idx].Hint, content.Width - 30), t["Muted"]);
            lb.Close();
            canvas.DrawRow(content.Top + i, content.Left, lb);
        }
        if (_items.Count == 0) DrawEmpty(canvas, ctx, content, "（无可选项）");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, _items.Count, Math.Max(1, Bounds.Height - 8))) return OverlayResult.None;
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (_selected >= 0 && _selected < _items.Count) _items[_selected].OnPick?.Invoke();
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }
}
