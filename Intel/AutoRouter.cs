using Crux.Models;
using Crux.Services;

namespace Crux.Intel;

/// <summary>
/// 任务信号提取。纯本地规则，不调用模型，因此可满足 20ms 预算。
/// </summary>
public static class SignalExtractor
{
    /// <summary>触发词表按序首个命中；全不中兜底 chat。</summary>
    private static readonly (string Type, string[] Words)[] Table =
    {
        ("code", new[] { "代码", "函数", "报错", "bug", "编译", "正则", "脚本", "api", "重构" }),
        ("math", new[] { "计算", "算", "百分比", "方程", "统计", "多少" }),
        ("tool", new[] { "文件", "目录", "列出", "执行", "命令", "几点", "打开", "搜索" }),
        ("translate", new[] { "翻译", "译成", "用英文", "in english" }),
        ("summarize", new[] { "总结", "摘要", "概括" }),
        ("creative", new[] { "写一", "创作", "故事", "诗", "文案", "起名" }),
        ("reason", new[] { "为什么", "分析", "推理", "逐步", "证明", "权衡" })
    };

    private static readonly string[] ToolWords = { "时间", "几点", "日期", "计算", "算一下", "文件", "目录", "列出", "执行", "命令", "打开", "搜索", "联网" };

    public static TaskSignals Extract(string input, RouterPreferences prefs)
    {
        var s = new TaskSignals
        {
            Query = input ?? string.Empty,
            LatencyBudgetMs = prefs?.LatencyBudgetMs ?? 5000,
            ContextTokens = TokenEstimator.Estimate(input)
        };
        if (string.IsNullOrWhiteSpace(input)) return s;

        string text = input.ToLowerInvariant();
        s.TaskType = "chat";
        foreach (var row in Table)
        {
            if (row.Words.Any(w => ContainsWord(text, w.ToLowerInvariant())))
            {
                s.TaskType = row.Type;
                break;
            }
        }
        s.NeedTool = ToolWords.Any(w => ContainsWord(text, w));
        s.ExplicitThink = text.Contains("仔细想") || text.Contains("一步步") || text.Contains("深入") || ContainsWord(text, "think step");
        s.ExplicitFast = text.Contains("快点") || text.Contains("简短") || text.Contains("一句话") || ContainsWord(text, "briefly");
        return s;
    }

    /// <summary>
    /// 触发词匹配：纯 ASCII 词（api/bug/script…）要求两侧不是 ASCII 字母，避免 "api" 命中 "capital"/"rapid"
    /// 把普通问答误判成代码任务；中文词直接包含匹配。
    /// </summary>
    private static bool ContainsWord(string text, string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        if (!IsAscii(word)) return text.Contains(word, StringComparison.Ordinal);
        int from = 0;
        while (from <= text.Length - word.Length)
        {
            int idx = text.IndexOf(word, from, StringComparison.Ordinal);
            if (idx < 0) return false;
            int end = idx + word.Length;
            bool leftOk = idx == 0 || !IsAsciiLetter(text[idx - 1]);
            bool rightOk = end >= text.Length || !IsAsciiLetter(text[end]);
            if (leftOk && rightOk) return true;
            from = idx + 1;
        }
        return false;
    }

    private static bool IsAscii(string s)
    {
        foreach (char ch in s) if (ch > 0x7F) return false;
        return true;
    }

    private static bool IsAsciiLetter(char ch) => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');
}

/// <summary>
/// Auto 路由评分与决策。
/// 评分系数为需求层意向，实现取值集中在 Score 方法内，便于后续按 8.4 附注统一标定。
/// </summary>
public sealed class AutoRouter
{
    private readonly double _smallThinkThresholdB;

    public AutoRouter(double smallThinkThresholdB)
    {
        _smallThinkThresholdB = smallThinkThresholdB <= 0 ? 2 : smallThinkThresholdB;
    }

    public double SmallThinkThresholdB => _smallThinkThresholdB;

