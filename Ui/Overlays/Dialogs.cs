using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Tools;

namespace Crux.Ui.Overlays;

/// <summary>阅读器：帮助、关于、状态、日志、路由信息、索引状态、事实状态共用。</summary>
public sealed class ReaderOverlay : Overlay
{
    public sealed record Line(string Text, string Token = "TextDim", bool Bold = false);

    private readonly List<Line> _lines;
    private readonly string _title;
    private int _offset;

    public ReaderOverlay(string title, IEnumerable<Line> lines)
    {
        _title = title;
        _lines = lines?.ToList() ?? new List<Line>();
    }

    /// <summary>只读内容行，供 Headless 模式输出面板文本（不依赖终端绘制）。</summary>
    public IReadOnlyList<Line> Lines => _lines;

    public override string Title => _title;
    /// <summary>可见行数：内容区再扣掉分隔线与按键提示两行。</summary>
    private int VisibleRows => Math.Max(1, Bounds.Height - 5);
    public override string TitleRight => _lines.Count > 0
        ? $"{_offset + 1}-{Math.Min(_lines.Count, _offset + VisibleRows)}/{_lines.Count}"
        : string.Empty;
    public override string Hint => "↑↓ 逐行 · PgUp/PgDn 翻页 · Home 回首 · Esc 关闭";

    /// <summary>
    /// 阅读器高度随内容收口，并必须在这里定 Bounds —— 此前漏写，浮层以 0 尺寸绘制，
    /// help / about / status / log 等所有 Reader 面板在真机上完全看不见。
    /// </summary>
    public override void OnOpen(TuiContext ctx)
    {
        int width = Math.Clamp(ctx.Term.Width - 4, 40, 84);
        int height = Math.Clamp(_lines.Count + 5, 9, Math.Max(9, ctx.Term.Height - 2));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, width, height);
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        if (Bounds.Width < 4 || Bounds.Height < 4) OnOpen(ctx);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        // -3：留出分隔线与按键提示两行，正文不再压到边框上
        int visible = VisibleRows;
        int maxOffset = Math.Max(0, _lines.Count - visible);
        _offset = Math.Clamp(_offset, 0, maxOffset);

        for (int i = 0; i < visible; i++)
        {
            int idx = _offset + i;
            if (idx >= _lines.Count) break;
            var line = _lines[idx];
            canvas.Text(content.Top + i, content.Left + 1, TextWidth.Trim(line.Text, content.Width - 2), t[line.Token], t["PanelBg"], line.Bold, content.Width - 2);
        }
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        int page = Math.Max(1, Bounds.Height - 5);
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                _offset = Math.Max(0, _offset - 1);
                return OverlayResult.None;
            case ConsoleKey.DownArrow:
                _offset = Math.Min(Math.Max(0, _lines.Count - 1), _offset + 1);
                return OverlayResult.None;
            case ConsoleKey.PageUp:
                _offset = Math.Max(0, _offset - page);
                return OverlayResult.None;
            case ConsoleKey.PageDown:
                _offset = Math.Min(Math.Max(0, _lines.Count - page), _offset + page);
                return OverlayResult.None;
            case ConsoleKey.Home:
                _offset = 0;
                return OverlayResult.None;
            case ConsoleKey.End:
                _offset = Math.Max(0, _lines.Count - page);
                return OverlayResult.None;
            case ConsoleKey.Escape:
            case ConsoleKey.Enter:
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }
}

/// <summary>输入框：最多 4 行，Enter 确定、Esc 取消、Ctrl+A 清空。</summary>
public sealed class PromptOverlay : Overlay
{
    private readonly string _label;
    private readonly string _hintText;
    private readonly Action<string> _onAccept;
    private readonly bool _numeric;
    private readonly int _maxChars;
    private readonly System.Text.StringBuilder _text = new();
    private int _cursor;

    public PromptOverlay(string title, string label, string initial, string hintText, Action<string> onAccept,
        bool numeric = false, int maxChars = 4000)
    {
        _label = label;
        _hintText = hintText;
        _onAccept = onAccept;
        _numeric = numeric;
        _maxChars = maxChars;
        // 编辑器内部只认 \n（Alt+Enter 与 SplitForEdit 都按 \n 处理）；初始文本先归一化换行，
        // 否则含 \r\n 的系统提示词在退格/上下移动时游标会与显示位置错位。
        _text.Append((initial ?? string.Empty).Replace("\r\n", "\n"));
        _cursor = _text.Length;
    }

