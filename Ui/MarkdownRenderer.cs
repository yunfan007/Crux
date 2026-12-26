using System.Text.RegularExpressions;
using Crux.Core;

namespace Crux.Ui;

/// <summary>行内片段：文本 + 色名 + 是否加粗。色名由主题解析，绘制层不持有具体 RGB。</summary>
public readonly struct VisualSeg
{
    public readonly string Text;
    public readonly string FgToken;
    public readonly bool Bold;
    public readonly string BgToken;

    public VisualSeg(string text, string fgToken = "Text", bool bold = false, string bgToken = null)
    {
        Text = text;
        FgToken = fgToken;
        Bold = bold;
        BgToken = bgToken;
    }
}

/// <summary>聊天区可视行。BgToken 非空时整行铺该背景（代码块）。</summary>
public sealed class VisualLine
{
    public List<VisualSeg> Segs { get; } = new();
    public string BgToken { get; set; }
    public int Indent { get; set; }
    public bool IsRule { get; set; }
    /// <summary>消息头右侧的耗时/时间，由绘制层右对齐，避免用空格硬拼。</summary>
    public string RightText { get; set; }
    public string RightToken { get; set; }

    public int Width(Theme t)
    {
        int w = Indent;
        foreach (var s in Segs) w += TextWidth.Of(s.Text);
        return w;
    }
}

/// <summary>
/// 聊天区 Markdown 渲染子集。仅支持规格列出的语法，其余原样输出；
/// 无 VT 降级模式由调用方传入 parse=false，直接按纯文本折行。
/// </summary>
public static class MarkdownRenderer
{
    private static readonly Regex CitationPattern = new(@"\[(记忆|事实)\d+\]", RegexOptions.Compiled);
    private static readonly Regex HeadingPattern = new(@"^(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex OrderedPattern = new(@"^(\s*)(\d+)[.)]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex BulletPattern = new(@"^(\s*)[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex RulePattern = new(@"^\s*(---|\*\*\*|___)\s*$", RegexOptions.Compiled);
    // \G 从指定下标就地匹配链接：早期每个 '[' 都 Substring(i) 再编译正则，方括号多时是 O(n²) 分配
    private static readonly Regex LinkPattern = new(@"\G\[([^\]]*)\]\(([^)]*)\)", RegexOptions.Compiled);

    public static List<VisualLine> Render(string markdown, int width, bool parseMarkdown = true)
    {
        var result = new List<VisualLine>();
        if (width <= 0) return result;
        if (string.IsNullOrEmpty(markdown)) return result;

        if (!parseMarkdown)
        {
            foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
                foreach (var w in TextWidth.Wrap(raw, width))
                    result.Add(new VisualLine { Segs = { new VisualSeg(w, "Text") } });
            return result;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        bool inCode = false;
        string codeLang = null;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCode)
                {
                    inCode = true;
                    codeLang = line.TrimStart().Substring(3).Trim();
                    if (!string.IsNullOrEmpty(codeLang))
                        result.Add(new VisualLine { BgToken = "CodeBg", Segs = { new VisualSeg(codeLang, "Faint") } });
                    continue;
                }
                inCode = false;
                codeLang = null;
                continue;
            }

            if (inCode)
            {
                result.Add(new VisualLine
                {
                    BgToken = "CodeBg",
                    Indent = 2,
                    Segs = { new VisualSeg(line.Length == 0 ? " " : line, "TextDim") }
                });
                continue;
            }

            if (RulePattern.IsMatch(line))
            {
                result.Add(new VisualLine { IsRule = true, Segs = { new VisualSeg(new string('─', Math.Max(1, width)), "BorderSoft") } });
                continue;
            }

            var heading = HeadingPattern.Match(line);
            if (heading.Success)
            {
                int level = heading.Groups[1].Value.Length;
                int indent = level <= 2 ? 0 : level <= 4 ? 2 : 4;
                var segs = ParseInline(heading.Groups[2].Value, "Accent", true);
                result.AddRange(WrapSegs(segs, width - indent, indent, null));
                continue;
            }

            if (line.TrimStart().StartsWith(">", StringComparison.Ordinal))
            {
                string body = line.TrimStart().TrimStart('>').TrimStart();
                var segs = ParseInline(body, "TextDim");
                var wrapped = WrapSegs(segs, width - 3, 2, null);
                foreach (var w in wrapped)
                {
                    if (w.Segs.Count == 0) w.Segs.Add(new VisualSeg(" ", "TextDim"));
                    w.Segs.Insert(0, new VisualSeg("│", "BorderSoft"));
                }
                result.AddRange(wrapped);
                continue;
            }

            var ordered = OrderedPattern.Match(line);
            if (ordered.Success)
            {
                int indent = 2 + ordered.Groups[1].Value.Length;
                string prefix = ordered.Groups[2].Value + ". ";
                var segs = ParseInline(ordered.Groups[3].Value, "Text");
                var wrapped = WrapSegs(segs, width - indent - prefix.Length, indent, null);
                if (wrapped.Count > 0 && wrapped[0].Segs.Count > 0)
                    wrapped[0].Segs.Insert(0, new VisualSeg(prefix, "Muted"));
                result.AddRange(wrapped);
                continue;
            }

            var bullet = BulletPattern.Match(line);
            if (bullet.Success)
            {
                int indent = 2 + bullet.Groups[1].Value.Length;
                var segs = ParseInline(bullet.Groups[2].Value, "Text");
                var wrapped = WrapSegs(segs, width - indent - 2, indent, null);
                if (wrapped.Count > 0 && wrapped[0].Segs.Count > 0)
                    wrapped[0].Segs.Insert(0, new VisualSeg("• ", "Accent"));
                result.AddRange(wrapped);
                continue;
            }

            // 不支持图片语法：整行原样输出
            if (line.TrimStart().StartsWith("![", StringComparison.Ordinal))
            {
                result.AddRange(WrapSegs(new List<VisualSeg> { new(line, "Text") }, width, 0, null));
                continue;
            }

            if (line.Length == 0)
            {
                result.Add(new VisualLine());
                continue;
            }

            // 表格：按列宽对齐渲染，表头加粗并用 ─ 画一条分隔线（不画竖框，避免窄窗口爆版）
            if (IsTableRow(line))
            {
                int consumed = RenderTable(lines, i, width, result);
                if (consumed > 0)
                {
                    i += consumed - 1;
                    continue;
                }
            }

            result.AddRange(WrapSegs(ParseInline(line, "Text"), width, 0, null));
        }

