using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crux.Models;

namespace Crux.Tools;

/// <summary>
/// 算术求值器（供 calc 工具使用）。仅接受数字与 + - * / % ( )，
/// 采用递归下降解析，避免依赖 DataTable.Compute 的方言差异。
/// </summary>
public static class Calculator
{
    public static (bool Ok, string Value, string Error) Evaluate(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return (false, null, "表达式为空");
        string expr = expression.Replace("×", "*").Replace("÷", "/").Replace("（", "(").Replace("）", ")").Trim();
        foreach (char ch in expr)
        {
            if (char.IsDigit(ch) || ch == '.' || ch == '+' || ch == '-' || ch == '*' || ch == '/' || ch == '%' || ch == '(' || ch == ')' || ch == ' ')
                continue;
            return (false, null, $"非法字符 '{ch}'");
        }
        try
        {
            var parser = new Parser(expr);
            double value = parser.ParseExpression();
            parser.EnsureEnd();
            if (double.IsNaN(value) || double.IsInfinity(value)) return (false, null, "结果不是有限数");
            string text = Math.Abs(value - Math.Round(value)) < 1e-9
                ? ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.######", CultureInfo.InvariantCulture);
            return (true, text, null);
        }
        catch (DivideByZeroException)
        {
            return (false, null, "除数为零");
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;

        public Parser(string s)
        {
            _s = s;
        }

        public double ParseExpression()
        {
            double left = ParseTerm();
            while (true)
            {
                SkipSpaces();
                if (Match('+')) left += ParseTerm();
                else if (Match('-')) left -= ParseTerm();
                else return left;
            }
        }

        private double ParseTerm()
        {
            double left = ParseFactor();
            while (true)
            {
                SkipSpaces();
                if (Match('*')) left *= ParseFactor();
                else if (Match('/'))
                {
                    double divisor = ParseFactor();
                    if (Math.Abs(divisor) < 1e-12) throw new DivideByZeroException();
                    left /= divisor;
                }
                else if (Match('%'))
                {
                    double divisor = ParseFactor();
                    if (Math.Abs(divisor) < 1e-12) throw new DivideByZeroException();
                    left %= divisor;
                }
                else return left;
            }
        }

        private double ParseFactor()
        {
            SkipSpaces();
            if (Match('-')) return -ParseFactor();
            if (Match('+')) return ParseFactor();
            if (Match('('))
            {
                double v = ParseExpression();
                if (!Match(')')) throw new FormatException("括号不匹配");
                return v;
            }
            int start = _i;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
            if (start == _i) throw new FormatException("表达式不完整");
            string num = _s.Substring(start, _i - start);
            if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                throw new FormatException($"非法数字 {num}");
            return value;
        }

        private void SkipSpaces()
        {
            while (_i < _s.Length && _s[_i] == ' ') _i++;
        }

        private bool Match(char c)
        {
            if (_i < _s.Length && _s[_i] == c)
            {
                _i++;
                return true;
            }
            return false;
        }

        public void EnsureEnd()
        {
            SkipSpaces();
            if (_i < _s.Length) throw new FormatException($"多余字符 '{_s[_i]}'");
        }
    }
}

/// <summary>
/// 工具调用文本回退解析。端点支持原生 tool_calls 时直接使用原生结构，
/// 只有纯文本端点才按多种社区约定提取：tag 对、围栏 JSON、Action 三段式、&lt;function=…&gt;、✿ 标记。
/// </summary>
public static class ToolCallParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.Multiline;

    private static readonly Regex TagPair = new(
        @"<tool_call>([\s\S]*?)</tool_call>|\[TOOL_CALL\]([\s\S]*?)\[/TOOL_CALL\]|✿FUNCTION✿\s*:?\s*([A-Za-z_][A-Za-z0-9_.-]*)\s*[\r\n]*✿ARGS✿\s*:?\s*(\{[\s\S]*?\})",
        Opt | RegexOptions.Compiled);

    private static readonly Regex FencedBlock = new(
        "```[A-Za-z0-9_+-]*\\r?\\n([\\s\\S]*?)```",
        RegexOptions.Compiled);

