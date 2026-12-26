using Crux.Api;
using Crux.Core;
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

    // 变更代际：会话/附件/文件删除与清空索引会让进行中的后台嵌入结果过期，
    // 嵌入完成回到内存前必须核对代际，避免“删完又被异步索引写回”的幽灵块。
    private readonly object _mutationGate = new();
    private readonly Dictionary<string, int> _epochs = new(StringComparer.Ordinal);
    private int _clearEpoch;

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

    /// <summary>已建立索引的目录文件数（供索引状态展示）。</summary>
    public int IndexedFileCount => _store.IndexedFilePaths().Count;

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

    /// <summary>写入代际快照。调用方在 UI 线程拍下，交给后台任务核对，防止排队的索引任务在数据已删才开始执行。</summary>
    public readonly record struct MutationEpoch(int Source, int Clear);

    /// <summary>在调用线程（通常是 UI 线程）记录某个来源当前的写入代际。</summary>
    public MutationEpoch CaptureEpoch(string sourceId)
    {
        lock (_mutationGate) return new MutationEpoch(EpochLocked(sourceId), _clearEpoch);
    }

    private int EpochLocked(string sourceId) =>
        _epochs.TryGetValue(sourceId ?? string.Empty, out int v) ? v : 0;

    private void BumpLocked(string sourceId)
    {
        string key = sourceId ?? string.Empty;
        _epochs[key] = EpochLocked(key) + 1;
    }

    private bool IsStaleLocked(string sourceId, MutationEpoch epoch) =>
        EpochLocked(sourceId) != epoch.Source || _clearEpoch != epoch.Clear;

    /// <summary>
    /// 索引一条会话消息；已索引（块 Id 已存在）则跳过。
    /// save=false 时不逐条落盘，供批量入口在循环结束后统一 Save()，避免 O(n²) 全量重写。
    /// </summary>
    public async Task<int> IndexMessageAsync(Session session, Message message, ConnectionSettings conn, int launchPort, CancellationToken ct, bool save = true)
    {
        var (added, _) = await IndexMessageCoreAsync(session, message, conn, launchPort, ct, save, null).ConfigureAwait(false);
        return added;
    }

    private async Task<(int Added, bool Changed)> IndexMessageCoreAsync(Session session, Message message, ConnectionSettings conn, int launchPort,
        CancellationToken ct, bool save, MutationEpoch? batchEpoch)
    {
        if (session == null || message == null || string.IsNullOrWhiteSpace(message.Content)) return (0, false);
        if (message.Role != "user" && message.Role != "assistant") return (0, false);

        var epoch = batchEpoch ?? CaptureEpoch(session.Id);
        var chunks = BuildChunks(message.Content, "session", session.Id, message.MessageId);
        if (chunks.Count == 0) return (0, false);

        var snapshot = _store.Snapshot();
        var byId = new Dictionary<string, DocumentChunk>(StringComparer.Ordinal);
        foreach (var c in snapshot) byId.TryAdd(c.Id, c);
        var currentIds = new HashSet<string>(chunks.Select(c => c.Id), StringComparer.Ordinal);
        var oldForMessage = snapshot.Where(c => c.Source == "session"
            && string.Equals(c.SourceId, session.Id, StringComparison.Ordinal)
            && string.Equals(c.MessageId, message.MessageId, StringComparison.Ordinal)).ToList();
        // 消息正文被编辑、版本升级换了分块 Id 规则，或此前只索引到流式半截内容时，旧块必须整套替换；
        // 否则同一个 MessageId 下会同时残留旧内容块与新内容块，检索结果互相矛盾且删除时清不干净。
        bool stale = oldForMessage.Count != chunks.Count || oldForMessage.Any(c => !currentIds.Contains(c.Id));

        bool HasEmbedding(DocumentChunk c) => byId.TryGetValue(c.Id, out var old) && old.Embedding != null && old.Embedding.Length > 0;
        var pending = chunks.Where(c => !HasEmbedding(c)).ToList();
        if (pending.Count == 0 && !stale) return (0, false);

        foreach (var c in chunks)
        {
            if (c.Embedding == null && byId.TryGetValue(c.Id, out var old) && old.Embedding != null)
                c.Embedding = old.Embedding;
        }

        if (pending.Count > 0)
        {
            var (model, _, err) = ResolveEmbeddingModel();
            if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);
            var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
            var vectors = await _embedding.EmbedAsync(root, key, model, pending.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
            for (int i = 0; i < pending.Count; i++) pending[i].Embedding = vectors[i];
        }

        lock (_mutationGate)
        {
            // 嵌入耗时期间消息被清空/撤销/重发/删除，则丢弃本次结果，绝不把已删消息的块写回。
            if (IsStaleLocked(session.Id, epoch)) return (0, false);
            if (stale) _store.RemoveByMessage(session.Id, message.MessageId);
            _store.AddRange(stale ? chunks : pending);
            State.IndexedCount = _store.Count;
            State.LastIndexAt = DateTimeOffset.Now;
        }
        if (save) _store.Save();
        return (pending.Count, true);
    }

    /// <summary>批量索引同一会话的消息：循环内不落盘，最后统一 Save() 一次。</summary>
    public async Task<int> IndexMessagesAsync(Session session, IEnumerable<Message> messages, ConnectionSettings conn, int launchPort, CancellationToken ct, MutationEpoch? capturedEpoch = null)
    {
        if (session == null || messages == null) return 0;
        // 整批共用同一个代际快照：循环中途会话被清空/撤销，后续消息全部作废，不会被逐条重新判定为“新代际”而写回。
        var epoch = capturedEpoch ?? CaptureEpoch(session.Id);
        int total = 0;
        bool changed = false;
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();
            var (added, itemChanged) = await IndexMessageCoreAsync(session, message, conn, launchPort, ct, save: false, epoch).ConfigureAwait(false);
            total += added;
            changed |= itemChanged;
        }
        // 即使没有新增块（例如只清理并替换了旧块），只要发生过变更就要落盘。
        if (changed)
        {
            _store.Save();
            State.IndexedCount = _store.Count;
            State.LastIndexAt = DateTimeOffset.Now;
        }
        return total;
    }

    public async Task<int> IndexAttachmentAsync(Attachment attachment, ConnectionSettings conn, int launchPort, CancellationToken ct, MutationEpoch? capturedEpoch = null)
    {
        if (attachment == null || string.IsNullOrWhiteSpace(attachment.Content)) return 0;
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);

        var epoch = capturedEpoch ?? CaptureEpoch(attachment.SourceId);
        var chunks = BuildChunks(attachment.Content, "attachment", attachment.SourceId, null);
        if (chunks.Count == 0) return 0;
        // 内容未变化且该附件各块已存在时跳过重复嵌入（/rag index 会顺带检查当前附件，避免每次全量重算）。
        var existing = new HashSet<string>(_store.Snapshot().Select(c => c.Id));
        if (chunks.All(c => existing.Contains(c.Id))) return 0;
        var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
        var vectors = await _embedding.EmbedAsync(root, key, model, chunks.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
        for (int i = 0; i < chunks.Count; i++) chunks[i].Embedding = vectors[i];
        lock (_mutationGate)
        {
            // 嵌入期间附件被移除/替换，丢弃过期结果。
            if (IsStaleLocked(attachment.SourceId, epoch)) return 0;
            _store.RemoveBySourceId(attachment.SourceId);
            _store.AddRange(chunks);
            State.IndexedCount = _store.Count;
            State.LastIndexAt = DateTimeOffset.Now;
        }
        _store.Save();
        return chunks.Count;
    }

    private List<DocumentChunk> BuildChunks(string text, string source, string sourceId, string messageId)
    {
        var result = new List<DocumentChunk>();
        var pieces = Chunker.Split(text, State.ChunkSize, State.Overlap);
        for (int i = 0; i < pieces.Count; i++)
        {
            var now = DateTimeOffset.Now;
            // 消息块 Id 必须带上 MessageId：同一会话里两条内容相同的消息若共用块 Id，
            // 会被当成重复块跳过，删掉其中一条还会把另一条仍在用的块一起删掉。
            string idScope = string.IsNullOrEmpty(messageId) ? (sourceId ?? string.Empty) : (sourceId ?? string.Empty) + "|" + messageId;
            result.Add(new DocumentChunk
            {
                Id = Ids.ChunkId(source, idScope, i, pieces[i]),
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
    /// 指定目录增量索引：新增文件入库、内容哈希变化先嵌入成功再替换旧块、已消失文件删除全部块。
    /// 文件哈希只在向量库 Save() 成功后写入，保证任何失败或中断后下次仍能重试，不会出现
    /// “哈希已更新但块没落盘 / 旧块已删但新嵌入失败”导致文件永久漏检或检索结果丢失。
    /// </summary>
    public async Task<(int Added, int Removed, int Skipped)> IndexDirectoryAsync(string directory, ConnectionSettings conn, int launchPort, CancellationToken ct)
    {
        var (model, _, err) = ResolveEmbeddingModel();
        if (!string.IsNullOrEmpty(err)) throw TuiError.Embedding(err);
        if (!Directory.Exists(directory)) throw new TuiError("E9001", "目录不存在", directory);
        directory = Path.GetFullPath(directory);
        // 目录归并用的前缀，末尾带分隔符，避免 C:\foo 误匹配 C:\foobar。
        string dirPrefix = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;

        int added = 0, removed = 0, skipped = 0;
        // 只清理“当前目录范围内”已消失的文件：索引别的目录时不能把其它目录已建好的文件块删掉。
        var known = _store.IndexedFilePaths()
            .Where(p =>
            {
                try { return Path.GetFullPath(p).StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            })
            .ToList();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingHashes = new List<(string Path, string Sha, long Size)>();
        var pendingRemovals = new List<string>();
        int clearEpoch;
        lock (_mutationGate) clearEpoch = _clearEpoch;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchType = MatchType.Simple
        };

        foreach (var file in Directory.EnumerateFiles(directory, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();
            // 只索引白名单文本文件，跳过二进制文件，避免 ReadAllText 产生乱码入库
            if (!TextExtensions.Contains(Path.GetExtension(file))) continue;
            present.Add(file);
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length > 4 * 1024 * 1024) { skipped++; continue; }
                // 与附件共用文本解码：GBK/GB18030 中文文件不再被默认 UTF-8 解成乱码入库，二进制内容直接跳过。
                if (!TextBytes.TryDecode(File.ReadAllBytes(file), out string text, out _)) { skipped++; continue; }
                string sha = Ids.Sha256(text);
                string old = _store.GetFileHash(file);
                if (old == sha) { skipped++; continue; }

                // 先把新块全部嵌入成功，再动旧块：嵌入失败时旧块保持完整，不会出现“旧块已删、新块没来”。
                var chunks = BuildChunks(text, "file", file, null);
                var (root, key, remote, dim) = EmbedEndpoint(conn, launchPort);
                var vectors = chunks.Count == 0
                    ? Array.Empty<float[]>()
                    : await _embedding.EmbedAsync(root, key, model, chunks.Select(c => c.Text).ToList(), dim, remote, ct).ConfigureAwait(false);
                for (int i = 0; i < chunks.Count; i++) chunks[i].Embedding = vectors[i];

                bool stale;
                lock (_mutationGate)
                {
                    stale = _clearEpoch != clearEpoch;
                    if (!stale)
                    {
                        _store.RemoveBySourceId(file);
                        _store.AddRange(chunks);
                    }
                }
                if (stale) { skipped++; continue; }
                pendingHashes.Add((file, sha, fi.Length));
                added += chunks.Count;
                removed++;
            }
            catch (OperationCanceledException) { throw; }
            catch (TuiError) { throw; }
            catch (Exception ex)
            {
                _log.Error(ex, $"目录索引跳过 {file}");
                skipped++;
            }
        }

        foreach (var gone in known.Where(p => !present.Contains(p)))
        {
            lock (_mutationGate) _store.RemoveBySourceId(gone);
            pendingRemovals.Add(gone);
            removed++;
        }

        // 向量库落盘成功后才提交文件哈希：此前任何一步失败重启后都会重新处理这些文件。
        // 收尾放在 _mutationGate 内并与 ClearAll 互斥：若嵌入/遍历期间索引被清空，整批结果与哈希一并放弃，
        // 避免出现“块已被清空、文件哈希却被写成最新”导致后续目录索引全部跳过的状态。
        bool droppedByClear = false;
        lock (_mutationGate)
        {
            if (_clearEpoch != clearEpoch)
            {
                droppedByClear = true;
            }
            else
            {
                _store.Save();
                foreach (var h in pendingHashes) _store.SetFileHash(h.Path, h.Sha, h.Size);
                foreach (var gone in pendingRemovals) _store.RemoveFileHash(gone);
                State.IndexedCount = _store.Count;
                State.LastIndexAt = DateTimeOffset.Now;
            }
        }
        if (droppedByClear)
        {
            _log.Info("目录索引期间索引被清空，本次结果已放弃");
            return (0, 0, skipped);
        }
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
        return id.Length <= 18 ? id : "…" + TextWidth.SafeSlice(id, id.Length - 17, 17);
    }

    /// <summary>删除同步：按 messageId 精确清理会话消息块。</summary>
    public void SyncDeleteMessage(string sessionId, string messageId)
    {
        try
        {
            int n;
            lock (_mutationGate)
            {
                BumpLocked(sessionId);
                n = _store.RemoveByMessage(sessionId, messageId);
            }
            if (n > 0) _store.Save();
            State.IndexedCount = _store.Count;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "向量块删除失败（不影响会话操作）");
        }
    }

    /// <summary>批量删除消息块：一次内存移除 + 至多一次落盘（清空/撤销/重发/压缩时替代逐条 SyncDeleteMessage）。</summary>
    public void SyncDeleteMessages(string sessionId, IEnumerable<string> messageIds)
    {
        try
        {
            int n;
            lock (_mutationGate)
            {
                BumpLocked(sessionId);
                n = _store.RemoveByMessages(sessionId, messageIds);
            }
            if (n > 0) _store.Save();
            State.IndexedCount = _store.Count;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "向量块批量删除失败（不影响会话操作）");
        }
    }

    public void SyncDeleteSource(string sourceId)
    {
        try
        {
            int n;
            lock (_mutationGate)
            {
                BumpLocked(sourceId);
                n = _store.RemoveBySourceId(sourceId);
            }
            if (n > 0) _store.Save();
            State.IndexedCount = _store.Count;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "向量块删除失败（不影响会话操作）");
        }
    }

    public void ClearAll()
    {
        lock (_mutationGate)
        {
            _clearEpoch++;
            _store.Clear();
            _store.ClearFileHashes();
        }
        _store.Save();
        State.IndexedCount = 0;
        State.LastIndexAt = null;
    }

    public string StatusSummary() =>
        !State.Enabled ? "关" : $"开 · {_store.Count} 块";
}
