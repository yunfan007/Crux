using Crux.Api;
using Crux.Models;
using Crux.Services;
using Crux.Storage;

namespace Crux.Intel;

/// <summary>检索命中的记忆片段。</summary>
public sealed class RagMemory
{
    public string Source { get; init; }
    public string SourceId { get; init; }
    public string MessageId { get; init; }
    public string Text { get; init; }
    public double Score { get; init; }
    public int Tokens { get; init; }
    public string SourceLabel => Source switch
    {
        "session" => "会话",
        "attachment" => "附件",
        _ => "文件"
    };
}

public sealed class RagContext
{
    public List<RagMemory> Memories { get; init; } = new();
    public string Block { get; set; } = string.Empty;
    public int Trimmed { get; set; }
    public string Error { get; set; }
    public bool Available => string.IsNullOrEmpty(Error);
}

/// <summary>
/// RAG 服务：增量索引、跨会话检索、预算内注入块生成。
/// 所有写入方向固定为 会话 JSON → 向量库，任何失败只降级本次请求，不改写会话设置。
/// </summary>
public sealed class RagService
{
    private readonly PathService _paths;
    private readonly LogService _log;
    private readonly VectorStore _store;
    private readonly EmbeddingClient _embedding;
    private readonly EndpointResolver _endpoints;
    private readonly ModelCatalogService _models;
    private readonly TuiProjectConfig _config;

