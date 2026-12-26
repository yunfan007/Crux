namespace Crux.Models;

/// <summary>Auto 路由偏好。</summary>
public sealed class RouterPreferences
{
    public int LatencyBudgetMs { get; set; } = 5000;
    public double CostWeight { get; set; } = 1.0;
    public bool LocalFirst { get; set; } = true;
    public List<string> ExcludeIds { get; set; } = new();
    public string Classifier { get; set; } = "rules";

    public RouterPreferences Clone() => new()
    {
        LatencyBudgetMs = LatencyBudgetMs,
        CostWeight = CostWeight,
        LocalFirst = LocalFirst,
        ExcludeIds = new List<string>(ExcludeIds),
        Classifier = Classifier
    };
}

/// <summary>自动路由状态。</summary>
public sealed class AutoRouterState
{
    public bool Enabled { get; set; }
    public string LockedModelId { get; set; }
    public RouterPreferences Preferences { get; set; } = new();
    public RouteDecision LastDecision { get; set; }
    public List<string> FallbackTrail { get; set; } = new();
}

/// <summary>RAG 状态。indexedCount/lastIndexAt 为运行时量，不写入设置文件。</summary>
public sealed class RagState
{
    public bool Enabled { get; set; }
    public string EmbeddingModel { get; set; } = string.Empty;
    public int Dim { get; set; } = 1024;
    public int ChunkSize { get; set; } = 512;
    public int Overlap { get; set; } = 64;
    public int TopK { get; set; } = 5;
    public double Threshold { get; set; } = 0.35;
    public int Budget { get; set; } = 2048;
    public int IndexedCount { get; set; }
    public DateTimeOffset? LastIndexAt { get; set; }
    public string LastError { get; set; }
}

/// <summary>事实锚定状态。</summary>
public sealed class GroundState
{
    public bool Enabled { get; set; }
    public bool SqlEnabled { get; set; } = true;
    public bool RagEnabled { get; set; } = true;
    public string FusionMode { get; set; } = FusionModes.SqlFirst;
    public double ConfidenceThreshold { get; set; } = 0.6;
    public bool VerifyEnabled { get; set; } = true;
    public List<GroundFact> LastFacts { get; set; } = new();
    public List<string> LastWarnings { get; set; } = new();
}

/// <summary>上下文预算。事实块预算为固定常量，不提供 UI 入口。</summary>
public sealed class ContextBudget
{
    public int ReservedForReply { get; set; } = 1024;
    public int MaxInjected { get; set; } = 3072;
    public int RagShare { get; set; } = 2048;
    public int FactShare { get; set; } = 1024;
}

/// <summary>
/// UI 状态文件 llama-tui.settings.json。所有字段可缺省回退默认。
/// </summary>
public sealed class TuiSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string LastSessionId { get; set; } = string.Empty;
    public string SidebarGroup { get; set; } = "sessions";
    public string ThemeName { get; set; } = "midnight";
    public bool ShowSidebar { get; set; } = true;
    public bool ShowRightRail { get; set; } = true;
    public bool Typewriter { get; set; } = true;
    public bool SilentToolExec { get; set; } = true;
    public bool ShowResponseTime { get; set; } = true;
    public bool ToolHintOnSession { get; set; }
    public int TypewriterCps { get; set; } = 120;
    public double SmallThinkThresholdB { get; set; } = 2;
    public bool AutoEnabled { get; set; }
    public List<CachedModel> CachedModels { get; set; } = new();
    public RouterPreferences Auto { get; set; } = new();
    public RagState Rag { get; set; } = new();
    public GroundState Ground { get; set; } = new();
}

