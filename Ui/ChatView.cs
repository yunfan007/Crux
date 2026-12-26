using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Services;

namespace Crux.Ui;

/// <summary>
/// 聊天区渲染：逐条消息 + Markdown 子集 + 视口裁剪 + 回滚。
/// 可视行缓存以 (messageId, 宽度, 内容长度) 为键，长历史下只重算变化的消息。
/// </summary>
public sealed class ChatView
{
    private sealed class CacheEntry
    {
        public int Width;
        public int Length;
        public string Role;
        // 影响正文渲染的标记位：工具消息的 Ok / Silent、系统消息的 Error / Ok 一变，缓存必须失效，
        // 不能只看内容长度（长度相同但颜色/折叠行数不同时以前会画出旧样式）。
        public bool Ok;
        public bool Error;
        public bool Silent;
        public List<VisualLine> Lines;
    }

    private readonly Dictionary<string, CacheEntry> _cache = new();
    private List<VisualLine> _lastLines = new();

    public int TotalLines => _lastLines.Count;

    /// <summary>构建全部可视行（含消息头与空行）。</summary>
    public List<VisualLine> Build(Session session, int width, TuiContext ctx)
    {
        var lines = new List<VisualLine>();
        if (session == null) return lines;
        foreach (var m in session.Messages)
        {
            lines.AddRange(HeaderLines(m, width, ctx));
            lines.AddRange(BodyLines(m, width, ctx));
            lines.Add(new VisualLine());
        }
        _lastLines = lines;
        return lines;
    }

    private List<VisualLine> HeaderLines(Message m, int width, TuiContext ctx)
    {
        var g = ctx.Glyphs;
        var line = new VisualLine();
        switch (m.Role)
        {
            case "user":
                line.Segs.Add(new VisualSeg(" " + g.VSoft + " You ", "UserFg", true, "AccentBg"));
                line.Segs.Add(new VisualSeg("  ", "Text"));
                line.RightText = m.CreatedAt.ToString("HH:mm");
                line.RightToken = "Faint";
                break;
            case "assistant":
            {
                string fg = m.Error ? "Error" : "AiFg";
                line.Segs.Add(new VisualSeg(" " + g.VSoft + " 天枢 ", fg, true, "PanelAlt"));
                line.Segs.Add(new VisualSeg("  ", "Text"));
                if (ctx.State.Generating && ReferenceEquals(m, ctx.State.Current?.Messages.LastOrDefault()))
                    line.Segs.Add(new VisualSeg(g.BlockFull, "Accent"));
                string time = m.CreatedAt.ToString("HH:mm");
                if (ctx.State.ShowResponseTime && (m.TtftMs > 0 || m.ResponseMs > 0))
                {
                    string stats = string.Empty;
                    if (m.TtftMs > 0) stats += $"首字 {m.TtftMs / 1000.0:0.0}s";
                    if (m.ResponseMs > 0) stats += (stats.Length > 0 ? " · " : string.Empty) + $"用时 {m.ResponseMs / 1000.0:0.0}s";
                    line.RightText = stats + "  " + time;
                }
                else line.RightText = time;
                line.RightToken = "Faint";
                break;
            }
            case "tool":
                line.BgToken = "CodeBg";
                line.Segs.Add(new VisualSeg("  ⟵ ", m.Ok ? "Success" : "Error"));
                line.Segs.Add(new VisualSeg(m.ToolName ?? "tool", m.Ok ? "Success" : "Error", true));
                break;
            default:
                // system 消息在 PS 中是纯正文行，不画消息头。
                return new List<VisualLine>();
        }
        if (m.Interrupted) line.Segs.Add(new VisualSeg("  [中断]", "Warning"));
        if (m.GroundWarning) line.Segs.Add(new VisualSeg("  ⚠", "Warning"));
        return new List<VisualLine> { line };
    }

