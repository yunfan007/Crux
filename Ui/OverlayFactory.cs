using Crux.App;
using Crux.Models;
using Crux.Ui.Overlays;

namespace Crux.Ui;

/// <summary>
/// 浮层构造工厂：按名称创建 14 个模态浮层之一。
/// 供 -Overlay 自检、验收截图与单元测试复用，避免各处重复 new。
/// </summary>
public static class OverlayFactory
{
    public static readonly string[] Names =
    {
        "palette", "settings", "sampling", "connection", "model", "theme", "session",
        "prompt", "confirm", "reader", "path", "history", "conntest", "about", "toolapproval",
        "help", "status", "log", "route", "rag", "ground", "tools"
    };

    public static Overlay Create(string key, TuiContext ctx)
    {
        switch ((key ?? string.Empty).ToLowerInvariant())
        {
            case "palette":
            case "commands":
                return new CommandPaletteOverlay(key == "commands" ? CommandPaletteOverlay.Mode.Commands : CommandPaletteOverlay.Mode.Actions);
            case "workbench":
            case "debug":
                return ctx.DebugActive
                    ? new TestWorkbenchOverlay()
                    : new ReaderOverlay("调试工作台", new List<ReaderOverlay.Line>
                    {
                        new("调试模式未启用", "Warning", true),
                        new(string.Empty),
                        new("该面板只在 Authorization 校验通过后存在；普通启动看不到任何调试入口。", "TextDim")
                    });
            case "settings":
                return new SettingsOverlay();
            case "sampling":
                return new SamplingOverlay();
            case "connection":
                return new ConnectionOverlay();
            case "model":
                return new ModelPickerOverlay(ctx);
            case "theme":
                return new ThemePickerOverlay(ctx);
            case "session":
                return new SessionPickerOverlay();
            case "prompt":
            {
                var session = ctx.State.Current;
                return new PromptOverlay("重命名会话", "新名称", session?.Name ?? string.Empty, "回车确认，Esc 取消", _ => { });
            }
            case "confirm":
            {
                var session = ctx.State.Current;
                return new ConfirmOverlay("删除会话", new[]
                {
                    $"将删除「{session?.DisplayName ?? "（无会话）"}」及其 {session?.Messages.Count ?? 0} 条消息。",
                    "同时清理向量块与投影库记录。",
                    "该操作不可恢复。"
                }, true, _ => { });
            }
            case "toolapproval":
                return PreviewToolApproval(ctx);
            case "path":
                return new PathPickerOverlay(ctx.Paths.DataRoot, _ => { });
            case "history":
                return new HistorySearchOverlay(_ => { });
            case "conntest":
                return new ReaderOverlay("连接测试报告", Reports.ConnectionReport(
                    ctx, ctx.State.Online, ctx.State.LatencyMs,
                    ctx.Models.Entries.Where(m => !m.IsEmbedding).Select(m => m.Id).ToList(),
                    ctx.State.Online ? null : "端点当前不可达（快照取自最近一次探测结果）"));
            case "about":
                return new ReaderOverlay("关于", StaticContent.About());
            case "tools":
                return Input.SlashCommands.ToolsOverlay(ctx);
            case "help":
                return new ReaderOverlay("快捷键帮助", StaticContent.Help(ctx.Debug));
            case "status":
                return new ReaderOverlay("状态", Reports.Status(ctx));
            case "log":
                return new ReaderOverlay("日志", Reports.Log(ctx));
            case "route":
                return new ReaderOverlay("路由决策", Reports.RouteInfo(ctx));
            case "rag":
                return new ReaderOverlay("索引状态", Reports.RagStatus(ctx));
            case "ground":
                return new ReaderOverlay("事实锚定", Reports.GroundStatus(ctx));
            default:
                return new ReaderOverlay("关于", StaticContent.About());
        }
    }

