namespace Crux.Core;

/// <summary>
/// 主题 = “色名 → RGB”字典。只做真彩输出，不再维护 16 色降级槽位。
/// 色名清单固定 24 项，任何绘制代码只允许通过色名取色，禁止内联 RGB。
/// </summary>
public sealed class Theme
{
    /// <summary>24 个色名，顺序即序列化与调试输出顺序。</summary>
    public static readonly string[] TokenNames =
    {
        "AppBg", "Surface", "SurfaceAlt", "PanelBg", "PanelAlt", "CodeBg", "Border", "BorderSoft",
        "Shadow", "Accent", "AccentDeep", "AccentBg", "Text", "TextDim", "Muted", "Faint",
        "Success", "Warning", "Error", "Info", "Gold", "UserFg", "AiFg", "Mono"
    };

    private readonly Dictionary<string, Rgb> _colors;

    public string Key { get; }
    public string Label { get; }
    public string Description { get; }

    public Theme(string key, string label, string description, Dictionary<string, Rgb> colors)
    {
        Key = key;
        Label = label;
        Description = description;
        _colors = colors;
    }

    /// <summary>按色名取 RGB，未知名回退 Text，保证绘制永不因缺色抛异常。</summary>
    public Rgb this[string token]
    {
        get
        {
            if (token != null && _colors.TryGetValue(token, out var c)) return c;
            return _colors.TryGetValue("Text", out var t) ? t : Rgb.Of(220, 220, 220);
        }
    }

    public bool Has(string token) => token != null && _colors.ContainsKey(token);

    public IReadOnlyDictionary<string, Rgb> Colors => _colors;

    public static Rgb Mix(Rgb a, Rgb b, double ratio) => Rgb.Mix(a, b, ratio);
}

/// <summary>5 套内置主题 + 别名映射 + 未知主题回退。</summary>
public static class ThemeCatalog
{
    public static readonly string[] Order = { "midnight", "slate", "ocean", "cyberpunk", "retro" };

