using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Crux.Models;

/// <summary>
/// 工具集取值：只有「关闭 / 全集」两态。
/// 早期版本按 off→teaching→full 分三档，实测小模型在精简集里照样不会调用，
/// 分档只增加解释成本，故 v7 起收敛为两态；旧值统一归并为 all。
/// </summary>
public static class ToolSets
{
    public const string Off = "off";
    public const string All = "all";

    public static readonly string[] Cycle = { Off, All };

    /// <summary>旧配置兼容：teaching/full/on/true 一律视为全集，none/off/false/0 视为关闭。</summary>
    public static string Normalize(string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return All;
        return v.Trim().ToLowerInvariant() switch
        {
            "off" or "none" or "false" or "0" => Off,
            _ => All
        };
    }

    public static string Next(string current) => Normalize(current) == Off ? All : Off;

    public static string Label(string v) => Normalize(v) == Off ? "关闭" : "全集";

    public static bool IsOn(string v) => Normalize(v) != Off;
}

public static class ToolPolicies
{
    public const string Ask = "ask";
    public const string Auto = "auto";

    public static string Next(string current) => current == Ask ? Auto : Ask;

    public static string Label(string v) => v == Auto ? "全部自动执行" : "危险操作先询问";
}

public static class ThinkingModes
{
    public const string Auto = "auto";
    public const string Off = "off";
    public const string On = "on";

    public static readonly string[] Cycle = { Auto, Off, On };

    public static string Next(string current)
    {
        int i = Array.IndexOf(Cycle, current);
        return Cycle[(i + 1 + Cycle.Length) % Cycle.Length];
    }

    public static string Label(string v) => v switch
    {
        Off => "关闭",
        On => "开启",
        _ => "自动"
    };
}

public static class FusionModes
{
    public const string SqlFirst = "sql-first";
    public const string RagFirst = "rag-first";
    public const string Weighted = "weighted";

    public static readonly string[] Cycle = { SqlFirst, RagFirst, Weighted };

    public static string Next(string current)
    {
        int i = Array.IndexOf(Cycle, current);
        return Cycle[(i + 1 + Cycle.Length) % Cycle.Length];
    }
}

/// <summary>连接配置对象。</summary>
public sealed class ConnectionSettings
{
    public string Mode { get; set; } = "local";
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Thinking { get; set; } = ThinkingModes.Auto;
    public int TimeoutMin { get; set; } = 30;
    public string ExtraJson { get; set; } = string.Empty;
    public string ToolSet { get; set; } = ToolSets.All;
    public string ToolPolicy { get; set; } = ToolPolicies.Ask;
    public int LocalPort { get; set; }

    public ConnectionSettings Clone() => new()
    {
        Mode = Mode,
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        Model = Model,
        Thinking = Thinking,
        TimeoutMin = TimeoutMin,
        ExtraJson = ExtraJson,
        ToolSet = ToolSet,
        ToolPolicy = ToolPolicy,
        LocalPort = LocalPort
    };

    public string ModeLabel => Mode == "remote" ? "远程 API" : "内置可选端点";
}

/// <summary>采样参数对象。</summary>
public sealed class SamplingSettings
{
    public double Temp { get; set; } = 0.7;
    public double TopP { get; set; } = 0.95;
    public int TopK { get; set; } = 40;
    public double MinP { get; set; } = 0.05;
    public double RepeatPenalty { get; set; } = 1.15;
    public int MaxTokens { get; set; } = -1;

    public SamplingSettings Clone() => new()
    {
        Temp = Temp,
        TopP = TopP,
        TopK = TopK,
        MinP = MinP,
        RepeatPenalty = RepeatPenalty,
        MaxTokens = MaxTokens
    };

    public bool SameAs(SamplingSettings o) =>
        o != null &&
        Math.Abs(Temp - o.Temp) < 0.0001 && Math.Abs(TopP - o.TopP) < 0.0001 &&
        TopK == o.TopK && Math.Abs(MinP - o.MinP) < 0.0001 &&
        Math.Abs(RepeatPenalty - o.RepeatPenalty) < 0.0001 && MaxTokens == o.MaxTokens;

    public string Summary() => $"T{Temp:0.00} · P{TopP:0.00} · K{TopK} · M{MinP:0.00}";
}

