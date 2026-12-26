using System.Text;

namespace Crux.Core;

/// <summary>
/// 显示宽度计算。终端按列定位，CJK 等全宽字符占 2 列；本类是所有定宽、截断与折行操作的唯一依据，
/// 保证界面元素在等宽字体下不会因为宽字符而错位。
/// </summary>
public static class TextWidth
{
    /// <summary>返回字符串占用的终端列数。</summary>
    public static int Of(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int width = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                width += OfCodePoint(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
                continue;
            }
            width += OfCodePoint(text[i]);
        }
        return width;
    }

    public static int OfCodePoint(int cp)
    {
        if (cp == 0) return 0;
        if (cp < 32) return 0;
        if (IsCombining(cp)) return 0;
        if (cp < 0x1100) return 1;
        return IsWide(cp) ? 2 : 1;
    }

    /// <summary>东亚全宽/半宽表：CJK 与常见表情区按 2 列计算，其余按 1 列。</summary>
    public static bool IsWide(int cp)
    {
        if (cp >= 0x1100 && cp <= 0x115F) return true;   // Hangul Jamo
        if (cp >= 0x2E80 && cp <= 0x303E) return true;   // CJK 部首、标点
        if (cp >= 0x3041 && cp <= 0x33FF) return true;   // 假名、注音、CJK 兼容
        if (cp >= 0x3400 && cp <= 0x4DBF) return true;   // CJK 扩展 A
        if (cp >= 0x4E00 && cp <= 0x9FFF) return true;   // CJK 基本区
        if (cp >= 0xA000 && cp <= 0xA4CF) return true;   // 彝文
        if (cp >= 0xA960 && cp <= 0xA97F) return true;
        if (cp >= 0xAC00 && cp <= 0xD7A3) return true;   // Hangul 音节
        if (cp >= 0xF900 && cp <= 0xFAFF) return true;   // CJK 兼容表意
        if (cp >= 0xFE10 && cp <= 0xFE19) return true;   // 竖排标点
        if (cp >= 0xFE30 && cp <= 0xFE6F) return true;   // CJK 兼容形式
        if (cp >= 0xFF00 && cp <= 0xFF60) return true;   // 全宽 ASCII
        if (cp >= 0xFFE0 && cp <= 0xFFE6) return true;
        if (cp >= 0x1F300 && cp <= 0x1F64F) return true; // 表情
        if (cp >= 0x1F900 && cp <= 0x1F9FF) return true;
        if (cp >= 0x20000 && cp <= 0x3FFFD) return true; // CJK 扩展 B+
        return false;
    }

    public static bool IsCombining(int cp)
    {
        return (cp >= 0x0300 && cp <= 0x036F)
            || (cp >= 0x1AB0 && cp <= 0x1AFF)
            || (cp >= 0x20D0 && cp <= 0x20FF)
            || (cp >= 0xFE00 && cp <= 0xFE0F)
            || (cp >= 0xFE20 && cp <= 0xFE2F);
    }

    /// <summary>右侧补空格到指定显示宽度；已超宽时原样返回（不截断）。</summary>
    public static string Pad(string text, int width)
    {
        text ??= string.Empty;
        int w = Of(text);
        return w >= width ? text : text + new string(' ', width - w);
    }

    /// <summary>按显示宽度截断，超宽时末位保留省略号，保证结果宽度不超过 width。</summary>
    public static string Trim(string text, int width)
    {
        text ??= string.Empty;
        if (width <= 0) return string.Empty;
        if (Of(text) <= width) return text;
        var sb = new StringBuilder();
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
            int cw = OfCodePoint(cp);
            if (used + cw > width - 1) break;
            sb.Append(text, i, len);
            used += cw;
            i += len - 1;
        }
        sb.Append('…');
        return sb.ToString();
    }

    /// <summary>
    /// 安全切片：起点/终点落在 UTF-16 代理对中间时自动避开半个字符，
    /// 返回的片段一定不含孤立代理项（起点落低代理时前移，终点落高代理时回退）。
    /// </summary>
    public static string SafeSlice(string text, int start, int length)
    {
        if (string.IsNullOrEmpty(text) || length <= 0) return string.Empty;
        if (start < 0) start = 0;
        if (start >= text.Length) return string.Empty;
        if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start++;
        if (start >= text.Length) return string.Empty;
        int end = (int)Math.Min((long)start + length, text.Length);
        if (end > start && end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
        return end > start ? text.Substring(start, end - start) : string.Empty;
    }

    /// <summary>
    /// 取前 count 个 UTF-16 单元时若恰好切在代理对中间，向前多带一个低代理项，
    /// 保证前缀始终是完整字符；用于打字机逐字显示，避免一帧出现半个 emoji。
    /// </summary>
    public static int SafePrefixLength(string text, int count)
    {
        if (string.IsNullOrEmpty(text) || count <= 0) return 0;
        if (count >= text.Length) return text.Length;
        if (char.IsHighSurrogate(text[count - 1]) && char.IsLowSurrogate(text[count])) return count + 1;
        return count;
    }

    /// <summary>限长（按字符数），用于工具结果截断；超长追加省略号。</summary>
    public static string Limit(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0) return string.Empty;
        if (text.Length <= maxChars) return text;
        int cut = maxChars - 1;
        // 截断点落在代理对中间时退回一位，避免产出半个字符（显示成乱码方块）
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]) && char.IsLowSurrogate(text[cut])) cut--;
        return text.Substring(0, cut) + "…";
    }

    /// <summary>多行转单行（换行与连续空白折叠为一个空格），用于列表内显示。</summary>
    public static string SingleLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool lastSpace = false;
        foreach (char ch in text)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == ' ')
            {
                if (!lastSpace && sb.Length > 0) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            sb.Append(ch);
            lastSpace = false;
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 按显示宽度折行。优先在空格处断行，CJK 可任意断行；返回至少一行。
    /// 长英文单词超过整行宽度时按宽度强制切开，避免渲染越界。
    /// </summary>
    public static List<string> Wrap(string text, int width)
    {
        var lines = new List<string>();
        if (width <= 0) return lines;
        text ??= string.Empty;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }
            var sb = new StringBuilder();
            int used = 0;
            int lastBreak = -1;
            for (int i = 0; i < raw.Length; i++)
            {
                int cp = raw[i];
                int len = 1;
                if (char.IsHighSurrogate(raw[i]) && i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    cp = char.ConvertToUtf32(raw[i], raw[i + 1]);
                    len = 2;
                }
                int cw = OfCodePoint(cp);
                if (used + cw > width)
                {
                    if (lastBreak > 0 && lastBreak < sb.Length)
                    {
                        string head = sb.ToString(0, lastBreak).TrimEnd();
                        string tail = sb.ToString(lastBreak, sb.Length - lastBreak).TrimStart();
                        lines.Add(head);
                        sb.Clear();
                        sb.Append(tail);
                        used = Of(tail);
                        lastBreak = -1;
                        // 回填的 tail 本身已接近整行宽度时，当前字符再拼上去会超宽：
                        // 先把 tail 作为独立一行输出，保证任意一行宽度都不超过 width。
                        if (sb.Length > 0 && used + cw > width)
                        {
                            lines.Add(sb.ToString());
                            sb.Clear();
                            used = 0;
                        }
                    }
                    else
                    {
                        lines.Add(sb.ToString());
                        sb.Clear();
                        used = 0;
                        lastBreak = -1;
                    }
                }
                sb.Append(raw, i, len);
                used += cw;
                if (cp == ' ' || cp == '，' || cp == '。' || cp == '、' || cp == '；' || cp == '：')
                    lastBreak = sb.Length;
                i += len - 1;
            }
            lines.Add(sb.ToString());
        }
        return lines;
    }

    /// <summary>
    /// 单行水平视口（对应 PS Get-TextViewport）：保证光标可见，只显示窗口内文本。
    /// 返回显示文本、光标在窗口内的列、窗口起始字符偏移。
    /// </summary>
    public static (string Shown, int CaretCol, int Start) Viewport(string text, int cursor, int width)
    {
        width = Math.Max(1, width);
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        int start = 0;
        while (start < cursor && Of(text.Substring(start, cursor - start)) > width - 1)
        {
            start++;
            if (start < text.Length && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1])) start++;
        }

        var sb = new StringBuilder();
        int used = 0;
        for (int i = start; i < text.Length; i++)
        {
            int cp = text[i];
            int len = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                len = 2;
            }
            int cw = OfCodePoint(cp);
            if (used + cw > width) break;
            sb.Append(text, i, len);
            used += cw;
            i += len - 1;
        }
        int caretCol = Of(text.Substring(start, Math.Max(0, cursor - start)));
        return (sb.ToString(), Math.Clamp(caretCol, 0, width - 1), start);
    }
}
