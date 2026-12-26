using System.Text;
using Crux.Core;
using Crux.Models;

namespace Crux.Services;

/// <summary>
/// 上下文压缩（/compact）的纯函数部分：挑出要压缩的旧消息、拼转录文本、生成摘要提示词、
/// 清理模型返回。不碰 IO 与 UI，便于在 -SelfTest 里直接验证。
/// </summary>
public static class Compaction
{
    public const int DefaultKeep = 6;
    public const int MinKeep = 2;
    public const int MaxKeep = 50;
    /// <summary>送去摘要模型的转录文本上限（字符）。超出时保留开头与结尾，中间省略。</summary>
    public const int MaxTranscriptChars = 24000;

    public static int NormalizeKeep(int? keep)
    {
        int v = keep ?? DefaultKeep;
        if (v < MinKeep) v = MinKeep;
        if (v > MaxKeep) v = MaxKeep;
        return v;
    }

    /// <summary>取需要被压缩的旧消息（保留最后 keep 条不动）。</summary>
    public static List<Message> Older(IReadOnlyList<Message> messages, int keep)
    {
        if (messages == null || messages.Count == 0) return new List<Message>();
        int take = messages.Count - Math.Max(0, keep);
        if (take <= 0) return new List<Message>();
        return messages.Take(take).ToList();
    }

    /// <summary>把旧消息拼成带角色标签的转录文本，过长时保留首尾。</summary>
    public static string BuildTranscript(IReadOnlyList<Message> messages, int maxChars = MaxTranscriptChars)
    {
        var sb = new StringBuilder();
        foreach (var m in messages ?? Array.Empty<Message>())
        {
            string role = m.Role switch
            {
                "user" => "用户",
                "assistant" => "助手",
                "tool" => "工具",
                "system" => "系统",
                _ => m.Role ?? string.Empty
            };
            string text = (m.Content ?? string.Empty).Trim();
            if (text.Length == 0 && m.ToolCalls != null && m.ToolCalls.Count > 0)
                text = "（调用工具：" + string.Join("、", m.ToolCalls.Select(c => c.Name)) + "）";
            if (text.Length == 0) continue;
            sb.Append('[').Append(role).Append("] ").AppendLine(text);
        }
        string all = sb.ToString().TrimEnd();
        if (all.Length <= maxChars || maxChars < 64) return all;
        int head = maxChars / 3;
        int tail = maxChars - head - 40;
        string headText = TextWidth.SafeSlice(all, 0, head);
        string tailText = TextWidth.SafeSlice(all, all.Length - tail, tail);
        int omitted = Math.Max(0, all.Length - headText.Length - tailText.Length);
        return headText + "\n…（中间省略 " + omitted + " 字）…\n" + tailText;
    }

    public static string BuildPrompt(string transcript) =>
        "请把下面这段较早的对话压缩成结构化要点摘要，供后续对话继续使用。要求：\n" +
        "1. 用中文，按「背景与目标 / 已确认的事实与决定 / 关键数据、路径与代码要点 / 尚未完成的事项」分条；\n" +
        "2. 只保留后续仍需要的信息，删去寒暄与重复内容；\n" +
        "3. 不要编造对话里没有的内容，不要回显这段要求；\n" +
        "4. 控制在 400 字以内。\n\n" +
        "对话记录：\n" + transcript;

    /// <summary>清理摘要模型返回：去掉首尾空白与常见的 ``` 代码围栏包裹。</summary>
    public static string CleanSummary(string raw)
    {
        string s = (raw ?? string.Empty).Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            int nl = s.IndexOf('\n');
            s = nl >= 0 ? s.Substring(nl + 1) : string.Empty;
            int end = s.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) s = s.Substring(0, end);
        }
        return s.Trim();
    }
}