    public override string Title => _label;
    public override bool DimBackdrop => true;
    public override string Hint => "Enter 确定 · Esc 取消 · Ctrl+A 清空 · Alt+Enter 换行";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int width = Math.Max(40, Math.Min(ctx.Term.Width - 4, 74));
        // 最多显示 4 行正文：高度跟着实际行数走，多行时不再被压成一行。
        var (lines, cursorLine, cursorCol) = SplitForEdit(_text.ToString(), _cursor);
        int shown = Math.Min(4, Math.Max(1, lines.Count));
        int height = Math.Min(ctx.Term.Height - 2, 7 + shown);
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, width, height);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.Text(content.Top, content.Left + 1, _hintText ?? string.Empty, t["Faint"], t["PanelBg"], false, content.Width - 2);

        int fieldTop = content.Top + 2;
        // 视口跟随光标：行数超过 4 行时滚动显示，光标永远落在可见区内。
        int first = Math.Max(0, cursorLine - shown + 1);
        for (int i = 0; i < shown; i++)
        {
            int row = fieldTop + i;
            if (row >= Bounds.Bottom - 2) break;
            int idx = first + i;
            string text = idx < lines.Count ? lines[idx] : string.Empty;
            canvas.FillRect(content.Left + 1, row, content.Width - 2, 1, t["Text"], t["PanelAlt"]);
            var lb = new LineBuilder(content.Width - 2, t["PanelAlt"]);
            lb.Add(" ", t["Text"]);
            if (idx == cursorLine)
            {
                int col = Math.Clamp(cursorCol, 0, text.Length);
                lb.Add(text.Substring(0, col), t["Text"]);
                lb.Add(ctx.Glyphs.Cursor, t["Accent"], true);
                lb.Add(text.Substring(col), t["Text"]);
            }
            else
            {
                lb.Add(text, t["TextDim"]);
            }
            lb.Close();
            canvas.DrawRow(row, content.Left + 1, lb);
        }
        if (lines.Count > shown)
            canvas.Text(fieldTop + shown - 1, content.Left + content.Width - 14, $" {first + shown}/{lines.Count} ", t["Faint"], t["PanelAlt"]);

        string count = $"{_text.Length}/{_maxChars}";
        canvas.Text(content.Top + 3 + shown - 1, content.Left + 1, count, t["Faint"], t["PanelBg"], false, content.Width - 2);
    }

    /// <summary>把多行文本按 \n 切分并把字符游标换算成 (行, 列)，供绘制与光标定位共用。</summary>
    private static (List<string> Lines, int CursorLine, int CursorCol) SplitForEdit(string text, int cursor)
    {
        var raw = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        int line = 0;
        int col = Math.Max(0, cursor);
        while (line < raw.Length - 1 && col > raw[line].Length)
        {
            col -= raw[line].Length + 1;
            line++;
        }
        var lines = new List<string>(raw);
        // 光标越界时收敛到末行末列，并避开代理对中间位置，避免 Substring 拆出孤立代理项
        col = TextCursor.Snap(raw[line], Math.Clamp(col, 0, raw[line].Length));
        return (lines, line, col);
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if ((key.Modifiers & ConsoleModifiers.Alt) != 0)
                {
                    if (_text.Length < _maxChars)
                    {
                        _cursor = TextCursor.Snap(_text.ToString(), _cursor);
                        _text.Insert(_cursor++, '\n');
                    }
                    return OverlayResult.None;
                }
                _onAccept?.Invoke(_text.ToString());
                return OverlayResult.Close;
            case ConsoleKey.Escape:
                // Esc 是取消，不回调确认函数：回调参数是 string（非可空），
                // 以前传 null 让不少调用方在 value.Trim() 上直接空引用，或把 null 当成默认值落盘。
                return OverlayResult.Close;
            case ConsoleKey.LeftArrow:
                _cursor = TextCursor.Left(_text.ToString(), _cursor);
                return OverlayResult.None;
            case ConsoleKey.RightArrow:
                _cursor = TextCursor.Right(_text.ToString(), _cursor);
                return OverlayResult.None;
            case ConsoleKey.Home:
                _cursor = 0;
                return OverlayResult.None;
            case ConsoleKey.End:
                _cursor = _text.Length;
                return OverlayResult.None;
            case ConsoleKey.UpArrow:
            case ConsoleKey.DownArrow:
            {
                var (lines, ln, col) = SplitForEdit(_text.ToString(), _cursor);
                int target = key.Key == ConsoleKey.UpArrow ? ln - 1 : ln + 1;
                if (target >= 0 && target < lines.Count)
                {
                    int offset = 0;
                    for (int i = 0; i < target; i++) offset += lines[i].Length + 1;
                    // 上下移动按列对齐时也不能把光标停在代理对中间
                    _cursor = offset + TextCursor.Snap(lines[target], Math.Min(col, lines[target].Length));
                }
                return OverlayResult.None;
            }
            case ConsoleKey.Backspace:
            {
                string full = _text.ToString();
                _cursor = TextCursor.Snap(full, _cursor);
                int remove = TextCursor.BackspaceLength(full, _cursor);
                if (remove > 0)
                {
                    _text.Remove(_cursor - remove, remove);
                    _cursor -= remove;
                }
                return OverlayResult.None;
            }
            case ConsoleKey.Delete:
            {
                string full = _text.ToString();
                _cursor = TextCursor.Snap(full, _cursor);
                int remove = TextCursor.DeleteLength(full, _cursor);
                if (remove > 0) _text.Remove(_cursor, remove);
                return OverlayResult.None;
            }
            case ConsoleKey.A when (key.Modifiers & ConsoleModifiers.Control) != 0:
                _text.Clear();
                _cursor = 0;
                return OverlayResult.None;
        }

        char ch = key.KeyChar;
        if (ch == '\0' || char.IsControl(ch)) return OverlayResult.None;
        if (_numeric)
        {
            // 数值解析固定用 '.' 小数点且不接受千分位逗号；输入阶段同样屏蔽逗号、第二个小数点
            // 以及不在开头的负号，避免用户输入了看起来合法却被解析器静默丢弃的内容。
            string full = _text.ToString();
            if (!(char.IsDigit(ch) || ch == '.' || ch == '-')) return OverlayResult.None;
            if (ch == '.' && full.Contains('.')) return OverlayResult.None;
            if (ch == '-' && (_cursor != 0 || full.Contains('-'))) return OverlayResult.None;
        }
        if (_text.Length >= _maxChars) return OverlayResult.None;
        _cursor = TextCursor.Snap(_text.ToString(), _cursor);
        _text.Insert(_cursor++, ch);
        return OverlayResult.None;
    }
}

