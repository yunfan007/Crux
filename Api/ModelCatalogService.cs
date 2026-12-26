using System.Text.Json;
using Crux.Core;
using Crux.Models;
using Crux.Services;
using Crux.Storage;

namespace Crux.Api;

/// <summary>model-meta.json 覆盖项。</summary>
public sealed class ModelMetaOverride
{
    public List<string> Capabilities { get; set; }
    public int? ContextWindow { get; set; }
    public double? CostPer1K { get; set; }
}

/// <summary>
/// 模型清单与注册表。
/// 首屏只做静态列举（本地 GGUF + 缓存），进入主循环后由空闲轮询用 /v1/models 覆盖。
/// </summary>
public sealed class ModelCatalogService
{
    private readonly PathService _paths;
    private readonly TuiProjectConfig _config;
    private readonly LogService _log;
    private readonly HttpClient _http;
    private readonly EndpointResolver _endpoints;
    private readonly Dictionary<string, ModelMetaOverride> _overrides = new(StringComparer.OrdinalIgnoreCase);

    public List<ModelEntry> Entries { get; private set; } = new();

    /// <summary>
    /// 可供对话/改模型选择使用的条目：过滤嵌入模型与空项。
    /// 侧栏模型列表与 Ctrl+K 模型选择器共用，避免侧栏把嵌入模型设成聊天模型。
    /// </summary>
    public static List<ModelEntry> ChatEntries(IEnumerable<ModelEntry> entries)
    {
        var list = new List<ModelEntry>();
        if (entries == null) return list;
        foreach (var m in entries)
        {
            if (m == null || string.IsNullOrWhiteSpace(m.Id) || m.IsEmbedding) continue;
            list.Add(m);
        }
        return list;
    }

    /// <summary>命令行 -ModelDir 指定的额外模型目录；扫描时与程序根 models 目录合并。</summary>
    public string ExtraModelDir { get; set; }
    public string LastError { get; private set; }
    public DateTimeOffset? LastRefreshedAt { get; private set; }
    public int LastRefreshCount { get; private set; }

    public ModelCatalogService(PathService paths, TuiProjectConfig config, LogService log, HttpClient http, EndpointResolver endpoints)
    {
        _paths = paths;
        _config = config;
        _log = log;
        _http = http;
        _endpoints = endpoints;
        LoadOverrides();
    }

