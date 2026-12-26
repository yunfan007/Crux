using System.Collections.Concurrent;
using System.Text;
using Crux.Models;

namespace Crux.Services;

public abstract record JobEvent;
public sealed record JobStatus(string Text) : JobEvent;
public sealed record JobReasoning(string Text) : JobEvent;
public sealed record JobToolResult(string Name, bool Ok, string Text) : JobEvent;
public sealed record JobAppendMessage(Message Message) : JobEvent;
public sealed record JobFinal(string Text, string Reasoning, bool GroundWarning, string RouteDecisionId, bool Error, bool Interrupted) : JobEvent;
public sealed record JobError(TuiError Error) : JobEvent;
public sealed record JobToast(string Text, ToastKind Kind) : JobEvent;
public sealed record JobCompleted(int PromptTokens, int CompletionTokens, int TtftMs, int ReplyTokens) : JobEvent;

/// <summary>
/// 一次生成任务。后台线程只写 Text 与 Events，UI 线程按帧消费，
/// 保证“生成中仍可输入”且会话 JSON 的写入始终发生在 UI 线程。
/// </summary>
public sealed class GenerationJob
{
    public CancellationTokenSource Cts { get; } = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private readonly object _gate = new();
    public ConcurrentQueue<JobEvent> Events { get; } = new();

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? FirstTokenAt { get; set; }
    public bool Finished { get; set; }
    public bool Cancelled { get; set; }

    /// <summary>UI 已回显的字符数（打字机游标）。</summary>
    public int Revealed { get; set; }

    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public string RouteDecisionId { get; set; }

    /// <summary>发起任务时的会话快照。UI 消费事件时按此 id 校验，防止生成中切会话导致消息串台。</summary>
    public string SessionId { get; set; }

    /// <summary>UI 在启动前写入的用户消息与草稿助手消息，后台只读。</summary>
    public Message UserMessage { get; set; }
    public Message Draft { get; set; }

    public void AppendReasoning(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate) _reasoning.Append(text);
    }

    public string Reasoning
    {
        get { lock (_gate) return _reasoning.ToString(); }
    }

    /// <summary>用快照替换已收思考内容：候选模型流到一半失败回退时回滚该候选的残缺推理。</summary>
    public void SetReasoning(string text)
    {
        lock (_gate)
        {
            _reasoning.Clear();
            _reasoning.Append(text ?? string.Empty);
        }
    }

    public void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_gate) _text.Append(text);
        FirstTokenAt ??= DateTimeOffset.Now;
    }

    public string Text
    {
        get { lock (_gate) return _text.ToString(); }
    }

    public int Length
    {
        get { lock (_gate) return _text.Length; }
    }

    /// <summary>用剥离工具标签后的文本替换已收内容，常用于工具轮结束时清理协议片段。</summary>
    public void SetText(string text)
    {
        lock (_gate)
        {
            _text.Clear();
            _text.Append(text ?? string.Empty);
        }
    }

    public void Emit(JobEvent e) => Events.Enqueue(e);

    public void Cancel()
    {
        Cancelled = true;
        try { Cts.Cancel(); } catch { /* 已释放 */ }
    }
}

/// <summary>
/// 确认桥：后台线程请求危险操作确认，UI 线程弹确认框并回填结果。
/// 取消（Esc/Ctrl+C）时返回 false，工具按“用户拒绝”处理。
/// </summary>
public interface IConfirmBroker
{
    Task<bool> AskAsync(string title, IReadOnlyList<string> lines, bool danger, CancellationToken ct);
}

/// <summary>
/// 工具许可桥：后台线程发起，UI 线程弹 TUI 内部审批浮层（不写进聊天流），回填三态结果。
/// </summary>
public interface IToolApprovalBroker
{
    Task<Tools.ToolDecision> AskToolAsync(Tools.ToolApprovalRequest request, CancellationToken ct);
}
