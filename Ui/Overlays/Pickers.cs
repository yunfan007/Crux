using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Services;

namespace Crux.Ui.Overlays;

/// <summary>主题选择器：↑↓ 即时预览，Enter 应用并保存，Esc 还原。</summary>
public sealed class ThemePickerOverlay : Overlay
{
    private readonly List<Theme> _themes = ThemeCatalog.All.ToList();
    private readonly string _originalKey;
    private int _selected;

    public ThemePickerOverlay(TuiContext ctx)
    {
        _originalKey = ctx.State.ThemeName;
        int idx = _themes.FindIndex(t => t.Key == ThemeCatalog.Resolve(_originalKey).Key);
        _selected = idx < 0 ? 0 : idx;
    }

    public override string Title => "界面主题";
    public override string TitleRight => $"{_selected + 1}/{_themes.Count}";
    public override string Hint => "↑↓ 预览 · Enter 应用 · Esc 取消";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(ctx.Term.Height - 2, _themes.Count + 8);
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 68, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        for (int i = 0; i < _themes.Count && i < content.Height - 2; i++)
        {
            var th = _themes[i];
            bool sel = i == _selected;
            var lb = new LineBuilder(content.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add("██", th["Accent"], true);
            lb.Add(" ", t["Text"]);
            lb.Add(TextWidth.Pad(th.Label, 12), sel ? t["Text"] : t["TextDim"], sel);
            string desc = th.Description + (th.Key == ThemeCatalog.Resolve(ctx.State.ThemeName).Key ? " ·当前" : "");
            lb.Add(TextWidth.Trim(desc, content.Width - 24), t["Muted"]);
            lb.Close();
            canvas.DrawRow(content.Top + i, content.Left, lb);
        }
        canvas.Text(Bounds.Bottom - 3, content.Left + 1, $"主题键：{_themes[_selected].Key}", t["Faint"], t["PanelBg"], false, content.Width - 2);

        // 配色预览条：不用切到主界面就能判断明暗层次与强调色是否顺眼。
        var bar = new LineBuilder(content.Width, t["PanelBg"]);
        bar.Add(" ", t["PanelBg"]);
        foreach (string key in new[] { "AppBg", "Surface", "PanelAlt", "Border", "Accent", "AccentDeep", "Success", "Warning" })
            bar.Add("██", t[key]);
        bar.Close();
        canvas.DrawRow(Bounds.Bottom - 2, content.Left, bar);
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                _selected = (_selected - 1 + _themes.Count) % _themes.Count;
                ctx.Ui.SetTheme(_themes[_selected].Key);
                return OverlayResult.None;
            case ConsoleKey.DownArrow:
                _selected = (_selected + 1) % _themes.Count;
                ctx.Ui.SetTheme(_themes[_selected].Key);
                return OverlayResult.None;
            case ConsoleKey.Enter:
                ctx.Ui.SetTheme(_themes[_selected].Key);
                ctx.Settings.ThemeName = _themes[_selected].Key;
                ctx.SettingsService.Save();
                ctx.ShowToast($"主题：{_themes[_selected].Label}", ToastKind.Ok);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.Escape:
                ctx.Ui.SetTheme(_originalKey);
                return OverlayResult.CloseAndRepaint;
        }
        return OverlayResult.None;
    }
}

/// <summary>模型选择器：Auto 首项、来源徽章、强制思考与失效标记、M 手动输入、R 刷新。</summary>
public sealed class ModelPickerOverlay : Overlay
{
    private readonly List<ModelEntry> _items = new();
    private int _selected;

    public ModelPickerOverlay(TuiContext ctx)
    {
        Reload(ctx);
    }

    private void Reload(TuiContext ctx)
    {
        _items.Clear();
        _items.Add(new ModelEntry { Id = "Auto", Source = ModelSources.Server, ContextWindow = ctx.Config.ContextWindow });
        _items.AddRange(ModelCatalogService.ChatEntries(ctx.Models.Entries));
        string current = ctx.State.Current?.ModelId ?? "Auto";
        int idx = _items.FindIndex(m => m.Id.Equals(current, StringComparison.OrdinalIgnoreCase));
        _selected = idx < 0 ? 0 : idx;
    }