    private static readonly Regex ActionBlock = new(
        @"Action\s*[:：]\s*([A-Za-z_][A-Za-z0-9_.-]*)\s*[\r\n]+(?:Action\s*Input|参数|输入)\s*[:：]\s*(\{[\s\S]*?\})",
        Opt | RegexOptions.Compiled);

    private static readonly Regex FunctionTag = new(
        @"<function\s*=\s*([A-Za-z_][A-Za-z0-9_.-]*)\s*>([\s\S]*?)",
        Opt | RegexOptions.Compiled);

    /// <summary>解析文本中的全部工具调用；无匹配返回空列表。</summary>
    public static List<Models.ToolCall> Parse(string text)
    {
        var calls = new List<Models.ToolCall>();
        if (string.IsNullOrEmpty(text)) return calls;

        foreach (Match m in TagPair.Matches(text))
        {
            Models.ToolCall call;
            if (m.Groups[3].Success)
                call = new Models.ToolCall($"call_text_{calls.Count}", m.Groups[3].Value, m.Groups[4].Value.Trim());
            else
            {
                string inner = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
                call = FromJson(inner);
            }
            if (call != null) calls.Add(call);
        }
        if (calls.Count > 0) return calls;

        // ```json {name, arguments} ``` —— 只有内层确实是工具调用才认，普通 JSON 示例不误判
        foreach (Match m in FencedBlock.Matches(text))
        {
            var call = FromJson(m.Groups[1].Value.Trim());
            if (call != null) calls.Add(call);
        }
        if (calls.Count > 0) return calls;

        var action = ActionBlock.Match(text);
        if (action.Success)
        {
            calls.Add(new Models.ToolCall("call_text_action", action.Groups[1].Value, action.Groups[2].Value.Trim()));
            return calls;
        }

        foreach (Match m in FunctionTag.Matches(text))
        {
            string args = m.Groups[2].Value.Trim();
            calls.Add(new Models.ToolCall("call_text_fn", m.Groups[1].Value, string.IsNullOrEmpty(args) ? "{}" : args));
        }
        if (calls.Count > 0) return calls;

        // 整段裸 JSON：{"name":"calc","arguments":{...}}
        var bare = FromJson(text.Trim());
        if (bare != null) calls.Add(bare);
        return calls;
    }

    private static Models.ToolCall FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            string name = null;
            JsonElement argsEl = default;
            bool hasArgs = false;

            if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString();
            else if (root.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String) name = t.GetString();
            else if (root.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.Object)
            {
                if (f.TryGetProperty("name", out var fn) && fn.ValueKind == JsonValueKind.String) name = fn.GetString();
                if (f.TryGetProperty("arguments", out var fa)) { argsEl = fa; hasArgs = true; }
            }

            if (string.IsNullOrEmpty(name)) return null;

            if (!hasArgs)
            {
                if (root.TryGetProperty("arguments", out var a)) { argsEl = a; hasArgs = true; }
                else if (root.TryGetProperty("parameters", out var p)) { argsEl = p; hasArgs = true; }
            }

