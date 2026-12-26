using System.Text;
using Crux.Core;
using Crux.Models;
using Crux.Services;
using Crux.Storage;

namespace Crux.App;

/// <summary>
/// 运行时状态。UI 线程是唯一读写方；后台任务只通过队列投递事件。
/// </summary>
public sealed class AppState
{
    public List<Session> Sessions { get; } = new();
    public string CurrentSessionId { get; set; }
    public Session Current { get; set; }

    public int ScrollOffset { get; set; }
    public StringBuilder Input { get; } = new();
    public int Cursor { get; set; }
    public List<string> History { get; } = new();
    public int HistoryIndex { get; set; }

    public bool Generating { get; set; }
    public DateTimeOffset? StreamStart { get; set; }
    public DateTimeOffset StartTime { get; } = DateTimeOffset.Now;
    public int SpinnerIdx { get; set; }
    public int StreamChars { get; set; }
    public double TokensPerSec { get; set; }
    public int LastTtftMs { get; set; }
    public int LastReplyTokens { get; set; }
    public GenerationJob Job { get; set; }

    /// <summary>本会话用量（切换/新建会话时清零）：请求次数、输入与输出 token 估算。</summary>
    public int SessionRequests { get; set; }
    public int SessionInTokens { get; set; }
    public int SessionOutTokens { get; set; }
    public int SessionToolCalls { get; set; }
    /// <summary>进程内累计用量（/stats 展示，范围是本次运行）。</summary>
    public int TotalRequests { get; set; }
    public int TotalInTokens { get; set; }
    public int TotalOutTokens { get; set; }
    public int TotalToolCalls { get; set; }
    /// <summary>本会话是否已提示过「上下文接近上限」，避免每轮重复弹 Toast。</summary>
    public bool ContextWarned { get; set; }

    public void ResetSessionUsage()
    {
        SessionRequests = 0;
        SessionInTokens = 0;
        SessionOutTokens = 0;
        SessionToolCalls = 0;
        ContextWarned = false;
    }

    /// <summary>一次生成结束后记账：优先用端点回报的 usage，拿不到时退回本地估算。</summary>
    public void RecordUsage(GenerationJob job, int inputFallback, int outputFallback, int toolCalls = 0)
    {
        int inTok = job != null && job.PromptTokens > 0 ? job.PromptTokens : inputFallback;
        int outTok = job != null && job.CompletionTokens > 0 ? job.CompletionTokens : outputFallback;
        if (inTok < 0) inTok = 0;
        if (outTok < 0) outTok = 0;
        if (toolCalls < 0) toolCalls = 0;
        SessionRequests++;
        SessionInTokens += inTok;
        SessionOutTokens += outTok;
        SessionToolCalls += toolCalls;
        TotalRequests++;
        TotalInTokens += inTok;
        TotalOutTokens += outTok;
        TotalToolCalls += toolCalls;
    }

    public bool Typewriter { get; set; } = true;
    public int TypewriterCps { get; set; } = 120;
    public bool SilentToolExec { get; set; } = true;
    public bool ShowRightRail { get; set; } = true;
    public bool ShowSidebar { get; set; } = true;
    public bool ShowResponseTime { get; set; } = true;
    public string ThemeName { get; set; } = "midnight";
    public bool BackdropNoDim { get; set; }
    public double SmallThinkThresholdB { get; set; } = 2;
    public bool ToolHintOnSession { get; set; }
    public DateTimeOffset ModelsLastFetch { get; set; } = DateTimeOffset.MinValue;