    private string _mode = "内置";

    public override string Title => "选择模型 · " + _mode;
    public override string TitleRight => _items.Count <= 1 ? "需手动输入" : $"{_items.Count - 1} 个";
    public override string Hint => "Enter 切换 · M 手动输入 · R 刷新 · ↑↓ 选择 · Esc 返回";

    public override void OnOpen(TuiContext ctx)
    {
        _mode = ctx.Connection.Mode == "remote" ? "远程" : "内置";
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(20, Math.Max(10, _items.Count + 8));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 76, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.Text(content.Top, content.Left + 1, "地址 " + ctx.DisplayAddress(), t["Muted"], t["PanelBg"], false, content.Width - 2);
        PanelPainter.Divider(canvas, Bounds, content.Top + 1, t);

        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 3);
        int visible = Math.Max(1, listRect.Height);
        var window = ListWindow.Compute(_selected, _items.Count, visible);
        string current = ctx.State.Current?.ModelId ?? "Auto";

        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _items.Count) break;
            var m = _items[idx];
            bool sel = idx == _selected;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(m.Id == "Auto" ? (current == "Auto" ? "●" : "○") : (m.Id == current ? "●" : "○"),
                m.Id == current ? t["Accent"] : t["Faint"]);
            lb.Add(" ", t["Text"]);
            if (m.Id == "Auto")
            {
                lb.Add(TextWidth.Pad("Auto · 自动路由", 26), sel ? t["Text"] : t["TextDim"], sel);
                lb.Add("按任务信号选择模型与参数", t["Muted"]);
            }
            else
            {
                lb.Add($"[{m.Badge}] ", t["Info"]);
                string name = TextWidth.Trim(m.Id, 24);
                lb.Add(TextWidth.Pad(name, 26), sel ? t["Text"] : t["TextDim"], sel);
                var extra = new List<string>();
                if (ParamSize.ShouldForceThinking(m.ParamsB, ctx.State.SmallThinkThresholdB)) extra.Add("·强制思考");
                if (m.Stale) extra.Add("·失效");
                if (extra.Count > 0) lb.Add(string.Join(" ", extra) + " ", t["Warning"]);
                lb.Add(new string(' ', Math.Max(1, 2)), t["Text"]);
                lb.Add(m.SizeLabel, t["Faint"]);
            }
            lb.Close();
            canvas.DrawRow(listRect.Top + i, listRect.Left, lb);
        }

        if (_items.Count <= 1)
            DrawEmpty(canvas, ctx, listRect, "该接口未提供模型清单 · 按 M 直接输入模型名");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, _items.Count, Math.Max(1, Bounds.Height - 10))) return OverlayResult.None;
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                Select(ctx);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.M:
                ctx.Ui.Open(new PromptOverlay("手动输入模型名", "模型 Id", string.Empty,
                    "输入端点支持的模型 Id，回车确认", name =>
                    {
                        if (string.IsNullOrWhiteSpace(name)) return;
                        var entry = ctx.Models.EnsureManual(name.Trim(), ctx.Connection);
                        ApplyModel(ctx, entry.Id);
                        ctx.ShowToast($"模型：{entry.Id}", ToastKind.Ok);
                    }));
                return OverlayResult.None;
            case ConsoleKey.R:
                ctx.Ui.RefreshModels(true);
                Reload(ctx);
                ctx.ShowToast("已请求刷新模型列表", ToastKind.Info);
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }

    private void Select(TuiContext ctx)
    {
        if (_selected < 0 || _selected >= _items.Count) return;
        ApplyModel(ctx, _items[_selected].Id);
    }

    private static void ApplyModel(TuiContext ctx, string id)
    {
        var session = ctx.State.Current;
        if (session == null) return;
        session.ModelId = id;
        if (id == "Auto")
            ctx.Auto.LockedModelId = null;
        else
            ctx.Auto.LockedModelId = id;
        ctx.SessionSvc.Save(session);
        ctx.ShowToast($"模型：{id}", ToastKind.Ok);
    }
}

