using System.Diagnostics;
using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Services;
using Crux.Tools;
using Crux.Ui;
using Crux.Ui.Overlays;

namespace Crux.Input;

/// <summary>斜杠命令定义：语法、参数、行为、成功/失败反馈、是否落盘。</summary>
public sealed record SlashCommandDef(
    string Name,
    string Syntax,
    string Summary,
    string Category,
    bool Persists,
    Action<TuiContext, string[]> Run);

/// <summary>
/// 58 条斜杠命令的解析与执行。未知命令给出提示不打断输入；所有命令结果以系统消息或 Toast 反馈。
/// </summary>
public static class SlashCommands
{
    public static readonly List<SlashCommandDef> All = Build();

    public static SlashCommandDef Find(string name) =>
        All.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>解析并执行；返回 false 表示命令不存在。</summary>
    public static bool TryExecute(string raw, TuiContext ctx)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string text = raw.Trim();
        if (!text.StartsWith("/")) return false;
        text = text.Substring(1);

        string name = SplitHead(text, out string rest);

        // 支持「命令 + 子命令」的空格写法：只要存在 /t.run 这类注册项就优先用它，
        // 保证 /t run 与 /t.run 行为一致；没有子命令时退回命令本身。
        var def = Find(name);
        if (rest.Length > 0)
        {
            string head = SplitHead(rest, out string subRest);
            var sub = Find(name + "." + head);
            if (sub != null)
            {
                def = sub;
                rest = subRest;
            }
        }
        if (def == null)
        {
            ctx.SystemMessage($"未知命令：/{name} · 输入 /help 查看全部命令");
            return false;
        }
        var args = SplitArgs(rest);
        try
        {
            def.Run(ctx, args);
        }
        catch (TuiError te)
        {
            ctx.SystemMessage(te.OneLine());
            ctx.ShowToast(te.OneLine(), ToastKind.Error);
        }
        catch (Exception ex)
        {
            ctx.SystemMessage("命令执行失败：" + ex.Message);
        }
        return true;
    }

    /// <summary>按任意空白（半角空格、Tab、全角空格）切出首段与剩余参数。</summary>
    private static string SplitHead(string text, out string rest)
    {
        text ??= string.Empty;
        int i = 0;
        while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
        if (i >= text.Length)
        {
            rest = string.Empty;
            return text;
        }
        rest = text.Substring(i + 1).Trim();
        return text.Substring(0, i);
    }

    /// <summary>按空白切参数，双引号内的空白保留（/system "一段带空格的话"）。</summary>
    public static string[] SplitArgs(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (char ch in text)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) list.Add(current.ToString());
        return list.ToArray();
    }

    private static string Arg(string[] args, int index) => args != null && args.Length > index ? args[index] : null;

    private static bool IsOn(string v) => v is "on" or "1" or "true" or "开";

    private static List<SlashCommandDef> Build()
    {
        var list = new List<SlashCommandDef>();

        void Add(string name, string syntax, string summary, string category, bool persists, Action<TuiContext, string[]> run) =>
            list.Add(new SlashCommandDef(name, syntax, summary, category, persists, run));

        // 帮助与设置
        Add("help", "/help", "打开帮助阅读器", "帮助", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("快捷键帮助", StaticContent.Help(ctx.Debug))));
        Add("params", "/params", "打开设置中心", "帮助", false, (ctx, a) => ctx.Ui.Open(new SettingsOverlay()));
        Add("settings", "/settings", "打开设置中心", "帮助", false, (ctx, a) => ctx.Ui.Open(new SettingsOverlay()));
        Add("about", "/about", "关于", "帮助", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("关于", StaticContent.About())));
        Add("version", "/version", "关于", "帮助", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("关于", StaticContent.About())));

        // 模型与连接
        Add("model", "/model [关键字]", "无参开选择器；有参匹配并切换", "模型", true, (ctx, a) =>
        {
            string keyword = Arg(a, 0);
            if (string.IsNullOrWhiteSpace(keyword))
            {
                ctx.Ui.Open(new ModelPickerOverlay(ctx));
                return;
            }
            var match = MatchModel(ctx, keyword);
            if (match == null)
            {
                ctx.ShowToast($"未找到模型：{keyword}", ToastKind.Warn);
                return;
            }
            if (ctx.State.Current == null)
            {
                ctx.ShowToast("没有当前会话，请先新建会话", ToastKind.Warn);
                return;
            }
            ctx.State.Current.ModelId = match.Id;
            ctx.Auto.LockedModelId = match.Id == "Auto" ? null : match.Id;
            ctx.SessionSvc.Save();
            ctx.ShowToast($"模型：{match.Id}", ToastKind.Ok);
        });
        Add("models", "/models", "强制刷新模型列表", "模型", false, (ctx, a) =>
        {
            ctx.Ui.RefreshModels(true);
            ctx.ShowToast("已请求刷新模型列表", ToastKind.Info);
        });
        Add("models.list", "/models list", "查看模型注册表（来源/能力/健康分/单价）", "模型", false, (ctx, a) =>
            ctx.Ui.Open(new ReaderOverlay("模型清单", Reports.Models(ctx))));
        Add("connect", "/connect", "打开连接面板", "连接", false, (ctx, a) => ctx.Ui.Open(new ConnectionOverlay()));
        Add("conn", "/conn", "打开连接面板", "连接", false, (ctx, a) => ctx.Ui.Open(new ConnectionOverlay()));
        Add("local", "/local [端口]", "切内置端点", "连接", true, (ctx, a) =>
        {
            var conn = ctx.Connection;
            conn.Mode = "local";
            if (int.TryParse(Arg(a, 0), out int port)) conn.LocalPort = Math.Clamp(port, 0, 65535);
            ctx.SessionSvc.Save();
            ctx.ShowToast($"端点：内置 · {ctx.DisplayAddress()}", ToastKind.Ok);
        });
        Add("remote", "/remote [地址]", "切远程端点", "连接", true, (ctx, a) =>
        {
            var conn = ctx.Connection;
            conn.Mode = "remote";
            string url = Arg(a, 0);
            if (!string.IsNullOrWhiteSpace(url)) conn.BaseUrl = url.TrimEnd('/');
            ctx.SessionSvc.Save();
            ctx.ShowToast($"端点：远程 · {ctx.DisplayAddress()}", ToastKind.Ok);
        });
        Add("key", "/key <密钥>", "切远程并设密钥", "连接", true, (ctx, a) =>
        {
            string key = Arg(a, 0);
            if (string.IsNullOrWhiteSpace(key))
            {
                ctx.ShowToast("用法：/key <密钥>", ToastKind.Warn);
                return;
            }
            var conn = ctx.Connection;
            conn.Mode = "remote";
            conn.ApiKey = key;
            ctx.SessionSvc.Save();
            ctx.ShowToast("密钥已更新（掩码：" + EndpointResolver.MaskKey(key) + "）", ToastKind.Ok);
        });
        Add("test", "/test", "连接测试", "连接", false, (ctx, a) => ctx.Ui.TestConnection());
        Add("reconnect", "/reconnect", "重连", "连接", false, (ctx, a) =>
        {
            ctx.Ui.TestConnection();
            ctx.SystemMessage("已发起重连");
        });
        Add("serve", "/serve", "端点状态提示", "连接", false, (ctx, a) =>
            ctx.Ui.Open(new ReaderOverlay("端点提示", new List<ReaderOverlay.Line>
            {
                new("Crux不负责端点启动与守护。", "TextDim"),
                new($"当前地址：{ctx.DisplayAddress()}", "Info"),
                new($"API 根：{ctx.ApiRoot()}", "Muted")
            })));

        // 会话
        Add("new", "/new [名称]", "新建会话", "会话", true, (ctx, a) =>
        {
            // NewSession 自身在成功/被守卫拒绝时都会给出提示，这里不再重复 toast。
            // 名称可能包含空格：把所有参数拼回完整名称，而不是只取第一个词。
            ctx.Ui.NewSession(a.Length > 0 ? string.Join(" ", a) : null);
        });
        Add("rename", "/rename [名称]", "有参改名，无参开输入框", "会话", true, (ctx, a) =>
        {
            string name = Arg(a, 0);
            if (!string.IsNullOrWhiteSpace(name))
            {
                ctx.SessionSvc.Rename(ctx.State.Current, string.Join(" ", a));
                ctx.ShowToast("已重命名", ToastKind.Ok);
                return;
            }
            ctx.Ui.Open(new PromptOverlay("重命名会话", "新名称", ctx.State.Current?.Name, "回车确认", text =>
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                ctx.SessionSvc.Rename(ctx.State.Current, text);
                ctx.ShowToast("已重命名", ToastKind.Ok);
            }));
        });
        Add("star", "/star", "收藏翻转", "会话", true, (ctx, a) =>
        {
            if (ctx.State.Current == null)
            {
                ctx.ShowToast("没有当前会话", ToastKind.Warn);
                return;
            }
            ctx.SessionSvc.ToggleStar(ctx.State.Current);
            ctx.ShowToast(ctx.State.Current.Starred ? "已收藏" : "已取消收藏", ToastKind.Ok);
        });
        Add("delete", "/delete", "删除当前会话（确认）", "会话", true, (ctx, a) =>
        {
            var s = ctx.State.Current;
            if (s == null)
            {
                ctx.ShowToast("没有当前会话", ToastKind.Warn);
                return;
            }
            ctx.Ui.Open(new ConfirmOverlay("删除会话", new[] { $"将删除「{s.DisplayName}」。", "不可恢复。" }, true, ok =>
            {
                if (!ok) return;
                if (ctx.State.Generating) { ctx.ShowToast("生成中不能删除会话", ToastKind.Warn); return; }
                if (ctx.SessionSvc.Delete(s, out string error)) ctx.ShowToast($"已删除：{s.DisplayName}", ToastKind.Ok);
                else ctx.ShowToast(error, ToastKind.Warn);
            }));
        });
        Add("clear", "/clear", "清空消息（确认）", "会话", true, (ctx, a) =>
        {
            if (ctx.State.Current == null)
            {
                ctx.ShowToast("没有当前会话", ToastKind.Warn);
                return;
            }
            if (ctx.State.Current.Messages.Count == 0)
            {
                ctx.ShowToast("已经是空会话", ToastKind.Info);
                return;
            }
            ctx.Ui.Open(new ConfirmOverlay("清空会话", new[] { "将清空全部消息，会话保留。", "不可恢复。" }, true, ok =>
            {
                if (!ok) return;
                if (ctx.State.Generating) { ctx.ShowToast("生成中不能清空会话", ToastKind.Warn); return; }
                ctx.SessionSvc.ClearMessages(ctx.State.Current);
                ctx.ShowToast("已清空", ToastKind.Ok);
            }));
        });
        Add("reset", "/reset", "清消息 + 采样回均衡（确认）", "会话", true, (ctx, a) =>
            ctx.Ui.Open(new ConfirmOverlay("重置会话", new[] { "清空全部消息并把采样恢复为均衡。", "不可恢复。" }, true, ok =>
            {
                if (!ok) return;
                if (ctx.State.Generating) { ctx.ShowToast("生成中不能重置会话", ToastKind.Warn); return; }
                ctx.SessionSvc.Reset(ctx.State.Current);
                ctx.ShowToast("已重置", ToastKind.Ok);
            })));
        Add("undo", "/undo", "删最后一问一答", "会话", true, (ctx, a) =>
        {
            if (ctx.State.Generating) { ctx.ShowToast("生成中不能撤销", ToastKind.Warn); return; }
            if (ctx.SessionSvc.Undo(ctx.State.Current)) ctx.ShowToast("已撤销上一轮", ToastKind.Ok);
            else ctx.ShowToast("没有可撤销的内容", ToastKind.Warn);
        });
        Add("retry", "/retry", "重发最后提问", "生成", true, (ctx, a) => ctx.Ui.Regenerate());
        Add("compact", "/compact [保留条数]", "把较早历史压缩为摘要（默认保留最近 6 条）", "会话", true, (ctx, a) => CompactAsync(ctx, a));

        // 数据
        Add("save", "/save", "保存会话 JSON", "数据", false, (ctx, a) =>
        {
            string path = ctx.Sessions.ExportJson(ctx.State.Current);
            ctx.ShowToast($"已保存到 exports/{Path.GetFileName(path)}", ToastKind.Ok);
        });
        Add("load", "/load", "载入 JSON", "数据", false, (ctx, a) =>
        {
            if (ctx.State.Generating) { ctx.ShowToast("生成中不能载入会话", ToastKind.Warn); return; }
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.ExportsDir, path =>
            {
                if (ctx.State.Generating) { ctx.ShowToast("生成中不能载入会话", ToastKind.Warn); return; }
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
            }));
        });
        Add("export", "/export", "导出 Markdown", "数据", false, (ctx, a) =>
        {
            string path = ctx.Exporter.ExportMarkdown(ctx.State.Current);
            ctx.ShowToast($"已导出到 exports/{Path.GetFileName(path)}", ToastKind.Ok);
        });

        // 采样
        AddNum("temp", "温度", 0, 2, (ctx, v) => { ctx.State.Current.Sampling.Temp = v; RefreshName(ctx); });
        AddNum("topp", "Top-P", 0, 1, (ctx, v) => { ctx.State.Current.Sampling.TopP = v; RefreshName(ctx); });
        AddNum("topk", "Top-K", 0, 200, (ctx, v) => { ctx.State.Current.Sampling.TopK = (int)v; RefreshName(ctx); });
        AddNum("minp", "Min-P", 0, 0.5, (ctx, v) => { ctx.State.Current.Sampling.MinP = v; RefreshName(ctx); });
        AddNum("repeat", "重复惩罚", 1, 2, (ctx, v) => { ctx.State.Current.Sampling.RepeatPenalty = v; RefreshName(ctx); });
        AddNum("max", "最大 Token", -1, 8192, (ctx, v) => { ctx.State.Current.Sampling.MaxTokens = (int)v; RefreshName(ctx); });

        // 诊断
        Add("status", "/status", "状态阅读器", "诊断", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("状态", Reports.Status(ctx))));
        Add("log", "/log", "日志阅读器", "诊断", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("日志", Reports.Log(ctx))));
        Add("stats", "/stats", "用量统计（会话/本次运行/费用估算/模型健康）", "诊断", false, (ctx, a) => ctx.Ui.Open(new ReaderOverlay("用量统计", Reports.Stats(ctx))));
        Add("find", "/find <关键字>", "跨会话搜索消息", "诊断", false, (ctx, a) => Find(ctx, string.Join(" ", a)));
        Add("copy", "/copy [last|code|all]", "把回答复制到剪贴板", "数据", false, (ctx, a) => CopyOut(ctx, Arg(a, 0)));

        // 界面
        Add("theme", "/theme [名称]", "设主题或开菜单", "界面", true, (ctx, a) =>
        {
            string name = Arg(a, 0);
            if (string.IsNullOrWhiteSpace(name))
            {
                ctx.Ui.Open(new ThemePickerOverlay(ctx));
                return;
            }
            var theme = ThemeCatalog.Resolve(name);
            ctx.Ui.SetTheme(theme.Key);
            ctx.Settings.ThemeName = theme.Key;
            ctx.SettingsService.Save();
            ctx.ShowToast($"主题：{theme.Label}", ToastKind.Ok);
        });
        Add("toolhint", "/toolhint [on|off]", "工具提示开关", "界面", true, (ctx, a) =>
        {
            bool target = Arg(a, 0) == null ? !ctx.State.ToolHintOnSession : IsOn(Arg(a, 0));
            if (target != ctx.State.ToolHintOnSession) SettingsOverlay.ToggleToolHint(ctx);
            else ctx.ShowToast($"工具调用提示：{(target ? "开" : "关")}", ToastKind.Ok);
        });
        Add("tools", "/tools [on|off]", "工具集与工具清单", "界面", true, (ctx, a) =>
        {
            string sub = Arg(a, 0);
            if (!string.IsNullOrWhiteSpace(sub))
            {
                connToolSet(ctx, IsOn(sub) ? ToolSets.All : ToolSets.Off);
                return;
            }
            ctx.Ui.Open(ToolsOverlay(ctx));

            void connToolSet(TuiContext c, string value)
            {
                c.Connection.ToolSet = value;
                if (c.State.Current != null) c.State.Current.ToolSet = value;
                c.SessionSvc.Save();
                c.ShowToast($"工具集：{ToolSets.Label(value)}", ToastKind.Ok);
            }
        });
        Add("sidebar", "/sidebar [on|off]", "侧栏开关", "界面", true, (ctx, a) =>
        {
            bool target = Arg(a, 0) == null ? !ctx.State.ShowSidebar : IsOn(Arg(a, 0));
            ctx.State.ShowSidebar = target;
            if (!target) ctx.State.Focus = "input";
            ctx.Settings.ShowSidebar = target;
            ctx.SettingsService.Save();
            ctx.ShowToast($"侧边栏：{(target ? "开启" : "关闭")}", ToastKind.Ok);
        });
        Add("silent", "/silent [on|off]", "多步静默执行开关", "界面", true, (ctx, a) =>
        {
            bool target = Arg(a, 0) == null ? !ctx.State.SilentToolExec : IsOn(Arg(a, 0));
            ctx.State.SilentToolExec = target;
            ctx.Settings.SilentToolExec = target;
            ctx.SettingsService.Save();
            ctx.ShowToast($"静默执行：{(target ? "开启 · 只出最终结果" : "关闭 · 展示每步工具输出")}", ToastKind.Ok);
        });
        Add("rail", "/rail [on|off]", "右侧状态栏开关", "界面", true, (ctx, a) =>
        {
            bool target = Arg(a, 0) == null ? !ctx.State.ShowRightRail : IsOn(Arg(a, 0));
            ctx.State.ShowRightRail = target;
            ctx.Settings.ShowRightRail = target;
            ctx.SettingsService.Save();
            ctx.ShowToast($"右侧状态栏：{(target ? "开启（宽屏可见）" : "关闭")}", ToastKind.Ok);
        });
        Add("session", "/session [名称]", "无参开切换器；有参匹配并切换", "会话", true, (ctx, a) =>
        {
            string q = string.Join(" ", a).Trim();
            if (string.IsNullOrWhiteSpace(q))
            {
                ctx.Ui.Open(new SessionPickerOverlay());
                return;
            }
            // 与浮层切换同一守卫：生成中切会话会让正在写的消息落到别的会话里，必须拒绝。
            if (ctx.State.Generating) { ctx.ShowToast("生成中不能切换会话", ToastKind.Warn); return; }
            var hit = ctx.SessionSvc.Ordered()
                .Where(s => s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hit.Count == 0)
            {
                ctx.ShowToast($"未找到会话：{q}", ToastKind.Warn);
                return;
            }
            if (hit.Count > 1 && !hit.Any(s => string.Equals(s.DisplayName, q, StringComparison.OrdinalIgnoreCase)))
            {
                ctx.ShowToast($"匹配到 {hit.Count} 个会话，请再精确一点", ToastKind.Warn);
                return;
            }
            var target = hit.FirstOrDefault(s => string.Equals(s.DisplayName, q, StringComparison.OrdinalIgnoreCase)) ?? hit[0];
            ctx.SessionSvc.SwitchTo(target);
            ctx.ShowToast($"已切换到：{target.DisplayName}", ToastKind.Ok);
        });
        Add("system", "/system [提示词]", "有参直接设置；无参打开编辑", "会话", true, (ctx, a) =>
        {
            if (ctx.State.Current == null)
            {
                ctx.ShowToast("没有当前会话，请先新建会话", ToastKind.Warn);
                return;
            }
            string text = string.Join(" ", a);
            if (a.Length > 0)
            {
                ctx.State.Current.SystemPrompt = text.Trim();
                ctx.SessionSvc.Save();
                ctx.ShowToast("系统提示词已更新", ToastKind.Ok);
                return;
            }
            ctx.Ui.Open(new PromptOverlay("系统提示词", "系统提示词", ctx.State.Current.SystemPrompt,
                "留空表示不设置 · Enter 保存 · Esc 取消", value =>
                {
                    if (ctx.State.Current == null || value == null) return;
                    ctx.State.Current.SystemPrompt = value.Trim();
                    ctx.SessionSvc.Save();
                    ctx.ShowToast("系统提示词已更新", ToastKind.Ok);
                }));
        });
        Add("prompt", "/prompt", "系统提示词预设与编辑", "会话", true, (ctx, a) =>
            ctx.Ui.Open(new PromptPresetOverlay()));
        Add("typewriter", "/typewriter [on|off]", "无参翻转", "界面", false, (ctx, a) =>
        {
            bool target = Arg(a, 0) == null ? !ctx.State.Typewriter : IsOn(Arg(a, 0));
            ctx.State.Typewriter = target;
            ctx.Settings.Typewriter = target;
            ctx.SettingsService.Save();
            ctx.ShowToast($"打字机：{(target ? "开" : "关")}", ToastKind.Ok);
        });

        // 文件
        Add("attach", "/attach", "附加文件", "文件", false, (ctx, a) =>
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.DataRoot, path => ActionTable.Attach(ctx, path))));
        Add("file", "/file", "附加并立即发送", "文件", false, (ctx, a) =>
            ctx.Ui.Open(new PathPickerOverlay(ctx.Paths.DataRoot, path =>
            {
                if (ActionTable.Attach(ctx, path)) ctx.Ui.StartGeneration("请阅读并总结这个文件的内容。");
            })));
        Add("detach", "/detach", "移除附件并清块", "文件", false, (ctx, a) =>
        {
            if (ctx.State.PendingAttachment == null)
            {
                ctx.ShowToast("当前没有附件", ToastKind.Warn);
                return;
            }
            ctx.Rag.SyncDeleteSource(ctx.State.PendingAttachment.SourceId);
            ctx.State.PendingAttachment = null;
            ctx.ShowToast("已移除附件", ToastKind.Ok);
        });
        Add("reload", "/reload", "重载配置与模型", "文件", false, (ctx, a) =>
        {
            try
            {
                ctx.ConfigService.Load(ctx.ConfigService.LoadedPath);
                ctx.Ui.RefreshModels(true);
                ctx.ShowToast("配置与模型列表已重载", ToastKind.Ok);
            }
            catch (Exception ex)
            {
                ctx.ShowToast("重载失败：" + ex.Message, ToastKind.Error);
            }
        });

        // 退出
        Add("quit", "/quit", "退出保存", "系统", true, (ctx, a) => ctx.Ui.Exit());
        Add("exit", "/exit", "退出保存", "系统", true, (ctx, a) => ctx.Ui.Exit());

        // 智能路由
        Add("auto", "/auto [on|off|info]", "路由开关或信息", "路由", true, (ctx, a) =>
        {
            string arg = Arg(a, 0);
            if (arg == "info")
            {
                ctx.Ui.Open(new ReaderOverlay("路由决策", Reports.RouteInfo(ctx)));
                return;
            }
            bool target = arg == null ? !ctx.Auto.Enabled : IsOn(arg);
            ctx.Auto.Enabled = target;
            ctx.SettingsService.Save();
            ctx.ShowToast($"自动路由：{(target ? "开" : "关")}", ToastKind.Ok);
        });
        Add("route", "/route [info|unlock|lock <模型>]", "查看/解锁/锁定路由", "路由", true, (ctx, a) =>
        {
            string sub = Arg(a, 0);
            if (sub == "unlock")
            {
                ctx.Auto.LockedModelId = null;
                if (ctx.State.Current != null)
                {
                    ctx.State.Current.ModelId = "Auto";
                    ctx.SessionSvc.Save();
                }
                ctx.ShowToast("已解除路由锁定", ToastKind.Ok);
                return;
            }
            if (sub == "lock")
            {
                string id = Arg(a, 1);
                var model = id == null ? null : ctx.Models.Find(id);
                if (model == null)
                {
                    ctx.ShowToast($"模型不存在：{id}", ToastKind.Warn);
                    return;
                }
                ctx.Auto.LockedModelId = model.Id;
                if (ctx.State.Current != null)
                {
                    ctx.State.Current.ModelId = model.Id;
                    ctx.SessionSvc.Save();
                }
                ctx.ShowToast($"已锁定：{model.Id}", ToastKind.Ok);
                return;
            }
            ctx.Ui.Open(new ReaderOverlay("路由决策", Reports.RouteInfo(ctx)));
        });

        // RAG 与事实
        Add("rag", "/rag [on|off|status|index|dir <目录>|clear|query <文本>]", "RAG 控制、目录索引与检索", "检索", true, (ctx, a) =>
        {
            string sub = Arg(a, 0) ?? "status";
            switch (sub)
            {
                case "on":
                    ActionTable.SetRagEnabled(ctx, true);
                    break;
                case "off":
                    ActionTable.SetRagEnabled(ctx, false);
                    break;
                case "index":
                    ActionTable.IndexAsync(ctx);
                    break;
                case "dir":
                    string dirArg = a.Length > 1 ? string.Join(" ", a.Skip(1)) : string.Empty;
                    if (string.IsNullOrWhiteSpace(dirArg))
                    {
                        ctx.Ui.Open(new PromptOverlay("索引目录", "目录路径", Environment.CurrentDirectory, "回车开始索引文本文件", text =>
                        {
                            if (!string.IsNullOrWhiteSpace(text)) ActionTable.StartDirectoryIndex(ctx, text);
                        }));
                        break;
                    }
                    ActionTable.StartDirectoryIndex(ctx, dirArg);
                    break;
                case "clear":
                    ctx.Ui.Open(new ConfirmOverlay("清空索引", new[] { $"将清空 {ctx.Rag.IndexedCount} 个向量块。", "不可恢复。" }, true, ok =>
                    {
                        if (!ok) return;
                        ctx.Rag.ClearAll();
                        ctx.ShowToast("索引已清空", ToastKind.Ok);
                    }));
                    break;
                case "query":
                    string query = a.Length > 1 ? string.Join(" ", a.Skip(1)) : string.Empty;
                    if (query.Length == 0)
                    {
                        ctx.ShowToast("用法：/rag query <文本>", ToastKind.Warn);
                        return;
                    }
                    // 连接与端口在 UI 线程克隆快照，后台检索期间切端点不会混用配置。
                    var queryConn = ctx.Connection?.Clone() ?? new ConnectionSettings();
                    int queryPort = ctx.Launch.Port;
                    ctx.Ui.RunDetached(async c =>
                    {
                        var result = await c.Rag.RetrieveAsync(query, queryConn, queryPort, new ContextBudget(), CancellationToken.None);
                        if (!result.Available)
                        {
                            c.Ui.Post(() => c.ShowToast(result.Error, ToastKind.Warn));
                            return;
                        }
                        c.Ui.Open(new ReaderOverlay("检索结果", result.Memories.Count == 0
                            ? new List<ReaderOverlay.Line> { new("未命中记忆片段", "Muted") }
                            : result.Memories.Select(m => new ReaderOverlay.Line($"[{m.Score:0.00}] {m.SourceLabel}/{m.SourceId}", "TextDim")).ToList()));
                    }, "检索中…");
                    break;
                default:
                    ctx.Ui.Open(new ReaderOverlay("索引状态", Reports.RagStatus(ctx)));
                    break;
            }
        });
        Add("ground", "/ground [on|off|status|verify]", "事实锚定控制", "检索", true, (ctx, a) =>
        {
            string sub = Arg(a, 0) ?? "status";
            switch (sub)
            {
                case "on":
                    ctx.Ground.State.Enabled = true;
                    ctx.SettingsService.Save();
                    ctx.ShowToast("事实锚定：开启", ToastKind.Ok);
                    break;
                case "off":
                    ctx.Ground.State.Enabled = false;
                    ctx.SettingsService.Save();
                    ctx.ShowToast("事实锚定：关闭", ToastKind.Info);
                    break;
                case "verify":
                    ActionTable.VerifyLast(ctx);
                    break;
                default:
                    ctx.Ui.Open(new ReaderOverlay("事实锚定", Reports.GroundStatus(ctx)));
                    break;
            }
        });
        Add("fact", "/fact [set <key> <value>|get <key>|list|del <key>]", "用户事实读写", "检索", true, (ctx, a) =>
        {
            string sub = Arg(a, 0) ?? "list";
            switch (sub)
            {
                case "set":
                    if (a.Length < 3)
                    {
                        ctx.ShowToast("用法：/fact set <key> <value>", ToastKind.Warn);
                        return;
                    }
                    string key = a[1].Trim();
                    string value = string.Join(" ", a.Skip(2));
                    if (key.Length == 0)
                    {
                        ctx.ShowToast("用法：/fact set <key> <value>", ToastKind.Warn);
                        return;
                    }
                    var fact = ctx.Facts.Set(key, value);
                    ctx.Db.UpsertFact(fact);
                    ctx.ShowToast($"已记录：{fact.Key}", ToastKind.Ok);
                    break;
                case "get":
                    var found = ctx.Facts.Get(Arg(a, 1));
                    ctx.SystemMessage(found == null ? "未记录" : $"{found.Key} = {found.Value}");
                    break;
                case "del":
                    // Facts.Delete 内部会 Trim，投影库删除也要用同一个 Trim 后的 key，否则带空白输入会只删一半。
                    string delKey = (Arg(a, 1) ?? string.Empty).Trim();
                    bool removed = ctx.Facts.Delete(delKey);
                    if (removed) ctx.Db.DeleteFact(delKey);
                    ctx.ShowToast(removed ? $"已删除：{Arg(a, 1)}" : "未记录", removed ? ToastKind.Ok : ToastKind.Warn);
                    break;
                default:
                    var all = ctx.Facts.All;
                    ctx.SystemMessage(all.Count == 0
                        ? "用户事实：（空）"
                        : "用户事实：\n" + string.Join("\n", all.Select(f => $"  {f.Key} = {f.Value}")));
                    break;
            }
        });

        // 系统命令
        Add("sys", "/sys <子命令> [参数]", "执行本机命令", "系统", false, (ctx, a) => SysCommand(ctx, a));
        Add("shell", "/shell <命令>", "执行 shell 命令", "系统", false, (ctx, a) =>
        {
            string command = string.Join(" ", a);
            if (string.IsNullOrWhiteSpace(command))
            {
                ctx.ShowToast("用法：/shell <命令>", ToastKind.Warn);
                return;
            }
            // 破坏性命令不再硬拒绝：统一交给审批浮层，高危逐次确认，与工具调用同一套口径。
            ShellWithApproval(ctx, command);
        });

        return list;

        void AddNum(string name, string label, double min, double max, Action<TuiContext, double> apply)
        {
            Add(name, "/" + name + " <值>", "设" + label, "采样", true, (ctx, a) =>
            {
                string raw = Arg(a, 0);
                // 固定用不变文化解析（小数点始终为 .），并拒绝 NaN/Infinity：
                // Math.Clamp(NaN, min, max) 仍是 NaN，写进采样参数后会把请求与设置持久化一起弄坏。
                if (!NumberText.TryParseFinite(raw, out double v))
                {
                    ctx.ShowToast($"{label}：非法值 {raw}", ToastKind.Warn);
                    return;
                }
                if (ctx.State.Current == null) return;
                apply(ctx, Math.Clamp(v, min, max));
                ctx.SessionSvc.Save();
                ctx.ShowToast($"{label}：{Math.Clamp(v, min, max):0.##}", ToastKind.Ok);
            });
        }
    }

    /// <summary>
    /// /compact：把较早的历史消息交给当前模型压缩成一条系统摘要，替换原消息以释放上下文。
    /// 只在摘要成功返回、且会话内容在此期间没有变化（未生成、无新消息）时才真正改动历史。
    /// </summary>
    private static void CompactAsync(TuiContext ctx, string[] args)
    {
        if (ctx.State.Generating) { ctx.ShowToast("生成中不能压缩上下文", ToastKind.Warn); return; }
        var session = ctx.State.Current;
        if (session == null) { ctx.ShowToast("没有当前会话", ToastKind.Warn); return; }

        int keep = Compaction.DefaultKeep;
        if (args != null && args.Length > 0)
        {
            if (!int.TryParse(args[0], out int parsed)) { ctx.ShowToast("用法：/compact [保留条数 2-50]", ToastKind.Warn); return; }
            keep = Compaction.NormalizeKeep(parsed);
        }
        var older = Compaction.Older(session.Messages, keep);
        if (older.Count == 0)
        {
            ctx.ShowToast($"历史只有 {session.Messages.Count} 条，不足以压缩（保留 {keep} 条）", ToastKind.Info);
            return;
        }
        // 记录将被压缩消息的 Id 序列：摘要返回时逐项比对，避免“条数没变但内容被替换”时
        // 把旧摘要套到新消息上。
        var olderIds = older.Select(m => m.MessageId).ToList();

        var conn = ctx.Connection?.Clone() ?? new ConnectionSettings();
        string model = session.ModelId;
        if (string.IsNullOrEmpty(model) || model.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            model = ctx.Auto.LockedModelId
                ?? ctx.Models.Entries.FirstOrDefault(m => m.Enabled && !m.IsEmbedding && !m.Stale)?.Id;
        if (string.IsNullOrWhiteSpace(model))
        {
            ctx.ShowToast("没有可用模型，请先 /models 刷新模型列表", ToastKind.Warn);
            return;
        }

        string sid = session.Id;
        int countAtStart = session.Messages.Count;
        string transcript = Compaction.BuildTranscript(older);
        int oldTokens = older.Sum(m => TokenEstimator.Estimate(m.Content));

        ctx.Ui.RunDetached(async c =>
        {
            try
            {
                var request = new ChatClient.ChatRequest
                {
                    ApiRoot = c.ApiRoot(conn),
                    ApiKey = c.ApiKey(conn),
                    Model = model,
                    Messages = new List<object>
                    {
                        new Dictionary<string, object> { ["role"] = "user", ["content"] = Compaction.BuildPrompt(transcript) }
                    },
                    Sampling = new SamplingSettings { Temp = 0.2, MaxTokens = 1200 },
                    Thinking = ThinkingModes.Off,
                    TimeoutMin = Math.Clamp(conn.TimeoutMin <= 0 ? 3 : conn.TimeoutMin, 1, 10),
                    Protocol = ApiProtocols.For(conn),
                    MaxRetries = 1
                };
                string raw = await c.Chat.CompleteAsync(request, CancellationToken.None).ConfigureAwait(false);
                string summary = Compaction.CleanSummary(raw);
                if (string.IsNullOrWhiteSpace(summary))
                {
                    c.Ui.Post(() => c.ShowToast("压缩失败：模型返回了空摘要，历史未改动", ToastKind.Warn));
                    return;
                }
                c.Ui.Post(() =>
                {
                    var target = c.State.Sessions.FirstOrDefault(x => x.Id == sid);
                    bool samePrefix = target != null && target.Messages.Count == countAtStart && target.Messages.Count >= olderIds.Count
                        && olderIds.Select((id, i) => target.Messages[i].MessageId == id).All(ok => ok);
                    if (!samePrefix || c.State.Generating)
                    {
                        c.ShowToast("会话内容已变化，本次压缩已取消，可重新 /compact", ToastKind.Warn);
                        return;
                    }
                    var msg = c.SessionSvc.ApplyCompaction(target, older.Count, summary);
                    if (msg == null) { c.ShowToast("压缩失败：会话状态异常", ToastKind.Error); return; }
                    c.State.ContextWarned = false;
                    int saved = Math.Max(0, oldTokens - TokenEstimator.Estimate(msg.Content));
                    c.ShowToast($"已把前 {older.Count} 条历史压缩为摘要（约省 {saved} token）", ToastKind.Ok);
                });
            }
            catch (Exception ex)
            {
                c.Ui.Post(() => c.ShowToast("压缩失败：" + ex.Message + "，历史未改动", ToastKind.Warn));
            }
        }, "正在压缩上下文…");
    }

    private static void RefreshName(TuiContext ctx)
    {
        if (ctx.State.Current == null) return;
        ctx.State.Current.SamplingName = SamplingPresets.NameOf(ctx.State.Current.Sampling, out _);
    }

    private static ModelEntry MatchModel(TuiContext ctx, string keyword)
    {
        string k = keyword.Trim();
        if (k.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return new ModelEntry { Id = "Auto" };
        var exact = ctx.Models.Find(k);
        if (exact != null) return exact;
        var candidates = ctx.Models.Entries
            .Where(m => m.Id.Contains(k, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Id.StartsWith(k, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(m => ModelSources.Rank(m.Source))
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return candidates.FirstOrDefault();
    }

    /// <summary>/sys 子命令表：info/time/ps/net/env/open/clip/shell。</summary>
    private static void SysCommand(TuiContext ctx, string[] args)
    {
        string sub = args.Length == 0 ? string.Empty : args[0];
        switch (sub)
        {
            case "":
                ctx.SystemMessage("/sys 子命令：info · time · ps · net · env [NAME] · open X · clip X · shell");
                return;
            case "info":
                ctx.SystemMessage(
                    $"OS：{Environment.OSVersion}\n" +
                    $"CPU：{Environment.ProcessorCount} 核\n" +
                    $"内存：{GC.GetTotalMemory(false) / 1024 / 1024} MB（托管）\n" +
                    $".NET：{Environment.Version}\n" +
                    $"目录：{ctx.Paths.DataRoot}");
                return;
            case "time":
                var now = DateTimeOffset.Now;
                ctx.SystemMessage($"当前时间：{now:yyyy-MM-dd HH:mm:ss}\n时区：{TimeZoneInfo.Local.Id}\nUTC 偏移：{now.Offset:hh\\:mm}");
                return;
            case "ps":
                ctx.Ui.RunDetached(async c =>
                {
                    string text = await Task.Run(() =>
                    {
                        // Process 实现了 IDisposable：枚举出来的每个句柄都必须在用完后释放，
                        // 旧实现只取属性不释放，多按几次 /sys ps 会持续堆积未关闭的进程句柄。
                        var procs = Process.GetProcesses();
                        try
                        {
                            var rows = procs
                                .Select(p => new { Name = SafeName(p), Cpu = SafeCpu(p), Mem = SafeMem(p) })
                                .OrderByDescending(x => x.Cpu)
                                .Take(8)
                                .Select(x => $"  {x.Name,-28} {x.Cpu,6:0.0}s  {x.Mem / 1024 / 1024} MB");
                            return "占用 CPU 最高的进程：\n" + string.Join("\n", rows);
                        }
                        finally
                        {
                            foreach (var p in procs)
                            {
                                try { p.Dispose(); } catch { /* 已退出 */ }
                            }
                        }
                    });
                    c.Ui.Post(() => c.SystemMessage(text));
                }, "读取进程…");
                return;
            case "net":
                ctx.Ui.RunDetached(async c =>
                {
                    string output = await Task.Run(() => ToolRegistry.RunCommand(
                        OperatingSystem.IsWindows() ? "netstat -ano | findstr LISTENING" : "ss -lnt", 10, c.Tools.ToolRoot).Text);
                    c.Ui.Post(() => c.SystemMessage("监听端口：\n" + TextWidth.Limit(output, 4000)));
                }, "读取端口…");
                return;
            case "env":
                string name = args.Length > 1 ? args[1] : null;
                if (name != null)
                    ctx.SystemMessage($"{name}={Environment.GetEnvironmentVariable(name) ?? "（未设置）"}");
                else
                    ctx.SystemMessage(string.Join("\n", Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                        .Take(40).Select(e => $"{e.Key}={e.Value}")));
                return;
            case "open":
                string target = string.Join(" ", args.Skip(1));
                if (string.IsNullOrWhiteSpace(target))
                {
                    ctx.ShowToast("用法：/sys open <文件或网址>", ToastKind.Warn);
                    return;
                }
                try
                {
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    ctx.ShowToast("已打开：" + target, ToastKind.Ok);
                }
                catch (Exception ex)
                {
                    ctx.ShowToast("打开失败：" + ex.Message, ToastKind.Error);
                }
                return;
            case "clip":
                string text = string.Join(" ", args.Skip(1));
                try
                {
                    if (text.Length == 0)
                        ctx.SystemMessage("剪贴板读取需要在终端中手动粘贴（平台限制）");
                    else
                    {
                        TextCopy.TrySet(text);
                        ctx.ShowToast("已复制到剪贴板", ToastKind.Ok);
                    }
                }
                catch (Exception ex)
                {
                    ctx.ShowToast("剪贴板操作失败：" + ex.Message, ToastKind.Error);
                }
                return;
            case "shell":
                string sysCmd = string.Join(" ", args.Skip(1));
                if (string.IsNullOrWhiteSpace(sysCmd))
                {
                    ctx.ShowToast("用法：/sys shell <命令>", ToastKind.Warn);
                    return;
                }
                // 与 /shell 一致：走风险评估 + 审批浮层，不再用硬拒绝绕开策略。
                ShellWithApproval(ctx, sysCmd);
                return;
            default:
                ctx.SystemMessage($"未知子命令：{sub}");
                return;
        }
    }

    private static double SafeCpu(Process p)
    {
        try { return p.TotalProcessorTime.TotalSeconds; } catch { return 0; }
    }

    private static long SafeMem(Process p)
    {
        try { return p.WorkingSet64; } catch { return 0; }
    }

    private static string SafeName(Process p)
    {
        try { return p.ProcessName; } catch { return "?"; }
    }

    /// <summary>
    /// 工具面板（/tools 与 -Overlay tools 共用）：工具集两态、确认策略、工具根目录、
    /// 12 个工具（名字 / 参数 / 风险 / 用途）与本会话白名单。
    /// </summary>
    public static ReaderOverlay ToolsOverlay(TuiContext ctx)
    {
        var lines = new List<ReaderOverlay.Line>
        {
            new("工具集与策略", "Accent", true),
            new($"  工具集    {ToolSets.Label(ctx.EffectiveToolSet())}（只有 关闭 / 全集 两态）", "TextDim"),
            new($"  确认策略  {ToolPolicies.Label(ctx.Connection.ToolPolicy)}；高危操作始终先询问", "TextDim"),
            new($"  工具根目录 {ctx.Tools.ToolRoot}", "Muted"),
            new(string.Empty),
            new("工具清单", "Accent", true)
        };
        foreach (var tool in ctx.Tools.All.OrderBy(t => t.Name, StringComparer.Ordinal))
            lines.Add(new($"  {TextWidth.Pad(tool.Name, 14)}{TextWidth.Pad(tool.Params, 22)} {RiskWord(tool.BaseRisk)}  {TextWidth.Trim(tool.Purpose, 44)}", "TextDim"));
        var allow = ctx.State.Current?.ToolAllowlist;
        int white = allow?.Count ?? 0;
        lines.Add(new(string.Empty));
        lines.Add(new($"本会话白名单：{(white == 0 ? "（空）" : string.Join(", ", allow))}", "Muted"));
        lines.Add(new("切换：/tools on | /tools off；清空白名单请在设置中心 → 连接 → 本会话工具白名单", "Faint"));
        return new ReaderOverlay("工具", lines);
    }

    private static string RiskWord(RiskLevel level) => level switch
    {
        RiskLevel.High => "高危",
        RiskLevel.Medium => "中危",
        _ => "常规"
    };

    /// <summary>
    /// /shell 与 /sys shell 的统一入口：先按 run_command 的口径评估风险，
    /// 命中询问条件时弹 TUI 内部审批浮层，拒绝则不动手。
    /// </summary>
    private static void ShellWithApproval(TuiContext ctx, string command)
    {
        ctx.Ui.RunDetached(async c =>
        {
            var argList = new[] { new ToolArg("command", command) };
            string argsJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command });
            var risk = c.ToolExec.EvaluateRisk("run_command", argsJson);
            var session = c.State.Current;
            bool whitelisted = session?.ToolAllowlist != null && session.ToolAllowlist.Contains("run_command");
            if (ToolRegistry.NeedsApproval(risk, c.Connection.ToolPolicy, whitelisted))
            {
                var decision = await c.ToolApproval.AskToolAsync(
                    new ToolApprovalRequest("run_command", "在工具根目录执行一条 shell 命令并回传输出", risk, risk.Reasons, argList),
                    CancellationToken.None);
                if (decision == ToolDecision.Deny)
                {
                    c.Ui.Post(() => c.ShowToast("已取消执行", ToastKind.Warn));
                    return;
                }
                if (decision == ToolDecision.AllowSession && risk.Level < RiskLevel.High)
                {
                    // 旧会话手工改出来的 JSON 可能没有白名单字段，先补集合再写，避免 NRE
                    if (session != null)
                    {
                        session.ToolAllowlist ??= new List<string>();
                        if (!session.ToolAllowlist.Contains("run_command")) session.ToolAllowlist.Add("run_command");
                        c.SessionSvc.Save();
                    }
                }
            }
            string output = await Task.Run(() => ToolRegistry.RunCommand(command, 20, c.Tools.ToolRoot).Text);
            c.Ui.Post(() => c.SystemMessage("$ " + command + "\n" + output));
        }, "执行命令…");
    }

    /// <summary>
    /// /copy：默认复制最后一条回答，code 只取最近一个代码块，all 导出整段对话文本。
    /// 终端里没法可靠选中长文本，这个命令补的就是"把结果带走"这一步。
    /// </summary>
    private static void CopyOut(TuiContext ctx, string mode)
    {
        var session = ctx.State.Current;
        if (session == null || session.Messages.Count == 0)
        {
            ctx.ShowToast("当前会话没有内容可复制", ToastKind.Warn);
            return;
        }

        string kind = string.IsNullOrWhiteSpace(mode) ? "last" : mode.Trim().ToLowerInvariant();
        string text;
        switch (kind)
        {
            case "all":
                text = string.Join("\n\n", session.Messages
                    .Where(m => !m.IsTool && !string.IsNullOrWhiteSpace(m.Content))
                    .Select(m => $"{(m.IsUser ? "你" : "Crux")}：{m.Content}"));
                break;
            case "code":
                // 最近一个代码块不一定在最后一条回答里（最后一条可能只是纯文字说明），
                // 从最新回答往回逐条找，避免“明明刚才给过代码却提示没有代码块”。
                text = ExtractLastCodeBlockFromSession(session);
                if (string.IsNullOrEmpty(text))
                {
                    ctx.ShowToast("最近的回答里没有代码块", ToastKind.Warn);
                    return;
                }
                break;
            case "last":
                text = session.Messages.LastOrDefault(m => m.Role == "assistant")?.Content ?? string.Empty;
                break;
            default:
                ctx.ShowToast("用法：/copy [last|code|all]", ToastKind.Warn);
                return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ctx.ShowToast("没有可复制的内容", ToastKind.Warn);
            return;
        }

        try
        {
            TextCopy.TrySet(text);
            ctx.ShowToast($"已复制 {text.Length} 字到剪贴板", ToastKind.Ok);
        }
        catch (Exception ex)
        {
            ctx.ShowToast("复制失败：" + ex.Message, ToastKind.Error);
        }
    }

    /// <summary>
    /// 取 Markdown 里最后一个闭合围栏代码块的内容；没有围栏时返回空。
    /// 旧实现从尾部倒找两行 ```，遇到末尾未闭合的围栏时会把上一块的结束码当开始码，
    /// 结果返回两段代码之间的普通文本；改为正向成对扫描，未闭合的尾块直接忽略。
    /// </summary>
    public static string ExtractLastCodeBlock(string content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        int open = -1;
        string last = null;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) continue;
            if (open < 0)
            {
                open = i;
                continue;
            }
            if (i - open > 1)
                last = string.Join("\n", lines.Skip(open + 1).Take(i - open - 1));
            open = -1;
        }
        return string.IsNullOrEmpty(last) ? null : last;
    }

    /// <summary>从最新一条 assistant 回答向前找第一个含闭合围栏代码块的回答。</summary>
    public static string ExtractLastCodeBlockFromSession(Session session)
    {
        if (session?.Messages == null) return null;
        for (int i = session.Messages.Count - 1; i >= 0; i--)
        {
            var m = session.Messages[i];
            if (m == null || m.Role != "assistant") continue;
            string code = ExtractLastCodeBlock(m.Content);
            if (!string.IsNullOrEmpty(code)) return code;
        }
        return null;
    }

    /// <summary>/find：在所有会话的消息里做一次包含匹配，结果按会话分组展示。</summary>
    private static void Find(TuiContext ctx, string keyword)
    {
        string key = (keyword ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            ctx.ShowToast("用法：/find <关键字>", ToastKind.Warn);
            return;
        }

        var lines = new List<ReaderOverlay.Line>
        {
            new($"搜索：{key}", "Accent", true),
            new(string.Empty)
        };

        int hits = 0;
        foreach (var session in ctx.SessionSvc.Ordered())
        {
            var matches = session.Messages
                .Where(m => !string.IsNullOrEmpty(m.Content) && m.Content.Contains(key, StringComparison.OrdinalIgnoreCase))
                .Take(8)
                .ToList();
            if (matches.Count == 0) continue;

            lines.Add(new($"  {session.DisplayName}（{session.Messages.Count} 条）", "Info", true));
            foreach (var m in matches)
            {
                string role = m.IsUser ? "你" : m.IsAssistant ? "Crux" : m.Role;
                string excerpt = TextWidth.SingleLine(m.Content);
                int at = excerpt.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                if (at > 20)
                {
                    // 截取固定回退 12 个字符作为上下文；用代理对安全切片，避免正好切在 emoji 中间。
                    string tail = TextWidth.SafeSlice(excerpt, at - 12, excerpt.Length - (at - 12));
                    excerpt = "…" + tail;
                }
                lines.Add(new($"    {role} · {TextWidth.Trim(excerpt, 64)}", "TextDim"));
                hits++;
            }
            lines.Add(new(string.Empty));
            if (hits >= 60) break;
        }

        if (hits == 0)
        {
            lines.Add(new("  （没有匹配的消息）", "Muted"));
        }
        else
        {
            lines.Add(new($"共 {hits} 处匹配；/session <名称> 切到对应会话", "Faint"));
        }
        ctx.Ui.Open(new ReaderOverlay("搜索结果", lines));
    }

}

/// <summary>
/// 剪贴板写入的平台适配。统一委托给 Crux.Tools.Clipboard：Windows 走 PowerShell Set-Clipboard
/// 并用 Base64 传正文，中文、换行、引号都不会被 cmd.exe / clip.exe 的代码页转坏；
/// 其它平台沿用 wl-copy / xclip。
/// </summary>
internal static class TextCopy
{
    public static void TrySet(string text)
    {
        Clipboard.WriteText(text);
    }
}
