using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Crux.Models;
using Crux.Storage;

namespace Crux.Intel;

/// <summary>
/// 本地向量库。向量存 index.bin，元数据存 meta.sqlite；
/// 内存常驻、磁盘异步落盘。文件损坏或维度变化一律抛 E5001 并标记索引失效。
/// </summary>
public sealed class VectorStore
{
    private const string Magic = "TRV1";
    private const int FormatVersion = 1;
    private readonly string _indexPath;
    private readonly string _metaPath;
    private readonly LogService _log;
    private readonly List<DocumentChunk> _chunks = new();
    private readonly object _gate = new();
    private readonly object _saveGate = new();

    public bool Invalid { get; private set; }
    public string LastError { get; private set; }
    public int Dim { get; private set; }
    public int Count { get { lock (_gate) return _chunks.Count; } }

    public VectorStore(string indexFilePath, string metaFilePath, LogService log)
    {
        _indexPath = indexFilePath;
        _metaPath = metaFilePath;
        _log = log;
    }

    public string MetaConnectionString => new SqliteConnectionStringBuilder { DataSource = _metaPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();

    /// <summary>载入元数据与向量；任何不一致都降级为空索引，不阻断启动。</summary>
    public void Load(int expectedDim)
    {
        Dim = expectedDim > 0 ? expectedDim : 1024;
        Invalid = false;
        LastError = null;
        lock (_gate) _chunks.Clear();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_metaPath) ?? ".");
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);

            var meta = new List<DocumentChunk>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id,source,source_id,message_id,text,tokens,sha256,created_at,updated_at FROM chunks ORDER BY rowid";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    meta.Add(new DocumentChunk
                    {
                        Id = r.GetString(0),
                        Source = r.GetString(1),
                        SourceId = r.IsDBNull(2) ? null : r.GetString(2),
                        MessageId = r.IsDBNull(3) ? null : r.GetString(3),
                        Text = r.GetString(4),
                        Tokens = r.GetInt32(5),
                        CreatedAt = ParseTime(r.GetString(7)),
                        UpdatedAt = ParseTime(r.GetString(8))
                    });
                }
            }

            // 落盘版本戳：index.bin 文件头与 SQLite kv 表同时写入同一个随机 64 位值。
            // 若 SQLite 事务已提交但向量文件替换失败/进程崩溃，下次载入会发现两者不一致并明确判为失效，
            // 而不是在“条数恰好相同”时把旧向量按顺序套到新文本上，产生静默错配的检索结果。
            string metaStamp = null;
            using (var stampCmd = conn.CreateCommand())
            {
                stampCmd.CommandText = "SELECT value FROM kv WHERE key='index_stamp'";
                metaStamp = stampCmd.ExecuteScalar() as string;
            }

            if (!File.Exists(_indexPath))
            {
                if (meta.Count > 0) throw TuiError.Index("向量文件缺失，索引需要重建");
                lock (_gate) _chunks.AddRange(meta);
                return;
            }

            using var fs = File.OpenRead(_indexPath);
            using var br = new BinaryReader(fs, Encoding.ASCII);
            string magic = Encoding.ASCII.GetString(br.ReadBytes(4));
            uint version = br.ReadUInt32();
            uint dim = br.ReadUInt32();
            uint count = br.ReadUInt32();
            ulong headerStamp = br.ReadUInt64();

            if (magic != Magic || version != FormatVersion)
                throw TuiError.Index("向量文件头校验失败，索引需要重建");
            // 旧版索引文件与 kv 都还没有版本戳（0 / 缺省），按兼容口径接受；
            // 只要任意一侧带了戳，就必须两侧一致且非零。
            bool hasMetaStamp = !string.IsNullOrEmpty(metaStamp);
            if (hasMetaStamp || headerStamp != 0)
            {
                if (!hasMetaStamp || !ulong.TryParse(metaStamp, out ulong metaStampValue) || metaStampValue == 0 || metaStampValue != headerStamp)
                    throw TuiError.Index("向量文件与元数据版本不一致，索引需要重建");
            }
            if (count != meta.Count)
                throw TuiError.Index($"向量条数与元数据不一致（{count} vs {meta.Count}）");
            if (expectedDim > 0 && dim != (uint)expectedDim)
                throw TuiError.Index($"向量维度变化（存档 {dim}，当前 {expectedDim}）");
            Dim = (int)dim;

            for (int i = 0; i < count; i++)
            {
                var vec = new float[Dim];
                for (int d = 0; d < Dim; d++) vec[d] = br.ReadSingle();
                meta[i].Embedding = vec;
            }

            lock (_gate) _chunks.AddRange(meta);
            _log.Info($"向量索引载入：{meta.Count} 块 · dim={Dim}");
        }
        catch (TuiError ex)
        {
            Invalid = true;
            LastError = ex.Code + " " + ex.Message;
            lock (_gate) _chunks.Clear();
            _log.Error(ex, "向量索引载入失败");
        }
        catch (Exception ex)
        {
            Invalid = true;
            LastError = "E5001 " + ex.Message;
            lock (_gate) _chunks.Clear();
            _log.Error(ex, "向量索引载入异常");
        }
    }

    private static DateTimeOffset ParseTime(string text) =>
        DateTimeOffset.TryParse(text, out var v) ? v : DateTimeOffset.Now;

    private void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS chunks(
  id TEXT PRIMARY KEY, source TEXT, source_id TEXT, message_id TEXT,
  text TEXT, tokens INTEGER, sha256 TEXT, created_at TEXT, updated_at TEXT);
