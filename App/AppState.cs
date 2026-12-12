using System.Text;
using Crux.Models;
using Crux.Services;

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
        Input.Insert(Cursor, text);
        Cursor += text.Length;
    }

    public bool Backspace()
    {
        if (Cursor <= 0 || Input.Length == 0) return false;
        int remove = 1;
        if (Cursor >= 2 && char.IsLowSurrogate(Input[Cursor - 1]) && char.IsHighSurrogate(Input[Cursor - 2])) remove = 2;
        Input.Remove(Cursor - remove, remove);
        Cursor -= remove;
        return true;
    }

    public bool DeleteForward()
    {
        if (Cursor >= Input.Length) return false;
        int remove = 1;
        if (Cursor + 1 < Input.Length && char.IsHighSurrogate(Input[Cursor]) && char.IsLowSurrogate(Input[Cursor + 1])) remove = 2;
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
        Cursor = Math.Clamp(Cursor + delta, 0, Input.Length);
    }

    public void PushHistory(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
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
