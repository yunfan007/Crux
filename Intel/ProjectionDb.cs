using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Crux.Models;
using Crux.Storage;

namespace Crux.Intel;

/// <summary>
/// 投影库 facts.sqlite。由会话 JSON、路由记录、facts.json 派生，
/// 只读查询；JSON 是唯一事实源，本库永不反向写回。
/// </summary>
public sealed class ProjectionDb
{
    private readonly string _path;
    private readonly LogService _log;
    private readonly object _schemaGate = new();
    private volatile bool _schemaReady;

    public ProjectionDb(string path, LogService log)
    {
        _path = path;
        _log = log;
    }

    private SqliteConnection Open(bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            // 后台诊断查询与 UI 线程写入可能撞车：给锁等待留时间，而不是立刻抛 database is locked。
            DefaultTimeout = 10,
            Pooling = true
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        return conn;
    }

    public void EnsureSchema()
    {
        // 每次写消息都跑一遍 7 条 CREATE TABLE IF NOT EXISTS 是纯开销；本实例首次确认建表成功后直接放行。
        if (_schemaReady) return;
        lock (_schemaGate)
        {
            if (_schemaReady) return;
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS sessions(
  id TEXT PRIMARY KEY, name TEXT, model_id TEXT, created_at TEXT,
  updated_at TEXT, starred INTEGER, sampling_name TEXT);
CREATE TABLE IF NOT EXISTS messages(
  message_id TEXT PRIMARY KEY, session_id TEXT, role TEXT,
  content TEXT, created_at TEXT);
CREATE INDEX IF NOT EXISTS idx_msg_session ON messages(session_id);
CREATE TABLE IF NOT EXISTS model_registry(
  id TEXT PRIMARY KEY, params_b REAL, context_window INTEGER,
  capabilities TEXT, avg_latency_ms INTEGER, cost_per_1k REAL);
CREATE TABLE IF NOT EXISTS route_decisions(
  id TEXT PRIMARY KEY, task_type TEXT, chosen_model_id TEXT,
  score REAL, reason_code TEXT, at TEXT);
CREATE TABLE IF NOT EXISTS chat_stats(
  session_id TEXT PRIMARY KEY, msg_count INTEGER,
  total_tokens INTEGER, avg_latency_ms INTEGER);
CREATE TABLE IF NOT EXISTS facts(
  key TEXT PRIMARY KEY, value TEXT, source TEXT,
  confidence REAL, updated_at TEXT);";
            cmd.ExecuteNonQuery();
            _schemaReady = true;
        }
    }

    /// <summary>启动重建：清空后按会话 JSON、facts.json、模型注册表、路由记录全量写入。</summary>
    public void Rebuild(IEnumerable<Session> sessions, IEnumerable<Fact> facts, IEnumerable<ModelEntry> models, IEnumerable<RouteDecision> decisions, IEnumerable<string> indexedMessageIds = null)
    {
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var tx = conn.BeginTransaction();
            foreach (var table in new[] { "sessions", "messages", "model_registry", "route_decisions", "chat_stats", "facts" })
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = $"DELETE FROM {table}";
                del.ExecuteNonQuery();
            }

            foreach (var s in sessions ?? Enumerable.Empty<Session>())
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO sessions(id,name,model_id,created_at,updated_at,starred,sampling_name) VALUES($i,$n,$m,$c,$u,$s,$sn)";
                ins.Parameters.AddWithValue("$i", s.Id);
                ins.Parameters.AddWithValue("$n", s.Name ?? string.Empty);
                ins.Parameters.AddWithValue("$m", s.ModelId ?? string.Empty);
                ins.Parameters.AddWithValue("$c", s.CreatedAt.ToString("o"));
                ins.Parameters.AddWithValue("$u", s.UpdatedAt.ToString("o"));
                ins.Parameters.AddWithValue("$s", s.Starred ? 1 : 0);
                ins.Parameters.AddWithValue("$sn", s.SamplingName ?? "balanced");
                ins.ExecuteNonQuery();

