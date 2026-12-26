using System.Text;
using System.Text.Json;
using Crux.Core;
using Crux.Models;
using Crux.Storage;

namespace Crux.Debug;

/// <summary>运行记录的落盘、读取与两次运行之间的差异比较。</summary>
public static class DebugReport
{
    private const string ResultsFile = "results.json";
    private const string ReportFile = "report.md";
    private const string TranscriptFile = "transcript.md";

    /// <summary>为一次运行分配目录：runs\时间戳-模型短名，重名时追加序号。</summary>
    public static string CreateRunDirectory(PathService paths, string runId, string model)
    {
        string slug = Slug(model);
        string root = paths.DebugRunsDir;
        Directory.CreateDirectory(root);
        string dir = Path.Combine(root, slug.Length == 0 ? runId : runId + "-" + slug);
        int n = 2;
        while (Directory.Exists(dir))
        {
            dir = Path.Combine(root, (slug.Length == 0 ? runId : runId + "-" + slug) + "-" + n);
            n++;
        }
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Slug(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return string.Empty;
        var sb = new StringBuilder();
        foreach (char ch in model)
        {
            if (char.IsLetterOrDigit(ch) || ch == '.') sb.Append(ch);
            else if (ch is '-' or '_') sb.Append('-');
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 24) break;
        }
        return sb.ToString().Trim('-', '.', '_');
    }

    public static void WriteAll(PathService paths, DebugRunSummary summary)
    {
        if (summary.Results == null) summary.Results = new List<DebugCaseResult>();
        try
        {
            string dir = summary.Directory ?? CreateRunDirectory(paths, summary.RunId, summary.Model);
            summary.Directory = dir;   // 调用方可能没预建目录，回填后 summary 才有完整的落盘坐标
            Directory.CreateDirectory(dir);

            // 先把三个路径都填好再写第一份文件：results.json 里要带上 reportPath/transcriptPath，
            // 否则 /t last、工作台重新加载后只能显示"—"。
            summary.ResultsPath = Path.Combine(dir, ResultsFile);
            summary.ReportPath = Path.Combine(dir, ReportFile);
            summary.TranscriptPath = Path.Combine(dir, TranscriptFile);

            AtomicFile.Write(summary.ResultsPath, JsonSerializer.Serialize(summary, JsonConfig.Options));
            AtomicFile.Write(summary.ReportPath, BuildMarkdown(summary));
            AtomicFile.Write(summary.TranscriptPath, BuildTranscript(summary));
        }
        catch (Exception ex)
        {
            // 报告落盘失败不能把已经跑完的批次变成异常：结果仍在内存里，界面照常展示
            summary.Warnings.Add("结果落盘失败：" + ex.Message);
        }
    }