CREATE INDEX IF NOT EXISTS idx_chunks_source ON chunks(source, source_id);
CREATE INDEX IF NOT EXISTS idx_chunks_msg ON chunks(message_id);
CREATE TABLE IF NOT EXISTS files(
  path TEXT PRIMARY KEY, sha256 TEXT, size INTEGER, scanned_at TEXT);
CREATE TABLE IF NOT EXISTS kv(
  key TEXT PRIMARY KEY, value TEXT);";
        cmd.ExecuteNonQuery();
    }

    /// <summary>整体落盘：先写临时向量文件与 SQLite 元数据，最后原子替换 index.bin，保证不成半截状态。</summary>
    public void Save()
    {
        // 串行化落盘：后台索引与 UI 线程的删消息、/rag 操作可能同时触发 Save，共用同一 tmp 文件会互相踩。
        lock (_saveGate) SaveCore();
    }

    private void SaveCore()
    {
        List<DocumentChunk> snapshot;
        lock (_gate) snapshot = _chunks.ToList();
        string tmp = _indexPath + ".tmp";
        try
        {
            Span<byte> stampBytes = stackalloc byte[8];
            ulong stamp;
            do
            {
                RandomNumberGenerator.Fill(stampBytes);
                stamp = BitConverter.ToUInt64(stampBytes);
            } while (stamp == 0);

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.ASCII))
            {
                bw.Write(Encoding.ASCII.GetBytes(Magic));
                bw.Write((uint)FormatVersion);
                bw.Write((uint)Dim);
                bw.Write((uint)snapshot.Count);
                bw.Write(stamp);
                foreach (var c in snapshot)
                {
                    var vec = c.Embedding ?? new float[Dim];
                    for (int d = 0; d < Dim; d++) bw.Write(d < vec.Length ? vec[d] : 0f);
                }
            }
            // 先提交 SQLite 元数据，再原子替换向量文件；避免旧文件已删而新文件未就位
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM chunks";
                del.ExecuteNonQuery();
            }
            foreach (var c in snapshot)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"INSERT INTO chunks(id,source,source_id,message_id,text,tokens,sha256,created_at,updated_at)