        return result;
    }

    /// <summary>是否为表格行：去掉缩进后以 | 开头且至少两个竖线。</summary>
    private static bool IsTableRow(string line)
    {
        string s = (line ?? string.Empty).Trim();
        return s.StartsWith("|", StringComparison.Ordinal) && s.IndexOf('|', 1) >= 0;
    }

    /// <summary>分隔行：| --- | :---: | 之类，只含竖线、横线、冒号与空白。</summary>
    private static bool IsTableSeparator(string line) =>
        IsTableRow(line) && Regex.IsMatch(line.Trim(), @"^[\|\-\s:]+$");

    private static List<string> SplitCells(string line)
    {
        string s = line.Trim();
        if (s.StartsWith("|", StringComparison.Ordinal)) s = s.Substring(1);
        if (s.EndsWith("|", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
        return s.Split('|').Select(c => c.Trim()).ToList();
    }

    /// <summary>
    /// 渲染从 start 起的一段连续表格行，返回消费掉的行数（0 表示不成表格，交回主循环）。
    /// 列宽取该列最长单元格并受总宽约束；放不下时按比例压缩，必要时退回整行拼接。
    /// </summary>
    private static int RenderTable(string[] lines, int start, int width, List<VisualLine> output)
    {
        int end = start;
        while (end < lines.Length && IsTableRow(lines[end])) end++;
        int count = end - start;
        if (count < 2) return 0;

        var rows = new List<List<string>>();
        for (int i = start; i < end; i++)
        {
            if (IsTableSeparator(lines[i])) continue;
            rows.Add(SplitCells(lines[i]));
        }
        if (rows.Count == 0) return 0;
        int cols = rows.Max(r => r.Count);
        if (cols < 2) return 0;

        int gap = 2;
        int budget = Math.Max(16, width);
        var widths = new int[cols];
        for (int c = 0; c < cols; c++)
            widths[c] = rows.Max(r => c < r.Count ? TextWidth.Of(r[c]) : 0);
        int total = widths.Sum() + gap * (cols - 1);

        if (total > budget)
        {
            // 先压最宽的列，再统一截到每列至少 3 列，保证表格仍可读
            while (total > budget)
            {
                int widest = 0;
                for (int c = 1; c < cols; c++) if (widths[c] > widths[widest]) widest = c;
                if (widths[widest] <= 3) break;
                widths[widest]--;
                total--;
            }
            if (total > budget) return 0; // 实在放不下：交回普通折行，避免挤成乱码
        }

        for (int r = 0; r < rows.Count; r++)
        {
            bool header = r == 0;
            var vl = new VisualLine();
            for (int c = 0; c < cols; c++)
            {
                if (c > 0) vl.Segs.Add(new VisualSeg(new string(' ', gap), "Faint"));
                string cell = c < rows[r].Count ? rows[r][c] : string.Empty;
                string padded = TextWidth.Pad(TextWidth.Trim(cell, widths[c]), widths[c]);
                vl.Segs.AddRange(ParseInline(padded, header ? "Accent" : "TextDim", header));
            }
            output.Add(vl);

            if (header && rows.Count > 1)
            {
                var rule = new VisualLine();
                for (int c = 0; c < cols; c++)
                {
                    if (c > 0) rule.Segs.Add(new VisualSeg(new string(' ', gap), "BorderSoft"));
                    rule.Segs.Add(new VisualSeg(new string('─', widths[c]), "BorderSoft"));
                }
                output.Add(rule);
            }
        }
        return count;
    }

    /// <summary>解析行内语法：**粗体**、`代码`、[文本](链接)、[记忆N]/[事实N] 引用。</summary>
    public static List<VisualSeg> ParseInline(string text, string baseToken, bool forceBold = false)
    {
        var segs = new List<VisualSeg>();
        if (string.IsNullOrEmpty(text))
        {
            segs.Add(new VisualSeg(" ", baseToken));
            return segs;
        }

        int i = 0;
        var buffer = new System.Text.StringBuilder();

        void Flush()
        {
            if (buffer.Length > 0)
            {
                segs.Add(new VisualSeg(buffer.ToString(), baseToken, forceBold));
                buffer.Clear();
            }
        }

        while (i < text.Length)
        {
            // 粗体
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    segs.Add(new VisualSeg(text.Substring(i + 2, end - i - 2), baseToken, true));
                    i = end + 2;
                    continue;
                }
            }
            // 行内代码
            if (text[i] == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    segs.Add(new VisualSeg(text.Substring(i + 1, end - i - 1), "Text", false, "PanelAlt"));
                    i = end + 1;
                    continue;
                }
            }
            // 链接
            if (text[i] == '[')
            {
                var m = LinkPattern.Match(text, i);
                if (m.Success)
                {
                    Flush();
                    segs.Add(new VisualSeg(m.Groups[1].Value, "Info"));
                    i += m.Length;
                    continue;
                }
                // 引用标记
                var cite = CitationPattern.Match(text.Substring(i));
                if (cite.Success && cite.Index == 0)
                {
                    Flush();
                    string token = cite.Groups[1].Value == "记忆" ? "Info" : "Gold";
                    segs.Add(new VisualSeg(cite.Value, token, true));
                    i += cite.Length;
                    continue;
                }
            }
            buffer.Append(text[i]);
            i++;
        }
        Flush();

        // 引用标记可能夹在普通文本中，做一次后处理切分
        return SplitCitations(segs);
    }

    private static List<VisualSeg> SplitCitations(List<VisualSeg> segs)
    {
        var result = new List<VisualSeg>(segs.Count);
        foreach (var s in segs)
        {
            if (s.BgToken != null || s.Text == null || s.Text.IndexOf('[') < 0)
            {
                result.Add(s);
                continue;
            }
            int pos = 0;
            foreach (Match m in CitationPattern.Matches(s.Text))
            {
                if (m.Index > pos)
                    result.Add(new VisualSeg(s.Text.Substring(pos, m.Index - pos), s.FgToken, s.Bold));
                string token = m.Groups[1].Value == "记忆" ? "Info" : "Gold";
                result.Add(new VisualSeg(m.Value, token, true));
                pos = m.Index + m.Length;
            }
            if (pos < s.Text.Length) result.Add(new VisualSeg(s.Text.Substring(pos), s.FgToken, s.Bold));
        }
        return result;
    }

    /// <summary>按显示宽度折行；保留每段的色名与粗体，跨行切断时按宽度精确分割。</summary>
    public static List<VisualLine> WrapSegs(List<VisualSeg> segs, int width, int indent, string bgToken)
    {
        var lines = new List<VisualLine>();
        if (width <= 0) width = 20;
        var current = new VisualLine { Indent = indent, BgToken = bgToken };
        int used = 0;

        foreach (var seg in segs)
        {
            string remaining = seg.Text ?? string.Empty;
            if (remaining.Length == 0) continue;
            while (remaining.Length > 0)
            {
                int room = width - used;
                if (room <= 0)
                {
                    lines.Add(current);
                    current = new VisualLine { Indent = indent, BgToken = bgToken };
                    used = 0;
                    room = width;
                }
                int take = TakeByWidth(remaining, room);
                if (take <= 0)
                {
                    // 首字符比整行还宽（极窄窗口 + 全宽字）：换到新行后强制取一个字符，
                    // 保证循环推进，避免死循环；超宽由下游 LineBuilder 安全裁切。
                    if (used > 0)
                    {
                        lines.Add(current);
                        current = new VisualLine { Indent = indent, BgToken = bgToken };
                        used = 0;
                        continue;
                    }
                    take = char.IsHighSurrogate(remaining[0]) && remaining.Length > 1 ? 2 : 1;
                }
                string piece = remaining.Substring(0, take);
                current.Segs.Add(new VisualSeg(piece, seg.FgToken, seg.Bold, seg.BgToken));
                used += TextWidth.Of(piece);
                remaining = remaining.Substring(take);
            }
        }
        if (current.Segs.Count > 0 || lines.Count == 0) lines.Add(current);
        return lines;
    }

    /// <summary>
    /// 按显示宽度取最大可容纳的前缀长度。首字符就放不下时返回 0（让调用方换行后再试），
    /// 绝不返回半个全宽字，避免中文在行尾被吞。
    /// </summary>
    private static int TakeByWidth(string text, int room)
    {
        int used = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            int len = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                len = 2;
            }
            int w = TextWidth.OfCodePoint(cp);
            if (used + w > room) return i; // i==0 表示连首字符都放不下，交给调用方换行
            used += w;
            if (len == 2) i++;
        }
        return text.Length;
    }
}
