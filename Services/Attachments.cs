using Crux.Core;
using Crux.Models;

namespace Crux.Services;

/// <summary>附件装配：读取文本并拼成待发送正文块；自动识别 UTF-8/UTF-16/UTF-32 BOM 与 GBK/GB18030 编码。</summary>
public static class Attachments
{
    private const int MaxBytes = 2 * 1024 * 1024;

    public static Attachment Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new TuiError("E9001", "附件读取失败", "文件不存在：" + path, "重新选择文件");
        var fi = new FileInfo(path);
        if (fi.Length > MaxBytes)
            throw new TuiError("E9001", "附件过大", $"{fi.Name} 超过 2MB 上限", "改用 /rag dir <目录> 建立目录索引");
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            throw new TuiError("E9001", "附件读取失败", ex.Message, "检查文件是否被占用或权限是否足够");
        }
        if (!TextBytes.TryDecode(raw, out string content, out string encoding))
            throw new TuiError("E9001", "附件不是文本文件", $"{fi.Name} 包含二进制字节，无法作为文本附加", "改用支持的文件类型，或先用 /rag dir 索引用到的文本目录");
        return new Attachment
        {
            Path = fi.FullName,
            Name = fi.Name,
            Content = content,
            SourceId = fi.FullName,
            Tokens = TokenEstimator.Estimate(content)
        };
    }
}
