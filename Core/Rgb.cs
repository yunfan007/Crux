namespace Crux.Core;

/// <summary>24 位真彩色。作为绘制层唯一的颜色载体，主题解析后一律落到此结构。</summary>
public readonly struct Rgb : IEquatable<Rgb>
{
    public readonly byte R;
    public readonly byte G;
    public readonly byte B;

    public Rgb(byte r, byte g, byte b)
    {
        R = r;
        G = g;
        B = b;
    }

    public static Rgb Of(int r, int g, int b) => new((byte)r, (byte)g, (byte)b);

    public static Rgb FromHex(string hex)
    {
        var s = hex.TrimStart('#');
        return new Rgb(
            Convert.ToByte(s.Substring(0, 2), 16),
            Convert.ToByte(s.Substring(2, 2), 16),
            Convert.ToByte(s.Substring(4, 2), 16));
    }

    /// <summary>按比例混色，ratio=0 返回 a，ratio=1 返回 b。</summary>
    public static Rgb Mix(Rgb a, Rgb b, double ratio)
    {
        double t = Math.Clamp(ratio, 0, 1);
        return new Rgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>按比例整体降亮（0 全黑，1 原色），用于模态浮层压暗底图。</summary>
    public Rgb Scale(double factor) => Mix(new Rgb(0, 0, 0), this, Math.Clamp(factor, 0, 1));

    public bool Equals(Rgb other) => R == other.R && G == other.G && B == other.B;

    public override bool Equals(object obj) => obj is Rgb o && Equals(o);

    public override int GetHashCode() => (R << 16) | (G << 8) | B;
}
