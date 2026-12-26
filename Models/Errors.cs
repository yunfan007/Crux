using System.Text.RegularExpressions;

namespace Crux.Models;

/// <summary>
/// 错误模型。异常文案匹配 ^E\d{4} 时直接展示，否则包装为 E9001。
/// </summary>
public sealed class TuiError : Exception
{
    public string Code { get; }
    public string Title { get; }
    public string Hint { get; }
    public bool Recoverable { get; }

    /// <summary>
    /// 是否为「换个时刻再试就可能成功」的瞬时故障（连接失败、超时、429、5xx）。
    /// 调用方的自动重试只认这个标记：4xx 参数错误重试一万次也还是错。
    /// </summary>
    public bool Transient { get; }

    /// <summary>HTTP 类错误（E1002）对应的状态码；其他错误为 0。用于区分 401/403 这类换模型也没用的鉴权失败。</summary>
    public int HttpStatus { get; init; }

    public TuiError(string code, string title, string message, string hint = "", bool recoverable = true, bool transient = false)
        : base(message)
    {
        Code = code;
        Title = title;
        Hint = hint;
        Recoverable = recoverable;
        Transient = transient;
    }

    public string OneLine() => $"{Code} {Title}：{Message}";

    public string Block()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{Code} {Title}");
        sb.AppendLine($"  {Message}");
        if (!string.IsNullOrEmpty(Hint)) sb.AppendLine($"  下一步：{Hint}");
        return sb.ToString().TrimEnd();
    }

    private static readonly Regex CodePattern = new(@"^E\d{4}", RegexOptions.Compiled);

    /// <summary>把任意异常统一为 TuiError；已带错误码的透传。</summary>
    public static TuiError Wrap(Exception ex)
    {
        if (ex is TuiError te) return te;
        string msg = ex?.Message ?? "未知错误";
        if (CodePattern.IsMatch(msg))
        {
            return new TuiError(msg.Substring(0, 5), "运行错误", msg);
        }
        return new TuiError("E9001", "未知错误", msg, "Ctrl+K 面板·查看日志");
    }

    public static TuiError Connect(string detail) =>
        new("E1001", "连接失败", detail, "检查连接配置（Ctrl+G）后重连", transient: true);

    /// <summary>
    /// HTTP 错误。408/425/429/5xx 标成瞬时故障交给上层退避重试；
    /// 其余 4xx 是地址、密钥或参数写错，重试没有意义。
    /// </summary>
    public static TuiError Http(int status, string detail, bool transient = false) =>
        new("E1002", "HTTP 错误",
            string.IsNullOrEmpty(detail) ? $"HTTP {status}" : detail,
            "检查端点地址与模型（Ctrl+K 面板·刷新模型）",
            transient: transient || IsTransientStatus(status)) { HttpStatus = status };

    public static bool IsTransientStatus(int status) =>
        status is 408 or 425 or 429 or 500 or 502 or 503 or 504 or 529;

    public static TuiError ModelLoad(string detail) =>
        new("E2001", "模型加载失败", detail, "检查模型文件是否完整，或重新选择模型");

    public static TuiError Stream(string detail) =>
        new("E3001", "流中断", detail, "Ctrl+Z 重新生成");

    public static TuiError Route(string detail) =>
        new("E4001", "路由失败", detail, "手动锁定模型（/route lock <模型>）");

    public static TuiError Index(string detail) =>
        new("E5001", "索引失效", detail, "执行 /rag index 重建索引");

    public static TuiError Embedding(string detail, bool transient = true) =>
        new("E5002", "嵌入不可用", detail, "检查嵌入端点配置；本次已跳过 RAG", transient: transient);

    public static TuiError SqlRejected(string detail) =>
        new("E6001", "SQL 查询被拒绝", detail, "仅允许只读 SELECT（白名单表与列）", recoverable: false);
}
