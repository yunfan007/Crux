using System.Text;

namespace Crux.Core;

/// <summary>字符网格单元。Cont=true 表示全宽字符的右半格，序列化时跳过。</summary>
public struct Cell
{
    public char Ch;
    public Rgb Fg;
    public Rgb Bg;
    public bool Bold;
    public bool Cont;
}

/// <summary>
/// 定宽行构造器：先按显示宽度拼装单元格，再一次性输出整行。
/// 所有追加操作以显示宽度为准，超宽自动截断，绝不产生越界行。
/// </summary>
public sealed class LineBuilder
{
    private readonly List<Cell> _cells = new();

    public int Width { get; }
    public int Used { get; private set; }
    public Rgb Bg { get; }

    public LineBuilder(int width, Rgb bg)
    {
        Width = Math.Max(0, width);
        Bg = bg;
    }

    public IReadOnlyList<Cell> Cells => _cells;

    /// <summary>追加文本，超出剩余宽度处截断（全宽字符放不下时整字丢弃）。</summary>
    public LineBuilder Add(string text, Rgb fg, bool bold = false) => Add(text, fg, bold, null);

    /// <summary>追加带独立底色的文本（行内代码高亮用），bg 为 null 时沿用整行底色。</summary>
    public LineBuilder Add(string text, Rgb fg, bool bold, Rgb? bg)
    {
        if (string.IsNullOrEmpty(text) || Width <= 0) return this;
        Rgb cellBg = bg ?? Bg;
        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            int len = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                len = 2;
            }
            int cw = TextWidth.OfCodePoint(cp);
            if (cw == 0)
            {
                // 组合字符并入前一格，避免破坏网格
                if (_cells.Count > 0) _cells[^1] = new Cell { Ch = _cells[^1].Ch, Fg = _cells[^1].Fg, Bg = _cells[^1].Bg, Bold = _cells[^1].Bold };
                i += len - 1;
                continue;
            }
            if (Used + cw > Width) break;
            // 代理对：把高低两个 code unit 分别写入首格与续格，避免拆出孤立高位代理造成乱码。
            _cells.Add(new Cell { Ch = text[i], Fg = fg, Bg = cellBg, Bold = bold });
            Used += 1;
            if (cw == 2)
            {
                char low = len == 2 && i + 1 < text.Length ? text[i + 1] : ' ';
                _cells.Add(new Cell { Ch = low, Fg = fg, Bg = cellBg, Bold = bold, Cont = true });
                Used += 1;
            }
            i += len - 1;
        }
        return this;
    }

    /// <summary>按剩余宽度截断后再追加，返回是否发生了截断。</summary>
    public bool AddFit(string text, Rgb fg, bool bold = false)
    {
        int remain = Width - Used;
        if (remain <= 0) return !string.IsNullOrEmpty(text);
        string trimmed = TextWidth.Trim(text, remain);
        bool cut = trimmed.Length != (text ?? string.Empty).Length;
        Add(trimmed, fg, bold);
        return cut;
    }

    /// <summary>补齐 n 列空白（用于标签列对齐）。</summary>
    public LineBuilder Pad(int count)
    {
        int n = Math.Min(count, Width - Used);
        for (int i = 0; i < n; i++)
        {
            _cells.Add(new Cell { Ch = ' ', Fg = Bg, Bg = Bg });
            Used++;
        }
        return this;
    }

    /// <summary>闭合行：剩余列全部填充为背景色，保证整行覆盖。</summary>
    public LineBuilder Close()
    {
        while (Used < Width)
        {
            _cells.Add(new Cell { Ch = ' ', Fg = Bg, Bg = Bg });
            Used++;
        }
        return this;
    }

    public LineBuilder Fill(Rgb bg)
    {
        for (int i = 0; i < _cells.Count; i++)
        {
            var c = _cells[i];
            c.Bg = bg;
            _cells[i] = c;
        }
        return this;
    }

    public string Out(Painter painter) => CellSerializer.SerializeRow(_cells, painter);
}

/// <summary>
/// 字符网格。所有绘制先写入网格，再一次性序列化为 ANSI 字符串，
/// 使浮层叠加、CJK 对齐与局部刷新都在同一坐标系下完成。
/// </summary>
public sealed class Canvas
{
    public int W { get; private set; }
    public int H { get; private set; }
    private Cell[,] _cells;

    public Canvas(int w, int h, Rgb bg)
    {
        Resize(w, h, bg);
    }

    public void Resize(int w, int h, Rgb bg)
    {
        W = Math.Max(1, w);
        H = Math.Max(1, h);
        _cells = new Cell[H, W];
        Clear(bg);
    }

    public void Clear(Rgb bg)
    {
        var blank = new Cell { Ch = ' ', Fg = bg, Bg = bg };
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                _cells[y, x] = blank;
    }

    public void Put(int row, int col, char ch, Rgb fg, Rgb bg, bool bold = false)
    {
        if (row < 0 || row >= H || col < 0 || col >= W) return;
        _cells[row, col] = new Cell { Ch = ch, Fg = fg, Bg = bg, Bold = bold };
    }

    /// <summary>直接写入文本（内部转 LineBuilder，保证宽度与中文对齐规则一致）。</summary>
    public void Text(int row, int col, string text, Rgb fg, Rgb bg, bool bold = false, int maxWidth = -1)
    {
        if (row < 0 || row >= H || col >= W) return;
        int w = maxWidth > 0 ? Math.Min(maxWidth, W - col) : W - col;
        if (w <= 0) return;
        var line = new LineBuilder(w, bg);
        line.Add(text, fg, bold);
        DrawRow(row, col, line);
    }

