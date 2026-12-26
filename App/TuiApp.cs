using System.Collections.Concurrent;
using Crux.Api;
using Crux.Core;
using Crux.Input;
using Crux.Models;
using Crux.Services;
using Crux.Storage;
using Crux.Ui;
using Crux.Ui.Overlays;

namespace Crux.App;

/// <summary>
/// 主循环：单线程 UI 事件循环、按键分发、焦点管理、浮层栈、打字机回显。
/// 后台任务只通过事件队列回投 UI 线程，保证 State 与绘制只有一个读写方。
/// </summary>
public sealed class TuiApp : IUiHost, IConfirmBroker, IToolApprovalBroker
{
    private readonly TuiContext _ctx;
    private readonly Canvas _canvas;
    private readonly ConsoleRenderer _renderer = new();
    private readonly MainScreen _screen = new();
    private readonly OverlayHost _overlays = new();
    private readonly BlockingCollection<ConsoleKeyInfo> _keys = new();
    private readonly ConcurrentQueue<PendingConfirm> _confirms = new();
    private readonly ConcurrentQueue<PendingApproval> _approvals = new();
    private readonly Queue<string> _queued = new();
    private readonly ChatOrchestrator _orchestrator;
    private readonly int _uiThreadId;

    private Layout _layout;
    private Canvas _backdrop;
    private string _backdropKey;
    private bool _dirty = true;
    private bool _forceFull;
    private int _lastOverlayCount;
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    // 轮询线程读写、UI 线程读，显式 volatile 表达跨线程可见性。
    private volatile bool _polling;
    private volatile bool _firstPollDone;
    private volatile bool _running = true;
    private int _lastComposerRows = 1;
    private DateTimeOffset _nextAutoRefresh = DateTimeOffset.Now.AddSeconds(1);

    // 粘贴多行文本时终端会瞬间灌入大量按键，Enter 紧跟在字符后到达；
    // 用"字符突发 + 间隔极短"识别粘贴，避免把用户的换行当成发送。
    private long _lastKeyTick;
    private int _keyBurst;
    private double _lastKeyGapMs;
    private System.Threading.CancellationTokenSource _finishedJobCts;

    public TuiApp(TuiContext ctx)
    {
        _ctx = ctx;
        _uiThreadId = Environment.CurrentManagedThreadId;
        _canvas = new Canvas(ctx.Term.Width, ctx.Term.Height, ctx.Theme["AppBg"]);
        _orchestrator = new ChatOrchestrator(ctx);
        ctx.Ui = this;
        ctx.Confirm = this;
        ctx.ToolApproval = this;
        ctx.Toast = _ => _dirty = true;
        ctx.Repaint = () => _dirty = true;
        ctx.Exit = Exit;
    }

    public int ChatWidth => _layout?.ChatWidth ?? Math.Max(20, _ctx.Term.Width - 4);

    /// <summary>渲染一帧为纯文本（不含 ANSI），用于 -Dump 自检与文档截图。</summary>
    public string[] RenderSnapshot(int width, int height, bool withOverlay = false)
    {
        _ctx.Term.Width = width;
        _ctx.Term.Height = height;
        var canvas = new Canvas(width, height, _ctx.Theme["AppBg"]);
        var layout = Layout.Compute(width, height, _ctx.State.ShowSidebar, _ctx.State.ShowRightRail,
            _ctx.State.ComposerRows(width));
        _layout = layout;
        _screen.Render(canvas, _ctx, layout);
        if (withOverlay)
        {
            if (_overlays.Top?.DimBackdrop == true) canvas.Dim(0.55);
            _overlays.Draw(canvas, _ctx);
        }
        var mono = new Painter(ColorMode.Mono, _ctx.Theme);
        return canvas.Serialize(mono);
    }

    // ────────────────────────────────────────────────────────────────
    // 启动
    // ────────────────────────────────────────────────────────────────

    public void Run()
    {
        try
        {
            // 输入历史先于任何取键流程载入，保证向导/首屏阶段就已经能翻到上次会话的输入。
            LoadHistory();
            // 输入线程必须先于任何模态流程（ splash / 向导 ）启动，
            // 否则向导从 _keys 取键时无人投喂，界面会卡到超时。
            StartInputThread();

            if (!_ctx.Launch.NoSplash) ShowSplash();
            if (!_ctx.Launch.SkipSetup && !_ctx.SettingsService.Exists && !_ctx.Launch.ResetSetup)
                ShowWizard();
            else if (_ctx.Launch.ResetSetup)
                ShowWizard();

            Render();
            int failures = 0;
            while (_running && !_ctx.State.Quit)
            {
                try
                {
                    bool worked = false;
                    while (_keys.TryTake(out var key))
                    {
                        HandleKey(key);
                        worked = true;
                        if (!_running) break;
                    }
                    if (!_running) break;

                    DrainConfirms();
                    if (TickJob()) worked = true;
                    if (PollTick()) worked = true;
                    if (DateTimeOffset.Now >= _nextAutoRefresh)
                    {
                        // CPU/RAM、HH:mm、Toast 到期都需要在没有输入时也刷新一帧。
                        worked = true;
                        _nextAutoRefresh = DateTimeOffset.Now.AddSeconds(1);
                    }
                    if (SizeChanged())
                    {
                        worked = true;
                        _backdrop = null;
                        _forceFull = true;
                    }

                    if (worked || _dirty || _ctx.State.Generating || _ctx.State.ToastText != null)
                    {
                        Render();
                        _dirty = false;
                    }
                    failures = 0;
                }
                catch (Exception ex)
                {
                    // 单帧异常不能让整个界面退出：记日志、提示一次，连续失败到阈值才收摊。
                    failures++;
                    _ctx.Log.Error(ex, "主循环异常");
                    if (failures == 1) _ctx.ShowToast("界面异常，已记录日志：" + ex.Message, ToastKind.Error);
                    if (failures >= 20)
                    {
                        _ctx.Log.Error("主循环连续失败 20 次，退出");
                        break;
                    }
                    Thread.Sleep(120);
                }
                Thread.Sleep(_ctx.State.Generating ? 16 : 24);
            }
        }
        finally
        {
            Shutdown();
        }
    }