            string argsJson = "{}";
            if (hasArgs)
                argsJson = argsEl.ValueKind == JsonValueKind.String ? argsEl.GetString() ?? "{}" : argsEl.GetRawText();
            return new Models.ToolCall("call_text_" + Ids.Hash(json).Substring(0, 4), name, argsJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 展示前剥离工具调用文本。覆盖与 Parse 对称的六种形态：
    /// tag 对、围栏 JSON、Action 三段式、&lt;function=…&gt;、✿FUNCTION✿/✿ARGS✿、裸 JSON。
    /// 围栏只在内容真的是工具调用时才整块删除，普通 JSON 示例原样保留。
    /// </summary>
    public static string StripTags(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string s = text;

        s = Regex.Replace(s, @"<tool_call>[\s\S]*?</tool_call>", string.Empty, Opt);
        s = Regex.Replace(s, @"\[TOOL_CALL\][\s\S]*?\[/TOOL_CALL\]", string.Empty, Opt);
        s = StripFunctionTag(s);
        // 规则同时覆盖闭合与未闭合两种写法，避免残留参数 JSON。

        s = Regex.Replace(s, @"✿FUNCTION✿[\s\S]{0,120}?✿ARGS✿\s*:?\s*\{[\s\S]*?\}", string.Empty, Opt);

        var action = ActionBlock.Match(s);
        if (action.Success) s = s.Remove(action.Index, action.Length);

        // 围栏：仅当内层能解析成工具调用才整块移除（含 ``` 行）
        s = FencedBlock.Replace(s, m =>
            FromJson(m.Groups[1].Value.Trim()) != null ? string.Empty : m.Value);

        // 整段就是一条裸 JSON 调用
        string trimmed = s.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal) && FromJson(trimmed) != null) s = string.Empty;

        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    /// <summary>移除 &lt;function=name&gt;…&lt;/function&gt;；标签缺失时删到结尾。</summary>
    private static string StripFunctionTag(string s)
    {
        int start = s.IndexOf("<function=", StringComparison.OrdinalIgnoreCase);
        while (start >= 0)
        {
            string close = "</" + "function>";
            int end = s.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
            s = end >= 0 ? s.Remove(start, end + close.Length - start) : s.Remove(start);
            start = s.IndexOf("<function=", StringComparison.OrdinalIgnoreCase);
        }
        return s;
    }

    public static bool ContainsCall(string text) => Parse(text).Count > 0;
}

/// <summary>工具执行器：解析参数、路由到工具、限长结果（6000 字）。</summary>
public sealed class ToolExecutor
{
    private readonly ToolRegistry _registry;
    public const int MaxResultChars = 6000;

    public ToolExecutor(ToolRegistry registry)
    {
        _registry = registry;
    }

    public ToolResult Execute(string name, string argumentsJson, ToolContext ctx)
    {
        var spec = _registry.Get(name);
        if (spec == null) return ToolResult.Fail($"错误：未知工具 {name}");

        // 许可闸门：固有风险达到中危的工具必须先获批准（Approved=true）才执行。
        // 会话侧由审批浮层在调用前确认，调试侧由显式放行名单确认；这里只做最后一道判定，
        // 未获许可就连参数都不解析，避免"解析了才发现没权限"的歧义。
        if (spec.BaseRisk >= RiskLevel.Medium && (ctx == null || !ctx.Approved))
            return ToolResult.Fail($"已拒绝执行 {spec.Name}：该工具为{RiskWord(spec.BaseRisk)}，本次调用未获许可");

        Dictionary<string, JsonElement> args;
        try
        {
            args = ParseArgs(argumentsJson);
        }
        catch (JsonException ex)
        {
            return ToolResult.Fail($"错误：参数不是合法 JSON（{ex.Message}）");
        }
        ToolResult result;
        try
        {
            result = spec.Run(args, ctx);
        }
        catch (Exception ex)
        {
            // 工具实现内部抛异常时统一转成失败结果，绝不让异常穿透到生成管线。
            result = ToolResult.Fail($"错误：{spec.Name} 执行异常（{ex.GetType().Name}: {ex.Message}）");
        }
        string text = result.Text ?? string.Empty;
        if (text.Length > MaxResultChars) text = text.Substring(0, MaxResultChars) + "\n…（结果已截断）";
        return new ToolResult { Ok = result.Ok, Text = text };
    }

    /// <summary>执行原生 tool_call（arguments 已是 JSON 字符串）。</summary>
    public ToolResult Execute(Models.ToolCall call, ToolContext ctx) =>
        Execute(call?.Name, call?.Arguments ?? "{}", ctx);

    private static string RiskWord(RiskLevel level) => level switch
    {
        RiskLevel.High => "高危",
        RiskLevel.Medium => "中危",
        _ => "常规"
    };

    public RiskAssessment EvaluateRisk(string name, string argumentsJson)
    {
        Dictionary<string, JsonElement> args;
        try { args = ParseArgs(argumentsJson); }
        catch { args = new Dictionary<string, JsonElement>(); }
        return _registry.EvaluateRisk(name, args);
    }

    public static Dictionary<string, JsonElement> ParseArgs(string json)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return dict;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;
        foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
        return dict;
    }
}
