using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crux.Core;
using Crux.Models;

namespace Crux.Tools;

/// <summary>风险档位：常规（只读）/ 中危（会改动本机状态）/ 高危（删除、格式化、系统目录、强推）。</summary>
public enum RiskLevel
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

/// <summary>一次风险判定的结果：档位 + 命中的原因（用于审批浮层逐条展示）。</summary>
public sealed record RiskAssessment(RiskLevel Level, IReadOnlyList<string> Reasons)
{
    public static readonly RiskAssessment Safe = new(RiskLevel.Low, Array.Empty<string>());

    /// <summary>审批浮层左上角的风险徽标。</summary>
    public string Badge => Level switch
    {
        RiskLevel.High => "高危",
        RiskLevel.Medium => "中危",
        _ => "常规"
    };

    /// <summary>徽标配色槽位。</summary>
    public string Token => Level switch
    {
        RiskLevel.High => "Error",
        RiskLevel.Medium => "Warning",
        _ => "Muted"
    };
}

/// <summary>审批记录项：参数按出现顺序原样展示，不做截断。</summary>
public sealed record ToolArg(string Key, string Value);

/// <summary>一次工具许可请求：工具名、风险档位、判定原因与原始参数。</summary>
public sealed record ToolApprovalRequest(
    string ToolName,
    string Purpose,
    RiskAssessment Risk,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ToolArg> Args);

/// <summary>许可结果：拒绝 / 只允许本次 / 本会话都允许（高危永远拿不到后者）。</summary>
public enum ToolDecision
{
    Deny = 0,
    AllowOnce = 1,
    AllowSession = 2
}

/// <summary>工具定义。BaseRisk 是工具本身的固有风险，参数层面的命中由 <see cref="ToolRegistry.EvaluateRisk"/> 叠加。</summary>
public sealed class ToolSpec
{
    public string Name { get; init; }
    public string Title { get; init; }
    /// <summary>一句话用途，直接进系统提示词的工具清单。</summary>
    public string Purpose { get; init; }
    /// <summary>参数名摘要（只列名字，供提示词清单使用）。</summary>
    public string Params { get; init; } = "无";
    public RiskLevel BaseRisk { get; init; } = RiskLevel.Low;
    public string SchemaJson { get; init; }
    public Func<Dictionary<string, JsonElement>, ToolContext, ToolResult> Run { get; init; }
}

public sealed class ToolResult
{
    public bool Ok { get; init; }
    public string Text { get; init; }
    public static ToolResult Success(string text) => new() { Ok = true, Text = text };
    public static ToolResult Fail(string text) => new() { Ok = false, Text = text };
}

/// <summary>工具执行上下文：允许根目录、超时与只读/审批标记。</summary>
public sealed class ToolContext
{
    public string ToolRoot { get; init; }
    public int TimeoutSec { get; init; } = 20;
    /// <summary>
    /// 是否已获得人工许可。<see cref="ToolExecutor"/> 对固有风险达到中危的工具强制校验：
    /// 为 false 时直接拒绝执行。会话侧由审批浮层置 true，调试侧由显式放行名单置 true。
    /// </summary>
    public bool Approved { get; init; }
}

