namespace Crux.Core;

/// <summary>
/// 面板与边框绘制原语。
/// 所有面板共用同一套边线规则，保证 14 个浮层视觉一致。
/// </summary>
public static class PanelPainter
{
    public static Rect Centered(int screenW, int screenH, int width, int height)
    {
        int w = Math.Min(width, Math.Max(20, screenW - 2));
        int h = Math.Min(height, Math.Max(6, screenH - 2));
        int left = Math.Max(0, (screenW - w) / 2);
        int top = Math.Max(0, (screenH - h) / 2);
        return new Rect(left, top, w, h);
    }

    private static void HLine(Canvas c, int row, int left, int right, char ch, Rgb fg, Rgb bg)
    {
        for (int x = left; x <= right; x++) c.Put(row, x, ch, fg, bg);
    }

    /// <summary>面板底：四边 + 标题 + 右上标题，内部整块铺 PanelBg。</summary>
    public static void DrawBase(Canvas c, Rect r, string title, string titleRight, Theme t, Glyphs g, bool danger = false)
    {
        if (r.Width < 4 || r.Height < 3) return;
        Rgb bg = t["PanelBg"];
        Rgb border = danger ? t["Error"] : t["Border"];
        Rgb titleFg = danger ? t["Error"] : t["Accent"];

        c.FillRect(r.Left, r.Top, r.Width, r.Height, t["Text"], bg);

        for (int x = r.Left; x <= r.Right; x++)
        {
            c.Put(r.Top, x, '─', border, bg);
            c.Put(r.Bottom, x, '─', border, bg);
        }
        for (int y = r.Top; y <= r.Bottom; y++)
        {
            c.Put(y, r.Left, '│', border, bg);
            c.Put(y, r.Right, '│', border, bg);
        }
        string tl = g.Ascii ? "+" : "╭";
        string tr = g.Ascii ? "+" : "╮";
        string bl = g.Ascii ? "+" : "╰";
        string br = g.Ascii ? "+" : "╯";
        c.Put(r.Top, r.Left, tl[0], border, bg);
        c.Put(r.Top, r.Right, tr[0], border, bg);
        c.Put(r.Bottom, r.Left, bl[0], border, bg);
        c.Put(r.Bottom, r.Right, br[0], border, bg);

        // 标题区：╭─ ▌ 标题 ───── 右上 ─╮
        int cursor = r.Left + 1;
        c.Put(r.Top, cursor++, '─', border, bg);
        if (!string.IsNullOrEmpty(title) && r.Width > 10)
        {
            int room = r.Width - 10;
            string shown = TextWidth.Trim(g.VSoft + " " + title, Math.Max(4, room));
            c.Put(r.Top, cursor++, ' ', titleFg, bg);
            c.Text(r.Top, cursor, shown, titleFg, bg, bold: true, maxWidth: Math.Max(4, room));
            cursor += TextWidth.Of(shown);
            c.Put(r.Top, cursor++, ' ', titleFg, bg);
        }

        if (!string.IsNullOrEmpty(titleRight) && r.Width > 26)
        {
            string shownRight = TextWidth.Trim(titleRight, r.Width / 2);
            int tw = TextWidth.Of(shownRight);
            int start = r.Right - tw - 2;
            if (start > cursor + 2)
            {
                c.Put(r.Top, start - 1, ' ', t["Muted"], bg);
                c.Text(r.Top, start, shownRight, t["Muted"], bg, maxWidth: tw + 1);
                c.Put(r.Top, start + tw, ' ', t["Muted"], bg);
            }
        }
    }

    /// <summary>面板内分隔线，用于内容区与底部按键提示之间。</summary>
    public static void Divider(Canvas c, Rect r, int row, Theme t)
    {
        if (row <= r.Top || row >= r.Bottom) return;
        Rgb bg = t["PanelBg"];
        c.Put(row, r.Left, '├', t["Border"], bg);
        HLine(c, row, r.Left + 1, r.Right - 1, '─', t["Border"], bg);
        c.Put(row, r.Right, '┤', t["Border"], bg);
    }

    /// <summary>底部按键提示行，hints 形如 "↑↓ 选择"，用 ` · ` 连接，超宽时整段丢弃而不是截出半个条目。</summary>
    public static void KeyHints(Canvas c, Rect r, int row, IEnumerable<string> hints, Theme t)
    {
        if (row <= r.Top || row >= r.Bottom) return;
        int room = r.Width - 2;
        string text = " ";
        foreach (var h in hints.Where(x => !string.IsNullOrEmpty(x)))
        {
            string next = text == " " ? " " + h : text + " · " + h;
            if (TextWidth.Of(next) > room) break;
            text = next;
        }
        c.Text(row, r.Left + 1, TextWidth.Pad(text, room), t["Muted"], t["PanelBg"], maxWidth: room);
    }

    public static void Bottom(Canvas c, Rect r, Theme t)
    {
        Rgb bg = t["PanelBg"];
        HLine(c, r.Bottom, r.Left + 1, r.Right - 1, '─', t["Border"], bg);
        c.Put(r.Bottom, r.Left, '╰', t["Border"], bg);
        c.Put(r.Bottom, r.Right, '╯', t["Border"], bg);
    }

    /// <summary>选中行：AccentBg 背景 + Accent 指针 + Text 加粗。</summary>
    public static void DrawListRow(Canvas c, Rect r, int row, bool selected, string label, string value, int labelWidth, Theme t, Glyphs g, string suffix = null)
    {
        if (row <= r.Top || row >= r.Bottom) return;
        Rgb bg = selected ? t["AccentBg"] : t["PanelBg"];
        Rgb fg = selected ? t["Text"] : t["TextDim"];

        for (int x = r.Left + 1; x < r.Right; x++) c.Put(row, x, ' ', fg, bg);

        var line = new LineBuilder(r.Width - 2, bg);
        line.Add(" ", fg);
        line.Add(selected ? g.Pointer + " " : "  ", selected ? t["Accent"] : t["Muted"], selected);
        line.Add(TextWidth.Pad(TextWidth.Trim(label, labelWidth), labelWidth), fg, selected);
        if (!string.IsNullOrEmpty(suffix)) line.Add(" " + suffix, selected ? t["Accent"] : t["Muted"]);
        if (!string.IsNullOrEmpty(value))
        {
            int used = line.Used;
            int room = r.Width - 2 - used - 3;
            if (room > 3)
            {
                string v = TextWidth.Trim(value, room);
                line.Pad(r.Width - 2 - used - TextWidth.Of(v) - 1);
                line.Add(v, t["Muted"]);
            }
        }
        line.Close();
        c.DrawRow(row, r.Left + 1, line);
    }
}