    private void Shutdown()
    {
        try
        {
            _running = false;
            try { _keys.CompleteAdding(); } catch { /* 已结束 */ }
            if (_ctx.State.Generating) _ctx.State.Job?.Cancel();
            _finishedJobCts?.Dispose();
            _finishedJobCts = null;
            PersistState();
            SaveHistory();
            _ctx.SessionSvc.Save();
            _ctx.SettingsService.Save();
            _ctx.Log.Info("退出");
        }
        catch
        {
            // 退出阶段任何异常都不应影响恢复终端
        }
        finally
        {
            Terminal.Restore(_ctx.Term);
        }
    }

    private void PersistState()
    {
        var s = _ctx.Settings;
        s.LastSessionId = _ctx.State.CurrentSessionId;
        s.SidebarGroup = _ctx.State.SidebarGroup;
        s.ThemeName = _ctx.State.ThemeName;
        s.ShowSidebar = _ctx.State.ShowSidebar;
        s.ShowRightRail = _ctx.State.ShowRightRail;
        s.Typewriter = _ctx.State.Typewriter;
        s.SilentToolExec = _ctx.State.SilentToolExec;
        s.ShowResponseTime = _ctx.State.ShowResponseTime;
        s.ToolHintOnSession = _ctx.State.ToolHintOnSession;
        s.TypewriterCps = _ctx.State.TypewriterCps;
        s.SmallThinkThresholdB = _ctx.State.SmallThinkThresholdB;
        s.AutoEnabled = _ctx.Auto.Enabled;
        s.Auto = _ctx.Auto.Preferences;
        s.Rag = _ctx.Rag.State;
        s.Ground = _ctx.Ground.State;
    }

    private void LoadHistory()
    {
        var s = _ctx.State;
        if (s.History.Count > 0) return;
        foreach (var item in InputHistoryStore.Load(_ctx.Paths.InputHistoryPath, ex => _ctx.Log.Error(ex, "输入历史读取失败")))
            s.History.Add(item);
        s.HistoryIndex = s.History.Count;
    }

    private void SaveHistory()
    {
        InputHistoryStore.Save(_ctx.Paths.InputHistoryPath, _ctx.State.History, ex => _ctx.Log.Error(ex, "输入历史写入失败"));
    }

    private void ShowSplash()
    {
        var t = _ctx.Theme;
        var splash = new Canvas(_ctx.Term.Width, _ctx.Term.Height, t["AppBg"]);
        int w = Math.Min(56, Math.Max(40, _ctx.Term.Width - 8));
        int h = 9;
        var rect = PanelPainter.Centered(_ctx.Term.Width, _ctx.Term.Height, w, h);
        UiKit.SoftCard(splash, _ctx, rect, t["PanelBg"], t["Border"]);

        string brand = $"{_ctx.Glyphs.Brand}  天 枢  {_ctx.Glyphs.Brand}";
        int brandLeft = rect.Left + Math.Max(1, (rect.Width - TextWidth.Of(brand)) / 2);
        splash.Text(rect.Top + 1, brandLeft, brand, t["Accent"], t["PanelBg"], true);

        string sub = "终端智能工作台  ·  CRUX CONSOLE";
        int subLeft = rect.Left + Math.Max(1, (rect.Width - TextWidth.Of(sub)) / 2);
        splash.Text(rect.Top + 2, subLeft, sub, t["TextDim"], t["PanelBg"]);

        UiKit.GradientRule(splash, rect.Top + 4, rect.Left + 6, Math.Max(1, rect.Width - 12), t["PanelBg"], t["AccentDeep"], t["BorderSoft"]);

        string ready = _ctx.DebugActive ? "内部调试模式 · " + _ctx.Debug.OperatorLabel : "正在准备会话、模型与索引…";
        int readyLeft = rect.Left + Math.Max(1, (rect.Width - TextWidth.Of(ready)) / 2);
        splash.Text(rect.Top + 5, readyLeft, TextWidth.Trim(ready, rect.Width - 2),
            _ctx.DebugActive ? t["Error"] : t["Muted"], t["PanelBg"], _ctx.DebugActive);

        if (_ctx.DebugActive)
        {
            string info = "授权 " + Path.GetFileName(_ctx.Debug.SourcePath) + "  ·  用例 " + _ctx.Debug.CaseCount + " 条";
            int infoLeft = rect.Left + Math.Max(1, (rect.Width - TextWidth.Of(info)) / 2);
            splash.Text(rect.Top + 6, infoLeft, TextWidth.Trim(info, rect.Width - 2), t["Faint"], t["PanelBg"]);
        }

        string build = StaticContent.BuildId + "  ·  真彩终端";
        int buildLeft = rect.Left + Math.Max(1, (rect.Width - TextWidth.Of(build)) / 2);
        splash.Text(rect.Top + 7, buildLeft, build, t["Faint"], t["PanelBg"]);
        _renderer.Flush(splash, _ctx.Painter, force: true);

        var until = DateTimeOffset.Now.AddMilliseconds(900);
        while (DateTimeOffset.Now < until)
        {
            // 与向导一致，从输入队列取键（输入线程已启动），不直接读控制台，避免双读者竞争。
            if (_keys.TryTake(out _, 60)) break;
        }
    }

    private void ShowWizard()
    {
        bool completed = false;
        string themeBefore = _ctx.State.ThemeName;
        var wizard = new FirstRunWizard(ok => completed = ok);
        _overlays.Open(wizard, _ctx);
        var until = DateTimeOffset.Now.AddMinutes(10);
        while (_overlays.HasOverlay && _running && DateTimeOffset.Now < until)
        {
            Render();
            if (_keys.TryTake(out var key, 60))
            {
                if (_overlays.Dispatch(key, _ctx, out bool exit))
                {
                    _dirty = true;
                    _backdrop = null;
                    // 走统一收尾而不是直接 return：Ctrl+Q 退出不保存，要先把实时预览过的主题撤回去。
                    if (exit) { _running = false; break; }
                }
                _dirty = true;
            }
        }
        _overlays.CloseAll();
        _backdrop = null;
        if (!completed)
        {
            // 方向键会实时预览主题；没按 Enter 完成就撤掉预览，避免“退出不保存”却把主题写进 settings.json。
            _ctx.Ui.SetTheme(themeBefore);
            _ctx.Log.Info("首次运行向导未完成，使用默认设置");
            PersistState();
        }
    }