/// <summary>确认框：y/Enter 确认、n/Esc 取消；Danger 时边框与标题用 Error 色。</summary>
public sealed class ConfirmOverlay : Overlay
{
    private readonly string _title;
    private readonly IReadOnlyList<string> _lines;
    private readonly Action<bool> _onResult;
    private readonly bool _danger;

    public ConfirmOverlay(string title, IReadOnlyList<string> lines, bool danger, Action<bool> onResult)
    {
        // 早期版本把 title 参数丢掉、一律显示「确认」，导致「删除会话」和「覆盖文件」长得一模一样。
        _title = string.IsNullOrWhiteSpace(title) ? "确认" : title;
        _lines = lines ?? Array.Empty<string>();
        _onResult = onResult;
        _danger = danger;
    }

    public override string Title => _title;
    public override string TitleRight => _danger ? "高危" : string.Empty;
    public override bool Danger => _danger;
    public override string Hint => "y/Enter 确认 · n/Esc 取消";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int maxLine = _lines.Count == 0 ? 0 : _lines.Max(l => TextWidth.Of(l));
        int width = Math.Min(ctx.Term.Width - 4, Math.Max(52, maxLine + 6));
        // 上边框 + 正文 + 1 行留白 + 分隔线 + 按键提示；早期 +6 会多出两行空白，看着像没画完。
        int height = Math.Min(ctx.Term.Height - 4, Math.Max(7, _lines.Count + 5));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, width, height);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        for (int i = 0; i < _lines.Count && i < content.Height - 1; i++)
        {
            string token = i == 0 ? "Text" : "TextDim";
            canvas.Text(content.Top + i, content.Left + 1, TextWidth.Trim(_lines[i], content.Width - 2), t[token], t["PanelBg"], i == 0, content.Width - 2);
        }
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (key.Key == ConsoleKey.Enter)
        {
            _onResult?.Invoke(true);
            return OverlayResult.CloseAndRepaint;
        }
        char ch = char.ToLowerInvariant(key.KeyChar);
        if (ch == 'y')
        {
            _onResult?.Invoke(true);
            return OverlayResult.CloseAndRepaint;
        }
        if (ch == 'n' || key.Key == ConsoleKey.Escape)
        {
            _onResult?.Invoke(false);
            return OverlayResult.CloseAndRepaint;
        }
        return OverlayResult.None;
    }
}