/// <summary>
/// 工具注册表与安全策略。
/// 路径参数一律规范化后限制在 ToolRoot 内，越界直接拒绝，防路径穿越；
/// 风险只做分类与解释；是否执行由审批浮层（高危必问，中危按策略询问）与
/// <see cref="ToolExecutor"/> 的 Approved 闸门共同决定。
/// </summary>
public sealed class ToolRegistry
{
    // 破坏性命令：动词用词边界并锚定到命令开头/分隔符，避免误伤路径中的普通单词；
    // git 需匹配到具体破坏性子命令，不能只匹配 git 本身。
    private static readonly Regex DestructivePattern = new(
        @"(?:^|[;&|])\s*(?:(?:sudo|doas)\s+)?(?:remove-item|ri|del|erase|rmdir|rd|rm|format|clear-content|stop-process|taskkill|shutdown|restart-computer|reg\s+delete|diskpart|bcdedit|takeown|icacls|bcdboot|initdisk|dd|mkfs|cipher\s+/w|chkdsk\s+/f)\b|\bgit\s+(?:clean|reset\s+--hard|checkout\s+--|rebase\s+--hard|stash\s+clear|push\s+(?:-f|--force))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 只读命令外壳（type/ls/get-childitem 等）不算破坏，命中与否由动词表决定，不再单独做白名单。

    private static readonly Regex SensitivePathPattern = new(
        @"system32|\\windows\\|/windows/|hkey_local_machine|hklm\\|hkey_current_user\\software|\\.ssh\\|id_rsa|id_ed25519|credentials|\\shadow\\|/etc/shadow|ntuser\.dat|sam\.db",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient Http = CreateHttp();

    static ToolRegistry()
    {
        // .NET Core 默认不带 GBK/GB2312 等代码页；注册后 web_fetch 才能按 charset / meta 正确解码中文旧站点
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch { /* 平台不带 CodePages 时保持 UTF-8 解码 */ }
    }

    /// <summary>判断输入是否为 http/https 地址（忽略首尾空白与协议大小写）。</summary>
    public static bool IsHttpUrl(string input)
    {
        string s = (input ?? string.Empty).Trim();
        return s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, ToolSpec> _tools = new(StringComparer.OrdinalIgnoreCase);
    public string ToolRoot { get; }
    public string DataRoot { get; }

    public ToolRegistry(string toolRoot, string dataRoot = null)
    {
        ToolRoot = string.IsNullOrWhiteSpace(toolRoot) ? AppContext.BaseDirectory : Path.GetFullPath(toolRoot);
        DataRoot = string.IsNullOrWhiteSpace(dataRoot) ? ToolRoot : Path.GetFullPath(dataRoot);
        RegisterBuiltins();
    }

    public IReadOnlyCollection<ToolSpec> All => _tools.Values;

    public ToolSpec Get(string name) => name != null && _tools.TryGetValue(name, out var t) ? t : null;

    /// <summary>按工具集返回可用工具：off 为空，其余一律全集（不再有教学集）。</summary>
    public List<ToolSpec> ForToolSet(string toolSet) =>
        ToolSets.IsOn(toolSet) ? _tools.Values.ToList() : new List<ToolSpec>();

    /// <summary>原生 tools 参数。</summary>
    public List<object> BuildNativeSchema(string toolSet)
    {
        var list = new List<object>();
        foreach (var t in ForToolSet(toolSet))
        {
            list.Add(new Dictionary<string, object>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Purpose,
                    ["parameters"] = JsonSerializer.Deserialize<object>(t.SchemaJson, JsonConfig.Compact)
                }
            });
        }
        return list;
    }

    /// <summary>路径规范化并校验是否位于 ToolRoot 之内（含符号链接/junction 的最终目标）。</summary>
    public bool TryResolvePath(string input, out string fullPath, out string error)
    {
        fullPath = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "错误：路径为空";
            return false;
        }
        try
        {
            string candidate = input.Trim().Trim('"');
            if (!Path.IsPathRooted(candidate))
                candidate = Path.Combine(ToolRoot, candidate);
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception ex)
        {
            error = "错误：路径非法（" + ex.Message + "）";
            return false;
        }
        string root = ToolRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!IsUnderRoot(fullPath, root))
        {
            error = "错误：路径超出允许范围";
            return false;
        }
        // 逐级解析符号链接/junction：链接可能把中间目录指向 ToolRoot 之外，绕过字符串校验
        try
        {
            string relative = Path.GetRelativePath(ToolRoot, fullPath);
            string cursor = ToolRoot;
            if (!string.Equals(relative, ".", StringComparison.Ordinal))
            {
                foreach (var part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    cursor = Path.Combine(cursor, part);
                    if (!File.Exists(cursor) && !Directory.Exists(cursor)) continue; // 不存在的路径无链接可解析
                    FileSystemInfo fsi = Directory.Exists(cursor) ? new DirectoryInfo(cursor) : new FileInfo(cursor);
                    var link = fsi.ResolveLinkTarget(returnFinalTarget: true);
                    if (link == null) continue; // 非链接，无需校验
                    cursor = Path.GetFullPath(link.FullName);
                    if (!IsUnderRoot(cursor, root))
                    {
                        error = "错误：链接目标超出允许范围";
                        return false;
                    }
                }
            }
            if (SensitivePathPattern.IsMatch(fullPath) || SensitivePathPattern.IsMatch(cursor))
            {
                error = "错误：命中敏感路径，已拦截";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = "错误：链接解析失败（" + ex.Message + "）";
            return false;
        }
        return true;
    }