    private List<VisualLine> BodyLines(Message m, int width, TuiContext ctx)
    {
        // 没有 MessageId 的消息按对象身份取键，避免多条无 Id 消息共用 "tmp" 互相串行；
        string key = string.IsNullOrEmpty(m.MessageId)
            ? "tmp#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m)
            : m.MessageId;
        int len = (m.Content ?? string.Empty).Length + (m.Reasoning ?? string.Empty).Length;
        string role = m.Role ?? string.Empty;
        if (_cache.TryGetValue(key, out var e) && e.Width == width && e.Length == len && e.Role == role
            && e.Ok == m.Ok && e.Error == m.Error && e.Silent == m.Silent)
            return e.Lines;

        var lines = new List<VisualLine>();
        var (content, reasoning) = ThinkTags.Split(m.Content ?? string.Empty, m.Reasoning);
        var g = ctx.Glyphs;
        // 思考过程：PS 的弱色区块，标题 ✧ + 左侧竖轨，正文最多 10 行。
        if (!string.IsNullOrWhiteSpace(reasoning) && m.Role == "assistant")
        {
            string head = " " + g.VThin + " ✧ 思考 ";
            int rest = Math.Max(0, width - TextWidth.Of(head) - 1);
            var headLine = new VisualLine { BgToken = "CodeBg" };
            headLine.Segs.Add(new VisualSeg(" " + g.VThin + " ", "Border"));
            headLine.Segs.Add(new VisualSeg("✧ 思考 ", "Warning"));
            if (rest > 0) headLine.Segs.Add(new VisualSeg(new string('─', rest), "BorderSoft"));
            lines.Add(headLine);

            var rWrapped = MarkdownRenderer.Render(reasoning, Math.Max(8, width - 8), parseMarkdown: false);
            foreach (var rl in rWrapped.Take(10))
            {
                var wrapped = new VisualLine { BgToken = "CodeBg" };
                wrapped.Segs.Add(new VisualSeg(" " + g.VThin + " " + g.VBorder + " ", "Border"));
                wrapped.Segs.Add(new VisualSeg(TextWidth.Trim(string.Concat(rl.Segs.Select(s => s.Text)), Math.Max(2, width - 5)), "TextDim"));
                lines.Add(wrapped);
            }
            if (rWrapped.Count > 10)
            {
                var more = new VisualLine { BgToken = "CodeBg" };
                more.Segs.Add(new VisualSeg(" " + g.VThin + " " + g.VBorder + " ", "Border"));
                more.Segs.Add(new VisualSeg("…（思考内容已折叠）", "Faint"));
                lines.Add(more);
            }
        }

        // Markdown 解析与颜色能力解耦：无色终端照样应看到对齐后的表格与列表。
        bool parse = true;
        if (m.Role == "tool")
        {
            // 静默执行开启时只留一行摘要，关掉才逐行展开（上限 12 行，再长也折叠）。
            int maxLines = m.Silent ? 1 : 12;
            var wrapped = MarkdownRenderer.Render(content, Math.Max(8, width - 5), parseMarkdown: false);
            foreach (var l in wrapped.Take(maxLines))
            {
                var row = new VisualLine { BgToken = "Surface" };
                row.Segs.Add(new VisualSeg(" " + g.VThin + "  " + g.VBorder + " ", "BorderSoft"));
                foreach (var seg in l.Segs)
                    row.Segs.Add(new VisualSeg(seg.Text, m.Ok ? "Muted" : "Error"));
                lines.Add(row);
            }
            if (wrapped.Count > maxLines)
            {
                string hint = m.Silent
                    ? $"…（{wrapped.Count} 行输出已折叠 · /silent off 展开）"
                    : $"…（共 {wrapped.Count} 行，已折叠）";
                lines.Add(new VisualLine { Segs = { new VisualSeg(hint, "Faint") } });
            }
        }
        else if (m.Role == "system")
        {
            string tone = m.Error ? "Error" : "Muted";
            string glyph = m.Error ? g.Cross : m.Ok ? g.Check : g.Sep;
            foreach (var l in MarkdownRenderer.Render(content, Math.Max(8, width - 4), parseMarkdown: false))
            {
                var row = new VisualLine();
                row.Segs.Add(new VisualSeg("   " + glyph + " ", tone));
                foreach (var seg in l.Segs) row.Segs.Add(new VisualSeg(seg.Text, tone));
                lines.Add(row);
            }
        }
        else
        {
            int bodyWidth = Math.Max(8, width - 4);
            var wrapped = MarkdownRenderer.Render(content, bodyWidth, parse);
            foreach (var l in wrapped)
            {
                if (l.Segs.Count == 0 && l.BgToken == null && !l.IsRule)
                {
                    lines.Add(l);
                    continue;
                }
                var row = new VisualLine { BgToken = l.BgToken ?? (m.Role == "user" ? "Surface" : null), IsRule = l.IsRule };
                if (l.BgToken != null || l.IsRule)
                    row.Segs.Add(new VisualSeg(" " + g.VThin + "  " + g.VBorder + " ", "Border"));
                else if (m.Role == "user")
                    row.Segs.Add(new VisualSeg(" " + g.VSoft + "  ", "Accent"));
                else
                    row.Segs.Add(new VisualSeg(" " + g.VThin + "  ", "BorderSoft"));
                foreach (var seg in l.Segs)
                {
                    string token = seg.FgToken;
                    if (token == "Text") token = m.Role == "user" ? "UserFg" : "AiFg";
                    row.Segs.Add(new VisualSeg(seg.Text, token, seg.Bold, seg.BgToken));
                }
                lines.Add(row);
            }
        }

        _cache[key] = new CacheEntry { Width = width, Length = len, Role = role, Ok = m.Ok, Error = m.Error, Silent = m.Silent, Lines = lines };
        if (_cache.Count > 400) _cache.Clear();
        return lines;
    }

