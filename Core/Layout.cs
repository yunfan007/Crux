namespace Crux.Core;

/// <summary>屏幕矩形，坐标含左上角，Right/Bottom 为闭区间。</summary>
public readonly struct Rect
{
    public readonly int Left;
    public readonly int Top;
    public readonly int Width;
    public readonly int Height;

    public Rect(int left, int top, int width, int height)
    {
        Left = left;
        Top = top;
        Width = Math.Max(0, width);
        Height = Math.Max(0, height);
    }

    public int Right => Left + Width - 1;
    public int Bottom => Top + Height - 1;
    public int CenterX => Left + Width / 2;

    public Rect Inner(int padX = 1, int padY = 0) =>
        new(Left + padX, Top + padY, Math.Max(0, Width - padX * 2), Math.Max(0, Height - padY * 2));

    public override string ToString() => $"({Left},{Top} {Width}x{Height})";
}

/// <summary>
/// 主界面布局计算。高度公式集中在此，任何绘制代码不得自行推导行号。
/// </summary>
public sealed class Layout
{
    public int ScreenW { get; private set; }
    public int ScreenH { get; private set; }
    public int TopBorderRow { get; private set; }
    public int TitleRow { get; private set; }
    public int DividerRow { get; private set; }
    public int BodyTop { get; private set; }
    public int BodyH { get; private set; }
    public int SidebarW { get; private set; }
    public int RightRailW { get; private set; }
    public int ChatLeft { get; private set; }
    public int ChatRight { get; private set; }
    public int ComposerTop { get; private set; }
    public int ComposerInputTop { get; private set; }
    public int ComposerBottom { get; private set; }
    public int ComposerRows { get; private set; }
    public int HintRow { get; private set; }
    public int StatusRow { get; private set; }
    public int BottomRow { get; private set; }
    public int SepAfterBody { get; private set; }
    public int SepAfterComposer { get; private set; }
    public int SepBeforeStatus { get; private set; }
    public bool Minimal { get; private set; }

    public int ChatWidth => ChatRight - ChatLeft + 1;
    public int SidebarLeft => 0;
    public int RailLeft => ScreenW - RightRailW;

    /// <summary>
    /// 主界面布局与 PowerShell 版保持同一套骨架：顶栏 0、分隔线 1、正文 2 起，
    /// 输入区按逻辑行数贴底，提示行/状态行固定最后两行；没有外框，避免多出一圈边线。
    /// </summary>
    public static Layout Compute(int width, int height, bool showSidebar, bool showRail, int composerRows)
    {
        var l = new Layout
        {
            ScreenW = Math.Max(40, width),
            ScreenH = Math.Max(8, height)
        };
        int w = l.ScreenW;
        int h = l.ScreenH;

        // PowerShell 版：宽度 ≥96 才固定侧栏，宽度 ≥118 才显示右栏，并给对话区留 44 列。
        l.SidebarW = showSidebar && w >= 96 ? Math.Min(30, w / 3) : 0;
        l.RightRailW = showRail && w >= 118 ? Math.Max(20, Math.Min(26, w / 5)) : 0;
        if (l.RightRailW > 0 && (w - l.SidebarW - l.RightRailW) < 44)
            l.RightRailW = Math.Max(0, w - l.SidebarW - 44);
        l.Minimal = w < 80;

        int composer = Math.Clamp(composerRows, 1, 4);
        // 矮窗口下必须给提示行/状态行留出固定两行，否则输入区会盖住它们。
        composer = Math.Min(composer, Math.Max(1, h - 7));
        l.ComposerRows = composer;
        l.TopBorderRow = 0;
        l.TitleRow = 0;
        l.DividerRow = 1;
        l.BodyTop = 2;
        l.ComposerTop = Math.Max(l.BodyTop + 1, h - 4 - composer);
        l.BodyH = Math.Max(1, l.ComposerTop - l.BodyTop);
        l.ComposerInputTop = l.ComposerTop + 1;
        l.ComposerBottom = l.ComposerTop + 1 + composer;
        l.HintRow = Math.Max(0, h - 2);
        l.StatusRow = Math.Max(0, h - 1);
        l.BottomRow = l.StatusRow;

        // 兼容旧字段：不再绘制外框/分隔线，但保留位置给浮层和滚动定位使用。
        l.SepAfterBody = l.ComposerTop;
        l.SepAfterComposer = l.ComposerBottom;
        l.SepBeforeStatus = l.HintRow;

        l.ChatLeft = l.SidebarW;
        l.ChatRight = Math.Max(l.ChatLeft, w - 1 - l.RightRailW);
        return l;
    }

    public Rect BodyRect => new(0, BodyTop, ScreenW, BodyH);
    public Rect ChatRect => new(ChatLeft, BodyTop, Math.Max(1, ChatWidth - 1), BodyH);
    public Rect SidebarRect => new(0, BodyTop, SidebarW, BodyH);
    public Rect RailRect => new(RailLeft, BodyTop, RightRailW, BodyH);
    public Rect ComposerRect => new(0, ComposerTop, ScreenW, ComposerRows + 2);
}

/// <summary>列表滚动窗口。</summary>
public readonly struct ListWindow
{
    public readonly int Start;
    public readonly int Visible;

    public ListWindow(int start, int visible)
    {
        Start = start;
        Visible = visible;
    }

    /// <summary>让 selected 落在窗口内，并把窗口限制在 [0, count-visible]。</summary>
    public static ListWindow Compute(int selected, int count, int visible)
    {
        if (visible <= 0) return new ListWindow(0, 0);
        if (count <= 0) return new ListWindow(0, 0);
        int v = Math.Min(visible, count);
        int maxStart = Math.Max(0, count - v);
        int sel = Math.Clamp(selected, 0, count - 1);
        int start = sel - v / 2;
        if (start < 0) start = 0;
        if (start > maxStart) start = maxStart;
        return new ListWindow(start, v);
    }
}