    private static bool IsUnderRoot(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 风险判定：工具固有档位 + 破坏性命令 + 敏感路径，取最高档并收集全部原因。
    /// 与早期版本不同，这里不再直接拒绝，只给出档位与解释，由审批浮层决定是否执行。
    /// </summary>
    public RiskAssessment EvaluateRisk(string name, Dictionary<string, JsonElement> args)
    {
        var spec = Get(name);
        if (spec == null) return new RiskAssessment(RiskLevel.Low, Array.Empty<string>());

        var reasons = new List<string>();
        RiskLevel level = spec.BaseRisk;
        if (spec.BaseRisk >= RiskLevel.Medium)
            reasons.Add($"{spec.Name} 属于会改动本机状态的工具");

        bool hitDestructive = false, hitSensitive = false;
        foreach (var kv in args ?? new Dictionary<string, JsonElement>())
        {
            if (kv.Value.ValueKind != JsonValueKind.String) continue;
            string v = kv.Value.GetString() ?? string.Empty;
            if (v.Length == 0) continue;
            // 两个规则独立判定：命中破坏性命令同时带敏感路径时，两条原因都要报出来。
            if (!hitDestructive && DestructivePattern.IsMatch(v)) hitDestructive = true;
            if (!hitSensitive && SensitivePathPattern.IsMatch(v)) hitSensitive = true;
        }
        if (hitDestructive)
        {
            level = RiskLevel.High;
            reasons.Add("命令命中破坏性操作规则（删除/格式化/强推/关机）");
        }
        if (hitSensitive)
        {
            level = RiskLevel.High;
            reasons.Add("参数命中敏感路径规则（系统目录/凭据/注册表）");
        }
        return new RiskAssessment(level, reasons);
    }

    /// <summary>
    /// 是否需要弹审批：高危永远需要；中危在「危险操作先询问」策略下需要，会话白名单可挡；常规直接执行。
    /// </summary>
    public static bool NeedsApproval(RiskAssessment risk, string policy, bool whitelisted)
    {
        if (risk == null) return false;
        if (risk.Level >= RiskLevel.High) return true;
        if (risk.Level == RiskLevel.Medium) return policy != ToolPolicies.Auto && !whitelisted;
        return false;
    }

    public static bool IsDestructiveCommand(string command) =>
        !string.IsNullOrEmpty(command) && DestructivePattern.IsMatch(command);

    private void RegisterBuiltins()
    {
        _tools["get_time"] = new ToolSpec
        {
            Name = "get_time",
            Title = "当前时间",
            Purpose = "读取本机日期、时间、星期、时区与 UTC 偏移",
            Params = "无",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{}}",
            Run = (_, __) =>
            {
                var now = DateTimeOffset.Now;
                string offset = now.Offset.ToString(@"hh\:mm");
                return ToolResult.Success($"当前时间：{now:yyyy-MM-dd HH:mm:ss} {ChineseWeekday(now.DayOfWeek)}\n时区：{TimeZoneInfo.Local.Id}\nUTC 偏移：{offset}");
            }
        };

        _tools["calc"] = new ToolSpec
        {
            Name = "calc",
            Title = "计算",
            Purpose = "计算算术表达式，支持 + - * / % 与括号",
            Params = "expression",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"expression\":{\"type\":\"string\"}},\"required\":[\"expression\"]}",
            Run = (args, __) =>
            {
                string expr = GetString(args, "expression");
                var (ok, value, err) = Calculator.Evaluate(expr);
                return ok ? ToolResult.Success($"{expr} = {value}") : ToolResult.Fail($"计算失败：{err}");
            }
        };

        _tools["list_files"] = new ToolSpec
        {
            Name = "list_files",
            Title = "列目录",
            Purpose = "列出一层目录条目，目录项以 / 结尾",
            Params = "path?",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}",
            Run = (args, __) =>
            {
                string path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path)) path = ".";
                if (!TryResolvePath(path, out string full, out string err)) return ToolResult.Fail(err);
                if (!Directory.Exists(full)) return ToolResult.Fail($"错误：目录不存在 {full}");
                try
                {
                    var all = Directory.EnumerateFileSystemEntries(full)
                        .OrderByDescending(Directory.Exists)
                        .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (all.Count == 0) return ToolResult.Success($"（空）{full}");
                    bool more = all.Count > 300;
                    var items = more ? all.Take(300).ToList() : all;
                    var sb = new StringBuilder();
                    // 条目数按实际统计报出来，别把"只取了前 300"说成"一共 300 项"
                    sb.AppendLine($"目录：{full}（{items.Count} 项{(more ? $"，共 {all.Count} 项，仅列前 300 项" : string.Empty)}）");
                    foreach (var it in items)
                    {
                        bool isDir = Directory.Exists(it);
                        sb.AppendLine($"{(isDir ? "[D]" : "[F]")} {Path.GetRelativePath(full, it)}{(isDir ? "/" : "")}");
                    }
                    return ToolResult.Success(sb.ToString().TrimEnd());
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["search_files"] = new ToolSpec
        {
            Name = "search_files",
            Title = "搜索文件内容",
            Purpose = "按正则搜一个目录下的文本文件，返回 文件:行号:内容",
            Params = "pattern, path?",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"pattern\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"}},\"required\":[\"pattern\"]}",
            Run = (args, __) =>
            {
                string pattern = GetString(args, "pattern");
                if (string.IsNullOrEmpty(pattern)) return ToolResult.Fail("错误：pattern 必填");
                string path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path)) path = ".";
                if (!TryResolvePath(path, out string full, out string err)) return ToolResult.Fail(err);
                if (!Directory.Exists(full)) return ToolResult.Fail($"错误：目录不存在 {full}");
                Regex regex;
                // 匹配超时：模型写出的回溯正则（如 (a+)+$）遇到长行会把工具线程卡死，250ms 直接放弃
                try { regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)); }
                catch (Exception ex) { return ToolResult.Fail("错误：正则非法（" + ex.Message + "）"); }

                var hits = new List<string>();
                const int max = 60;
                // 递归枚举带 IgnoreInaccessible + 不跟符号链接：默认 SearchOption.AllDirectories
                // 碰到一个无权限子目录就整次搜索直接报错；单文件读失败也只跳过该文件。
                var enumOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                try
                {
                    foreach (var file in Directory.EnumerateFiles(full, "*", enumOptions))
                    {
                        if (hits.Count >= max) break;
                        if (!IsProbablyText(file)) continue;
                        try
                        {
                            // 与附件/RAG 共用文本解码：GBK/GB18030 中文文件不再变成乱码导致搜不到关键字，二进制文件直接跳过。
                            if (!TextBytes.TryDecode(File.ReadAllBytes(file), out string content, out _)) continue;
                            using var reader = new StringReader(content);
                            int lineNo = 0;
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                lineNo++;
                                if (!regex.IsMatch(line)) continue;
                                hits.Add($"{Path.GetRelativePath(full, file)}:{lineNo}:{TextWidth.Trim(line.Trim(), 120)}");
                                if (hits.Count >= max) break;
                            }
                        }
                        catch (RegexMatchTimeoutException) { throw; }
                        catch (IOException) { /* 单文件读取失败（被占用/损坏）不影响其它文件 */ }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return ToolResult.Fail("错误：正则匹配超时（250ms），请简化 pattern（避免嵌套量词）");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
                return hits.Count == 0
                    ? ToolResult.Success($"未找到匹配：{pattern}")
                    : ToolResult.Success(string.Join("\n", hits) + (hits.Count >= max ? $"\n…（已到 {max} 条上限）" : string.Empty));
            }
        };

        _tools["read_file"] = new ToolSpec
        {
            Name = "read_file",
            Title = "读取文件",
            Purpose = "按 BOM/UTF-8/GB18030 自动识别编码读取文本文件，最多 120 行 / 256KB",
            Params = "path",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}",
            Run = (args, __) =>
            {
                string path = GetString(args, "path");
                if (!TryResolvePath(path, out string full, out string err)) return ToolResult.Fail(err);
                if (!File.Exists(full)) return ToolResult.Fail($"错误：文件不存在 {full}");
                try
                {
                    var fi = new FileInfo(full);
                    if (fi.Length > 256 * 1024) return ToolResult.Fail($"错误：文件过大（{FormatSize(fi.Length)}），超过 256KB 上限");
                    if (!TextBytes.TryDecode(File.ReadAllBytes(full), out string content, out _))
                        return ToolResult.Fail("错误：不是文本文件（包含二进制字节）");
                    var lines = new List<string>();
                    bool moreLines = false;
                    using (var reader = new StringReader(content))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (lines.Count >= 120) { moreLines = true; break; }
                            lines.Add(line);
                        }
                    }
                    string text = string.Join("\n", lines);
                    if (moreLines) text += "\n…（仅显示前 120 行）";
                    return ToolResult.Success(text);
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["write_file"] = new ToolSpec
        {
            Name = "write_file",
            Title = "写入文件",
            Purpose = "写入或追加文本到文件，自动建目录",
            Params = "path, content, append?",
            BaseRisk = RiskLevel.Medium,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"},\"append\":{\"type\":\"boolean\"}},\"required\":[\"path\",\"content\"]}",
            Run = (args, ctx) =>
            {
                string path = GetString(args, "path");
                if (!TryResolvePath(path, out string full, out string err)) return ToolResult.Fail(err);
                string content = GetString(args, "content");
                bool append = args != null && args.TryGetValue("append", out var ap) && ap.ValueKind == JsonValueKind.True;
                try
                {
                    string dir = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (append) File.AppendAllText(full, content, new UTF8Encoding(false));
                    else File.WriteAllText(full, content, new UTF8Encoding(false));
                    long size = new FileInfo(full).Length;
                    return ToolResult.Success($"已写入：{full}（{FormatSize(size)}）");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["run_command"] = new ToolSpec
        {
            Name = "run_command",
            Title = "执行命令",
            Purpose = "在工具根目录执行一条 shell 命令并回传输出，默认 20 秒超时",
            Params = "command, timeoutSec?",
            BaseRisk = RiskLevel.Medium,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"},\"timeoutSec\":{\"type\":\"integer\"}},\"required\":[\"command\"]}",
            Run = (args, ctx) =>
            {
                string command = GetString(args, "command");
                if (string.IsNullOrWhiteSpace(command)) return ToolResult.Fail("错误：command 必填");
                int timeout = Math.Clamp(GetInt(args, "timeoutSec", 20), 3, 120);
                return RunCommand(command, timeout, ctx.ToolRoot);
            }
        };

        _tools["open_path"] = new ToolSpec
        {
            Name = "open_path",
            Title = "打开路径",
            Purpose = "用默认程序打开文件、目录或网址",
            Params = "target",
            BaseRisk = RiskLevel.Medium,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\"}},\"required\":[\"target\"]}",
            Run = (args, __) =>
            {
                string target = GetString(args, "target")?.Trim();
                if (string.IsNullOrWhiteSpace(target)) return ToolResult.Fail("错误：target 必填");
                try
                {
                    if (IsHttpUrl(target))
                    {
                        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                        return ToolResult.Success($"已打开：{target}");
                    }
                    if (!TryResolvePath(target, out string full, out string err)) return ToolResult.Fail(err);
                    if (!File.Exists(full) && !Directory.Exists(full)) return ToolResult.Fail($"错误：路径不存在 {full}");
                    Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
                    return ToolResult.Success($"已打开：{full}");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["web_fetch"] = new ToolSpec
        {
            Name = "web_fetch",
            Title = "抓取网页",
            Purpose = "抓取 http/https 页面或纯文本，返回去掉标签后的正文（≤4000 字）",
            Params = "url",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"url\":{\"type\":\"string\"}},\"required\":[\"url\"]}",
            Run = (args, __) =>
            {
                string url = GetString(args, "url")?.Trim();
                if (string.IsNullOrWhiteSpace(url)) return ToolResult.Fail("错误：url 必填");
                if (!IsHttpUrl(url))
                    return ToolResult.Fail("错误：url 必须以 http:// 或 https:// 开头");
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var resp = Http.GetAsync(url, cts.Token).GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode) return ToolResult.Fail($"错误：HTTP {resp.StatusCode}");
                    // 最多读 50 万字符（约 1MB 文本）：旧实现 ReadAsStringAsync 会把整页（含几十 MB 的
                    // 压缩包/日志页）全部读进内存再截断到 4000 字，内存和 GC 都被白白拖高。
                    string body = ReadBodyLimited(resp.Content, cts.Token, out bool truncated);
                    string type = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                    string text = type.Contains("html", StringComparison.OrdinalIgnoreCase) ? StripHtml(body) : body;
                    text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
                    string note = truncated ? "（正文过长，已按前 50 万字符截断）\n" : string.Empty;
                    return ToolResult.Success($"来源：{url}\n{note}{(text.Length > 4000 ? TextWidth.Limit(text, 4000) : text)}");
                }
                catch (OperationCanceledException)
                {
                    return ToolResult.Fail("错误：抓取超时（20s）");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["system_info"] = new ToolSpec
        {
            Name = "system_info",
            Title = "系统信息",
            Purpose = "读取操作系统、CPU 核数、内存、运行时与工具根目录",
            Params = "无",
            BaseRisk = RiskLevel.Low,
            SchemaJson = "{\"type\":\"object\",\"properties\":{}}",
            Run = (_, ctx) =>
            {
                var sb = new StringBuilder();
                sb.AppendLine($"操作系统：{Environment.OSVersion}");
                sb.AppendLine($"主机名：{Environment.MachineName}");
                sb.AppendLine($"CPU 核数：{Environment.ProcessorCount}");
                sb.AppendLine($"进程内存：{Environment.WorkingSet / 1024 / 1024} MB");
                sb.AppendLine($".NET：{Environment.Version}");
                sb.AppendLine($"时区：{TimeZoneInfo.Local.Id}");
                sb.AppendLine($"工具根目录：{ctx.ToolRoot}");
                try
                {
                    var drive = new DriveInfo(Path.GetPathRoot(ctx.ToolRoot) ?? "/");
                    sb.AppendLine($"磁盘可用：{FormatSize(drive.AvailableFreeSpace)} / {FormatSize(drive.TotalSize)}");
                }
                catch { /* 盘符不存在时忽略 */ }
                return ToolResult.Success(sb.ToString().TrimEnd());
            }
        };

        _tools["clipboard"] = new ToolSpec
        {
            Name = "clipboard",
            Title = "剪贴板",
            Purpose = "读取或写入本机剪贴板文本（action=get|set）",
            Params = "action, text?",
            BaseRisk = RiskLevel.Medium,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"action\":{\"type\":\"string\"},\"text\":{\"type\":\"string\"}},\"required\":[\"action\"]}",
            Run = (args, __) =>
            {
                string action = (GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
                try
                {
                    if (action == "get")
                    {
                        string text = Clipboard.ReadText();
                        return text == null
                            ? ToolResult.Fail("错误：剪贴板读取失败或没有文本内容")
                            : ToolResult.Success(string.IsNullOrEmpty(text) ? "（剪贴板为空）" : text);
                    }
                    if (action == "set")
                    {
                        string text = GetString(args, "text") ?? string.Empty;
                        Clipboard.WriteText(text);
                        return ToolResult.Success($"已写入剪贴板（{text.Length} 字）");
                    }
                    return ToolResult.Fail("错误：action 只支持 get / set");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };

        _tools["memory_note"] = new ToolSpec
        {
            Name = "memory_note",
            Title = "记事",
            Purpose = "把一条结论追加到本机长期记事本 notes.md",
            Params = "content",
            BaseRisk = RiskLevel.Medium,
            SchemaJson = "{\"type\":\"object\",\"properties\":{\"content\":{\"type\":\"string\"}},\"required\":[\"content\"]}",
            Run = (args, __) =>
            {
                string content = GetString(args, "content");
                if (string.IsNullOrWhiteSpace(content)) return ToolResult.Fail("错误：content 必填");
                try
                {
                    // 随身配置/笔记只写本地数据目录，不落 %LOCALAPPDATA% 等用户目录。
                    string dir = DataRoot;
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir, "notes.md");
                    File.AppendAllText(file, $"- [{DateTimeOffset.Now:yyyy-MM-dd HH:mm}] {content.Trim()}\n", new UTF8Encoding(false));
                    int lines = File.ReadLines(file).Count();
                    return ToolResult.Success($"已记录到 notes.md（累计 {lines} 条）");
                }
                catch (Exception ex)
                {
                    return ToolResult.Fail("错误：" + ex.Message);
                }
            }
        };
    }

    /// <summary>
    /// 执行一条 shell 命令并收集输出。run_command 工具与 /shell、/sys shell 共用同一实现，
    /// 避免两套超时/收流逻辑漂移。
    /// </summary>
    public static ToolResult RunCommand(string command, int timeoutSec, string workRoot)
    {
        if (string.IsNullOrWhiteSpace(command)) return ToolResult.Fail("错误：command 必填");
        try
        {
            var psi = BuildShellStartInfo(command, workRoot);
            using var proc = Process.Start(psi);
            if (proc == null) return ToolResult.Fail("错误：无法启动 shell");
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            // 边读边收集，避免输出填满管道导致子进程阻塞死锁。
            var t1 = Task.Run(() => Drain(proc.StandardOutput, stdout));
            var t2 = Task.Run(() => Drain(proc.StandardError, stderr));
            if (!proc.WaitForExit(Math.Max(1, timeoutSec) * 1000))
            {
                try { proc.Kill(true); } catch { /* 已退出 */ }
                return ToolResult.Fail($"错误：命令超时（{timeoutSec}s），已终止");
            }
            Task.WaitAll(new[] { t1, t2 }, 2000);
            // 子进程的孙进程可能还占着管道句柄，导致读取任务 2 秒内没结束；
            // 此时读 StringBuilder 必须与 Drain 的写入同锁，否则并发读写会抛异常或读到半截。
            string outText, errText;
            lock (stdout) outText = stdout.ToString();
            lock (stderr) errText = stderr.ToString();
            string output = (outText + errText).Trim();
            return ToolResult.Success(string.IsNullOrEmpty(output) ? "（无输出）" : output);
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("错误：" + ex.Message);
        }
    }

    /// <summary>
    /// Windows PowerShell 5.1（未安装 PowerShell 7 时的回退）在标准输出被重定向时默认按系统 ANSI/OEM 代码页
    /// （中文系统为 GB2312）写字节，而父进程按 UTF-8 读取，导致中文乱码。执行用户命令前先切到 UTF-8。
    /// </summary>
    internal const string PowerShellUtf8Preamble =
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; ";

    internal static ProcessStartInfo BuildShellStartInfo(string command, string workDir, bool forceLegacyPowerShell = false)
    {
        string dir = string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir)
            ? Environment.CurrentDirectory
            : workDir;
        if (!OperatingSystem.IsWindows())
        {
            var unix = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // 必须用 ArgumentList 传 -c 与命令：Arguments 字符串会被按空格拆成多个 argv，带空格的命令直接坏掉
            unix.ArgumentList.Add("-c");
            unix.ArgumentList.Add(command);
            return unix;
        }
        // 优先 PowerShell 7：C# 版早期固定 cmd.exe /c，导致 PowerShell 语法（管道、Where-Object）全部报错。
        string shell = forceLegacyPowerShell ? "powershell.exe" : ResolveWindowsShell();
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (shell.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            bool legacy = shell.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase);
            psi.ArgumentList.Add(legacy ? PowerShellUtf8Preamble + command : command);
        }
        return psi;
    }

    private static string ResolveWindowsShell()
    {
        string pwsh7 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (File.Exists(pwsh7)) return pwsh7;
        return "powershell.exe";
    }

    /// <summary>按响应声明字符集（默认 UTF-8）最多读 maxChars 个字符，超出即停并标记 truncated。</summary>
    private static string ReadBodyLimited(HttpContent content, CancellationToken ct, out bool truncated, int maxChars = 500_000)
    {
        // UTF-8 每字符最多 4 字节：按 4×maxChars 字节封顶读取，足够解出 maxChars 个字符，又不会把整页读进内存。
        const int maxBytes = 2_100_000;
        var stream = content.ReadAsStream(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int total = 0;
        while (total < maxBytes)
        {
            int n = stream.Read(buffer, 0, Math.Min(buffer.Length, maxBytes - total));
            if (n <= 0) break;
            ms.Write(buffer, 0, n);
            total += n;
        }
        bool moreBytes = total >= maxBytes && stream.ReadByte() >= 0;
        return DecodeBody(ms.ToArray(), content.Headers.ContentType?.CharSet, maxChars, out truncated, moreBytes);
    }

    /// <summary>
    /// 把抓取到的原始字节解码成文本：BOM → 响应头 charset → 页面 meta charset → UTF-8。
    /// 同时按 maxChars 做代理对安全截断，供 ReadBodyLimited 与自检共用。
    /// </summary>
    public static string DecodeBody(byte[] raw, string headerCharset, int maxChars, out bool truncated, bool moreBytes = false)
    {
        raw ??= Array.Empty<byte>();
        Encoding encoding = ResolveEncoding(raw, headerCharset, out int bomLength);
        int offset = Math.Min(bomLength, raw.Length);
        string text = encoding.GetString(raw, offset, raw.Length - offset);
        bool cut = moreBytes || text.Length > maxChars;
        if (text.Length > maxChars) text = TextWidth.SafeSlice(text, 0, Math.Max(0, maxChars));
        truncated = cut;
        return text;
    }

    private static Encoding ResolveEncoding(byte[] raw, string headerCharset, out int bomLength)
    {
        bomLength = 0;
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) { bomLength = 3; return new UTF8Encoding(false); }
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE) { bomLength = 2; return Encoding.Unicode; }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF) { bomLength = 2; return Encoding.BigEndianUnicode; }
        string charset = NormalizeCharset(headerCharset);
        if (charset == null) charset = SniffMetaCharset(raw);
        if (charset != null)
        {
            try { return Encoding.GetEncoding(charset); }
            catch { /* 未知 charset 回退 UTF-8 */ }
        }
        return new UTF8Encoding(false);
    }

    private static string NormalizeCharset(string charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return null;
        string s = charset.Trim().Trim('"', '\'').Trim();
        return s.Length == 0 ? null : s;
    }

    private static string SniffMetaCharset(byte[] raw)
    {
        // 只看前 4KB 的 ASCII 元信息：<meta charset="gbk"> 或 content="text/html; charset=gb2312"
        int len = Math.Min(raw.Length, 4096);
        if (len <= 0) return null;
        string head = Encoding.ASCII.GetString(raw, 0, len);
        var m = Regex.Match(head, @"charset\s*=\s*[""']?\s*([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static void Drain(StreamReader reader, StringBuilder sink)
    {
        try
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                lock (sink)
                {
                    // 超过上限只停止追加、继续读：停止读会让子进程写满管道后阻塞，
                    // 于是一条正常但话多的命令会被误判成"超时"。单行超长（压缩成一行的 JSON 等）
                    // 也按剩余额度截断，避免一行就把 StringBuilder 撑到几十 MB。
                    if (sink.Length >= 8000) continue;
                    int room = 8000 - sink.Length;
                    if (line.Length <= room) sink.AppendLine(line);
                    else sink.Append(TextWidth.SafeSlice(line, 0, room)).AppendLine("…");
                }
            }
        }
        catch { /* 进程被终止时读取会异常，属正常 */ }
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        // 版本跟程序集走：写死 7.0 会让被抓取站点的日志与发布版本对不上。
        string version = typeof(ToolRegistry).Assembly.GetName().Version?.ToString(3) ?? "dev";
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"Mozilla/5.0 (compatible; CruxTUI/{version})");
        return client;
    }

    private static string StripHtml(string html)
    {
        string s = Regex.Replace(html, @"<(script|style)[\s\S]*?</\1>", string.Empty, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(p|div|li|tr|h[1-6])>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "<[^>]+>", string.Empty);
        s = System.Net.WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t\u00A0]+", " ");
        return s;
    }

    private static string GetString(Dictionary<string, JsonElement> args, string key)
    {
        if (args != null && args.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return string.Empty;
    }

    private static int GetInt(Dictionary<string, JsonElement> args, string key, int fallback)
    {
        if (args != null && args.TryGetValue(key, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int j)) return j;
        }
        return fallback;
    }

    private static bool IsProbablyText(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > 2 * 1024 * 1024) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string[] textExt = { ".txt", ".md", ".json", ".cs", ".ps1", ".js", ".ts", ".py", ".html", ".css", ".xml", ".yml", ".yaml", ".ini", ".cfg", ".log", ".sql", ".sh" };
            return textExt.Contains(ext);
        }
        catch
        {
            return false;
        }
    }

    private static string ChineseWeekday(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日"
    };

    private static string FormatSize(long bytes) =>
        bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes / 1024.0 / 1024.0:0.00} MB";
}

