using System.Text.Json;
using Crux.Core;
using Crux.Models;

namespace Crux.Storage;

/// <summary>
/// UI 状态持久化（llama-tui.settings.json）。缺省字段回退默认值，解析失败不阻断启动。
/// </summary>
public sealed class SettingsService
{
    private readonly PathService _paths;
    private readonly LogService _log;

    public string Path_ => _paths.SettingsPath;
    public TuiSettings Settings { get; private set; } = new();

    /// <summary>
    /// 保存前的状态同步钩子：把散落在 State/Auto 等运行时对象里的字段回填到 Settings。
    /// 由启动装配注入，使所有 SettingsService.Save() 调用点都持久化最新状态，
    /// 避免“改了开关但只在退出时落盘”的丢失问题。
    /// </summary>
    public Action<TuiSettings> BeforeSave { get; set; }

    public SettingsService(PathService paths, LogService log)
    {
        _paths = paths;
        _log = log;
    }

    public bool Exists => File.Exists(_paths.SettingsPath);

    public void Load()
    {
        if (!Exists)
        {
            Settings = new TuiSettings();
            return;
        }
        try
        {
            if (!TextBytes.TryReadFile(_paths.SettingsPath, out string raw, out _))
                throw new InvalidDataException("设置文件不是文本文件");
            Settings = JsonSerializer.Deserialize<TuiSettings>(raw, JsonConfig.Options) ?? new TuiSettings();
            Settings.Auto ??= new RouterPreferences();
            Settings.Rag ??= new RagState();
            Settings.Ground ??= new GroundState();
            Settings.CachedModels ??= new List<CachedModel>();
            if (Settings.TypewriterCps <= 0) Settings.TypewriterCps = 120;
            if (Settings.SmallThinkThresholdB <= 0) Settings.SmallThinkThresholdB = 2;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UI 状态解析失败，已回退默认值");
            Settings = new TuiSettings();
        }
    }

    public void Save()
    {
        try
        {
            BeforeSave?.Invoke(Settings);
            AtomicFile.Write(_paths.SettingsPath, JsonSerializer.Serialize(Settings, JsonConfig.Options));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UI 状态写入失败");
        }
    }

    public void Delete()
    {
        try
        {
            if (File.Exists(_paths.SettingsPath)) File.Delete(_paths.SettingsPath);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UI 状态删除失败");
        }
    }
}

/// <summary>会话文件读写。JSON 是唯一事实源，写入必须原子。</summary>
public sealed class SessionStore
{
    private readonly PathService _paths;
    private readonly LogService _log;

    public SessionStore(PathService paths, LogService log)
    {
        _paths = paths;
        _log = log;
    }