    private void StartInputThread()
    {
        var thread = new Thread(() =>
        {
            while (_running)
            {
                try
                {
                    var key = Console.ReadKey(true);
                    // 控制台鼠标/窗口事件在部分宿主里会以 NoName 进入队列；直接丢弃，
                    // 避免滚轮被当成连续 Up/Down 把聊天区无限滚动。
                    if (key.Key == ConsoleKey.NoName) continue;
                    _keys.Add(key);
                }
                catch
                {
                    break;
                }
            }
        })
        { IsBackground = true, Name = "crux-input" };
        thread.Start();
    }

    // ────────────────────────────────────────────────────────────────
    // 按键分发
    // ────────────────────────────────────────────────────────────────

    /// <summary>宿主接口：投递一次按键（供自动化测试与外部驱动复用同一按键矩阵）。</summary>
    public void DispatchKey(ConsoleKeyInfo key) => HandleKey(key);

    /// <summary>宿主接口：执行一次完整渲染（含终端尺寸探测与降级）。</summary>
    public void RenderOnce() => Render();

    /// <summary>当前是否有模态浮层处于打开状态。</summary>
    public bool HasOverlay => _overlays.Count > 0;

    private void HandleKey(ConsoleKeyInfo key)
    {
        _dirty = true;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastKeyGapMs = _lastKeyTick == 0
            ? double.MaxValue
            : (now - _lastKeyTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _lastKeyTick = now;
        char typed = key.KeyChar;
        if (typed != '\0' && !char.IsControl(typed))
            _keyBurst = _lastKeyGapMs <= 40 ? _keyBurst + 1 : 1;

        if (_overlays.HasOverlay)
        {
            if (_overlays.Dispatch(key, _ctx, out bool exitApp))
            {
                _backdrop = null;
                if (exitApp) Exit();
            }
            return;
        }

        var s = _ctx.State;
        bool ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        bool alt = (key.Modifiers & ConsoleModifiers.Alt) != 0;

        if (ctrl && key.Key == ConsoleKey.Q) { Exit(); return; }
        if (ctrl && key.Key == ConsoleKey.K) { Open(new CommandPaletteOverlay()); return; }
        if (ctrl && key.Key == ConsoleKey.E) { Open(new SettingsOverlay()); return; }
        if (ctrl && key.Key == ConsoleKey.G) { Open(new ConnectionOverlay()); return; }
        if (ctrl && key.Key == ConsoleKey.N) { NewSession(); return; }
        if (ctrl && key.Key == ConsoleKey.R) { Open(new HistorySearchOverlay(text => s.SetInput(text))); return; }
        if (ctrl && key.Key == ConsoleKey.Z)
        {
            if (s.Generating) Interrupt();
            else Regenerate();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.B)
        {
            s.Focus = s.Focus == "sidebar" ? "input" : "sidebar";
            if (s.Focus == "sidebar" && !s.ShowSidebar)
            {
                s.ShowSidebar = true;
                _ctx.Settings.ShowSidebar = true;
            }
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C)
        {
            if (s.Generating) Interrupt();
            return;
        }
        if (key.Key == ConsoleKey.F1) { Open(new ReaderOverlay("快捷键帮助", StaticContent.Help(_ctx.Debug))); return; }
        if (key.Key == ConsoleKey.F2) { OpenExternalEditor(); return; }

        if (key.Key == ConsoleKey.Tab)
        {
            s.Focus = s.Focus == "sidebar" ? "input" : "sidebar";
            return;
        }

        if (s.Focus == "sidebar")
        {
            HandleSidebarKey(key);
            return;
        }

        // 回看
        int page = Math.Max(1, (_layout?.BodyH ?? 10) - 2);
        if (key.Key == ConsoleKey.PageUp) { s.ScrollOffset += page; return; }
        if (key.Key == ConsoleKey.PageDown) { s.ScrollOffset = Math.Max(0, s.ScrollOffset - page); return; }
        if (ctrl && key.Key == ConsoleKey.UpArrow) { s.ScrollOffset += 1; return; }
        if (ctrl && key.Key == ConsoleKey.DownArrow) { s.ScrollOffset = Math.Max(0, s.ScrollOffset - 1); return; }
        if (ctrl && key.Key == ConsoleKey.Home) { s.ScrollOffset = 9999; ClampScroll(); return; }
        if (ctrl && key.Key == ConsoleKey.End) { s.ScrollOffset = 0; return; }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (alt)
                {
                    s.InsertText("\n");
                    return;
                }
                // 粘贴多行文本：字符刚灌完就来的 Enter 属于原文换行，插入而不是发送。
                if (!s.Generating && _lastKeyGapMs <= 8 && _keyBurst >= 3)
                {
                    s.InsertText("\n");
                    _keyBurst = 0;
                    return;
                }
                if (s.Generating)
                {
                    if (s.Input.Length > 0) QueueSend(s.InputText);
                    return;
                }
                Submit();
                return;
            case ConsoleKey.Escape:
                if (s.Generating) { Interrupt(); return; }
                if (s.ScrollOffset > 0) { s.ScrollOffset = 0; return; }
                s.ClearInput();
                return;
            case ConsoleKey.Backspace:
                s.Backspace();
                return;
            case ConsoleKey.Delete:
                s.DeleteForward();
                return;
            case ConsoleKey.LeftArrow:
                s.MoveCursor(-1);
                return;
            case ConsoleKey.RightArrow:
                s.MoveCursor(1);
                return;
            case ConsoleKey.Home:
                s.Cursor = 0;
                return;
            case ConsoleKey.End:
                s.Cursor = s.Input.Length;
                return;
            case ConsoleKey.UpArrow:
                // ↑ 优先浏览历史（已输入草稿时也能直接唤回最后一条）；无历史才滚动聊天区。
                if (!s.HistoryPrevious()) s.ScrollOffset += 1;
                return;
            case ConsoleKey.DownArrow:
                if (!s.HistoryNext()) s.ScrollOffset = Math.Max(0, s.ScrollOffset - 1);
                return;
        }

        char ch = key.KeyChar;
        if (ch == '\0' || char.IsControl(ch)) return;

        if (ch == '/' && s.Input.Length == 0)
        {
            Open(new CommandPaletteOverlay(CommandPaletteOverlay.Mode.Commands));
            return;
        }
        s.InsertText(ch.ToString());
    }

