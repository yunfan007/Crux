using System.Text.RegularExpressions;
using Crux.Models;
using Crux.Services;
using Crux.Storage;

namespace Crux.Intel;

public sealed class GroundContext
{
    public List<GroundFact> Facts { get; } = new();
    public string Block { get; set; } = string.Empty;
    public bool Conflict { get; set; }
    public string Error { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// 事实锚定服务：查询分类 → SQL/向量双通道 → 融合 → 预算注入 → 回答校验。
/// 任一通道失败只降级自身，不阻断主对话。
/// </summary>
public sealed class GroundService
{
    private readonly ProjectionDb _db;
    private readonly FactStore _facts;
    private readonly RagService _rag;
    private readonly LogService _log;

    public GroundState State { get; }

    public GroundService(ProjectionDb db, FactStore facts, RagService rag, GroundState state, LogService log)
    {
        _db = db;
        _facts = facts;
        _rag = rag;
        State = state;
        _log = log;
    }

    /// <summary>查询分类：exact / semantic / hybrid。</summary>
    public static string Classify(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return "semantic";
        string q = question.ToLowerInvariant();
        bool exact = Regex.IsMatch(q, @"\d") ||
                     new[] { "多少", "几个", "哪天", "什么时候", "叫什么", "是什么", "列出", "是多少", "哪年", "总共", "代号" }.Any(q.Contains);
        bool semantic = new[] { "概念", "总结", "建议", "比较", "为什么", "怎么", "如何", "看法", "区别" }.Any(q.Contains);
        if (exact && semantic) return "hybrid";
        if (exact) return "exact";
        return "semantic";
    }

    /// <summary>
    /// 执行双通道并按 fusionMode 融合。SQL 通道异常只跳过本通道；
    /// 两路全空时返回 Error 文案，由调用方追加系统消息。
    /// </summary>
    /// <param name="precomputedRag">
    /// 调用方（聊天主链路）在 RAG 开启时已经取过的检索上下文。传入后直接复用其中的记忆，
    /// 不再对同一问题重复发起一次嵌入请求；为空时保持原行为自行检索。
    /// </param>
    public async Task<GroundContext> RunAsync(string question, ConnectionSettings conn, int launchPort, ContextBudget budget, CancellationToken ct, RagContext precomputedRag = null)
    {
        var ctx = new GroundContext();
        if (!State.Enabled) return ctx;

        string kind = Classify(question);
        var sqlFacts = new List<GroundFact>();

        if (State.SqlEnabled && (kind == "exact" || kind == "hybrid"))
        {
            string sql = Text2Sql.Generate(question);
            if (string.IsNullOrEmpty(sql))
            {
                ctx.Warnings.Add("SQL 转换失败，本次未使用精确事实");
            }
            else
            {
                string reject = Text2Sql.Validate(sql);
                if (reject != null)
                {
                    ctx.Warnings.Add($"E6001 SQL 查询被拒绝：{reject}");
                    _log.Warn($"Text2SQL 被拒绝：{reject}");
                }
                else
                {
                    var result = _db.Query(sql);
                    if (!result.Ok)
                    {
                        ctx.Warnings.Add("精确事实查询超时或失败，已跳过");
                    }
                    else
                    {
                        foreach (var row in result.Rows)
                        {
                            if (row.Length == 0) continue;
                            // key 取首列的行值（而非列名），多列时其余拼成 value，
                            // 否则所有 SQL 事实 key 同为列名会被误判为相互冲突。
                            string key = row[0];
                            string value = row.Length == 1 ? row[0] : string.Join(" | ", row.Skip(1));
                            sqlFacts.Add(new GroundFact
                            {
                                Kind = "SQL",
                                Key = key,
                                Value = value,
                                SourceLabel = "projection." + key,
                                Score = 1.0,
                                Tokens = TokenEstimator.Estimate(key + value)
                            });
                        }
                    }
                }
            }
        }

        var ragFacts = new List<GroundFact>();
        bool ragChannel = State.RagEnabled && _rag.State.Enabled && (kind == "semantic" || kind == "hybrid");
        if (ragChannel)
        {
            var ragCtx = precomputedRag ?? await _rag.RetrieveAsync(question, conn, launchPort, budget, ct).ConfigureAwait(false);
            if (!ragCtx.Available) ctx.Warnings.Add(string.IsNullOrWhiteSpace(ragCtx.Error) ? "RAG 通道不可用，已跳过" : ragCtx.Error);
            int n = 1;
            foreach (var m in ragCtx.Memories)
            {
                ragFacts.Add(new GroundFact
                {
                    Kind = "RAG",
                    Key = $"记忆{n++}",
                    Value = m.Text,
                    SourceLabel = $"{m.Source}/{m.SourceId}",
                    Score = m.Score,
                    Tokens = m.Tokens
                });
            }
        }

        // 用户事实永远优先且不参与置信阈值过滤
        var userFacts = _facts.All.Select(f => new GroundFact
        {
            Kind = "SQL",
            Key = f.Key,
            Value = f.Value,
            SourceLabel = "user",
            Score = 1.0,
            Tokens = TokenEstimator.Estimate(f.Key + f.Value)
        }).ToList();

        var ordered = new List<GroundFact>(userFacts);
        switch (State.FusionMode)
        {
            case FusionModes.RagFirst:
                ordered.AddRange(ragFacts);
                ordered.AddRange(sqlFacts);
                break;
            case FusionModes.Weighted:
                ordered.AddRange(Interleave(sqlFacts, ragFacts, budget));
                break;
            default:
                ordered.AddRange(sqlFacts);
                ordered.AddRange(ragFacts);
                break;
        }

        var filtered = ordered
            .Where(f => f.SourceLabel == "user" || f.Score >= State.ConfidenceThreshold || f.Kind == "SQL")
            .ToList();

        // 冲突检测：同键不同值
        foreach (var g in filtered.GroupBy(f => f.Key, StringComparer.Ordinal))
        {
            if (g.Select(f => f.Value).Distinct().Count() > 1)
            {
                ctx.Conflict = true;
                break;
            }
        }

        int limit = Math.Max(256, budget?.FactShare ?? 1024);
        int used = 0, dropped = 0;
        foreach (var f in filtered)
        {
            if (used + f.Tokens > limit)
            {
                dropped++;
                continue;
            }
            used += f.Tokens;
            ctx.Facts.Add(f);
        }

        if (ctx.Facts.Count == 0)
        {
            // 本轮没有任何事实可用时也要清掉上一轮残留：否则 /ground status 与回答校验
            // 会继续拿旧事实当依据，把新回答按不相关的事实误报冲突。
            State.LastFacts = new List<GroundFact>();
            State.LastWarnings = new List<string>(ctx.Warnings);
            ctx.Error = "当前无可用的结构化事实";
            return ctx;
        }

        ctx.Block = BuildBlock(ctx.Facts, ctx.Conflict, dropped);
        State.LastFacts = ctx.Facts;
        State.LastWarnings = ctx.Warnings;
        return ctx;
    }

    private static IEnumerable<GroundFact> Interleave(List<GroundFact> sql, List<GroundFact> rag, ContextBudget budget)
    {
        int sqlShare = budget?.FactShare ?? 1024;
        int ragShare = Math.Max(1, budget?.RagShare ?? 2048);
        // sqlShare 为 0 时除零会得到 Infinity，强转 int 溢出；先导向有限值再 clamp
        double ratio = sqlShare > 0 ? (double)ragShare / sqlShare : 0;
        int si = 0, ri = 0;
        while (si < sql.Count || ri < rag.Count)
        {
            if (si < sql.Count) yield return sql[si++];
            int take = Math.Clamp((int)Math.Round(ratio), 1, 16);
            for (int k = 0; k < take && ri < rag.Count; k++) yield return rag[ri++];
        }
    }

    public static string BuildBlock(List<GroundFact> facts, bool conflict, int dropped)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[事实依据 · 必须遵守]");
        // 生成带编号的 [事实N]/[记忆N] 标记，使模型可据此引用，HasCitation 正则才能匹配
        int factNo = 0, memoryNo = 0;
        foreach (var f in facts)
        {
            if (f.Kind == "SQL")
                sb.AppendLine($"[事实{++factNo}] {f.Key} = {f.Value}   (来源: {f.SourceLabel})");
            else
                sb.AppendLine($"[记忆{++memoryNo}] (相似度:{f.Score:0.00}) {f.Value}");
        }
        if (conflict) sb.AppendLine("[冲突] 上述两路结果不一致，请明确说明不确定。");
        if (dropped > 0) sb.AppendLine($"(裁剪 {dropped} 条)");
        sb.AppendLine("[事实依据结束]");
        sb.Append("仅依据上述事实回答；引用请标注 [事实N]/[记忆N]；事实中未包含的信息，回答\"不确定\"，不得推测或编造。");
        return sb.ToString();
    }

    public string StatusSummary()
    {
        if (!State.Enabled) return "关";
        string mode = State.FusionMode;
        return $"开 · {mode}";
    }
}

/// <summary>
/// 回答校验：抽取回答中的数字与日期，与事实依据比对；
/// 不一致返回警告文案，调用方追加 ⚠ 并置 groundWarning。永不阻断主对话。
/// </summary>
public static class AnswerVerifier
{
    private static readonly Regex NumberPattern = new(@"\d+(?:\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex DatePattern = new(@"\d{4}[-/年.]\d{1,2}[-/月.]\d{1,2}日?", RegexOptions.Compiled);
    private static readonly Regex CitationPattern = new(@"\[(?:事实|记忆)\d+\]", RegexOptions.Compiled);

    public static (bool Ok, List<string> Warnings) Verify(string answer, IReadOnlyList<GroundFact> facts)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(answer) || facts == null || facts.Count == 0)
            return (true, warnings);

