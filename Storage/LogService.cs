using System.Text.Json;
using Crux.Core;
using Crux.Models;

namespace Crux.Storage;

/// <summary>
/// 简易分级日志。只记录块 Id、token 数、错误码等元数据，不记录消息正文与密钥。
/// </summary>
public sealed class LogService
{
    private readonly string _logPath;
    private readonly string _errPath;
    private readonly object _gate = new();
    private readonly List<string> _recent = new();
    private const int RecentLimit = 400;

    public LogService(string logPath, string errPath)
    {
        _logPath = logPath;
        _errPath = errPath;
    }

    public void Info(string message, string requestId = null)
    {
        Write(_logPath, "INFO", message, requestId);
    }

    public void Warn(string message, string requestId = null)
    {
        Write(_logPath, "WARN", message, requestId);
    }

    public void Error(Exception ex, string context, string requestId = null)
    {
        string msg = $"{context} | {ex.GetType().Name}: {ex.Message}";
        Write(_errPath, "ERROR", msg, requestId);
        Write(_logPath, "ERROR", msg, requestId);
    }

    public void Error(string message, string requestId = null)
    {
        Write(_errPath, "ERROR", message, requestId);
        Write(_logPath, "ERROR", message, requestId);
    }

    private void Write(string path, string level, string message, string requestId)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {requestId ?? "-"} {message}";
        lock (_gate)
        {
            _recent.Add(line);
            if (_recent.Count > RecentLimit) _recent.RemoveRange(0, _recent.Count - RecentLimit);
            try
            {
                File.AppendAllText(path, line + Environment.NewLine, new System.Text.UTF8Encoding(false));
            }
            catch
            {
                // 日志写入失败不得影响主流程
            }
        }
    }

    public IReadOnlyList<string> Recent(int count = 60)
    {
        lock (_gate)
        {
            return _recent.Skip(Math.Max(0, _recent.Count - count)).ToList();
        }
    }
}

/// <summary>
/// 项目配置读取（router.config.json 的 tui 节）。解析失败回退默认值并记日志。
/// 注意：Load 是「原地刷新」同一个 Config 实例——EndpointResolver / RagService /
/// ModelCatalogService 都持有这个引用，若每次 new 新对象，/reload 后它们看到的还是旧配置。
/// </summary>
public sealed class ConfigService
{
    private readonly LogService _log;
    public TuiProjectConfig Config { get; } = new();
    public string LoadedPath { get; private set; }

    public ConfigService(LogService log)
    {
        _log = log;
    }

    public void Load(string path)
    {
        var fresh = new TuiProjectConfig();
        LoadedPath = path;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try
            {
                if (!TextBytes.TryReadFile(path, out string configText, out _))
                    throw new InvalidDataException("配置文件不是文本文件");
                using var doc = JsonDocument.Parse(configText);
                if (doc.RootElement.TryGetProperty("tui", out var tui))
                    fresh = JsonSerializer.Deserialize<TuiProjectConfig>(tui.GetRawText(), JsonConfig.Options) ?? new TuiProjectConfig();
                if (fresh.ContextWindow <= 0) fresh.ContextWindow = 32768;
                if (fresh.MaxInjected <= 0) fresh.MaxInjected = 3072;
                if (fresh.FactShare <= 0) fresh.FactShare = 1024;
                if (fresh.Port <= 0) fresh.Port = 8080;
                if (string.IsNullOrEmpty(fresh.Host)) fresh.Host = "127.0.0.1";
            }
            catch (Exception ex)
            {
                _log.Error(ex, $"配置解析失败，已回退默认值：{path}");
                fresh = new TuiProjectConfig();
            }
        }
        Config.Port = fresh.Port;
        Config.Host = fresh.Host;
        Config.ContextWindow = fresh.ContextWindow;
        Config.ToolRoot = fresh.ToolRoot;
        Config.MaxInjected = fresh.MaxInjected;
        Config.FactShare = fresh.FactShare;
        Config.Editor = fresh.Editor;
    }
}