                int count = 0, tokens = 0;
                foreach (var m in s.Messages ?? new List<Message>())
                {
                    InsertMessage(conn, tx, s.Id, m);
                    count++;
                    tokens += Crux.Services.TokenEstimator.Estimate(m.Content);
                }
                using var stat = conn.CreateCommand();
                stat.Transaction = tx;
                stat.CommandText = "INSERT OR REPLACE INTO chat_stats(session_id,msg_count,total_tokens,avg_latency_ms) VALUES($i,$c,$t,0)";
                stat.Parameters.AddWithValue("$i", s.Id);
                stat.Parameters.AddWithValue("$c", count);
                stat.Parameters.AddWithValue("$t", tokens);
                stat.ExecuteNonQuery();
            }

            foreach (var f in facts ?? Enumerable.Empty<Fact>())
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO facts(key,value,source,confidence,updated_at) VALUES($k,$v,$s,$c,$u)";
                ins.Parameters.AddWithValue("$k", f.Key);
                ins.Parameters.AddWithValue("$v", f.Value ?? string.Empty);
                ins.Parameters.AddWithValue("$s", f.Source ?? "user");
                ins.Parameters.AddWithValue("$c", f.Confidence);
                ins.Parameters.AddWithValue("$u", f.UpdatedAt.ToString("o"));
                ins.ExecuteNonQuery();
            }

            foreach (var m in models ?? Enumerable.Empty<ModelEntry>())
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO model_registry(id,params_b,context_window,capabilities,avg_latency_ms,cost_per_1k) VALUES($i,$p,$c,$cap,$l,$cost)";
                ins.Parameters.AddWithValue("$i", m.Id);
                ins.Parameters.AddWithValue("$p", m.ParamsB);
                ins.Parameters.AddWithValue("$c", m.ContextWindow);
                ins.Parameters.AddWithValue("$cap", string.Join(",", m.Capabilities ?? new List<string>()));
                ins.Parameters.AddWithValue("$l", m.AvgLatencyMs);
                ins.Parameters.AddWithValue("$cost", m.CostPer1K);
                ins.ExecuteNonQuery();
            }

            foreach (var d in decisions ?? Enumerable.Empty<RouteDecision>())
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR REPLACE INTO route_decisions(id,task_type,chosen_model_id,score,reason_code,at) VALUES($i,$t,$m,$s,$r,$a)";
                ins.Parameters.AddWithValue("$i", d.Id);
                ins.Parameters.AddWithValue("$t", d.TaskType ?? string.Empty);
                ins.Parameters.AddWithValue("$m", d.ChosenModelId ?? string.Empty);
                ins.Parameters.AddWithValue("$s", d.Score);
                ins.Parameters.AddWithValue("$r", d.ReasonCode ?? string.Empty);
                ins.Parameters.AddWithValue("$a", d.At.ToString("o"));
                ins.ExecuteNonQuery();
            }

            tx.Commit();
            _log.Info($"投影库重建完成：{sessions?.Count() ?? 0} 会话");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库重建失败（不影响主流程）");
        }
    }

    private static void InsertMessage(SqliteConnection conn, SqliteTransaction tx, string sessionId, Message m)
    {
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR REPLACE INTO messages(message_id,session_id,role,content,created_at) VALUES($i,$s,$r,$c,$a)";
        ins.Parameters.AddWithValue("$i", m.MessageId);
        ins.Parameters.AddWithValue("$s", sessionId);
        ins.Parameters.AddWithValue("$r", m.Role ?? string.Empty);
        ins.Parameters.AddWithValue("$c", m.Content ?? string.Empty);
        ins.Parameters.AddWithValue("$a", m.CreatedAt.ToString("o"));
        ins.ExecuteNonQuery();
    }

    /// <summary>会话保存时增量同步一条消息（方向：JSON → 投影库）。</summary>
    public void UpsertMessage(string sessionId, Message m)
    {
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var tx = conn.BeginTransaction();
            InsertMessage(conn, tx, sessionId, m);
            tx.Commit();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库消息同步失败（下次启动重建纠正）");
        }
    }

    public void DeleteMessage(string messageId)
    {
        try
        {
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM messages WHERE message_id=$i";
            cmd.Parameters.AddWithValue("$i", messageId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库消息删除失败");
        }
    }

    public void DeleteSession(string sessionId)
    {
        try
        {
            using var conn = Open(false);
            using var tx = conn.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM messages WHERE session_id=$i", "DELETE FROM chat_stats WHERE session_id=$i", "DELETE FROM sessions WHERE id=$i" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$i", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库会话删除失败");
        }
    }

    /// <summary>会话改名后同步投影库（/title 用）。</summary>
    public void RenameSession(string sessionId, string name)
    {
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sessions SET name=$n WHERE id=$i";
            cmd.Parameters.AddWithValue("$n", name ?? string.Empty);
            cmd.Parameters.AddWithValue("$i", sessionId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库会话改名同步失败（不影响主流程）");
        }
    }

    /// <summary>
    /// 清空会话消息但保留会话行本身（/clear 用）。早期实现直接 DeleteSession，
    /// 把 sessions 与 chat_stats 行一起删了，投影库里会话就"消失"到下次重启重建为止。
    /// </summary>
    public void ClearMessages(string sessionId)
    {
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM messages WHERE session_id=$i";
                del.Parameters.AddWithValue("$i", sessionId);
                del.ExecuteNonQuery();
            }
            using (var stat = conn.CreateCommand())
            {
                stat.Transaction = tx;
                stat.CommandText = "INSERT OR REPLACE INTO chat_stats(session_id,msg_count,total_tokens,avg_latency_ms) VALUES($i,0,0,0)";
                stat.Parameters.AddWithValue("$i", sessionId);
                stat.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库会话清空失败（下次启动重建纠正）");
        }
    }

    /// <summary>路由决策落投影库：/route info 与 /t sql 查 route_decisions 之前这张表一直是空的。</summary>
    public void UpsertRouteDecision(RouteDecision d)
    {
        if (d == null || string.IsNullOrEmpty(d.Id)) return;
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO route_decisions(id,task_type,chosen_model_id,score,reason_code,at) VALUES($i,$t,$m,$s,$r,$a)";
            cmd.Parameters.AddWithValue("$i", d.Id);
            cmd.Parameters.AddWithValue("$t", d.TaskType ?? string.Empty);
            cmd.Parameters.AddWithValue("$m", d.ChosenModelId ?? string.Empty);
            cmd.Parameters.AddWithValue("$s", d.Score);
            cmd.Parameters.AddWithValue("$r", d.ReasonCode ?? string.Empty);
            cmd.Parameters.AddWithValue("$a", d.At.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库路由决策同步失败（不影响主流程）");
        }
    }

    public void UpsertFact(Fact fact)
    {
        try
        {
            EnsureSchema();
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO facts(key,value,source,confidence,updated_at) VALUES($k,$v,$s,$c,$u)";
            cmd.Parameters.AddWithValue("$k", fact.Key);
            cmd.Parameters.AddWithValue("$v", fact.Value ?? string.Empty);
            cmd.Parameters.AddWithValue("$s", fact.Source ?? "user");
            cmd.Parameters.AddWithValue("$c", fact.Confidence);
            cmd.Parameters.AddWithValue("$u", fact.UpdatedAt.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库事实同步失败");
        }
    }

    public void DeleteFact(string key)
    {
        try
        {
            using var conn = Open(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM facts WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "投影库事实删除失败");
        }
    }

    public sealed class QueryResult
    {
        public List<string> Columns { get; } = new();
        public List<string[]> Rows { get; } = new();
        public string Error { get; set; }
        public bool Ok => Error == null;
    }

    /// <summary>执行只读 SELECT：2 秒超时、最多 100 行。</summary>
    public QueryResult Query(string sql, int maxRows = 100)
    {
        var result = new QueryResult();
        try
        {
            using var conn = Open(true);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 2;
            using var reader = cmd.ExecuteReader();
            for (int i = 0; i < reader.FieldCount; i++) result.Columns.Add(reader.GetName(i));
            while (reader.Read() && result.Rows.Count < maxRows)
            {
                var row = new string[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                    row[i] = reader.IsDBNull(i) ? "NULL" : reader.GetValue(i)?.ToString() ?? string.Empty;
                result.Rows.Add(row);
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        return result;
    }
}

/// <summary>
/// Text2SQL。规则模板生成只读 SELECT，并对表名/列名做白名单校验；
/// 禁止 DDL/DML、多语句与注释注入。生成不出合法语句时返回 null，由调用方降级。
/// </summary>
public static class Text2Sql
{
    private static readonly string[] AllowedTables = { "sessions", "messages", "model_registry", "route_decisions", "chat_stats", "facts" };

    private static readonly Dictionary<string, string[]> AllowedColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sessions"] = new[] { "id", "name", "model_id", "created_at", "updated_at", "starred", "sampling_name" },
        ["messages"] = new[] { "message_id", "session_id", "role", "content", "created_at" },
        ["model_registry"] = new[] { "id", "params_b", "context_window", "capabilities", "avg_latency_ms", "cost_per_1k" },
        ["route_decisions"] = new[] { "id", "task_type", "chosen_model_id", "score", "reason_code", "at" },
        ["chat_stats"] = new[] { "session_id", "msg_count", "total_tokens", "avg_latency_ms" },
        ["facts"] = new[] { "key", "value", "source", "confidence", "updated_at" }
    };

    /// <summary>按问题特征生成 SELECT；无法生成返回 null（转换失败降级）。</summary>
    public static string Generate(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return null;
        string q = question.ToLowerInvariant();

        if (Regex.IsMatch(q, @"(几个|多少|数量).*(会话|对话)|(会话|对话).*(几个|多少)"))
            return "SELECT COUNT(*) AS session_count FROM sessions";
        if (Regex.IsMatch(q, @"(几条|多少|数量).*(消息)|(消息).*(几条|多少)"))
            return "SELECT COUNT(*) AS message_count FROM messages";
        if (Regex.IsMatch(q, @"(哪些|列出|列表).*(模型)|(模型).*(哪些|列表)"))
            return "SELECT id, params_b, context_window FROM model_registry ORDER BY id LIMIT 50";
        if (Regex.IsMatch(q, @"(事实|项目代号|配置项)"))
            return "SELECT key, value, source FROM facts ORDER BY key LIMIT 50";
        if (Regex.IsMatch(q, @"(最近|最新).*(会话|对话)"))
            return "SELECT name, updated_at FROM sessions ORDER BY updated_at DESC LIMIT 1";
        if (Regex.IsMatch(q, @"(路由|决策)"))
            return "SELECT task_type, chosen_model_id, at FROM route_decisions ORDER BY at DESC LIMIT 5";
        if (Regex.IsMatch(q, @"(最多|最长|最大).*(会话|对话)") || Regex.IsMatch(q, @"(会话).*(消息最多)"))
            return "SELECT session_id, msg_count FROM chat_stats ORDER BY msg_count DESC LIMIT 1";
        return null;
    }

    /// <summary>
    /// 语句校验：仅单条 SELECT、无注释、表与列全部在白名单内。
    /// 返回 null 表示通过，否则返回拒绝原因（对应 E6001）。
    /// </summary>
    public static string Validate(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return "空语句";
        string s = sql.Trim();
        if (!s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) return "仅允许 SELECT";
        // 先把单引号字符串字面量整体屏蔽成空字面量 ''，后续注释/分号/关键字/表名列名检查都只看字面量之外的代码。
        // 之前直接在原文上跑正则，WHERE name='hello' 会把 hello 误判成非法列名，字面量里的 "--"、";" 或 "update" 也会被误拒。
        string masked = MaskStringLiterals(s, out string literalError);
        if (masked == null) return literalError;
        if (masked.Contains("--") || masked.Contains("/*") || masked.Contains("*/")) return "禁止注释注入";
        string body = masked.TrimEnd();
        if (body.EndsWith(";")) body = body.Substring(0, body.Length - 1);
        if (body.Contains(";")) return "禁止多语句";
        if (Regex.IsMatch(body, @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|REPLACE|ATTACH|PRAGMA|VACUUM|TRUNCATE)\b", RegexOptions.IgnoreCase))
            return "禁止 DDL/DML";

        foreach (Match m in Regex.Matches(body, @"\bFROM\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase))
        {
            string table = m.Groups[1].Value;
            if (!AllowedTables.Contains(table, StringComparer.OrdinalIgnoreCase))
                return $"表 {table} 不在白名单";
        }

        // 列名校验：先剔除 AS 别名（别名不参与白名单判定），再检查裸标识符
        string forColumns = Regex.Replace(body, @"\bAS\s+[A-Za-z_][A-Za-z0-9_]*", " ", RegexOptions.IgnoreCase);
        foreach (Match m in Regex.Matches(forColumns, @"\b([A-Za-z_][A-Za-z0-9_]*)\b"))
        {
            string token = m.Groups[1].Value;
            if (IsKeyword(token)) continue;
            if (AllowedTables.Contains(token, StringComparer.OrdinalIgnoreCase)) continue;
            if (AllowedColumns.Values.Any(cols => cols.Contains(token, StringComparer.OrdinalIgnoreCase))) continue;
            return $"列 {token} 不在白名单";
        }
        return null;
    }

    /// <summary>
    /// 把 SQL 单引号字符串字面量替换成 ''（SQLite 用连续两个单引号转义一个单引号）。
    /// 未闭合的字面量直接返回 null 与错误文案，避免半截字符串绕过后续校验。
    /// </summary>
    private static string MaskStringLiterals(string sql, out string error)
    {
        error = null;
        var sb = new StringBuilder(sql.Length);
        bool inString = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char ch = sql[i];
            if (!inString)
            {
                if (ch == '\'')
                {
                    inString = true;
                    sb.Append('\'');
                }
                else
                {
                    sb.Append(ch);
                }
                continue;
            }
            if (ch == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                    continue;
                }
                inString = false;
                sb.Append('\'');
            }
        }
        if (inString)
        {
            error = "字符串字面量未闭合";
            return null;
        }
        return sb.ToString();
    }

    private static bool IsKeyword(string token)
    {
        string[] keywords = { "SELECT", "FROM", "WHERE", "ORDER", "BY", "LIMIT", "AS", "AND", "OR", "NOT", "DESC", "ASC", "COUNT", "SUM", "AVG", "MAX", "MIN", "GROUP", "HAVING", "LIKE", "OFFSET", "DISTINCT", "NULL", "IS", "IN" };
        return keywords.Any(k => k.Equals(token, StringComparison.OrdinalIgnoreCase));
    }
}