public sealed class CachedModel
{
    public string Id { get; set; }
    public string Source { get; set; } = ModelSources.Server;
    public DateTimeOffset RetrievedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>项目配置 router.config.json 的 tui 节。</summary>
public sealed class TuiProjectConfig
{
    public int Port { get; set; } = 8080;
    public string Host { get; set; } = "127.0.0.1";
    public int ContextWindow { get; set; } = 32768;
    public string ToolRoot { get; set; } = string.Empty;
    public int MaxInjected { get; set; } = 3072;
    public int FactShare { get; set; } = 1024;
    public string Editor { get; set; } = string.Empty;
}

/// <summary>命令行参数。</summary>
public sealed class LaunchOptions
{
    public string ConfigFile { get; set; }
    public string ModelDir { get; set; }
    public string Model { get; set; }
    public string Sampling { get; set; }
    public string Theme { get; set; }
    public int Port { get; set; }
    /// <summary>命令行 -HostAddress 显式指定时才有值；为空表示沿用 router.config.json 的 host。</summary>
    public string HostAddress { get; set; }
    /// <summary>-Editor 显式指定时覆盖配置里的编辑器；null 表示未指定（"auto" 也视为未指定）。</summary>
    public string Editor { get; set; }
    public bool SkipSetup { get; set; }
    public bool ResetSetup { get; set; }
    public bool NoSplash { get; set; }
    public bool NoSidebar { get; set; }
    /// <summary>跳过交互实例互斥锁，允许同时开多个窗口（默认只允许一个，防止互相覆盖设置与会话文件）。</summary>
    public bool MultiInstance { get; set; }
    public List<string> Headless { get; } = new();
    public bool HeadlessMode => Headless.Count > 0;
    public bool Dump { get; set; }
    public int DumpWidth { get; set; }
    public int DumpHeight { get; set; }
    public bool Demo { get; set; }
    public string DumpOverlay { get; set; }
    /// <summary>纯函数自检：不起界面、不连网络，只跑解析/风险/工具与提示词的断言。</summary>
    public bool SelfTest { get; set; }

    /// <summary>调试模式（内部）：/TestMode 只是请求，是否放行由 Authorization 文件校验决定。</summary>
    public bool TestMode { get; set; }
    /// <summary>调试模式下走批处理：执行用例后直接退出，适合 CI 或远程跑批。</summary>
    public bool TestBatch { get; set; }
    public string TestCases { get; set; }
    public string TestModel { get; set; }
    public string TestTag { get; set; }
    /// <summary>批处理时统一覆盖系统提示（A/B 对比提示词用）。</summary>
    public string TestSystem { get; set; }
    /// <summary>批处理时显式放行的中危工具（逗号分隔），高危不受影响。</summary>
    public string TestAllowTools { get; set; }
    public int TestConcurrency { get; set; } = 1;
    public int TestTimeoutSec { get; set; } = 120;
    public bool TestStopOnFail { get; set; }
    public bool TestQuiet { get; set; }
    public bool NoWorkbench { get; set; }
    /// <summary>解析阶段收集的参数问题，启动时统一提示，避免"参数写错了但静默忽略"。</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>需要接管整屏的交互模式；自检、快照、批处理都只往标准输出写文本。</summary>
    public bool Interactive => !SelfTest && !Dump && !HeadlessMode && !(TestMode && TestBatch);
}

/// <summary>附件（待发送）。</summary>
public sealed class Attachment
{
    public string Path { get; set; }
    public string Name { get; set; }
    public string Content { get; set; }
    public string SourceId { get; set; }
    public int Tokens { get; set; }

    /// <summary>拼成发送正文的固定格式。</summary>
    public string ToPromptBlock() =>
        $"以下是文件 \"{Name}\" 的内容：\n\n```\n{Content}\n```\n\n";
}

/// <summary>Toast 提示（非模态）。</summary>
public sealed class Toast
{
    public string Text { get; init; }
    public ToastKind Kind { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }

    public static Toast Show(string text, ToastKind kind = ToastKind.Info, int ms = 2400) =>
        new() { Text = text, Kind = kind, ExpiresAt = DateTimeOffset.Now.AddMilliseconds(ms) };
}

public enum ToastKind
{
    Ok,
    Info,
    Warn,
    Error
}
