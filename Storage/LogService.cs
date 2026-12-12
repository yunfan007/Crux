using System.Text.Json;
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

/// <summary>项目配置读取（router.config.json 的 tui 节）。解析失败回退默认值并记日志。</summary>
public sealed class ConfigService
{
    private readonly LogService _log;
    public TuiProjectConfig Config { get; private set; } = new();
    public string LoadedPath { get; private set; }

    public ConfigService(LogService log)
    {
        _log = log;
    }

    public void Load(string path)
    {
        Config = new TuiProjectConfig();
        LoadedPath = path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("tui", out var tui)) return;
            Config = JsonSerializer.Deserialize<TuiProjectConfig>(tui.GetRawText(), JsonConfig.Options) ?? new TuiProjectConfig();
            if (Config.ContextWindow <= 0) Config.ContextWindow = 32768;
            if (Config.MaxInjected <= 0) Config.MaxInjected = 3072;
            if (Config.FactShare <= 0) Config.FactShare = 1024;
            if (Config.Port <= 0) Config.Port = 8080;
            if (string.IsNullOrEmpty(Config.Host)) Config.Host = "127.0.0.1";
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"配置解析失败，已回退默认值：{path}");
            Config = new TuiProjectConfig();
        }
    }
}
