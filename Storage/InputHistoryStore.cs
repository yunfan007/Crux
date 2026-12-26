using System.Text.Json;
using Crux.Models;

namespace Crux.Storage;

/// <summary>
/// 输入历史持久化（input-history.json）。只保留最近 200 条非空、相邻不重复的输入，
/// 让 ↑ 键在重启后仍能翻到上次会话里用过的话；文件损坏时按空历史启动，不阻断任何主流程。
/// </summary>
public static class InputHistoryStore
{
    public const int MaxItems = 200;

    /// <summary>命令行密钥命令不进入可持久化的输入历史：/key、/KEY 与 /key:xxx 等写法都丢弃。</summary>
    public static bool IsSensitiveCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.TrimStart();
        if (!t.StartsWith("/key", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.Length == 4) return true;
        char next = t[4];
        return char.IsWhiteSpace(next) || next == ':' || next == '=';
    }

    public static List<string> Load(string path, Action<Exception> onError = null)
    {
        var result = new List<string>();
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
            var items = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonConfig.Options);
            foreach (var item in items ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(item) || IsSensitiveCommand(item)) continue;
                if (result.Count > 0 && result[^1] == item) continue;
                result.Add(item);
            }
            if (result.Count > MaxItems) result = result.GetRange(result.Count - MaxItems, MaxItems);
            return result;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new List<string>();
        }
    }

    public static void Save(string path, IEnumerable<string> items, Action<Exception> onError = null)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var list = (items ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x) && !IsSensitiveCommand(x)).ToList();
            if (list.Count > MaxItems) list = list.GetRange(list.Count - MaxItems, MaxItems);
            AtomicFile.Write(path, JsonSerializer.Serialize(list, JsonConfig.Options));
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
    }
}