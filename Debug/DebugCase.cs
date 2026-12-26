using System.Globalization;
using System.Text;
using System.Text.Json;
using Crux.Core;
using Crux.Models;

namespace Crux.Debug;

/// <summary>
/// 一条内容调试用例。所有字段都可以在用例文件里省略，省略时用运行参数或当前会话的设置兜底；
/// 断言字段全为空表示只收回答、不做判定（用于人工比对）。
/// </summary>
public sealed class DebugCase
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string System { get; set; }
    public string Model { get; set; }
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? MaxTokens { get; set; }
    public int Repeat { get; set; } = 1;
    public bool Tools { get; set; }

    public List<string> Tags { get; set; } = new();
    public List<string> ExpectContains { get; set; } = new();
    public List<string> ExpectAny { get; set; } = new();
    /// <summary>回答里不能出现的内容（忽略大小写）。用来断言"没有胡说""没有泄漏提示词"。</summary>
    public List<string> ExpectNotContains { get; set; } = new();
    /// <summary>要求回答里有一段可解析的 JSON 对象（按花括号配对扫描，支持嵌套与字符串内的括号）。</summary>
    public bool ExpectJson { get; set; }
    /// <summary>要求工具轨迹里确实执行过这些工具（被跳过的调用不算）。</summary>
    public List<string> ExpectTools { get; set; } = new();
    public string ExpectRegex { get; set; }
    public int? ExpectMinChars { get; set; }
    public int? ExpectMaxChars { get; set; }
    public int? ExpectMaxLatencyMs { get; set; }
    /// <summary>首字延迟上限（毫秒），用于盯住流式体验有没有退化。</summary>
    public int? ExpectMaxFirstTokenMs { get; set; }

    public string Label => string.IsNullOrWhiteSpace(Title) ? Id : $"{Id} · {Title}";
}

/// <summary>用例文件解析结果。Warnings 里的条目是"能跑但需要留意"的问题，例如重复 Id 被改名。</summary>
public sealed class DebugCaseSet
{
    public string Path { get; init; } = string.Empty;
    public List<DebugCase> Cases { get; } = new();
    public List<string> Warnings { get; } = new();
    public string DisplayName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// 用例文件读取：支持 JSON 数组、{"cases":[...]} 对象与 JSONL（每行一个对象）。
/// 解析失败直接给出"第几项、哪个字段"的定位信息，避免批量跑完才发现用例写错。
/// </summary>
public static class DebugCaseFile
{
    private static readonly string[] Extensions = { ".json", ".jsonl", ".ndjson" };

    public static bool IsSupported(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return Extensions.Contains(ext);
    }

    public static DebugCaseSet Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new TuiError("E7002", "用例文件缺失", "未指定用例文件", "在调试工作台里选择一个 .json / .jsonl 用例文件");
        if (!File.Exists(path))
            throw new TuiError("E7002", "用例文件不存在", path, "检查路径，或把用例放进 Data\\debug\\cases");

        string text;
        try
        {
            if (!TextBytes.TryReadFile(path, out text, out _))
                throw new TuiError("E7002", "用例文件读取失败", $"{System.IO.Path.GetFileName(path)}：不是文本文件", "用例文件应为 UTF-8/GBK/UTF-16 的 JSON 或 JSONL");
        }
        catch (Exception ex)
        {
            throw new TuiError("E7002", "用例文件读取失败", $"{System.IO.Path.GetFileName(path)}：{ex.Message}", "检查文件是否被占用");
        }
        if (string.IsNullOrWhiteSpace(text))
            throw new TuiError("E7002", "用例文件为空", System.IO.Path.GetFileName(path), "至少写入一条用例");

        var set = new DebugCaseSet { Path = System.IO.Path.GetFullPath(path) };
        bool jsonExtension = System.IO.Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
        if (jsonExtension && LooksLikeJsonDocument(text))
        {
            try
            {
                ReadJsonDocument(text, set);
            }
            catch (TuiError te) when (te.Title == "用例 JSON 格式错误" && CountNonEmptyLines(text) > 1)
            {
                // 扩展名是 .json 但内容实际上是每行一个对象：按 JSONL 再试一次，
                // 避免"文件命名不同就整个跑不起来"。只有整份文档解析失败才回退——
                // 合法文档里缺 prompt 这类字段级错误必须原样报出来，不能被 JSONL 二次解析的错误盖掉。
                set.Cases.Clear();
                ReadJsonLines(text, set);
            }
        }
        else
        {
            ReadJsonLines(text, set);
        }

