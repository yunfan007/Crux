using System.Globalization;
using System.Text.RegularExpressions;
using Crux.Models;

namespace Crux.Services;

/// <summary>
/// Token 估算唯一实现。路由 contextTokens、RAG 分块、预算裁剪、
/// 右栏占用、首屏缓存全部调用此函数，禁止任何调用方另设系数。
/// </summary>
public static class TokenEstimator
{
    /// <summary>CJK（码点 ≥ U+2E80）1 token / 2 字符，其余 1 token / 4 字符，按整段向上取整后求和。</summary>
    public static int Estimate(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int cjk = 0, other = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            if (cp >= 0x2E80) cjk++;
            else other++;
        }
        return (int)Math.Ceiling(cjk / 2.0) + (int)Math.Ceiling(other / 4.0);
    }

    public static int Estimate(IEnumerable<Message> messages)
    {
        int total = 0;
        foreach (var m in messages ?? Enumerable.Empty<Message>())
            total += Estimate(m.Content ?? string.Empty) + 4; // 每条消息的角色与分隔开销按固定 4 计
        return total;
    }
}

/// <summary>参数量解析：取模型 Id 中最后一组 "<数字>b"，失败返回 0（未知）。</summary>
public static class ParamSize
{
    private static readonly Regex Pattern = new(@"(?:^|[^a-z0-9])(\d+(?:\.\d+)?)\s*b(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static double Parse(string modelId)
    {
        if (string.IsNullOrEmpty(modelId)) return 0;
        double value = 0;
        foreach (Match m in Pattern.Matches(modelId))
        {
            if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                value = v;
        }
        return value;
    }

    /// <summary>严格小于阈值才强制思考；等于阈值不触发。</summary>
    public static bool ShouldForceThinking(double paramsB, double thresholdB) =>
        paramsB > 0 && paramsB < thresholdB;

    public static string ForceLabel(double paramsB, double thresholdB) =>
        $"思考 强制({Format(paramsB)}B < {Format(thresholdB)})";

    public static string Format(double v) =>
        Math.Abs(v - Math.Round(v)) < 0.001 ? ((int)Math.Round(v)).ToString() : v.ToString("0.#", CultureInfo.InvariantCulture);
}

/// <summary>采样预设。按值反推预设名，不匹配则为 custom。</summary>
public static class SamplingPresets
{
    public sealed record Preset(string Key, string Label, double Temp, double TopP, int TopK, double MinP, double Repeat, int MaxTokens, string Note);

    public static readonly Preset[] All =
    {
        new("fast", "快速", 0.30, 0.90, 20, 0.05, 1.10, 1024, "低随机、短输出"),
        new("balanced", "均衡", 0.70, 0.95, 40, 0.05, 1.15, -1, "日常默认"),
        new("creative", "创意", 1.00, 0.98, 80, 0.02, 1.12, -1, "发散脑洞"),
        new("precise", "精确", 0.10, 0.90, 10, 0.10, 1.10, -1, "确定性输出")
    };

    public static Preset Get(string key) =>
        All.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? All[1];

    public static SamplingSettings ToSettings(Preset p) => new()
    {
        Temp = p.Temp,
        TopP = p.TopP,
        TopK = p.TopK,
        MinP = p.MinP,
        RepeatPenalty = p.Repeat,
        MaxTokens = p.MaxTokens
    };

    /// <summary>按当前值反推预设名；无匹配返回 custom。</summary>
    public static string NameOf(SamplingSettings s, out string label)
    {
        foreach (var p in All)
        {
            if (s.SameAs(ToSettings(p)))
            {
                label = p.Label;
                return p.Key;
            }
        }
        label = "自定义";
        return "custom";
    }

    public static string LabelOf(string key) => Get(key).Label;
}

/// <summary>提示词模板。</summary>
public static class PromptTemplates
{
    public const string ToolHintMarker = "[工具调用约定]";

