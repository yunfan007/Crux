using System.Globalization;

namespace Crux.Core;

/// <summary>
/// 界面输入、斜杠命令与调试命令共用的数值解析。
/// 固定不变文化（小数点始终为 '.'），并且拒绝 NaN / Infinity：
/// 非有限值经 Math.Clamp 仍是 NaN，写进采样参数或设置后会破坏请求与持久化。
/// </summary>
public static class NumberText
{
    public static bool TryParseFinite(string text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return false;
        if (!double.IsFinite(parsed)) return false;
        value = parsed;
        return true;
    }

    /// <summary>固定 Invariant 文化的整数解析：不把逗号当千分位，供面板与调试用例共用。</summary>
    public static bool TryParseInt(string text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>固定 Invariant 文化的格式化（小数点始终为 '.'），与输入解析保持一致。</summary>
    public static string Format(double value, string format = "0.00")
        => value.ToString(format, CultureInfo.InvariantCulture);
}