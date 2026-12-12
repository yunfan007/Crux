using Crux.Models;

namespace Crux.Services;

/// <summary>附件装配：UTF-8 读全文并拼成待发送正文块。</summary>
public static class Attachments
{
    private const int MaxBytes = 2 * 1024 * 1024;

    public static Attachment Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new TuiError("E9001", "附件读取失败", "文件不存在：" + path, "重新选择文件");
        var fi = new FileInfo(path);
        if (fi.Length > MaxBytes)
            throw new TuiError("E9001", "附件过大", $"{fi.Name} 超过 2MB 上限", "改用 /rag index 索引目录");
        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            throw new TuiError("E9001", "附件读取失败", ex.Message, "检查文件是否被占用或编码是否 UTF-8");
        }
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