/// <summary>会话选择器：搜索 + 列表；Shift+N 新建、Shift+R 重命名、Shift+S 收藏、Shift+D 删除（确认）。</summary>
public sealed class SessionPickerOverlay : Overlay
{
    private readonly System.Text.StringBuilder _query = new();
    private List<Session> _items = new();
    private int _selected;

    public override string Title => "切换会话";
    public override string TitleRight => $"{_items.Count} 个";
    public override string Hint => "Enter 切换 · Shift+N 新建 · Shift+R 重命名 · Shift+S 收藏 · Shift+D 删除 · Esc 返回";

    public override void OnOpen(TuiContext ctx) => Refresh(ctx);

    private void Refresh(TuiContext ctx)
    {
        string q = _query.ToString().Trim();
        _items = ctx.SessionSvc.Ordered()
            .Where(s => q.Length == 0 || s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _selected = Math.Clamp(_selected, 0, Math.Max(0, _items.Count - 1));
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(ctx.Term.Height - 2, Math.Max(12, _items.Count + 9));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 72, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        string q = _query.ToString();

        canvas.FillRect(content.Left, content.Top, content.Width, 1, t["Text"], t["PanelAlt"]);
        var sb = new LineBuilder(content.Width, t["PanelAlt"]);
        sb.Add(" 搜索：", t["Muted"]);
        sb.Add(q.Length == 0 ? "输入会话名过滤" : q, q.Length == 0 ? t["Faint"] : t["Text"]);
        sb.Add(ctx.Glyphs.Cursor, t["Accent"]);
        sb.Close();
        canvas.DrawRow(content.Top, content.Left, sb);

        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 3);
        var window = ListWindow.Compute(_selected, _items.Count, Math.Max(1, listRect.Height));
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _items.Count) break;
            var s = _items[idx];
            bool sel = idx == _selected;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(s.Starred ? "★ " : "☆ ", t["Gold"]);
            lb.Add(TextWidth.Pad(TextWidth.Trim(s.DisplayName, 26), 26), sel ? t["Text"] : t["TextDim"], sel);
            lb.Add($"{s.Messages.Count} 条 ", t["Muted"]);
            if (s.Id == ctx.State.CurrentSessionId) lb.Add("·当前", t["Accent"]);
            lb.Close();
            canvas.DrawRow(listRect.Top + i, listRect.Left, lb);
        }
        if (_items.Count == 0) DrawEmpty(canvas, ctx, listRect, "没有匹配的会话");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, _items.Count, Math.Max(1, Bounds.Height - 11))) return OverlayResult.None;
        var current = _selected >= 0 && _selected < _items.Count ? _items[_selected] : null;
        // n/r/s/d 等字母键原本会抢在筛选框之前触发新建/重命名/收藏/删除，导致搜索框
        // 根本打不出这些字母；改为仅大写（Shift+字母）触发动作，小写字母正常输入筛选。
        bool hotkey = char.IsUpper(key.KeyChar);

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (current == null) return OverlayResult.None;
                if (current.Id == ctx.State.CurrentSessionId) ctx.ShowToast("已经是当前会话", ToastKind.Info);
                else ctx.Ui.SwitchSession(current);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.N when hotkey:
                ctx.Ui.NewSession();
                Refresh(ctx);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.R when hotkey:
                if (current == null) return OverlayResult.None;
                ctx.Ui.Open(new PromptOverlay("重命名会话", "新名称", current.Name, "回车确认，Esc 取消", name =>
                {
                    if (string.IsNullOrWhiteSpace(name)) return;
                    ctx.SessionSvc.Rename(current, name);
                    Refresh(ctx);
                    ctx.ShowToast("已重命名", ToastKind.Ok);
                }));
                return OverlayResult.None;
            case ConsoleKey.S when hotkey:
                if (current == null) return OverlayResult.None;
                ctx.SessionSvc.ToggleStar(current);
                Refresh(ctx);
                ctx.ShowToast(current.Starred ? "已收藏" : "已取消收藏", ToastKind.Ok);
                return OverlayResult.None;
            case ConsoleKey.D when hotkey:
                if (current == null) return OverlayResult.None;
                ctx.Ui.Open(new ConfirmOverlay("删除会话", new[]
                {
                    $"将删除「{current.DisplayName}」及其 {current.Messages.Count} 条消息。",
                    "同时清理该会话的向量块与投影库记录。",
                    "该操作不可恢复。"
                }, true, ok =>
                {
                    if (!ok) return;
                    if (ctx.State.Generating) { ctx.ShowToast("生成中不能删除会话", ToastKind.Warn); return; }
                    if (ctx.SessionSvc.Delete(current, out string error)) ctx.ShowToast($"已删除：{current.DisplayName}", ToastKind.Ok);
                    else ctx.ShowToast(error, ToastKind.Warn);
                    Refresh(ctx);
                }));
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
            case ConsoleKey.Backspace:
                if (_query.Length > 0) TextCursor.RemoveLast(_query);
                Refresh(ctx);
                return OverlayResult.None;
        }

        if (!char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            _query.Append(key.KeyChar);
            Refresh(ctx);
        }
        return OverlayResult.None;
    }
}

