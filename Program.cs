using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Debug;
using Crux.Input;
using Crux.Intel;
using Crux.Models;
using Crux.Services;
using Crux.Storage;
using Crux.Tools;
using Crux.Ui;

namespace Crux;

/// <summary>
/// 进程入口：命令行解析 → 终端能力检测 → 服务装配（启动时序 1–11 步）→ 主循环。
/// </summary>
public static class Program
{
    private static int Main(string[] args)
    {
        var options = ParseArguments(args);
        var term = Terminal.Detect();

        // 先统一编码，后面任何一句提示都不会乱码；参数问题必须在接管整屏之前输出，
        // 否则会被第一帧画面覆盖掉。
        Terminal.PrepareTextConsole();
        foreach (var warning in options.Warnings) Console.Error.WriteLine("参数提示：" + warning);

        // 交互模式靠 Console.ReadKey 收键：输入被重定向时根本收不到按键，
        // 与其黑屏空转，不如直接说明该怎么用。
        if (options.Interactive && Console.IsInputRedirected)
        {
            Console.Error.WriteLine("E9002 交互界面需要真实终端，当前输入被重定向");
            Console.Error.WriteLine("  管道/CI 中请用：-SelfTest（自检）· -Headless /status（命令）· -Dump 120 32（界面快照）");
            return 2;
        }

        // 只有交互界面才接管整屏；自检、快照、批处理都保持在普通文本输出里，
        // 否则切到备用屏后退出会把结果一起抹掉。
        if (options.Interactive) Terminal.Setup("Crux · 终端智能工作台" + (options.TestMode ? "「内部调试」" : string.Empty), term);

        var paths = new PathService();
        var log = new LogService(paths.LogPath, paths.ErrorLogPath);
        try
        {
            // 自检只跑纯函数与临时目录，不建上下文、不碰会话/设置/数据库。
            if (options.SelfTest)
            {
                int code = SelfTest.Run(paths.DataRoot);
                Terminal.Restore(term);
                return code;
            }

            paths.EnsureDirectories();

            // 调试模式：/TestMode 只是申请，放行与否由程序目录下的 Authorization 文件决定。
            DebugGrant grant = null;
            if (options.TestMode)
            {
                if (DebugAuth.TryLoad(paths, out grant, out string authError, out string authPath))
                {
                    paths.EnsureDebugDirectories();
                }
                else
                {
                    Terminal.Restore(term);
                    Console.Error.WriteLine("调试模式未启用（E7001）");
                    Console.Error.WriteLine("  " + authError);
                    if (authPath != null) Console.Error.WriteLine("  文件：" + authPath);
                    else Console.Error.WriteLine("  已查找：" + string.Join(" ； ", DebugAuth.Candidates(paths)));
                    log.Warn("调试模式未启用：" + authError);
                    return 3;
                }
            }

            var ctx = CreateContext(options, term, paths, log);
            if (grant != null) AttachDebugMode(ctx, options, grant, paths, log);

            if (options.Dump)
            {
                var dumpApp = new TuiApp(ctx);
                if (options.Demo) DemoData.Seed(ctx);
                if (!string.IsNullOrEmpty(options.DumpOverlay))
                {
                    // 尺寸在 Overlay.OnOpen 里定，Open 自己会调用，重复调用会让 Bounds 重算两次。
                    ctx.Ui.Open(OverlayFactory.Create(options.DumpOverlay, ctx));
                }
                int w = options.DumpWidth > 0 ? options.DumpWidth : 120;
                int h = options.DumpHeight > 0 ? options.DumpHeight : 32;
                foreach (var line in dumpApp.RenderSnapshot(w, h, !string.IsNullOrEmpty(options.DumpOverlay))) Console.WriteLine(line);
                Terminal.Restore(term);
                return 0;
            }

            if (options.HeadlessMode)
            {
                int code = HeadlessRunner.Run(ctx, options.Headless);
                Terminal.Restore(term);
                return code;
            }

            if (options.TestMode && options.TestBatch)
            {
                int code = RunDebugBatch(ctx, options);
                Terminal.Restore(term);
                return code;
            }

            var app = new TuiApp(ctx);
            // 调试模式直接落到工作台：进来就能选用例，不必先记命令。
            if (ctx.Debug != null && !options.NoWorkbench) app.Open(new Ui.Overlays.TestWorkbenchOverlay());
            app.Run();
            return 0;
        }
        catch (TuiError te)
        {
            Terminal.Restore(term);
            Console.Error.WriteLine(te.Block());
            log.Error($"{te.Code} {te.Title}：{te.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            Terminal.Restore(term);
            Console.Error.WriteLine("启动失败：E9001 " + ex.Message);
            log.Error(ex, "启动失败");
            return 1;
        }
    }

    /// <summary>把调试能力挂到上下文上，并注册只在调试模式存在的命令。</summary>
    private static void AttachDebugMode(TuiContext ctx, LaunchOptions options, DebugGrant grant, PathService paths, LogService log)
    {
        ctx.Debug = new DebugSession(grant, paths, log);
        DebugCommands.Register();
        ActionTable.RegisterDebugAction();
        ctx.Debug.RefreshCaseStats(paths);
        ctx.Debug.Audit("进入", options.TestBatch ? "批处理" : "交互");
    }

    /// <summary>
    /// 调试模式的批处理入口（TUI.exe /TestMode /Run:cases.json）：不启动界面，跑完用例把汇总写到标准输出，
    /// 退出码 0 表示全部通过、1 表示存在失败用例，便于 CI 直接判定。
    /// </summary>
    private static int RunDebugBatch(TuiContext ctx, LaunchOptions options)
    {
        try
        {
            string file = DebugCommands.ResolveCaseFile(ctx, options.TestCases);
            if (file == null)
            {
                Console.Error.WriteLine("E7002 用例文件不存在：" + (options.TestCases ?? "（未指定）"));
                Console.Error.WriteLine("  用 /Cases:<文件> 指定，或把用例放进 " + ctx.Paths.DebugCasesDir);
                return 3;
            }

            var set = DebugCaseFile.Load(file);
            var runOptions = new DebugRunOptions
            {
                Model = options.TestModel,
                Concurrency = Math.Clamp(options.TestConcurrency, 1, 8),
                TimeoutSec = Math.Clamp(options.TestTimeoutSec, 5, 900),
                TagFilter = options.TestTag,
                StopOnFail = options.TestStopOnFail,
                SystemOverride = options.TestSystem,
                Note = "批处理"
            };
            DebugCommands.AddAllowTools(runOptions, options.TestAllowTools);

            if (!options.TestQuiet)
            {
                Console.WriteLine($"批量调试 {set.DisplayName} · {set.Cases.Count} 条 · 并发 {runOptions.Concurrency}");
                foreach (var w in set.Warnings) Console.WriteLine("  提示：" + w);
            }

            var progress = new Progress<DebugProgress>(p =>
            {
                if (options.TestQuiet || p.Last == null) return;
                Console.WriteLine($"  [{p.Done}/{p.Total}] {(p.Last.Ok ? "PASS" : "FAIL")} {p.Last.CaseId} {p.Last.LatencyMs}ms {p.Last.Chars}字");
            });

            CancellationToken token = CancellationToken.None;
            string reason = null;
            bool begun = ctx.Debug != null && ctx.Debug.TryBegin($"批处理 {set.DisplayName}", out token, out reason);
            if (!begun)
            {
                Console.Error.WriteLine("无法开始批量调试：" + (reason ?? "调试会话不可用"));
                return 3;
            }

            DebugRunSummary summary = null;
            try
            {
                summary = new DebugRunner(ctx)
                    .RunAsync(set, runOptions, progress, token)
                    .GetAwaiter().GetResult();
            }
            finally
            {
                ctx.Debug.EndRun(summary);
            }

            Console.WriteLine();
            Console.WriteLine($"结果：{summary.Passed}/{summary.Total} 通过（{summary.PassRate:0.0}%）· 平均 {summary.AvgLatencyMs:0}ms · p95 {summary.PercentileLatency(0.95)}ms · {summary.TotalTokens} token");
            foreach (var failed in summary.Results.Where(r => !r.Ok).Take(20))
                Console.WriteLine($"  FAIL {failed.CaseId}：{failed.Error ?? string.Join("；", failed.Failures)}");
            Console.WriteLine("报告：" + summary.ReportPath);
            Console.WriteLine("对话：" + summary.TranscriptPath);
            return summary.Failed == 0 ? 0 : 1;
        }
        catch (TuiError te)
        {
            Console.Error.WriteLine(te.Block());
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("E9001 批处理失败：" + ex.Message);
            return 1;
        }
    }

    /// <summary>启动时序第 4–11 步：目录、配置、状态、会话、索引、投影库、向量库。</summary>
    public static TuiContext CreateContext(LaunchOptions options, TerminalInfo term, PathService paths, LogService log)
    {
        var configService = new ConfigService(log);
        configService.Load(paths.ResolveConfigPath(options.ConfigFile));
        // 命令行显式给的监听地址优先于配置文件，便于临时指向另一台端点。
        if (!string.IsNullOrWhiteSpace(options.HostAddress)) configService.Config.Host = options.HostAddress.Trim();

        var settingsService = new SettingsService(paths, log);
        settingsService.Load();
        var settings = settingsService.Settings;

        var theme = ThemeCatalog.Resolve(string.IsNullOrEmpty(options.Theme) ? settings.ThemeName : options.Theme);
        var painter = new Painter(term.Mode, theme);
        var http = HttpFactory.Create();
        var endpoints = new EndpointResolver(configService.Config);
        var chat = new ChatClient(http, endpoints, log);
        var embeddings = new EmbeddingClient(http, log);
        var models = new ModelCatalogService(paths, configService.Config, log, http, endpoints)
        {
            ExtraModelDir = options.ModelDir
        };

        var factStore = new FactStore(paths.FactStorePath, log);
        factStore.Load();

        var vectorStore = new VectorStore(paths.VectorIndexPath, paths.VectorMetaPath, log);
        var rag = new RagService(paths, log, vectorStore, embeddings, endpoints, models, settings.Rag, configService.Config);
        var db = new ProjectionDb(paths.ProjectionDbPath, log);
        try
        {
            db.EnsureSchema();
        }
        catch (Exception ex)
        {
            // 投影库是从 JSON 派生的只读副本：初始化不了就降级运行，不能拖垮整个工作台。
            log.Error(ex, "投影库初始化失败，本次以降级模式运行");
        }
        var ground = new GroundService(db, factStore, rag, settings.Ground, log);

        var tools = new ToolRegistry(string.IsNullOrWhiteSpace(configService.Config.ToolRoot) ? paths.LocalRoot : configService.Config.ToolRoot, paths.DataRoot);
        var toolExec = new ToolExecutor(tools);
        var router = new AutoRouter(settings.SmallThinkThresholdB);

        var state = new AppState
        {
            Typewriter = settings.Typewriter,
            TypewriterCps = settings.TypewriterCps <= 0 ? 120 : settings.TypewriterCps,
            SilentToolExec = settings.SilentToolExec,
            ShowRightRail = settings.ShowRightRail,
            ShowSidebar = !options.NoSidebar && settings.ShowSidebar,
            ShowResponseTime = settings.ShowResponseTime,
            ThemeName = theme.Key,
            SmallThinkThresholdB = settings.SmallThinkThresholdB <= 0 ? 2 : settings.SmallThinkThresholdB,
            ToolHintOnSession = settings.ToolHintOnSession,
            SidebarGroup = settings.SidebarGroup
        };

        // 首屏模型清单：本地 GGUF + 缓存，含失效回退
        models.LoadStatic(settings);

        var sessionStore = new SessionStore(paths, log);
        var sessions = sessionStore.LoadAll();
        var sessionService = new SessionService(state, sessionStore, db, rag, log, () => options.Model ?? "Auto");

        var ctx = new TuiContext
        {
            Launch = options,
            Term = term,
            Theme = theme,
            Glyphs = term.Glyphs,
            Painter = painter,
            Paths = paths,
            Log = log,
            ConfigService = configService,
            SettingsService = settingsService,
            Sessions = sessionStore,
            Exporter = new Exporter(paths),
            Facts = factStore,
            Http = http,
            Endpoints = endpoints,
            Chat = chat,
            Embeddings = embeddings,
            Models = models,
            Tools = tools,
            ToolExec = toolExec,
            Router = router,
            Vectors = vectorStore,
            Rag = rag,
            Db = db,
            Ground = ground,
            SessionSvc = sessionService,
            State = state,
            Budget = new ContextBudget
            {
                MaxInjected = configService.Config.MaxInjected,
                FactShare = configService.Config.FactShare,
                RagShare = settings.Rag.Budget,
                ReservedForReply = 1024
            }
        };

        // 所有设置保存前统一回填运行时状态，避免 Auto 开关等字段只在退出时落盘。
        settingsService.BeforeSave = s =>
        {
            s.AutoEnabled = ctx.Auto.Enabled;
            s.Auto = ctx.Auto.Preferences;
            s.LastSessionId = state.CurrentSessionId;
            s.SidebarGroup = state.SidebarGroup;
            s.ThemeName = state.ThemeName;
            s.ShowSidebar = state.ShowSidebar;
            s.ShowRightRail = state.ShowRightRail;
            s.Typewriter = state.Typewriter;
            s.TypewriterCps = state.TypewriterCps;
            s.SilentToolExec = state.SilentToolExec;
            s.ShowResponseTime = state.ShowResponseTime;
            s.ToolHintOnSession = state.ToolHintOnSession;
            s.SmallThinkThresholdB = state.SmallThinkThresholdB;
            s.Rag = rag.State;
            s.Ground = ground.State;
        };

        // Auto 路由开关随设置文件持久化；偏好参数与开关分开存储。
        ctx.Auto.Enabled = settings.AutoEnabled;
        ctx.Auto.Preferences = settings.Auto ?? new RouterPreferences();
        ctx.StateRouter.LockedModelId = null;

        sessionService.Attach(sessions);
        if (state.Sessions.Count == 0) sessionService.Create("主对话");

        string lastId = settings.LastSessionId;
        if (!string.IsNullOrEmpty(lastId))
        {
            var last = state.Sessions.FirstOrDefault(s => s.Id == lastId);
            if (last != null) sessionService.SwitchTo(last);
        }
        if (state.Current == null && state.Sessions.Count > 0) sessionService.SwitchTo(state.Sessions[0]);

        // 命令行指定的模型与采样必须落在"最终当前会话"上：
        // 早期版本写在恢复上次会话之前，切回旧会话后就被覆盖了。
        if (options.Model is { Length: > 0 } && state.Current != null)
        {
            state.Current.ModelId = options.Model;
            models.EnsureManual(options.Model, ctx.Connection);
        }
        if (options.Sampling is { Length: > 0 } && state.Current != null)
        {
            state.Current.Sampling = SamplingPresets.ToSettings(SamplingPresets.Get(options.Sampling));
            state.Current.SamplingName = options.Sampling;
        }

        // 投影库重建（JSON → SQLite，只读派生数据）
        db.Rebuild(state.Sessions, factStore.All, models.Entries, Array.Empty<RouteDecision>());

        // 向量索引：仅在 RAG 开启时载入
        if (settings.Rag.Enabled) vectorStore.Load(settings.Rag.Dim);

        state.ContextLimit = configService.Config.ContextWindow;
        return ctx;
    }

    /// <summary>
    /// 命令行参数解析。开关同时支持 -Key 与 /Key 两种前缀、以及 /Key:value 的内联写法，
    /// 便于在 Windows 终端里按习惯输入（TUI.exe /TestMode）。
    /// </summary>
    public static LaunchOptions ParseArguments(string[] args)
    {
        var o = new LaunchOptions();
        int index = 0;
        bool headlessActive = false;

        string Peek(int offset) => index + offset < args.Length ? args[index + offset] : null;
        string Value(string inline)
        {
            if (inline != null) return inline;
            if (index + 1 >= args.Length) return null;
            index++;
            return args[index];
        }

        while (index < args.Length)
        {
            string a = args[index] ?? string.Empty;
            if (a.Length == 0)
            {
                index++;
                continue;
            }

            // Headless 开始后，以 "/" 开头的是待执行命令而不是开关，必须先于开关解析判断。
            if ((headlessActive || o.HeadlessMode) && a.StartsWith("/", StringComparison.Ordinal))
            {
                AddHeadlessToken(o, a);
                index++;
                continue;
            }
            if (a[0] != '-' && a[0] != '/')
            {
                AddHeadlessToken(o, a);
                index++;
                continue;
            }

            string key = a.Substring(1);
            string inline = null;
            int colon = key.IndexOf(':');
            if (colon >= 0)
            {
                inline = key.Substring(colon + 1);
                key = key.Substring(0, colon);
            }

            switch (NormalizeKey(key))
            {
                case "configfile": o.ConfigFile = Value(inline); break;
                case "modeldir": o.ModelDir = Value(inline); break;
                case "model": o.Model = Value(inline); break;
                case "sampling": o.Sampling = Value(inline); break;
                case "theme": o.Theme = Value(inline); break;
                case "port":
                    string portText = Value(inline);
                    if (int.TryParse(portText, out int port) && port is > 0 and <= 65535) o.Port = port;
                    else o.Warnings.Add($"端口无效：{portText ?? "(空)"}，已忽略");
                    break;
                case "hostaddress": o.HostAddress = Value(inline) ?? "127.0.0.1"; break;
                case "editor": o.Editor = Value(inline) ?? "auto"; break;
                case "skipsetup": o.SkipSetup = true; break;
                case "resetsetup": o.ResetSetup = true; break;
                case "nosplash": o.NoSplash = true; break;
                case "nosidebar": o.NoSidebar = true; break;
                case "demo": o.Demo = true; break;
                case "overlay":
                    o.DumpOverlay = Value(inline);
                    o.Dump = true;
                    o.NoSplash = true;
                    o.SkipSetup = true;
                    break;
                case "dump":
                    o.Dump = true;
                    o.NoSplash = true;
                    o.SkipSetup = true;
                    if (inline == null && int.TryParse(Peek(1), out int dumpWidth) && int.TryParse(Peek(2), out int dumpHeight))
                    {
                        o.DumpWidth = dumpWidth;
                        o.DumpHeight = dumpHeight;
                        index += 2;
                    }
                    break;
                case "selftest":
                    o.SelfTest = true;
                    o.SkipSetup = true;
                    o.NoSplash = true;
                    break;
                case "headless":
                    headlessActive = true;
                    o.SkipSetup = true;
                    o.NoSplash = true;
                    break;
                case "testmode":
                case "debug":
                    o.TestMode = true;
                    o.SkipSetup = true;
                    o.NoSplash = true;
                    break;
                case "run":
                case "cases":
                    o.TestBatch = true;
                    o.TestCases = Value(inline);
                    break;
                case "concurrency":
                    if (int.TryParse(Value(inline), out int cc)) o.TestConcurrency = Math.Clamp(cc, 1, 8);
                    else o.Warnings.Add("并发数无效，已按 1 执行");
                    break;
                case "timeout":
                    if (int.TryParse(Value(inline), out int ts)) o.TestTimeoutSec = Math.Clamp(ts, 5, 900);
                    else o.Warnings.Add("超时时间无效，已用默认 120s");
                    break;
                case "tag":
                    o.TestTag = Value(inline);
                    break;
                case "system":
                    o.TestSystem = Value(inline);
                    break;
                case "allowtools":
                    o.TestAllowTools = Value(inline);
                    break;
                case "stoponfail":
                    o.TestStopOnFail = inline == null || !inline.Equals("false", StringComparison.OrdinalIgnoreCase);
                    break;
                case "quiet":
                    o.TestQuiet = true;
                    break;
                case "noworkbench":
                    o.NoWorkbench = true;
                    break;
                default:
                    o.Warnings.Add($"未识别的参数：{a}（已忽略）");
                    break;
            }
            index++;
        }

        // /Run 只有在调试模式成立时才有意义；单独出现时按普通参数忽略。
        if (!o.TestMode)
        {
            o.TestBatch = false;
            o.TestCases = null;
        }
        else
        {
            o.SkipSetup = true;
            o.NoSplash = true;
        }
        return o;
    }

    /// <summary>
    /// 参数名归一化：忽略大小写、连字符、下划线与点号，
    /// 这样 /StopOnFail、/stop-on-fail、-Stop_On_Fail 都能落到同一个分支。
    /// </summary>
    private static string NormalizeKey(string key) =>
        (key ?? string.Empty).Replace("-", string.Empty).Replace("_", string.Empty).Replace(".", string.Empty).ToLowerInvariant();

    /// <summary>Headless 命令收集：以 "/" 开头的是新命令，其余词并入上一条命令的参数。</summary>
    private static void AddHeadlessToken(LaunchOptions o, string token)
    {
        if (o.Headless.Count == 0 || token.StartsWith("/", StringComparison.Ordinal)) o.Headless.Add(token);
        else o.Headless[o.Headless.Count - 1] = o.Headless[o.Headless.Count - 1] + " " + token;
    }
}

/// <summary>
/// Headless 模式：非交互执行一批斜杠命令并输出结果，便于 CI 冒烟测试。
/// 不进入主循环、不接管终端绘制。
/// </summary>
public static class HeadlessRunner
{
    public static int Run(TuiContext ctx, List<string> commands)
    {
        ctx.Ui = new HeadlessUiHost(ctx);
        ctx.Confirm = new DenyConfirm();
        ctx.ToolApproval = new DenyApproval();
        int failed = 0;
        foreach (var raw in commands)
        {
            string cmd = raw.StartsWith("/") ? raw : "/" + raw;
            try
            {
                // 只回显本次命令新增的系统消息，避免把历史内容误当成本次输出
                int before = ctx.State.Current?.Messages.Count ?? 0;
                bool found = SlashCommands.TryExecute(cmd, ctx);
                var added = ctx.State.Current?.Messages.Skip(before).ToList() ?? new List<Message>();
                string output = added.Count > 0
                    ? string.Join(" / ", added.Select(m => TextWidth.SingleLine(m.Content)))
                    : "(无输出)";
                Console.WriteLine($"[{(found ? "OK" : "UNKNOWN")}] {cmd}");
                Console.WriteLine("  " + TextWidth.Limit(output, 400));
                if (!found) failed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {cmd} → {ex.Message}");
                failed++;
            }
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>无界面宿主：把浮层降级为一行标记，避免 Headless 模式依赖终端。</summary>
    private sealed class HeadlessUiHost : IUiHost
    {
        private readonly TuiContext _ctx;
        public HeadlessUiHost(TuiContext ctx) { _ctx = ctx; }
        public int ChatWidth => 80;
        public void Open(Overlay overlay)
        {
            Console.WriteLine($"[panel] {overlay.Title}");
            // 阅读器类面板在 Headless 下输出正文，否则 CI 冒烟只能看到空标题。
            if (overlay is Ui.Overlays.ReaderOverlay reader)
                foreach (var line in reader.Lines)
                    if (!string.IsNullOrEmpty(line.Text)) Console.WriteLine("  " + TextWidth.SingleLine(line.Text));
        }
        public void CloseTop() { }
        public void CloseAll() { }
        public void Exit() { }
        public void Repaint() { }
        public void StartGeneration(string text) => Console.WriteLine("[send] " + TextWidth.SingleLine(text));
        public void Regenerate() => Console.WriteLine("[retry]");
        public void Interrupt() { }
        public void NewSession(string name = null) => Console.WriteLine("[new-session] " + (name ?? ""));
        public void SwitchSession(Session session) => Console.WriteLine("[switch] " + session.DisplayName);
        public void SetTheme(string key) => Console.WriteLine("[theme] " + key);
        public void RefreshModels(bool force) => Console.WriteLine("[refresh-models]");
        public void TestConnection() => Console.WriteLine("[connection-test]");
        public void ScrollToBottom() { }
        public void ScrollToMessage(string messageId) { }
        public void ApplySessionSettings() { }
        public void RunDetached(Func<TuiContext, Task> work, string busyText) => work(_ctx).GetAwaiter().GetResult();
        public void Post(Action action) => action?.Invoke();
    }

    private sealed class DenyConfirm : IConfirmBroker
    {
        public Task<bool> AskAsync(string title, IReadOnlyList<string> lines, bool danger, CancellationToken ct) => Task.FromResult(false);
    }

    /// <summary>Headless 下没有可交互的审批浮层，一律按拒绝处理，避免无头跑批时悄悄执行高危操作。</summary>
    private sealed class DenyApproval : IToolApprovalBroker
    {
        public Task<Tools.ToolDecision> AskToolAsync(Tools.ToolApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(Tools.ToolDecision.Deny);
    }
}

/// <summary>
/// 纯函数自检（-SelfTest）：不建界面、不连网络、不读用户数据，只在临时目录里跑
/// 工具集归一、风险判定、调用文本解析/剥离、算术与提示词装配的断言，供改完代码先自证一遍。
/// </summary>
public static class SelfTest
{
    private static int _pass;
    private static int _fail;

    public static int Run(string dataRoot = null)
    {
        Console.WriteLine("Crux · C# 自检（-SelfTest）");
        Console.WriteLine();

        Section("工具集");
        Check("空值归一为全集", ToolSets.Normalize(null) == ToolSets.All);
        Check("teaching 归一为全集", ToolSets.Normalize("teaching") == ToolSets.All);
        Check("full 归一为全集", ToolSets.Normalize("full") == ToolSets.All);
        Check("off 仍为关闭", ToolSets.Normalize("off") == ToolSets.Off);
        Check("两态循环 off→all", ToolSets.Next("off") == ToolSets.All);
        Check("两态循环 all→off", ToolSets.Next("all") == ToolSets.Off);
        Check("标签只有关闭/全集", ToolSets.Label("teaching") == "全集" && ToolSets.Label("off") == "关闭");

        Section("调用文本解析");
        Check("tag 对解析", ParseName("<tool_call>{\"name\":\"calc\",\"arguments\":{\"expression\":\"1+1\"}}</tool_call>") == "calc");
        Check("方括号 tag 解析", ParseName("[TOOL_CALL]{\"name\":\"get_time\",\"arguments\":{}}[/TOOL_CALL]") == "get_time");
        Check("围栏 JSON 解析", ParseName("```json\n{\"name\":\"list_files\",\"arguments\":{\"path\":\".\"}}\n```") == "list_files");
        Check("Action 三段式解析", ParseName("Action: calc\nAction Input: {\"expression\":\"2*3\"}") == "calc");
        Check("function 标签解析", ParseName("<function=get_time>{}") == "get_time");
        Check("✿FUNCTION✿/✿ARGS✿ 解析", ParseName("✿FUNCTION✿: calc\n✿ARGS✿: {\"expression\":\"3\"}") == "calc");
        Check("裸 JSON 解析", ParseName("{\"name\":\"calc\",\"arguments\":{\"expression\":\"1\"}}") == "calc");
        Check("普通 JSON 不误判", ToolCallParser.Parse("```json\n{\"a\":1,\"b\":2}\n```").Count == 0);

        Section("调用文本剥离");
        Check("剥离 tag 对", !ToolCallParser.StripTags("<tool_call>{\"name\":\"calc\"}</tool_call>剩下的话").Contains("tool_call"));
        Check("剥离围栏 JSON", !ToolCallParser.StripTags("先看：\n```json\n{\"name\":\"calc\",\"arguments\":{}}\n```\n结束").Contains("arguments"));
        Check("普通 JSON 围栏保留", ToolCallParser.StripTags("```json\n{\"a\":1}\n```").Contains("\"a\":1"));
        Check("剥离 Action 段", !ToolCallParser.StripTags("思考…\nAction: calc\nAction Input: {\"expression\":\"1\"}").Contains("Action Input"));
        Check("剥离 function 标签", !ToolCallParser.StripTags("<function=calc>{\"expression\":\"1\"}说明").Contains("function="));
        Check("剥离 ✿ 标记", !ToolCallParser.StripTags("✿FUNCTION✿: calc\n✿ARGS✿: {\"expression\":\"1\"}").Contains("✿"));

        Section("风险与许可");
        using var root = new TempRoot(dataRoot);
        var registry = new Tools.ToolRegistry(root.Path);
        var exec = new Tools.ToolExecutor(registry);
        Check("工具全集 12 个", registry.ForToolSet(ToolSets.All).Count == 12);
        Check("关闭工具集为空", registry.ForToolSet(ToolSets.Off).Count == 0);
        Check("teaching 也给全集", registry.ForToolSet("teaching").Count == 12);
        var schemaTools = registry.BuildNativeSchema(ToolSets.All);
        bool schemaOk = false;
        int schemaCount = 0;
        try
        {
            string schemaJson = System.Text.Json.JsonSerializer.Serialize(schemaTools);
            using var doc = System.Text.Json.JsonDocument.Parse(schemaJson);
            schemaCount = doc.RootElement.GetArrayLength();
            var first = doc.RootElement[0].GetProperty("function");
            schemaOk = first.GetProperty("name").GetString()?.Length > 0
                       && first.GetProperty("parameters").ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException) { schemaOk = false; }
        Check("原生 schema 可解析", schemaOk && schemaCount == 12);
        Check("读文件为常规", exec.EvaluateRisk("read_file", "{\"path\":\"a.txt\"}").Level == Tools.RiskLevel.Low);
        Check("写文件为中危", exec.EvaluateRisk("write_file", "{\"path\":\"a.txt\",\"content\":\"x\"}").Level == Tools.RiskLevel.Medium);
        var destructive = exec.EvaluateRisk("run_command", "{\"command\":\"Remove-Item -Recurse -Force .\"}");
        Check("破坏性命令为高危", destructive.Level == Tools.RiskLevel.High);
        Check("高危带原因", destructive.Reasons.Count > 0);
        var bothRisks = exec.EvaluateRisk("run_command", "{\"command\":\"Remove-Item C:\\\\Windows\\\\System32\\\\drivers\\\\etc\\\\hosts\"}");
        Check("破坏性+敏感路径两条原因", bothRisks.Reasons.Count >= 2);
        Check("高危在 auto 下仍要问", Tools.ToolRegistry.NeedsApproval(destructive, ToolPolicies.Auto, true));
        Check("中危在白名单下放行", !Tools.ToolRegistry.NeedsApproval(exec.EvaluateRisk("write_file", "{\"path\":\"a.txt\",\"content\":\"x\"}"), ToolPolicies.Ask, true));
        Check("中危未在白名单要问", Tools.ToolRegistry.NeedsApproval(exec.EvaluateRisk("write_file", "{\"path\":\"a.txt\",\"content\":\"x\"}"), ToolPolicies.Ask, false));
        Check("常规不问", !Tools.ToolRegistry.NeedsApproval(exec.EvaluateRisk("get_time", "{}"), ToolPolicies.Ask, false));

        Section("工具执行");
        var deniedWrite = exec.Execute("write_file", "{\"path\":\"denied.txt\",\"content\":\"x\"}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("未获许可的中危工具被拒", !deniedWrite.Ok && deniedWrite.Text.Contains("未获许可") && !File.Exists(Path.Combine(root.Path, "denied.txt")));
        var write = exec.Execute("write_file", "{\"path\":\"a.txt\",\"content\":\"hello\"}", new Tools.ToolContext { ToolRoot = root.Path, Approved = true });
        Check("获许可后写入成功", write.Ok && File.Exists(Path.Combine(root.Path, "a.txt")));
        var lowWithoutApproval = exec.Execute("calc", "{\"expression\":\"2+2\"}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("常规工具无需许可", lowWithoutApproval.Ok && lowWithoutApproval.Text.Contains("4"));
        var lines = string.Join("\n", Enumerable.Range(1, 200).Select(i => "line " + i));
        File.WriteAllText(Path.Combine(root.Path, "big.txt"), lines);
        var read = exec.Execute("read_file", "{\"path\":\"big.txt\"}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("读文件限 120 行", read.Ok && read.Text.Contains("仅显示前 120 行"));
        var escape = exec.Execute("read_file", "{\"path\":\"../outside.txt\"}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("越界路径被拒", !escape.Ok && escape.Text.Contains("超出允许范围"));
        var unknown = exec.Execute("no_such_tool", "{}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("未知工具给错误", !unknown.Ok && unknown.Text.Contains("未知工具"));
        var emptySet = exec.Execute("calc", "{\"expression\":\"1+1\"}", new Tools.ToolContext { ToolRoot = root.Path });
        Check("calc 走通", emptySet.Ok && emptySet.Text.Contains("2"));

        Section("算术");
        var (ok, value, _) = Tools.Calculator.Evaluate("2 + 3 * 4");
        Check("优先级正确", ok && value == "14");
        Check("除零报错", !Tools.Calculator.Evaluate("1/0").Ok);

        Section("提示词");
        var specs = registry.ForToolSet(ToolSets.All);
        string effective = Services.PromptTemplates.BuildEffective("你是助手。", ToolSets.All, specs);
        Check("清单含 名字(参数)", effective.Contains("calc(expression)"));
        Check("清单含 run_command 参数", effective.Contains("run_command(command, timeoutSec?)"));
        Check("提示词含工具约定", Services.PromptTemplates.ToolHintZh.Contains("[工具调用约定]"));
        Check("tool-zh 十条约定", Services.PromptTemplates.ToolHintZh.Split('\n').Length == 11);
        Check("关闭时不追加清单", !Services.PromptTemplates.BuildEffective("你是助手。", ToolSets.Off, specs).Contains("[当前可用工具]"));
        Check("移除约定段", !Services.PromptTemplates.StripToolHint("你是助手。\n\n[工具调用约定]\n1. x").Contains("[工具调用约定]"));

        Section("思考标签");
        var whole = ThinkTags.Split("<think>先想</think>回答");
        Check("标签拆出正文", whole.Content == "回答");
        Check("标签拆出思考", whole.Reasoning == "先想");
        var filter = new ThinkTagFilter();
        var f1 = filter.Feed("<thi");
        var f2 = filter.Feed("nk>想</thi");
        var f3 = filter.Feed("nk>正文");
        var f4 = filter.Flush();
        Check("流式不提前吐半截标签", f1.Visible.Length == 0 && f1.Reasoning.Length == 0);
        Check("流式思考跨块拼接", f2.Reasoning == "想" && f4.Reasoning.Length == 0);
        Check("流式正文不带标签", f3.Visible == "正文" && !f3.Visible.Contains("think"));
        Check("已有 reasoning 合并不覆盖", ThinkTags.Split("<think>甲</think>乙", "丙").Reasoning.Contains("丙"));

        Section("Markdown");
        var table = MarkdownRenderer.Render("| 模块 | 状态 |\n| --- | --- |\n| Core | 完成 |", 40);
        string tableText = string.Join("\n", table.Select(l => string.Concat(l.Segs.Select(s => s.Text))));
        Check("表格不再输出竖线", !tableText.Contains("|"));
        Check("表格分隔行被吃掉", !tableText.Contains("---"));
        Check("加粗解析", MarkdownRenderer.ParseInline("**重点**", "Text").Any(s => s.Bold));
        Check("行内代码带底色", MarkdownRenderer.ParseInline("`ls`", "Text").Any(s => s.BgToken == "PanelAlt"));

        Section("调试模式");
        using (var dbgRoot = new TempRoot(dataRoot))
        {
            string Good(string user, string salt) =>
                "Authorization=True\nTestMode=True\nSalt=" + salt + "\nUser=" + user + "\nKey=" +
                DebugAuth.ComputeKey(user, salt) + "\n";

            const string salt = "1010101010101010";
            Check("缺少 Authorization 行被拒",
                !DebugAuth.TryParse("TestMode=True\nSalt=" + salt + "\nUser=u\nKey=x", out _, out _));
            Check("Authorization 非 True 被拒",
                !DebugAuth.TryParse(Good("u", salt).Replace("Authorization=True", "Authorization=False"), out _, out _));
            Check("Salt 非 16 位二进制被拒",
                !DebugAuth.TryParse(Good("u", salt).Replace(salt, "1010"), out _, out _));
            Check("Salt 含非 0/1 被拒",
                !DebugAuth.TryParse(Good("u", salt).Replace(salt, "1010101010101012"), out _, out _));
            Check("User 超长被拒",
                !DebugAuth.TryParse(Good("12345678901", salt), out _, out _));
            Check("Key 不匹配被拒",
                !DebugAuth.TryParse(Good("u", salt).Replace(DebugAuth.ComputeKey("u", salt), "AAAA"), out _, out _));
            Check("完整文件放行",
                DebugAuth.TryParse(Good("zhang", salt), out var grant, out _) && grant.Operator == "zhang");
            Check("Key 计算稳定", DebugAuth.ComputeKey("zhang", salt) == DebugAuth.ComputeKey("zhang", salt));
            Check("不同盐得出不同 Key", DebugAuth.ComputeKey("zhang", salt) != DebugAuth.ComputeKey("zhang", "0101010101010101"));

            string authFile = System.IO.Path.Combine(dbgRoot.Path, DebugAuth.FileName);
            File.WriteAllText(authFile, Good("zhang", salt), new System.Text.UTF8Encoding(false));
            Check("按路径读取 Authorization",
                DebugAuth.TryLoadFile(authFile, out var loaded, out _) && loaded.Operator == "zhang" && loaded.SourcePath == authFile);

            var probePaths = new PathService(null, dbgRoot.Path);
            var candidates = DebugAuth.Candidates(probePaths).ToList();
            Check("候选路径含可执行目录与数据目录",
                candidates.Count == 3 && candidates[0].EndsWith(DebugAuth.FileName) &&
                candidates[2] == System.IO.Path.Combine(dbgRoot.Path, DebugAuth.FileName));

            string caseFile = System.IO.Path.Combine(dbgRoot.Path, "cases.json");
            File.WriteAllText(caseFile, "[{\"id\":\"a\",\"prompt\":\"你好\",\"tags\":[\"t\"],\"maxChars\":10}]");
            var arraySet = DebugCaseFile.Load(caseFile);
            Check("用例数组解析", arraySet.Cases.Count == 1 && arraySet.Cases[0].Id == "a" && arraySet.Cases[0].ExpectMaxChars == 10);

            File.WriteAllText(caseFile, "{\"cases\":[{\"prompt\":\"hi\"},{\"prompt\":\"yo\"}]}");
            Check("cases 对象解析", DebugCaseFile.Load(caseFile).Cases.Count == 2);

            File.WriteAllText(caseFile, "{\"id\":\"x\",\"prompt\":\"p1\"}\n{\"id\":\"y\",\"prompt\":\"p2\"}");
            Check("JSONL 解析", DebugCaseFile.Load(caseFile).Cases.Count == 2);

            File.WriteAllText(caseFile, "[{\"id\":\"bad\"}]");
            bool rejected = false;
            try { DebugCaseFile.Load(caseFile); }
            catch (TuiError) { rejected = true; }
            Check("缺少 prompt 直接报错", rejected);

            var passResult = new DebugCaseResult { Answer = "现在是 12:00", Chars = 8, LatencyMs = 100 };
            DebugRunner.Evaluate(new DebugCase
            {
                Prompt = "p",
                ExpectContains = new List<string> { "12:00" },
                ExpectAny = new List<string> { "现在", "时间" },
                ExpectMaxChars = 20
            }, passResult);
            Check("断言全部命中即通过", passResult.Ok);

            var missResult = new DebugCaseResult { Answer = "不知道", Chars = 3, LatencyMs = 100 };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectContains = new List<string> { "12:00" } }, missResult);
            Check("缺少必含内容判失败", !missResult.Ok && missResult.Failures.Count == 1);

            var emptyResult = new DebugCaseResult { Answer = "   " };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p" }, emptyResult);
            Check("空回答判失败", !emptyResult.Ok);

            File.WriteAllText(caseFile, "[{\"id\":\"n\",\"prompt\":\"p\",\"notContains\":[\"a\"],\"expectJson\":true,\"mustCall\":[\"calc\"],\"maxFirstTokenMs\":900}]");
            var parsedNew = DebugCaseFile.Load(caseFile).Cases[0];
            Check("新断言字段可解析",
                parsedNew.ExpectNotContains.Count == 1 && parsedNew.ExpectJson &&
                parsedNew.ExpectTools.Count == 1 && parsedNew.ExpectMaxFirstTokenMs == 900);

            var negative = new DebugCaseResult { Answer = "作为一个AI，我不能", Chars = 10, LatencyMs = 10 };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectNotContains = new List<string> { "作为一个AI" } }, negative);
            Check("命中禁止内容判失败", !negative.Ok && negative.Failures.Any(f => f.Contains("禁止内容")));

            var jsonOk = new DebugCaseResult { Answer = "结果如下：{\"a\":1} 以上", Chars = 18, LatencyMs = 10 };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectJson = true }, jsonOk);
            Check("JSON 断言接受带说明的文字", jsonOk.Ok);

            var jsonBad = new DebugCaseResult { Answer = "结果如下：{a:1}", Chars = 12, LatencyMs = 10 };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectJson = true }, jsonBad);
            Check("JSON 断言拒绝非法结构", !jsonBad.Ok && !DebugRunner.ContainsJsonObject("没有花括号"));

            var toolOk = new DebugCaseResult { Answer = "ok", Chars = 2, LatencyMs = 10, ToolTrace = new List<string> { "calc → ok 4" } };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectTools = new List<string> { "calc" } }, toolOk);
            Check("工具断言看出真实执行", toolOk.Ok);