    /// <summary>
    /// 工具许可快照：取 run_command 的真实定义与风险规则，用一条会被判为高危的命令触发，
    /// 保证快照面板与运行时完全一致，而不是另写一份示例文案。
    /// </summary>
    private static Overlay PreviewToolApproval(TuiContext ctx)
    {
        var spec = ctx.Tools.Get("run_command");
        if (spec == null)
            return new ReaderOverlay("工具许可", new List<ReaderOverlay.Line> { new("（工具未注册）", "Muted") });

        const string command = "Remove-Item -Recurse -Force .obj";
        string argsJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command });
        var risk = ctx.ToolExec.EvaluateRisk(spec.Name, argsJson);
        var args = new List<Tools.ToolArg>
        {
            new("command", command),
            new("timeoutSec", "20")
        };
        return new ToolApprovalOverlay(
            new Tools.ToolApprovalRequest(spec.Name, spec.Purpose, risk, risk.Reasons, args), _ => { });
    }
}

/// <summary>
/// 自检用示例数据：构造一段含 Markdown 子集、引用标记与工具消息的会话，
/// 用于 -Demo 快照与界面验收。
/// </summary>
public static class DemoData
{
    public static void Seed(TuiContext ctx)
    {
        var session = ctx.State.Current;
        if (session == null) return;
        session.Name = "项目梳理";
        session.ModelId = "qwen2.5:7b";
        session.Messages.Clear();

        var now = DateTimeOffset.Now;
        session.Messages.Add(new Message
        {
            MessageId = Ids.MessageId(now),
            Role = "user",
            Content = "帮我看看这个项目，列一下目录结构并总结重点。",
            CreatedAt = now.AddMinutes(-3)
        });
        session.Messages.Add(new Message
        {
            MessageId = Ids.MessageId(now),
            Role = "assistant",
            Content = "## 目录结构\n\n工程根目录直接挂源码：\n\n- `Core`：绘制原语与主题\n- `Api`：SSE 与嵌入契约\n- `App`：主循环与状态\n1. 契约层不依赖界面层\n2. 业务层只通过接口访问存储\n\n```ps\nGet-ChildItem -Recurse -Depth 2 | Select-Object Name\n```\n\n> 结论：分层清晰，无 `src` 嵌套，可先补单元测试。\n\n| 模块 | 状态 |\n| Core | 完成 |\n| RAG | 完成 |\n\n参考 [记忆1] 与 [事实2]。",
            CreatedAt = now.AddMinutes(-2),
            ResponseMs = 3200,
            TtftMs = 42
        });
        session.Messages.Add(new Message
        {
            MessageId = Ids.MessageId(now),
            Role = "tool",
            ToolName = "list_files",
            Content = "[D] Api\n[D] App\n[D] Core\n[D] Ui\n[F] TUI.csproj\n[F] TUI.sln\n[F] Program.cs",
            Ok = true,
            CreatedAt = now.AddMinutes(-2)
        });
        session.Messages.Add(new Message
        {
            MessageId = Ids.MessageId(now),
            Role = "assistant",
            Content = "已读取 4 个条目：2 个目录、2 个文件。若要我继续看某个文件的内容，直接说文件名即可。",
            Reasoning = "先确认项目里没有 src 嵌套，再按目录/文件归类；工具结果正常，直接总结。",
            CreatedAt = now.AddSeconds(-40),
            ResponseMs = 1800,
            TtftMs = 38
        });

        ctx.State.Online = true;
        ctx.State.LatencyMs = 42;
        ctx.State.LastReplyTokens = 512;
        ctx.State.ContextUsed = 4200;
        ctx.State.ContextLimit = 32768;
        ctx.Auto.Enabled = true;
        ctx.Auto.LastDecision = new RouteDecision
        {
            Id = "r-20261121183000-123",
            TaskType = "code",
            ChosenModelId = "qwen2.5:7b",
            Score = 8.4,
            ReasonCode = "cap:code",
            Signals = new TaskSignals { TaskType = "code", ContextTokens = 128, NeedTool = true },
            AutoConfig = new AutoConfig { Thinking = ThinkingModes.On, Sampling = "precise", Endpoint = "local" },
            At = now
        };
        ctx.Rag.State.Enabled = true;
        ctx.Rag.State.IndexedCount = 128;
        ctx.Ground.State.Enabled = true;
        ctx.SessionSvc.Save(session);
    }
}