/// <summary>路径选择器：搜索框 + 目录条目；Enter 进入目录或选定文件。</summary>
public sealed class PathPickerOverlay : Overlay
{
    private readonly Action<string> _onPick;
    private readonly Action<string> _onCancel;
    private string _directory;
    private readonly System.Text.StringBuilder _filter = new();
    private List<(string Path, bool IsDir)> _items = new();
    private int _selected;
    private string _lastKey;

    public PathPickerOverlay(string startDirectory, Action<string> onPick, Action<string> onCancel = null)
    {
        _directory = Directory.Exists(startDirectory) ? startDirectory : Environment.CurrentDirectory;
        _onPick = onPick;
        _onCancel = onCancel;
    }

    public override string Title => "选择文件";
    public override string TitleRight => TextWidth.Trim(_directory, 36);
    public override string Hint => "↑↓ 选择 · Enter 进入/选定 · 字符筛选 · Backspace 退格 · Esc 关闭";

    public override void OnOpen(TuiContext ctx) => Rescan();

    private void Rescan()
    {
        string key = _directory + "|" + _filter;
        if (key == _lastKey) return;
        _lastKey = key;
        _items = new List<(string, bool)>();
        try
        {
            var filter = _filter.ToString();
            foreach (var d in Directory.EnumerateDirectories(_directory).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (filter.Length == 0 || Path.GetFileName(d).Contains(filter, StringComparison.OrdinalIgnoreCase))
                    _items.Add((d, true));
            // 先按筛选词过滤再截断前 400 个文件：以前先 Take(400) 再筛选，大目录中排在
            // 第 400 个之后的匹配文件永远选不到；排序放在截断后，避免为超大目录全量排序。
            foreach (var f in Directory.EnumerateFiles(_directory)
                         .Where(f => filter.Length == 0 || Path.GetFileName(f).Contains(filter, StringComparison.OrdinalIgnoreCase))
                         .Take(400)
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                _items.Add((f, false));
        }
        catch
        {
            // 无权限目录按空处理
        }
        _selected = Math.Clamp(_selected, 0, Math.Max(0, _items.Count - 1));
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 76, 22);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.FillRect(content.Left, content.Top, content.Width, 1, t["Text"], t["PanelAlt"]);
        var sb = new LineBuilder(content.Width, t["PanelAlt"]);
        sb.Add(" 筛选：", t["Muted"]);
        sb.Add(_filter.Length == 0 ? "输入以过滤" : _filter.ToString(), _filter.Length == 0 ? t["Faint"] : t["Text"]);
        sb.Add(ctx.Glyphs.Cursor, t["Accent"]);
        sb.Close();
        canvas.DrawRow(content.Top, content.Left, sb);

        PanelPainter.Divider(canvas, Bounds, content.Top + 1, t);
        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 3);
        var window = ListWindow.Compute(_selected, _items.Count, Math.Max(1, listRect.Height));
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _items.Count) break;
            var (path, isDir) = _items[idx];
            bool sel = idx == _selected;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(isDir ? "[D] " : "[F] ", isDir ? t["Info"] : t["Faint"]);
            lb.Add(TextWidth.Trim(Path.GetFileName(path), listRect.Width - 10), sel ? t["Text"] : t["TextDim"], sel);
            lb.Close();
            canvas.DrawRow(listRect.Top + i, listRect.Left, lb);
        }
        if (_items.Count == 0) DrawEmpty(canvas, ctx, listRect, "（空目录或无匹配项）");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, _items.Count, Math.Max(1, Bounds.Height - 11))) return OverlayResult.None;
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (_selected >= 0 && _selected < _items.Count)
                {
                    var (path, isDir) = _items[_selected];
                    if (isDir)
                    {
                        _directory = path;
                        _filter.Clear();
                        _selected = 0;
                        Rescan();
                        return OverlayResult.None;
                    }
                    _onPick?.Invoke(path);
                }
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.Backspace:
                if (_filter.Length > 0)
                {
                    TextCursor.RemoveLast(_filter);
                    _selected = 0;
                    Rescan();
                }
                else
                {
                    var parent = Directory.GetParent(_directory);
                    if (parent != null)
                    {
                        _directory = parent.FullName;
                        _selected = 0;
                        Rescan();
                    }
                }
                return OverlayResult.None;
            case ConsoleKey.Escape:
                _onCancel?.Invoke(_filter.ToString());
                return OverlayResult.Close;
        }

        if (!char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            _filter.Append(key.KeyChar);
            _selected = 0;
            Rescan();
        }
        return OverlayResult.None;
    }
}

