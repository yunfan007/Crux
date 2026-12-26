using Crux.App;
using Crux.Intel;
using Crux.Models;
using Crux.Storage;

namespace Crux.Services;

/// <summary>
/// 会话生命周期：新建、切换、重命名、收藏、删除、清空、重置、撤销、重发、保存。
/// 所有会话 JSON 写入只能由本类在 UI 线程调用。
/// </summary>
public sealed class SessionService
{
    private readonly AppState _state;
    private readonly SessionStore _store;
    private readonly ProjectionDb _db;
    private readonly Intel.RagService _rag;
    private readonly LogService _log;
    private readonly Func<string> _defaultModel;

    public SessionService(AppState state, SessionStore store, ProjectionDb db, Intel.RagService rag, LogService log, Func<string> defaultModel)
    {
        _state = state;
        _store = store;
        _db = db;
        _rag = rag;
        _log = log;
        _defaultModel = defaultModel;
    }

    public void Attach(IEnumerable<Session> sessions)
    {
        _state.Sessions.Clear();
        // Id 是会话唯一键：加载时按 Id 去重，避免同一 Id 被后载入的会话覆盖
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions ?? Enumerable.Empty<Session>())
        {
            if (s == null || string.IsNullOrWhiteSpace(s.Id)) continue;
            if (!seen.Add(s.Id)) continue;
            SanitizeLegacyStatus(s);
            _state.Sessions.Add(s);
        }
    }

    /// <summary>
    /// 清理旧版本留在聊天流里的「历史已裁剪 N 条」系统消息。这类状态回执现在走 Toast，
    /// 老会话里仍在，加载时移除即可，不改动正文与其他系统消息。
    /// </summary>
    private static void SanitizeLegacyStatus(Session s)
    {
        if (s?.Messages == null || s.Messages.Count == 0) return;
        int dropped = s.Messages.RemoveAll(m =>
        {
            if (m == null || m.Role != "system") return false;
            string text = (m.Content ?? string.Empty).Trim();
            return text.StartsWith("历史已裁剪", StringComparison.Ordinal)
                && text.EndsWith("条", StringComparison.Ordinal)
                && text.Length <= 20;
        });
        if (dropped > 0) s.UpdatedAt = DateTimeOffset.Now;
    }

    /// <summary>新建：继承当前会话的模型、系统提示词、采样参数。</summary>
    public Session Create(string name = null, bool select = true)
    {
        var current = _state.Current;
        var session = Session.CreateNew(
            current?.ModelId ?? _defaultModel(),
            current?.Connection ?? new ConnectionSettings(),
            current?.Sampling ?? new SamplingSettings(),
            current?.SamplingName ?? "balanced",
            current?.SystemPrompt ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(name)) session.Name = name.Trim();
        _state.Sessions.Insert(0, session);
        _store.Save(session);
        if (select) SwitchTo(session);
        return session;
    }

    /// <summary>导入外部会话文件：重新分配 Id 避免覆盖，插入列表顶部并切换。</summary>
    public Session Import(Session session)
    {
        if (session == null) return null;
        string id = Ids.SessionId(DateTimeOffset.Now);
        // 同一时刻连续导入可能拿到相同 Id，冲突时追加短随机后缀，保证以 Id 为唯一键落盘
        if (_state.Sessions.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
            id += "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        session.Id = id;
        session.FilePath = null;
        session.UpdatedAt = DateTimeOffset.Now;
        ReassignMessageIds(session);
        _state.Sessions.Insert(0, session);
        _store.Save(session);
        // 导入的消息换了新 MessageId（避免与原会话在投影库 messages 主键上相撞），再逐条补进投影库，
        // 让 /stats、诊断查询在本次运行内就能看到导入内容，不必等重启全量重建。
        if (session.Messages != null)
        {
            foreach (var m in session.Messages)
                if (m != null) _db.UpsertMessage(session.Id, m);
        }
        SwitchTo(session);
        return session;
    }

    /// <summary>导入会话时给每条消息重新发号：MessageId 在投影库 messages 表里是全局主键，沿用旧号会顶掉原会话的记录。</summary>
    public static void ReassignMessageIds(Session session)
    {
        if (session?.Messages == null) return;
        var now = DateTimeOffset.Now;
        foreach (var m in session.Messages)
            if (m != null) m.MessageId = Ids.MessageId(now);
    }

    public void SwitchTo(Session session)
    {
        if (session == null) return;
        var previous = _state.Current;
        if (!ReferenceEquals(previous, session))
        {
            if (previous != null && !string.IsNullOrWhiteSpace(previous.Id))
            {
                string pid = previous.Id;
                if (_state.Input.Length > 0)
                {
                    _state.DraftInputs[pid] = _state.Input.ToString();
                    _state.DraftCursors[pid] = _state.Cursor;
                }
                else
                {
                    _state.DraftInputs.Remove(pid);
                    _state.DraftCursors.Remove(pid);
                }
                if (_state.PendingAttachment != null) _state.DraftAttachments[pid] = _state.PendingAttachment;
                else _state.DraftAttachments.Remove(pid);
            }
            // 输入区与待发附件属于发起它们的会话：换会话时清空/恢复目标会话自己的草稿，
            // 避免把 A 会话的附件和未发文字误发到 B 会话；同一会话重复 SwitchTo 不动现场。
            _state.Input.Clear();
            _state.Cursor = 0;
            _state.HistoryIndex = _state.History.Count;
            _state.PendingAttachment = null;
            if (!string.IsNullOrWhiteSpace(session.Id))
            {
                if (_state.DraftInputs.TryGetValue(session.Id, out string draft) && !string.IsNullOrEmpty(draft))
                {
                    _state.Input.Append(draft);
                    _state.Cursor = _state.DraftCursors.TryGetValue(session.Id, out int cursor)
                        ? Math.Clamp(cursor, 0, _state.Input.Length)
                        : _state.Input.Length;
                }
                if (_state.DraftAttachments.TryGetValue(session.Id, out Attachment attachment))
                    _state.PendingAttachment = attachment;
            }
        }
        _state.Current = session;
        _state.CurrentSessionId = session.Id;
        _state.ScrollOffset = 0;
        _state.SidebarGroup = "sessions";
        _state.SidebarCursor = Math.Max(0, Ordered().IndexOf(session));
        _state.ResetSessionUsage();
        _log.Info($"切换会话 {session.Id}");
    }

    public List<Session> Ordered() =>
        _state.Sessions
            .OrderByDescending(s => s.Starred)
            .ThenByDescending(s => s.UpdatedAt)
            .ToList();

    public void Save(Session session = null)
    {
        session ??= _state.Current;
        if (session == null) return;
        try
        {
            _store.Save(session);
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"会话保存失败 {session.Id}");
        }
    }

    public Message Append(Session session, string role, string content, bool save = true)
    {
        var msg = new Message
        {
            MessageId = Ids.MessageId(DateTimeOffset.Now),
            Role = role,
            Content = content ?? string.Empty,
            CreatedAt = DateTimeOffset.Now
        };
        session.Messages.Add(msg);
        if (save) Save(session);
        _db.UpsertMessage(session.Id, msg);
        return msg;
    }

    public void Rename(Session session, string name)
    {
        if (session == null || string.IsNullOrWhiteSpace(name)) return;
        session.Name = name.Trim();
        Save(session);
        _db.RenameSession(session.Id, session.Name);
    }

    public void ToggleStar(Session session)
    {
        if (session == null) return;
        session.Starred = !session.Starred;
        Save(session);
    }

    public bool Delete(Session session, out string error)
    {
        error = null;
        if (session == null) return false;
        if (_state.Sessions.Count <= 1)
        {
            error = "至少保留一个会话";
            return false;
        }
        try
        {
            _store.Delete(session);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        _rag.SyncDeleteSource(session.Id);
        _db.DeleteSession(session.Id);
        _state.Sessions.Remove(session);
        if (_state.CurrentSessionId == session.Id)
        {
            var next = Ordered().FirstOrDefault();
            if (next != null) SwitchTo(next);
        }
        // 放在 SwitchTo 之后清理，确保被删当前会话的草稿不会在切换时又被暂存回字典。
        _state.DraftInputs.Remove(session.Id);
        _state.DraftCursors.Remove(session.Id);
        _state.DraftAttachments.Remove(session.Id);
        return true;
    }

    public void ClearMessages(Session session, bool save = true)
    {
        if (session == null) return;
        // 一次移除本会话全部消息块并只落盘一次：逐条 SyncDeleteMessage 每条都会全量重写向量库。
        _rag.SyncDeleteMessages(session.Id, session.Messages.Select(m => m.MessageId));
        session.Messages.Clear();
        // 只清消息与统计，保留会话行，否则投影库里的会话会消失到下次启动重建为止。
        _db.ClearMessages(session.Id);
        if (save) Save(session);
    }

    /// <summary>
    /// 应用上下文压缩：把前 count 条旧消息替换为一条系统摘要消息（/compact 用）。
    /// 调用方需保证与生成任务互斥（生成中不执行），并校验会话内容未被并发改动。
    /// </summary>
    public Message ApplyCompaction(Session session, int count, string summary)
    {
        if (session == null || count <= 0 || count > session.Messages.Count) return null;
        var removed = session.Messages.Take(count).ToList();
        session.Messages.RemoveRange(0, count);
        foreach (var m in removed) _db.DeleteMessage(m.MessageId);
        _rag.SyncDeleteMessages(session.Id, removed.Select(m => m.MessageId));
        var msg = new Message
        {
            MessageId = Ids.MessageId(DateTimeOffset.Now),
            Role = "system",
            Content = CompactionMessage(summary),
            CreatedAt = DateTimeOffset.Now
        };
        session.Messages.Insert(0, msg);
        _db.UpsertMessage(session.Id, msg);
        Save(session);
        return msg;
    }

    /// <summary>压缩摘要的消息前缀。固定标记，便于 UI 与导出识别、也便于测试断言。</summary>
    public const string CompactionMarker = "【历史摘要】";

    public static string CompactionMessage(string summary) =>
        CompactionMarker + "\n" + (summary ?? string.Empty).Trim();

    /// <summary>重置：清消息 + 采样回均衡。</summary>
    public void Reset(Session session)
    {
        if (session == null) return;
        ClearMessages(session, save: false);
        session.Sampling = SamplingPresets.ToSettings(SamplingPresets.Get("balanced"));
        session.SamplingName = "balanced";
        Save(session);
    }

    /// <summary>撤销最后一问一答，并按 messageId 正向同步投影库与向量块。</summary>
    public bool Undo(Session session)
    {
        if (session == null || session.Messages.Count == 0) return false;
        int lastUser = session.Messages.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0) return false;
        var removed = session.Messages.Skip(lastUser).ToList();
        if (removed.Count == 0) return false;
        session.Messages.RemoveRange(lastUser, removed.Count);
        foreach (var m in removed) _db.DeleteMessage(m.MessageId);
        _rag.SyncDeleteMessages(session.Id, removed.Select(m => m.MessageId));
        Save(session);
        return true;
    }

    /// <summary>移除尾部 assistant（含其后的工具消息），用于重发最后一条提问。</summary>
    public Message PrepareRetry(Session session)
    {
        if (session == null) return null;
        int lastUser = session.Messages.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0) return null;
        var removedIds = new List<string>();
        for (int i = session.Messages.Count - 1; i > lastUser; i--)
        {
            var m = session.Messages[i];
            session.Messages.RemoveAt(i);
            _db.DeleteMessage(m.MessageId);
            removedIds.Add(m.MessageId);
        }
        if (removedIds.Count > 0) _rag.SyncDeleteMessages(session.Id, removedIds);
        Save(session);
        return session.Messages[lastUser];
    }

    public Message LastUserMessage(Session session) =>
        session?.Messages.LastOrDefault(m => m.Role == "user");

    public Message LastAssistantMessage(Session session) =>
        session?.Messages.LastOrDefault(m => m.Role == "assistant");

    public int MessageCount => _state.Current?.Messages.Count ?? 0;
}
