using System.Text;
using Crux.Api;
using Crux.Models;
using Crux.Storage;

namespace Crux.Debug;

/// <summary>
/// 调试模式的会话状态：授权来源、运行占用、最近一次结果与审计写入。
/// 只有启动参数写对内部格式才会创建；正常启动时 TuiContext.Debug 为 null，
/// 所有调试入口也随之不存在。
/// </summary>
public sealed class DebugSession
{
    private readonly PathService _paths;
    private readonly LogService _log;
    private readonly object _gate = new();
    private CancellationTokenSource _running;

    public DebugGrant Grant { get; }
    public DebugRunSummary LastRun { get; private set; }
    public string LastStatus { get; private set; } = "尚未运行";

    public DebugSession(DebugGrant grant, PathService paths, LogService log)
    {
        Grant = grant;
        _paths = paths;
        _log = log;
    }

    /// <summary>请求轨迹是否正在录制。开启时 ChatClient.Trace 指向本会话的落盘器。</summary>
    public bool TraceEnabled { get; private set; }
    public string TracePath { get; private set; }

    public string Operator => Grant.Operator;
    public string OperatorLabel => Grant.OperatorLabel;
    public string SourcePath => Grant.SourcePath;
    public DateTimeOffset StartedAt => Grant.AcceptedAt;
    public bool Busy => _running != null;

    /// <summary>用例统计：启动与每次运行后刷新，侧栏与工作台直接读，避免逐帧解析文件。</summary>
    public int CaseFiles { get; private set; }
    public int CaseCount { get; private set; }

    public void RefreshCaseStats(PathService paths)
    {
        int files = 0, cases = 0;
        foreach (string file in DebugCaseFile.Discover(paths.DebugCasesDir))
        {
            files++;
            try { cases += DebugCaseFile.Load(file).Cases.Count; }
            catch (TuiError) { /* 解析失败的用例不计入，工作台里会单独标出 */ }
        }
        CaseFiles = files;
        CaseCount = cases;
    }

    /// <summary>开始一次运行；已有运行在进行时返回 false，避免两批任务互相覆盖结果。</summary>
    public bool TryBegin(string action, out CancellationToken token, out string reason)
    {
        lock (_gate)
        {
            if (_running != null)
            {
                token = default;
                reason = "已有调试任务在运行，先等它结束或执行 /t stop 取消";
                return false;
            }
            _running = new CancellationTokenSource();
            token = _running.Token;
            reason = null;
            LastStatus = action;
            Audit("开始", action);
            return true;
        }
    }

    public void EndRun(DebugRunSummary summary)
    {
        lock (_gate)
        {
            _running?.Dispose();
            _running = null;
            LastRun = summary;
            LastStatus = summary == null
                ? "已结束"
                : $"{summary.Passed}/{summary.Total} 通过 · {summary.RunId}";
            if (summary != null)
            {
                Audit("结束", $"{summary.RunId} {summary.Passed}/{summary.Total} 通过，耗时 {summary.Duration.TotalSeconds:0.0}s");
                RefreshCaseStats(_paths);
            }
        }
    }

    public void EndRun()
    {
        lock (_gate)
        {
            _running?.Dispose();
            _running = null;
        }
    }

    /// <summary>进度回写：只更新一行状态文本，不触碰界面对象，供后台线程安全调用。</summary>
    public void ReportProgress(DebugProgress progress)
    {
        if (progress?.Last == null) return;
        string status = $"{progress.Done}/{progress.Total} · {progress.Last.CaseId} {(progress.Last.Ok ? "通过" : "失败")}";
        lock (_gate) LastStatus = status;   // 与 TryBegin/EndRun/Cancel 共用同一把锁，避免和开始/结束状态交错覆盖
    }

    public bool Cancel()
    {
        lock (_gate)
        {
            if (_running == null) return false;
            _running.Cancel();
            Audit("取消", LastStatus);
            return true;
        }
    }

    /// <summary>
    /// 打开请求轨迹：每次请求记录模型、消息条数、状态码、首帧与结束原因，
    /// 不记密钥、不记正文。一个进程内一轮录制写一个文件。
    /// </summary>
    public string EnableTrace(ChatClient chat)
    {
        lock (_gate)
        {
            if (TraceEnabled && !string.IsNullOrEmpty(TracePath)) return TracePath;
            Directory.CreateDirectory(_paths.DebugTraceDir);
            TracePath = NextTracePath(_paths.DebugTraceDir, DateTimeOffset.Now);
            File.AppendAllText(TracePath,
                $"# Crux 调试轨迹 {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} · 操作员 {OperatorLabel}{Environment.NewLine}" +
                $"# 只记请求结构与状态，不含密钥与消息正文{Environment.NewLine}",
                new UTF8Encoding(false));
            TraceEnabled = true;
            chat.Trace = line =>
            {
                try
                {
                    lock (_gate)
                    {
                        File.AppendAllText(TracePath, $"{DateTimeOffset.Now:HH:mm:ss.fff} {line}{Environment.NewLine}", new UTF8Encoding(false));
                    }
                }
                catch (Exception ex)
                {
                    _log.Error(ex, "调试轨迹写入失败");
                }
            };
            Audit("轨迹", "打开 " + TracePath);
            return TracePath;
        }
    }

    public void DisableTrace(ChatClient chat)
    {
        lock (_gate)
        {
            if (!TraceEnabled) return;
            TraceEnabled = false;
            if (chat != null) chat.Trace = null;
            Audit("轨迹", "关闭 " + (TracePath ?? "—"));
        }
    }

    /// <summary>
    /// 轨迹文件名带毫秒，并在同毫秒重复打开时追加序号：同一秒内关掉再开不会把两段录制
    /// 追加进同一文件（旧实现秒级命名会导致文件头出现两次）。
    /// </summary>
    public static string NextTracePath(string traceDir, DateTimeOffset now)
    {
        string stamp = now.ToString("yyyyMMdd-HHmmss-fff");
        string path = Path.Combine(traceDir, $"trace-{stamp}.log");
        for (int n = 2; File.Exists(path); n++)
            path = Path.Combine(traceDir, $"trace-{stamp}-{n}.log");
        return path;
    }

    /// <summary>审计日志：一行一次操作，追加写入，永不覆盖。写失败只记主日志，不影响功能。</summary>
    public void Audit(string action, string detail)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} | {OperatorLabel} | {action} | {detail}";
        try
        {
            Directory.CreateDirectory(_paths.DebugRoot);
            lock (_gate)
            {
                File.AppendAllText(_paths.DebugAuditPath, line + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "调试审计写入失败");
        }
        _log.Info("调试 " + action + "：" + detail);
    }

    /// <summary>状态阅读器里的调试信息块。只显示授权文件路径，不回显内容。</summary>
    public List<string> StatusLines()
    {
        return new List<string>
        {
            "  模式      内部调试（默认不对外暴露）",
            $"  操作员    {OperatorLabel}",
            $"  本次进入  {StartedAt:yyyy-MM-dd HH:mm}",
            $"  审计日志  {_paths.DebugAuditPath}",
            $"  用例目录  {_paths.DebugCasesDir}",
            $"  结果目录  {_paths.DebugRunsDir}",
            $"  当前状态  {LastStatus}",
            "  授权文件  " + Grant.SourcePath
        };
    }
}