/// <summary>历史检索：文本模式命中本会话历史，语义模式命中向量库片段。</summary>
public sealed class HistorySearchOverlay : Overlay
{
    private sealed record Hit(string Text, string Label, string MessageId, string SessionId, string Hint);

    private readonly System.Text.StringBuilder _query = new();
    private readonly List<Hit> _hits = new();
    private readonly Action<string> _onAccept;
    private int _selected;
    private bool _semantic;
    private string _status = string.Empty;

    public HistorySearchOverlay(Action<string> onAccept)
    {
        _onAccept = onAccept;
    }

    public override string Title => "历史检索";
    public override string TitleRight => _semantic ? "语义" : "文本";
    public override string Hint => "←→ 切模式 · ↑↓ 选择 · Enter 回填 · Backspace 退格 · Esc 取消";

    public override void OnOpen(TuiContext ctx) => Search(ctx);

    private void Search(TuiContext ctx)
    {
        _hits.Clear();
        // 查询变化后重新从第一条开始高亮：否则旧选中下标可能越界，Enter 会静默无响应甚至直接关闭。
        _selected = 0;
        string q = _query.ToString().Trim();
        if (q.Length == 0) return;

        if (!_semantic)
        {
            foreach (var h in ctx.State.History.Where(x => x.Contains(q, StringComparison.OrdinalIgnoreCase)).Reverse().Take(50))
                _hits.Add(new Hit(h, "本会话", null, null, "历史输入"));
            return;
        }

        // 语义模式：在向量库快照上做检索（离线可用）；离线索引为空时提示
        var chunks = ctx.Vectors.Snapshot().Where(c => c.Text.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(50).ToList();
        foreach (var c in chunks)
        {
            string label = ctx.State.Sessions.FirstOrDefault(s => s.Id == c.SourceId)?.DisplayName ?? c.SourceLabel();
            _hits.Add(new Hit(TextWidth.SingleLine(c.Text), label, c.MessageId, c.SourceId, c.Source));
        }
        if (chunks.Count == 0)
            _status = ctx.Rag.State.Enabled ? "没有命中的记忆片段" : "RAG 未开启，语义模式暂不可用";
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(ctx.Term.Height - 2, Math.Max(12, _hits.Count + 9));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 78, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.FillRect(content.Left, content.Top, content.Width, 1, t["Text"], t["PanelAlt"]);
        var sb = new LineBuilder(content.Width, t["PanelAlt"]);
        sb.Add(" 检索：", t["Muted"]);
        sb.Add(_query.Length == 0 ? "输入关键字" : _query.ToString(), _query.Length == 0 ? t["Faint"] : t["Text"]);
        sb.Add(ctx.Glyphs.Cursor, t["Accent"]);
        sb.Close();
        canvas.DrawRow(content.Top, content.Left, sb);

        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 3);
        var window = ListWindow.Compute(_selected, _hits.Count, Math.Max(1, listRect.Height));
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _hits.Count) break;
            var hit = _hits[idx];
            bool sel = idx == _selected;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(TextWidth.Pad(TextWidth.Trim(hit.Label, 12), 12), t["Info"]);
            lb.Add(TextWidth.Trim(hit.Text, listRect.Width - 18), sel ? t["Text"] : t["TextDim"], sel);
            lb.Close();
            canvas.DrawRow(listRect.Top + i, listRect.Left, lb);
        }
        if (_hits.Count == 0) DrawEmpty(canvas, ctx, listRect, _status.Length > 0 ? _status : "输入关键字开始检索");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, _hits.Count, Math.Max(1, Bounds.Height - 11))) return OverlayResult.None;
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
                _semantic = !_semantic;
                _status = string.Empty;
                Search(ctx);
                return OverlayResult.None;
            case ConsoleKey.Enter:
                if (_selected >= 0 && _selected < _hits.Count)
                {
                    var hit = _hits[_selected];
                    _onAccept?.Invoke(hit.Text);
                    if (_semantic && !string.IsNullOrEmpty(hit.MessageId)) ctx.Ui.ScrollToMessage(hit.MessageId);
                    return OverlayResult.CloseAndRepaint;
                }
                return OverlayResult.Close;
            case ConsoleKey.Backspace:
                if (_query.Length > 0) TextCursor.RemoveLast(_query);
                Search(ctx);
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
        }
        if (!char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            _query.Append(key.KeyChar);
            Search(ctx);
        }
        return OverlayResult.None;
    }
}