/// <summary>
/// 工具许可浮层：只在 TUI 内部弹，不写进聊天流。
/// 高危：整框警示色、禁用「本会话都允许」，面板内红字说明；中危：允许一次性放行。
/// </summary>
public sealed class ToolApprovalOverlay : Overlay
{
    private readonly ToolApprovalRequest _req;
    private readonly Action<ToolDecision> _onResult;
    private int _offset;

    public ToolApprovalOverlay(ToolApprovalRequest req, Action<ToolDecision> onResult)
    {
        _req = req ?? throw new ArgumentNullException(nameof(req));
        _onResult = onResult;
    }

    public override string Title => "工具许可";
    public override string TitleRight => $"{_req.Risk.Badge} · {_req.ToolName}";
    public override bool Danger => _req.Risk.Level >= RiskLevel.High;
    public override string Hint => Danger
        ? "A 允许本次 · D/Esc 拒绝 · ↑↓ 翻参数"
        : "A 允许本次 · S 本会话都允许 · D/Esc 拒绝";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int width = Math.Max(48, Math.Min(ctx.Term.Width - 4, 88));
        int inner0 = Math.Max(20, width - 4);
        // 先算正文行数再定高度，面板能贴着内容收口，不会被撑成一大片空白。
        var reasonLines = BuildReasonLines(inner0 - 2);
        var argLines = BuildArgLines(inner0 - 2);
        int reserved = Danger ? 1 : 0;
        int height = Math.Clamp(9 + reasonLines.Count + argLines.Count + reserved, 12, Math.Min(22, ctx.Term.Height - 2));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, width, height);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        int left = content.Left + 1;
        int inner = content.Width - 2;
        int row = content.Top;

        // 标题行：工具名 + 一句话用途，右侧风险徽标
        string head = $"{_req.ToolName}  {TextWidth.SingleLine(_req.Purpose ?? string.Empty)}";
        var lb = new LineBuilder(inner, t["PanelBg"]);
        lb.Add(TextWidth.Trim(head, inner - 8), t["Text"], true);
        lb.Close();
        canvas.DrawRow(row, left, lb);
        string badge = $" {_req.Risk.Badge} ";
        int badgeLeft = Math.Max(left, content.Right - TextWidth.Of(badge) - 1);
        canvas.Text(row, badgeLeft, badge, t["Text"], t[_req.Risk.Token], true);
        row += 2;

        // 判定原因：逐条折行，最多 4 行
        canvas.Text(row, left, "判定原因", t["Accent"], t["PanelBg"], true);
        row++;
        for (int i = 0; i < reasonLines.Count; i++)
            canvas.Text(row + i, left, "· " + TextWidth.Trim(reasonLines[i], inner - 3), t[_req.Risk.Token], t["PanelBg"]);
        row += Math.Max(1, reasonLines.Count) + 1;

        // 参数区：原样展示并折行，可翻页
        canvas.Text(row, left, "参数", t["Accent"], t["PanelBg"], true);
        if (_req.Args == null || _req.Args.Count == 0)
            canvas.Text(row, left + 6, "（无参数）", t["Faint"], t["PanelBg"]);
        row++;

        int last = content.Bottom - 2;
        int viewport = Math.Max(1, last - reserved - row + 1);
        int maxOffset = Math.Max(0, argLines.Count - viewport);
        _offset = Math.Clamp(_offset, 0, maxOffset);
        for (int i = 0; i < viewport; i++)
        {
            int idx = _offset + i;
            if (idx >= argLines.Count) break;
            var (text, token) = argLines[idx];
            canvas.Text(row + i, left, TextWidth.Trim("  " + text, inner), t[token], t["PanelBg"]);
        }
        if (argLines.Count > viewport)
            canvas.Text(last - reserved, content.Right - 10, $" {_offset + 1}/{argLines.Count}", t["Faint"], t["PanelBg"]);

        if (Danger)
        {
            canvas.Text(last, left,
                TextWidth.Trim("高危操作不可本会话放行：每次调用都必须单独确认", inner),
                t["Error"], t["PanelBg"], true);
        }
    }

    /// <summary>判定原因按宽度折行，最多 4 行（超出部分由参数区继续说明）。</summary>
    private List<string> BuildReasonLines(int width)
    {
        var list = new List<string>();
        var reasons = _req.Reasons != null && _req.Reasons.Count > 0
            ? _req.Reasons
            : new[] { "该工具会改动本机状态" };
        foreach (var reason in reasons)
        {
            foreach (var line in TextWidth.Wrap(reason, Math.Max(8, width)))
            {
                if (list.Count >= 4) return list;
                list.Add(line);
            }
            if (list.Count >= 4) return list;
        }
        return list;
    }

    /// <summary>把参数拆成可直接绘制的行：`键 = 值`，长值按显示宽度折行并做续行缩进。</summary>
    private List<(string Text, string Token)> BuildArgLines(int width)
    {
        var lines = new List<(string, string)>();
        if (_req.Args == null) return lines;
        foreach (var arg in _req.Args)
        {
            string value = (arg.Value ?? string.Empty).Replace("\r\n", "\n");
            string flat = string.Join(" ⏎ ", value.Split('\n'));
            string head = $"{arg.Key} = {flat}";
            var wrapped = TextWidth.Wrap(head, Math.Max(8, width));
            for (int i = 0; i < wrapped.Count; i++)
            {
                string token = IsSensitive(arg.Value) ? "Warning" : "TextDim";
                lines.Add((i == 0 ? wrapped[i] : "  " + wrapped[i], token));
            }
        }
        return lines;
    }

    private static bool IsSensitive(string value) =>
        !string.IsNullOrEmpty(value) &&
        (ToolRegistry.IsDestructiveCommand(value) ||
         value.Contains("system32", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("rm ", StringComparison.OrdinalIgnoreCase));

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                _offset = Math.Max(0, _offset - 1);
                return OverlayResult.None;
            case ConsoleKey.DownArrow:
                _offset++;
                return OverlayResult.None;
            case ConsoleKey.PageUp:
                _offset = Math.Max(0, _offset - 5);
                return OverlayResult.None;
            case ConsoleKey.PageDown:
                _offset += 5;
                return OverlayResult.None;
            case ConsoleKey.Escape:
                _onResult?.Invoke(ToolDecision.Deny);
                return OverlayResult.CloseAndRepaint;
        }

        char ch = char.ToLowerInvariant(key.KeyChar);
        if (ch == 'a' || key.Key == ConsoleKey.Enter)
        {
            _onResult?.Invoke(ToolDecision.AllowOnce);
            return OverlayResult.CloseAndRepaint;
        }
        if (ch == 's' && !Danger)
        {
            _onResult?.Invoke(ToolDecision.AllowSession);
            return OverlayResult.CloseAndRepaint;
        }
        if (ch == 'd')
        {
            _onResult?.Invoke(ToolDecision.Deny);
            return OverlayResult.CloseAndRepaint;
        }
        return OverlayResult.None;
    }
}