        if (set.Cases.Count == 0)
            throw new TuiError("E7002", "用例文件没有有效用例", System.IO.Path.GetFileName(path), "每条用例至少要有 prompt 字段");
        Dedupe(set);
        return set;
    }

    /// <summary>列出目录下所有可用例文件，按修改时间倒序。</summary>
    public static List<string> Discover(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return new List<string>();
        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(IsSupported)
                .Where(p => !System.IO.Path.GetFileName(p).StartsWith("access", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static int CountNonEmptyLines(string text)
    {
        int count = 0;
        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
            if (line.Trim().Length > 0) count++;
        return count;
    }

    private static bool LooksLikeJsonDocument(string text)
    {
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            return ch == '[' || ch == '{';
        }
        return false;
    }

    private static void ReadJsonDocument(string text, DebugCaseSet set)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            throw new TuiError("E7002", "用例 JSON 格式错误", ex.Message, "检查逗号、引号与括号是否配对");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var item in root.EnumerateArray())
                {
                    set.Cases.Add(Parse(item, index, set));
                    index++;
                }
                return;
            }
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cases", out var cases))
            {
                // 显式区分「有 cases 字段但写错了类型」和「单个用例对象」：否则 {"cases":{}} 会被当成单条用例报"缺少 prompt"
                if (cases.ValueKind != JsonValueKind.Array)
                    throw new TuiError("E7002", "用例 JSON 结构不支持", "cases 字段应为数组", "写成 {\"cases\": [ ... ]}，或直接给一个用例对象");
                int index = 0;
                foreach (var item in cases.EnumerateArray())
                {
                    set.Cases.Add(Parse(item, index, set));
                    index++;
                }
                return;
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                set.Cases.Add(Parse(root, 0, set));
                return;
            }
            throw new TuiError("E7002", "用例 JSON 结构不支持", "根节点应为数组或含 cases 数组的对象");
        }
    }

    private static void ReadJsonLines(string text, DebugCaseSet set)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        int index = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                set.Cases.Add(Parse(doc.RootElement, index, set, i + 1));
                index++;
            }
            catch (JsonException ex)
            {
                throw new TuiError("E7002", "第 " + (i + 1) + " 行 JSON 格式错误", ex.Message, "JSONL 每行必须是一个完整的对象");
            }
        }
    }

    private static DebugCase Parse(JsonElement el, int index, DebugCaseSet set, int lineNo = 0)
    {
        string where = lineNo > 0 ? $"第 {lineNo} 行" : $"第 {index + 1} 项";
        if (el.ValueKind != JsonValueKind.Object)
            throw new TuiError("E7002", $"{where}不是对象", "用例必须是 JSON 对象", "参考 Data\\debug\\cases\\sample.json");

        var c = new DebugCase
        {
            Id = Str(el, "id") ?? Str(el, "name"),
            Title = Str(el, "title") ?? Str(el, "desc"),
            Prompt = Str(el, "prompt") ?? Str(el, "question") ?? Str(el, "input"),
            System = Str(el, "system") ?? Str(el, "systemPrompt"),
            Model = Str(el, "model"),
            ExpectRegex = Str(el, "expectRegex") ?? Str(el, "regex"),
            Temperature = Num(el, "temperature") ?? Num(el, "temp"),
            TopP = Num(el, "topP"),
            MaxTokens = Int(el, "maxTokens"),
            Repeat = Int(el, "repeat") ?? 1,
            Tools = Bool(el, "tools") ?? false,
            ExpectMinChars = Int(el, "minChars") ?? Int(el, "expectMinChars"),
            ExpectMaxChars = Int(el, "maxChars") ?? Int(el, "expectMaxChars"),
            ExpectMaxLatencyMs = Int(el, "maxLatencyMs") ?? Int(el, "expectMaxLatencyMs"),
            ExpectMaxFirstTokenMs = Int(el, "maxFirstTokenMs") ?? Int(el, "expectMaxFirstTokenMs"),
            ExpectJson = Bool(el, "expectJson") ?? false
        };
        c.Tags = StrList(el, "tags");
        c.ExpectContains = StrList(el, "expectContains", "contains", "expect");
        c.ExpectAny = StrList(el, "expectAny", "anyOf");
        c.ExpectNotContains = StrList(el, "expectNotContains", "notContains", "expectNone");
        c.ExpectTools = StrList(el, "expectTools", "toolsUsed", "mustCall");

        if (string.IsNullOrWhiteSpace(c.Prompt))
            throw new TuiError("E7002", $"{where}缺少 prompt", "用例必须写人要发给模型的正文", "给该条用例补一个 prompt 字段");

        if (string.IsNullOrWhiteSpace(c.Id)) c.Id = "case-" + (index + 1).ToString("00");
        if (c.Repeat < 1) c.Repeat = 1;
        if (c.Repeat > 20)
        {
            c.Repeat = 20;
            set.Warnings.Add($"{c.Id} 的 repeat 超过 20，已按 20 次执行");
        }
        if (!string.IsNullOrWhiteSpace(c.ExpectRegex))
        {
            try
            {
                _ = new System.Text.RegularExpressions.Regex(c.ExpectRegex);
            }
            catch (Exception ex)
            {
                throw new TuiError("E7002", $"{where}的 expectRegex 非法", ex.Message, "修正正则表达式");
            }
        }
        return c;
    }

    private static void Dedupe(DebugCaseSet set)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in set.Cases)
        {
            string baseId = c.Id;
            int n = 2;
            // 不设上限：早先 n>999 直接 break 会在上千条同名用例时留下重复 Id
            while (!seen.Add(c.Id))
            {
                c.Id = baseId + "-" + n;
                n++;
            }
            if (c.Id != baseId) set.Warnings.Add($"用例 Id 重复，已改名为 {c.Id}");
        }
    }

    /// <summary>工作台"新建用例"用的模板文件名：同一分钟连按两次不覆盖，自动追加 -2、-3……</summary>
    public static string UniqueTemplatePath(string casesDir, DateTimeOffset now)
    {
        string stamp = now.ToString("MMdd-HHmm");
        string path = System.IO.Path.Combine(casesDir, $"cases-{stamp}.json");
        for (int n = 2; File.Exists(path); n++)
            path = System.IO.Path.Combine(casesDir, $"cases-{stamp}-{n}.json");
        return path;
    }

    private static string Str(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    private static double? Num(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (v.ValueKind == JsonValueKind.String && NumberText.TryParseFinite(v.GetString(), out double s)) return s;
        return null;
    }

    private static int? Int(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && NumberText.TryParseInt(v.GetString(), out int s)) return s;
        return null;
    }

    private static bool? Bool(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b)) return b;
        return null;
    }

    private static List<string> StrList(JsonElement el, params string[] names)
    {
        var list = new List<string>();
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var v)) continue;
            if (v.ValueKind == JsonValueKind.String)
            {
                string s = v.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            else if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in v.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
            if (list.Count > 0) break;
        }
        return list;
    }

    /// <summary>生成一份可直接改写的用例模板（工作台里用于"新建用例"）。</summary>
    public static string SampleJson(string modelHint)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[");
        sb.AppendLine("  {");
        sb.AppendLine("    \"id\": \"smoke-01\",");
        sb.AppendLine("    \"title\": \"基础可用性\",");
        sb.AppendLine("    \"prompt\": \"用一句话说明你能做什么。\",");
        if (!string.IsNullOrWhiteSpace(modelHint))
            // 按 JSON 规则转义：模型名里带引号/反斜杠时模板不能变成非法 JSON
            sb.AppendLine("    \"model\": " + JsonSerializer.Serialize(modelHint.Trim()) + ",");
        sb.AppendLine("    \"temperature\": 0.2,");
        sb.AppendLine("    \"maxTokens\": 256,");
        sb.AppendLine("    \"tags\": [\"smoke\"],");
        sb.AppendLine("    \"expectContains\": [],");
        sb.AppendLine("    \"expectNotContains\": [\"作为一个 AI\"],");
        sb.AppendLine("    \"expectJson\": false,");
        sb.AppendLine("    \"minChars\": 2,");
        sb.AppendLine("    \"maxChars\": 300,");
        sb.AppendLine("    \"maxFirstTokenMs\": 3000");
        sb.AppendLine("  }");
        sb.AppendLine("]");
        return sb.ToString();
    }
}