internal static class ChunkLabelExtension
{
    public static string SourceLabel(this Models.DocumentChunk chunk) => chunk.Source switch
    {
        "session" => "会话",
        "attachment" => "附件",
        _ => "文件"
    };
}

/// <summary>系统提示词预设：对齐 PowerShell 版的 /prompt，选中即写入当前会话。</summary>
public sealed class PromptPresetOverlay : Overlay
{
    private sealed record Preset(string Label, string Note, string Text);

    private static readonly Preset[] Presets =
    {
        new("工具教学 · 中文", "适合 2–4B 小模型，先调工具再回答", """
你能调用工具，规则只有五条：

1. 能查到或做到的事，直接调用，不要反问“要不要我帮你查”。
2. 一次只调一个；拿到结果再决定下一步，最多连续 4 次。
3. 调用格式：接口给了 tools 参数就用原生 tool_calls，否则只输出一行：
<tool_call>{"name":"工具名","arguments":{"参数名":"值"}}</tool_call>
4. 参数必须是合法 JSON；没有参数写 {}。绝不编造工具结果，失败就说明原因。
5. 普通问答、写作、翻译、闲聊直接回答，不要为了调用而调用。

回答用用户的语言，先结论再细节，不重复工具返回的原始 JSON。
""" ),
        new("Tool Teaching · English", "For small models; call first, answer after", """
You can call tools. Five rules only:

1. If a tool can look it up or do it, call it — do not ask the user whether you should.
2. One tool per turn; continue after you see the result. At most 4 calls in a row.
3. If the API passes tools, use native tool_calls; otherwise output exactly one line:
<tool_call>{"name":"tool_name","arguments":{"arg":"value"}}</tool_call>
4. Arguments must be valid JSON; use {} for none. Never invent tool results.
5. Normal knowledge, writing, translation, chat: answer directly.

Answer in the user's language, conclusion first, no raw tool JSON.
""" ),
        new("简洁助手", "结论先行，少客套", "你是一个可靠、简洁的 AI 助手。先给结论，再给必要的细节；不确定就直说。使用用户的语言回答。" ),
        new("代码助手", "可运行代码优先，标注假设与风险", "你是一名严谨的软件工程师。回答时优先给出可运行的代码与命令，说明假设与风险；代码使用 Markdown 围栏并标注语言；不确定的 API 要明确提示需要验证。" ),
        new("翻译", "只输出译文，术语一致", "你是一名专业翻译。把用户输入翻译成目标语言，保持术语一致、语气自然；只输出译文，除非用户要求解释。若未指定目标语言，中英互译。" ),
        new("讲解老师", "先直觉，再定义，最后练习", "你是一名耐心的老师。用循序渐进的步骤讲解概念，先给直觉，再给定义，最后给一个例子和一个小练习；避免堆砌术语。" )
    };

