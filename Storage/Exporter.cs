using System.Text;
using Crux.Core;
using Crux.Models;

namespace Crux.Storage;

/// <summary>Markdown 导出。不含密钥与内部字段。</summary>
public sealed class Exporter
{
    private readonly PathService _paths;

    public Exporter(PathService paths)
    {
        _paths = paths;
    }

    public string ExportMarkdown(Session session)
    {
        var now = DateTimeOffset.Now;
        string stamp = now.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(_paths.ExportsDir, $"chat-{stamp}.md");
        // 同一秒内连续导出（脚本批量 / 连按快捷键）不能互相覆盖：重名自动追加序号
        path = AtomicFile.UniquePath(path);
        AtomicFile.Write(path, BuildMarkdown(session, now));
        return path;
    }

    public static string BuildMarkdown(Session session, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(session.Name);
        sb.AppendLine();
        sb.Append("- 模型: ").AppendLine(string.IsNullOrEmpty(session.ModelId) ? "(未选)" : session.ModelId);
        sb.Append("- 导出时间: ").AppendLine(now.ToString("yyyy-MM-ddTHH:mm:sszzz"));
        sb.Append("- 消息数: ").AppendLine(session.Messages.Count.ToString());
        sb.AppendLine();

        foreach (var m in session.Messages)
        {
            string role = m.Role switch
            {
                "user" => "用户",
                "assistant" => "Crux",
                "system" => "系统",
                _ => "工具"
            };
            if (m.IsTool)
            {
                sb.Append("### 工具 ").AppendLine(m.ToolName ?? "unknown");
            }
            else
            {
                sb.Append("## ").Append(m.CreatedAt.ToString("yyyy-MM-dd HH:mm")).Append(" · ").AppendLine(role);
            }
            sb.AppendLine();
            string content = m.Content ?? string.Empty;
            if (m.Interrupted) content += " [中断]";
            sb.AppendLine(content);
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

/// <summary>
/// 用户事实库 facts.json。非派生数据，可手工编辑；是投影库 facts 表的唯一事实源。
/// </summary>
public sealed class FactStore
{
    private sealed class Document
    {
        public int SchemaVersion { get; set; } = 1;
        public List<Fact> Facts { get; set; } = new();
    }

    private readonly string _path;
    private readonly LogService _log;
    private readonly Dictionary<string, Fact> _facts = new(StringComparer.Ordinal);

    public FactStore(string path, LogService log)
    {
        _path = path;
        _log = log;
    }

    public IReadOnlyCollection<Fact> All => _facts.Values.OrderBy(f => f.Key, StringComparer.Ordinal).ToList();

    public void Load()
    {
        _facts.Clear();
        if (!File.Exists(_path)) return;
        try
        {
            if (!TextBytes.TryReadFile(_path, out string factText, out _))
                throw new InvalidDataException("facts.json 不是文本文件");
            var doc = System.Text.Json.JsonSerializer.Deserialize<Document>(factText, JsonConfig.Options);
            foreach (var f in doc?.Facts ?? new List<Fact>())
            {
                // 单个 null 条目不能让整个事实库按空处理，逐条跳过即可。
                // 手工编辑 facts.json 常见的首尾空白与 null 值在这里统一归一化，
                // 否则 Get/Set 会按 Trim 后的键查找不到载入时的原始键。
                if (f == null) continue;
                string key = (f.Key ?? string.Empty).Trim();
                if (key.Length == 0) continue;
                f.Key = key;
                f.Value ??= string.Empty;
                f.Source = "user";
                f.Confidence = 1.0;
                if (string.IsNullOrEmpty(f.Id)) f.Id = "f-" + Ids.Hash(key);
                _facts[key] = f;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "facts.json 解析失败，事实库按空处理");
        }
    }

    public void Save()
    {
        var doc = new Document { Facts = All.ToList() };
        AtomicFile.Write(_path, System.Text.Json.JsonSerializer.Serialize(doc, JsonConfig.Options));
    }

    public Fact Set(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new TuiError("E9001", "事实写入失败", "键不能为空");
        var fact = new Fact
        {
            Id = "f-" + Ids.Hash(key),
            Key = key.Trim(),
            Value = value ?? string.Empty,
            Source = "user",
            Confidence = 1.0,
            UpdatedAt = DateTimeOffset.Now
        };
        _facts[fact.Key] = fact;
        Save();
        return fact;
    }

    public Fact Get(string key) => key != null && _facts.TryGetValue(key.Trim(), out var f) ? f : null;

    public bool Delete(string key)
    {
        if (key == null) return false;
        bool removed = _facts.Remove(key.Trim());
        if (removed) Save();
        return removed;
    }
}
