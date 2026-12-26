namespace Crux.Core;

/// <summary>
/// 字形表。两套实例：Unicode 与无 VT 时的 ASCII 等价降级。
/// 全部字符为单宽 BMP，保证中日文环境网格不歪。
/// </summary>
public sealed class Glyphs
{
    public string Brand, VBorder, VSoft, VThin, DotOn, DotOff, StarOn, StarOff, Sep, Pointer,
        ArrowUp, ArrowDown, ArrowLeft, ArrowRight, Check, Cross, Bang, Bullet, ArrowRightSmall,
        BlockFull, BlockMid, BlockLight, Ellipsis, Cursor, Bar, Enter, Warn, Circle;

    public bool Ascii { get; private set; }

    private Glyphs(bool ascii) { Ascii = ascii; }

    public static readonly Glyphs Unicode = new(false)
    {
        Brand = "◆",
        VBorder = "│",
        VSoft = "▌",
        VThin = "▏",
        DotOn = "●",
        DotOff = "○",
        StarOn = "★",
        StarOff = "☆",
        Sep = "·",
        Pointer = "›",
        ArrowUp = "↑",
        ArrowDown = "↓",
        ArrowLeft = "‹",
        ArrowRight = "›",
        Check = "✓",
        Cross = "✗",
        Bang = "!",
        Bullet = "•",
        ArrowRightSmall = "→",
        BlockFull = "█",
        BlockMid = "▓",
        BlockLight = "░",
        Ellipsis = "…",
        Cursor = "▊",
        Bar = "▏",
        Enter = "⏎",
        Warn = "⚠",
        Circle = "◆"
    };

    /// <summary>无 VT 终端降级字形，边框与指数符号全部 ASCII 化。</summary>
    public static readonly Glyphs AsciiSet = new(true)
    {
        Brand = "*",
        VBorder = "|",
        VSoft = "|",
        VThin = "|",
        DotOn = "o",
        DotOff = "o",
        StarOn = "*",
        StarOff = "-",
        Sep = ".",
        Pointer = ">",
        ArrowUp = "^",
        ArrowDown = "v",
        ArrowLeft = "<",
        ArrowRight = ">",
        Check = "x",
        Cross = "X",
        Bang = "!",
        Bullet = "-",
        ArrowRightSmall = ">",
        BlockFull = "#",
        BlockMid = "=",
        BlockLight = ".",
        Ellipsis = "...",
        Cursor = "|",
        Bar = "|",
        Enter = "\\n",
        Warn = "!",
        Circle = "*"
    };

    public static Glyphs For(bool ascii) => ascii ? AsciiSet : Unicode;
}