    public Attachment PendingAttachment { get; set; }
    /// <summary>按会话保存未发送的输入草稿、光标位置与待发附件：切换/新建会话时互不串用，切回自动恢复。</summary>
    public Dictionary<string, string> DraftInputs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> DraftCursors { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Attachment> DraftAttachments { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Toast Toast { get; set; }
    public int ToastSeq { get; set; }
    public bool Quit { get; set; }

    public string Focus { get; set; } = "input";
    public string SidebarGroup { get; set; } = "sessions";
    public int SidebarCursor { get; set; }

    public bool Online { get; set; }
    public int LatencyMs { get; set; }
    public int ContextUsed { get; set; }
    public int ContextLimit { get; set; } = 32768;

    public string InputText => Input.ToString();

    public void SetInput(string text)
    {
        Input.Clear();
        Input.Append(text ?? string.Empty);
        Cursor = Input.Length;
    }

    public void InsertText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Cursor = Math.Clamp(Cursor, 0, Input.Length);
        // 光标若落在代理对中间（历史数据或异常路径），先退回字符边界再插入，避免把已输入的 emoji 拆坏。
        if (Cursor > 0 && Cursor < Input.Length && char.IsHighSurrogate(Input[Cursor - 1]) && char.IsLowSurrogate(Input[Cursor])) Cursor--;
        Input.Insert(Cursor, text);
        Cursor += text.Length;
    }

    public bool Backspace()
    {
        if (Cursor <= 0 || Input.Length == 0) return false;
        string text = Input.ToString();
        Cursor = TextCursor.Snap(text, Cursor);
        int remove = TextCursor.BackspaceLength(text, Cursor);
        if (remove <= 0) return false;
        Input.Remove(Cursor - remove, remove);
        Cursor -= remove;
        return true;
    }

    public bool DeleteForward()
    {
        if (Input.Length == 0) return false;
        string text = Input.ToString();
        Cursor = TextCursor.Snap(text, Cursor);
        if (Cursor >= Input.Length) return false;
        int remove = TextCursor.DeleteLength(text, Cursor);
        if (remove <= 0) return false;
        Input.Remove(Cursor, remove);
        return true;
    }

    public void ClearInput()
    {
        Input.Clear();
        Cursor = 0;
        HistoryIndex = History.Count;
    }

    public void MoveCursor(int delta)
    {
        string text = Input.ToString();
        Cursor = Math.Clamp(Cursor, 0, text.Length);
        int steps = Math.Abs(delta);
        for (int i = 0; i < steps; i++)
            Cursor = delta < 0 ? TextCursor.Left(text, Cursor) : TextCursor.Right(text, Cursor);
    }

    /// <summary>↑ 键：有历史时进入/上翻历史（即使当前已输入草稿也直接唤回最后一条），无历史返回 false 交给界面滚动。</summary>
    public bool HistoryPrevious()
    {
        if (History.Count == 0) return false;
        if (HistoryIndex >= History.Count) HistoryIndex = History.Count - 1;
        else HistoryIndex = Math.Max(0, HistoryIndex - 1);
        SetInput(History[HistoryIndex]);
        return true;
    }

    /// <summary>↓ 键：正在浏览历史时下翻，翻过最后一条回到空输入并返回 true；未在浏览历史时返回 false 交给界面滚动。</summary>
    public bool HistoryNext()
    {
        if (History.Count == 0 || HistoryIndex >= History.Count) return false;
        HistoryIndex = Math.Min(History.Count, HistoryIndex + 1);
        SetInput(HistoryIndex >= History.Count ? string.Empty : History[HistoryIndex]);
        return true;
    }

    public void PushHistory(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || InputHistoryStore.IsSensitiveCommand(text)) return;
        if (History.Count == 0 || History[^1] != text) History.Add(text);
        if (History.Count > 200) History.RemoveAt(0);
        HistoryIndex = History.Count;
    }

    /// <summary>输入区行数：与 PowerShell 版一致，只按换行拆行，不按宽度折行；上限 4 行。</summary>
    public int ComposerRows(int width)
    {
        if (Input.Length == 0) return 1;
        return Math.Clamp(InputText.Replace("\r\n", "\n").Split('\n').Length, 1, 4);
    }

    public string ToastText => Toast != null && DateTimeOffset.Now < Toast.ExpiresAt ? Toast.Text : null;
}