/// <summary>
/// 剪贴板访问：Windows 用 STA 下的 PowerShell（Get-Clipboard / Set-Clipboard），
/// Linux 依次尝试 wl-copy / xclip。避免引入 WinForms 依赖。
/// </summary>
internal static class Clipboard
{
    public static string ReadText()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var r = RunHidden("powershell.exe", new[] { "-NoLogo", "-NoProfile", "-STA", "-Command", ToolRegistry.PowerShellUtf8Preamble + "Get-Clipboard -Raw" });
                return r.Ok ? r.Output : null;
            }
            foreach (var (exe, args) in new[]
            {
                ("wl-paste", new[] { "--no-newline" }),
                ("xclip", new[] { "-o", "-selection", "clipboard" })
            })
            {
                var r = RunHidden(exe, args);
                if (r.Ok && r.Output.Length > 0) return r.Output;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static void WriteText(string text)
    {
        // 用 Base64 传输正文，绕开引号/换行/中文在命令行转义上的坑。
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty));
        if (OperatingSystem.IsWindows())
        {
            string script = ToolRegistry.PowerShellUtf8Preamble + "$t=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + b64 + "')); Set-Clipboard -Value $t";
            var r = RunHidden("powershell.exe", new[] { "-NoLogo", "-NoProfile", "-STA", "-Command", script });
            // Set-Clipboard 可能因会话/桌面限制失败（如非交互会话）：如实报错，不要谎报已写入
            if (!r.Ok) throw new InvalidOperationException("写入剪贴板失败：" + (string.IsNullOrEmpty(r.Error) ? "powershell 退出码非零" : r.Error));
            return;
        }
        if (RunHiddenBool("wl-copy", Array.Empty<string>(), text)) return;
        if (RunHiddenBool("xclip", new[] { "-selection", "clipboard" }, text)) return;
        throw new InvalidOperationException("本机没有可用的剪贴板工具（wl-copy / xclip）");
    }

    /// <summary>
    /// 隐藏窗口运行并收集输出。stdout/stderr 用异步读取先收干再等退出：
    /// 先 WaitForExit 再 ReadToEnd 时，大段剪贴板文本写满管道会让子进程阻塞到 10 秒超时被误杀。
    /// </summary>
    private static (bool Ok, string Output, string Error) RunHidden(string exe, string[] args, string stdin = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {exe}");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (stdin != null)
        {
            try
            {
                proc.StandardInput.Write(stdin);
                proc.StandardInput.Close();
            }
            catch (IOException)
            {
                // 进程提前退出：以退出码与 stderr 为准
            }
        }
        if (!proc.WaitForExit(10_000))
        {
            try { proc.Kill(true); } catch { }
            return (false, string.Empty, $"{exe} 超时（10s）未退出");
        }
        string output = outTask.GetAwaiter().GetResult().TrimEnd('\r', '\n');
        string error = errTask.GetAwaiter().GetResult().Trim();
        return (proc.ExitCode == 0, output, error);
    }

    private static bool RunHiddenBool(string exe, string[] args, string stdin)
    {
        try
        {
            return RunHidden(exe, args, stdin).Ok;
        }
        catch
        {
            return false;
        }
    }
}