    private void HandleSidebarKey(ConsoleKeyInfo key)
    {
        var s = _ctx.State;
        var sessions = _ctx.SessionSvc.Ordered();
        var models = ModelCatalogService.ChatEntries(_ctx.Models.Entries);
        int count = s.SidebarGroup == "sessions" ? sessions.Count : models.Count;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                s.SidebarCursor = Math.Max(0, s.SidebarCursor - 1);
                return;
            case ConsoleKey.DownArrow:
                s.SidebarCursor = Math.Min(Math.Max(0, count - 1), s.SidebarCursor + 1);
                return;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
                s.SidebarGroup = s.SidebarGroup == "sessions" ? "models" : "sessions";
                s.SidebarCursor = 0;
                return;
            case ConsoleKey.Enter:
                if (s.SidebarGroup == "sessions" && s.SidebarCursor < sessions.Count)
                    SwitchSession(sessions[s.SidebarCursor]);
                else if (s.SidebarGroup == "models" && s.SidebarCursor < models.Count && !s.Generating)
                {
                    var m = models[s.SidebarCursor];
                    if (s.Current != null)
                    {
                        // 侧栏选模型只改当前会话与本次请求，不顺手锁定 Auto 路由：
                        // 锁定后 Auto 再也选不到别的模型，属于早期版本的隐性副作用。
                        s.Current.ModelId = m.Id;
                        _ctx.SessionSvc.Save(s.Current);
                        _ctx.ShowToast($"模型：{m.Id}", ToastKind.Ok);
                    }
                }
                return;
            case ConsoleKey.Escape:
                s.Focus = "input";
                return;
        }
    }

    private void Submit()
    {
        var s = _ctx.State;
        string text = s.InputText.Trim();
        if (text.Length == 0 && s.PendingAttachment == null) return;
        // 任何以 / 开头的输入都是命令，绝不作为聊天内容发给模型。
        // TryExecute 对未知命令会给出提示并返回 false，这里不能因此回落到发送管线。
        if (text.StartsWith("/"))
        {
            SlashCommands.TryExecute(text, _ctx);
            s.PushHistory(text);
            s.ClearInput();
            return;
        }
        StartGeneration(text);
    }

    private void QueueSend(string text)
    {
        // 命令不能在生成结束后当聊天内容补发；明确拒绝并提示。
        if (text.TrimStart().StartsWith("/"))
        {
            _ctx.ShowToast("生成中暂不支持命令，请稍后再试", ToastKind.Warn);
            return;
        }
        _queued.Enqueue(text);
        _ctx.ShowToast("已排队，当前生成结束后发送", ToastKind.Info);
        _ctx.State.ClearInput();
        _ctx.State.PushHistory(text);
    }

    // ────────────────────────────────────────────────────────────────
    // 生成
    // ────────────────────────────────────────────────────────────────

    public void StartGeneration(string text)
    {
        if (_ctx.State.Generating)
        {
            QueueSend(text);
            return;
        }
        BeginGeneration(text, appendUser: true);
    }

    public void Regenerate()
    {
        // 生成中调用 /retry 或点重试：早期没有护栏，会在同一会话里叠出第二个生成任务、重复扣历史。
        if (_ctx.State.Generating)
        {
            _ctx.ShowToast("当前正在生成，请先等待完成或按 Esc 中断", ToastKind.Warn);
            return;
        }
        var session = _ctx.State.Current;
        if (session == null) return;
        var lastUser = _ctx.SessionSvc.PrepareRetry(session);
        if (lastUser == null)
        {
            _ctx.ShowToast("没有可重新生成的内容", ToastKind.Warn);
            return;
        }
        BeginGeneration(lastUser.Content, appendUser: false);
    }

    private void BeginGeneration(string text, bool appendUser)
    {
        var s = _ctx.State;
        var session = s.Current;
        if (session == null) return;

        // 上一个任务此时已结束（Generating=false 才会走到这里），可以安全释放它的取消源。
        _finishedJobCts?.Dispose();
        _finishedJobCts = null;

        var attachment = s.PendingAttachment;
        string userText = text ?? string.Empty;
        if (attachment != null) userText = attachment.ToPromptBlock() + userText;
        s.PendingAttachment = null;

        Message userMessage;
        if (appendUser)
        {
            userMessage = _ctx.SessionSvc.Append(session, "user", userText);
            _ctx.State.PushHistory(text);
            _ctx.State.ClearInput();
        }
        else
        {
            userMessage = session.Messages.LastOrDefault(m => m.Role == "user");
        }

        var draft = new Message
        {
            MessageId = Ids.MessageId(DateTimeOffset.Now),
            Role = "assistant",
            Content = string.Empty,
            CreatedAt = DateTimeOffset.Now
        };
        session.Messages.Add(draft);

        var job = new GenerationJob { UserMessage = userMessage, Draft = draft, SessionId = session.Id };
        s.Job = job;
        s.Generating = true;
        s.ScrollOffset = 0;
        s.StreamStart = DateTimeOffset.Now;
        s.StreamChars = 0;
        _ctx.NewRequestId();

        _ = Task.Run(() => _orchestrator.RunAsync(job));
    }

    public void Interrupt()
    {
        _ctx.State.Job?.Cancel();
        _ctx.ShowToast("正在中断…", ToastKind.Warn);
    }

    /// <summary>消费后台事件并推进打字机；返回 true 表示需要重绘。</summary>
    private bool TickJob()
    {
        var s = _ctx.State;
        // 生成中推进标题栏 spinner（10 帧一循环，约每 90ms 一格）。
        if (s.Generating) s.SpinnerIdx = (s.SpinnerIdx + 1) % 10;
        var job = s.Job;
        if (job == null) return false;
        bool dirty = false;

        while (job.Events.TryDequeue(out var ev))
        {
            dirty = true;
            switch (ev)
            {
                case JobStatus st:
                    // 状态回执走 Toast，不写进聊天流：聊天区只留用户消息、工具调用与最终回答。
                    _ctx.ShowToast(st.Text, ToastKind.Info);
                    break;
                case JobAppendMessage am:
                    // 写入发起任务的会话，而非可能已切换的当前会话。
                    var target = s.Sessions.FirstOrDefault(x => x.Id == job.SessionId) ?? s.Current;
                    if (target != null)
                    {
                        // 工具轮的中间消息必须排在草稿（最终回答）之前，否则历史语义错乱：
                        // 先 user → [assistant+tool_calls] → tool → 最终 assistant 答案。
                        int draftIndex = job.Draft != null ? target.Messages.IndexOf(job.Draft) : -1;
                        if (draftIndex >= 0) target.Messages.Insert(draftIndex, am.Message);
                        else target.Messages.Add(am.Message);
                        _ctx.Db.UpsertMessage(target.Id, am.Message);
                    }
                    break;
                case JobToolResult tr:
                    if (!tr.Ok) _ctx.Log.Warn($"工具 {tr.Name} 失败：{TextWidth.Limit(tr.Text, 120)}");
                    break;
                case JobToast jt:
                    _ctx.ShowToast(jt.Text, jt.Kind);
                    break;
                case JobError err:
                    _ctx.SystemMessage(err.Error.Block(), save: false);
                    _ctx.ShowToast(err.Error.OneLine(), ToastKind.Error);
                    break;
                case JobCompleted done:
                    s.LastReplyTokens = done.ReplyTokens;
                    s.LastTtftMs = done.TtftMs;
                    break;
                case JobFinal final:
                    FinalizeJob(final);
                    dirty = true;
                    break;
            }
        }

        job = s.Job;
        if (job == null) return dirty;
        if (!s.Typewriter) job.Revealed = job.Length;
        else
        {
            int step = Math.Max(1, s.TypewriterCps / 45);
            job.Revealed = Math.Min(job.Length, job.Revealed + step);
        }
        if (job.Draft != null)
        {
            string text = job.Text;
            // 打字机逐字揭示时若切点落在代理对中间，多揭示一个低代理项，避免画面闪出半个 emoji。
            int take = TextWidth.SafePrefixLength(text, Math.Clamp(job.Revealed, 0, text.Length));
            job.Draft.Content = text.Substring(0, take);
            job.Draft.Reasoning = job.Reasoning;
            s.StreamChars = take;
        }
        return dirty || s.Generating;
    }

    private void FinalizeJob(JobFinal final)
    {
        var s = _ctx.State;
        var job = s.Job;
        var session = job != null ? s.Sessions.FirstOrDefault(x => x.Id == job.SessionId) : s.Current;
        if (job?.Draft != null && session != null)
        {
            var draft = job.Draft;
            draft.Content = string.IsNullOrWhiteSpace(final.Text) ? (final.Error ? "（请求失败）" : "（未收到内容）") : final.Text;
            draft.Reasoning = final.Reasoning ?? string.Empty;
            draft.Interrupted = final.Interrupted;
            draft.Error = final.Error;
            draft.GroundWarning = final.GroundWarning;
            draft.RouteDecisionId = final.RouteDecisionId;
            draft.ResponseMs = (int)(DateTimeOffset.Now - job.StartedAt).TotalMilliseconds;
            draft.TtftMs = job.FirstTokenAt.HasValue ? (int)(job.FirstTokenAt.Value - job.StartedAt).TotalMilliseconds : 0;
            _ctx.Db.UpsertMessage(session.Id, draft);
            _ctx.SessionSvc.Save(session);

            if (_ctx.Rag.State.Enabled && job.UserMessage != null)
            {
                var user = job.UserMessage;
                var assistant = draft;
                // 在 UI 线程拍下连接与写入代际：后台任务排队期间若用户清空/撤销会话，
                // 代际已推进，任务开始后不会把刚删掉的两条消息重新索引回来。
                var ragConn = session.Connection?.Clone() ?? new ConnectionSettings();
                int ragPort = _ctx.Launch.Port;
                var ragEpoch = _ctx.Rag.CaptureEpoch(session.Id);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // 一次批量索引 + 单次落盘，避免两条消息各自全量重写向量库。
                        int added = await _ctx.Rag.IndexMessagesAsync(session, new[] { user, assistant }, ragConn, ragPort, CancellationToken.None, ragEpoch);
                        if (added > 0) Post(() => _dirty = true);
                    }
                    catch (Exception ex)
                    {
                        _ctx.Log.Error(ex, "消息索引失败");
                    }
                });
            }
        }

        if (job != null) _finishedJobCts = job.Cts;
        s.Generating = false;
        s.Job = null;
        s.StreamStart = null;
        // 上下文接近上限时提示一次（每个会话只提醒一次），把用户引向 /compact。
        if (session != null && s.ContextLimit > 0 && !s.ContextWarned && s.ContextUsed >= s.ContextLimit * 0.85)
        {
            s.ContextWarned = true;
            _ctx.ShowToast($"上下文已用 {s.ContextUsed * 100 / s.ContextLimit}%，可用 /compact 压缩旧历史", ToastKind.Warn);
        }
        Render();

        if (_queued.Count > 0)
        {
            string next = _queued.Dequeue();
            BeginGeneration(next, appendUser: true);
        }
    }

    // ────────────────────────────────────────────────────────────────
    // 连接轮询
    // ────────────────────────────────────────────────────────────────

    private bool PollTick()
    {
        if (_polling || DateTimeOffset.Now < _nextPoll) return false;
        _nextPoll = DateTimeOffset.Now.AddSeconds(12);
        _polling = true;
        var conn = _ctx.Connection;
        int launchPort = _ctx.Launch.Port;
        // 端点与密钥在 UI 线程先取成快照：后台线程读会话里可变的 ConnectionSettings 会与界面改配置竞争。
        string apiRoot = _ctx.ApiRoot(conn);
        string apiKey = _ctx.ApiKey(conn);
        bool force = !_firstPollDone;
        _ = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                bool online = await _ctx.Chat.HttpProbeAsync(apiRoot, apiKey, cts.Token).ConfigureAwait(false);
                sw.Stop();
                Post(() =>
                {
                    _ctx.State.Online = online;
                    _ctx.State.LatencyMs = (int)sw.ElapsedMilliseconds;
                });
                if (force)
                {
                    await _ctx.Models.RefreshAsync(conn, launchPort, true, _ctx.Settings, CancellationToken.None).ConfigureAwait(false);
                    // 只有端点真在线且清单拉取成功才把首次刷新标记为完成：
                    // 早期无条件置 true，开机时端点没起，模型清单就再也不刷新了（要手动 /models）。
                    if (online && _ctx.Models.LastError == null) _firstPollDone = true;
                    Post(() => { _ctx.SettingsService.Save(); _dirty = true; });
                }
            }
            catch
            {
                Post(() => _ctx.State.Online = false);
            }
            finally
            {
                _polling = false;
            }
        });
        return false;
    }

    // ────────────────────────────────────────────────────────────────
    // 渲染
    // ────────────────────────────────────────────────────────────────

    private bool SizeChanged()
    {
        try
        {
            int w = Console.WindowWidth;
            int h = Console.WindowHeight;
            return w != _canvas.W || h != _canvas.H;
        }
        catch
        {
            return false;
        }
    }

    private void Render()
    {
        var s = _ctx.State;
        int w, h;
        try
        {
            w = Console.WindowWidth;
            h = Console.WindowHeight;
        }
        catch
        {
            w = _canvas.W;
            h = _canvas.H;
        }
        if (w < 20) w = 80;
        if (h < 8) h = 24;
        _ctx.Term.Width = w;
        _ctx.Term.Height = h;

        if (w != _canvas.W || h != _canvas.H)
        {
            _canvas.Resize(w, h, _ctx.Theme["AppBg"]);
            _renderer.Invalidate();
            _backdrop = null;
            _forceFull = true;
        }

        ClampScroll();
        int composerRows = s.ComposerRows(w);
        if (composerRows != _lastComposerRows)
        {
            _lastComposerRows = composerRows;
            _backdrop = null;
        }

        _layout = Layout.Compute(w, h, s.ShowSidebar, s.ShowRightRail, composerRows);

        bool hasOverlay = _overlays.HasOverlay;
        if (_overlays.Count != _lastOverlayCount)
        {
            _lastOverlayCount = _overlays.Count;
            _backdrop = null;
            _forceFull = true;
        }

        if (!hasOverlay)
        {
            _screen.Render(_canvas, _ctx, _layout);
            _backdrop = _canvas.Clone(_ctx.Theme["AppBg"]);
            _backdropKey = BackdropKey();
        }
        else
        {
            string key = BackdropKey();
            if (_backdrop == null || _backdropKey != key)
            {
                _screen.Render(_canvas, _ctx, _layout);
                _backdrop = _canvas.Clone(_ctx.Theme["AppBg"]);
                _backdropKey = key;
            }
            else
            {
                _canvas.CopyFrom(_backdrop);
            }
            // 模态压暗：浮层声明 DimBackdrop 时把底图整块降亮，让当前浮层成为唯一视觉焦点。
            if (_overlays.Top?.DimBackdrop == true) _canvas.Dim(0.55);
            _overlays.Draw(_canvas, _ctx);
        }

        _renderer.Flush(_canvas, _ctx.Painter, _forceFull);
        _forceFull = false;
    }

    private string BackdropKey() =>
        $"{_canvas.W}x{_canvas.H}|{_ctx.Theme.Key}|{_ctx.State.CurrentSessionId}|{_ctx.State.Current?.Messages.Count}|" +
        $"{_ctx.State.Current?.Messages.LastOrDefault()?.Content?.Length}|{_ctx.State.ScrollOffset}|{_ctx.State.ShowSidebar}|" +
        $"{_ctx.State.ShowRightRail}|{_ctx.State.Focus}|{_ctx.State.SidebarGroup}|{_ctx.State.SidebarCursor}|{_ctx.State.Generating}";

    private void ClampScroll()
    {
        var s = _ctx.State;
        int visible = _layout?.BodyH ?? 10;
        int total = _screen.Chat.TotalLines;
        int max = Math.Max(0, total - visible);
        if (s.ScrollOffset > max) s.ScrollOffset = max;
        if (s.ScrollOffset < 0) s.ScrollOffset = 0;
    }

    // ────────────────────────────────────────────────────────────────
    // IUiHost
    // ────────────────────────────────────────────────────────────────

    public void Open(Overlay overlay)
    {
        if (overlay == null) return;
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            Post(() => Open(overlay));
            return;
        }
        _overlays.Open(overlay, _ctx);
        _backdrop = null;
        _dirty = true;
    }

    public void CloseTop() => _overlays.CloseTop();

    public void CloseAll() => _overlays.CloseAll();

    public void Exit()
    {
        _running = false;
        _ctx.State.Quit = true;
    }

    public void Repaint() => _dirty = true;

    public void NewSession(string name = null)
    {
        if (_ctx.State.Generating)
        {
            _ctx.ShowToast("生成中不能新建会话，请先等待或中断", ToastKind.Warn);
            return;
        }
        _ctx.SessionSvc.Create(name);
        _ctx.ShowToast($"已新建：{_ctx.State.Current?.DisplayName}", ToastKind.Ok);
    }

    public void SwitchSession(Session session)
    {
        if (session == null) return;
        if (_ctx.State.Generating)
        {
            _ctx.ShowToast("生成中不能切换会话，请先等待或中断", ToastKind.Warn);
            return;
        }
        _ctx.SessionSvc.SwitchTo(session);
        _ctx.ShowToast($"已切换：{session.DisplayName}", ToastKind.Info);
    }

    public void SetTheme(string key)
    {
        var theme = ThemeCatalog.Resolve(key);
        _ctx.Theme = theme;
        _ctx.Painter.SetTheme(theme);
        _ctx.State.ThemeName = theme.Key;
        _renderer.Invalidate();
        _backdrop = null;
        _forceFull = true;
        _dirty = true;
    }

    public void RefreshModels(bool force)
    {
        var conn = _ctx.Connection;
        _ = Task.Run(async () =>
        {
            int count = await _ctx.Models.RefreshAsync(conn, _ctx.Launch.Port, force, _ctx.Settings, CancellationToken.None)
                .ConfigureAwait(false);
            Post(() =>
            {
                _ctx.SettingsService.Save();
                _ctx.ShowToast($"模型清单：{count} 个", ToastKind.Info);
                _dirty = true;
            });
        });
    }

    public void TestConnection() => Open(new ConnectionTestOverlay());

    public void ScrollToBottom()
    {
        _ctx.State.ScrollOffset = 0;
        _dirty = true;
    }

    public void ScrollToMessage(string messageId)
    {
        var session = _ctx.State.Current;
        if (session == null || _layout == null) return;
        int line = _screen.Chat.LineIndexForMessage(session, Math.Max(8, _layout.ChatWidth - 2), _ctx, messageId);
        int total = _screen.Chat.TotalLines;
        _ctx.State.ScrollOffset = Math.Max(0, total - line - _layout.BodyH / 2);
        _dirty = true;
    }

    public void ApplySessionSettings()
    {
        PersistState();
        _ctx.SettingsService.Save();
    }

    /// <summary>后台任务入口：统一异常处理与重绘，保证不把异常抛到主循环。</summary>
    public void RunDetached(Func<TuiContext, Task> work, string busyText)
    {
        if (!string.IsNullOrEmpty(busyText)) _ctx.ShowToast(busyText, ToastKind.Info);
        _ = Task.Run(async () =>
        {
            try
            {
                await work(_ctx).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _ctx.Log.Error(ex, "后台任务失败");
                Post(() => _ctx.ShowToast("操作失败：" + ex.Message, ToastKind.Error));
            }
            finally
            {
                Post(() => _dirty = true);
            }
        });
    }

    /// <summary>宿主接口：把回调排到 UI 线程。已在 UI 线程时直接执行，保证调用顺序。</summary>
    public void Post(Action action)
    {
        if (action == null) return;
        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            action();
            return;
        }
        _pendingUi.Enqueue(action);
    }

    private readonly ConcurrentQueue<Action> _pendingUi = new();

    private void DrainPendingUi()
    {
        while (_pendingUi.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { _ctx.Log.Error(ex, "UI 回调失败"); }
        }
    }

    // ────────────────────────────────────────────────────────────────
    // 确认桥
    // ────────────────────────────────────────────────────────────────

    private sealed class PendingConfirm
    {
        public string Title;
        public IReadOnlyList<string> Lines;
        public bool Danger;
        public TaskCompletionSource<bool> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task<bool> AskAsync(string title, IReadOnlyList<string> lines, bool danger, CancellationToken ct)
    {
        var pending = new PendingConfirm { Title = title, Lines = lines, Danger = danger };
        _confirms.Enqueue(pending);
        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                if (!pending.Tcs.Task.IsCompleted) pending.Tcs.TrySetResult(false);
            });
        }
        return pending.Tcs.Task;
    }

    private sealed class PendingApproval
    {
        public Tools.ToolApprovalRequest Request;
        public TaskCompletionSource<Tools.ToolDecision> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// 工具许可：后台线程入队，UI 线程弹审批浮层。取消时按「拒绝」收敛，绝不放行。
    /// </summary>
    public Task<Tools.ToolDecision> AskToolAsync(Tools.ToolApprovalRequest request, CancellationToken ct)
    {
        // 在 UI 线程上同步等待自己弹框会死锁：队列只能由主循环推进，主循环此刻正阻塞在这里。
        // 正常调用都来自生成任务的后台线程；真在 UI 线程发起就按拒绝处理并给出提示。
        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            _ctx.ShowToast("工具许可需由后台线程发起，已拒绝", ToastKind.Warn);
            return Task.FromResult(Tools.ToolDecision.Deny);
        }
        var pending = new PendingApproval { Request = request };
        _approvals.Enqueue(pending);
        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                if (!pending.Tcs.Task.IsCompleted) pending.Tcs.TrySetResult(Tools.ToolDecision.Deny);
            });
        }
        return pending.Tcs.Task;
    }

    /// <summary>推进许可队列：已有浮层时先排队，等用户处理完手头浮层再弹，避免叠出两层模态。</summary>
    private void DrainApprovals()
    {
        if (!_approvals.TryPeek(out var pending)) return;
        if (pending.Tcs.Task.IsCompleted)
        {
            _approvals.TryDequeue(out _);
            return;
        }
        if (_overlays.HasOverlay) return;
        _approvals.TryDequeue(out _);
        Open(new ToolApprovalOverlay(pending.Request, decision => pending.Tcs.TrySetResult(decision)));
    }

    /// <summary>宿主接口：推进事件泵（确认队列 + 生成事件 + 打字机），不接管按键循环。</summary>
    public void PumpEvents(int rounds = 60, int delayMs = 10)
    {
        for (int i = 0; i < rounds; i++)
        {
            DrainConfirms();
            TickJob();
            System.Threading.Thread.Sleep(delayMs);
            if (_ctx.State.Job == null && i > 1) break;
        }
    }

    private void DrainConfirms()
    {
        DrainPendingUi();
        DrainApprovals();
        if (!_confirms.TryPeek(out var pending)) return;
        // 已取消或已由调用方超时收敛的请求不要弹框，直接丢弃，避免弹出「确认了也没人接」的浮层。
        if (pending.Tcs.Task.IsCompleted)
        {
            _confirms.TryDequeue(out _);
            return;
        }
        if (_overlays.HasOverlay) return;
        _confirms.TryDequeue(out _);
        Open(new ConfirmOverlay(pending.Title, pending.Lines, pending.Danger, ok => pending.Tcs.TrySetResult(ok)));
    }

    /// <summary>
    /// 读取外部编辑器回填的文本：自动识别 UTF-8/GBK/UTF-16/UTF-32（老版记事本“ANSI”即 GBK），
    /// 并把 Windows 编辑器常见的 CRLF/CR 统一成内部使用的 LF；二进制内容拒绝回填。
    /// </summary>
    internal static bool TryReadEditorText(string path, out string content, out string error)
    {
        content = string.Empty;
        error = null;
        try
        {
            if (!TextBytes.TryDecode(File.ReadAllBytes(path), out string raw, out _))
            {
                error = "文件包含二进制内容";
                return false;
            }
            content = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把配置里的编辑器命令拆成可执行文件与前置参数：支持 "code --wait" 以及带引号的路径
    /// "\"C:\Program Files\Editor\ed.exe\" --flag"。空串回落到 notepad.exe。
    /// </summary>
    public static (string FileName, List<string> Args) SplitEditorCommand(string editor)
    {
        var parts = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (char c in (editor ?? string.Empty).Trim())
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); }
            }
            else sb.Append(c);
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        if (parts.Count == 0) return ("notepad.exe", new List<string>());
        return (parts[0], parts.Skip(1).ToList());
    }

    /// <summary>
    /// 把外部编辑器内容回填到发起 F2 时的会话：原会话仍是当前会话就直接替换输入框；
    /// 编辑期间已切到别的会话则写入原会话草稿，绝不覆盖当前正在写的别处内容；原会话被删则拒绝。
    /// </summary>
    internal static (bool Ok, string Message) ApplyEditorBackfill(AppState state, string sessionId, string content)
    {
        if (state == null) return (false, "外部编辑回填失败：会话状态不可用");
        string text = content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            state.SetInput(text);
            return (true, "已从外部编辑器回填");
        }
        var target = state.Sessions?.FirstOrDefault(s => s != null
            && string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return (false, "原会话已删除，外部编辑内容未回填");
        if (ReferenceEquals(state.Current, target))
        {
            state.SetInput(text);
            return (true, "已从外部编辑器回填");
        }
        state.DraftInputs[target.Id] = text;
        state.DraftCursors[target.Id] = text.Length;
        return (true, $"原会话「{target.DisplayName}」已切换，内容已存入该会话草稿");
    }

    private void OpenExternalEditor()
    {
        string editor = string.IsNullOrWhiteSpace(_ctx.Config.Editor) || _ctx.Config.Editor == "auto"
            ? (OperatingSystem.IsWindows() ? "notepad.exe" : Environment.GetEnvironmentVariable("EDITOR") ?? "vi")
            : _ctx.Config.Editor;
        // 记下发起编辑的会话：编辑器等待期间用户可能切换会话，回填不能串到新会话。
        string editorSessionId = _ctx.State.Current?.Id;
        string tempDir = _ctx.Paths.TempDir;
        Directory.CreateDirectory(tempDir);
        string temp = Path.Combine(tempDir, $"crux-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(temp, _ctx.State.InputText, new System.Text.UTF8Encoding(false));
            // 支持 "code --wait"、"notepad++ -multiInst" 这类带参数的命令；
            // 早期把整串当 FileName 传给 ProcessStartInfo，带参数就抛 Win32Exception。
            var (fileName, prefixArgs) = SplitEditorCommand(editor);
            var psi = new System.Diagnostics.ProcessStartInfo { UseShellExecute = false, FileName = fileName };
            foreach (var arg in prefixArgs) psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add(temp);
            var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) { File.Delete(temp); return; }
            _ctx.ShowToast("外部编辑中…完成后自动回填", ToastKind.Info);
            // 等待编辑器退出放到后台线程，绝不阻塞 UI 主循环。
            _ = Task.Run(() =>
            {
                bool exited = false;
                try
                {
                    // 给编辑器合理的存活上限，异常久留时不无限挂起后台线程。
                    exited = proc.WaitForExit(TimeSpan.FromHours(2));
                    if (!exited)
                    {
                        // 还没退出就回填会读到写了一半的文件，finally 删临时文件还可能打断编辑器保存；
                        // 此时什么都不做，交给用户自己决定何时关闭。
                        Post(() => _ctx.ShowToast("外部编辑器超过 2 小时未退出，已停止等待（不会自动回填）", ToastKind.Warn));
                        return;
                    }
                    if (File.Exists(temp))
                    {
                        if (TryReadEditorText(temp, out string content, out string readError))
                        {
                            Post(() =>
                            {
                                var (applied, message) = ApplyEditorBackfill(_ctx.State, editorSessionId, content);
                                _ctx.ShowToast(message, applied ? ToastKind.Ok : ToastKind.Warn);
                            });
                        }
                        else
                        {
                            Post(() => _ctx.ShowToast("外部编辑回填失败：" + readError, ToastKind.Error));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Post(() => _ctx.ShowToast("外部编辑回填失败：" + ex.Message, ToastKind.Error));
                }
                finally
                {
                    if (exited)
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 临时文件清理失败可忽略 */ }
                    }
                    // 只释放句柄，不会结束编辑器进程
                    try { proc.Dispose(); } catch { /* 进程已退出 */ }
                }
            });
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            _ctx.ShowToast("外部编辑器启动失败：" + ex.Message, ToastKind.Error);
        }
    }
}
