using Crux.App;
using Crux.Models;
using Crux.Services;
using Crux.Ui;
using Crux.Ui.Overlays;

namespace Crux.Input;

/// <summary>动作定义：Id、名称、分类、快捷键、别名、执行体。</summary>
public sealed record ActionDef(
    string Id,
    string Name,
    string Category,
    string Shortcut,
    string[] Aliases,
    Action<TuiContext> Run,
    string Description);

/// <summary>
/// 动作表全展开（48 项）。命令面板按 4.7.1 打分排序：名称前缀 100 / 名称包含 80 /
/// 别名前缀 70 / 别名包含 60 / 说明包含 40，0 分不显示。
/// </summary>
public static class ActionTable
{
    /// <summary>
    /// 只属于设置中心的动作：Ctrl+K 命令面板不展示，避免把配置项混进日常操作。
    /// 这些能力仍保留在动作表里，供快捷键、斜杠命令或设置中心内部复用。
    /// </summary>
    private static readonly HashSet<string> SettingsOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings", "sysprompt", "prompt-preset", "toolhint", "toolset",
        "connection", "theme", "sidebar", "auto-toggle", "rag-toggle", "ground-toggle"
    };

    public static readonly List<ActionDef> All = Build();

    private static bool IsSettingsAction(ActionDef a) =>
        SettingsOnly.Contains(a.Id) || a.Id.StartsWith("preset-", StringComparison.OrdinalIgnoreCase);

    public static int Score(string query, ActionDef a)
    {
        if (string.IsNullOrWhiteSpace(query)) return 1;
        string q = query.Trim().ToLowerInvariant();
        string name = a.Name.ToLowerInvariant();
        if (name.StartsWith(q, StringComparison.Ordinal)) return 100;
        if (name.Contains(q, StringComparison.Ordinal)) return 80;
        foreach (var alias in a.Aliases)
        {
            string al = alias.ToLowerInvariant();
            if (al.StartsWith(q, StringComparison.Ordinal)) return 70;
            if (al.Contains(q, StringComparison.Ordinal)) return 60;
        }
        if (a.Description.Contains(q, StringComparison.OrdinalIgnoreCase)) return 40;
        if (a.Id.Contains(q, StringComparison.OrdinalIgnoreCase)) return 60;
        return 0;
    }

    /// <summary>按得分降序、同分按定义顺序返回；设置项不进入命令面板。</summary>
    public static List<ActionDef> Search(string query)
    {
        var pool = All.Where(a => !IsSettingsAction(a)).ToList();
        if (string.IsNullOrWhiteSpace(query)) return pool;
        return pool.Select((a, i) => (Action: a, Score: Score(query, a), Index: i))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Action)
            .ToList();
    }

    public static ActionDef Get(string id) => All.FirstOrDefault(a => a.Id == id);
    private static bool _debugActionRegistered;

    /// <summary>
    /// 注册仅供内部使用的调试入口。只在通过调试模式门禁后调用，
    /// 正常启动时命令面板里根本不存在这一项。
    /// </summary>
    public static void RegisterDebugAction()
    {
        if (_debugActionRegistered) return;
        _debugActionRegistered = true;
        All.Add(new ActionDef(
            "debug-workbench",
            "调试工作台",
            "内网",
            string.Empty,
            new[] { "debug", "testmode", "tiaoshi", "piliang" },
            ctx => ctx.Ui.Open(new TestWorkbenchOverlay()),
            "批量内容调试：跑用例、看报告、比较两次运行"));

        All.Add(new ActionDef(
            "debug-env", "环境快照", "内网", string.Empty,
            new[] { "debug-env", "sysinfo", "huanjing" },
            ctx => DebugCommands.RunBuiltin(ctx, "sys"),
            "版本、进程、终端能力、连接与磁盘"));

        All.Add(new ActionDef(
            "debug-probe", "端点探针", "内网", string.Empty,
            new[] { "debug-probe", "probe", "tanzhen" },
            ctx => DebugCommands.RunBuiltin(ctx, "http"),
            "状态码、延迟、模型清单，并验一次最小补全"));

        All.Add(new ActionDef(
            "debug-check", "数据体检", "内网", string.Empty,
            new[] { "debug-check", "check", "tijian" },
            ctx => DebugCommands.RunBuiltin(ctx, "check"),
            "会话、事实、索引与配置文件的一致性"));

        All.Add(new ActionDef(
            "debug-trace", "请求轨迹开关", "内网", string.Empty,
            new[] { "debug-trace", "trace", "guiji" },
            ctx => DebugCommands.RunBuiltin(ctx, "trace"),
            "把请求结构记到 debug/trace，用于排查端点兼容"));
    }


    private static void Prompt(TuiContext ctx, string title, string label, string initial, string hint, Action<string> ok) =>
        ctx.Ui.Open(new PromptOverlay(title, label, initial, hint, ok));

    private static void Reader(TuiContext ctx, string title, List<ReaderOverlay.Line> lines) =>
        ctx.Ui.Open(new ReaderOverlay(title, lines));

    private static void Confirm(TuiContext ctx, string title, IEnumerable<string> lines, Action ok) =>
        ctx.Ui.Open(new ConfirmOverlay(title, lines.ToList(), true, result => { if (result) ok(); }));

    /// <summary>生成中禁止改动会话结构（删/清/重置/撤销），否则后台回复会写丢或串台。</summary>
    private static bool GuardSessionMutation(TuiContext ctx)
    {
        if (!ctx.State.Generating) return false;
        ctx.ShowToast("生成中不能改动会话，请先等待或中断", ToastKind.Warn);
        return true;
    }

    private static List<ActionDef> Build()
    {
        var list = new List<ActionDef>();

        void Add(string id, string name, string category, string shortcut, string aliases, Action<TuiContext> run, string description = "") =>
            list.Add(new ActionDef(id, name, category, shortcut, aliases.Split('/', StringSplitOptions.RemoveEmptyEntries), run, description));

        // 会话
        Add("new-chat", "新建会话", "会话", "Ctrl+N", "new/create/xinjian", ctx => ctx.Ui.NewSession(), "新建并同步侧栏");
        Add("sessions", "切换会话", "会话", "", "session/switch/qiehuan/list", ctx => ctx.Ui.Open(new SessionPickerOverlay()), "打开会话选择器");
        Add("rename", "重命名会话", "会话", "", "rename/name/chongmingming", ctx =>
            Prompt(ctx, "重命名会话", "新名称", ctx.State.Current?.Name, "回车确认", name =>
            {
                if (string.IsNullOrWhiteSpace(name) || ctx.State.Current == null) return;
                ctx.SessionSvc.Rename(ctx.State.Current, name);
                ctx.ShowToast("已重命名", ToastKind.Ok);
            }), "输入框改名并落盘");
        Add("star", "收藏/取消收藏", "会话", "", "star/pin/shoucang", ctx =>
        {
            if (ctx.State.Current == null) return;
            ctx.SessionSvc.ToggleStar(ctx.State.Current);
            ctx.ShowToast(ctx.State.Current.Starred ? "已收藏" : "已取消收藏", ToastKind.Ok);
        }, "翻转 Starred");
        Add("delete", "删除当前会话", "会话", "", "delete/remove/shanchu", ctx =>
        {
            var session = ctx.State.Current;
            if (session == null) return;
            Confirm(ctx, "删除会话", new[]
            {
                $"将删除「{session.DisplayName}」及其 {session.Messages.Count} 条消息。",
                "同时清理向量块与投影库记录，操作不可恢复。"
            }, () =>
            {
                if (GuardSessionMutation(ctx)) return;
                if (ctx.SessionSvc.Delete(session, out string error)) ctx.ShowToast($"已删除：{session.DisplayName}", ToastKind.Ok);
                else ctx.ShowToast(error, ToastKind.Warn);
            });
        }, "确认后删除文件与索引");

        // 对话
        Add("clear", "清空当前会话", "对话", "", "clear/qingkong/reset-messages", ctx =>
        {
            var session = ctx.State.Current;
            if (session == null) return;
            if (session.Messages.Count == 0)
            {
                ctx.ShowToast("已经是空会话", ToastKind.Info);
                return;
            }
            Confirm(ctx, "清空会话", new[] { $"将清空「{session.DisplayName}」的 {session.Messages.Count} 条消息。", "会话本身保留，操作不可恢复。" },
                () => { if (GuardSessionMutation(ctx)) return; ctx.SessionSvc.ClearMessages(session); ctx.ShowToast("已清空", ToastKind.Ok); });
        }, "确认后清消息");
        Add("reset", "重置当前会话", "对话", "", "reset/chongzhi", ctx =>
        {
            var session = ctx.State.Current;
            if (session == null) return;
            Confirm(ctx, "重置会话", new[] { "清空全部消息，并把采样参数恢复为「均衡」。", "操作不可恢复。" },
                () => { if (GuardSessionMutation(ctx)) return; ctx.SessionSvc.Reset(session); ctx.ShowToast("已重置", ToastKind.Ok); });
        }, "确认后清消息 + 采样回均衡");
        Add("undo", "撤销上一轮", "对话", "", "undo/chexiao/back", ctx =>
        {
            if (ctx.State.Current == null || GuardSessionMutation(ctx)) return;
            if (ctx.SessionSvc.Undo(ctx.State.Current)) ctx.ShowToast("已撤销上一轮", ToastKind.Ok);
            else ctx.ShowToast("没有可撤销的内容", ToastKind.Warn);
        }, "删最后一问一答");

        // 生成
        Add("retry", "重新生成", "生成", "Ctrl+Z", "retry/regenerate/chongsheng", ctx => ctx.Ui.Regenerate(), "重发最后提问");
        Add("sysprompt", "系统提示词", "生成", "", "system/prompt/xitong", ctx =>
            Prompt(ctx, "系统提示词", "系统提示词", ctx.State.Current?.SystemPrompt ?? string.Empty, "留空表示不设置", text =>
            {
                if (text == null || ctx.State.Current == null) return;
                ctx.State.Current.SystemPrompt = text;
                ctx.SessionSvc.Save(ctx.State.Current);
                ctx.ShowToast("系统提示词已保存", ToastKind.Ok);
            }), "输入框设置");

        // 参数
        Add("settings", "设置中心", "参数", "Ctrl+E", "settings/params/sampling/temp/温度/shezhi", ctx => ctx.Ui.Open(new SettingsOverlay()), "打开设置中心");
        foreach (var preset in SamplingPresets.All)
        {
            Add("preset-" + preset.Key, "预设：" + preset.Label, "参数", "",
                preset.Key + "/" + PinyinOf(preset.Key), ctx =>
                {
                    var session = ctx.State.Current;
                    if (session == null) return;
                    session.Sampling = SamplingPresets.ToSettings(preset);
                    session.SamplingName = preset.Key;
                    ctx.SessionSvc.Save(session);
                    ctx.ShowToast($"预设：{preset.Label} · {preset.Note}", ToastKind.Ok);
                }, preset.Note);
        }
        Add("toolhint", "工具调用提示", "参数", "", "toolhint/tool/gongju/工具/工具调用/提示词", ctx => SettingsOverlay.ToggleToolHint(ctx), "翻转 ToolHint");

        // 连接
        Add("connection", "连接与模型", "连接", "Ctrl+G", "connection/api/remote/local/lianjie", ctx => ctx.Ui.Open(new ConnectionOverlay()), "打开连接面板");
        Add("connection-test", "连接测试", "连接", "", "test/ping/ceshi", ctx => ctx.Ui.TestConnection(), "测试连接");
        Add("local-server", "端点状态提示", "连接", "", "serve/start/qidong/status-server", ctx => Reader(ctx, "端点提示", new List<ReaderOverlay.Line>
        {
            new("端点说明", "Accent", true),
            new(string.Empty),
            new("Crux不负责 API 端点的启动与守护。", "TextDim"),
            new("“内置可选端点”指一个默认可达的本地 OpenAI 兼容服务；", "TextDim"),
            new("“远程”指用户自填的兼容地址。", "TextDim"),
            new(string.Empty),
            new($"当前地址：{ctx.DisplayAddress()}", "Info"),
            new($"API 根：{ctx.ApiRoot()}", "Muted"),
            new(string.Empty),
            new("启动本地端点可参考仓库内 模型启动/start.ps1。", "Faint")
        }), "显示端点配置提示");

        // 工具与模型
        Add("toolset", "切换工具集", "工具", "", "tools/tool/gongju", ctx =>
        {
            var conn = ctx.Connection;
            conn.ToolSet = ToolSets.Next(conn.ToolSet);
            if (ctx.State.Current != null) ctx.State.Current.ToolSet = conn.ToolSet;
            ctx.SessionSvc.Save();
            ctx.ShowToast($"工具集：{ToolSets.Label(conn.ToolSet)}", ToastKind.Ok);
        }, "循环工具集");
        Add("prompt-preset", "提示词模板", "工具", "", "prompt/template/tishi", ctx =>
        {
            var items = PromptTemplates.All.Select(t => new ChoiceOverlay.Item(t.Label, t.Key, () =>
            {
                var session = ctx.State.Current;
                if (session == null) return;
                Confirm(ctx, "替换系统提示词", new[] { $"将用「{t.Label}」替换当前系统提示词。", "原有内容会被覆盖。" }, () =>
                {
                    session.SystemPrompt = t.Body;
                    ctx.SessionSvc.Save(session);
                    ctx.ShowToast($"已应用模板：{t.Label}", ToastKind.Ok);
                });
            })).ToList();
            ctx.Ui.Open(new ChoiceOverlay("提示词模板", items));
        }, "打开模板选择器");
        Add("model", "切换模型", "模型", "", "model/moxing/gguf", ctx => ctx.Ui.Open(new ModelPickerOverlay(ctx)), "打开模型选择器");
        Add("models-refresh", "刷新模型列表", "模型", "", "refresh/models/shuaxin", ctx => ctx.Ui.RefreshModels(true), "强制刷新");
        Add("status", "服务与运行时状态", "模型", "", "status/zhuangtai/health", ctx => Reader(ctx, "状态", Reports.Status(ctx)), "打开状态阅读器");
        Add("log", "服务端日志", "模型", "", "log/rizhi/error", ctx => Reader(ctx, "日志", Reports.Log(ctx)), "打开日志阅读器");
        Add("reconnect", "重连", "模型", "", "reconnect/chonglian", ctx =>
        {
            ctx.Ui.TestConnection();
            ctx.ShowToast("正在重连…", ToastKind.Info);
        }, "重连并 Toast");

        // 文件
        Add("attach", "附加文件", "文件", "", "attach/file/fujian", ctx =>
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.DataRoot, path => Attach(ctx, path))), "路径选择器");
        Add("file-send", "发送文件内容", "文件", "", "send-file/file/fasong", ctx =>
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.DataRoot, path =>
            {
                if (Attach(ctx, path)) ctx.Ui.StartGeneration("请阅读并总结这个文件的内容。");
            })), "附加并立即发送");
        Add("detach", "移除附件", "文件", "", "detach/clear-attach/yichu", ctx =>
        {
            if (ctx.State.PendingAttachment == null)
            {
                ctx.ShowToast("当前没有附件", ToastKind.Warn);
                return;
            }
            ctx.Rag.SyncDeleteSource(ctx.State.PendingAttachment.SourceId);
            ctx.State.PendingAttachment = null;
            ctx.ShowToast("已移除附件", ToastKind.Ok);
        }, "清空待发送附件并清块");
        Add("save", "保存会话 JSON", "文件", "", "save/json/baocun", ctx =>
        {
            try
            {
                string path = ctx.Sessions.ExportJson(ctx.State.Current);
                ctx.ShowToast($"已保存到 exports/{Path.GetFileName(path)}", ToastKind.Ok);
            }
            catch (Exception ex)
            {
                ctx.ShowToast("保存失败：" + ex.Message, ToastKind.Error);
            }
        }, "导出 JSON");
        Add("export", "导出 Markdown", "文件", "", "export/markdown/daochu", ctx =>
        {
            try
            {
                string path = ctx.Exporter.ExportMarkdown(ctx.State.Current);
                ctx.ShowToast($"已导出到 exports/{Path.GetFileName(path)}", ToastKind.Ok);
                ctx.SystemMessage("已导出：" + path);
            }
            catch (Exception ex)
            {
                ctx.ShowToast("导出失败：" + ex.Message, ToastKind.Error);
            }
        }, "导出 Markdown");
        Add("load", "载入会话文件", "文件", "", "load/import/zairu", ctx =>
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.ExportsDir, path =>
            {
                try
                {
                    var session = ctx.Sessions.LoadFile(path);
                    ctx.SessionSvc.Import(session);
                    ctx.ShowToast($"已载入：{session.DisplayName}", ToastKind.Ok);
                }
                catch (Exception ex)
                {
                    ctx.ShowToast("读取失败：" + ex.Message, ToastKind.Error);
                }
            })), "载入 JSON");

        // 界面
        Add("theme", "切换界面主题", "界面", "", "theme/zhuti/color", ctx => ctx.Ui.Open(new ThemePickerOverlay(ctx)), "打开主题选择器");
        Add("sidebar", "侧边栏开关", "界面", "", "sidebar/cebianlan", ctx =>
        {
            ctx.State.ShowSidebar = !ctx.State.ShowSidebar;
            if (!ctx.State.ShowSidebar) ctx.State.Focus = "input";
            ctx.Settings.ShowSidebar = ctx.State.ShowSidebar;
            ctx.SettingsService.Save();
            ctx.ShowToast($"侧边栏：{(ctx.State.ShowSidebar ? "开启" : "关闭")}", ToastKind.Ok);
        }, "翻转侧栏");
        Add("help", "快捷键与用法", "界面", "F1", "help/keys/bangzhu", ctx => Reader(ctx, "快捷键帮助", StaticContent.Help(ctx.Debug)), "打开帮助");
        Add("about", "关于", "系统", "", "about/version/guanyu", ctx => Reader(ctx, "关于", StaticContent.About()), "打开关于");
        Add("quit", "退出", "系统", "Ctrl+Q", "quit/exit/tuichu", ctx => ctx.Ui.Exit(), "请求退出");

        // 路由
        Add("auto-toggle", "自动路由开关", "参数", "", "auto/auto-router/zidong", ctx =>
        {
            ctx.Auto.Enabled = !ctx.Auto.Enabled;
            ctx.SettingsService.Save();
            ctx.ShowToast($"自动路由：{(ctx.Auto.Enabled ? "开" : "关")}", ToastKind.Ok);
        }, "翻转 AutoRouter.enabled");
        Add("route-info", "路由决策信息", "模型", "", "route/route-info/luyou", ctx => Reader(ctx, "路由决策", Reports.RouteInfo(ctx)), "打开决策阅读器");
        Add("route-unlock", "解除路由锁定", "模型", "", "unlock/jiesuo", ctx =>
        {
            ctx.Auto.LockedModelId = null;
            if (ctx.State.Current != null)
            {
                ctx.State.Current.ModelId = "Auto";
                ctx.SessionSvc.Save();
            }
            ctx.ShowToast("已解除路由锁定", ToastKind.Ok);
        }, "清空 lockedModelId");

        // RAG
        Add("rag-toggle", "RAG 开关", "工具", "", "rag/rag-toggle/jiansuo", ctx => ToggleRag(ctx), "翻转 RagState.enabled");
        Add("rag-index", "建立索引", "工具", "", "index/soyin", ctx => IndexAsync(ctx), "增量索引全部数据源");
        Add("rag-status", "索引状态", "工具", "", "rag-status/zhuangtai", ctx => Reader(ctx, "索引状态", Reports.RagStatus(ctx)), "打开索引状态阅读器");
        Add("rag-query", "检索测试", "工具", "", "query/jiansuo", ctx =>
            Prompt(ctx, "检索测试", "查询文本", string.Empty, "回车执行检索", text =>
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                ctx.Ui.RunDetached(async c =>
                {
                    var result = await c.Rag.RetrieveAsync(text, c.Connection, c.Launch.Port,
                        new ContextBudget(), CancellationToken.None);
                    if (!result.Available)
                    {
                        c.Ui.Post(() => c.ShowToast(result.Error, ToastKind.Warn));
                        return;
                    }
                    c.Ui.Open(new ReaderOverlay("检索结果", result.Memories.Count == 0
                        ? new List<ReaderOverlay.Line> { new("未命中记忆片段", "Muted") }
                        : result.Memories.Select(m => new ReaderOverlay.Line(
                            $"[{m.Score:0.00}] {m.SourceLabel}/{m.SourceId}  {TextWidth_Trim(m.Text, 140)}", "TextDim")).ToList()));
                }, "检索中…");
            }), "输入文本并执行检索");
        Add("rag-clear", "清空索引", "工具", "", "rag-clear/qingkong", ctx =>
            Confirm(ctx, "清空索引", new[] { $"将清空向量库中的全部 {ctx.Rag.IndexedCount} 个块。", "操作不可恢复，需要时用 /rag index 重建。" },
                () => { ctx.Rag.ClearAll(); ctx.ShowToast("索引已清空", ToastKind.Ok); }), "确认后清空向量库");

        // 事实锚定
        Add("ground-toggle", "事实锚定开关", "参数", "", "ground/shishi", ctx =>
        {
            ctx.Ground.State.Enabled = !ctx.Ground.State.Enabled;
            ctx.SettingsService.Save();
            ctx.ShowToast($"事实锚定：{(ctx.Ground.State.Enabled ? "开" : "关")}", ToastKind.Ok);
        }, "翻转 GroundState.enabled");
        Add("ground-status", "事实状态", "模型", "", "ground-status/shishi-zt", ctx => Reader(ctx, "事实锚定", Reports.GroundStatus(ctx)), "打开事实状态阅读器");
        Add("ground-verify", "校验上一回答", "生成", "", "verify/jiaoyan", ctx => VerifyLast(ctx), "对上一回答执行校验");

        return list;
    }

    private static string PinyinOf(string key) => key switch
    {
        "fast" => "kuaisu",
        "balanced" => "junheng",
        "creative" => "chuangyi",
        "precise" => "jingque",
        _ => key
    };

    private static string TextWidth_Trim(string text, int max) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text.Substring(0, max) + "…");

    /// <summary>附加文件并可同时索引（RAG 开启时）。</summary>
    public static bool Attach(TuiContext ctx, string path)
    {
        try
        {
            var attachment = Attachments.Load(path);
            ctx.State.PendingAttachment = attachment;
            ctx.ShowToast($"已附加：{attachment.Name}", ToastKind.Ok);
            if (ctx.Rag.State.Enabled)
            {
                ctx.Ui.RunDetached(async c =>
                {
                    try
                    {
                        await c.Rag.IndexAttachmentAsync(attachment, c.Connection, c.Launch.Port, CancellationToken.None);
                        c.Ui.Post(() => c.ShowToast($"已索引附件：{attachment.Name}", ToastKind.Ok));
                    }
                    catch (Exception ex)
                    {
                        c.Ui.Post(() => c.ShowToast("附件索引失败：" + ex.Message, ToastKind.Warn));
                    }
                }, "索引附件…");
            }
            return true;
        }
        catch (Exception ex)
        {
            ctx.ShowToast(ex.Message, ToastKind.Error);
            return false;
        }
    }

    public static void ToggleRag(TuiContext ctx)
    {
        if (ctx.Rag.State.Enabled)
        {
            ctx.Rag.State.Enabled = false;
            ctx.ShowToast("RAG：关闭", ToastKind.Info);
            ctx.SettingsService.Save();
            return;
        }
        if (ctx.Rag.TryEnable(out string reason))
        {
            ctx.ShowToast("RAG：开启", ToastKind.Ok);
            ctx.SettingsService.Save();
        }
        else
        {
            ctx.ShowToast(reason, ToastKind.Warn);
        }
    }

    /// <summary>增量索引全部会话消息与附件。</summary>
    public static void IndexAsync(TuiContext ctx)
    {
        ctx.Ui.RunDetached(async c =>
        {
            int total = 0;
            try
            {
                foreach (var session in c.State.Sessions.ToList())
                {
                    // 每个会话内批量索引、单次落盘，避免逐条全量重写向量库（O(n²)）。
                    var messages = session.Messages
                        .Where(m => m.Content != null && m.Content.Length >= 2 && (m.Role == "user" || m.Role == "assistant"))
                        .ToList();
                    total += await c.Rag.IndexMessagesAsync(session, messages, session.Connection, c.Launch.Port, CancellationToken.None);
                }
                c.Ui.Post(() =>
                {
                    c.ShowToast($"索引完成：+{total} 块 · 共 {c.Rag.IndexedCount}", ToastKind.Ok);
                    c.Repaint?.Invoke();
                });
            }
            catch (Exception ex)
            {
                c.Ui.Post(() => c.ShowToast("索引失败：" + ex.Message, ToastKind.Warn));
            }
        }, "建立索引…");
    }

    public static void VerifyLast(TuiContext ctx)
    {
        var session = ctx.State.Current;
        var last = session?.Messages.LastOrDefault(m => m.Role == "assistant");
        if (last == null)
        {
            ctx.ShowToast("没有可校验的回答", ToastKind.Warn);
            return;
        }
        var (ok, warnings) = Intel.AnswerVerifier.Verify(last.Content, ctx.Ground.State.LastFacts);
        var lines = new List<ReaderOverlay.Line>
        {
            new("回答校验", "Accent", true),
            new(string.Empty),
            new($"结论：{(ok ? "✓ 未发现与事实依据冲突的内容" : "⚠ 存在可疑内容")}", ok ? "Success" : "Warning"),
            new($"引用：{(Intel.AnswerVerifier.HasCitation(last.Content) ? "已标注 [事实N]/[记忆N]" : "未引用")}", "TextDim"),
            new(string.Empty)
        };
        if (warnings.Count == 0) lines.Add(new("（无告警）", "Muted"));
        foreach (var w in warnings) lines.Add(new("  " + w, "Warning"));
        ctx.Ui.Open(new ReaderOverlay("回答校验", lines));
    }
}