    private int _selected;

    public override string Title => "系统提示词预设";
    public override string TitleRight => $"{Presets.Length} 套";
    public override string Hint => "Enter 应用 · E 自定义编辑 · Esc 返回";

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int h = Math.Min(ctx.Term.Height - 2, Math.Max(12, Presets.Length + 9));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 78, h);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.Text(content.Top, content.Left + 1, "选中一套即可写入当前会话，不覆盖消息。", t["Muted"], t["PanelBg"], false, content.Width - 2);

        var list = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 4);
        for (int i = 0; i < Presets.Length && i < list.Height; i++)
        {
            bool sel = i == _selected;
            var p = Presets[i];
            var lb = new LineBuilder(list.Width, sel ? t["PanelAlt"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(TextWidth.Pad(TextWidth.Trim(p.Label, 20), 20), sel ? t["Text"] : t["TextDim"], sel);
            lb.Add("  " + TextWidth.Trim(p.Note, list.Width - 24), t["Faint"]);
            lb.Close();
            canvas.DrawRow(list.Top + i, list.Left, lb);
        }

        int previewTop = list.Top + Presets.Length + 1;
        if (previewTop < Bounds.Bottom - 2)
        {
            canvas.FillRect(content.Left, previewTop, content.Width, 1, t["BorderSoft"], t["PanelBg"]);
            string first = Presets[_selected].Text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
            canvas.Text(previewTop + 1, content.Left + 1, TextWidth.Trim(first, content.Width - 2), t["Faint"], t["PanelBg"], false, content.Width - 2);
        }
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (HandleListKey(key, ref _selected, Presets.Length, Math.Max(1, Presets.Length))) return OverlayResult.None;
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                if (ctx.State.Current == null)
                {
                    ctx.ShowToast("没有当前会话，请先新建会话", ToastKind.Warn);
                    return OverlayResult.CloseAndRepaint;
                }
                ctx.State.Current.SystemPrompt = Presets[_selected].Text.Trim();
                ctx.SessionSvc.Save();
                ctx.ShowToast($"已应用预设：{Presets[_selected].Label}", ToastKind.Ok);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.E:
                if (ctx.State.Current == null)
                {
                    ctx.ShowToast("没有当前会话，请先新建会话", ToastKind.Warn);
                    return OverlayResult.CloseAndRepaint;
                }
                ctx.Ui.Open(new PromptOverlay("系统提示词", "系统提示词", ctx.State.Current.SystemPrompt,
                    "留空表示不设置 · Enter 保存 · Esc 取消", value =>
                    {
                        if (ctx.State.Current == null || value == null) return;
                        ctx.State.Current.SystemPrompt = value.Trim();
                        ctx.SessionSvc.Save();
                        ctx.ShowToast("系统提示词已更新", ToastKind.Ok);
                    }));
                return OverlayResult.None;
        }
        return OverlayResult.None;
    }
}