/// <summary>关于与帮助的内容装配。</summary>
public static class StaticContent
{
    /// <summary>构建标识：版本与运行时从程序集和运行环境读取，不会与实际版本漂移。</summary>
    public static string BuildId
    {
        get
        {
            var asm = typeof(StaticContent).Assembly;
            string version = asm.GetName().Version?.ToString(3) ?? "dev";
            string runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
            string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            return $"Crux TUI {version} · {runtime} · {arch}";
        }
    }

    public static List<ReaderOverlay.Line> About() => new()
    {
        new ReaderOverlay.Line("Crux · 终端智能工作台", "Accent", true),
        new ReaderOverlay.Line(BuildId, "Faint"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("运行在终端里的本地优先大模型工作台。", "TextDim"),
        new ReaderOverlay.Line("推理不出本机；密钥只写在本机会话文件里，不进日志。", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("Dfrisc 俱乐部科技工作团", "Muted"),
        new ReaderOverlay.Line("科工发 [内文]字 （2026） 047号", "Muted"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("© 2026 Dfrisc Club. 保留所有权利。", "Faint")
    };

    /// <summary>快捷键帮助。调试模式下追加内部段落，正常使用看不到这些命令。</summary>
    public static List<ReaderOverlay.Line> Help(Debug.DebugSession debug = null)
    {
        var lines = new List<ReaderOverlay.Line>
        {
        new ReaderOverlay.Line("输入与发送", "Accent", true),
        new ReaderOverlay.Line("  Enter 发送 · Alt+Enter 换行(≤4行) · / 斜杠菜单", "TextDim"),
        new ReaderOverlay.Line("  ↑/↓ 输入历史 · Ctrl+R 历史检索 · F2 外部编辑器 · Esc 清空/回看归零", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("回看", "Accent", true),
        new ReaderOverlay.Line("  PgUp/PgDn 翻页 · Ctrl+↑/↓ 逐行 · Ctrl+Home/End 最早/最新", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("界面与面板", "Accent", true),
        new ReaderOverlay.Line("  Ctrl+K 命令面板 · Ctrl+E 设置中心 · Ctrl+G 连接面板 · Tab 焦点切换 · Ctrl+B 侧栏", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("会话与生成", "Accent", true),
        new ReaderOverlay.Line("  Ctrl+N 新建 · Ctrl+Z 重新生成 · Ctrl+C/Esc 中断 · Ctrl+Q 退出", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("侧边栏", "Accent", true),
        new ReaderOverlay.Line("  ↑↓ 移动 · ←→ 切组 · Enter 激活 · Esc 返回", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("斜杠命令", "Accent", true),
        new ReaderOverlay.Line("  /connect /local /remote /key /test /reconnect", "TextDim"),
        new ReaderOverlay.Line("  /new /session /rename /star /delete /clear /export", "TextDim"),
        new ReaderOverlay.Line("  /system /prompt —— 系统提示词；/prompt 提供内置预设与自定义", "TextDim"),
        new ReaderOverlay.Line("  /auto /route —— 模型选 Auto 后按任务自动选模型与参数", "TextDim"),
        new ReaderOverlay.Line("  /rag /ground /fact —— RAG 跨会话记忆；事实锚定约束回答", "TextDim"),
        new ReaderOverlay.Line("  /copy [last|code|all] /find <关键字> —— 带走回答、跨会话搜索", "TextDim"),
        new ReaderOverlay.Line("  /toolhint /tools /silent /rail /sidebar /theme /typewriter —— 界面与工具行为", "TextDim"),
        new ReaderOverlay.Line("  /compact [条数] —— 把较早历史压成摘要；/stats 用量统计；/models [list] 模型清单", "TextDim"),
        new ReaderOverlay.Line("  /save /load /reset /undo /retry /status /log /attach /detach —— 文件、会话与运行状态", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("工具", "Accent", true),
        new ReaderOverlay.Line("  工具集只有「关闭 / 全集」两态，默认全集；Auto 路由不会偷偷关掉工具。", "TextDim"),
        new ReaderOverlay.Line("  会改动本机状态的工具先弹许可浮层：A 本次 · S 本会话 · D 拒绝；高危只能逐次允许。", "TextDim"),
        new ReaderOverlay.Line(string.Empty),
        new ReaderOverlay.Line("提示：/sys、/shell 可在本机执行命令，破坏性命令会被拦截。", "Faint")
        };

        if (debug != null)
        {
            lines.Add(new ReaderOverlay.Line(string.Empty));
            lines.Add(new ReaderOverlay.Line("内部调试（默认不对外暴露）", "Error", true));
            lines.Add(new ReaderOverlay.Line("  /t 工作台 · /t run <用例> 批量执行 · /t last 最近结果 · /t diff 两次差异", "TextDim"));
            lines.Add(new ReaderOverlay.Line("  /t list 用例清单 · /t new 生成模板 · /t stop 取消 · /t info 目录与状态", "TextDim"));
            lines.Add(new ReaderOverlay.Line("  诊断：/t sys 环境 · /t http 端点 · /t tools 工具矩阵 · /t check 数据体检", "TextDim"));
            lines.Add(new ReaderOverlay.Line("  /t trace on|off|tail 请求轨迹 · /t baseline 设基线 · /t sql 查询 · /t prompt 影子请求", "TextDim"));
            lines.Add(new ReaderOverlay.Line($"  操作员 {debug.OperatorLabel} · 本次进入 {debug.StartedAt:MM-dd HH:mm}", "Faint"));
        }
        return lines;
    }
}