VALUES($id,$source,$src,$msg,$text,$tokens,$sha,$created,$updated)";
                ins.Parameters.AddWithValue("$id", c.Id);
                ins.Parameters.AddWithValue("$source", c.Source ?? string.Empty);
                ins.Parameters.AddWithValue("$src", (object)c.SourceId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$msg", (object)c.MessageId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$text", c.Text ?? string.Empty);
                ins.Parameters.AddWithValue("$tokens", c.Tokens);
                ins.Parameters.AddWithValue("$sha", Ids.Sha256(c.Text ?? string.Empty));
                ins.Parameters.AddWithValue("$created", c.CreatedAt.ToString("o"));
                ins.Parameters.AddWithValue("$updated", c.UpdatedAt.ToString("o"));
                ins.ExecuteNonQuery();
            }
            using (var kv = conn.CreateCommand())
            {
                kv.Transaction = tx;
                kv.CommandText = @"INSERT INTO kv(key,value) VALUES('index_stamp',$v)
ON CONFLICT(key) DO UPDATE SET value=$v";
                kv.Parameters.AddWithValue("$v", stamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
                kv.ExecuteNonQuery();
            }
            tx.Commit();

            // overwrite:true 由文件系统原子替换，无需先 Delete 旧文件
            File.Move(tmp, _indexPath, overwrite: true);
            Invalid = false;
            LastError = null;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不掩盖原始错误 */ }
            LastError = "E5001 " + ex.Message;
            _log.Error(ex, "向量库落盘失败");
            throw TuiError.Index("向量库落盘失败：" + ex.Message);
        }
    }

    public void AddRange(IEnumerable<DocumentChunk> chunks)
    {
        lock (_gate) _chunks.AddRange(chunks);
    }

    public IReadOnlyList<DocumentChunk> Snapshot()
    {
        lock (_gate) return _chunks.ToList();
    }

    public int RemoveByMessage(string sessionId, string messageId)
    {
        lock (_gate)
        {
            int removed = _chunks.RemoveAll(c => c.Source == "session"
                && string.Equals(c.SourceId, sessionId, StringComparison.Ordinal)
                && string.Equals(c.MessageId, messageId, StringComparison.Ordinal));
            return removed;
        }
    }

    /// <summary>
    /// 按消息 Id 批量移除会话块：一次加锁完成，调用方随后只落盘一次。
    /// 逐条 RemoveByMessage + Save 会在清空/撤销/压缩时触发 O(n²) 次向量库全量重写。
    /// </summary>
    public int RemoveByMessages(string sessionId, IEnumerable<string> messageIds)
    {
        var ids = new HashSet<string>(messageIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        if (ids.Count == 0) return 0;
        lock (_gate)
        {
            return _chunks.RemoveAll(c => c.Source == "session"
                && string.Equals(c.SourceId, sessionId, StringComparison.Ordinal)
                && c.MessageId != null && ids.Contains(c.MessageId));
        }
    }

    public int RemoveBySourceId(string sourceId)
    {
        lock (_gate) return _chunks.RemoveAll(c => string.Equals(c.SourceId, sourceId, StringComparison.Ordinal));
    }

    public void Clear()
    {
        lock (_gate) _chunks.Clear();
    }

    /// <summary>检索：余弦相似度 + 阈值过滤；重排序由调用方按时间衰减与来源权重完成。</summary>
    public List<(DocumentChunk Chunk, double Score)> Search(float[] query, int topK, double threshold, int dim)
    {
        var result = new List<(DocumentChunk, double)>();
        if (query == null) return result;
        if (dim > 0 && query.Length != dim)
            throw TuiError.Index($"查询向量维度 {query.Length} 与索引维度 {dim} 不一致");
        List<DocumentChunk> snapshot;
        lock (_gate) snapshot = _chunks.ToList();
        foreach (var c in snapshot)
        {
            if (c.Embedding == null) continue;
            if (dim > 0 && c.Embedding.Length != dim)
                throw TuiError.Index($"向量块 {c.Id} 维度 {c.Embedding.Length} 与索引维度 {dim} 不一致");
            if (c.Embedding.Length != query.Length) continue; // dim 未指定时仍防止索引越界
            double sim = 0;
            for (int i = 0; i < query.Length; i++) sim += c.Embedding[i] * query[i];
            if (sim < threshold) continue;
            result.Add((c, sim));
        }
        return result.OrderByDescending(x => x.Item2).Take(Math.Max(1, topK)).ToList();
    }

    public string GetFileHash(string path)
    {
        try
        {
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT sha256 FROM files WHERE path=$p";
            cmd.Parameters.AddWithValue("$p", path);
            var v = cmd.ExecuteScalar();
            return v as string;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "读取文件哈希失败");
            return null;
        }
    }

    public void SetFileHash(string path, string sha, long size)
    {
        try
        {
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO files(path,sha256,size,scanned_at) VALUES($p,$s,$z,$t)
ON CONFLICT(path) DO UPDATE SET sha256=$s,size=$z,scanned_at=$t";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$s", sha);
            cmd.Parameters.AddWithValue("$z", size);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "写入文件哈希失败");
        }
    }

    public void RemoveFileHash(string path)
    {
        try
        {
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM files WHERE path=$p";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "删除文件哈希失败");
        }
    }

    /// <summary>
    /// 清空全部目录文件哈希。清空整个索引时必须一并清掉，否则持久化在 files 表里的旧哈希会让
    /// 下一次 /rag dir 误以为文件都“没变化”而全部跳过，目录内容再也重建不回来。
    /// </summary>
    public void ClearFileHashes()
    {
        try
        {
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM files";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "清空文件哈希失败");
        }
    }

    public List<string> IndexedFilePaths()
    {
        var list = new List<string>();
        try
        {
            using var conn = new SqliteConnection(MetaConnectionString);
            conn.Open();
            EnsureSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT path FROM files";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "读取已索引文件列表失败");
        }
        return list;
    }
}