    /// <summary>
    /// 会话 Id 会直接拼进 SessionsDir 下的文件名；只允许字母（含中文）、数字、连字符、下划线和点，
    /// 且不能全是点，避免手工编辑的 JSON 用 "..\\" 或分隔符把保存写到会话目录之外。
    /// </summary>
    public static bool IsSafeSessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 80) return false;
        bool hasContent = false;
        foreach (char c in sessionId)
        {
            if (c == '.' || c == '-' || c == '_') continue;
            if (char.IsLetterOrDigit(c)) { hasContent = true; continue; }
            return false;
        }
        return hasContent;
    }

    public string PathFor(string sessionId)
    {
        if (!IsSafeSessionId(sessionId))
            throw new TuiError("E9001", "会话标识不合法", $"会话 Id「{sessionId}」包含路径分隔符或非法字符", "检查会话 JSON 中的 id 字段");
        return Path.Combine(_paths.SessionsDir, sessionId + ".json");
    }

    /// <summary>载入全部会话；单个文件损坏只跳过该文件，不影响其它会话。</summary>
    public List<Session> LoadAll()
    {
        var list = new List<Session>();
        if (!Directory.Exists(_paths.SessionsDir)) return list;
        foreach (var file in Directory.EnumerateFiles(_paths.SessionsDir, "*.json"))
        {
            try
            {
                var s = LoadFile(file);
                if (s != null) list.Add(s);
            }
            catch (Exception ex)
            {
                _log.Error(ex, $"会话载入失败：{Path.GetFileName(file)}");
            }
        }
        return list.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public Session LoadFile(string path)
    {
        if (!TextBytes.TryReadFile(path, out string jsonText, out _))
            throw new TuiError("E9001", "会话解析失败", $"{Path.GetFileName(path)} 含二进制内容");
        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.TryGetProperty("schemaVersion", out var ver))
        {
            int v = 0;
            if (ver.ValueKind == JsonValueKind.Number) { if (!ver.TryGetInt32(out v)) v = 0; }
            else if (ver.ValueKind == JsonValueKind.String) { int.TryParse(ver.GetString(), out v); }
            if (v > 1)
            {
                throw new TuiError("E9001", "会话版本过高", $"{Path.GetFileName(path)} 的 schemaVersion={v}，本版本仅支持 1", "升级Crux后再载入");
            }
        }
        var s = JsonSerializer.Deserialize<Session>(doc.RootElement.GetRawText(), JsonConfig.Options);
        if (s == null) throw new TuiError("E9001", "会话解析失败", Path.GetFileName(path));
        Normalize(s, path);
        return s;
    }

    /// <summary>补齐缺失字段，保证载入后的对象满足全部不变式。</summary>
    private static void Normalize(Session s, string path)
    {
        s.SchemaVersion = 1;
        s.FilePath = path;
        // 会话文件以「文件名（去扩展名）」为身份：文件名合法时必须让 Id 与之一致，
        // 否则手工改过 id 或复制进来的文件保存时会另写一份，下次启动出现同 Id 重复会话。
        string stem = Path.GetFileNameWithoutExtension(path);
        bool stemSafe = IsSafeSessionId(stem);
        if (stemSafe)
        {
            s.Id = stem;
        }
        else if (string.IsNullOrWhiteSpace(s.Id) || !IsSafeSessionId(s.Id))
        {
            // 文件名不适合作为 Id 时才用 JSON 中的合法 Id，否则重新生成，仍保证后续保存落在 SessionsDir 内
            s.Id = Ids.SessionId(DateTimeOffset.Now);
        }
        if (string.IsNullOrWhiteSpace(s.Name)) s.Name = s.Id;
        // 手工编辑过或旧版本写出的 JSON 可能把这些字段写成 null，
        // 后续拼接地址、取集合长度时会直接 NRE；载入时一次性补齐。
        s.ModelId ??= "Auto";
        s.SystemPrompt ??= string.Empty;
        s.SamplingName ??= "balanced";
        s.Connection ??= new ConnectionSettings();
        s.Connection.Mode ??= "local";
        s.Connection.BaseUrl ??= string.Empty;
        s.Connection.ApiKey ??= string.Empty;
        s.Connection.Model ??= string.Empty;
        s.Connection.Thinking ??= ThinkingModes.Auto;
        s.Connection.ExtraJson ??= string.Empty;
        s.Connection.ToolSet ??= ToolSets.All;
        s.Connection.ToolPolicy ??= ToolPolicies.Ask;
        if (s.Connection.TimeoutMin <= 0) s.Connection.TimeoutMin = 30;
        s.Sampling ??= new SamplingSettings();
        s.ToolAllowlist ??= new List<string>();
        s.ToolAllowlist.RemoveAll(string.IsNullOrWhiteSpace);
        s.Messages ??= new List<Message>();
        // 数组里的 null 条目会让下面的逐条补全抛 NRE，整个会话文件被当成损坏跳过：先剔除
        s.Messages.RemoveAll(m => m == null);
        if (string.IsNullOrEmpty(s.ToolSet)) s.ToolSet = s.Connection.ToolSet;
        // 手工编辑/合并会话 JSON 时可能复制出重复 MessageId；投影库以 message_id 为主键，
        // 向量块与撤销/删除也按它定位。保留首个出现的 Id，后续重复或空白项重新发号。
        var seenMessageIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in s.Messages)
        {
            m.Role ??= string.Empty;
            m.Content ??= string.Empty;
            m.MessageId = (m.MessageId ?? string.Empty).Trim();
            if (m.MessageId.Length == 0 || !seenMessageIds.Add(m.MessageId))
            {
                string fresh;
                do { fresh = Ids.MessageId(DateTimeOffset.Now); } while (!seenMessageIds.Add(fresh));
                m.MessageId = fresh;
            }
            if (m.ToolCalls != null)
            {
                m.ToolCalls.RemoveAll(tc => tc == null);
                if (m.ToolCalls.Count == 0) m.ToolCalls = null;
            }
        }
    }

    public void Save(Session session)
    {
        session.UpdatedAt = DateTimeOffset.Now;
        session.FilePath = PathFor(session.Id);
        string json = JsonSerializer.Serialize(session, JsonConfig.Options);
        AtomicFile.Write(session.FilePath, json);
    }

    public void Delete(Session session)
    {
        try
        {
            string path = session.FilePath ?? PathFor(session.Id);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"会话删除失败：{session.Id}");
            throw new TuiError("E9001", "删除失败", ex.Message, "检查文件是否被占用");
        }
    }

    /// <summary>导出会话 JSON 到 exports/，返回落盘路径。</summary>
    public string ExportJson(Session session)
    {
        var now = DateTimeOffset.Now;
        // 与 Markdown 导出一致：同一秒连续保存自动追加序号，后一次不覆盖前一次
        string path = AtomicFile.UniquePath(Path.Combine(_paths.ExportsDir, $"chat-{now:yyyyMMdd-HHmmss}.json"));
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, JsonConfig.Compact), JsonConfig.Options);
        copy.FilePath = null; // 导出文件可携带，不写入原会话的运行期路径
        AtomicFile.Write(path, JsonSerializer.Serialize(copy, JsonConfig.Options));
        return path;
    }
}
