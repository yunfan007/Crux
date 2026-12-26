namespace Crux.Core;

/// <summary>
/// 按 UTF-16 文本移动或删除光标时避开代理对中间位置：
/// 输入区与浮层输入框共用同一套规则，避免左右键停在 emoji 中间、退格删掉半个字符。
/// </summary>
public static class TextCursor
{
    /// <summary>向左移动一格；位于代理对之后时整对跳过。</summary>
    public static int Left(string text, int cursor)
    {
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (cursor >= 2 && char.IsLowSurrogate(text[cursor - 1]) && char.IsHighSurrogate(text[cursor - 2])) return cursor - 2;
        return Math.Max(0, cursor - 1);
    }

    /// <summary>向右移动一格；位于代理对之前时整对跳过。</summary>
    public static int Right(string text, int cursor)
    {
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (cursor + 1 < text.Length && char.IsHighSurrogate(text[cursor]) && char.IsLowSurrogate(text[cursor + 1])) return cursor + 2;
        return Math.Min(text.Length, cursor + 1);
    }

    /// <summary>把光标收敛到字符边界：若落在代理对中间（前一格为高代理、当前格为低代理）则退到高代理之前。</summary>
    public static int Snap(string text, int cursor)
    {
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (cursor > 0 && cursor < text.Length && char.IsHighSurrogate(text[cursor - 1]) && char.IsLowSurrogate(text[cursor])) return cursor - 1;
        return cursor;
    }

    /// <summary>光标位于边界时，退格应删除的 UTF-16 单元数（0 表示无可删）。</summary>
    public static int BackspaceLength(string text, int cursor)
    {
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (cursor <= 0) return 0;
        if (cursor >= 2 && char.IsLowSurrogate(text[cursor - 1]) && char.IsHighSurrogate(text[cursor - 2])) return 2;
        return 1;
    }

    /// <summary>简单筛选输入框（无光标概念）的末尾退格：遇到代理对整对删除。</summary>
    public static void RemoveLast(System.Text.StringBuilder sb)
    {
        if (sb == null || sb.Length == 0) return;
        int len = BackspaceLength(sb.ToString(), sb.Length);
        sb.Remove(sb.Length - len, len);
    }

    /// <summary>光标位于边界时，向前删除应删除的 UTF-16 单元数（0 表示无可删）。</summary>
    public static int DeleteLength(string text, int cursor)
    {
        text ??= string.Empty;
        cursor = Math.Clamp(cursor, 0, text.Length);
        if (cursor >= text.Length) return 0;
        if (cursor + 1 < text.Length && char.IsHighSurrogate(text[cursor]) && char.IsLowSurrogate(text[cursor + 1])) return 2;
        return 1;
    }
}