    /// <summary>
    /// 渲染可视窗口。scrollOffset 为距底部的行数（0=最新），返回实际绘制行数。
    /// </summary>
    public int Render(Canvas canvas, Rect rect, Session session, TuiContext ctx, int scrollOffset)
    {
        int width = Math.Max(8, rect.Width);
        var lines = Build(session, width, ctx);
        if (lines.Count == 0) return 0;

        int visible = rect.Height;
        int maxOffset = Math.Max(0, lines.Count - visible);
        int offset = Math.Clamp(scrollOffset, 0, maxOffset);
        int start = Math.Max(0, lines.Count - visible - offset);
        Rgb appBg = ctx.Theme["AppBg"];
        for (int i = 0; i < visible; i++)
        {
            int idx = start + i;
            int row = rect.Top + i;
            if (idx >= lines.Count)
            {
                canvas.FillRect(rect.Left, row, rect.Width, 1, ctx.Theme["Faint"], appBg);
                continue;
            }
            DrawLine(canvas, row, rect.Left, width, lines[idx], ctx);
        }
        return visible;
    }

    private static void DrawLine(Canvas canvas, int row, int left, int width, VisualLine line, TuiContext ctx)
    {
        var t = ctx.Theme;
        Rgb bg = line.BgToken != null ? t[line.BgToken] : t["AppBg"];
        canvas.FillRect(left, row, width, 1, t["Text"], bg);

        var lb = new LineBuilder(width, bg);
        lb.Pad(line.Indent);
        foreach (var seg in line.Segs)
        {
            Rgb fg = t[seg.FgToken];
            // 带独立底色的片段（行内代码）直接写入 LineBuilder，避免先 Put 后被 DrawRow 覆盖丢失底色。
            Rgb? segBg = seg.BgToken != null ? t[seg.BgToken] : (Rgb?)null;
            lb.Add(seg.Text, fg, seg.Bold, segBg);
        }
        if (!string.IsNullOrEmpty(line.RightText))
        {
            int rightW = TextWidth.Of(line.RightText);
            int pad = Math.Max(0, width - lb.Used - rightW - 1);
            if (pad > 0) lb.Pad(pad);
            lb.Add(line.RightText, t[line.RightToken ?? "Faint"]);
            lb.Pad(1);
        }
        canvas.DrawRow(row, left, lb);
    }

    /// <summary>按 messageId 定位行号，供历史检索跳转。</summary>
    public int LineIndexForMessage(Session session, int width, TuiContext ctx, string messageId)
    {
        var lines = Build(session, width, ctx);
        int row = 0;
        foreach (var m in session.Messages)
        {
            if (m.MessageId == messageId) return row;
            row += HeaderLines(m, width, ctx).Count + BodyLines(m, width, ctx).Count + 1;
        }
        return 0;
    }
}