    public void FillRect(int left, int top, int width, int height, Rgb fg, Rgb bg)
    {
        for (int y = top; y < top + height; y++)
            for (int x = left; x < left + width; x++)
                Put(y, x, ' ', fg, bg);
    }

    /// <summary>把一行定宽内容叠加到网格指定列，超出网格部分裁掉。</summary>
    public void DrawRow(int row, int col, LineBuilder line)
    {
        if (row < 0 || row >= H) return;
        int x = col;
        foreach (var c in line.Cells)
        {
            if (x >= W) break;
            if (x >= 0) _cells[row, x] = c;
            x++;
        }
    }

    public Cell Get(int row, int col)
    {
        if (row < 0 || row >= H || col < 0 || col >= W) return default;
        return _cells[row, col];
    }

    /// <summary>深拷贝当前网格，用于浮层打开时缓存底图。</summary>
    public Canvas Clone(Rgb bg)
    {
        var copy = new Canvas(W, H, bg);
        copy.CopyFrom(this);
        return copy;
    }

    public void CopyFrom(Canvas other)
    {
        if (other == null) return;
        int h = Math.Min(H, other.H);
        int w = Math.Min(W, other.W);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                _cells[y, x] = other._cells[y, x];
    }

    /// <summary>
    /// 整体压暗（模态浮层打开时用）：按比例把前景色与底色推向黑色，字符本身不变。
    /// factor 取 0.55 表示保留 55% 亮度，等价于在背景帧上叠一层半透明遮罩。
    /// </summary>
    public void Dim(double factor)
    {
        if (factor < 0) factor = 0;
        if (factor > 1) factor = 1;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                var c = _cells[y, x];
                _cells[y, x] = new Cell
                {
                    Ch = c.Ch,
                    Fg = c.Fg.Scale(factor),
                    Bg = c.Bg.Scale(factor),
                    Bold = c.Bold,
                    Cont = c.Cont
                };
            }
        }
    }

    public string[] Serialize(Painter painter)
    {
        var rows = new string[H];
        var buffer = new List<Cell>(W);
        for (int y = 0; y < H; y++)
        {
            buffer.Clear();
            for (int x = 0; x < W; x++) buffer.Add(_cells[y, x]);
            rows[y] = CellSerializer.SerializeRow(buffer, painter);
        }
        return rows;
    }
}

/// <summary>网格行 → ANSI 字符串。按样式游程输出，避免逐字符转义造成的体积膨胀。</summary>
public static class CellSerializer
{
    public static string SerializeRow(IReadOnlyList<Cell> cells, Painter painter)
    {
        var sb = new StringBuilder(cells.Count + 16);
        Rgb curFg = default, curBg = default;
        bool hasStyle = false, curBold = false;

        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            if (c.Cont) continue;
            if (!hasStyle || !c.Fg.Equals(curFg) || !c.Bg.Equals(curBg) || c.Bold != curBold)
            {
                sb.Append(painter.Style(c.Fg, c.Bg, c.Bold));
                curFg = c.Fg;
                curBg = c.Bg;
                curBold = c.Bold;
                hasStyle = true;
            }
            sb.Append(c.Ch == '\0' ? ' ' : c.Ch);
            // 代理对：低位 code unit 存在紧随其后的 Cont 格中，必须紧挨高位一起输出，
            // 否则终端收到孤立高位代理会显示成替换符/乱码。
            if (char.IsHighSurrogate(c.Ch) && i + 1 < cells.Count && cells[i + 1].Cont &&
                char.IsLowSurrogate(cells[i + 1].Ch))
            {
                sb.Append(cells[i + 1].Ch);
            }
        }
        if (painter.Mode != ColorMode.Mono) sb.Append("\u001b[0m");
        return sb.ToString();
    }
}

/// <summary>
/// 颜色输出。真彩模式输出 24 位序列；无色模式不输出任何转义，保证纯文本布局可读。
/// </summary>
public sealed class Painter
{
    private readonly Dictionary<Rgb, string> _fg = new();
    private readonly Dictionary<Rgb, string> _bg = new();
    public ColorMode Mode { get; }
    public Theme Theme { get; private set; }

    public Painter(ColorMode mode, Theme theme)
    {
        Mode = mode;
        Theme = theme;
    }

    public void SetTheme(Theme theme)
    {
        Theme = theme;
        _fg.Clear();
        _bg.Clear();
    }

    public string Fg(Rgb c)
    {
        if (Mode == ColorMode.Mono) return string.Empty;
        if (_fg.TryGetValue(c, out var s)) return s;
        s = $"\u001b[38;2;{c.R};{c.G};{c.B}m";
        _fg[c] = s;
        return s;
    }

    public string Bg(Rgb c)
    {
        if (Mode == ColorMode.Mono) return string.Empty;
        if (_bg.TryGetValue(c, out var s)) return s;
        s = $"\u001b[48;2;{c.R};{c.G};{c.B}m";
        _bg[c] = s;
        return s;
    }

    public string Style(Rgb fg, Rgb bg, bool bold)
    {
        // 无色模式输出纯文本：不产生任何转义，保证无 VT 终端可读
        if (Mode == ColorMode.Mono) return string.Empty;
        return Fg(fg) + Bg(bg) + (bold ? "\u001b[1m" : string.Empty);
    }

    /// <summary>单段文本着色（浮层标题、Toast 等短文本用）。</summary>
    public string Paint(string text, Rgb fg, Rgb bg, bool bold = false)
    {
        if (Mode == ColorMode.Mono) return text;
        return Style(fg, bg, bold) + text + "\u001b[0m";
    }
}