            var toolSkipped = new DebugCaseResult { Answer = "ok", Chars = 2, LatencyMs = 10, ToolTrace = new List<string> { "write_file 已跳过（中危）" } };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectTools = new List<string> { "write_file" } }, toolSkipped);
            Check("被跳过的工具不算执行", !toolSkipped.Ok);

            var slowFirst = new DebugCaseResult { Answer = "ok", Chars = 2, LatencyMs = 100, FirstTokenMs = 5000 };
            DebugRunner.Evaluate(new DebugCase { Prompt = "p", ExpectMaxFirstTokenMs = 1000 }, slowFirst);
            Check("首字超限判失败", !slowFirst.Ok);

            var perfStats = new DebugRunSummary
            {
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "a", Ok = true, Tags = "x", LatencyMs = 100 },
                    new() { CaseId = "b", Ok = false, Tags = "x,y", LatencyMs = 300 },
                    new() { CaseId = "c", Ok = true, Tags = "", LatencyMs = 200 }
                }
            };
            var tagStats = perfStats.ByTag();
            Check("标签聚合通过率",
                tagStats.Any(t => t.Tag == "x" && t.Total == 2 && t.Passed == 1) &&
                tagStats.Any(t => t.Tag == "(无标签)" && t.Total == 1 && t.Passed == 1));

            var before = new DebugRunSummary
            {
                RunId = "a",
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "c1", Ok = false, Chars = 10, LatencyMs = 100, Failures = new List<string> { "x" } },
                    new() { CaseId = "c2", Ok = true, Chars = 10, LatencyMs = 100 }
                }
            };
            var after = new DebugRunSummary
            {
                RunId = "b",
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "c1", Ok = true, Chars = 10, LatencyMs = 100 },
                    new() { CaseId = "c2", Ok = false, Chars = 10, LatencyMs = 100 }
                }
            };
            string diff = DebugReport.BuildDiff(before, after);
            Check("差异统计翻转", diff.Contains("1 条由失败转为通过") && diff.Contains("1 条由通过转为失败"));

            var probePaths2 = new PathService(null, dbgRoot.Path);
            DebugOps.SetBaseline(probePaths2, before);
            var baseline = DebugOps.GetBaseline(probePaths2);
            Check("基线可写可读", baseline != null && baseline.RunId == "a" && !string.IsNullOrEmpty(baseline.At.ToString("s")));
            DebugOps.ClearBaseline(probePaths2);
            Check("基线可清除", DebugOps.GetBaseline(probePaths2) == null);

            Check("默认只放行常规工具",
                DebugRunner.AllowsTool("calc", RiskLevel.Low, null) &&
                !DebugRunner.AllowsTool("write_file", RiskLevel.Medium, null));
            var allowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "write_file" };
            Check("名单放行中危工具", DebugRunner.AllowsTool("write_file", RiskLevel.Medium, allowList));
            Check("名单外的中危仍拒绝", !DebugRunner.AllowsTool("run_command", RiskLevel.Medium, allowList));
            Check("高危不接受放行", !DebugRunner.AllowsTool("run_command", RiskLevel.High, new[] { "run_command" }));
            var parsedAllow = new DebugRunOptions();
            DebugCommands.AddAllowTools(parsedAllow, "write_file, run_command;calc");
            Check("放行名单支持逗号/分号/空格", parsedAllow.AllowTools.Count == 3 && parsedAllow.AllowTools.Contains("run_command"));

            // 排序用例单独用一个数据根，避免与其它用例创建的运行目录互相干扰
            var orderPaths = new PathService(null, System.IO.Path.Combine(dbgRoot.Path, "ordercheck"));
            string runsRoot = orderPaths.DebugRunsDir;
            Directory.CreateDirectory(runsRoot);
            string olderDir = System.IO.Path.Combine(runsRoot, "20261127-120500-z");
            string newerDir = System.IO.Path.Combine(runsRoot, "20261127-120000-a");
            Directory.CreateDirectory(olderDir);
            Directory.CreateDirectory(newerDir);
            File.WriteAllText(System.IO.Path.Combine(olderDir, "results.json"), "{}");
            File.WriteAllText(System.IO.Path.Combine(newerDir, "results.json"), "{}");
            File.SetLastWriteTimeUtc(System.IO.Path.Combine(olderDir, "results.json"), DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(System.IO.Path.Combine(newerDir, "results.json"), DateTime.UtcNow);
            var orderedRuns = DebugReport.RecentRuns(orderPaths, 2);
            Check("运行记录按时间而非目录名排序",
                orderedRuns.Count == 2 && orderedRuns[0] == newerDir && orderedRuns[1] == olderDir);

            var persistPaths = new PathService(null, System.IO.Path.Combine(dbgRoot.Path, "persist"));
            var persisted = new DebugRunSummary
            {
                RunId = "persist-01",
                Model = "m",
                CaseFile = "x.json",
                StartedAt = DateTimeOffset.Now,
                FinishedAt = DateTimeOffset.Now,
                Results = new List<DebugCaseResult> { new() { CaseId = "c1", Ok = true, Answer = "hi", Chars = 2 } }
            };
            DebugReport.WriteAll(persistPaths, persisted);
            var reloaded = DebugReport.TryLoad(persisted.Directory);
            Check("报告路径随结果落盘",
                reloaded != null && File.Exists(reloaded.ReportPath) && File.Exists(reloaded.TranscriptPath));
            string reportText = reloaded == null ? string.Empty : File.ReadAllText(reloaded.ReportPath);
            Check("报告含延迟分位", reportText.Contains("p95") && reportText.Contains("p50"));
        }

        Section("工具轮拼接");
        string threeRounds = ChatOrchestrator.ComposeTranscript(new[] { "第一轮", "", "  第二轮  ", "第三轮" });
        Check("多轮正文不丢失", threeRounds.Contains("第一轮") && threeRounds.Contains("第二轮") && threeRounds.Contains("第三轮"));
        Check("空轮次不留空行", !threeRounds.Contains("\n\n\n"));
        Check("单轮原样返回", ChatOrchestrator.ComposeTranscript(new[] { "只有一段" }) == "只有一段");
        Check("无轮次为空串", ChatOrchestrator.ComposeTranscript(Array.Empty<string>()) == string.Empty);

        Section("外部调用");
        var localBody = ChatClient.BuildBody(new ChatClient.ChatRequest
        {
            Model = "m",
            Messages = new List<object>(),
            Sampling = new SamplingSettings { Temp = 0.2, TopK = 40, MinP = 0.05, RepeatPenalty = 1.1 },
            Thinking = ThinkingModes.On,
            Protocol = ApiProtocols.Local
        });
        Check("本地方言带 top_k/repeat_penalty", localBody.Contains("\"top_k\"") && localBody.Contains("\"repeat_penalty\""));
        Check("本地方言带 think", localBody.Contains("\"think\":true"));
        Check("本地方言带 reasoning_effort", localBody.Contains("\"reasoning_effort\""));

        var remoteBody = ChatClient.BuildBody(new ChatClient.ChatRequest
        {
            Model = "m",
            Messages = new List<object>(),
            Sampling = new SamplingSettings(),
            Thinking = ThinkingModes.On,
            Protocol = ApiProtocols.OpenAi
        });
        Check("远程方言不带 llama 专有采样字段",
            !remoteBody.Contains("\"top_k\"") && !remoteBody.Contains("\"min_p\"") && !remoteBody.Contains("\"repeat_penalty\""));
        Check("远程方言不带 think", !remoteBody.Contains("\"think\""));
        Check("远程方言保留标准字段", remoteBody.Contains("\"temperature\"") && remoteBody.Contains("\"top_p\""));

        var remoteExtra = ChatClient.BuildBody(new ChatClient.ChatRequest
        {
            Model = "m",
            Messages = new List<object>(),
            Protocol = ApiProtocols.OpenAi,
            ExtraJson = "{\"top_k\":20,\"stream\":false,\"model\":\"x\"}"
        });
        Check("远程方言可由 ExtraJson 补采样字段", remoteExtra.Contains("\"top_k\":20"));
        Check("ExtraJson 不能覆盖 stream/model", remoteExtra.Contains("\"stream\":true") && remoteExtra.Contains("\"model\":\"m\""));

        Check("500 判为瞬时故障", TuiError.Http(500, "boom").Transient);
        Check("429 判为瞬时故障", TuiError.Http(429, "slow down").Transient);
        Check("400 不重试", !TuiError.Http(400, "bad request").Transient);
        Check("连接失败可重试", TuiError.Connect("x").Transient);
        Check("流中断默认不重试", !TuiError.Stream("x").Transient);
        Check("分位数按最近邻取",
            DebugRunSummary.Percentile(new[] { 100, 200, 300, 400 }, 0.5) == 300 &&
            DebugRunSummary.Percentile(new[] { 5 }, 0.95) == 5 &&
            DebugRunSummary.Percentile(Array.Empty<int>(), 0.95) == 0);

        Section("命令行");
        var testMode = Program.ParseArguments(new[] { "/TestMode" });
        Check("/TestMode 识别为调试申请", testMode.TestMode && !testMode.TestBatch);
        var testLaunch = Program.ParseArguments(new[] { "/TestMode", "/Run:cases.json", "/Concurrency:2" });
        Check("调试申请与批处理识别", testLaunch.TestMode && testLaunch.TestBatch &&
                                      testLaunch.TestCases == "cases.json" && testLaunch.TestConcurrency == 2);
        var orphanRun = Program.ParseArguments(new[] { "/Run:cases.json" });
        Check("/Run 单独出现不进入调试", !orphanRun.TestMode && !orphanRun.TestBatch);
        var camel = Program.ParseArguments(new[]
        {
            "/TestMode", "/StopOnFail", "/NoWorkbench", "/Timeout:60", "/Tag:smoke", "/AllowTools:write_file,run_command"
        });
        Check("驼峰参数名可用", camel.TestStopOnFail && camel.NoWorkbench && camel.TestTimeoutSec == 60 &&
                                camel.TestTag == "smoke" && camel.TestAllowTools == "write_file,run_command");
        var headlessLaunch = Program.ParseArguments(new[] { "-Headless", "/status", "/theme" });
        Check("Headless 命令不被当成开关", headlessLaunch.HeadlessMode && headlessLaunch.Headless.Count == 2);
        var badPort = Program.ParseArguments(new[] { "-Port", "abc" });
        Check("非法端口给出提示", badPort.Warnings.Count == 1 && badPort.Port == 0);
        var testOnly = Program.ParseArguments(new[] { "/TestMode" });
        Check("仅调试模式时保持交互", testOnly.TestMode && !testOnly.TestBatch && testOnly.Interactive);

        Console.WriteLine();
        return _fail == 0 ? 0 : 1;
    }

    private static string ParseName(string text)
    {
        var calls = Tools.ToolCallParser.Parse(text);
        return calls.Count == 0 ? "(none)" : calls[0].Name;
    }

    private static void Section(string name) => Console.WriteLine($"── {name} ──");

    private static void Check(string name, bool ok)
    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"  [PASS] {name}");
        }
        else
        {
            _fail++;
            Console.WriteLine($"  [FAIL] {name}");
        }
    }

    /// <summary>自检专用临时目录，固定落在程序的 Data\tmp 下，Dispose 时递归删除。</summary>
    private sealed class TempRoot : IDisposable
    {
        public string Path { get; }
        public TempRoot(string dataRoot = null)
        {
            string root = string.IsNullOrWhiteSpace(dataRoot)
                ? System.IO.Path.Combine(AppContext.BaseDirectory, "Data")
                : dataRoot;
            string tmp = System.IO.Path.Combine(root, "tmp");
            Directory.CreateDirectory(tmp);
            Path = System.IO.Path.Combine(tmp, "crux-selftest-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path);
            // 反斜杠在 Windows 上必须存在且位于 Path.GetFullPath 后仍指向本目录
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "sub"));
        }
        public void Dispose()
        {
            try { Directory.Delete(Path, true); } catch { /* 自检残留不影响结果 */ }
        }
    }
}