    private static readonly Dictionary<string, Theme> Themes = Build();

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["default"] = "midnight",
        ["dark"] = "midnight",
        ["graphite"] = "slate",
        ["teal"] = "ocean",
        ["cyber"] = "cyberpunk",
        ["neon"] = "cyberpunk",
        ["ibm"] = "retro",
        ["dos"] = "retro",
        ["cga"] = "retro"
    };

    /// <summary>解析主题名：支持别名与大小写，未知名回退 midnight。</summary>
    public static Theme Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Themes["midnight"];
        string key = name.Trim();
        if (Aliases.TryGetValue(key, out var mapped)) key = mapped;
        return Themes.TryGetValue(key.ToLowerInvariant(), out var t) ? t : Themes["midnight"];
    }

    public static Theme Get(string key) => Resolve(key);

    public static IEnumerable<Theme> All => Order.Select(k => Themes[k]);

    private static Dictionary<string, Theme> Build()
    {
        var map = new Dictionary<string, Theme>(StringComparer.OrdinalIgnoreCase);

        map["midnight"] = new Theme("midnight", "深夜蓝", "默认深色工作台", new Dictionary<string, Rgb>
        {
            ["AppBg"] = Rgb.Of(13, 17, 26),
            ["Surface"] = Rgb.Of(20, 27, 40),
            ["SurfaceAlt"] = Rgb.Of(28, 37, 53),
            ["PanelBg"] = Rgb.Of(23, 31, 46),
            ["PanelAlt"] = Rgb.Of(33, 43, 61),
            ["CodeBg"] = Rgb.Of(31, 41, 57),
            ["Border"] = Rgb.Of(56, 70, 94),
            ["BorderSoft"] = Rgb.Of(39, 49, 67),
            ["Shadow"] = Rgb.Of(6, 8, 12),
            ["Accent"] = Rgb.Of(116, 178, 252),
            ["AccentDeep"] = Rgb.Of(78, 128, 196),
            ["AccentBg"] = Rgb.Of(32, 55, 94),
            ["Text"] = Rgb.Of(232, 238, 248),
            ["TextDim"] = Rgb.Of(168, 182, 204),
            ["Muted"] = Rgb.Of(116, 132, 156),
            ["Faint"] = Rgb.Of(78, 92, 112),
            ["Success"] = Rgb.Of(126, 216, 164),
            ["Warning"] = Rgb.Of(240, 200, 128),
            ["Error"] = Rgb.Of(244, 134, 138),
            ["Info"] = Rgb.Of(134, 202, 242),
            ["Gold"] = Rgb.Of(228, 192, 122),
            ["UserFg"] = Rgb.Of(150, 196, 252),
            ["AiFg"] = Rgb.Of(140, 224, 188),
            ["Mono"] = Rgb.Of(232, 238, 248)
        });

        map["slate"] = new Theme("slate", "石墨灰", "中性低饱和，长时间阅读", new Dictionary<string, Rgb>
        {
            ["AppBg"] = Rgb.Of(22, 22, 24),
            ["Surface"] = Rgb.Of(30, 30, 33),
            ["SurfaceAlt"] = Rgb.Of(40, 40, 44),
            ["PanelBg"] = Rgb.Of(34, 34, 38),
            ["PanelAlt"] = Rgb.Of(45, 45, 50),
            ["CodeBg"] = Rgb.Of(44, 44, 49),
            ["Border"] = Rgb.Of(78, 78, 84),
            ["BorderSoft"] = Rgb.Of(56, 56, 62),
            ["Shadow"] = Rgb.Of(10, 10, 12),
            ["Accent"] = Rgb.Of(226, 226, 232),
            ["AccentDeep"] = Rgb.Of(150, 150, 158),
            ["AccentBg"] = Rgb.Of(54, 54, 60),
            ["Text"] = Rgb.Of(236, 236, 240),
            ["TextDim"] = Rgb.Of(190, 190, 198),
            ["Muted"] = Rgb.Of(146, 146, 154),
            ["Faint"] = Rgb.Of(108, 108, 116),
            ["Success"] = Rgb.Of(176, 206, 176),
            ["Warning"] = Rgb.Of(222, 198, 148),
            ["Error"] = Rgb.Of(226, 148, 148),
            ["Info"] = Rgb.Of(176, 196, 222),
            ["Gold"] = Rgb.Of(210, 192, 150),
            ["UserFg"] = Rgb.Of(214, 214, 222),
            ["AiFg"] = Rgb.Of(196, 208, 196),
            ["Mono"] = Rgb.Of(236, 236, 240)
        });

        map["ocean"] = new Theme("ocean", "深海青", "冷色松石调", new Dictionary<string, Rgb>
        {
            ["AppBg"] = Rgb.Of(8, 20, 24),
            ["Surface"] = Rgb.Of(12, 28, 33),
            ["SurfaceAlt"] = Rgb.Of(16, 38, 44),
            ["PanelBg"] = Rgb.Of(14, 32, 38),
            ["PanelAlt"] = Rgb.Of(21, 46, 53),
            ["CodeBg"] = Rgb.Of(18, 42, 48),
            ["Border"] = Rgb.Of(38, 74, 82),
            ["BorderSoft"] = Rgb.Of(26, 56, 63),
            ["Shadow"] = Rgb.Of(4, 12, 14),
            ["Accent"] = Rgb.Of(96, 214, 214),
            ["AccentDeep"] = Rgb.Of(56, 140, 142),
            ["AccentBg"] = Rgb.Of(18, 62, 66),
            // ocean 主题只定义了强调色，正文与语义色沿用同一套灰阶兜底值，保证对比度够用。
            ["Text"] = Rgb.Of(224, 236, 236),
            ["TextDim"] = Rgb.Of(160, 186, 186),
            ["Muted"] = Rgb.Of(108, 132, 132),
            ["Faint"] = Rgb.Of(72, 94, 96),
            ["Success"] = Rgb.Of(170, 212, 192),
            ["Warning"] = Rgb.Of(224, 200, 150),
            ["Error"] = Rgb.Of(230, 150, 150),
            ["Info"] = Rgb.Of(128, 200, 220),
            ["Gold"] = Rgb.Of(212, 196, 152),
            ["UserFg"] = Rgb.Of(136, 214, 214),
            ["AiFg"] = Rgb.Of(158, 216, 192),
            ["Mono"] = Rgb.Of(224, 236, 236)
        });

        map["cyberpunk"] = new Theme("cyberpunk", "赛博朋克", "霓虹品红×青，暗紫高对比", new Dictionary<string, Rgb>
        {
            ["AppBg"] = Rgb.Of(10, 5, 20),
            ["Surface"] = Rgb.Of(20, 10, 35),
            ["SurfaceAlt"] = Rgb.Of(30, 16, 48),
            ["PanelBg"] = Rgb.Of(24, 12, 40),
            ["PanelAlt"] = Rgb.Of(36, 20, 58),
            ["CodeBg"] = Rgb.Of(30, 18, 46),
            ["Border"] = Rgb.Of(150, 60, 200),
            ["BorderSoft"] = Rgb.Of(90, 40, 120),
            ["Shadow"] = Rgb.Of(4, 2, 10),
            ["Accent"] = Rgb.Of(255, 0, 200),
            ["AccentDeep"] = Rgb.Of(150, 0, 120),
            ["AccentBg"] = Rgb.Of(50, 10, 55),
            ["Text"] = Rgb.Of(230, 240, 255),
            ["TextDim"] = Rgb.Of(160, 170, 220),
            ["Muted"] = Rgb.Of(110, 120, 170),
            ["Faint"] = Rgb.Of(70, 80, 120),
            ["Success"] = Rgb.Of(0, 255, 200),
            ["Warning"] = Rgb.Of(255, 180, 0),
            ["Error"] = Rgb.Of(255, 60, 90),
            ["Info"] = Rgb.Of(0, 200, 255),
            ["Gold"] = Rgb.Of(255, 210, 0),
            ["UserFg"] = Rgb.Of(0, 220, 255),
            ["AiFg"] = Rgb.Of(0, 255, 190),
            ["Mono"] = Rgb.Of(230, 240, 255)
        });

        map["retro"] = new Theme("retro", "复古·IBM", "经典 DOS/CGA 深蓝底白字", new Dictionary<string, Rgb>
        {
            ["AppBg"] = Rgb.Of(0, 0, 96),
            ["Surface"] = Rgb.Of(0, 20, 112),
            ["SurfaceAlt"] = Rgb.Of(0, 34, 130),
            ["PanelBg"] = Rgb.Of(0, 18, 0),
            ["PanelAlt"] = Rgb.Of(0, 30, 0),
            ["CodeBg"] = Rgb.Of(0, 14, 0),
            ["Border"] = Rgb.Of(0, 150, 0),
            ["BorderSoft"] = Rgb.Of(0, 75, 0),
            ["Shadow"] = Rgb.Of(0, 4, 0),
            ["Accent"] = Rgb.Of(0, 255, 0),
            ["AccentDeep"] = Rgb.Of(0, 160, 0),
            ["AccentBg"] = Rgb.Of(0, 42, 0),
            ["Text"] = Rgb.Of(130, 255, 130),
            ["TextDim"] = Rgb.Of(70, 190, 70),
            ["Muted"] = Rgb.Of(44, 125, 44),
            ["Faint"] = Rgb.Of(28, 72, 28),
            ["Success"] = Rgb.Of(0, 255, 0),
            ["Warning"] = Rgb.Of(210, 255, 0),
            ["Error"] = Rgb.Of(255, 90, 90),
            ["Info"] = Rgb.Of(0, 220, 150),
            ["Gold"] = Rgb.Of(190, 255, 0),
            ["UserFg"] = Rgb.Of(0, 255, 0),
            ["AiFg"] = Rgb.Of(150, 255, 150),
            ["Mono"] = Rgb.Of(130, 255, 130)
        });

        return map;
    }
}