    /// <summary>选择模型并生成自动配置；候选为空返回 null（由调用方报 E4001）。</summary>
    public RouteDecision Decide(TaskSignals signals, IReadOnlyList<ModelEntry> models, RouterPreferences prefs, string lockedModelId)
    {
        var candidates = (models ?? Array.Empty<ModelEntry>())
            .Where(m => m.Enabled && !m.Stale && !m.IsEmbedding)
            .Where(m => prefs?.ExcludeIds == null || !prefs.ExcludeIds.Any(x => x != null && x.Equals(m.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var decision = new RouteDecision
        {
            Id = Ids.DecisionId(DateTimeOffset.Now),
            TaskType = signals.TaskType,
            Signals = signals,
            At = DateTimeOffset.Now
        };

        if (!string.IsNullOrEmpty(lockedModelId))
        {
            decision.ChosenModelId = lockedModelId;
            decision.ReasonCode = "locked";
            decision.Score = 0;
            decision.AutoConfig = BuildAutoConfig(signals, lockedModelId, models, prefs, out bool forced, out string label);
            decision.AutoConfig.ForcedThinking = forced;
            return decision;
        }

        if (candidates.Count == 0) return null;

        var scored = candidates
            .Select(m => new { Model = m, Score = Score(signals, m, prefs) })
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Model.CostPer1K)
            .ThenBy(x => x.Model.AvgLatencyMs <= 0 ? int.MaxValue : x.Model.AvgLatencyMs)
            .ThenBy(x => x.Model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var best = scored[0];
        if (prefs != null && prefs.LocalFirst)
        {
            // 同分优先内置端点
            var sameScore = scored.Where(x => Math.Abs(x.Score - best.Score) < 1e-9).ToList();
            var local = sameScore.FirstOrDefault(x => x.Model.Endpoint == "local");
            if (local != null) best = local;
        }

        decision.ChosenModelId = best.Model.Id;
        decision.Score = Math.Round(best.Score, 3);
        decision.ReasonCode = ReasonCode(signals, best.Model);
        decision.AutoConfig = BuildAutoConfig(signals, best.Model.Id, models, prefs, out bool forced2, out string _);
        decision.AutoConfig.ForcedThinking = forced2;
        // 必须按选中模型剔除后再取前三：LocalFirst 同分改写 best 后，best 在 scored 里不一定排第 0，
        // 早期 scored.Skip(1) 会把选中的本地模型自己也列进回退链。
        decision.FallbackTrail = scored
            .Where(x => !string.Equals(x.Model.Id, best.Model.Id, StringComparison.OrdinalIgnoreCase))
            .Take(3).Select(x => x.Model.Id).ToList();
        return decision;
    }

    /// <summary>按得分降序的备选链（最多 3 个），供请求失败回退。</summary>
    public List<string> FallbackOrder(TaskSignals signals, IReadOnlyList<ModelEntry> models, RouterPreferences prefs, string chosen)
    {
        return (models ?? Array.Empty<ModelEntry>())
            .Where(m => m.Enabled && !m.Stale && !m.IsEmbedding && !m.Id.Equals(chosen, StringComparison.OrdinalIgnoreCase))
            .Where(m => prefs?.ExcludeIds == null || !prefs.ExcludeIds.Any(x => x != null && x.Equals(m.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(m => new { Model = m, Score = Score(signals, m, prefs) })
            // 排序键与 Decide 完全一致（得分 → 单价 → 延迟 → Id）：否则运行期实际回退顺序与 /route info 显示的回退链不是同一条
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Model.CostPer1K)
            .ThenBy(x => x.Model.AvgLatencyMs <= 0 ? int.MaxValue : x.Model.AvgLatencyMs)
            .ThenBy(x => x.Model.Id, StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .Select(x => x.Model.Id)
            .ToList();
    }

    public double Score(TaskSignals s, ModelEntry m, RouterPreferences prefs)
    {
        double score = 0;
        score += 3.0 * CapabilityMatch(s.TaskType, m.Capabilities);
        score += 2.0 * ContextFit(s.ContextTokens, m.ContextWindow);
        score += 1.5 * LatencyScore(m.AvgLatencyMs, s.LatencyBudgetMs);
        score += 1.0 * CostScore(m.CostPer1K) * (prefs?.CostWeight ?? 1.0);
        score += 1.5 * ToolFit(s.NeedTool, m.ParamsB);
        if (m.SampleCount >= 5 && m.HealthScore < 0.5) score -= 1.0;
        score -= 2.0 * Overkill(s, m);
        return score;
    }

    private static double CapabilityMatch(string taskType, List<string> caps)
    {
        if (taskType == "chat") return 1;
        if (caps == null) return -1;
        bool hit = caps.Any(c => string.Equals(c, taskType, StringComparison.OrdinalIgnoreCase));
        if (!hit && (taskType == "code" || taskType == "math") && caps.Contains("reason")) hit = true;
        return hit ? 1 : -1;
    }

    private static double ContextFit(int need, int window) => window >= Math.Max(need, 1) ? 1 : -1;

    /// <summary>延迟分：未知延迟（0）不参与评分，返回 0；否则按预算归一化到 [-1,1]。</summary>
    private static double LatencyScore(int avgMs, int budgetMs)
    {
        if (avgMs <= 0 || budgetMs <= 0) return 0;
        double raw = 1.0 - (double)avgMs / budgetMs;
        return Math.Clamp(raw, -1, 1);
    }

    private static double CostScore(double costPer1K)
    {
        if (costPer1K <= 0) return 1;
        return 1.0 / (1.0 + costPer1K * 100);
    }

    private static double ToolFit(bool needTool, double paramsB) => needTool && paramsB > 0 && paramsB <= 4 ? 1 : 0;

    /// <summary>简单 chat 选大模型时扣分，避免“杀鸡用牛刀”。</summary>
    private static double Overkill(TaskSignals s, ModelEntry m)
    {
        if (s.TaskType != "chat") return 0;
        if (s.NeedTool || s.ExplicitThink || s.ContextTokens > 1200) return 0;
        return m.ParamsB >= 7 ? 1 : 0;
    }

    private static string ReasonCode(TaskSignals s, ModelEntry m)
    {
        if (s.NeedTool && m.ParamsB > 0 && m.ParamsB <= 4) return "tool-fit";
        if (m.Capabilities != null && m.Capabilities.Any(c => c == s.TaskType)) return "cap:" + s.TaskType;
        if (m.Endpoint == "local") return "local-first";
        return "score";
    }

    /// <summary>
    /// 自动配置联动表。强制思考优先级高于本表；返回 forced=true 时 thinking 固定为 on。
    /// </summary>
    public AutoConfig BuildAutoConfig(TaskSignals s, string modelId, IReadOnlyList<ModelEntry> models, RouterPreferences prefs, out bool forced, out string forceLabel)
    {
        var cfg = new AutoConfig();
        cfg.Endpoint = "local";
        var chosenModel = (models ?? Array.Empty<ModelEntry>()).FirstOrDefault(m => m != null
            && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
        switch (s.TaskType)
        {
            case "code":
            case "math":
                cfg.Thinking = ThinkingModes.On;
                cfg.Sampling = "precise";
                break;
            case "tool":
                cfg.Thinking = ThinkingModes.Auto;
                cfg.Sampling = "balanced";
                break;
            case "creative":
                cfg.Thinking = ThinkingModes.Auto;
                cfg.Sampling = "creative";
                break;
            default:
                cfg.Thinking = ThinkingModes.Off;
                cfg.Sampling = "balanced";
                break;
        }
        // 路由报告的端点必须跟随最终选中的模型：远程模型统一写成 local 会误导 /route 诊断
        if (chosenModel != null && !string.IsNullOrWhiteSpace(chosenModel.Endpoint)) cfg.Endpoint = chosenModel.Endpoint;

        if (s.ExplicitThink)
        {
            cfg.Thinking = ThinkingModes.On;
            cfg.Sampling = "precise";
        }
        if (s.ExplicitFast)
        {
            cfg.Thinking = ThinkingModes.Off;
            cfg.Sampling = "fast";
        }

        double paramsB = ParamSize.Parse(modelId);
        forced = ParamSize.ShouldForceThinking(paramsB, _smallThinkThresholdB);
        forceLabel = forced ? ParamSize.ForceLabel(paramsB, _smallThinkThresholdB) : null;
        if (forced) cfg.Thinking = ThinkingModes.On;
        cfg.ForcedThinking = forced;
        return cfg;
    }

    /// <summary>状态栏路由摘要：Auto → 模型 · taskType · sampling。</summary>
    public static string Summary(RouteDecision d)
    {
        if (d == null) return "关闭";
        return $"{d.ChosenModelId} · {d.TaskType} · {d.AutoConfig?.Sampling ?? "balanced"}";
    }
}