    /// <summary>目录索引的文本文件白名单：二进制文件不参与读取与分块。</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".csv", ".log", ".cs", ".py", ".js", ".ts", ".jsx", ".tsx",
        ".html", ".htm", ".css", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".sql",
        ".sh", ".ps1", ".bat", ".go", ".java", ".rs", ".cpp", ".h", ".rb", ".php", ".vue"
    };

    public RagState State { get; }
    public bool IndexInvalid => _store.Invalid;

    public RagService(PathService paths, LogService log, VectorStore store, EmbeddingClient embedding,
        EndpointResolver endpoints, ModelCatalogService models, RagState state, TuiProjectConfig config)
    {
        _paths = paths;
        _log = log;
        _store = store;
        _embedding = embedding;
        _endpoints = endpoints;
        _models = models;
        State = state;
        _config = config;
    }

    public int IndexedCount => _store.Count;

    /// <summary>
    /// 嵌入模型回退链：1 端点暴露的嵌入模型 → 2 显式填写 → 3 无则拒绝开启。
    /// 每次开启 RAG、/rag index、/rag query 都重新解析，不缓存。
    /// </summary>
    public (string Model, string Origin, string Error) ResolveEmbeddingModel()
    {
        var endpointModel = _models.Entries.FirstOrDefault(m => m.IsEmbedding && m.Source != ModelSources.Disk && !m.Stale);
        if (endpointModel != null) return (endpointModel.Id, "内置端点", null);
        if (!string.IsNullOrWhiteSpace(State.EmbeddingModel)) return (State.EmbeddingModel.Trim(), "显式填写", null);
        return (string.Empty, null,
            "嵌入模型未配置：请先配置内置端点的嵌入模型，或在 设置 → 检索增强 → 嵌入模型中显式填写");
    }

    public string EmbeddingDisplay()
    {
        var (model, origin, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) return "未配置";
        return origin == "内置端点" ? $"内置端点：{model}" : model;
    }

    /// <summary>开启前校验；不通过则拒绝并把原因回传 UI。</summary>
    public bool TryEnable(out string reason)
    {
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err))
        {
            reason = err;
            return false;
        }
        reason = null;
        State.Enabled = true;
        _log.Info($"RAG 开启，嵌入模型 {model}");
        return true;
    }

    private (string ApiRoot, string Key, bool Remote, int Dim) EmbedEndpoint(ConnectionSettings conn, int launchPort)
    {
        string root = _endpoints.ApiRoot(conn, launchPort);
        bool remote = conn?.Mode == "remote";
        return (root, _endpoints.ResolveKey(conn), remote, State.Dim);
    }

    /// <summary>
    /// 索引一条会话消息；已索引（块 Id 已存在）则跳过。
    /// save=false 时不逐条落盘，供批量入口在循环结束后统一 Save()，避免 O(n²) 全量重写。
    /// </summary>
    public async Task<int> IndexMessageAsync(Session session, Message message, ConnectionSettings conn, int launchPort, CancellationToken ct, bool save = true)
    {
        if (session == null || message == null || string.IsNullOrWhiteSpace(message.Content)) return 0;
        if (message.Role != "user" && message.Role != "assistant") return 0;
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);

        var chunks = BuildChunks(message.Content, "session", session.Id, message.MessageId);
        if (chunks.Count == 0) return 0;

        var existing = new HashSet<string>(_store.Snapshot().Select(c => c.Id));
        var pending = chunks.Where(c => !existing.Contains(c.Id)).ToList();
        if (pending.Count == 0) return 0;

        var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
        var vectors = await _embedding.EmbedAsync(root, key, model, pending.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
        for (int i = 0; i < pending.Count; i++) pending[i].Embedding = vectors[i];
        _store.AddRange(pending);
        if (save) _store.Save();
        State.IndexedCount = _store.Count;
        State.LastIndexAt = DateTimeOffset.Now;
        return pending.Count;
    }

    /// <summary>批量索引同一会话的消息：循环内不落盘，最后统一 Save() 一次。</summary>
    public async Task<int> IndexMessagesAsync(Session session, IEnumerable<Message> messages, ConnectionSettings conn, int launchPort, CancellationToken ct)
    {
        if (session == null || messages == null) return 0;
        int total = 0;
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();
            total += await IndexMessageAsync(session, message, conn, launchPort, ct, save: false).ConfigureAwait(false);
        }
        if (total > 0) _store.Save();
        State.IndexedCount = _store.Count;
        State.LastIndexAt = DateTimeOffset.Now;
        return total;
    }

    public async Task<int> IndexAttachmentAsync(Attachment attachment, ConnectionSettings conn, int launchPort, CancellationToken ct)
    {
        if (attachment == null || string.IsNullOrWhiteSpace(attachment.Content)) return 0;
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);

        var chunks = BuildChunks(attachment.Content, "attachment", attachment.SourceId, null);
        if (chunks.Count == 0) return 0;
        var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
        var vectors = await _embedding.EmbedAsync(root, key, model, chunks.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
        for (int i = 0; i < chunks.Count; i++) chunks[i].Embedding = vectors[i];
        _store.RemoveBySourceId(attachment.SourceId);
        _store.AddRange(chunks);
        _store.Save();
        State.IndexedCount = _store.Count;
        State.LastIndexAt = DateTimeOffset.Now;
        return chunks.Count;
    }

    private List<DocumentChunk> BuildChunks(string text, string source, string sourceId, string messageId)
    {
        var result = new List<DocumentChunk>();
        var pieces = Chunker.Split(text, State.ChunkSize, State.Overlap);
        for (int i = 0; i < pieces.Count; i++)
        {
            var now = DateTimeOffset.Now;
            result.Add(new DocumentChunk
            {
                Id = Ids.ChunkId(source, sourceId ?? string.Empty, i, pieces[i]),
                Source = source,
                SourceId = sourceId,
                MessageId = messageId,
                Text = pieces[i],
                Tokens = TokenEstimator.Estimate(pieces[i]),
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        return result;
    }

    /// <summary>
    /// 指定目录增量索引：新增文件入库、内容哈希变化先删后建、已消失文件删除全部块。
    /// </summary>
    public async Task<(int Added, int Removed, int Skipped)> IndexDirectoryAsync(string directory, ConnectionSettings conn, int launchPort, CancellationToken ct)
    {
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);
        if (!Directory.Exists(directory)) throw new TuiError("E9001", "目录不存在", directory);

        int added = 0, removed = 0, skipped = 0;
        var known = _store.IndexedFilePaths();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            // 只索引白名单文本文件，跳过二进制文件，避免 ReadAllText 产生乱码入库
            if (!TextExtensions.Contains(Path.GetExtension(file))) continue;
            present.Add(file);
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length > 4 * 1024 * 1024) { skipped++; continue; }
                string text = File.ReadAllText(file);
                string sha = Ids.Sha256(text);
                string old = _store.GetFileHash(file);
                if (old == sha) { skipped++; continue; }

                _store.RemoveBySourceId(file);
                removed++;
                var chunks = BuildChunks(text, "file", file, null);
                if (chunks.Count == 0) continue;
                var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
                var vectors = await _embedding.EmbedAsync(root, key, model, chunks.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
                for (int i = 0; i < chunks.Count; i++) chunks[i].Embedding = vectors[i];
                _store.AddRange(chunks);
                _store.SetFileHash(file, sha, fi.Length);
                added += chunks.Count;
            }
            catch (TuiError) { throw; }
            catch (Exception ex)
            {
                _log.Error(ex, $"目录索引跳过 {file}");
                skipped++;
            }
        }

        foreach (var gone in known.Where(p => !present.Contains(p)))
        {
            _store.RemoveBySourceId(gone);
            _store.RemoveFileHash(gone);
            removed++;
        }

        _store.Save();
        State.IndexedCount = _store.Count;
        State.LastIndexAt = DateTimeOffset.Now;
        _log.Info($"目录索引完成：+{added} 块 / -{removed} / 跳过 {skipped}");
        return (added, removed, skipped);
    }

    /// <summary>检索并生成注入块；嵌入不可达返回带 Error 的上下文，不抛异常。</summary>
    public async Task<RagContext> RetrieveAsync(string query, ConnectionSettings conn, int launchPort, ContextBudget budget, CancellationToken ct)
    {
        var ctx = new RagContext();
        if (!State.Enabled) return ctx;
        if (string.IsNullOrWhiteSpace(query)) return ctx;
        if (_store.Invalid)
        {
            ctx.Error = "E5001 索引失效，请执行 /rag index 重建";
            return ctx;
        }

        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err))
        {
            ctx.Error = "E5002 " + err;
            return ctx;
        }

        try
        {
            var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
            var vecs = await _embedding.EmbedAsync(root, key, model, new[] { query }, dim, remote, ct).ConfigureAwait(false);
            var hits = _store.Search(vecs[0], Math.Clamp(State.TopK, 1, 20), Math.Clamp(State.Threshold, 0, 1), dim);

            var reranked = hits
                .Select(h => new
                {
                    Chunk = h.Chunk,
                    Score = h.Score * TimeDecay(h.Chunk.UpdatedAt) * SourceWeight(h.Chunk.Source)
                })
                .OrderByDescending(x => x.Score)
                .ToList();

            int share = Math.Max(256, Math.Min(budget?.RagShare ?? State.Budget, budget?.MaxInjected ?? 3072));
            int used = 0, trimmed = 0;
            var lines = new List<string>();
            foreach (var h in reranked)
            {
                int tokens = h.Chunk.Tokens > 0 ? h.Chunk.Tokens : TokenEstimator.Estimate(h.Chunk.Text);
                if (used + tokens > share)
                {
                    trimmed++;
                    continue;
                }
                used += tokens;
                ctx.Memories.Add(new RagMemory
                {
                    Source = h.Chunk.Source,
                    SourceId = h.Chunk.SourceId,
                    MessageId = h.Chunk.MessageId,
                    Text = h.Chunk.Text,
                    Score = Math.Round(h.Score, 3),
                    Tokens = tokens
                });
                lines.Add($"[{ctx.Memories.Count}] (来源:{h.Chunk.Source}/{Shorten(h.Chunk.SourceId)}, 相似度:{h.Score:0.00}) {h.Chunk.Text}");
            }

            ctx.Trimmed = trimmed;
            if (lines.Count == 0) return ctx;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[检索记忆 · 供参考]");
            foreach (var l in lines) sb.AppendLine(l);
            if (trimmed > 0) sb.AppendLine($"(裁剪 {trimmed} 条)");
            sb.AppendLine("[检索记忆结束]");
            sb.Append("仅依据上述记忆中与问题相关的内容回答；无关内容请忽略。");
            ctx.Block = sb.ToString();
            return ctx;
        }
        catch (TuiError te) when (te.Code == "E5002" || te.Code == "E5001")
        {
            ctx.Error = te.OneLine();
            return ctx;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "RAG 检索失败");
            ctx.Error = "E9001 检索失败：" + ex.Message;
            return ctx;
        }
    }

    private static double TimeDecay(DateTimeOffset at)
    {
        double days = Math.Max(0, (DateTimeOffset.Now - at).TotalDays);
        return Math.Clamp(Math.Exp(-days / 90.0), 0.5, 1.0);
    }

    private static double SourceWeight(string source) => source switch
    {
        "session" => 1.0,
        "attachment" => 0.9,
        _ => 0.8
    };

    private static string Shorten(string id)
    {
        if (string.IsNullOrEmpty(id)) return "-";
        return id.Length <= 18 ? id : "…" + id.Substring(id.Length - 17);
    }

    /// <summary>删除同步：按 messageId 精确清理会话消息块。</summary>
    public void SyncDeleteMessage(string sessionId, string messageId)
    {
        try
        {
            int n = _store.RemoveByMessage(sessionId, messageId);
            if (n > 0) _store.Save();
            State.IndexedCount = _store.Count;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "向量块删除失败（不影响会话操作）");
        }
    }

    public void SyncDeleteSource(string sourceId)
    {
        try
        {
            if (_store.RemoveBySourceId(sourceId) > 0) _store.Save();
            State.IndexedCount = _store.Count;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "向量块删除失败（不影响会话操作）");
        }
    }

    public void ClearAll()
    {
        _store.Clear();
        _store.Save();
        State.IndexedCount = 0;
        State.LastIndexAt = null;
    }

    public string StatusSummary() =>
        !State.Enabled ? "关" : $"开 · {_store.Count} 块";
}
