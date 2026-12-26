using Crux.Api;
using Crux.Core;
using Crux.Debug;
using Crux.Intel;
using Crux.Models;
using Crux.Services;
using Crux.Storage;
using Crux.Tools;

namespace Crux.App;

/// <summary>
/// 依赖容器与运行时上下文。UI、命令、浮层统一从这里取服务，避免长参数列表与隐式全局状态。
/// </summary>
public sealed class TuiContext
{
    public LaunchOptions Launch { get; init; }
    public TerminalInfo Term { get; init; }
    public Theme Theme { get; set; }
    public Glyphs Glyphs { get; init; }
    public Painter Painter { get; init; }

    public PathService Paths { get; init; }
    public LogService Log { get; init; }
    public ConfigService ConfigService { get; init; }
    public SettingsService SettingsService { get; init; }
    public SessionStore Sessions { get; init; }
    public Exporter Exporter { get; init; }
    public FactStore Facts { get; init; }

    public HttpClient Http { get; init; }
    public EndpointResolver Endpoints { get; init; }
    public ChatClient Chat { get; init; }
    public EmbeddingClient Embeddings { get; init; }
    public ModelCatalogService Models { get; init; }

    public ToolRegistry Tools { get; init; }
    public ToolExecutor ToolExec { get; init; }
    public AutoRouter Router { get; set; }
    public VectorStore Vectors { get; init; }
    public RagService Rag { get; init; }
    public ProjectionDb Db { get; init; }
    public GroundService Ground { get; init; }

    public SessionService SessionSvc { get; init; }
    public AppState State { get; init; }
    public ContextBudget Budget { get; init; }

    /// <summary>调试模式会话；正常启动为 null，所有调试入口据此判断是否可见。</summary>
    public DebugSession Debug { get; set; }

    public bool DebugActive => Debug != null;

    public TuiProjectConfig Config => ConfigService.Config;
    public TuiSettings Settings => SettingsService.Settings;
    public AutoRouterState Auto => StateRouter;
    public AutoRouterState StateRouter { get; } = new();

    public Ui.IUiHost Ui { get; set; }
    public IConfirmBroker Confirm { get; set; }
    public IToolApprovalBroker ToolApproval { get; set; }
    public Action<Toast> Toast { get; set; }
    public Action Repaint { get; set; }
    public Action Exit { get; set; }

    public string CurrentRequestId { get; set; }

    public string NewRequestId()
    {
        CurrentRequestId = "req-" + DateTimeOffset.Now.ToString("HHmmssfff");
        return CurrentRequestId;
    }

    // 无会话时返回一个稳定的默认连接对象，避免“改了新对象又被丢弃”。
    private readonly ConnectionSettings _fallbackConnection = new();

    /// <summary>当前会话使用的连接对象；无会话时回退稳定的默认连接（修改会被保留）。</summary>
    public ConnectionSettings Connection => State.Current?.Connection ?? _fallbackConnection;

    public string ApiRoot(ConnectionSettings conn = null) => Endpoints.ApiRoot(conn ?? Connection, Launch.Port);

    public string ApiKey(ConnectionSettings conn = null) => Endpoints.ResolveKey(conn ?? Connection);

    public string DisplayAddress(ConnectionSettings conn = null) => Endpoints.DisplayAddress(conn ?? Connection, Launch.Port);

    public void ShowToast(string text, ToastKind kind = ToastKind.Info)
    {
        var toast = Crux.Models.Toast.Show(text, kind);
        State.Toast = toast;
        State.ToastSeq++;
        Toast?.Invoke(toast);
    }

    /// <summary>系统消息：以弱化色写入当前会话，不触发索引。</summary>
    public Message SystemMessage(string text, bool save = true)
    {
        var session = State.Current;
        if (session == null) return null;
        var msg = new Message
        {
            MessageId = Ids.MessageId(DateTimeOffset.Now),
            Role = "system",
            Content = text,
            CreatedAt = DateTimeOffset.Now
        };
        session.Messages.Add(msg);
        Db?.UpsertMessage(session.Id, msg);
        if (save) SessionSvc.Save(session);
        return msg;
    }

    /// <summary>有效工具集：会话连接为准，Auto 配置可临时覆盖；只保留「关闭 / 全集」两态。</summary>
    public string EffectiveToolSet(string autoOverride = null)
    {
        if (!string.IsNullOrEmpty(autoOverride)) return ToolSets.Normalize(autoOverride);
        var s = State.Current;
        if (s == null) return ToolSets.All;
        return ToolSets.Normalize(string.IsNullOrEmpty(s.ToolSet) ? s.Connection.ToolSet : s.ToolSet);
    }

    public string EffectiveModelId()
    {
        var s = State.Current;
        if (s == null) return StateRouter.LockedModelId ?? "Auto";
        return s.ModelId;
    }
}
