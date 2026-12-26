using System.Text;

namespace Crux.Core;

/// <summary>
/// 本地文本文件解码：按 BOM → 严格 UTF-8 → GB18030 回退识别编码，并把含 NUL 的二进制内容拒之门外。
/// 之前附件与目录索引直接用 File.ReadAllText（默认按 UTF-8 替换非法字节），Windows 上常见的 GBK 中文文本
/// 会被解成一串 U+FFFD 乱码后进入对话上下文或向量库。
/// </summary>
public static class TextBytes
{
    static TextBytes()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch { /* 平台不带 CodePages 时后面按 UTF-8 回退 */ }
    }

    /// <summary>读取文本文件并按统一规则解码；二进制返回 false，文件 IO 异常照常抛给调用方处理。</summary>
    public static bool TryReadFile(string path, out string text, out string encodingName) =>
        TryDecode(File.ReadAllBytes(path), out text, out encodingName);

    /// <summary>尝试把原始字节解码成文本；返回 false 表示内容像二进制（无 BOM 且含 NUL 字节）。</summary>
    public static bool TryDecode(byte[] raw, out string text, out string encodingName)
    {
        raw ??= Array.Empty<byte>();
        text = string.Empty;
        encodingName = "utf-8";
        if (raw.Length == 0) return true;

        // BOM 优先（UTF-32 LE 的 FF FE 会被 UTF-16 LE 误认，必须先判 4 字节 BOM）
        if (raw.Length >= 4 && raw[0] == 0xFF && raw[1] == 0xFE && raw[2] == 0x00 && raw[3] == 0x00)
        {
            text = new UTF32Encoding(false, false).GetString(raw, 4, raw.Length - 4);
            encodingName = "utf-32le";
            return true;
        }
        if (raw.Length >= 4 && raw[0] == 0x00 && raw[1] == 0x00 && raw[2] == 0xFE && raw[3] == 0xFF)
        {
            text = new UTF32Encoding(true, false).GetString(raw, 4, raw.Length - 4);
            encodingName = "utf-32be";
            return true;
        }
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            if (HasNul(raw, 3)) return false;
            text = new UTF8Encoding(false).GetString(raw, 3, raw.Length - 3);
            encodingName = "utf-8";
            return true;
        }
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            encodingName = "utf-16le";
            return true;
        }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
            encodingName = "utf-16be";
            return true;
        }

        // 没有 BOM：NUL 字节视为二进制，避免把压缩包/图片/可执行文件塞进上下文。
        if (HasNul(raw, 0)) return false;

        // 严格 UTF-8：能完整解码就是 UTF-8；遇到非法字节再尝试中文 Windows 常见的 GB18030。
        try
        {
            text = new UTF8Encoding(false, true).GetString(raw);
            encodingName = "utf-8";
            return true;
        }
        catch (DecoderFallbackException) { /* 继续尝试 GB18030 */ }

        try
        {
            var gb = Encoding.GetEncoding("gb18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            text = gb.GetString(raw);
            encodingName = "gb18030";
            return true;
        }
        catch (Exception) { /* 未知代码页或非法字节序列：回退 UTF-8 替换解码 */ }

        text = new UTF8Encoding(false).GetString(raw);
        encodingName = "utf-8";
        return true;
    }

    private static bool HasNul(byte[] raw, int offset)
    {
        for (int i = offset; i < raw.Length; i++)
            if (raw[i] == 0) return true;
        return false;
    }
}