    public sealed record Template(string Key, string Label, string Body);

    public const string ToolHintZh =
        ToolHintMarker + "\n" +
        "1. 能查到、能算、能读写本机的任务，直接用工具，不要反问用户。\n" +
        "2. 端点支持原生 tools 时优先用原生调用；否则输出 <tool_call>{\"name\":\"工具名\",\"arguments\":{...}}</tool_call>。\n" +
        "3. 参数只写 schema 列出的名字，不要自行增加可选参数。\n" +
        "4. 一次只调一个工具，拿到结果再决定下一步，最多连续 4 次。\n" +
        "5. 路径参数按工作目录写相对路径，不要拼绝对路径。\n" +
        "6. 写入与执行类工具会先弹许可；被拒绝时换个做法，或直接说明做不到。\n" +
        "7. 工具返回错误时如实说明，不要编造结果。\n" +
        "8. 同一参数不要重复调用同一工具；结果没变化就停下来。\n" +
        "9. 最终回答不要复述工具原始输出，只给结论与关键数据。\n" +
        "10. 确实无法完成时，给出下一步可行的建议。";

    public static readonly Template[] All =
    {
        new("tool-zh", "工具调用约定（中文）", ToolHintZh),
        new("tool-en", "Tool Call Contract (English)",
            ToolHintMarker + "\n" +
            "1. If a tool can answer or perform it, call the tool instead of asking the user.\n" +
            "2. Prefer native tool calls; otherwise emit <tool_call>{\"name\":...,\"arguments\":{...}}</tool_call>.\n" +
            "3. Use only the parameter names declared in the schema.\n" +
            "4. One tool per step, at most 4 consecutive steps.\n" +
            "5. Use paths relative to the working directory.\n" +
            "6. Write/exec tools ask for permission first; if denied, try another way or say so.\n" +
            "7. Report tool errors honestly; never fabricate results.\n" +
            "8. Do not repeat the same call with the same arguments.\n" +
            "9. Summarize results instead of pasting raw tool output."),
        new("assistant", "简洁助手", "你是一名高效的终端助手。回答直接、准确、少寒暄，优先给出可执行结论。"),
        new("coder", "代码助手", "你是资深工程师。给出可运行的代码与最小改动方案，指出风险点，避免臆测未提供的上下文。"),
        new("translator", "翻译", "你是专业译者。保持术语一致，输出自然中文或英文，不添加解释除非被要求。"),
        new("teacher", "讲解老师", "你是耐心的讲解者。先给结论，再分步解释原理，必要时举例。")
    };

    public static Template Get(string key) => All.FirstOrDefault(t => t.Key == key);

    /// <summary>
    /// 有效系统提示词 = 基础提示词 + [当前可用工具] 清单。
    /// 清单一行一个工具：名字（参数）—— 用途；不写长描述，避免小模型被说明文字淹没。
    /// </summary>
    public static string BuildEffective(string systemPrompt, string toolSet, IEnumerable<Tools.ToolSpec> tools)
    {
        string basePrompt = systemPrompt ?? string.Empty;
        if (!ToolSets.IsOn(toolSet) || tools == null) return basePrompt;
        var list = tools.ToList();
        if (list.Count == 0) return basePrompt;
        var sb = new System.Text.StringBuilder(basePrompt.TrimEnd());
        if (sb.Length > 0) sb.Append("\n\n");
        sb.AppendLine("[当前可用工具]");
        foreach (var t in list)
            sb.AppendLine($"- {t.Name}({t.Params}) —— {t.Purpose}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>关闭工具提示时按标记截取移除约定段落。</summary>
    public static string StripToolHint(string prompt)
    {
        if (string.IsNullOrEmpty(prompt)) return string.Empty;
        int idx = prompt.IndexOf(ToolHintMarker, StringComparison.Ordinal);
        return idx < 0 ? prompt : prompt.Substring(0, idx).TrimEnd();
    }
}