/// <summary>assistant 消息携带的工具调用。</summary>
public sealed class ToolCall
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Arguments { get; set; }

    public ToolCall() { }

    public ToolCall(string id, string name, string arguments)
    {
        Id = id;
        Name = name;
        Arguments = arguments;
    }
}

/// <summary>消息对象。</summary>
public sealed class Message
{
    public string MessageId { get; set; }
    public string Role { get; set; }
    public string Content { get; set; } = string.Empty;
    /// <summary>推理模型的思考过程（reasoning_content），与正文分开展示。</summary>
    public string Reasoning { get; set; } = string.Empty;
    public List<ToolCall> ToolCalls { get; set; }
    public string ToolCallId { get; set; }
    public string ToolName { get; set; }
    public bool Ok { get; set; } = true;
    public bool Error { get; set; }
    public bool Silent { get; set; }
    public bool Interrupted { get; set; }
    public string RouteDecisionId { get; set; }
    public bool GroundWarning { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>本地渲染用：该消息是否已参与索引，避免重复索引。</summary>
    [JsonIgnore] public bool Indexed { get; set; }

    /// <summary>本地渲染用：本次回复总耗时与首字延迟，不落盘。</summary>
    [JsonIgnore] public int ResponseMs { get; set; }

    [JsonIgnore] public int TtftMs { get; set; }

    public bool IsTool => Role == "tool";
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
    public bool IsSystem => Role == "system";
}

/// <summary>会话对象。</summary>
public sealed class Session
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; }
    public string Name { get; set; }
    public string ModelId { get; set; } = "Auto";
    public ConnectionSettings Connection { get; set; } = new();
    public string ToolSet { get; set; } = ToolSets.All;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public bool Starred { get; set; }
    public string SystemPrompt { get; set; } = string.Empty;
    public SamplingSettings Sampling { get; set; } = new();
    public string SamplingName { get; set; } = "balanced";
    public List<Message> Messages { get; set; } = new();

    /// <summary>本会话内「一直允许」过的工具名；只对常规/中危生效，高危永不进入白名单。</summary>
    public List<string> ToolAllowlist { get; set; } = new();

    [JsonIgnore] public string FilePath { get; set; }

    public static Session CreateNew(string modelId, ConnectionSettings conn, SamplingSettings sampling, string samplingName, string systemPrompt, IEnumerable<Message> template = null)
    {
        var now = DateTimeOffset.Now;
        var s = new Session
        {
            Id = Ids.SessionId(now),
            Name = $"对话 {now:MM-dd HH:mm}",
            ModelId = string.IsNullOrEmpty(modelId) ? "Auto" : modelId,
            Connection = conn?.Clone() ?? new ConnectionSettings(),
            ToolSet = conn?.ToolSet ?? ToolSets.All,
            CreatedAt = now,
            UpdatedAt = now,
            SystemPrompt = systemPrompt ?? string.Empty,
            Sampling = sampling?.Clone() ?? new SamplingSettings(),
            SamplingName = samplingName ?? "balanced"
        };
        if (template != null) s.Messages.AddRange(template);
        return s;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "未命名会话" : Name;
}

public static class Ids
{
    // 进程内单调序号，配合毫秒时间戳与随机后缀，避免同一毫秒内大量消息/会话 ID 碰撞。
    private static int _seq;

    public static string SessionId(DateTimeOffset at) => $"s-{at:yyyyMMddHHmmssfff}-{NextSuffix()}";

    public static string MessageId(DateTimeOffset at) => $"m-{at:yyyyMMddHHmmssfff}-{NextSuffix()}";

    public static string DecisionId(DateTimeOffset at) => $"r-{at:yyyyMMddHHmmssfff}-{NextSuffix()}";

    private static string NextSuffix()
    {
        int n = Interlocked.Increment(ref _seq) & 0xFFFF;
        return n.ToString("x4") + Random.Shared.Next(10, 100).ToString("00");
    }

    public static string ChunkId(string source, string sourceId, int index, string text)
    {
        uint hash = 2166136261;
        foreach (char ch in text)
        {
            hash ^= ch;
            hash *= 16777619;
        }
        return $"c-{source}-{Hash(sourceId)}-{index}-{hash:x8}";
    }

