using Crux.App;
using Crux.Core;
using Crux.Models;

namespace Crux.Ui;

public enum OverlayResult
{
    None,
    Close,
    CloseAndRepaint,
    ExitApp
}

/// <summary>
/// 模态浮层基类。所有浮层共用面板框架：标题 / 右上标题 / 内容 / 按键提示。
/// 浮层只负责自己的内容与按键，底图与 Toast 由宿主统一处理。
/// </summary>
public abstract class Overlay
{
    public Rect Bounds { get; protected set; }
    public virtual bool DimBackdrop => true;
    public virtual bool Danger => false;
    public abstract string Title { get; }
    public virtual string TitleRight => string.Empty;
    public virtual string Hint => "Esc 返回";

    public abstract void Draw(Canvas canvas, TuiContext ctx);

    public abstract OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx);

    public virtual void OnOpen(TuiContext ctx) { }

    /// <summary>绘制统一外壳并返回可用内容区。</summary>
    protected Rect DrawShell(Canvas canvas, TuiContext ctx, string titleRightOverride = null)
    {
        var t = ctx.Theme;
        PanelPainter.DrawBase(canvas, Bounds, Title, titleRightOverride ?? TitleRight, t, ctx.Glyphs, Danger);
        if (Bounds.Height >= 5)
        {
            PanelPainter.Divider(canvas, Bounds, Bounds.Bottom - 2, t);
            PanelPainter.KeyHints(canvas, Bounds, Bounds.Bottom - 1, Hint.Split('·').Select(s => s.Trim()), t);
        }
        return new Rect(Bounds.Left + 1, Bounds.Top + 1, Bounds.Width - 2, Bounds.Height - 2);
    }

    protected void DrawEmpty(Canvas canvas, TuiContext ctx, Rect content, string text)
    {
        int row = content.Top + content.Height / 2;
        string t = TextWidth.Trim(text, content.Width - 2);
        int left = content.Left + Math.Max(1, (content.Width - TextWidth.Of(t)) / 2);
        canvas.Text(row, left, t, ctx.Theme["Muted"], ctx.Theme["PanelBg"]);
    }

    /// <summary>列表选择通用键处理：返回 true 表示已消费。</summary>
    protected static bool HandleListKey(ConsoleKeyInfo key, ref int selected, int count, int pageSize)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                selected = Math.Max(0, selected - 1);
                return true;
            case ConsoleKey.DownArrow:
                selected = Math.Min(Math.Max(0, count - 1), selected + 1);
                return true;
            case ConsoleKey.PageUp:
                selected = Math.Max(0, selected - Math.Max(1, pageSize));
                return true;
            case ConsoleKey.PageDown:
                selected = Math.Min(Math.Max(0, count - 1), selected + Math.Max(1, pageSize));
                return true;
            case ConsoleKey.Home:
                selected = 0;
                return true;
            case ConsoleKey.End:
                selected = Math.Max(0, count - 1);
                return true;
        }
        return false;
    }
}

/// <summary>
/// 浮层栈。多个浮层可叠加（如设置中心 → 输入框），按键只投递给栈顶。
/// </summary>
public sealed class OverlayHost
{
    private readonly List<Overlay> _stack = new();

    public bool HasOverlay => _stack.Count > 0;
    public Overlay Top => _stack.Count == 0 ? null : _stack[^1];
    public int Count => _stack.Count;

    public void Open(Overlay overlay, TuiContext ctx)
    {
        if (overlay == null) return;
        overlay.OnOpen(ctx);
        _stack.Add(overlay);
    }

    public void CloseTop()
    {
        if (_stack.Count > 0) _stack.RemoveAt(_stack.Count - 1);
    }

    public void CloseAll() => _stack.Clear();

    public void Draw(Canvas canvas, TuiContext ctx)
    {
        foreach (var o in _stack) o.Draw(canvas, ctx);
    }

    /// <summary>返回 true 表示需要整帧重绘（浮层开合或内容区变化）。</summary>
    public bool Dispatch(ConsoleKeyInfo key, TuiContext ctx, out bool exitApp)
    {
        exitApp = false;
        var top = Top;
        if (top == null) return false;
        int depthBefore = _stack.Count;
        // Ctrl+C 统一等同 Escape（取消/关闭）。转成 Escape 交给浮层自己处理，
        // 这样确认框的回调、输入框的状态清理等都照常执行；仅当浮层忽略 Escape 时强制关闭。
        bool ctrlC = key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0;
        ConsoleKeyInfo effective = ctrlC
            ? new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)
            : key;
        var result = top.HandleKey(effective, ctx);
        if (ctrlC && result == OverlayResult.None) result = OverlayResult.Close;
        // 若 HandleKey 的回调压入了新浮层（如“选模板→弹确认框”），此时绝不能 CloseTop()，
        // 否则关掉的是刚压入的确认框，其回调永不触发。栈变深时保留整个栈。
        if (_stack.Count > depthBefore && result != OverlayResult.ExitApp) return true;
        switch (result)
        {
            case OverlayResult.Close:
                CloseTop();
                return true;
            case OverlayResult.CloseAndRepaint:
                CloseTop();
                return true;
            case OverlayResult.ExitApp:
                exitApp = true;
                return true;
            default:
                return false;
        }
    }
}