        var factText = string.Join(" ", facts.Select(f => f.Key + " " + f.Value));
        var factNumbers = new HashSet<string>(NumberPattern.Matches(factText).Select(m => m.Value));
        var factDates = new HashSet<string>(DatePattern.Matches(factText).Select(m => Normalize(m.Value)));

        // 引用标记 [事实N]/[记忆N] 里的编号属于引用序号而非回答断言，校验前先剔除，
        // 否则两位及以上的引用编号会被误报为“数字未在事实依据中出现”。
        string answerNoCitations = CitationPattern.Replace(answer, " ");
        foreach (Match m in DatePattern.Matches(answerNoCitations))
        {
            string d = Normalize(m.Value);
            if (!factDates.Contains(d))
                warnings.Add($"日期 {m.Value} 未在事实依据中出现");
            if (warnings.Count >= 3) break;
        }

        // 数字比对前先抹掉日期片段：否则 2026-01-05 里的 01 / 05 会被当成独立数字误报
        string answerNoDates = DatePattern.Replace(answerNoCitations, " ");
        // 仅当回答包含与事实量级相当的“断言型数字”时才比对，避免把列表序号误判为幻觉
        foreach (Match m in NumberPattern.Matches(answerNoDates))
        {
            if (m.Value.Length <= 1) continue;
            if (factNumbers.Contains(m.Value)) continue;
            if (factNumbers.Count == 0) continue;
            warnings.Add($"数字 {m.Value} 未在事实依据中出现");
            if (warnings.Count >= 3) break;
        }

        return (warnings.Count == 0, warnings);
    }

    /// <summary>把 2026年1月5日 / 2026-01-05 / 2026/1/5 / 2026.1.5 统一成 2026-1-5，月日去掉前导零。</summary>
    private static string Normalize(string date)
    {
        string trimmed = date.TrimEnd('日');
        var parts = Regex.Split(trimmed, @"[-/年月.]");
        if (parts.Length == 3 && int.TryParse(parts[1], out int month) && int.TryParse(parts[2], out int day))
            return $"{parts[0].Trim()}-{month}-{day}";
        return trimmed.Replace("年", "-").Replace("月", "-").Replace("/", "-");
    }

    /// <summary>回答末尾的警告行（固定文案）。</summary>
    public const string WarningLine = "⚠ 回答中存在与事实依据不符的内容";

    /// <summary>答案是否带 [事实N]/[记忆N] 引用（缺引用只标记，不算错误）。</summary>
    public static bool HasCitation(string answer) =>
        !string.IsNullOrEmpty(answer) && CitationPattern.IsMatch(answer);
}
