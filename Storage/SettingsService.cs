using System.Text.Json;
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
            Settings = JsonSerializer.Deserialize<TuiSettings>(File.ReadAllText(_paths.SettingsPath), JsonConfig.Options) ?? new TuiSettings();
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

    public string PathFor(string sessionId) => Path.Combine(_paths.SessionsDir, sessionId + ".json");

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
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.TryGetProperty("schemaVersion", out var ver))
        {
            int v = ver.GetInt32();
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
        if (string.IsNullOrWhiteSpace(s.Id)) s.Id = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(s.Name)) s.Name = s.Id;
        s.Connection ??= new ConnectionSettings();
        s.Sampling ??= new SamplingSettings();
        s.Messages ??= new List<Message>();
        if (string.IsNullOrEmpty(s.ToolSet)) s.ToolSet = s.Connection.ToolSet;
        foreach (var m in s.Messages)
        {
            m.Content ??= string.Empty;
            if (string.IsNullOrEmpty(m.MessageId)) m.MessageId = Ids.MessageId(m.CreatedAt);
            if (m.ToolCalls is { Count: 0 }) m.ToolCalls = null;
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
        string path = Path.Combine(_paths.ExportsDir, $"chat-{now:yyyyMMdd-HHmmss}.json");
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, JsonConfig.Compact), JsonConfig.Options);
        AtomicFile.Write(path, JsonSerializer.Serialize(copy, JsonConfig.Options));
        return path;
    }
}
