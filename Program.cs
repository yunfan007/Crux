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

            // 交互实例互斥：两个窗口同时写 settings.json、输入历史与会话文件会互相覆盖。
            // 自检、快照、批处理与 Headless 不持锁（只读或短命）；确需多开可加 -MultiInstance。
            InstanceLock instance = null;
            if (options.Interactive && !options.MultiInstance)
            {
                instance = InstanceLock.TryAcquire(paths.InstanceLockPath, out int holderPid);
                if (instance == null)
                {
                    Terminal.Restore(term);
                    Console.Error.WriteLine("E9003 已有另一个 Crux 实例在运行" + (holderPid > 0 ? $"（PID {holderPid}）" : string.Empty));
                    Console.Error.WriteLine("  同时开两个窗口会互相覆盖设置、输入历史与会话文件。请先关闭那个窗口；确需多开请加 -MultiInstance。");
                    log.Warn($"拒绝重复启动：已有实例运行（PID {holderPid}）");
                    return 4;
                }
            }
            using (instance)
            {
                var app = new TuiApp(ctx);
                // 调试模式直接落到工作台：进来就能选用例，不必先记命令。
                if (ctx.Debug != null && !options.NoWorkbench) app.Open(new Ui.Overlays.TestWorkbenchOverlay());
                app.Run();
            }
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
        // 命令行显式给的监听地址 / 编辑器优先于配置文件，便于临时指向另一台端点。
        if (!string.IsNullOrWhiteSpace(options.HostAddress)) configService.Config.Host = options.HostAddress.Trim();
        if (!string.IsNullOrWhiteSpace(options.Editor)) configService.Config.Editor = options.Editor.Trim();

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
                case "hostaddress":
                    // 只有显式给了 -HostAddress 才覆盖配置文件；缺值才回落到 127.0.0.1。
                    // 早期默认值 "127.0.0.1" 一直非空，等于配置文件里的 host 永远被它覆盖。
                    string hostValue = Value(inline);
                    if (string.IsNullOrWhiteSpace(hostValue)) hostValue = "127.0.0.1";
                    o.HostAddress = hostValue.Trim();
                    break;
                case "editor":
                    string editorValue = Value(inline);
                    if (!string.IsNullOrWhiteSpace(editorValue)) o.Editor = editorValue.Trim();
                    break;
                case "skipsetup": o.SkipSetup = true; break;
                case "resetsetup": o.ResetSetup = true; break;
                case "nosplash": o.NoSplash = true; break;
                case "nosidebar": o.NoSidebar = true; break;
                case "multiinstance": o.MultiInstance = true; break;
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
        var fnWithArgs = ToolCallParser.Parse("<function=calc>{\"expression\":\"2+3\"}" + "</" + "function>");
        Check("function 标签保留参数", fnWithArgs.Count == 1 && fnWithArgs[0].Name == "calc" && fnWithArgs[0].Arguments.Contains("2+3"));
        var fnNoClose = ToolCallParser.Parse("<function=calc>{\"expression\":\"2+3\"}");
        Check("function 标签缺闭合仍保留参数", fnNoClose.Count == 1 && fnNoClose[0].Arguments.Contains("2+3"));
        var flowerNested = ToolCallParser.Parse("✿FUNCTION✿: write_file\n✿ARGS✿: {\"path\":\"a.txt\",\"meta\":{\"x\":[1,2]}}");
        Check("✿ 嵌套参数不被截断", flowerNested.Count == 1 && JsonArgsOk(flowerNested[0].Arguments, "meta"));
        var actionNested = ToolCallParser.Parse("Action: write_file\nAction Input: {\"path\":\"a.txt\",\"meta\":{\"k\":\"v\"}}");
        Check("Action 嵌套参数不被截断", actionNested.Count == 1 && JsonArgsOk(actionNested[0].Arguments, "meta"));

        Section("调用文本剥离");
        Check("剥离 tag 对", !ToolCallParser.StripTags("<tool_call>{\"name\":\"calc\"}</tool_call>剩下的话").Contains("tool_call"));
        Check("剥离围栏 JSON", !ToolCallParser.StripTags("先看：\n```json\n{\"name\":\"calc\",\"arguments\":{}}\n```\n结束").Contains("arguments"));
        Check("普通 JSON 围栏保留", ToolCallParser.StripTags("```json\n{\"a\":1}\n```").Contains("\"a\":1"));
        Check("剥离 Action 段", !ToolCallParser.StripTags("思考…\nAction: calc\nAction Input: {\"expression\":\"1\"}").Contains("Action Input"));
        Check("剥离 function 标签", !ToolCallParser.StripTags("<function=calc>{\"expression\":\"1\"}说明").Contains("function="));
        Check("剥离 ✿ 标记", !ToolCallParser.StripTags("✿FUNCTION✿: calc\n✿ARGS✿: {\"expression\":\"1\"}").Contains("✿"));
        string strippedFlower = ToolCallParser.StripTags("说明\n✿FUNCTION✿: write_file\n✿ARGS✿: {\"path\":\"a\",\"meta\":{\"x\":1}}\n尾注");
        Check("剥离嵌套 ✿ 标记不留残片", !strippedFlower.Contains("✿") && !strippedFlower.Contains("meta") && strippedFlower.Contains("尾注"));
        string strippedAction = ToolCallParser.StripTags("思考\nAction: write_file\nAction Input: {\"path\":\"a\",\"meta\":{\"x\":1}}");
        Check("剥离嵌套 Action 段不留残片", !strippedAction.Contains("Action") && !strippedAction.Contains("meta") && !strippedAction.Trim().EndsWith("}"));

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
        var parsedFn = ToolCallParser.Parse("<function=calc>{\"expression\":\"2+3\"}");
        var parsedFnResult = parsedFn.Count == 1 ? exec.Execute(parsedFn[0], new Tools.ToolContext { ToolRoot = root.Path }) : Tools.ToolResult.Fail("");
        Check("function 标签解析出的调用可直接执行", parsedFnResult.Ok && parsedFnResult.Text.Contains("5"));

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
        var linkSegs = MarkdownRenderer.ParseInline("看[文档](https://x)和[后文]", "Text");
        Check("链接只显示标题且后续文字保留", linkSegs.Any(s => s.Text == "文档" && s.FgToken == "Info") && linkSegs.Any(s => s.Text.Contains("和[后文]")));
        string emoji = char.ConvertFromUtf32(0x1F600);
        Check("Limit 不切半个代理对且非正上限返回空", TextWidth.Limit(emoji + emoji, 2) == "…" && TextWidth.Limit("abc", 0) == string.Empty && TextWidth.Limit("abcd", 4) == "abcd");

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
            Check("JSON 断言容忍说明里的零散花括号", DebugRunner.ContainsJsonObject("格式 {键: 值} 示例如下：{\"a\":1}"));
            Check("JSON 断言容忍嵌套与字符串内花括号", DebugRunner.ContainsJsonObject("前缀 {\"a\":{\"b\":\"}\"}} 后缀"));
            Check("JSON 断言在前一个非法对象后仍能找到合法对象", DebugRunner.ContainsJsonObject("{坏} 然后 {\"ok\":true}"));
            Check("JSON 断言拒绝未闭合花括号", !DebugRunner.ContainsJsonObject("{\"a\":1"));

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

            var repeatBefore = new DebugRunSummary
            {
                RunId = "ra",
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "c1", Repeat = 1, Ok = true },
                    new() { CaseId = "c1", Repeat = 2, Ok = false, Chars = 10, Failures = new List<string> { "x" } }
                }
            };
            var repeatAfter = new DebugRunSummary
            {
                RunId = "rb",
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "c1", Repeat = 1, Ok = true },
                    new() { CaseId = "c1", Repeat = 2, Ok = true, Chars = 10 }
                }
            };
            string repeatDiff = DebugReport.BuildDiff(repeatBefore, repeatAfter);
            Check("差异按重复次数分别对齐", repeatDiff.Contains("1 条由失败转为通过") && repeatDiff.Contains("c1#2"));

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
            var flagOpts = DebugCommands.ParseOptions(new[] { "--stop-on-fail", "--tag", "x" });
            Check("批量选项：--stop-on-fail 不吞后续选项", flagOpts.StopOnFail && flagOpts.TagFilter == "x");
            var flagOff = DebugCommands.ParseOptions(new[] { "--stop-on-fail=False" });
            Check("批量选项：--stop-on-fail=False 关闭且大小写不敏感", !flagOff.StopOnFail);
            var flagOff2 = DebugCommands.ParseOptions(new[] { "--stop-on-fail", "false" });
            Check("批量选项：--stop-on-fail false 关闭", !flagOff2.StopOnFail);
            var shadowArgs = DebugCommands.ParseShadowArgs(new[] { "--tools", "写个笑话" });
            Check("影子参数：--tools 不吞提示词", shadowArgs.Tools && shadowArgs.Prompt == "写个笑话");
            var shadowArgs2 = DebugCommands.ParseShadowArgs(new[] { "--system", "你是助手", "--temp", "0.2", "解释一下", "--tools", "false" });
            Check("影子参数：系统提示/温度/提示词/开关解析",
                shadowArgs2.System == "你是助手" && shadowArgs2.Temp.HasValue && Math.Abs(shadowArgs2.Temp.Value - 0.2) < 0.0001
                && shadowArgs2.Prompt == "解释一下" && !shadowArgs2.Tools);
            var shadowArgs3 = DebugCommands.ParseShadowArgs(new[] { "--tools=on", "查一下", "--model", "m1", "--timeout", "30" });
            Check("影子参数：等号写法与模型/超时替选项",
                shadowArgs3.Tools && shadowArgs3.Prompt == "查一下" && shadowArgs3.Model == "m1" && shadowArgs3.TimeoutSec == 30);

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

            var fenced = new DebugRunSummary
            {
                RunId = "fence-01",
                Model = "m",
                CaseFile = "x.json",
                StartedAt = DateTimeOffset.Now,
                FinishedAt = DateTimeOffset.Now,
                Results = new List<DebugCaseResult>
                {
                    new() { CaseId = "f1", Ok = false, Chars = 20, Answer = "示例：\n```cs\nvar a = 1;\n```", Failures = new List<string> { "故意失败" } }
                }
            };
            string fencedReport = DebugReport.BuildMarkdown(fenced);
            var fencedPaths = new PathService(null, System.IO.Path.Combine(dbgRoot.Path, "fence"));
            DebugReport.WriteAll(fencedPaths, fenced);
            string fencedTranscript = fenced.TranscriptPath != null && File.Exists(fenced.TranscriptPath) ? File.ReadAllText(fenced.TranscriptPath) : string.Empty;
            Check("报告代码块围栏避开正文里的反引号",
                fencedReport.Contains("````text") && fencedTranscript.Contains("````text")
                && DebugReport.Fence("无") == "```" && DebugReport.Fence("```") == "````");
        }

        Section("回答校验");
        {
            var dateFacts = new List<GroundFact> { new() { Key = "会议", Value = "定在 2026年1月5日 上午 9 点", Kind = "SQL" } };
            var sameDate = AnswerVerifier.Verify("会议在 2026-01-05 上午召开，[事实1]", dateFacts);
            Check("日期跨写法等价（2026年1月5日 = 2026-01-05）且不误报 01/05", sameDate.Ok);
            var wrongDate = AnswerVerifier.Verify("会议在 2026-02-03 召开", dateFacts);
            Check("日期不一致给出告警", !wrongDate.Ok && wrongDate.Warnings.Any(w => w.Contains("日期")));
            var noDateFacts = new List<GroundFact> { new() { Key = "价格", Value = "19 元", Kind = "SQL" } };
            var inventedDate = AnswerVerifier.Verify("活动在 2026-03-08 举行", noDateFacts);
            Check("事实里没有日期时回答出现日期也告警", !inventedDate.Ok && inventedDate.Warnings.Any(w => w.Contains("日期")));
            var wrongNumber = AnswerVerifier.Verify("价格是 25 元", noDateFacts);
            Check("数字不一致给出告警", !wrongNumber.Ok && wrongNumber.Warnings.Any(w => w.Contains("25")));
            var sameNumber = AnswerVerifier.Verify("价格是 19 元", noDateFacts);
            Check("数字一致不告警", sameNumber.Ok);
            var dotDate = AnswerVerifier.Verify("定在 2026.1.5 上午", dateFacts);
            Check("点分日期同样识别", dotDate.Ok);
            var noFacts = AnswerVerifier.Verify("任意回答 2026-01-05", new List<GroundFact>());
            Check("无事实时不做校验判定", noFacts.Ok && noFacts.Warnings.Count == 0);
        }

        Section("工具轮拼接");
        string threeRounds = ChatOrchestrator.ComposeTranscript(new[] { "第一轮", "", "  第二轮  ", "第三轮" });
        Check("多轮正文不丢失", threeRounds.Contains("第一轮") && threeRounds.Contains("第二轮") && threeRounds.Contains("第三轮"));
        Check("空轮次不留空行", !threeRounds.Contains("\n\n\n"));
        Check("单轮原样返回", ChatOrchestrator.ComposeTranscript(new[] { "只有一段" }) == "只有一段");
        Check("无轮次为空串", ChatOrchestrator.ComposeTranscript(Array.Empty<string>()) == string.Empty);

        Section("工具跟进轮流式");
        Check("跟进轮前缀：空轮次为空串", ChatOrchestrator.StreamPrefix(Array.Empty<string>()) == string.Empty);
        Check("跟进轮前缀：单轮带段落间隔", ChatOrchestrator.StreamPrefix(new[] { "第一轮" }) == "第一轮\n\n");
        Check("跟进轮前缀：多轮拼接", ChatOrchestrator.StreamPrefix(new[] { "第一轮", "  ", " 第二轮  " }) == "第一轮\n\n 第二轮\n\n");
        Check("跟进轮前缀：全空仍为空", ChatOrchestrator.StreamPrefix(new[] { "", "   " }) == string.Empty);
        Check("跟进轮前缀 + 增量 = 完整正文",
            ChatOrchestrator.StreamPrefix(new[] { "先说明" }) + "第二轮增量" == "先说明\n\n第二轮增量");
        var helpLines = Crux.Ui.Overlays.StaticContent.Help();
        Check("帮助浮层列出 /compact", helpLines.Any(l => (l.Text ?? "").Contains("/compact", StringComparison.Ordinal)));
        Check("帮助浮层列出 /stats 与 /models", helpLines.Any(l => (l.Text ?? "").Contains("/stats", StringComparison.Ordinal))
                                                 && helpLines.Any(l => (l.Text ?? "").Contains("/models", StringComparison.Ordinal)));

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

        var nonStream = ChatClient.ParseNonStreamingEvents("{\"choices\":[{\"message\":{\"content\":\"<think>想</think>答\",\"reasoning_content\":\"\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":4}}");
        Check("非流式 JSON 转成正文与思考事件",
            nonStream.OfType<ChatClient.DeltaEvent>().Any(d => d.Text == "答")
            && nonStream.OfType<ChatClient.ReasoningEvent>().Any(r => r.Text == "想")
            && nonStream.OfType<ChatClient.DoneEvent>().Any(d => d.FinishReason == "stop"));
        Check("非流式 JSON 读取 usage", nonStream.OfType<ChatClient.UsageEvent>().Any(u => u.PromptTokens == 3 && u.CompletionTokens == 4));
        var nonStreamTools = ChatClient.ParseNonStreamingEvents("{\"choices\":[{\"message\":{\"content\":\"\",\"tool_calls\":[{\"id\":\"c1\",\"function\":{\"name\":\"calc\",\"arguments\":\"{\\\"expression\\\":\\\"1+1\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}");
        Check("非流式 JSON 转出 tool_calls", nonStreamTools.OfType<ChatClient.ToolCallEvent>().Any(t => t.Name == "calc" && t.Arguments.Contains("1+1")));
        bool nonStreamErr = false;
        try { ChatClient.ParseNonStreamingEvents("{\"error\":{\"message\":\"bad key\"}}"); }
        catch (TuiError te) { nonStreamErr = te.Code == "E1002" && te.Message.Contains("bad key"); }
        Check("非流式 error 转为可读错误", nonStreamErr);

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
        var hostDefault = Program.ParseArguments(new[] { "-Headless", "/status" });
        Check("未传 -HostAddress 时不覆盖配置", string.IsNullOrEmpty(hostDefault.HostAddress));
        var hostExplicit = Program.ParseArguments(new[] { "-HostAddress", "0.0.0.0" });
        Check("显式 -HostAddress 被记录", hostExplicit.HostAddress == "0.0.0.0");
        var editorFlag = Program.ParseArguments(new[] { "-Editor", "code --wait" });
        Check("-Editor 参数原样记录", editorFlag.Editor == "code --wait");
        var multi = Program.ParseArguments(new[] { "-MultiInstance" });
        Check("-MultiInstance 关闭实例互斥", multi.MultiInstance);
        var single = Program.ParseArguments(new[] { "-SkipSetup" });
        Check("默认启用实例互斥", !single.MultiInstance);

        Section("配置与端点");
        {
            var cfgLog = new LogService(System.IO.Path.Combine(root.Path, "cfg.log"), System.IO.Path.Combine(root.Path, "cfg.err"));
            string cfgPath = System.IO.Path.Combine(root.Path, "router.config.json");
            File.WriteAllText(cfgPath, "{\"tui\":{\"port\":9999,\"host\":\"10.0.0.5\",\"editor\":\"notepad++ -multiInst\",\"contextWindow\":12345}}");
            var cfgSvc = new ConfigService(cfgLog);
            var held = cfgSvc.Config;
            cfgSvc.Load(cfgPath);
            Check("配置加载后仍是同一实例（/reload 引用不失效）", ReferenceEquals(held, cfgSvc.Config));
            Check("配置字段读入正确", held.Port == 9999 && held.Host == "10.0.0.5" && held.ContextWindow == 12345 && held.Editor == "notepad++ -multiInst");
            File.WriteAllText(cfgPath, "{\"tui\":{\"port\":8081,\"host\":\"127.0.0.1\"}}");
            cfgSvc.Load(cfgPath);
            Check("原地刷新后旧引用看到新端口", held.Port == 8081 && held.Host == "127.0.0.1");
            File.WriteAllText(cfgPath, "{ broken json");
            cfgSvc.Load(cfgPath);
            Check("配置损坏回退默认值且实例不变", held.Port == 8080 && ReferenceEquals(held, cfgSvc.Config));
        }
        Check("models 地址由 /v1 根拼出", EndpointResolver.ModelsUrl("http://127.0.0.1:8080/v1") == "http://127.0.0.1:8080/v1/models");
        Check("完整补全地址也能拼出 /models", EndpointResolver.ModelsUrl("https://api.example.com/v1/chat/completions/") == "https://api.example.com/v1/models");
        Check("尾部斜杠不影响 /models", EndpointResolver.ModelsUrl("https://api.example.com/v1/") == "https://api.example.com/v1/models");
        Check("401 记录 HTTP 状态码", TuiError.Http(401, "bad key").HttpStatus == 401);
        Check("非 HTTP 错误状态码为 0", TuiError.Connect("refused").HttpStatus == 0);

        Section("历史裁剪与工具预算");
        {
            Message Msg(string role, string content, int calls = 0)
            {
                var m = new Message { MessageId = Ids.MessageId(DateTimeOffset.Now), Role = role, Content = content, CreatedAt = DateTimeOffset.Now, ToolCalls = new List<ToolCall>() };
                for (int i = 0; i < calls; i++) m.ToolCalls.Add(new ToolCall { Id = "c" + i, Name = "calc", Arguments = "{}" });
                return m;
            }
            var plain = new List<Message> { Msg("user", "你好"), Msg("assistant", "你好呀"), Msg("user", "再见") };
            var keepAll = ChatOrchestrator.ClipHistory(plain, 100000);
            Check("预算充足全部保留", keepAll.Kept.Count == 3 && keepAll.Dropped == 0);
            var keepLast = ChatOrchestrator.ClipHistory(plain, 1);
            Check("预算极小至少保留最新一条", keepLast.Kept.Count == 1 && keepLast.Kept[0].Content == "再见" && keepLast.Dropped == 2);

            var withTool = new List<Message>
            {
                Msg("user", new string('长', 4000)),
                Msg("assistant", "", 1),
                Msg("tool", "工具结果"),
                Msg("user", "继续"),
                Msg("assistant", "好的")
            };
            var clipped = ChatOrchestrator.ClipHistory(withTool, 30);
            Check("裁剪结果不以孤立 tool 消息开头", clipped.Kept.Count == 0 || clipped.Kept[0].Role != "tool");

            var pairOnly = new List<Message>
            {
                Msg("user", new string('长', 4000)),
                Msg("assistant", "", 1),
                Msg("tool", "ok")
            };
            var pairClipped = ChatOrchestrator.ClipHistory(pairOnly, 100);
            Check("工具调用与结果成对保留或一起丢弃",
                pairClipped.Kept.Count == 0 || (pairClipped.Kept[0].Role == "assistant" && pairClipped.Kept[0].ToolCalls.Count == 1 && pairClipped.Kept[1].Role == "tool"));
            var orphanOnly = new List<Message> { Msg("user", "x"), Msg("assistant", "", 1), Msg("tool", new string('t', 2000)) };
            var orphanClipped = ChatOrchestrator.ClipHistory(orphanOnly, 10);
            Check("只剩孤立工具结果时直接丢弃", orphanClipped.Kept.Count == 0 && orphanClipped.Dropped == 3);

            var five = Enumerable.Range(0, 5).Select(i => new ToolCall { Id = "c" + i, Name = "calc", Arguments = "{}" }).ToList();
            Check("超出剩余预算的调用被裁掉", ChatOrchestrator.LimitCalls(five, 2).Count == 2);
            Check("预算为 0 返回空表", ChatOrchestrator.LimitCalls(five, 0).Count == 0);
            Check("预算充足原样返回", ChatOrchestrator.LimitCalls(five, 9).Count == 5);
            Check("空调用表安全", ChatOrchestrator.LimitCalls(null, 3).Count == 0);
            string rawRound = "先算一下\n<function=calc>{\"expression\":\"2+3\"}" + "</" + "function>";
            var fromRaw = ChatOrchestrator.RoundCalls(null, rawRound, 4);
            var fromStripped = ChatOrchestrator.RoundCalls(null, ToolCallParser.StripTags(rawRound), 4);
            Check("文本工具调用按原始正文解析（剥离后为空）", fromRaw.Count == 1 && fromRaw[0].Name == "calc" && fromRaw[0].Arguments.Contains("2+3") && fromStripped.Count == 0);
            var nativePreferred = ChatOrchestrator.RoundCalls(new List<ToolCall> { new("c1", "get_time", "{}") }, rawRound, 4);
            Check("原生调用优先于文本解析", nativePreferred.Count == 1 && nativePreferred[0].Name == "get_time");
        }

        Section("上下文压缩");
        {
            Message Msg(string role, string content, string toolName = null)
            {
                var m = new Message { MessageId = Ids.MessageId(DateTimeOffset.Now), Role = role, Content = content, CreatedAt = DateTimeOffset.Now, ToolCalls = new List<ToolCall>() };
                if (toolName != null) m.ToolCalls.Add(new ToolCall { Id = "c1", Name = toolName, Arguments = "{}" });
                return m;
            }
            Check("保留条数默认 6", Compaction.NormalizeKeep(null) == 6);
            Check("保留条数下限 2", Compaction.NormalizeKeep(0) == 2 && Compaction.NormalizeKeep(1) == 2);
            Check("保留条数上限 50", Compaction.NormalizeKeep(99) == 50);
            var ten = Enumerable.Range(0, 10).Select(i => Msg(i % 2 == 0 ? "user" : "assistant", "m" + i)).ToList();
            var older = Compaction.Older(ten, 3);
            Check("选出的旧消息不含保留尾部", older.Count == 7 && older[^1].Content == "m6");
            Check("历史不足时无需压缩", Compaction.Older(ten.Take(3).ToList(), 6).Count == 0);
            string transcript = Compaction.BuildTranscript(new[]
            {
                Msg("user", "帮我算 1+1"),
                Msg("assistant", "", "calc"),
                Msg("tool", "2"),
                Msg("system", "（提示）")
            });
            Check("转录文本带角色标签", transcript.Contains("[用户]") && transcript.Contains("[助手]") && transcript.Contains("[工具]") && transcript.Contains("[系统]"));
            Check("空正文的工具调用补上工具名", transcript.Contains("调用工具：calc"));
            string longText = new string('字', 5000);
            string cut = Compaction.BuildTranscript(new[] { Msg("user", longText) }, 600);
            Check("超长转录保留首尾并标注省略", cut.Contains("中间省略") && cut.Length < 700);
            string prompt = Compaction.BuildPrompt(transcript);
            Check("摘要提示词包含对话记录", prompt.Contains("对话记录：") && prompt.Contains("[用户] 帮我算 1+1"));
            Check("清理代码围栏摘要", Compaction.CleanSummary("```markdown\n## 摘要\n- 要点\n```") == "## 摘要\n- 要点");
            Check("清理普通摘要两端空白", Compaction.CleanSummary("  纯文本摘要  ") == "纯文本摘要");
            Check("空摘要清理为空串", string.IsNullOrEmpty(Compaction.CleanSummary("   ")));
            Check("压缩消息带固定标记", SessionService.CompactionMessage("摘要").StartsWith(SessionService.CompactionMarker));
        }

        Section("用量与模型清单");
        {
            var st = new AppState();
            st.RecordUsage(null, 120, 30, 2);
            st.RecordUsage(null, 80, 20, 1);
            Check("无 usage 时按估算记账", st.SessionInTokens == 200 && st.SessionOutTokens == 50 && st.SessionRequests == 2 && st.SessionToolCalls == 3);
            Check("进程累计同步累加", st.TotalInTokens == 200 && st.TotalOutTokens == 50 && st.TotalRequests == 2 && st.TotalToolCalls == 3);
            st.ResetSessionUsage();
            Check("切换会话只清会话计数", st.SessionRequests == 0 && st.SessionInTokens == 0 && st.SessionToolCalls == 0 && st.TotalRequests == 2);
        }
        {
            Message Msg(string role, string content)
            {
                var m = new Message { MessageId = Ids.MessageId(DateTimeOffset.Now), Role = role, Content = content, CreatedAt = DateTimeOffset.Now };
                return m;
            }
            var mCfg = new TuiProjectConfig();
            var mRes = new EndpointResolver(mCfg);
            var mLog = new LogService(System.IO.Path.Combine(root.Path, "m.log"), System.IO.Path.Combine(root.Path, "m.err"));
            var mCatalog = new ModelCatalogService(new PathService(null, System.IO.Path.Combine(root.Path, "mc")), mCfg, mLog, new HttpClient(), mRes);
            mCatalog.ApplyEndpointList(new[] { "m1" }, new ConnectionSettings(), new TuiSettings());
            var mEntry = mCatalog.Entries.First();
            mEntry.CostPer1K = 0.002;
            mEntry.SuccessCount = 3;
            mEntry.FailCount = 1;
            mEntry.AvgLatencyMs = 120;
            mEntry.ContextWindow = 8192;
            mEntry.Capabilities = new List<string> { "chat", "code" };
            var ctx = new TuiContext { State = new AppState(), Models = mCatalog };
            ctx.State.Current = new Session { Id = "s1", Name = "用量测试", ModelId = "m1" };
            ctx.State.Current.Messages.Add(Msg("user", "问"));
            ctx.State.Current.Messages.Add(Msg("assistant", "答"));
            ctx.State.Current.Messages.Add(Msg("tool", "结果"));
            ctx.State.SessionRequests = 3;
            ctx.State.SessionInTokens = 1000;
            ctx.State.SessionOutTokens = 500;
            ctx.State.SessionToolCalls = 2;
            var stats = Reports.Stats(ctx);
            string statsText = string.Join("\n", stats.Select(l => l.Text));
            Check("用量统计含会话请求与 token", statsText.Contains("3 次") && statsText.Contains("输入约 1000") && statsText.Contains("合计 1500"));
            Check("用量统计含费用估算", statsText.Contains("费用估算") && statsText.Contains("0.003"));
            Check("用量统计含模型健康", statsText.Contains("成功 3/4") && statsText.Contains("健康 0.75"));
            var models = Reports.Models(ctx);
            string modelsText = string.Join("\n", models.Select(l => l.Text));
            Check("模型清单含来源与能力", modelsText.Contains("[S] m1") && modelsText.Contains("chat / code") && modelsText.Contains("8192 ctx"));
            Check("模型清单标出单价与健康", modelsText.Contains("0.002/k") && modelsText.Contains("健康 0.75"));
        }

        Section("输入历史与编辑器");
        {
            string histPath = System.IO.Path.Combine(root.Path, "input-history.json");
            var items = new List<string> { "第一条", "", "第二条", "第二条" };
            InputHistoryStore.Save(histPath, items);
            var loaded = InputHistoryStore.Load(histPath);
            Check("输入历史过滤空项与相邻重复", loaded.Count == 2 && loaded[0] == "第一条" && loaded[1] == "第二条");
            InputHistoryStore.Save(histPath, Enumerable.Range(0, 260).Select(i => "第 " + i + " 条"));
            var capped = InputHistoryStore.Load(histPath);
            Check("输入历史上限 200 条", capped.Count == InputHistoryStore.MaxItems && capped[^1] == "第 259 条");
            File.WriteAllText(histPath, "{ not json");
            Check("历史文件损坏按空处理", InputHistoryStore.Load(histPath).Count == 0);
            var (exe1, args1) = TuiApp.SplitEditorCommand("code --wait");
            Check("编辑器命令拆分参数", exe1 == "code" && args1.Count == 1 && args1[0] == "--wait");
            var (exe2, args2) = TuiApp.SplitEditorCommand("\"C:\\Program Files\\Ed\\ed.exe\" --flag");
            Check("带引号路径的编辑器拆分", exe2 == "C:\\Program Files\\Ed\\ed.exe" && args2.Count == 1 && args2[0] == "--flag");
            var (exe3, args3) = TuiApp.SplitEditorCommand("   ");
            Check("空编辑器回落 notepad", exe3 == "notepad.exe" && args3.Count == 0);
        }

        Section("投影库与用例解析");
        {
            var dbLog = new LogService(System.IO.Path.Combine(root.Path, "db.log"), System.IO.Path.Combine(root.Path, "db.err"));
            var db = new ProjectionDb(System.IO.Path.Combine(root.Path, "facts.sqlite"), dbLog);
            db.EnsureSchema();
            var decision = new RouteDecision { Id = "rd-1", TaskType = "code", ChosenModelId = "m1", Score = 0.91, ReasonCode = "code-cap", At = DateTimeOffset.Now };
            db.UpsertRouteDecision(decision);
            var q1 = db.Query("SELECT chosen_model_id FROM route_decisions WHERE id = 'rd-1'");
            Check("路由决策写入投影库", q1.Rows.Count == 1 && q1.Rows[0][0] == "m1");
            var s = new Session { Id = "s-db", Name = "投影测试", ModelId = "m1" };
            s.Messages.Add(new Message { MessageId = "msg-1", Role = "user", Content = "hi", CreatedAt = DateTimeOffset.Now });
            db.Rebuild(new[] { s }, Array.Empty<Fact>(), Array.Empty<ModelEntry>(), Array.Empty<RouteDecision>());
            db.ClearMessages(s.Id);
            var q2 = db.Query("SELECT role FROM messages WHERE session_id = 's-db'");
            var q3 = db.Query("SELECT name FROM sessions WHERE id = 's-db'");
            Check("清消息只清消息不动会话行", q2.Rows.Count == 0 && q3.Rows.Count == 1 && q3.Rows[0][0] == "投影测试");
            db.RenameSession(s.Id, "新名字");
            var q4 = db.Query("SELECT name FROM sessions WHERE id = 's-db'");
            Check("会话改名同步投影库", q4.Rows.Count == 1 && q4.Rows[0][0] == "新名字");

            string multiLineBad = System.IO.Path.Combine(root.Path, "bad-case.json");
            File.WriteAllText(multiLineBad, "{\n  \"title\": \"缺正文\"\n}");
            string badTitle = null;
            try { DebugCaseFile.Load(multiLineBad); } catch (TuiError te) { badTitle = te.Title; }
            Check("文档缺 prompt 报字段错误而非 JSONL 错误", badTitle != null && badTitle.Contains("缺少 prompt"));
            string jsonlNamedJson = System.IO.Path.Combine(root.Path, "lines-as.json");
            File.WriteAllText(jsonlNamedJson, "{\"prompt\":\"第一问\"}\n{\"prompt\":\"第二问\"}\n");
            var fromJsonl = DebugCaseFile.Load(jsonlNamedJson);
            Check("多行 JSONL 命名为 .json 仍可解析", fromJsonl.Cases.Count == 2 && fromJsonl.Cases[1].Prompt == "第二问");

            var sessPaths = new PathService(null, System.IO.Path.Combine(root.Path, "sess-root"));
            Directory.CreateDirectory(sessPaths.SessionsDir);
            File.WriteAllText(System.IO.Path.Combine(sessPaths.SessionsDir, "s-null.json"),
                "{\"id\":\"s-null\",\"name\":\"n\",\"schemaVersion\":\"1\",\"messages\":[null,{\"role\":\"user\",\"content\":\"hi\"}]}");
            var sessionStore = new SessionStore(sessPaths, dbLog);
            var loadedSessions = sessionStore.LoadAll();
            Check("会话含 null 消息或字符串版本号仍可载入", loadedSessions.Count == 1 && loadedSessions[0].Messages.Count == 1 && loadedSessions[0].Messages[0].Content == "hi");

            var vs = new VectorStore(System.IO.Path.Combine(root.Path, "v-index.bin"), System.IO.Path.Combine(root.Path, "v-meta.sqlite"), dbLog);
            vs.Load(2);
            vs.AddRange(new[]
            {
                new DocumentChunk { Id = "c1", Source = "session", SourceId = "s1", MessageId = "m1", Text = "a", Tokens = 1, Embedding = new[] { 1f, 0f } },
                new DocumentChunk { Id = "c2", Source = "session", SourceId = "s1", MessageId = "m2", Text = "b", Tokens = 1, Embedding = new[] { 0f, 1f } },
                new DocumentChunk { Id = "c3", Source = "file", SourceId = "f1", MessageId = null, Text = "c", Tokens = 1, Embedding = new[] { 1f, 1f } }
            });
            int removedChunks = vs.RemoveByMessages("s1", new[] { "m1", "m2" });
            Check("向量库按消息批量移除且不误删其它来源", removedChunks == 2 && vs.Count == 1 && vs.Snapshot()[0].Id == "c3");
        }

        Section("路由与导出");
        {
            var prefs = new RouterPreferences();
            Check("api 不误命中 capital", SignalExtractor.Extract("What is the capital of France?", prefs).TaskType == "chat");
            Check("api 不误命中 rapid", SignalExtractor.Extract("How rapid is it?", prefs).TaskType == "chat");
            Check("独立 api 仍判代码", SignalExtractor.Extract("帮我看看这个 api 报错", prefs).TaskType == "code");
            Check("in english 判翻译", SignalExtractor.Extract("请用英文说，in english", prefs).TaskType == "translate");

            var routeModels = new List<ModelEntry>
            {
                new() { Id = "a-remote", Endpoint = "remote", CostPer1K = 0, AvgLatencyMs = 100 },
                new() { Id = "z-local", Endpoint = "local", CostPer1K = 0, AvgLatencyMs = 100 }
            };
            var routePrefs = new RouterPreferences { LocalFirst = true };
            var router2 = new AutoRouter(2);
            var chatSignals = SignalExtractor.Extract("你好", routePrefs);
            var locked = router2.Decide(chatSignals, routeModels, routePrefs, null);
            var order = router2.FallbackOrder(chatSignals, routeModels, routePrefs, locked.ChosenModelId);
            Check("本地优先改写选中模型后回退链不含自己", locked.ChosenModelId == "z-local" && !locked.FallbackTrail.Contains("z-local") && locked.FallbackTrail.Count == 1 && locked.FallbackTrail[0] == "a-remote");
            Check("运行期回退顺序与路由回退链一致", order.SequenceEqual(locked.FallbackTrail));
            var threeModels = new List<ModelEntry>
            {
                new() { Id = "pricey", CostPer1K = 0.01, AvgLatencyMs = 100 },
                new() { Id = "cheap", CostPer1K = 0.001, AvgLatencyMs = 100 },
                new() { Id = "fast", CostPer1K = 0, AvgLatencyMs = 50 }
            };
            var picked = router2.Decide(chatSignals, threeModels, prefs, null);
            Check("回退链按得分降序且与运行期回退一致", picked.FallbackTrail.Count == 2 && !picked.FallbackTrail.Contains(picked.ChosenModelId) && picked.FallbackTrail.SequenceEqual(router2.FallbackOrder(chatSignals, threeModels, prefs, picked.ChosenModelId)));

            string sample = DebugCaseFile.SampleJson("bad\"model\\x");
            string sampleModel = null;
            try
            {
                using var sampleDoc = System.Text.Json.JsonDocument.Parse(sample);
                sampleModel = sampleDoc.RootElement[0].GetProperty("model").GetString();
            }
            catch (System.Text.Json.JsonException) { }
            Check("用例模板转义模型名引号", sampleModel == "bad\"model\\x");

            string badCases = System.IO.Path.Combine(root.Path, "bad-cases.json");
            File.WriteAllText(badCases, "{\"cases\": {}}");
            string badCasesTitle = null;
            try { DebugCaseFile.Load(badCases); } catch (TuiError te) { badCasesTitle = te.Message; }
            Check("cases 不是数组时报结构错误", badCasesTitle != null && badCasesTitle.Contains("cases 字段应为数组"));

            var exportPaths = new PathService(null, System.IO.Path.Combine(root.Path, "export-root"));
            var exporter = new Exporter(exportPaths);
            var exportSession = new Session { Id = "s-exp", Name = "导出测试", ModelId = "m" };
            exportSession.Messages.Add(new Message { MessageId = "em1", Role = "user", Content = "你好", CreatedAt = DateTimeOffset.Now });
            string p1 = exporter.ExportMarkdown(exportSession);
            string p2 = exporter.ExportMarkdown(exportSession);
            Check("同一秒连续导出不互相覆盖", p1 != p2 && File.Exists(p1) && File.Exists(p2) && File.ReadAllText(p1).Contains("你好"));
        }

        Section("浮层与实例锁");
        {
            bool called = false;
            string accepted = null;
            var prompt = new Crux.Ui.Overlays.PromptOverlay("标题", "标签", "初始", "提示", v => { called = true; accepted = v; });
            var enter = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var escResult = prompt.HandleKey(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false), null);
            Check("输入框 Esc 取消不回调确认函数", escResult == OverlayResult.Close && !called);
            var enterResult = prompt.HandleKey(enter, null);
            Check("输入框 Enter 回调当前文本", enterResult == OverlayResult.Close && called && accepted == "初始");

            called = false;
            var typed = new Crux.Ui.Overlays.PromptOverlay("标题", "标签", "初始", "提示", v => { called = true; accepted = v; });
            typed.HandleKey(new ConsoleKeyInfo('好', ConsoleKey.None, false, false, false), null);
            typed.HandleKey(enter, null);
            Check("输入框输入字符追加到末尾", called && accepted == "初始好");

            accepted = null;
            var erased = new Crux.Ui.Overlays.PromptOverlay("标题", "标签", "初始", "提示", v => accepted = v);
            erased.HandleKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false), null);
            erased.HandleKey(enter, null);
            Check("输入框退格删除末尾字符", accepted == "初");

            Check("向导端点下标映射远程/本地", Crux.Ui.Overlays.FirstRunWizard.EndpointIndexOf("remote") == 1
                && Crux.Ui.Overlays.FirstRunWizard.EndpointIndexOf("local") == 0
                && Crux.Ui.Overlays.FirstRunWizard.EndpointIndexOf(null) == 0);

            string lockPath = System.IO.Path.Combine(root.Path, "crux.lock");
            var first = InstanceLock.TryAcquire(lockPath, out int pid0);
            Check("首次获取实例锁成功并写入 PID", first != null && first.Held && pid0 == 0 && File.Exists(lockPath));
            var second = InstanceLock.TryAcquire(lockPath, out int pid1);
            Check("重复获取被拒并报出持有者 PID", second == null && pid1 == Environment.ProcessId);
            first?.Dispose();
            Check("释放后锁文件被清理", !File.Exists(lockPath));
            var third = InstanceLock.TryAcquire(lockPath, out _);
            Check("释放后可再次获取", third != null && third.Held);
            third?.Dispose();
            // 模拟崩溃残留：文件还在但没人持锁，不应阻塞下次启动
            File.WriteAllText(lockPath, "999999");
            var fourth = InstanceLock.TryAcquire(lockPath, out int pid2);
            Check("残留锁文件不阻塞启动", fourth != null && fourth.Held && pid2 == 0);
            fourth?.Dispose();
            var nil = InstanceLock.TryAcquire(null, out _);
            Check("空锁路径退化为不持锁且不阻塞", nil != null && !nil.Held);
            nil?.Dispose();
        }

        Section("7.3.6 细节加固");
        {
            var fixPaths = new PathService(null, System.IO.Path.Combine(root.Path, "fix-root"));
            Directory.CreateDirectory(fixPaths.ExportsDir);
            Directory.CreateDirectory(fixPaths.SessionsDir);
            var fixStore = new SessionStore(fixPaths, new LogService(System.IO.Path.Combine(fixPaths.DataRoot, "fix.log"), System.IO.Path.Combine(fixPaths.DataRoot, "fix.err")));
            var fixSession = new Session { Id = "s-fix", Name = "导出与加固", ModelId = "m" };
            fixSession.Messages.Add(new Message { MessageId = "fm1", Role = "user", Content = "你好", CreatedAt = DateTimeOffset.Now });
            string jp1 = fixStore.ExportJson(fixSession);
            string jp2 = fixStore.ExportJson(fixSession);
            Check("会话 JSON 同秒连续导出不覆盖", jp1 != jp2 && File.Exists(jp1) && File.Exists(jp2) && JsonArgsOk(File.ReadAllText(jp1), "messages"));

            // 手工编辑过的会话 JSON：白名单、连接字段、消息角色为 null 时仍能安全载入
            File.WriteAllText(System.IO.Path.Combine(fixPaths.SessionsDir, "s-hard.json"),
                "{\"id\":\"s-hard\",\"schemaVersion\":1,\"modelId\":null,\"systemPrompt\":null,\"toolAllowlist\":null," +
                "\"connection\":{\"mode\":null,\"baseUrl\":null,\"apiKey\":null,\"model\":null,\"thinking\":null,\"extraJson\":null,\"toolSet\":null,\"toolPolicy\":null,\"timeoutMin\":0}," +
                "\"messages\":[{\"role\":null,\"content\":null,\"toolCalls\":[null]}]}");
            var hardLoaded = fixStore.LoadFile(System.IO.Path.Combine(fixPaths.SessionsDir, "s-hard.json"));
            Check("会话 null 字段载入时补齐", hardLoaded.ToolAllowlist != null && hardLoaded.ToolAllowlist.Count == 0
                && hardLoaded.Connection.BaseUrl == string.Empty && hardLoaded.Connection.TimeoutMin == 30
                && hardLoaded.ModelId == "Auto" && hardLoaded.Messages.Count == 1 && hardLoaded.Messages[0].Role == string.Empty
                && hardLoaded.Messages[0].ToolCalls == null && hardLoaded.Messages[0].Content == string.Empty);

            var allowHost = new Session { Id = "s-allow", ToolAllowlist = null };
            allowHost.Messages.Add(new Message { MessageId = "am1", Role = "user", Content = "x" });
            SessionService.ReassignMessageIds(allowHost);
            Check("导入重发消息号避免主键冲突", allowHost.Messages[0].MessageId != "am1" && allowHost.Messages[0].MessageId.StartsWith("m-"));
            Check("导入重发消息号不影响条数", allowHost.Messages.Count == 1);

            string fenceMd = "说明\n```csharp\n第一段\n```\n普通文字\n```python\n最后一段\n}\n```\n";
            Check("代码块提取取最后一个闭合块", SlashCommands.ExtractLastCodeBlock(fenceMd) == "最后一段\n}");
            string unclosedMd = "开头\n```js\n旧代码\n```\n中间说明\n```js\n未写完";
            Check("末尾未闭合围栏不误取中间说明", SlashCommands.ExtractLastCodeBlock(unclosedMd) == "旧代码");
            Check("无围栏返回空", SlashCommands.ExtractLastCodeBlock("纯文本") == null);

            Check("字符数按码点计（emoji 算 1）", DebugRunner.CountChars("a😀b") == 3 && DebugRunner.CountChars(null) == 0);

            string concPath = System.IO.Path.Combine(fixPaths.TempDir, "atomic-concurrent.txt");
            Directory.CreateDirectory(fixPaths.TempDir);
            string c1 = new string('甲', 2000);
            string c2 = new string('乙', 2000);
            bool concOk = true;
            string concErr = string.Empty;
            string concFinalDesc = "none";
            try
            {
                var t1 = Task.Run(() => { for (int i = 0; i < 60; i++) AtomicFile.Write(concPath, c1); });
                var t2 = Task.Run(() => { for (int i = 0; i < 60; i++) AtomicFile.Write(concPath, c2); });
                Task.WaitAll(t1, t2);
                string final = File.ReadAllText(concPath);
                concOk = final == c1 || final == c2;
                concFinalDesc = $"len={final.Length} eq1={final == c1} eq2={final == c2}";
            }
            catch (Exception ex) { concOk = false; concErr = ex.GetType().Name + ":" + ex.Message; }
            var tmps = Directory.EnumerateFiles(fixPaths.TempDir, "*.tmp").ToList();
            bool noTmpLeft = tmps.Count == 0;
            if (!concOk || !noTmpLeft)
                Console.WriteLine($"    [diag] concOk={concOk} final={concFinalDesc} err={concErr} tmps={string.Join(",", tmps.Select(System.IO.Path.GetFileName))}");
            Check("并发原子写不损坏内容且不残留临时文件", concOk && noTmpLeft);

            var fixedNow = new DateTimeOffset(2026, 12, 26, 12, 0, 0, 123, TimeSpan.FromHours(8));
            string tdir = System.IO.Path.Combine(root.Path, "trace-fix");
            Directory.CreateDirectory(tdir);
            string tp1 = DebugSession.NextTracePath(tdir, fixedNow);
            File.WriteAllText(tp1, "x");
            string tp2 = DebugSession.NextTracePath(tdir, fixedNow);
            Check("轨迹文件名带毫秒且重复打开不重名", tp1.EndsWith("trace-20261226-120000-123.log") && tp2 != tp1 && tp2.Contains("-123-2.log"));

            string cdir = System.IO.Path.Combine(root.Path, "case-tpl");
            Directory.CreateDirectory(cdir);
            string cp1 = DebugCaseFile.UniqueTemplatePath(cdir, fixedNow);
            File.WriteAllText(cp1, "x");
            string cp2 = DebugCaseFile.UniqueTemplatePath(cdir, fixedNow);
            Check("工作台新模板连按不覆盖", cp1.EndsWith("cases-1226-1200.json") && cp2.EndsWith("cases-1226-1200-2.json"));

            Check("探针优先当前会话选定模型", DebugOps.PickProbeModel("qwen3-8b", new[] { "first", "second" }) == "qwen3-8b");
            Check("探针 Auto 时退回目录首个启用模型", DebugOps.PickProbeModel("Auto", new[] { "first", "second" }) == "first"
                && DebugOps.PickProbeModel(null, new[] { "first" }) == "first");
            Check("工作台工具说明数量跟注册表走", Crux.Ui.Overlays.TestWorkbenchOverlay.ToolsHint(14).Contains("14 个工具"));
        }

        Section("7.3.7 一致性与鲁棒性");
        {
            var r373Log = new LogService(System.IO.Path.Combine(root.Path, "r373.log"), System.IO.Path.Combine(root.Path, "r373.err"));

            // 向量库版本戳：落盘后正常载入；文件头戳被改/与 SQLite 不一致时必须判失效，不能静默错配
            string stIndex = System.IO.Path.Combine(root.Path, "stamp-index.bin");
            string stMeta = System.IO.Path.Combine(root.Path, "stamp-meta.sqlite");
            var stampStore = new VectorStore(stIndex, stMeta, r373Log);
            stampStore.Load(2);
            stampStore.AddRange(new[]
            {
                new DocumentChunk { Id = "st1", Source = "session", SourceId = "ss", MessageId = "mm", Text = "a", Tokens = 1, Embedding = new[] { 1f, 0f } }
            });
            stampStore.Save();
            var stampReload = new VectorStore(stIndex, stMeta, r373Log);
            stampReload.Load(2);
            Check("向量库落盘带版本戳并可正常载入", !stampReload.Invalid && stampReload.Count == 1);
            using (var sf = new FileStream(stIndex, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                sf.Position = 16; // magic(4) + version(4) + dim(4) + count(4) 之后是 8 字节版本戳
                var badStamp = BitConverter.GetBytes(0x1122334455667788UL);
                sf.Write(badStamp, 0, badStamp.Length);
            }
            var stampBad = new VectorStore(stIndex, stMeta, r373Log);
            stampBad.Load(2);
            Check("向量文件与元数据版本戳不一致时判失效", stampBad.Invalid && (stampBad.LastError ?? string.Empty).Contains("不一致") && stampBad.Count == 0);

            // 折行：空格后回填的 tail 已接近整行宽度时，再拼宽字符也不能超宽
            string wrapProbe = " abcde中";
            var wrapped = TextWidth.Wrap(wrapProbe, 6);
            bool wrapOk = wrapped.Count > 0 && wrapped.All(l => TextWidth.Of(l) <= 6) && wrapped.Any(l => l.Contains("中"));
            for (int w = 2; w <= 12 && wrapOk; w++)
                foreach (var line in TextWidth.Wrap("  abcdefg 中文测试 emoji😀混排 wordwrap", w))
                    if (TextWidth.Of(line) > w) { wrapOk = false; break; }
            Check("折行任意一行宽度不超过限制（含空格后接宽字符）", wrapOk);

            // 分块：硬切与重叠尾部都不能切开代理对
            string emojiText = "a" + string.Concat(Enumerable.Repeat("😀", 300));
            var emojiChunks = Chunker.Split(emojiText, 64, 0);
            Check("分块硬切不拆开代理对且串联还原原文",
                emojiChunks.Count >= 2 && emojiChunks.All(HasValidSurrogates) && string.Concat(emojiChunks) == emojiText);
            var emojiOv = Chunker.Split(string.Concat(Enumerable.Repeat("第一句。", 20)) + emojiText, 64, 16);
            Check("重叠分块同样不产生孤立代理项", emojiOv.Count >= 2 && emojiOv.All(HasValidSurrogates));

            // /copy code：最后一条回答没有代码块时，向前一条回答找
            var codeSession = new Session { Id = "s-copy-code" };
            codeSession.Messages.Add(new Message { MessageId = "cm1", Role = "assistant", Content = "旧回答\n```cs\nvar a = 1;\n```", CreatedAt = DateTimeOffset.Now });
            codeSession.Messages.Add(new Message { MessageId = "cm2", Role = "assistant", Content = "补充说明，没有代码", CreatedAt = DateTimeOffset.Now });
            Check("复制代码块可从最新回答向前跨消息查找", SlashCommands.ExtractLastCodeBlockFromSession(codeSession) == "var a = 1;");
            codeSession.Messages.Add(new Message { MessageId = "cm3", Role = "assistant", Content = "```py\nprint(2)\n```", CreatedAt = DateTimeOffset.Now });
            Check("多条回答都有代码块时取最新一条", SlashCommands.ExtractLastCodeBlockFromSession(codeSession) == "print(2)");

            // 回退推理回滚
            var jobR = new GenerationJob();
            jobR.AppendReasoning("失败候选的推理残片");
            jobR.SetReasoning("前一轮");
            jobR.AppendReasoning("成功候选");
            Check("回退回滚推理后只保留成功候选内容", jobR.Reasoning == "前一轮成功候选");

            // 路由对 null 能力/排除项容错
            var nullRouter = new AutoRouter(2);
            var nullPrefs = new RouterPreferences { ExcludeIds = new List<string> { null, "other" } };
            var nullDec = nullRouter.Decide(SignalExtractor.Extract("你好", nullPrefs),
                new List<ModelEntry> { new() { Id = "nc", Capabilities = null } }, nullPrefs, null);
            Check("路由对 null 能力列表与排除项不崩溃", nullDec != null && nullDec.ChosenModelId == "nc");

            // RAG 目录索引：嵌入失败不丢旧块、不改哈希；重试成功后替换
            var ragCfg373 = new TuiProjectConfig();
            var ragRes373 = new EndpointResolver(ragCfg373);
            var ragPaths373 = new PathService(null, System.IO.Path.Combine(root.Path, "rag373-root"));
            var ragStore373 = new VectorStore(System.IO.Path.Combine(root.Path, "rag373-index.bin"), System.IO.Path.Combine(root.Path, "rag373-meta.sqlite"), r373Log);
            ragStore373.Load(2);
            var fakeHandler = new FakeEmbeddingHandler();
            var ragSvc373 = new RagService(ragPaths373, r373Log, ragStore373, new EmbeddingClient(new HttpClient(fakeHandler), r373Log),
                ragRes373, new ModelCatalogService(ragPaths373, ragCfg373, r373Log, new HttpClient(), ragRes373),
                new RagState { Enabled = true, EmbeddingModel = "fake-embed", Dim = 2, ChunkSize = 64, Overlap = 0 }, ragCfg373);
            string ragDir = System.IO.Path.Combine(root.Path, "rag-docs");
            Directory.CreateDirectory(ragDir);
            string ragFile = System.IO.Path.Combine(ragDir, "a.txt");
            File.WriteAllText(ragFile, "hello world");
            int embedMode = 0; // 0 成功；1 返回 400（立刻失败的 TuiError，不触发重试等待）
            fakeHandler.Responder = body => Task.FromResult(embedMode == 0
                ? BuildEmbedResponse(body)
                : new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new System.Net.Http.StringContent("{\"error\":\"bad\"}") });
            var ragConn373 = new ConnectionSettings();
            var dirRun1 = ragSvc373.IndexDirectoryAsync(ragDir, ragConn373, 0, CancellationToken.None).GetAwaiter().GetResult();
            string hashOld = ragStore373.GetFileHash(ragFile);
            File.WriteAllText(ragFile, "changed content");
            embedMode = 1;
            bool dirFailed = false;
            try { ragSvc373.IndexDirectoryAsync(ragDir, ragConn373, 0, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TuiError) { dirFailed = true; }
            var afterFail = ragStore373.Snapshot();
            Check("目录索引嵌入失败保留旧块且不更新哈希", dirFailed && dirRun1.Added == 1 && afterFail.Count == 1
                && afterFail[0].Text.Contains("hello world") && ragStore373.GetFileHash(ragFile) == hashOld);
            embedMode = 0;
            var dirRun2 = ragSvc373.IndexDirectoryAsync(ragDir, ragConn373, 0, CancellationToken.None).GetAwaiter().GetResult();
            var afterRetry = ragStore373.Snapshot();
            Check("目录索引重试成功后替换为新内容", dirRun2.Added == 1 && afterRetry.Count == 1
                && afterRetry[0].Text.Contains("changed") && ragStore373.GetFileHash(ragFile) != hashOld);

            // RAG 会话索引与清空竞态：嵌入在飞时清空会话，后台结果必须作废
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fakeHandler.Responder = async body =>
            {
                entered.TrySetResult(true);
                await gate.Task.ConfigureAwait(false);
                return BuildEmbedResponse(body);
            };
            var raceSession = new Session { Id = "s-rag-race" };
            var raceMsg = new Message { MessageId = "m-rag-race", Role = "user", Content = "这是一条随后会被清空的测试消息", CreatedAt = DateTimeOffset.Now };
            raceSession.Messages.Add(raceMsg);
            int countBeforeRace = ragStore373.Count;
            var raceEpoch = ragSvc373.CaptureEpoch(raceSession.Id);
            var raceTask = Task.Run(() => ragSvc373.IndexMessagesAsync(raceSession, new[] { raceMsg }, ragConn373, 0, CancellationToken.None, raceEpoch));
            bool raceEntered = entered.Task.Wait(TimeSpan.FromSeconds(5));
            raceSession.Messages.Clear();
            ragSvc373.SyncDeleteMessages(raceSession.Id, new[] { raceMsg.MessageId });
            gate.TrySetResult(true);
            int raceAdded = 0;
            bool raceCompleted = raceTask.Wait(TimeSpan.FromSeconds(10)) && !raceTask.IsFaulted;
            if (raceCompleted) raceAdded = raceTask.Result;
            Check("清空会话后排队索引结果被丢弃（不回写幽灵块）", raceEntered && raceCompleted && raceAdded == 0
                && ragStore373.Count == countBeforeRace && !ragStore373.Snapshot().Any(c => c.MessageId == "m-rag-race"));
        }

        Section("7.3.8 检索闭环与接口兼容");
        {
            var r378Log = new LogService(System.IO.Path.Combine(root.Path, "r378.log"), System.IO.Path.Combine(root.Path, "r378.err"));
            var cfg378 = new TuiProjectConfig();
            var res378 = new EndpointResolver(cfg378);

            // 安全切片与压缩转录：任意位置截取都不能切出孤立代理项
            bool sliceOk = TextWidth.SafeSlice("a😀b", 2, 10) == "b"
                && TextWidth.SafeSlice("a😀b", 0, 2) == "a"
                && TextWidth.SafeSlice("a😀b", 0, 3) == "a😀"
                && HasValidSurrogates(TextWidth.SafeSlice("a😀b", 0, 2));
            Check("安全切片避开代理对中间位置", sliceOk);
            string bigEmoji = "甲" + string.Concat(Enumerable.Repeat("😀", 300));
            string cutTranscript = Compaction.BuildTranscript(new[]
            {
                new Message { MessageId = "m378", Role = "user", Content = bigEmoji, CreatedAt = DateTimeOffset.Now }
            }, 100);
            Check("压缩转录截断不拆代理对并标注中间省略", HasValidSurrogates(cutTranscript) && cutTranscript.Contains("中间省略"));

            // 聊天客户端：SSE error 帧、无 finish 的 EOF、用量字段别名、HTTP 200 错误体
            var chatHandler = new FakeEmbeddingHandler();
            var chat378 = new ChatClient(new HttpClient(chatHandler), res378, r378Log);
            var chatReq = new ChatClient.ChatRequest
            {
                ApiRoot = "http://127.0.0.1:1/v1",
                ApiKey = "k",
                Model = "m",
                MaxRetries = 0,
                Messages = new List<object>
                {
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = "hi" }
                }
            };
            HttpResponseMessage Sse(string body) => new(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "text/event-stream")
            };
            chatHandler.Responder = _ => Task.FromResult(Sse("data: {\"error\":{\"message\":\"context length exceeded\"}}\n\n"));
            bool sseErrorOk = false;
            try { chat378.StreamAsync(chatReq, _ => { }, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TuiError te) { sseErrorOk = te.Code == "E1002" && te.Message.Contains("context length exceeded"); }
            Check("SSE error 帧映射为 E1002 而不是静默空回答", sseErrorOk);

            chatHandler.Responder = _ => Task.FromResult(Sse(
                "data: {\"usage\":{\"input_tokens\":7,\"output_tokens\":9}}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\n"));
            var chatEvents = new List<string>();
            string chatText = string.Empty;
            bool eofStreamOk = false;
            try
            {
                chat378.StreamAsync(chatReq, ev =>
                {
                    if (ev is ChatClient.DeltaEvent d) { chatText += d.Text; chatEvents.Add("delta"); }
                    else if (ev is ChatClient.UsageEvent u) chatEvents.Add($"usage:{u.PromptTokens}:{u.CompletionTokens}");
                    else if (ev is ChatClient.DoneEvent dn) chatEvents.Add("done:" + dn.FinishReason);
                }, CancellationToken.None).GetAwaiter().GetResult();
                eofStreamOk = chatText == "你好" && chatEvents.Contains("usage:7:9") && chatEvents.Contains("done:stop");
            }
            catch { eofStreamOk = false; }
            Check("流无 finish 正常关闭时补发 DoneEvent，并兼容 input/output_tokens", eofStreamOk);

            chatHandler.Responder = _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("{\"error\":{\"message\":\"quota exceeded\"}}", System.Text.Encoding.UTF8, "application/json")
            });
            bool completeErrorOk = false;
            try { chat378.CompleteAsync(chatReq, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TuiError te) { completeErrorOk = te.Code == "E1002" && te.Message.Contains("quota exceeded"); }
            Check("非流式 CompleteAsync 识别 HTTP 200 错误体", completeErrorOk);

            // 嵌入客户端：重复/越界 index 不能按条数相同就静默按位置错配
            var embHandler = new FakeEmbeddingHandler();
            var emb378 = new EmbeddingClient(new HttpClient(embHandler), r378Log);
            embHandler.Responder = _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":0,\"embedding\":[0,1]}]}", System.Text.Encoding.UTF8, "application/json")
            });
            bool embDupRejected = false;
            try { emb378.EmbedAsync("http://x/v1", "k", "m", new[] { "a", "b" }, 2, false, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TuiError te) { embDupRejected = te.Code == "E5002" && te.Message.Contains("重复"); }
            Check("嵌入响应重复 index 被拒绝", embDupRejected);

            embHandler.Responder = _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("{\"data\":[{\"index\":0,\"embedding\":[1,0]},{\"index\":5,\"embedding\":[0,1]}]}", System.Text.Encoding.UTF8, "application/json")
            });
            bool embRangeRejected = false;
            try { emb378.EmbedAsync("http://x/v1", "k", "m", new[] { "a", "b" }, 2, false, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (TuiError te) { embRangeRejected = te.Code == "E5002" && te.Message.Contains("超出"); }
            Check("嵌入响应越界 index 被拒绝", embRangeRejected);

            // 模型清单：应用去重、跳过空白、null 排除项与取消传播
            var catHandler = new FakeEmbeddingHandler();
            var catPaths = new PathService(null, System.IO.Path.Combine(root.Path, "cat378-root"));
            var cat378 = new ModelCatalogService(catPaths, cfg378, r378Log, new HttpClient(catHandler), res378);
            var catSettings = new TuiSettings { Auto = new RouterPreferences { ExcludeIds = new List<string> { null, "m2" } } };
            var remoteConn = new ConnectionSettings { Mode = "remote", BaseUrl = "http://127.0.0.1:1" };
            cat378.ApplyEndpointList(new[] { " M1 ", "m1", "", "m2", null }, remoteConn, catSettings);
            var catServerEntries = cat378.Entries.Where(e => e.Source != ModelSources.Disk).ToList();
            Check("模型清单应用去重、跳过空白并容错 null 排除项",
                catServerEntries.Count == 2
                && catServerEntries.Single(e => e.Id == "M1").Enabled
                && !catServerEntries.Single(e => e.Id == "m2").Enabled);

            catHandler.Responder = _ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(
                    "{\"data\":[{\"id\":\" a \"},{\"id\":\"A\"},{\"id\":null},{\"id\":\"b\"},\"c\",{\"id\":\" \"}]}",
                    System.Text.Encoding.UTF8, "application/json")
            });
            int refreshed = cat378.RefreshAsync(remoteConn, 0, force: true, new TuiSettings(), CancellationToken.None).GetAwaiter().GetResult();
            var refreshedServer = cat378.Entries.Where(e => e.Source != ModelSources.Disk).ToList();
            Check("模型清单刷新忽略 null/空白并按不区分大小写去重", refreshed == 3 && refreshedServer.Count == 3);

            using var cancelCts = new CancellationTokenSource();
            var cancelHandler = new FakeEmbeddingHandler();
            var catCancel = new ModelCatalogService(new PathService(null, System.IO.Path.Combine(root.Path, "cat378-cancel")),
                cfg378, r378Log, new HttpClient(cancelHandler), res378);
            cancelHandler.Responder = async _ =>
            {
                await Task.Delay(Timeout.Infinite, cancelCts.Token).ConfigureAwait(false);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            };
            cancelCts.CancelAfter(80);
            bool cancelPropagated = false;
            try { catCancel.RefreshAsync(remoteConn, 0, force: true, new TuiSettings(), cancelCts.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelPropagated = true; }
            catch { cancelPropagated = false; }
            Check("模型清单刷新被取消时向上传播而不是吞成旧清单", cancelPropagated);

            // RAG 目录归并、清空文件哈希、附件增量与目录清空竞态
            var ragHandler = new FakeEmbeddingHandler();
            ragHandler.Responder = body => Task.FromResult(BuildEmbedResponse(body));
            var ragStore378 = new VectorStore(System.IO.Path.Combine(root.Path, "rag378-index.bin"), System.IO.Path.Combine(root.Path, "rag378-meta.sqlite"), r378Log);
            ragStore378.Load(2);
            var ragPaths378 = new PathService(null, System.IO.Path.Combine(root.Path, "rag378-root"));
            var ragSvc378 = new RagService(ragPaths378, r378Log, ragStore378, new EmbeddingClient(new HttpClient(ragHandler), r378Log),
                res378, new ModelCatalogService(ragPaths378, cfg378, r378Log, new HttpClient(ragHandler), res378),
                new RagState { Enabled = true, EmbeddingModel = "fake-embed", Dim = 2, ChunkSize = 64, Overlap = 0 }, cfg378);
            var ragConn378 = new ConnectionSettings();
            string dirA = System.IO.Path.Combine(root.Path, "r378-a");
            string dirB = System.IO.Path.Combine(root.Path, "r378-b");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            string fileA = System.IO.Path.Combine(dirA, "a.txt");
            string fileB = System.IO.Path.Combine(dirB, "b.txt");
            File.WriteAllText(fileA, "alpha content");
            File.WriteAllText(fileB, "beta content");
            var runA = ragSvc378.IndexDirectoryAsync(dirA, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            var runB = ragSvc378.IndexDirectoryAsync(dirB, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            Check("索引多个目录时保留其它目录已有文件块", runA.Added == 1 && runB.Added == 1 && ragStore378.Count == 2
                && ragStore378.Snapshot().Any(c => c.SourceId == fileA) && ragStore378.Snapshot().Any(c => c.SourceId == fileB));

            ragSvc378.ClearAll();
            bool clearHashes = ragStore378.Count == 0 && ragStore378.IndexedFilePaths().Count == 0;
            var rerunA = ragSvc378.IndexDirectoryAsync(dirA, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            Check("清空索引同时清空文件哈希，随后目录可重新索引", clearHashes && rerunA.Added == 1 && ragStore378.Count == 1 && ragStore378.IndexedFilePaths().Count == 1);

            var att378 = new Attachment { Name = "att.txt", SourceId = "att-source-378", Content = "attachment content one" };
            int a1 = ragSvc378.IndexAttachmentAsync(att378, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            int a2 = ragSvc378.IndexAttachmentAsync(att378, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            att378.Content = "attachment content two changed";
            int a3 = ragSvc378.IndexAttachmentAsync(att378, ragConn378, 0, CancellationToken.None).GetAwaiter().GetResult();
            var attSnap = ragStore378.Snapshot();
            Check("附件索引已存在时跳过重复嵌入，内容变化后替换旧块",
                a1 == 1 && a2 == 0 && a3 == 1
                && attSnap.Any(c => c.Text.Contains("two changed")) && !attSnap.Any(c => c.Text.Contains("one")));

            var dirEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dirGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ragHandler.Responder = async body =>
            {
                dirEntered.TrySetResult(true);
                await dirGate.Task.ConfigureAwait(false);
                return BuildEmbedResponse(body);
            };
            string dirRace = System.IO.Path.Combine(root.Path, "r378-race");
            Directory.CreateDirectory(dirRace);
            string raceFile = System.IO.Path.Combine(dirRace, "race.txt");
            File.WriteAllText(raceFile, "racing content");
            var dirRaceTask = Task.Run(() => ragSvc378.IndexDirectoryAsync(dirRace, ragConn378, 0, CancellationToken.None));
            bool dirRaceEntered = dirEntered.Task.Wait(TimeSpan.FromSeconds(5));
            ragSvc378.ClearAll();
            dirGate.TrySetResult(true);
            bool dirRaceDone = dirRaceTask.Wait(TimeSpan.FromSeconds(10)) && !dirRaceTask.IsFaulted;
            (int Added, int Removed, int Skipped) dirRaceResult = dirRaceDone ? dirRaceTask.Result : (0, 0, 0);
            Check("目录索引嵌入途中被清空时放弃结果且不写文件哈希",
                dirRaceEntered && dirRaceDone && dirRaceResult.Added == 0
                && ragStore378.Count == 0 && ragStore378.GetFileHash(raceFile) == null);
        }

        Section("7.3.9 输入编辑、命令边界与检索复用");
        {
            // 文本光标与输入框：左右移动、退格、向前删除都不能切进代理对
            string emojiText = "a😀b";
            Check("文本光标左右移动整对跳过代理对",
                TextCursor.Left(emojiText, 3) == 1 && TextCursor.Right(emojiText, 1) == 3
                && TextCursor.Left("a😀", 3) == 1 && TextCursor.Right("a😀", 1) == 3
                && TextCursor.Snap(emojiText, 2) == 1);
            Check("文本光标退格/删除长度按代理对计",
                TextCursor.BackspaceLength("a😀b", 3) == 2 && TextCursor.BackspaceLength("a😀b", 1) == 1
                && TextCursor.DeleteLength("a😀b", 1) == 2 && TextCursor.DeleteLength("a😀b", 3) == 1);

            var ed379 = new AppState();
            ed379.SetInput("a😀b");
            ed379.MoveCursor(-2); // 4 -> 3 -> 1（emoji 前）
            bool emojiInsOk = ed379.Cursor == 1;
            ed379.DeleteForward();
            bool emojiDelOk = ed379.InputText == "ab" && ed379.Cursor == 1 && HasValidSurrogates(ed379.InputText);
            ed379.SetInput("a😀b");
            ed379.MoveCursor(-1); // 4 -> 3
            ed379.Backspace();
            bool emojiBsOk = ed379.InputText == "ab" && ed379.Cursor == 1;
            ed379.SetInput("a😀");
            ed379.MoveCursor(-1); // 3 -> 1
            ed379.InsertText("X");
            bool emojiInsertOk = ed379.InputText == "aX😀" && ed379.Cursor == 2 && HasValidSurrogates(ed379.InputText);
            Check("输入区在 emoji 前后移动、删除与插入不产生孤立代理项", emojiInsOk && emojiDelOk && emojiBsOk && emojiInsertOk);

            ed379.ClearInput();
            ed379.History.Add("第一条");
            ed379.History.Add("第二条");
            ed379.HistoryIndex = ed379.History.Count;
            ed379.SetInput("草稿");
            bool hp1 = ed379.HistoryPrevious();
            string h1 = ed379.InputText;
            bool hp2 = ed379.HistoryPrevious();
            string h2 = ed379.InputText;
            bool hp3 = ed379.HistoryPrevious();
            int idxAfterHp3 = ed379.HistoryIndex;
            bool hn1 = ed379.HistoryNext();
            string h3 = ed379.InputText;
            bool hn2 = ed379.HistoryNext();
            bool hn3 = ed379.HistoryNext();
            Check("已输入草稿时按 ↑ 仍唤回历史，↓ 翻到底回空并交回滚动",
                hp1 && h1 == "第二条" && hp2 && h2 == "第一条" && hp3 && idxAfterHp3 == 0
                && hn1 && h3 == "第二条" && hn2 && ed379.InputText.Length == 0 && ed379.HistoryIndex == 2 && !hn3);

            string promptVal = null;
            var enter379 = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            var pe379 = new Crux.Ui.Overlays.PromptOverlay("标题", "标签", "a😀b", "提示", v => promptVal = v);
            var left379 = new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false);
            var del379 = new ConsoleKeyInfo('\0', ConsoleKey.Delete, false, false, false);
            var bs379 = new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false);
            pe379.HandleKey(left379, null); // 4 -> 3
            pe379.HandleKey(left379, null); // 3 -> 1
            pe379.HandleKey(del379, null);  // 删除整对 emoji -> "ab"
            pe379.HandleKey(bs379, null);   // 删除 a -> "b"
            pe379.HandleKey(enter379, null);
            Check("浮层输入框左右移动/删除不拆代理对", promptVal == "b");

            string promptVal2 = null;
            var pe379b = new Crux.Ui.Overlays.PromptOverlay("标题", "标签", "😀x", "提示", v => promptVal2 = v);
            pe379b.HandleKey(left379, null); // 3 -> 2
            pe379b.HandleKey(left379, null); // 2 -> 0
            pe379b.HandleKey(new ConsoleKeyInfo('甲', ConsoleKey.None, false, false, false), null);
            pe379b.HandleKey(enter379, null);
            Check("浮层输入框跨过 emoji 后在正确位置插入字符", promptVal2 == "甲😀x" && HasValidSurrogates(promptVal2));

            Check("打字机前缀长度不切开代理对",
                TextWidth.SafePrefixLength("a😀b", 2) == 3
                && TextWidth.SafePrefixLength("a😀b", 1) == 1
                && TextWidth.SafePrefixLength("a😀b", 99) == 4
                && HasValidSurrogates(TextWidth.SafeSlice("a😀b", 0, TextWidth.SafePrefixLength("a😀b", 2))));

            // 工具结果截断：截断点刚好落在 emoji 高代理上
            string execRoot379 = System.IO.Path.Combine(root.Path, "exec379");
            Directory.CreateDirectory(execRoot379);
            var exec379 = new Tools.ToolExecutor(new Tools.ToolRegistry(execRoot379));
            string bigLine379 = new string('a', Tools.ToolExecutor.MaxResultChars - 1) + "😀tail";
            File.WriteAllText(System.IO.Path.Combine(execRoot379, "emoji.txt"), bigLine379, new System.Text.UTF8Encoding(false));
            var cutRes379 = exec379.Execute("read_file", "{\"path\":\"emoji.txt\"}", new Tools.ToolContext { ToolRoot = execRoot379 });
            Check("工具结果超长截断不切断代理对",
                cutRes379.Ok && cutRes379.Text.Contains("结果已截断") && HasValidSurrogates(cutRes379.Text)
                && cutRes379.Text.StartsWith(new string('a', Tools.ToolExecutor.MaxResultChars - 1)));

            // /rag on|off 幂等；/temp 拒绝 NaN/Infinity
            var s379Paths = new PathService(null, System.IO.Path.Combine(root.Path, "s379-root"));
            Directory.CreateDirectory(s379Paths.DataRoot);
            var s379Log = new LogService(System.IO.Path.Combine(s379Paths.DataRoot, "s379.log"), System.IO.Path.Combine(s379Paths.DataRoot, "s379.err"));
            var s379Cfg = new TuiProjectConfig();
            var s379Res = new EndpointResolver(s379Cfg);
            var s379Handler = new FakeEmbeddingHandler();
            s379Handler.Responder = body => Task.FromResult(BuildEmbedResponse(body));
            var s379Store = new VectorStore(System.IO.Path.Combine(s379Paths.DataRoot, "idx379.bin"), System.IO.Path.Combine(s379Paths.DataRoot, "meta379.sqlite"), s379Log);
            var s379Rag = new RagService(s379Paths, s379Log, s379Store, new EmbeddingClient(new HttpClient(s379Handler), s379Log),
                s379Res, new ModelCatalogService(s379Paths, s379Cfg, s379Log, new HttpClient(s379Handler), s379Res),
                new RagState { Enabled = true, EmbeddingModel = "fake-embed", Dim = 2, ChunkSize = 64, Overlap = 0 }, s379Cfg);
            var s379Ctx = new TuiContext { State = new AppState(), Rag = s379Rag, SettingsService = new SettingsService(s379Paths, s379Log) };
            bool ragOn379 = SlashCommands.TryExecute("/rag on", s379Ctx);
            bool ragOff379 = SlashCommands.TryExecute("/rag off", s379Ctx);
            bool ragOff379b = SlashCommands.TryExecute("/rag off", s379Ctx);
            Check("/rag on 已开启时保持开启，/rag off 重复执行保持关闭",
                ragOn379 && ragOff379 && ragOff379b && !s379Rag.State.Enabled && s379Ctx.State.Toast?.Text == "RAG：关闭");
            bool ragOn379b = SlashCommands.TryExecute("/rag on", s379Ctx);
            Check("/rag on 关闭后可重新开启", ragOn379b && s379Rag.State.Enabled && s379Ctx.State.Toast?.Text == "RAG：开启");
            bool ragWsOn = SlashCommands.TryExecute("/rag\u3000on", s379Ctx);
            bool ragWsOff = SlashCommands.TryExecute("/rag\toff", s379Ctx);
            Check("斜杠命令与参数之间支持全角空格与 Tab",
                ragWsOn && ragWsOff && !s379Rag.State.Enabled && s379Ctx.State.Toast?.Text == "RAG：关闭");

            var numSession379 = new Session { Id = "s-num379", ModelId = "m" };
            numSession379.Sampling.Temp = 0.7;
            var numCtx379 = new TuiContext { State = new AppState() };
            numCtx379.State.Current = numSession379;
            bool nan379 = SlashCommands.TryExecute("/temp NaN", numCtx379);
            bool inf379 = SlashCommands.TryExecute("/temp Infinity", numCtx379);
            Check("/temp 拒绝 NaN 与 Infinity 且不污染采样参数",
                nan379 && inf379 && Math.Abs(numSession379.Sampling.Temp - 0.7) < 1e-9);

            // GroundService 复用已经取到的 RAG 结果，不再为同一问题重复请求嵌入
            var gHandler379 = new FakeEmbeddingHandler();
            int gEmbCalls379 = 0;
            gHandler379.Responder = body =>
            {
                Interlocked.Increment(ref gEmbCalls379);
                return Task.FromResult(BuildEmbedResponse(body));
            };
            var gPaths379 = new PathService(null, System.IO.Path.Combine(root.Path, "ground379-root"));
            Directory.CreateDirectory(gPaths379.DataRoot);
            var gLog379 = new LogService(System.IO.Path.Combine(gPaths379.DataRoot, "g379.log"), System.IO.Path.Combine(gPaths379.DataRoot, "g379.err"));
            var gCfg379 = new TuiProjectConfig();
            var gRes379 = new EndpointResolver(gCfg379);
            var gStore379 = new VectorStore(System.IO.Path.Combine(gPaths379.DataRoot, "gidx.bin"), System.IO.Path.Combine(gPaths379.DataRoot, "gmeta.sqlite"), gLog379);
            var gRag379 = new RagService(gPaths379, gLog379, gStore379, new EmbeddingClient(new HttpClient(gHandler379), gLog379),
                gRes379, new ModelCatalogService(gPaths379, gCfg379, gLog379, new HttpClient(gHandler379), gRes379),
                new RagState { Enabled = true, EmbeddingModel = "fake-embed", Dim = 2, ChunkSize = 64, Overlap = 0 }, gCfg379);
            var gDb379 = new ProjectionDb(System.IO.Path.Combine(gPaths379.DataRoot, "proj379.sqlite"), gLog379);
            var gFacts379 = new FactStore(System.IO.Path.Combine(gPaths379.DataRoot, "facts379.json"), gLog379);
            var gSvc379 = new GroundService(gDb379, gFacts379, gRag379,
                new GroundState { Enabled = true, RagEnabled = true, SqlEnabled = false, ConfidenceThreshold = 0 }, gLog379);
            var cachedRag379 = new RagContext();
            cachedRag379.Memories.Add(new RagMemory
            {
                Source = "session", SourceId = "s379", MessageId = "m379", Text = "缓存记忆内容", Score = 0.9, Tokens = 12
            });
            var gCtx379a = gSvc379.RunAsync("请比较这两个方案", new ConnectionSettings(), 0, new ContextBudget(), CancellationToken.None, cachedRag379).GetAwaiter().GetResult();
            int afterPre379 = gEmbCalls379;
            var gCtx379b = gSvc379.RunAsync("请比较这两个方案", new ConnectionSettings(), 0, new ContextBudget(), CancellationToken.None).GetAwaiter().GetResult();
            int afterFallback379 = gEmbCalls379;
            Check("GroundService 复用预取 RAG 结果不再重复嵌入，未传入时回退自行检索",
                afterPre379 == 0 && afterFallback379 == 1
                && gCtx379a.Facts.Any(f => f.Kind == "RAG" && f.Value.Contains("缓存记忆内容")));
        }

        Section("7.4.0 校验引用、命令空白与筛选退格");
        {
            var citeFacts = new List<GroundFact> { new() { Key = "价格", Value = "19 元", Kind = "SQL" } };
            var citeMemory = AnswerVerifier.Verify("参考 [记忆12]，价格为 19 元", citeFacts);
            var citeFact = AnswerVerifier.Verify("参考 [事实10]，价格为 19 元", citeFacts);
            Check("回答校验忽略 [记忆12]/[事实10] 等两位引用编号",
                citeMemory.Ok && citeFact.Ok && AnswerVerifier.HasCitation("见 [事实10]"));
            var citeWrong = AnswerVerifier.Verify("共 12 项，见 [记忆12]", citeFacts);
            Check("剔除引用编号后真实断言数字仍告警且不牵连引用",
                !citeWrong.Ok && citeWrong.Warnings.Any(w => w.Contains("12")) && citeWrong.Warnings.All(w => !w.Contains("记忆")));

            string hsAccepted = null;
            var hsCtx = new TuiContext { State = new AppState() };
            hsCtx.State.History.Add("abc");
            var hsOverlay = new Crux.Ui.Overlays.HistorySearchOverlay(v => hsAccepted = v);
            hsOverlay.OnOpen(hsCtx);
            hsOverlay.HandleKey(new ConsoleKeyInfo('\uD83D', ConsoleKey.None, false, false, false), hsCtx);
            hsOverlay.HandleKey(new ConsoleKeyInfo('\uDE00', ConsoleKey.None, false, false, false), hsCtx);
            hsOverlay.HandleKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false), hsCtx);
            var enter400 = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            foreach (char ch in "abc")
                hsOverlay.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.None, false, false, false), hsCtx);
            hsOverlay.HandleKey(enter400, hsCtx);
            Check("历史检索筛选框退格整对删除 emoji 后仍能命中", hsAccepted == "abc");

            var sbLast = new System.Text.StringBuilder("a😀");
            TextCursor.RemoveLast(sbLast);
            string afterEmoji = sbLast.ToString();
            TextCursor.RemoveLast(sbLast);
            TextCursor.RemoveLast(sbLast);
            Check("筛选框末尾退格按代理对删除且空串安全", afterEmoji == "a" && sbLast.Length == 0);
        }

        Section("7.4.1 数值边界、模型过滤、会话路径与网页解码");
        {
            Check("数值解析拒绝 NaN、Infinity、空串与逗号小数", !NumberText.TryParseFinite("NaN", out _) && !NumberText.TryParseFinite("Infinity", out _)
                && !NumberText.TryParseFinite("-Infinity", out _) && !NumberText.TryParseFinite("  ", out _) && !NumberText.TryParseFinite("1,5", out _)
                && NumberText.TryParseFinite("-1.25e1", out double numVal) && Math.Abs(numVal + 12.5) < 1e-9);

            var shadowNan = DebugCommands.ParseShadowArgs(new[] { "--temp", "NaN", "问题" });
            var shadowOk = DebugCommands.ParseShadowArgs(new[] { "--temp", "0.35", "问题" });
            Check("影子请求拒绝 NaN 温度并接受正常小数", shadowNan.Temp == null && shadowOk.Temp.HasValue && Math.Abs(shadowOk.Temp.Value - 0.35) < 1e-9 && shadowOk.Prompt == "问题");

            var chatOnly = ModelCatalogService.ChatEntries(new List<ModelEntry>
            {
                new() { Id = "embed-1", IsEmbedding = true },
                new() { Id = "chat-1" },
                null,
                new() { Id = "  " }
            });
            Check("侧栏与模型选择器统一过滤嵌入模型与空项", chatOnly.Count == 1 && chatOnly[0].Id == "chat-1");

            var secPaths = new PathService(null, System.IO.Path.Combine(root.Path, "sec-root"));
            Directory.CreateDirectory(secPaths.SessionsDir);
            var secStore = new SessionStore(secPaths, new LogService(System.IO.Path.Combine(secPaths.DataRoot, "sec.log"), System.IO.Path.Combine(secPaths.DataRoot, "sec.err")));
            bool pathBlocked = false;
            try { secStore.PathFor("../escape"); } catch (TuiError) { pathBlocked = true; }
            Check("会话 Id 拒绝路径穿越与分隔符", pathBlocked && SessionStore.IsSafeSessionId("s-中文_1")
                && !SessionStore.IsSafeSessionId("..") && !SessionStore.IsSafeSessionId("a/b") && !SessionStore.IsSafeSessionId("a\\b") && !SessionStore.IsSafeSessionId("C:evil"));
            string evilFile = System.IO.Path.Combine(secPaths.SessionsDir, "evil-stem.json");
            File.WriteAllText(evilFile, "{\"id\":\"..\\\\..\\\\escape\",\"schemaVersion\":1,\"messages\":[]}");
            var safeLoaded = secStore.LoadFile(evilFile);
            Check("会话 JSON 非法 Id 载入回退为文件名且后续保存不越界",
                safeLoaded.Id == "evil-stem" && System.IO.Path.GetDirectoryName(secStore.PathFor(safeLoaded.Id)) == secPaths.SessionsDir);

            Check("http/https 地址判断忽略空白与协议大小写", ToolRegistry.IsHttpUrl("  HTTPS://example.com/a ")
                && ToolRegistry.IsHttpUrl("http://example.com") && !ToolRegistry.IsHttpUrl("ftp://example.com") && !ToolRegistry.IsHttpUrl(null));

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            byte[] gbkHead = System.Text.Encoding.ASCII.GetBytes("<html><head><meta charset=\"gbk\"></head><body>");
            byte[] gbkBody = System.Text.Encoding.GetEncoding("gbk").GetBytes("中文测试");
            byte[] gbkTail = System.Text.Encoding.ASCII.GetBytes("</body></html>");
            string gbkText = ToolRegistry.DecodeBody(gbkHead.Concat(gbkBody).Concat(gbkTail).ToArray(), null, 500000, out bool gbkTrunc);
            Check("网页抓取按 meta charset 解码 GBK 中文", gbkText.Contains("中文测试") && !gbkTrunc);

            byte[] emojiBytes = new System.Text.UTF8Encoding(false).GetBytes("a😀b");
            string cutEmoji = ToolRegistry.DecodeBody(emojiBytes, "utf-8", 2, out bool emojiTrunc);
            Check("网页正文截断不切半个 emoji", emojiTrunc && cutEmoji == "a" && HasValidSurrogates(cutEmoji));

            var remoteOnly = new List<ModelEntry> { new() { Id = "remote-x", Endpoint = "remote", CostPer1K = 0, AvgLatencyMs = 100 } };
            var remoteDecision = new AutoRouter(2).Decide(SignalExtractor.Extract("你好", new RouterPreferences()), remoteOnly, new RouterPreferences(), null);
            Check("路由报告端点跟随选中模型而非固定 local", remoteDecision?.AutoConfig?.Endpoint == "remote");
        }

        Section("7.4.2 面板输入、筛选与跨区域数值一致性");
        {
            var spState = new AppState();
            spState.Sessions.AddRange(new[]
            {
                new Session { Id = "s1", Name = "alpha" },
                new Session { Id = "s2", Name = "beta" },
                new Session { Id = "s3", Name = "north" }
            });
            spState.CurrentSessionId = "s1";
            spState.Current = spState.Sessions[0];
            var spCtx = new TuiContext { State = spState, SessionSvc = new SessionService(spState, null, null, null, null, () => "Auto") };
            var sp = new Crux.Ui.Overlays.SessionPickerOverlay();
            sp.OnOpen(spCtx);
            sp.HandleKey(new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false), spCtx);
            Check("会话选择器小写字母进入筛选而非触发快捷键",
                sp.TitleRight == "1 个" && spState.Sessions.Count == 3);

            string ppPicked = null;
            string ppDir = System.IO.Path.Combine(root.Path, "pathpick");
            Directory.CreateDirectory(ppDir);
            for (int i = 0; i < 400; i++) File.WriteAllText(System.IO.Path.Combine(ppDir, $"a{i:D3}.txt"), "x");
            string ppTarget = System.IO.Path.Combine(ppDir, "zzz_needle_target.txt");
            File.WriteAllText(ppTarget, "target");
            var pp = new Crux.Ui.Overlays.PathPickerOverlay(ppDir, p => ppPicked = p);
            pp.OnOpen(null);
            foreach (char ch in "needle")
                pp.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.None, false, false, false), null);
            pp.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false), null);
            Check("路径选择器先筛选后截断，大目录第 400 个之后的匹配文件也能选中",
                ppPicked != null && System.IO.Path.GetFullPath(ppPicked) == System.IO.Path.GetFullPath(ppTarget));

            string hsAccepted2 = null;
            var hsCtx2 = new TuiContext { State = new AppState() };
            hsCtx2.State.History.Add("alpha");
            hsCtx2.State.History.Add("beta");
            hsCtx2.State.History.Add("alphabet");
            var hs2 = new Crux.Ui.Overlays.HistorySearchOverlay(v => hsAccepted2 = v);
            hs2.OnOpen(hsCtx2);
            hs2.HandleKey(new ConsoleKeyInfo('a', ConsoleKey.None, false, false, false), hsCtx2);
            var hsDown = new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
            hs2.HandleKey(hsDown, hsCtx2);
            hs2.HandleKey(hsDown, hsCtx2);
            hs2.HandleKey(new ConsoleKeyInfo('l', ConsoleKey.None, false, false, false), hsCtx2);
            hs2.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false), hsCtx2);
            Check("历史检索缩小结果后选中项归零，Enter 仍可回填第一条", hsAccepted2 == "alphabet");

            var cp = new Crux.Ui.Overlays.CommandPaletteOverlay(Crux.Ui.Overlays.CommandPaletteOverlay.Mode.Commands);
            var cpCtx = new TuiContext();
            cp.OnOpen(cpCtx);
            var cpDown = new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false);
            for (int i = 0; i < 5; i++) cp.HandleKey(cpDown, cpCtx);
            foreach (char ch in "zzzzzz")
                cp.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.None, false, false, false), cpCtx);
            for (int i = 0; i < 6; i++)
                cp.HandleKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false), cpCtx);
            var cpRowsField = typeof(Crux.Ui.Overlays.CommandPaletteOverlay).GetField("_rows", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var cpSelField = typeof(Crux.Ui.Overlays.CommandPaletteOverlay).GetField("_selected", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var cpRows = (System.Collections.IList)cpRowsField.GetValue(cp);
            int cpSelected = (int)cpSelField.GetValue(cp);
            int cpFirstRun = -1;
            for (int i = 0; i < cpRows.Count; i++)
            {
                bool isHeader = (bool)cpRows[i].GetType().GetProperty("IsHeader").GetValue(cpRows[i]);
                if (!isHeader) { cpFirstRun = i; break; }
            }
            Check("命令面板退格清空查询后选中项回到第一条可执行项",
                cpFirstRun >= 0 && cpSelected == cpFirstRun && cpSelected < cpRows.Count);

            string crlfAccepted = null;
            var crlfOverlay = new Crux.Ui.Overlays.PromptOverlay("t", "t", "a\r\nb", "h", v => crlfAccepted = v);
            crlfOverlay.HandleKey(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false), null);
            crlfOverlay.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false), null);
            string numAccepted = null;
            var numOverlay = new Crux.Ui.Overlays.PromptOverlay("t", "t", "", "h", v => numAccepted = v, numeric: true);
            foreach (char ch in "-1.5.,-2")
                numOverlay.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.None, false, false, false), null);
            numOverlay.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false), null);
            Check("输入框归一化 CRLF 游标，数值模式屏蔽逗号/重复小数点/非法负号",
                crlfAccepted == "a\n" && numAccepted == "-1.52");

            string dcFile = System.IO.Path.Combine(root.Path, "debug-cases-742.json");
            File.WriteAllText(dcFile, "[{\"prompt\":\"p\",\"temperature\":\"0.7\",\"topP\":\"0.9\"},{\"prompt\":\"q\",\"temperature\":\"NaN\"},{\"prompt\":\"r\",\"maxTokens\":\" 128 \"}]");
            var oldCulture = System.Globalization.CultureInfo.CurrentCulture;
            bool numCultureOk;
            bool dbgCultureOk;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                numCultureOk = NumberText.Format(0.7, "0.0") == "0.7" && NumberText.TryParseFinite("0.7", out double nf) && Math.Abs(nf - 0.7) < 1e-9
                    && NumberText.TryParseInt("-12", out int ni) && ni == -12 && NumberText.TryParseInt(" 64 ", out int ni2) && ni2 == 64
                    && !NumberText.TryParseInt("1,2", out _) && !NumberText.TryParseInt("1.5", out _) && !NumberText.TryParseInt("", out _);
                var dcSet = DebugCaseFile.Load(dcFile);
                dbgCultureOk = dcSet.Cases.Count == 3
                    && dcSet.Cases[0].Temperature.HasValue && Math.Abs(dcSet.Cases[0].Temperature.Value - 0.7) < 1e-9
                    && dcSet.Cases[0].TopP.HasValue && Math.Abs(dcSet.Cases[0].TopP.Value - 0.9) < 1e-9
                    && dcSet.Cases[1].Temperature == null
                    && dcSet.Cases[2].MaxTokens == 128;
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = oldCulture;
            }
            Check("逗号小数区域下数值格式化/整数解析保持 Invariant 且调试用例拒绝 NaN", numCultureOk && dbgCultureOk);
        }

        Section("7.4.3 SQL 字面量校验与会话草稿隔离");
        {
            bool literalAccepted =
                Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'hello'") == null
                && Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'O''Brien'") == null
                && Text2Sql.Validate("SELECT count(*) AS c FROM messages WHERE content LIKE '%update; -- drop%' AND role = 'it''s'") == null
                && Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'a--b';") == null;
            Check("SQL 校验放行字符串字面量里的普通单词、转义引号与关键字/分号字样", literalAccepted);

            bool literalRejected =
                Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'unterminated") != null
                && Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'a'; DELETE FROM sessions") != null
                && Text2Sql.Validate("SELECT name FROM sessions WHERE name = 'a' -- comment") != null
                && Text2Sql.Validate("SELECT secret FROM sessions") != null
                && Text2Sql.Validate("SELECT name FROM secret_table") != null;
            Check("SQL 校验仍拒绝未闭合字面量、多语句、注释注入与白名单外表列", literalRejected);

            var draftState = new AppState();
            var draftA = new Session { Id = "s-draft-a", Name = "草稿 A" };
            var draftB = new Session { Id = "s-draft-b", Name = "草稿 B" };
            draftState.Sessions.AddRange(new[] { draftA, draftB });
            draftState.Current = draftA;
            draftState.CurrentSessionId = draftA.Id;
            string draftLog = System.IO.Path.Combine(root.Path, "draft.log");
            var draftSvc = new SessionService(draftState, null, null, null,
                new LogService(draftLog, System.IO.Path.Combine(root.Path, "draft.err")), () => "Auto");
            var attA = new Attachment { Name = "a.txt", SourceId = "att-a", Content = "A" };
            var attB = new Attachment { Name = "b.txt", SourceId = "att-b", Content = "B" };
            draftState.Input.Append("A 草稿");
            draftState.Cursor = 2;
            draftState.PendingAttachment = attA;

            draftSvc.SwitchTo(draftB);
            bool clearedForB = draftState.Input.Length == 0 && draftState.Cursor == 0 && draftState.PendingAttachment == null;
            draftState.Input.Append("B 草稿");
            draftState.Cursor = draftState.Input.Length;
            draftState.PendingAttachment = attB;

            draftSvc.SwitchTo(draftA);
            bool restoredA = draftState.InputText == "A 草稿" && draftState.Cursor == 2 && ReferenceEquals(draftState.PendingAttachment, attA);
            draftSvc.SwitchTo(draftA); // 同一会话重复切换不清理现场
            bool sameSessionKept = draftState.InputText == "A 草稿" && ReferenceEquals(draftState.PendingAttachment, attA);

            draftSvc.SwitchTo(draftB);
            bool restoredB = draftState.InputText == "B 草稿" && draftState.Cursor == draftState.Input.Length
                && ReferenceEquals(draftState.PendingAttachment, attB);
            Check("切换会话按会话隔离并恢复输入草稿与待发附件，同一会话切换不丢现场",
                clearedForB && restoredA && sameSessionKept && restoredB);
        }

        Section("7.4.4 本地文本编码识别与二进制附件拒收");
        {
            string encDir = System.IO.Path.Combine(root.Path, "textbytes-744");
            Directory.CreateDirectory(encDir);
            string utf8Path = System.IO.Path.Combine(encDir, "utf8.txt");
            string gbkPath = System.IO.Path.Combine(encDir, "gbk.txt");
            string utf16Path = System.IO.Path.Combine(encDir, "utf16.txt");
            string utf32Path = System.IO.Path.Combine(encDir, "utf32.txt");
            File.WriteAllText(utf8Path, "纯 UTF-8 中文", new System.Text.UTF8Encoding(false));
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            File.WriteAllBytes(gbkPath, System.Text.Encoding.GetEncoding("gbk").GetBytes("国标中文 GBK 文本"));
            File.WriteAllBytes(utf16Path, System.Text.Encoding.Unicode.GetPreamble()
                .Concat(System.Text.Encoding.Unicode.GetBytes("UTF-16 中文")).ToArray());
            File.WriteAllBytes(utf32Path, System.Text.Encoding.UTF32.GetPreamble()
                .Concat(System.Text.Encoding.UTF32.GetBytes("UTF-32 中文")).ToArray());

            bool decodedAll = true;
            foreach (var (p, expected) in new[]
                     {
                         (utf8Path, "纯 UTF-8 中文"),
                         (gbkPath, "国标中文 GBK 文本"),
                         (utf16Path, "UTF-16 中文"),
                         (utf32Path, "UTF-32 中文")
                     })
            {
                var loaded = Attachments.Load(p);
                if (loaded.Content != expected || loaded.Name != System.IO.Path.GetFileName(p)
                    || loaded.Tokens <= 0 || loaded.SourceId != new FileInfo(p).FullName)
                    decodedAll = false;
            }
            Check("附件读取自动识别 UTF-8、GBK/GB18030 与 UTF-16/UTF-32 BOM 编码", decodedAll);

            string binPath = System.IO.Path.Combine(encDir, "binary.txt");
            File.WriteAllBytes(binPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02, 0xFF });
            TuiError binErr = null;
            try { Attachments.Load(binPath); }
            catch (TuiError ex) { binErr = ex; }
            bool binaryRejected = binErr != null && binErr.Title == "附件不是文本文件"
                && TextBytes.TryDecode(new byte[] { 0x00, 0x01 }, out _, out _) == false;
            Check("含 NUL 的二进制文件被拒绝附加并给出可操作提示", binaryRejected);
        }

        Section("7.4.5 Windows PowerShell 回退输出的中文编码");
        {
            bool legacyOk = true;
            if (OperatingSystem.IsWindows())
            {
                legacyOk = false;
                try
                {
                    var psi = ToolRegistry.BuildShellStartInfo("Write-Output '中文回退 OK'", root.Path, forceLegacyPowerShell: true);
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc != null)
                    {
                        var outTask = proc.StandardOutput.ReadToEndAsync();
                        var errTask = proc.StandardError.ReadToEndAsync();
                        if (proc.WaitForExit(15000))
                        {
                            string outText = outTask.GetAwaiter().GetResult();
                            legacyOk = proc.ExitCode == 0
                                       && outText.Contains("中文回退 OK", StringComparison.Ordinal)
                                       && outText.IndexOf('\uFFFD') < 0;
                        }
                        else
                        {
                            try { proc.Kill(true); } catch { /* 已退出 */ }
                        }
                    }
                }
                catch { legacyOk = false; }
            }
            Check("Windows PowerShell 5.1 回退路径以 UTF-8 输出中文不乱码", legacyOk);
        }

        Section("7.4.6 本地文件工具编码识别与二进制跳过");
        {
            string toolEncDir = System.IO.Path.Combine(root.Path, "tools-746");
            Directory.CreateDirectory(toolEncDir);
            var toolEncExec = new Tools.ToolExecutor(new Tools.ToolRegistry(toolEncDir));
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            File.WriteAllBytes(System.IO.Path.Combine(toolEncDir, "gbk.txt"),
                System.Text.Encoding.GetEncoding("gbk").GetBytes("第一行 中文\r\n第二行 国标内容\r\n"));
            File.WriteAllBytes(System.IO.Path.Combine(toolEncDir, "binary.txt"),
                new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x01, 0x02 });
            var gbkRead = toolEncExec.Execute("read_file", "{\"path\":\"gbk.txt\"}", new Tools.ToolContext { ToolRoot = toolEncDir });
            bool readOk = gbkRead.Ok && gbkRead.Text.Contains("第一行 中文") && gbkRead.Text.Contains("第二行 国标内容")
                          && gbkRead.Text.IndexOf('\uFFFD') < 0;
            var gbkSearch = toolEncExec.Execute("search_files", "{\"pattern\":\"国标\",\"path\":\".\"}", new Tools.ToolContext { ToolRoot = toolEncDir });
            bool searchOk = gbkSearch.Ok && gbkSearch.Text.Contains("gbk.txt:2:") && gbkSearch.Text.Contains("第二行 国标内容")
                            && !gbkSearch.Text.Contains("binary.txt") && gbkSearch.Text.IndexOf('\uFFFD') < 0;
            var binRead = toolEncExec.Execute("read_file", "{\"path\":\"binary.txt\"}", new Tools.ToolContext { ToolRoot = toolEncDir });
            Check("read_file 与 search_files 自动识别 GBK 中文文本，二进制文件被拒读并跳过搜索",
                readOk && searchOk && !binRead.Ok && binRead.Text.Contains("不是文本文件"));
            string exact120Path = System.IO.Path.Combine(toolEncDir, "exact120.txt");
            string over120Path = System.IO.Path.Combine(toolEncDir, "over120.txt");
            File.WriteAllText(exact120Path, string.Join("\n", Enumerable.Range(1, 120).Select(i => "line " + i)), new System.Text.UTF8Encoding(false));
            File.WriteAllText(over120Path, string.Join("\n", Enumerable.Range(1, 121).Select(i => "line " + i)), new System.Text.UTF8Encoding(false));
            var exactRead = toolEncExec.Execute("read_file", "{\"path\":\"exact120.txt\"}", new Tools.ToolContext { ToolRoot = toolEncDir });
            var overRead = toolEncExec.Execute("read_file", "{\"path\":\"over120.txt\"}", new Tools.ToolContext { ToolRoot = toolEncDir });
            Check("read_file 恰好 120 行不误报截断，121 行才提示仅显示前 120 行",
                exactRead.Ok && !exactRead.Text.Contains("仅显示前 120 行")
                && overRead.Ok && overRead.Text.Contains("仅显示前 120 行"));
        }

        Section("7.4.7 外部编辑回填编码与临时文件清理");
        {
            string edDir = System.IO.Path.Combine(root.Path, "editor-747");
            Directory.CreateDirectory(edDir);
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            string gbkPath = System.IO.Path.Combine(edDir, "gbk.txt");
            File.WriteAllBytes(gbkPath, System.Text.Encoding.GetEncoding("gbk").GetBytes("外部编辑\r\n第二行"));
            string utf16Path = System.IO.Path.Combine(edDir, "utf16.txt");
            File.WriteAllBytes(utf16Path, System.Text.Encoding.Unicode.GetPreamble()
                .Concat(System.Text.Encoding.Unicode.GetBytes("宽字符\r\n回填")).ToArray());
            string binPath = System.IO.Path.Combine(edDir, "binary.txt");
            File.WriteAllBytes(binPath, new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFF });
            bool gbkOk = TuiApp.TryReadEditorText(gbkPath, out string gbkText, out _) && gbkText == "外部编辑\n第二行";
            bool utf16Ok = TuiApp.TryReadEditorText(utf16Path, out string utf16Text, out _) && utf16Text == "宽字符\n回填";
            bool binOk = !TuiApp.TryReadEditorText(binPath, out _, out string binError) && !string.IsNullOrWhiteSpace(binError);
            Check("外部编辑器回填自动识别 GBK/UTF-16 并把 CRLF 统一为 LF，二进制内容拒绝回填",
                gbkOk && utf16Ok && binOk);

            string cleanupRoot = System.IO.Path.Combine(root.Path, "paths-747");
            var paths = new PathService(root.Path, cleanupRoot);
            paths.EnsureDirectories();
            string oldTmp = System.IO.Path.Combine(paths.TempDir, "old.tmp");
            string oldEditor = System.IO.Path.Combine(paths.TempDir, "crux-old.txt");
            string freshEditor = System.IO.Path.Combine(paths.TempDir, "crux-new.txt");
            File.WriteAllText(oldTmp, "old");
            File.WriteAllText(oldEditor, "old editor");
            File.WriteAllText(freshEditor, "new editor");
            DateTime oldTime = DateTime.Now.AddDays(-2);
            File.SetLastWriteTime(oldTmp, oldTime);
            File.SetLastWriteTime(oldEditor, oldTime);
            paths.EnsureDirectories();
            Check("清理崩溃残留：删除一天前的 crux-*.txt 与 *.tmp，保留当天回填文件",
                !File.Exists(oldTmp) && !File.Exists(oldEditor) && File.Exists(freshEditor));
        }

        Section("7.4.8 向导 RAG 提示保留与外部编辑回填归属");
        {
            var wizCfg = new TuiProjectConfig();
            var wizRes = new EndpointResolver(wizCfg);
            var wizPaths = new PathService(null, System.IO.Path.Combine(root.Path, "wiz748"));
            var wizLog = new LogService(System.IO.Path.Combine(root.Path, "wiz748.log"), System.IO.Path.Combine(root.Path, "wiz748.err"));
            var wizStore = new VectorStore(System.IO.Path.Combine(root.Path, "wiz748-index.bin"), System.IO.Path.Combine(root.Path, "wiz748-meta.sqlite"), wizLog);
            var wizModels = new ModelCatalogService(wizPaths, wizCfg, wizLog, new HttpClient(), wizRes);
            var wizRag = new RagService(wizPaths, wizLog, wizStore, new EmbeddingClient(new HttpClient(), wizLog), wizRes,
                wizModels, new RagState { Enabled = true, EmbeddingModel = "", Dim = 2, ChunkSize = 64, Overlap = 0 }, wizCfg);
            var failedChoice = Crux.Ui.Overlays.FirstRunWizard.ResolveRagChoice(wizRag, true);
            bool ragFailOk = !failedChoice.Enabled && !wizRag.State.Enabled
                             && !string.IsNullOrWhiteSpace(failedChoice.Warning) && failedChoice.Warning.Contains("嵌入模型");
            wizRag.State.EmbeddingModel = "text-embed";
            var okChoice = Crux.Ui.Overlays.FirstRunWizard.ResolveRagChoice(wizRag, true);
            bool ragOk = okChoice.Enabled && wizRag.State.Enabled && okChoice.Warning == null;
            Check("向导开启 RAG 失败时关闭状态并保留失败原因，配置嵌入模型后可正常开启",
                ragFailOk && ragOk);

            var editorState = new AppState();
            var sessA = new Session { Id = "s-editor-a", Name = "会话A" };
            var sessB = new Session { Id = "s-editor-b", Name = "会话B" };
            editorState.Sessions.Add(sessA);
            editorState.Sessions.Add(sessB);
            editorState.Current = sessA;
            editorState.CurrentSessionId = sessA.Id;
            editorState.SetInput("旧输入");
            var sameSession = TuiApp.ApplyEditorBackfill(editorState, sessA.Id, "直接回填正文");
            bool sameOk = sameSession.Ok && editorState.InputText == "直接回填正文";
            editorState.Current = sessB;
            editorState.CurrentSessionId = sessB.Id;
            editorState.SetInput("B 的新草稿");
            var switched = TuiApp.ApplyEditorBackfill(editorState, sessA.Id, "原会话正文");
            bool switchedOk = switched.Ok && editorState.InputText == "B 的新草稿"
                              && editorState.DraftInputs.TryGetValue(sessA.Id, out string savedDraft) && savedDraft == "原会话正文"
                              && editorState.DraftCursors.TryGetValue(sessA.Id, out int savedCursor) && savedCursor == "原会话正文".Length;
            var deleted = TuiApp.ApplyEditorBackfill(editorState, "s-editor-gone", "丢失");
            bool deletedOk = !deleted.Ok && deleted.Message.Contains("已删除") && editorState.InputText == "B 的新草稿";
            Check("外部编辑回填绑定发起会话：切换后写入原会话草稿，原会话删除时拒绝覆盖当前输入",
                sameOk && switchedOk && deletedOk);
        }

        Section("7.4.9 本地数据载入归一化");
        {
            var normPaths = new PathService(null, System.IO.Path.Combine(root.Path, "norm749-root"));
            Directory.CreateDirectory(normPaths.SessionsDir);
            var normLog = new LogService(System.IO.Path.Combine(normPaths.DataRoot, "norm749.log"), System.IO.Path.Combine(normPaths.DataRoot, "norm749.err"));
            var normStore = new SessionStore(normPaths, normLog);
            string mismatched = System.IO.Path.Combine(normPaths.SessionsDir, "stem-canonical.json");
            File.WriteAllText(mismatched, "{\"id\":\"other-id\",\"schemaVersion\":1,\"messages\":[]}");
            var normalized = normStore.LoadFile(mismatched);
            bool stemOk = normalized.Id == "stem-canonical"
                          && string.Equals(normStore.PathFor(normalized.Id), mismatched, StringComparison.OrdinalIgnoreCase);
            normStore.Save(normalized);
            string[] sessionFiles = Directory.GetFiles(normPaths.SessionsDir, "*.json");
            bool noDuplicate = sessionFiles.Length == 1 && normStore.LoadAll().Count == 1 && normStore.LoadAll()[0].Id == "stem-canonical";
            Check("会话文件名合法时 Id 归一为文件名，保存不另生副本也不产生重复会话",
                stemOk && noDuplicate);

            string factsPath = System.IO.Path.Combine(normPaths.DataRoot, "facts-norm.json");
            Directory.CreateDirectory(normPaths.DataRoot);
            File.WriteAllText(factsPath,
                "{\"schemaVersion\":1,\"facts\":[{\"key\":\"  city  \",\"value\":null},{\"key\":\"   \",\"value\":\"丢弃\"},null,{\"key\":\"lang\",\"value\":\"中文\"}]}");
            var factStore = new FactStore(factsPath, normLog);
            factStore.Load();
            var city = factStore.Get("city");
            Check("facts.json 载入时 Trim 键并补齐 null 值，空白键与 null 条目跳过",
                factStore.All.Count == 2 && city != null && city.Key == "city" && city.Value == string.Empty
                && factStore.Get("lang")?.Value == "中文"
                && factStore.Delete(" city "));
        }

        Section("7.4.10 手写 JSON 存储统一编码识别");
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var gbk = System.Text.Encoding.GetEncoding("gb18030");
            var encPaths = new PathService(null, System.IO.Path.Combine(root.Path, "enc7410-root"));
            Directory.CreateDirectory(encPaths.SessionsDir);
            var encLog = new LogService(System.IO.Path.Combine(encPaths.DataRoot, "enc7410.log"), System.IO.Path.Combine(encPaths.DataRoot, "enc7410.err"));
            var encStore = new SessionStore(encPaths, encLog);
            string gbkSessionPath = System.IO.Path.Combine(encPaths.SessionsDir, "gbk-session.json");
            File.WriteAllBytes(gbkSessionPath, gbk.GetBytes(
                "{\"id\":\"gbk-session\",\"schemaVersion\":1,\"messages\":[{\"id\":\"m1\",\"role\":\"user\",\"content\":\"中文消息\"}]}"));
            var gbkSession = encStore.LoadFile(gbkSessionPath);
            string gbkFactsPath = System.IO.Path.Combine(encPaths.DataRoot, "facts-gbk.json");
            File.WriteAllBytes(gbkFactsPath, gbk.GetBytes(
                "{\"schemaVersion\":1,\"facts\":[{\"key\":\"城市\",\"value\":\"大同\"}]}"));
            var gbkFacts = new FactStore(gbkFactsPath, encLog);
            gbkFacts.Load();
            Check("GBK 编码的会话与 facts.json 可按 gb18030 回退正确载入中文",
                gbkSession.Messages.Count == 1 && gbkSession.Messages[0].Content == "中文消息"
                && gbkFacts.Get("城市")?.Value == "大同");

            var utf16 = new System.Text.UnicodeEncoding(false, true);
            Directory.CreateDirectory(encPaths.DataRoot);
            File.WriteAllBytes(encPaths.SettingsPath, utf16.GetPreamble().Concat(utf16.GetBytes("{\"lastSessionId\":\"中文设置\"}")).ToArray());
            var encSettings = new SettingsService(encPaths, encLog);
            encSettings.Load();
            string utf16ConfigPath = System.IO.Path.Combine(encPaths.DataRoot, "router.config.json");
            File.WriteAllBytes(utf16ConfigPath, utf16.GetPreamble().Concat(utf16.GetBytes("{\"tui\":{\"editor\":\"记事本\"}}")).ToArray());
            var encConfig = new ConfigService(encLog);
            encConfig.Load(utf16ConfigPath);
            string gbkCasePath = System.IO.Path.Combine(encPaths.DataRoot, "cases-gbk.jsonl");
            File.WriteAllBytes(gbkCasePath, gbk.GetBytes("{\"id\":\"case-gbk\",\"title\":\"中文用例\",\"prompt\":\"你好\"}\n"));
            var gbkCases = DebugCaseFile.Load(gbkCasePath);
            Check("UTF-16 设置/配置文件与 GBK 调试用例均可正确载入中文",
                encSettings.Settings.LastSessionId == "中文设置"
                && encConfig.Config.Editor == "记事本"
                && gbkCases.Cases.Count == 1 && gbkCases.Cases[0].Title == "中文用例" && gbkCases.Cases[0].Prompt == "你好");
        }

        Section("7.4.11 向量块身份与会话消息号归一");
        {
            var r411Log = new LogService(System.IO.Path.Combine(root.Path, "r7411.log"), System.IO.Path.Combine(root.Path, "r7411.err"));
            var r411Paths = new PathService(null, System.IO.Path.Combine(root.Path, "fix7411-root"));
            Directory.CreateDirectory(r411Paths.SessionsDir);
            string dupPath = System.IO.Path.Combine(r411Paths.SessionsDir, "s-dup.json");
            File.WriteAllText(dupPath,
                "{\"id\":\"s-dup\",\"schemaVersion\":1,\"messages\":[" +
                "{\"messageId\":\"dup\",\"role\":\"user\",\"content\":\"a\"}," +
                "{\"messageId\":\"dup\",\"role\":\"assistant\",\"content\":\"b\"}," +
                "{\"messageId\":\"  \",\"role\":\"user\",\"content\":\"c\"}]}");
            var dupSession = new SessionStore(r411Paths, r411Log).LoadFile(dupPath);
            var dupIds = dupSession.Messages.Select(m => m.MessageId).ToList();
            Check("重复/空白 MessageId 载入归一：首条保留、其余重新发号且互不重复",
                dupIds.Count == 3 && dupIds[0] == "dup" && dupIds.Distinct(StringComparer.Ordinal).Count() == 3 && dupIds.All(x => !string.IsNullOrWhiteSpace(x)));

            var ragPaths411 = new PathService(null, System.IO.Path.Combine(root.Path, "rag7411-root"));
            Directory.CreateDirectory(ragPaths411.DataRoot);
            var ragCfg411 = new TuiProjectConfig();
            var ragRes411 = new EndpointResolver(ragCfg411);
            var ragStore411 = new VectorStore(System.IO.Path.Combine(ragPaths411.DataRoot, "rag-idx.bin"), System.IO.Path.Combine(ragPaths411.DataRoot, "rag-meta.sqlite"), r411Log);
            ragStore411.Load(2);
            var ragHandler411 = new FakeEmbeddingHandler();
            ragHandler411.Responder = body => Task.FromResult(BuildEmbedResponse(body));
            var ragSvc411 = new RagService(ragPaths411, r411Log, ragStore411, new EmbeddingClient(new HttpClient(ragHandler411), r411Log),
                ragRes411, new ModelCatalogService(ragPaths411, ragCfg411, r411Log, new HttpClient(), ragRes411),
                new RagState { Enabled = true, EmbeddingModel = "fake-embed", Dim = 2, ChunkSize = 64, Overlap = 0 }, ragCfg411);
            var ragConn411 = new ConnectionSettings();
            var ragSess411 = new Session { Id = "s-rag-7411" };
            var rm1 = new Message { MessageId = "rm1", Role = "user", Content = "完全相同的测试内容", CreatedAt = DateTimeOffset.Now };
            var rm2 = new Message { MessageId = "rm2", Role = "assistant", Content = "完全相同的测试内容", CreatedAt = DateTimeOffset.Now };
            ragSess411.Messages.AddRange(new[] { rm1, rm2 });
            int nDistinct = ragSvc411.IndexMessagesAsync(ragSess411, ragSess411.Messages, ragConn411, 0, CancellationToken.None).GetAwaiter().GetResult();
            var ragChunks = ragStore411.Snapshot();
            Check("同会话内容相同的两条消息各占独立向量块",
                nDistinct == 2 && ragChunks.Count == 2 && ragChunks.Any(c => c.MessageId == "rm1") && ragChunks.Any(c => c.MessageId == "rm2")
                && ragChunks.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == 2);

            ragStore411.AddRange(new[]
            {
                new DocumentChunk { Id = "stale-rm1", Source = "session", SourceId = ragSess411.Id, MessageId = "rm1", Text = "残留旧内容", Tokens = 2, Embedding = new[] { 1f, 0f } }
            });
            int nStale = ragSvc411.IndexMessageAsync(ragSess411, rm1, ragConn411, 0, CancellationToken.None).GetAwaiter().GetResult();
            var m1Chunks = ragStore411.Snapshot().Where(c => c.MessageId == "rm1").ToList();
            Check("索引已存在消息时清理同 MessageId 的旧残留块并保存",
                nStale == 0 && m1Chunks.Count == 1 && m1Chunks[0].Id != "stale-rm1" && m1Chunks[0].Text.Contains("完全相同")
                && ragStore411.Snapshot().Count == 2);

            rm2.Content = "全新的第二版内容用于替换";
            int nEdit = ragSvc411.IndexMessageAsync(ragSess411, rm2, ragConn411, 0, CancellationToken.None).GetAwaiter().GetResult();
            var m2Chunks = ragStore411.Snapshot().Where(c => c.MessageId == "rm2").ToList();
            Check("消息正文变化后整套替换旧向量块，不残留旧内容",
                nEdit >= 1 && m2Chunks.Count == 1 && m2Chunks.All(c => c.Text.Contains("全新")) && !m2Chunks.Any(c => c.Text.Contains("完全相同"))
                && ragStore411.Snapshot().Count == 2);

            ragSvc411.SyncDeleteMessages(ragSess411.Id, new[] { "rm1" });
            var afterDel = ragStore411.Snapshot();
            Check("删除一条消息不影响另一条同内容消息的向量块", afterDel.Count == 1 && afterDel[0].MessageId == "rm2");
        }

        Section("7.4.12 密钥命令不进入输入历史");
        {
            var histState412 = new AppState();
            histState412.PushHistory("/key sk-test-secret");
            histState412.PushHistory("/KEY   short");
            histState412.PushHistory("/key:another");
            histState412.PushHistory("/keyboard");
            histState412.PushHistory("hello");
            Check("PushHistory 丢弃 /key 类命令，保留普通命令与输入",
                histState412.History.Count == 2 && histState412.History[0] == "/keyboard" && histState412.History[1] == "hello");

            string histPath412 = System.IO.Path.Combine(root.Path, "history-7412.json");
            InputHistoryStore.Save(histPath412, new[] { "/key sk-old", "/KEY\tabc", "/key", "/key:sk-x", "normal", "/keyboard" }, null);
            var savedHist412 = InputHistoryStore.Load(histPath412, null);
            Check("保存输入历史时过滤所有 /key 类命令",
                savedHist412.Count == 2 && savedHist412[0] == "normal" && savedHist412[1] == "/keyboard");

            File.WriteAllText(histPath412, "[\"/key sk-legacy\",\"older\",\"/KEY x\",\"latest\"]", new System.Text.UTF8Encoding(false));
            var loadedHist412 = InputHistoryStore.Load(histPath412, null);
            Check("载入旧 input-history.json 时剔除遗留 /key 条目",
                loadedHist412.Count == 2 && loadedHist412[0] == "older" && loadedHist412[1] == "latest");
        }

        Console.WriteLine();
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>自检用：生成一个合法代理对序列（无孤立高/低代理项）。</summary>
    private static bool HasValidSurrogates(string text)
    {
        if (text == null) return true;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(text[i])) return false;
        }
        return true;
    }

    /// <summary>自检用假嵌入服务：按请求里的 input 数组回同样条数的 2 维向量。</summary>
    private static HttpResponseMessage BuildEmbedResponse(string requestBody, int dim = 2)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(requestBody);
        var inputs = doc.RootElement.GetProperty("input").EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList();
        var data = inputs.Select((_, i) => new
        {
            index = i,
            embedding = Enumerable.Range(0, dim).Select(d => d == 0 ? 1.0 : 0.0).ToArray()
        }).ToList();
        string json = System.Text.Json.JsonSerializer.Serialize(new { data });
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }

    private sealed class FakeEmbeddingHandler : System.Net.Http.HttpMessageHandler
    {
        public Func<string, Task<HttpResponseMessage>> Responder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return await Responder(body);
        }
    }

    private static string ParseName(string text)
    {
        var calls = Tools.ToolCallParser.Parse(text);
        return calls.Count == 0 ? "(none)" : calls[0].Name;
    }

    /// <summary>自检用：判断工具调用参数字符串是合法 JSON 对象且含指定键。</summary>
    private static bool JsonArgsOk(string json, string expectKey)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(expectKey, out _);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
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
