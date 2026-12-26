using System.Text;

namespace Crux.Core;

/// <summary>
/// 把正文里的 &lt;think&gt; 协议片段拆成“可见正文 + 思考内容”。
/// 兼容 llama.cpp / 部分 OpenAI 兼容端点：思考可能走 reasoning_content，
/// 也可能直接混在 content 里；两条路径最终都进同一个思考框，正文不再出现标签。
/// </summary>
public static class ThinkTags
{
    public const string Open = "<think";
    public const string Close = "</think";

    /// <summary>一次性拆分完整文本；已有 reasoning 与标签内容合并，避免互相覆盖。</summary>
    public static (string Content, string Reasoning) Split(string text, string reasoning = null)
    {
        var filter = new ThinkTagFilter();
        var first = filter.Feed(text ?? string.Empty);
        var tail = filter.Flush();
        string content = first.Visible + tail.Visible;
        string tagged = first.Reasoning + tail.Reasoning;
        if (string.IsNullOrWhiteSpace(reasoning)) return (content, tagged);
        if (string.IsNullOrWhiteSpace(tagged)) return (content, reasoning);
        return (content, reasoning.TrimEnd() + "\n" + tagged.TrimStart());
    }

    public static bool HasTag(string text) =>
        !string.IsNullOrEmpty(text) && text.Contains(Open, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 流式标签过滤器。Feed 返回本次可立即显示的正文与思考增量；不完整的标签尾巴
/// 留在内部缓冲，等下一帧补齐，避免把 "&lt;thi" 当成正文闪一下。
/// </summary>
public sealed class ThinkTagFilter
{
    private readonly StringBuilder _buffer = new();
    private bool _inThink;

    public (string Visible, string Reasoning) Feed(string text)
    {
        if (!string.IsNullOrEmpty(text)) _buffer.Append(text);
        var visible = new StringBuilder();
        var reasoning = new StringBuilder();

        while (_buffer.Length > 0)
        {
            if (_inThink)
            {
                int close = Find(_buffer, ThinkTags.Close);
                if (close < 0)
                {
                    int keep = PartialSuffix(_buffer, ThinkTags.Close);
                    int emit = _buffer.Length - keep;
                    if (emit > 0)
                    {
                        reasoning.Append(_buffer.ToString(0, emit));
                        _buffer.Remove(0, emit);
                    }
                    break;
                }
                int closeEnd = IndexOfChar(_buffer, '>', close);
                if (closeEnd < 0)
                {
                    // 已经看到 </think 但还没等到 '>'：先保留，等下一帧。
                    if (close > 0)
                    {
                        reasoning.Append(_buffer.ToString(0, close));
                        _buffer.Remove(0, close);
                    }
                    break;
                }
                if (close > 0) reasoning.Append(_buffer.ToString(0, close));
                _buffer.Remove(0, closeEnd + 1);
                _inThink = false;
                continue;
            }

            int open = Find(_buffer, ThinkTags.Open);
            if (open < 0)
            {
                int keep = PartialSuffix(_buffer, ThinkTags.Open);
                int emit = _buffer.Length - keep;
                if (emit > 0)
                {
                    visible.Append(_buffer.ToString(0, emit));
                    _buffer.Remove(0, emit);
                }
                break;
            }
            if (open > 0)
            {
                visible.Append(_buffer.ToString(0, open));
                _buffer.Remove(0, open);
            }
            int end = IndexOfChar(_buffer, '>', 0);
            if (end < 0) break;
            _buffer.Remove(0, end + 1);
            _inThink = true;
        }

        return (visible.ToString(), reasoning.ToString());
    }

    public (string Visible, string Reasoning) Flush()
    {
        if (_buffer.Length == 0) return (string.Empty, string.Empty);
        string text = _buffer.ToString();
        _buffer.Clear();
        if (_inThink)
        {
            _inThink = false;
            return (string.Empty, text);
        }
        return (text, string.Empty);
    }

    private static int Find(StringBuilder sb, string needle)
    {
        string text = sb.ToString();
        return text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static int IndexOfChar(StringBuilder sb, char ch, int from)
    {
        for (int i = from; i < sb.Length; i++) if (sb[i] == ch) return i;
        return -1;
    }

    /// <summary>缓冲区末尾有多长是目标标签的前缀（不含完整标签），需要留在下一帧。</summary>
    private static int PartialSuffix(StringBuilder sb, string tag)
    {
        int max = Math.Min(sb.Length, tag.Length - 1);
        for (int len = max; len > 0; len--)
        {
            string suffix = sb.ToString(sb.Length - len, len);
            if (string.Equals(suffix, tag.Substring(0, len), StringComparison.OrdinalIgnoreCase)) return len;
        }
        return 0;
    }
}