    private void LoadOverrides()
    {
        try
        {
            if (!File.Exists(_paths.ModelMetaPath)) return;
            if (!TextBytes.TryReadFile(_paths.ModelMetaPath, out string metaText, out _)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, ModelMetaOverride>>(metaText, JsonConfig.Options);
            if (map == null) return;
            foreach (var kv in map)
            {
                if (kv.Value == null) continue; // null 覆盖项直接忽略，避免后续解引用 NRE
                _overrides[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "model-meta.json 解析失败，忽略覆盖项");
        }
    }

    /// <summary>
    /// 首屏静态列举：本地 GGUF 目录 + UI 状态缓存。清单为空时保持为空，
    /// 不再塞 (offline) 之类的占位模型——占位既进不了请求，又会被 Auto 路由当成候选。
    /// </summary>
    public void LoadStatic(TuiSettings settings)
    {
        var list = new List<ModelEntry>();
        ScanDisk(list);

        foreach (var cached in settings?.CachedModels ?? new List<CachedModel>())
        {
            if (string.IsNullOrWhiteSpace(cached.Id)) continue;
            if (cached.Id == "(offline)") continue; // 早期版本写入的占位，读到也丢掉
            if (list.Any(m => m.Id == cached.Id)) continue;
            list.Add(BuildEntry(cached.Id, cached.Source, 0));
        }

        Entries = Sort(list);
    }

    private void ScanDisk(List<ModelEntry> list)
    {
        foreach (string dir in new[] { ExtraModelDir, _paths.ModelsDir })
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.gguf", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(file);
                    string id = Path.GetFileNameWithoutExtension(fi.Name);
                    if (list.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))) continue;
                    list.Add(BuildEntry(id, ModelSources.Disk, fi.Length));
                }
            }
            catch (Exception ex)
            {
                _log.Error(ex, $"模型目录扫描失败：{dir}");
            }
        }
    }

    /// <summary>按 id 构造注册表条目：能力启发式 + model-meta.json 覆盖 + 上下文窗口回退。</summary>
    public ModelEntry BuildEntry(string id, string source, long sizeBytes)
    {
        var entry = new ModelEntry
        {
            Id = id,
            Source = source,
            SizeBytes = sizeBytes,
            Endpoint = "local",
            ParamsB = ParamSize.Parse(id),
            Capabilities = HeuristicCapabilities(id),
            ContextWindow = _config.ContextWindow <= 0 ? 32768 : _config.ContextWindow,
            CostPer1K = source == ModelSources.Disk ? 0 : 0,
            IsEmbedding = LooksEmbedding(id)
        };
        if (entry.IsEmbedding) entry.Capabilities = new List<string> { "embedding" };

        if (_overrides.TryGetValue(id, out var ov))
        {
            if (ov?.Capabilities is { Count: > 0 }) entry.Capabilities = new List<string>(ov.Capabilities);
            if (ov?.ContextWindow is { } cw && cw > 0) entry.ContextWindow = cw;
            if (ov?.CostPer1K is { } cost) entry.CostPer1K = cost;
        }
        return entry;
    }

    public static bool LooksEmbedding(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        string s = id.ToLowerInvariant();
        return s.Contains("embed") || s.Contains("bge") || s.Contains("gte") || s.Contains("e5-") || s.Contains("nemo") && s.Contains("embed");
    }

    /// <summary>能力启发式表：可被 model-meta.json 覆盖。</summary>
    public static List<string> HeuristicCapabilities(string id)
    {
        var caps = new List<string> { "chat" };
        string s = (id ?? string.Empty).ToLowerInvariant();
        if (s.Contains("qwen") || s.Contains("coder") || s.Contains("deepseek-coder") || s.Contains("code"))
        {
            caps.Add("code");
            caps.Add("math");
        }
        if (s.Contains("math")) { caps.Add("math"); caps.Add("reason"); }
        if (s.Contains("reason") || s.Contains("r1")) caps.Add("reason");
        if (s.Contains("translate")) caps.Add("translate");
        if (s.Contains("nemo") || s.Contains("embed")) caps.Remove("chat");
        return caps.Distinct().ToList();
    }

    /// <summary>
    /// 拉取端点模型清单。非强制刷新时 15 秒内不重复；失败保留旧清单并记 LastError。
    /// </summary>
    public async Task<int> RefreshAsync(ConnectionSettings conn, int launchPort, bool force, TuiSettings settings, CancellationToken ct)
    {
        if (!force && LastRefreshedAt.HasValue && (DateTimeOffset.Now - LastRefreshedAt.Value).TotalSeconds < 15)
            return LastRefreshCount;

        string apiRoot = _endpoints.ApiRoot(conn, launchPort);
        string url = EndpointResolver.ModelsUrl(apiRoot);
        var fetched = new List<string>();
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            EndpointResolver.ApplyAuth(msg, _endpoints.ResolveKey(conn));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await _http.SendAsync(msg, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                LastError = $"E1002 模型清单拉取失败：HTTP {(int)resp.StatusCode}";
                return LastRefreshCount;
            }
            string json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        fetched.Add(idEl.GetString());
                    else if (item.ValueKind == JsonValueKind.String)
                        fetched.Add(item.GetString());
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) fetched.Add(item.GetString());
            }
            // 清理空白/null 并按不区分大小写去重：有些网关会重复列出同一模型或夹带空项，
            // 不去重会让模型选择器出现重复条目，LastRefreshCount 也会虚高。
            fetched = fetched
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方主动取消（切换端点/关闭窗口）不是拉取失败，不应被吞成旧清单
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LastError = "E1001 模型清单拉取超时";
            return LastRefreshCount;
        }
        catch (Exception ex)
        {
            LastError = $"E1001 模型清单拉取失败：{ex.Message}";
            return LastRefreshCount;
        }

        ApplyEndpointList(fetched, conn, settings);
        LastRefreshedAt = DateTimeOffset.Now;
        LastRefreshCount = fetched.Count;
        LastError = null;
        return LastRefreshCount;
    }

    /// <summary>用端点返回清单覆盖服务端模型，并把不在清单中的缓存模型标记为失效。</summary>
    public void ApplyEndpointList(IReadOnlyList<string> ids, ConnectionSettings conn, TuiSettings settings)
    {
        string source = conn != null && conn.Mode == "remote" ? ModelSources.Remote : ModelSources.Server;
        var known = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var merged = new List<ModelEntry>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in ids ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string id = raw.Trim();
            if (!seenIds.Add(id)) continue; // 防御性去重：重复 id 会产生同一 ModelEntry 的两个引用，选择器出现重复项
            var existing = Entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var entry = existing != null && existing.Source != ModelSources.Disk
                ? existing
                : BuildEntry(id, source, 0);
            entry.Source = source;
            entry.Endpoint = conn?.Mode == "remote" ? "remote" : "local";
            entry.Stale = false;
            entry.Enabled = !IsExcluded(entry.Id, settings);
            merged.Add(entry);
        }

        // 本地 GGUF 与端点清单并存，便于用户在同一列表里看到全部来源
        foreach (var disk in Entries.Where(e => e.Source == ModelSources.Disk))
            if (merged.All(m => !m.Id.Equals(disk.Id, StringComparison.OrdinalIgnoreCase)))
                merged.Add(disk);

        foreach (var e in merged)
        {
            if (e.Source == ModelSources.Disk) continue;
            e.Stale = !known.Contains(e.Id);
            if (e.Stale) e.Enabled = false;
        }

        Entries = Sort(merged);

        if (settings != null)
        {
            settings.CachedModels = Entries
                .Where(e => e.Source != ModelSources.Disk && e.Id != "(offline)")
                .Select(e => new CachedModel { Id = e.Id, Source = e.Source, RetrievedAt = DateTimeOffset.Now })
                .ToList();
        }
    }

    private static bool IsExcluded(string id, TuiSettings settings) =>
        settings?.Auto?.ExcludeIds?.Any(x => x != null && x.Equals(id, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>排序：Auto 首项（不在列表内，由选择器插入）→ stale 沉底 → 来源 S&gt;R&gt;D → Id 字典序。</summary>
    public static List<ModelEntry> Sort(IEnumerable<ModelEntry> entries) =>
        entries
            .OrderBy(e => e.Stale ? 1 : 0)
            .ThenBy(e => ModelSources.Rank(e.Source))
            .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public ModelEntry Find(string id) =>
        Entries.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>手动输入的模型名：不参与 stale 判定，但仍可被请求失败标记。</summary>
    public ModelEntry EnsureManual(string id, ConnectionSettings conn)
    {
        var found = Find(id);
        if (found != null) return found;
        var entry = BuildEntry(id, conn?.Mode == "remote" ? ModelSources.Remote : ModelSources.Server, 0);
        entry.Stale = false;
        Entries = Sort(Entries.Append(entry));
        return entry;
    }

    /// <summary>记录一次请求结果，用于健康分与 EWMA 延迟学习。</summary>
    public void RecordOutcome(string modelId, bool success, int latencyMs)
    {
        var e = Find(modelId);
        if (e == null) return;
        if (success)
        {
            e.SuccessCount++;
            e.AvgLatencyMs = e.AvgLatencyMs <= 0 ? latencyMs : (int)Math.Round(0.2 * latencyMs + 0.8 * e.AvgLatencyMs);
        }
        else
        {
            e.FailCount++;
        }
    }

    /// <summary>强制刷新时清空 stale 标记。</summary>
    public void ClearStale()
    {
        foreach (var e in Entries) e.Stale = false;
    }
}