    public static string Hash(string text)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes, 0, 6).ToLowerInvariant();
    }

    public static string Sha256(string text)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>任务信号。</summary>
public sealed class TaskSignals
{
    public string TaskType { get; set; } = "chat";
    public bool NeedTool { get; set; }
    public int ContextTokens { get; set; }
    public bool ExplicitThink { get; set; }
    public bool ExplicitFast { get; set; }
    public int LatencyBudgetMs { get; set; } = 5000;
    public string Query { get; set; } = string.Empty;
}

/// <summary>Auto 路由的自动配置结果。工具集不参与路由：用户选全集就一直是全集，Auto 不得悄悄关掉工具。</summary>
public sealed class AutoConfig
{
    public string Thinking { get; set; } = ThinkingModes.Auto;
    public string Sampling { get; set; } = "balanced";
    public string Endpoint { get; set; } = "local";
    public bool ForcedThinking { get; set; }
}

/// <summary>路由决策记录。</summary>
public sealed class RouteDecision
{
    public string Id { get; set; }
    public string TaskType { get; set; }
    public TaskSignals Signals { get; set; }
    public string ChosenModelId { get; set; }
    public double Score { get; set; }
    public string ReasonCode { get; set; }
    public AutoConfig AutoConfig { get; set; }
    public List<string> FallbackTrail { get; set; } = new();
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;

    public string Summary() => $"{TaskType}→{ChosenModelId}";
}

/// <summary>模型来源：S 服务端 / R 远程 / D 本地目录。</summary>
public static class ModelSources
{
    public const string Server = "S";
    public const string Remote = "R";
    public const string Disk = "D";

    public static int Rank(string s) => s switch { Server => 0, Remote => 1, Disk => 2, _ => 3 };
}

/// <summary>模型注册表条目。</summary>
public sealed class ModelEntry
{
    public string Id { get; set; }
    public double ParamsB { get; set; }
    public int ContextWindow { get; set; } = 32768;
    public List<string> Capabilities { get; set; } = new() { "chat" };
    public int AvgLatencyMs { get; set; }
    public double CostPer1K { get; set; }
    public string Endpoint { get; set; } = "local";
    public bool Enabled { get; set; } = true;
    public string Source { get; set; } = ModelSources.Disk;
    public long SizeBytes { get; set; }
    public bool Stale { get; set; }
    public int SuccessCount { get; set; }
    public int FailCount { get; set; }
    public bool IsEmbedding { get; set; }

    public int SampleCount => SuccessCount + FailCount;

    public double HealthScore => SampleCount == 0 ? 1.0 : (double)SuccessCount / SampleCount;

    public string SizeLabel => Source == ModelSources.Disk
        ? $"{SizeBytes / 1024.0 / 1024.0 / 1024.0:0.00} GB"
        : Source == ModelSources.Remote ? "远程" : "服务端";

    public string Badge => Source;

    public ModelEntry Clone() => (ModelEntry)MemberwiseClone();
}

/// <summary>向量块。</summary>
public sealed class DocumentChunk
{
    public string Id { get; set; }
    public string Source { get; set; }
    public string SourceId { get; set; }
    public string MessageId { get; set; }
    public string Text { get; set; }
    public float[] Embedding { get; set; }
    public int Tokens { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>事实条目。</summary>
public sealed class Fact
{
    public string Id { get; set; }
    public string Key { get; set; }
    public string Value { get; set; }
    public string Source { get; set; } = "user";
    public double Confidence { get; set; } = 1.0;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>事实依据块（融合后注入用），非持久化结构。</summary>
public sealed class GroundFact
{
    public string Kind { get; set; }        // SQL / RAG / 冲突
    public string Key { get; set; }
    public string Value { get; set; }
    public string SourceLabel { get; set; }
    public double Score { get; set; }
    public int Tokens { get; set; }
}

public static class JsonConfig
{
    /// <summary>
    /// 全局 JSON 约定：camelCase、缩进、中文不转义、忽略 null。
    /// 会话文件与配置文件共用，避免两处格式漂移。
    /// </summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 手改配置/会话时把数字写成字符串（如 "schemaVersion": "1"、"port": "8080"）也能读入，不让整份文件被判损坏
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
