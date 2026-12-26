using Crux.Core;
using Crux.App;

namespace Crux.Ui;

/// <summary>
/// 主界面共用的小型视觉积木：圆角卡片、渐变规则线、可复用的留白与边框。
/// 这里只放跨界面复用的绘制原语，业务布局仍留在各界面文件。
/// </summary>
public static class UiKit
{
    public static void SoftCard(Canvas canvas, TuiContext ctx, Rect rect, Rgb bg, Rgb border)
    {
        if (rect.Width < 8 || rect.Height < 4) return;
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        char h = g.Ascii ? '-' : '─';
        char v = g.Ascii ? '|' : '│';
        string tl = g.Ascii ? "+" : "╭";
        string tr = g.Ascii ? "+" : "╮";
        string bl = g.Ascii ? "+" : "╰";
        string br = g.Ascii ? "+" : "╯";

        canvas.FillRect(rect.Left, rect.Top, rect.Width, rect.Height, t["Text"], bg);

        int fade = Math.Min(32, Math.Max(8, rect.Width / 4));
        int step = Math.Max(2, fade / 8);
        for (int x = 1; x < rect.Width - 1; x += step)
        {
            double ratio = fade <= 1 ? 1 : Math.Min(1, x / (double)fade);
            Rgb color = Rgb.Mix(t["AccentDeep"], border, ratio);
            canvas.Text(rect.Top, rect.Left + x, new string(h, Math.Min(step, rect.Width - 1 - x)), color, bg);
        }
        for (int x = fade; x < rect.Width - 1; x++)
            canvas.Put(rect.Top, rect.Left + x, h, border, bg);
        for (int x = 1; x < rect.Width - 1; x++)
            canvas.Put(rect.Top + rect.Height - 1, rect.Left + x, h, border, bg);

        canvas.Put(rect.Top, rect.Left, tl[0], t["Accent"], bg);
        canvas.Put(rect.Top, rect.Left + rect.Width - 1, tr[0], border, bg);
        canvas.Put(rect.Top + rect.Height - 1, rect.Left, bl[0], border, bg);
        canvas.Put(rect.Top + rect.Height - 1, rect.Left + rect.Width - 1, br[0], border, bg);

        for (int y = 1; y < rect.Height - 1; y++)
        {
            canvas.Put(rect.Top + y, rect.Left, v, border, bg);
            canvas.Put(rect.Top + y, rect.Left + rect.Width - 1, v, border, bg);
        }
    }

    public static void GradientRule(Canvas canvas, int row, int left, int width, Rgb bg, Rgb from, Rgb to)
    {
        if (width <= 0) return;
        int fade = Math.Min(64, Math.Max(16, width / 3));
        int step = Math.Max(2, fade / 12);
        var line = new LineBuilder(width, bg);
        for (int x = 0; x < fade; x += step)
        {
            double ratio = fade <= 1 ? 1 : x / (double)fade;
            line.Add(new string('─', Math.Min(step, fade - x)), Rgb.Mix(from, to, ratio));
        }
        if (line.Used < width) line.Add(new string('─', width - line.Used), to);
        line.Close();
        canvas.DrawRow(row, left, line);
    }
}