    public static string BuildMarkdown(DebugRunSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 批量内容调试报告");
        sb.AppendLine();
        sb.AppendLine($"- 运行：{s.RunId}（{(s.Cancelled ? "已取消" : "完成")}）");
        sb.AppendLine($"- 时间：{s.StartedAt:yyyy-MM-dd HH:mm:ss} → {s.FinishedAt:HH:mm:ss}，用时 {s.Duration.TotalSeconds:0.0}s");
        sb.AppendLine($"- 操作员：{s.Operator}");
        sb.AppendLine($"- 模型：{s.Model}");
        sb.AppendLine($"- 用例文件：{s.CaseFile}");
        sb.AppendLine($"- 结果：{s.Passed}/{s.Total} 通过（通过率 {s.PassRate:0.0}%），平均 {s.AvgLatencyMs:0}ms，累计 {s.TotalTokens} token");
        sb.AppendLine($"- 延迟：p50 {s.PercentileLatency(0.50)}ms · p95 {s.PercentileLatency(0.95)}ms · 最大 {s.MaxLatencyMs}ms；首字 p95 {s.PercentileFirstToken(0.95)}ms");
        if (!string.IsNullOrWhiteSpace(s.Note)) sb.AppendLine($"- 备注：{s.Note}");
        sb.AppendLine();

        sb.AppendLine("| 用例 | 结果 | 次数 | 字符 | 耗时 | 首字 | token | 说明 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var r in s.Results)
        {
            string verdict = r.Ok ? "通过" : "失败";
            string note = r.Error ?? (r.Failures.Count > 0 ? string.Join("；", r.Failures) : "—");
            string round = r.Repeat > 1 ? r.Repeat.ToString() : "—";
            sb.AppendLine($"| {Escape(r.Display)} | {verdict} | {round} | {r.Chars} | {r.LatencyMs}ms | {r.FirstTokenMs}ms | {r.Tokens} | {Escape(TextWidth.Limit(note, 120))} |");
        }
        sb.AppendLine();

        var tags = s.ByTag();
        if (tags.Count > 1)
        {
            sb.AppendLine("## 标签分布");
            sb.AppendLine();
            sb.AppendLine("| 标签 | 通过 / 总数 | 通过率 |");
            sb.AppendLine("| --- | --- | --- |");
            foreach (var (tag, total, passed) in tags)
                sb.AppendLine($"| {Escape(tag)} | {passed}/{total} | {(total == 0 ? 0 : passed * 100.0 / total):0.0}% |");
            sb.AppendLine();
        }

        var failed = s.Results.Where(r => !r.Ok).ToList();
        if (failed.Count > 0)
        {
            sb.AppendLine("## 失败明细");
            sb.AppendLine();
            foreach (var r in failed)
            {
                sb.AppendLine($"### {r.Display}");
                sb.AppendLine();
                if (!string.IsNullOrEmpty(r.Error)) sb.AppendLine("- 错误：" + r.Error);
                foreach (var f in r.Failures) sb.AppendLine("- " + f);
                if (r.ToolTrace.Count > 0)
                    foreach (var t in r.ToolTrace) sb.AppendLine("- 工具：" + t);
                sb.AppendLine();
                string shown = TextWidth.Limit(r.Answer ?? string.Empty, 800);
                string fence = Fence(shown);
                sb.AppendLine(fence + "text");
                sb.AppendLine(shown);
                sb.AppendLine(fence);
                sb.AppendLine();
            }
        }

        if (s.Warnings.Count > 0)
        {
            sb.AppendLine("## 提示");
            sb.AppendLine();
            foreach (var w in s.Warnings) sb.AppendLine("- " + w);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildTranscript(DebugRunSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 调试对话记录 {s.RunId}");
        sb.AppendLine();
        sb.AppendLine($"模型 {s.Model} · 操作员 {s.Operator} · {s.StartedAt:yyyy-MM-dd HH:mm}");
        sb.AppendLine();
        foreach (var r in s.Results)
        {
            sb.AppendLine($"## {r.Display}　{(r.Ok ? "通过" : "失败")}");
            sb.AppendLine();
            sb.AppendLine($"- 模型：{r.Model}　耗时：{r.LatencyMs}ms　首字：{r.FirstTokenMs}ms　长度：{r.Chars} 字");
            if (r.Failures.Count > 0) sb.AppendLine("- 失败：" + string.Join("；", r.Failures));
            if (!string.IsNullOrEmpty(r.Error)) sb.AppendLine("- 错误：" + r.Error);
            foreach (var t in r.ToolTrace) sb.AppendLine("- 工具：" + t);
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(r.Reasoning))
            {
                sb.AppendLine("<details><summary>思考过程</summary>");
                sb.AppendLine();
                sb.AppendLine(r.Reasoning);
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }
            string answer = r.Answer ?? string.Empty;
            string fence = Fence(answer);
            sb.AppendLine(fence + "text");
            sb.AppendLine(answer);
            sb.AppendLine(fence);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>围栏长度：取正文里最长连续反引号再多一个，至少 3 个，避免回答自带 ``` 把代码块提前截断。</summary>
    public static string Fence(string text)
    {
        int max = 0, run = 0;
        foreach (char ch in text ?? string.Empty)
        {
            if (ch == '`') { run++; if (run > max) max = run; }
            else run = 0;
        }
        return new string('`', Math.Max(3, max + 1));
    }

    private static string Escape(string text) =>
        (text ?? string.Empty).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    /// <summary>读取已有运行结果；文件缺失或格式损坏时返回 null，调用方按"无记录"处理。</summary>
    public static DebugRunSummary TryLoad(string runDirectory)
    {
        if (string.IsNullOrWhiteSpace(runDirectory)) return null;
        string path = Path.Combine(runDirectory, ResultsFile);
        if (!File.Exists(path)) return null;
        try
        {
            var summary = JsonSerializer.Deserialize<DebugRunSummary>(File.ReadAllText(path), JsonConfig.Options);
            if (summary != null) summary.Directory = runDirectory;
            return summary;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 列出最近若干次运行。按 results.json 的写入时间倒序（≈该次运行的结束时刻），
    /// 缺失时退回目录时间；同时间戳再按目录名排，避免依赖"目录名以时间戳开头"这个巧合。
    /// </summary>
    public static List<string> RecentRuns(PathService paths, int count = 12)
    {
        try
        {
            if (!Directory.Exists(paths.DebugRunsDir)) return new List<string>();
            return Directory.EnumerateDirectories(paths.DebugRunsDir)
                .Select(dir => (Dir: dir, Stamp: RunStamp(dir)))
                .OrderByDescending(x => x.Stamp)
                .ThenByDescending(x => Path.GetFileName(x.Dir), StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(1, count))
                .Select(x => x.Dir)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>运行目录的时间锚点：优先 results.json（写完即结束），没有再退回目录本身。</summary>
    private static DateTime RunStamp(string dir)
    {
        try
        {
            string results = Path.Combine(dir, ResultsFile);
            if (File.Exists(results)) return File.GetLastWriteTimeUtc(results);
            return Directory.GetLastWriteTimeUtc(dir);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    public static string LatestRun(PathService paths) => RecentRuns(paths, 1).FirstOrDefault();

    /// <summary>
    /// 两次运行的差异：按用例 Id 对齐，给出结果翻转、长度与耗时变化。
    /// 用于调提示词之后确认"改好了没、有没有把别的用例带坏"。
    /// </summary>
    public static string BuildDiff(DebugRunSummary before, DebugRunSummary after)
    {
        var sb = new StringBuilder();
        sb.AppendLine("批量调试差异");
        sb.AppendLine();
        sb.AppendLine($"  基准  {before.RunId} · {before.Passed}/{before.Total} 通过 · 平均 {before.AvgLatencyMs:0}ms");
        sb.AppendLine($"  本次  {after.RunId} · {after.Passed}/{after.Total} 通过 · 平均 {after.AvgLatencyMs:0}ms");
        sb.AppendLine();

        // 同一用例重复执行（repeat>1）时按 CaseId#Repeat 分别对齐：以前按 CaseId 分组取 First，
        // 第 2 次及以后的重复结果会被直接丢掉，翻转看不见。
        var b = before.Results.GroupBy(DiffKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var a = after.Results.GroupBy(DiffKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var ids = b.Keys.Union(a.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int flipToPass = 0, flipToFail = 0, same = 0;
        var rows = new List<string>();
        foreach (var id in ids)
        {
            b.TryGetValue(id, out var rb);
            a.TryGetValue(id, out var ra);
            if (rb == null)
            {
                rows.Add($"  + {id}：新增用例（{(ra.Ok ? "通过" : "失败")}）");
                continue;
            }
            if (ra == null)
            {
                rows.Add($"  - {id}：本次未执行");
                continue;
            }
            string state;
            if (!rb.Ok && ra.Ok) { state = "失败→通过"; flipToPass++; }
            else if (rb.Ok && !ra.Ok) { state = "通过→失败"; flipToFail++; }
            else { state = rb.Ok ? "通过" : "失败"; same++; }

            int lenDelta = ra.Chars - rb.Chars;
            int msDelta = ra.LatencyMs - rb.LatencyMs;
            bool changed = state.Contains("→") || Math.Abs(lenDelta) >= 20 || Math.Abs(msDelta) >= 500;
            if (!changed) continue;

            string note = ra.Ok ? "—" : (ra.Error ?? string.Join("；", ra.Failures));
            rows.Add($"  · {id}：{state}　长度 {Signed(lenDelta)}　耗时 {Signed(msDelta)}ms　{TextWidth.Limit(note, 60)}");
        }

        sb.AppendLine($"结论：{flipToPass} 条由失败转为通过，{flipToFail} 条由通过转为失败，{same} 条结果未变");
        sb.AppendLine();
        if (rows.Count == 0) sb.AppendLine("  （没有值得关注的变化）");
        foreach (var row in rows) sb.AppendLine(row);
        return sb.ToString();
    }

    private static string Signed(int value) => value > 0 ? "+" + value : value.ToString();

    private static string DiffKey(DebugCaseResult r) =>
        r.Repeat > 1 ? $"{r.CaseId}#{r.Repeat}" : r.CaseId;
}
