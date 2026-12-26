using System.Text;
using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Services;
using Crux.Storage;

namespace Crux.Ui;

/// <summary>
/// 主界面 7 区：标题栏、左侧栏、右侧状态栏、聊天区、输入区、提示行、状态栏。
/// 重绘顺序固定：标题栏 → 左栏 → 右栏 → 聊天区 → 空状态 → 输入区 → 提示行 → 状态栏。
/// </summary>
public sealed class MainScreen
{
    private readonly ChatView _chat = new();
    public ChatView Chat => _chat;

    public void Render(Canvas canvas, TuiContext ctx, Layout layout)
    {
        var t = ctx.Theme;

        canvas.Clear(t["AppBg"]);
        DrawHeader(canvas, ctx, layout);
        DrawDivider(canvas, ctx, layout);
        if (layout.SidebarW > 0) DrawSidebar(canvas, ctx, layout);
        if (layout.RightRailW > 0) DrawRightRail(canvas, ctx, layout);
        DrawChat(canvas, ctx, layout);
        DrawComposer(canvas, ctx, layout);
        DrawHints(canvas, ctx, layout);
        DrawStatusBar(canvas, ctx, layout);
    }

    /// <summary>顶栏：品牌徽标 + 版本 + 会话名，右侧放模型/连接/延迟/运行时长。对应 PS Draw-Header。</summary>
    private void DrawHeader(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State.Current;
        Rgb bg = t["SurfaceAlt"];
        var lb = new LineBuilder(l.ScreenW, bg);
        string version = typeof(MainScreen).Assembly.GetName().Version?.ToString(3) ?? "7.0.0";

        lb.Add(" " + g.Brand + " ", t["Accent"], true, t["AccentBg"]);
        lb.Add(" Crux", t["Text"], true);
        lb.Add(" v" + version + " ", t["Muted"], false, t["PanelAlt"]);
        // 调试模式必须一眼可辨：徽标直接占用标题栏，任何截图都能看出这不是日常使用状态。
        if (ctx.DebugActive)
        {
            lb.Add(" 内部调试 ", t["AppBg"], true, t["Error"]);
            if (l.ScreenW >= 100) lb.Add(" " + ctx.Debug.Operator, t["Warning"]);
        }
        lb.Add("  " + g.VThin + "  ", t["BorderSoft"]);
        string name = s?.DisplayName ?? "(无会话)";
        lb.Add(TextWidth.Trim(name, Math.Max(4, l.ScreenW - lb.Used - 20)), t["TextDim"]);

        var parts = new List<(string Text, string Token)>();
        string model = ModelName(s?.ModelId);
        if (ctx.Connection.Mode == "remote") model = "远程 " + model;
        parts.Add((TextWidth.Trim(model, Math.Max(8, l.ScreenW / 3)), "TextDim"));
        if (ctx.State.Online)
        {
            parts.Add((g.DotOn + " 在线", "Success"));
            if (ctx.State.LatencyMs > 0) parts.Add((ctx.State.LatencyMs + "ms", "Muted"));
        }
        else parts.Add((g.DotOff + " 离线", "Warning"));
        parts.Add((FormatDuration(DateTimeOffset.Now - ctx.State.StartTime), "Muted"));

        int want = parts.Sum(p => TextWidth.Of(p.Text) + 3);
        int avail = l.ScreenW - lb.Used - 2;
        while (parts.Count > 0 && want > avail)
        {
            want -= TextWidth.Of(parts[^1].Text) + 3;
            parts.RemoveAt(parts.Count - 1);
        }
        int rest = l.ScreenW - lb.Used - want - 1;
        if (rest > 0) lb.Pad(rest);
        foreach (var p in parts)
        {
            lb.Add(" " + g.VThin + " ", t["BorderSoft"]);
            lb.Add(p.Text, t[p.Token]);
            lb.Add(" ", t["Text"]);
        }
        lb.Pad(1);
        lb.Close();
        canvas.DrawRow(l.TitleRow, 0, lb);
    }

    private void DrawDivider(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        int w = l.ScreenW;
        var lb = new LineBuilder(w, t["AppBg"]);
        int fade = Math.Min(64, Math.Max(16, w / 3));
        int step = Math.Max(2, fade / 12);
        for (int x = 0; x < fade; x += step)
        {
            double ratio = fade <= 1 ? 1 : x / (double)fade;
            lb.Add(new string('─', Math.Min(step, fade - x)), Rgb.Mix(t["AccentDeep"], t["BorderSoft"], ratio));
        }
        if (lb.Used < w) lb.Add(new string('─', w - lb.Used), t["BorderSoft"]);
        lb.Close();
        canvas.DrawRow(l.DividerRow, 0, lb);
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h{span.Minutes:00}m";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m{span.Seconds:00}s";
        return $"{(int)span.TotalSeconds}s";
    }

    /// <summary>GGUF 的缓存 Id 可能是完整路径；界面只显示文件名，避免侧栏出现盘符和长目录。</summary>
    private static string ModelName(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "-";
        int slash = Math.Max(id.LastIndexOf('\\'), id.LastIndexOf('/'));
        return slash >= 0 && slash + 1 < id.Length ? id.Substring(slash + 1) : id;
    }


    /// <summary>左侧栏：会话、模型、上下文与底部提示，视觉结构对齐 PS Draw-Sidebar。</summary>
    private void DrawSidebar(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        int sw = Math.Max(1, l.SidebarW - 1);
        Rgb bg = t["Surface"];
        int row = l.BodyTop;
        int lastRow = l.BodyTop + l.BodyH - 1;
        bool focused = s.Focus == "sidebar";

        // 调试模式在侧栏顶部钉一块独立分区：不用看标题栏也知道当前不是日常态。
        int debugRows = 0;
        if (ctx.DebugActive)
        {
            int before = row;
            row = DrawDebugBlock(canvas, ctx, sw, row, lastRow);
            debugRows = row - before;
        }

        WriteSidebarSection(canvas, ctx, sw, row, "会话", ctx.SessionSvc.Ordered().Count);
        row++;
        var sessions = ctx.SessionSvc.Ordered();
        int sessMax = Math.Max(2, Math.Min(sessions.Count, l.BodyH - 13 - debugRows));
        int anchor = 0;
        if (focused && s.SidebarGroup == "sessions") anchor = s.SidebarCursor;
        else
        {
            for (int j = 0; j < sessions.Count; j++)
                if (sessions[j].Id == s.CurrentSessionId) { anchor = j; break; }
        }
        var sessWin = ListWindow.Compute(anchor, sessions.Count, sessMax);
        for (int i = 0; i < sessWin.Visible && row <= lastRow; i++)
        {
            int idx = sessWin.Start + i;
            if (idx >= sessions.Count) break;
            var sess = sessions[idx];
            bool isCur = sess.Id == s.CurrentSessionId;
            bool isCursor = focused && s.SidebarGroup == "sessions" && s.SidebarCursor == idx;
            Rgb rowBg = isCursor ? t["PanelAlt"] : bg;
            var lb = new LineBuilder(sw, rowBg);
            lb.Add(" ", t["Text"]);
            lb.Add(sess.Starred ? g.StarOn : " ", t["Gold"]);
            lb.Add(isCur ? g.DotOn : g.DotOff, isCur ? t["Accent"] : t["Faint"]);
            lb.Add(" ", t["Text"]);
            string name = TextWidth.Trim(sess.DisplayName, Math.Max(4, sw - 8));
            lb.Add(name, isCursor || isCur ? t["Text"] : t["TextDim"], isCursor);
            string count = sess.Messages.Count.ToString();
            int pad = Math.Max(0, sw - lb.Used - TextWidth.Of(count) - 2);
            if (pad > 0) lb.Pad(pad);
            lb.Add(count, isCur ? t["TextDim"] : t["Faint"]);
            lb.Pad(2);
            lb.Close();
            canvas.DrawRow(row, 0, lb);
            row++;
        }
        if (sessions.Count > sessMax && row <= lastRow)
        {
            var more = new LineBuilder(sw, bg);
            more.Add($"   {g.Ellipsis} 还有 {sessions.Count - sessMax} 个会话（Ctrl+K · 切换会话）", t["Faint"]);
            more.Close();
            canvas.DrawRow(row, 0, more);
            row++;
        }
        row++;

        if (row <= lastRow)
        {
            var models = ModelCatalogService.ChatEntries(ctx.Models.Entries);
            string curM = s.Current?.ModelId ?? string.Empty;
            WriteSidebarSection(canvas, ctx, sw, row, "模型", models.Count > 0 ? models.Count : -1);
            row++;
            int mmax = Math.Max(1, Math.Min(models.Count, (lastRow - row) - 4));
            int mAnchor = 0;
            if (focused && s.SidebarGroup == "models") mAnchor = s.SidebarCursor;
            else
            {
                for (int j = 0; j < models.Count; j++)
                    if (models[j].Id == curM) { mAnchor = j; break; }
            }
            var mWin = ListWindow.Compute(mAnchor, models.Count, mmax);
            for (int i = 0; i < mWin.Visible && row <= lastRow; i++)
            {
                int idx = mWin.Start + i;
                if (idx >= models.Count) break;
                var m = models[idx];
                bool isCur = m.Id == curM;
                bool isCursor = focused && s.SidebarGroup == "models" && s.SidebarCursor == idx;
                Rgb rowBg = isCursor ? t["PanelAlt"] : bg;
                var lb = new LineBuilder(sw, rowBg);
                lb.Add("  " + (isCur ? g.DotOn : g.DotOff) + " ", isCur ? t["Success"] : t["Faint"]);
                lb.Add(TextWidth.Trim(ModelName(m.Id), Math.Max(4, sw - 12)), isCur ? t["Text"] : t["TextDim"], isCursor);
                if (m.SizeBytes > 0)
                {
                    string sz = $"{m.SizeBytes / 1024.0 / 1024.0 / 1024.0:0.0}G";
                    int pad = Math.Max(0, sw - lb.Used - TextWidth.Of(sz) - 2);
                    if (pad > 0) lb.Pad(pad);
                    lb.Add(sz, t["Faint"]);
                    lb.Pad(2);
                }
                lb.Close();
                canvas.DrawRow(row, 0, lb);
                row++;
            }
            if (models.Count == 0 && row <= lastRow)
            {
                var empty = new LineBuilder(sw, bg);
                empty.Add("  未发现模型 · Ctrl+K 选模型", t["Faint"]);
                empty.Close();
                canvas.DrawRow(row, 0, empty);
                row++;
            }
            row++;
        }

        if ((lastRow - row) >= 4)
        {
            WriteSidebarSection(canvas, ctx, sw, row, "上下文", -1);
            row++;
            int used = s.ContextUsed;
            int limit = Math.Max(1, s.ContextLimit);
            int pct = (int)Math.Round(used * 100.0 / limit);
            var info = new LineBuilder(sw, bg);
            info.Add($"  {used:N0} / {limit:N0}", t["TextDim"]);
            info.Close();
            canvas.DrawRow(row, 0, info);
            row++;
            var bar = new LineBuilder(sw, bg);
            bar.Add("  ", t["Text"]);
            int barW = Math.Max(6, sw - 10);
            int filled = Math.Clamp((int)(pct / 100.0 * barW), 0, barW);
            bar.Add(new string(g.BlockFull[0], filled), pct >= 85 ? t["Error"] : pct >= 60 ? t["Warning"] : t["AccentDeep"]);
            bar.Add(new string(g.BlockLight[0], Math.Max(0, barW - filled)), t["Faint"]);
            bar.Add($" {pct}%", t["Muted"]);
            bar.Close();
            canvas.DrawRow(row, 0, bar);
            row += 2;
        }

        string[] hintRows = { "  Tab 切换焦点", "  Ctrl+K 命令面板", "  / 斜杠菜单" };
        int start = lastRow - hintRows.Length + 1;
        if (start > row)
        {
            for (int i = 0; i < hintRows.Length; i++)
            {
                var hint = new LineBuilder(sw, bg);
                hint.Add(TextWidth.Trim(hintRows[i], sw), t["Faint"]);
                hint.Close();
                canvas.DrawRow(start + i, 0, hint);
            }
        }

        for (int r = l.BodyTop; r < l.BodyTop + l.BodyH; r++)
            canvas.Put(r, l.SidebarW - 1, g.VBorder[0], t["BorderSoft"], t["AppBg"]);
    }

    /// <summary>侧栏调试分区：操作员、用例规模、最近一次结果、当前任务状态。</summary>
    private int DrawDebugBlock(Canvas canvas, TuiContext ctx, int width, int row, int lastRow)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var d = ctx.Debug;
        Rgb bg = t["Surface"];

        var head = new LineBuilder(width, bg);
        head.Add(" " + g.VSoft + " ", t["Error"]);
        head.Add("内部调试", t["Error"], true);
        int rest = Math.Max(0, width - head.Used - 1);
        if (rest > 0) head.Add(new string('─', rest), t["BorderSoft"]);
        head.Close();
        canvas.DrawRow(row, 0, head);
        row++;

        void Line(string text, string token, bool bold = false)
        {
            if (row > lastRow) return;
            var lb = new LineBuilder(width, bg);
            lb.Add(TextWidth.Trim(text, width), t[token], bold);
            lb.Close();
            canvas.DrawRow(row, 0, lb);
            row++;
        }

        Line("  " + d.Operator, "Warning");
        Line($"  用例 {d.CaseFiles} 文件 / {d.CaseCount} 条", "TextDim");
        if (d.Busy)
            Line("  " + TextWidth.Trim(d.LastStatus, Math.Max(4, width - 4)), "Accent");
        else if (d.LastRun != null)
            Line($"  最近 {d.LastRun.Passed}/{d.LastRun.Total} 通过", d.LastRun.Failed == 0 ? "Success" : "Warning");
        else
            Line("  尚未运行", "Muted");
        Line(string.Empty, "Muted");
        return row;
    }

    private void WriteSidebarSection(Canvas canvas, TuiContext ctx, int width, int row, string title, int count)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var lb = new LineBuilder(width, t["Surface"]);
        lb.Add(" " + g.VSoft + " ", t["Accent"]);
        lb.Add(title, t["Text"], true);
        if (count >= 0)
        {
            string tail = count.ToString();
            int pad = Math.Max(0, width - lb.Used - TextWidth.Of(tail) - 2);
            if (pad > 0) lb.Pad(pad);
            lb.Add(tail, t["Faint"]);
            lb.Pad(2);
        }
        lb.Close();
        canvas.DrawRow(row, 0, lb);
    }

    /// <summary>右侧状态栏：模型状态 / 主机 / Token 消耗 / 开关，分段与 PS 一致。</summary>
    private void DrawRightRail(Canvas canvas, TuiContext ctx, Layout l)
    {
        if (l.RightRailW <= 0) return;
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        int rw = Math.Max(1, l.RightRailW - 1);
        int left = l.RailLeft;
        int row = l.BodyTop;
        int lastRow = l.BodyTop + l.BodyH - 1;
        Rgb bg = t["Surface"];

        void Head(string title)
        {
            if (row > lastRow) return;
            var lb = new LineBuilder(rw, bg);
            lb.Add(" " + g.VSoft + " ", t["Accent"]);
            lb.Add(title, t["TextDim"], true);
            int rest = Math.Max(0, rw - lb.Used - 1);
            if (rest > 0) lb.Add(new string('─', rest), t["BorderSoft"]);
            lb.Close();
            canvas.DrawRow(row, left, lb);
            row++;
        }

        void Kv(string key, string value, string token)
        {
            if (row > lastRow) return;
            var lb = new LineBuilder(rw, bg);
            lb.Add("  " + TextWidth.Pad(key, 9), t["Faint"]);
            lb.Add(TextWidth.Trim(value, Math.Max(2, rw - 13)), t[token]);
            lb.Close();
            canvas.DrawRow(row, left, lb);
            row++;
        }

        var sys = SysMetrics.Cached();
        int memPct = sys.TotalGb > 0 ? (int)Math.Round(sys.UsedGb / sys.TotalGb * 100) : 0;

        Head("模型状态");
        Kv("模型", ModelName(s.Current?.ModelId), "Text");
        Kv("接入", ctx.Connection.Mode == "remote" ? "远程 API" : "本地 llama.cpp", "TextDim");
        Kv("连接", s.Online ? g.DotOn + " 在线" + (s.LatencyMs > 0 ? $" {s.LatencyMs}ms" : "") : g.DotOff + " 离线",
            s.Online ? "Success" : "Warning");
        Kv("预设", SamplingPresets.LabelOf(s.Current?.SamplingName ?? "balanced"), "Accent");
        Kv("思考", ThinkingLabel(ctx, out _), "TextDim");
        row++;

        Head("主机");
        Kv("CPU", sys.CpuPercent < 0 ? "—" : sys.CpuPercent + "%",
            sys.CpuPercent >= 80 ? "Error" : sys.CpuPercent >= 50 ? "Warning" : "TextDim");
        Kv("内存", sys.TotalGb <= 0 ? "—" : $"{sys.UsedGb:0.0}/{sys.TotalGb:0.0}G",
            memPct >= 85 ? "Error" : memPct >= 65 ? "Warning" : "TextDim");
        row++;

        Head("Token 消耗");
        Kv("本轮输出", s.LastReplyTokens + " tok", "Text");
        if (s.SessionRequests > 0) Kv("会话累计", $"{s.SessionInTokens + s.SessionOutTokens} tok · {s.SessionRequests} 次", "TextDim");
        if (s.TokensPerSec > 0) Kv("生成速率", $"{s.TokensPerSec:0.0} tok/s", "TextDim");
        if (s.LastTtftMs > 0) Kv("首字延迟", s.LastTtftMs + " ms", "TextDim");
        int pct = s.ContextLimit > 0 ? (int)Math.Round(s.ContextUsed * 100.0 / s.ContextLimit) : 0;
        Kv("上下文", $"{s.ContextUsed:N0}/{s.ContextLimit:N0}", pct >= 85 ? "Error" : pct >= 60 ? "Warning" : "TextDim");
        if (row <= lastRow)
        {
            int barW = Math.Max(6, rw - 8);
            int filled = Math.Clamp((int)(pct / 100.0 * barW), 0, barW);
            var bar = new LineBuilder(rw, bg);
            bar.Add("  ", t["Text"]);
            bar.Add(new string(g.BlockFull[0], filled), pct >= 85 ? t["Error"] : pct >= 60 ? t["Warning"] : t["AccentDeep"]);
            bar.Add(new string(g.BlockLight[0], Math.Max(0, barW - filled)), t["Faint"]);
            bar.Add($" {pct}%", t["Muted"]);
            bar.Close();
            canvas.DrawRow(row, left, bar);
            row++;
        }
        row++;

        for (int r = l.BodyTop; r < l.BodyTop + l.BodyH; r++)
            canvas.Put(r, left - 1, g.VBorder[0], t["BorderSoft"], t["AppBg"]);
    }

    private static string ThinkingLabel(TuiContext ctx, out string forceLabel)
    {
        forceLabel = null;
        var conn = ctx.Connection;
        double paramsB = ParamSize.Parse(ctx.State.Current?.ModelId);
        if (ParamSize.ShouldForceThinking(paramsB, ctx.State.SmallThinkThresholdB))
        {
            forceLabel = ParamSize.ForceLabel(paramsB, ctx.State.SmallThinkThresholdB);
            return "开启·显示";
        }
        return ThinkingModes.Label(conn.Thinking) == "关闭" ? "关闭" : "开启·显示";
    }

    private void DrawChat(Canvas canvas, TuiContext ctx, Layout l)
    {
        var session = ctx.State.Current;
        var rect = l.ChatRect;
        if (session == null || session.Messages.Count == 0)
        {
            DrawEmptyState(canvas, ctx, l);
            return;
        }
        _chat.Render(canvas, rect, session, ctx, ctx.State.ScrollOffset);
        int total = _chat.TotalLines;
        int visible = l.BodyH;
        int maxScroll = Math.Max(0, total - visible);
        int scroll = Math.Clamp(ctx.State.ScrollOffset, 0, maxScroll);
        if (scroll > 0)
        {
            string pill = scroll >= maxScroll ? " 已到最早 · PgDn 返回" : $" 回看 {scroll} 行 · PgDn 返回";
            int pillW = 24;
            int pleft = rect.Left + rect.Width - pillW;
            var pb = new LineBuilder(pillW, ctx.Theme["PanelAlt"]);
            pb.Add(TextWidth.Trim(pill, pillW), ctx.Theme["Warning"], true);
            pb.Close();
            canvas.DrawRow(rect.Top, pleft, pb);
        }
        if (total > visible && visible > 3)
        {
            int thumb = Math.Max(2, visible * visible / Math.Max(1, total));
            thumb = Math.Min(thumb, visible);
            double ratio = maxScroll > 0 ? (maxScroll - scroll) / (double)maxScroll : 0;
            int top = l.BodyTop + (int)((visible - thumb) * Math.Clamp(ratio, 0.0, 1.0));
            for (int i = 0; i < visible; i++)
            {
                bool on = i >= top && i < top + thumb;
                canvas.Put(l.BodyTop + i, l.ChatRight, on ? '▐' : '│',
                    on ? ctx.Theme["AccentDeep"] : ctx.Theme["Faint"], ctx.Theme["AppBg"]);
            }
        }
    }

    /// <summary>空状态：一张低对比的欢迎卡片，把品牌、模型和入口收在同一个视觉块里。</summary>
    private void DrawEmptyState(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        var ses = s.Current;
        if (ses == null) return;

        int cw = Math.Max(20, l.ChatWidth - 1);
        if (cw < 44 || l.BodyH < 14)
        {
            DrawEmptyStateCompact(canvas, ctx, l, cw);
            return;
        }

        int w = Math.Min(72, cw - 2);
        int h = Math.Min(14, l.BodyH - 2);
        int left = l.ChatLeft + Math.Max(0, (cw - w) / 2);
        int top = l.BodyTop + Math.Max(1, (l.BodyH - h) / 2);
        int contentLeft = left + 2;
        int contentW = w - 4;
        string version = typeof(MainScreen).Assembly.GetName().Version?.ToString(3) ?? "7.0.0";

        DrawSoftCard(canvas, ctx, left, top, w, h, t["PanelBg"], t["Border"]);
        void CardRow(int offset, Action<LineBuilder> build)
        {
            int row = top + offset;
            if (row >= top + h - 1) return;
            var lb = new LineBuilder(contentW, t["PanelBg"]);
            build(lb);
            lb.Close();
            canvas.DrawRow(row, contentLeft, lb);
        }

        CardRow(1, lb =>
        {
            lb.Add(" " + g.Brand + "  CRUX ", t["Accent"], true, t["AccentBg"]);
            lb.Add("   v" + version, t["Faint"]);
        });
        CardRow(2, lb => lb.Add(" 本地推理 · 数据不出机器 · 流式输出", t["Muted"]));
        CardRow(4, lb => lb.Add(" " + new string('─', Math.Max(0, contentW - 2)), t["BorderSoft"]));
        CardRow(5, lb => lb.Add(" 开始对话", t["TextDim"], true));

        void ActionRow(int offset, string key, string desc)
        {
            CardRow(offset, lb =>
            {
                lb.Add("  " + TextWidth.Pad(key, 7) + " ", t["Text"], false, t["PanelAlt"]);
                lb.Add("  " + desc, t["Muted"]);
            });
        }
        ActionRow(6, "/", "命令菜单");
        ActionRow(7, "Ctrl+K", "命令面板");
        ActionRow(8, "Ctrl+E", "设置中心");
        ActionRow(9, "F2", "长文编辑器");

        string mode = ctx.Connection.Mode == "remote" ? "远程" : "本地";
        CardRow(11, lb => lb.Add(" 模型  " + ModelName(ses.ModelId), t["Faint"]));
        CardRow(12, lb => lb.Add(" " + mode + " · " + ctx.DisplayAddress(), t["Faint"]));
    }

    /// <summary>窄窗口或矮窗口下的空状态：不画卡片，只保留最短入口清单。</summary>
    private void DrawEmptyStateCompact(Canvas canvas, TuiContext ctx, Layout l, int cw)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        var ses = s.Current;
        if (ses == null) return;

        var lines = new List<(string Text, string Token, bool Bold)>
        {
            ("", "Muted", false),
            (g.Brand + "  Crux", "Accent", true),
            ("本地推理 · 数据不出机器", "Muted", false),
            ("", "Muted", false),
            ("/ 命令菜单   Ctrl+K 面板", "TextDim", false),
            ("Ctrl+E 设置   F2 长文", "TextDim", false),
            ("", "Muted", false),
            ("模型 " + ModelName(ses.ModelId), "Faint", false)
        };

        int h = lines.Count;
        int top = l.BodyTop + Math.Max(1, (l.BodyH - h) / 2 - 1);
        int width = Math.Min(cw, 52);
        int left = l.ChatLeft + Math.Max(0, (cw - width) / 2);
        for (int i = 0; i < h; i++)
        {
            int row = top + i;
            if (row >= l.BodyTop + l.BodyH) break;
            var item = lines[i];
            var lb = new LineBuilder(width, t["AppBg"]);
            lb.Add(TextWidth.Trim(item.Text, width), t[item.Token], item.Bold);
            lb.Close();
            canvas.DrawRow(row, left, lb);
        }
    }

    /// <summary>圆角软卡片：顶边带一小段冷色渐变，作为主界面的轻量视觉锚点。</summary>
    private static void DrawSoftCard(Canvas canvas, TuiContext ctx, int left, int top, int w, int h, Rgb bg, Rgb border) =>
        UiKit.SoftCard(canvas, ctx, new Rect(left, top, w, h), bg, border);

    private sealed class InputLine
    {
        public string Text;
        public int Start;
        public int End;
        public InputLine(string text, int start, int end) { Text = text; Start = start; End = end; }
    }

    /// <summary>
    /// 输入区：一张内嵌圆角卡片。顶部只放输入状态，正文按逻辑行横向滚动，
    /// 左右留出 1 列呼吸位，不再用整屏宽的硬边框把界面压满。
    /// </summary>
    private void DrawComposer(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        int w = l.ScreenW;
        int rows = Math.Clamp(l.ComposerRows, 1, 4);
        int left = 1;
        int boxW = Math.Max(20, w - 2);
        int right = left + boxW - 1;
        Rgb bg = t["PanelBg"];
        bool focused = s.Focus == "input";
        Rgb edge = focused ? t["AccentDeep"] : t["BorderSoft"];
        Rgb soft = t["Border"];
        string tl = g.Ascii ? "+" : "╭";
        string tr = g.Ascii ? "+" : "╮";
        string bl = g.Ascii ? "+" : "╰";
        string br = g.Ascii ? "+" : "╯";

        canvas.FillRect(left, l.ComposerTop, boxW, rows + 2, t["Text"], bg);

        string label;
        if (s.Generating)
        {
            string[] spinner = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
            string sp = spinner[s.SpinnerIdx % spinner.Length];
            double sec = s.StreamStart.HasValue ? Math.Max(0, (DateTimeOffset.Now - s.StreamStart.Value).TotalSeconds) : 0;
            string rate = s.TokensPerSec > 0 ? $" · {s.TokensPerSec:0.0} tok/s" : string.Empty;
            label = s.StreamChars == 0
                ? $"{sp} 等待模型响应 {sec:0.0}s"
                : $"{sp} 生成中 {sec:0.0}s{rate}";
        }
        else
        {
            int chars = s.Input.Length;
            int tokens = (int)(chars / 3.2);
            int totalLines = s.InputText.Replace("\r\n", "\n").Split('\n').Length;
            string lineInfo = totalLines > rows ? $" · {totalLines} 行" : string.Empty;
            label = chars > 0 ? $"{chars} 字{lineInfo} ≈ {tokens} token" : (s.Online ? "就绪" : "离线 · 可先输入");
        }

        var top = new LineBuilder(boxW, bg);
        top.Add(tl, edge);
        top.Add("─", soft);
        top.Add(" 输入 ", focused ? t["Text"] : t["TextDim"], true);
        int labelRoom = Math.Max(0, boxW - top.Used - 6);
        string shownLabel = TextWidth.Trim(label.Trim(), labelRoom);
        int labelBoxW = shownLabel.Length > 0 ? TextWidth.Of(shownLabel) + 2 : 0;
        int dash = Math.Max(0, boxW - top.Used - labelBoxW - 2);
        top.Add(new string('─', dash), soft);
        if (labelBoxW > 0)
            top.Add(" " + shownLabel + " ", s.Generating ? t["Warning"] : (!s.Online ? t["Warning"] : t["Faint"]));
        top.Add("─" + tr, edge);
        top.Close();
        canvas.DrawRow(l.ComposerTop, left, top);

        string text = s.InputText.Replace("\r\n", "\n");
        var all = SplitInputLines(text);
        int cursor = Math.Clamp(s.Cursor, 0, text.Length);
        int cursorRow = all.Count - 1;
        int localCaret = all[^1].End - all[^1].Start;
        for (int i = 0; i < all.Count; i++)
        {
            if (cursor <= all[i].End)
            {
                cursorRow = i;
                localCaret = Math.Max(0, cursor - all[i].Start);
                break;
            }
        }
        int winStart = all.Count > rows ? Math.Min(Math.Max(0, cursorRow - rows + 1), all.Count - rows) : 0;
        int winEnd = Math.Min(all.Count, winStart + rows);
        int innerW = boxW - 2;
        int prefixW = 3;
        int viewW = Math.Max(4, innerW - prefixW - 1);

        for (int i = winStart; i < winEnd; i++)
        {
            int row = l.ComposerInputTop + (i - winStart);
            var line = all[i];
            var lb = new LineBuilder(innerW, bg);
            bool active = focused && i == cursorRow;
            bool firstVisible = i == winStart;
            lb.Add(" " + (firstVisible ? g.VSoft : g.VThin) + " ",
                active ? t["Accent"] : t["BorderSoft"]);
            string shown;
            int caretCol = 0;
            if (active)
            {
                var vp = TextWidth.Viewport(line.Text, localCaret, viewW);
                shown = vp.Shown;
                caretCol = vp.CaretCol;
            }
            else
            {
                shown = TextWidth.Trim(line.Text, viewW);
            }
            if (s.Input.Length == 0 && i == 0)
            {
                lb.Add(" 输入消息…", t["Faint"]);
            }
            else
            {
                lb.Add(shown, focused ? t["Text"] : t["TextDim"]);
            }
            lb.Close();
            canvas.DrawRow(row, left + 1, lb);
            canvas.Put(row, left, '│', soft, bg);
            canvas.Put(row, right, '│', soft, bg);

            // 附件指示贴第一行行尾，和 PS 的 Badge 位置一致。
            if (i == 0 && s.PendingAttachment != null)
            {
                string tag = " " + g.Bullet + " " + TextWidth.Trim(s.PendingAttachment.Name, 22) + " ";
                int tw = Math.Min(innerW - 2, TextWidth.Of(tag));
                var att = new LineBuilder(tw, t["PanelAlt"]);
                att.Add(TextWidth.Trim(tag, tw), t["Gold"]);
                att.Close();
                canvas.DrawRow(row, right - tw - 1, att);
            }

            if (active)
            {
                int cc = Math.Clamp(left + 1 + prefixW + caretCol, left + 1, right - 1);
                // 反色块光标，不用系统光标，避免输入框和终端光标错位。
                canvas.Put(row, cc, g.Cursor[0], t["AppBg"], t["Accent"], true);
            }
        }

        var bottom = new LineBuilder(boxW, bg);
        bottom.Add(bl, edge);
        bottom.Add(new string('─', Math.Max(0, boxW - 2)), soft);
        bottom.Add(br, edge);
        bottom.Close();
        canvas.DrawRow(l.ComposerBottom, left, bottom);
    }

    /// <summary>只按换行拆分行，保留每行的字符偏移；长行由单行视口横向滚动，不自动折行。</summary>
    private static List<InputLine> SplitInputLines(string text)
    {
        var result = new List<InputLine>();
        string[] parts = (text ?? string.Empty).Split('\n');
        int offset = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            int start = offset;
            int end = offset + parts[i].Length;
            result.Add(new InputLine(parts[i], start, end));
            offset = end;
            if (i < parts.Length - 1) offset++;
        }
        if (result.Count == 0) result.Add(new InputLine(string.Empty, 0, 0));
        return result;
    }

    /// <summary>提示行：与 PS 一致，键名亮、说明暗；Toast 激活时整行替换为提示。</summary>
    private void DrawHints(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var s = ctx.State;
        Rgb bg = t["AppBg"];
        var lb = new LineBuilder(l.ScreenW, bg);

        if (s.ToastText != null)
        {
            var toast = s.Toast;
            string glyph = toast.Kind switch
            {
                ToastKind.Ok => "✓",
                ToastKind.Warn => "⚠",
                ToastKind.Error => "✗",
                _ => "·"
            };
            string token = toast.Kind switch
            {
                ToastKind.Ok => "Success",
                ToastKind.Warn => "Warning",
                ToastKind.Error => "Error",
                _ => "Info"
            };
            canvas.FillRect(0, l.HintRow, l.ScreenW, 1, t["Text"], t["PanelAlt"]);
            var toastLine = new LineBuilder(l.ScreenW, t["PanelAlt"]);
            toastLine.Add("  " + glyph + "  ", t[token], true);
            toastLine.Add(TextWidth.Trim(toast.Text, Math.Max(4, l.ScreenW - 8)), t[token]);
            toastLine.Close();
            canvas.DrawRow(l.HintRow, 0, toastLine);
            return;
        }

        string hints;
        if (s.Generating)
            hints = "可直接输入|Enter 排队发送|Ctrl+C/Esc 中断";
        else if (s.Focus == "sidebar")
            hints = "↑↓ 选择|Tab 切组|Enter 激活|Esc 返回输入";
        else if (s.InputText.StartsWith("/") && !s.InputText.Contains(' '))
            hints = "↑↓ 选择命令|Enter 打开|Tab 补全|Esc 关闭菜单";
        else if (s.Input.Length == 0)
            hints = "Enter 发送|Alt+Enter 换行|/ 菜单|Tab 侧栏|Ctrl+K 面板|Ctrl+E 设置|F2 编辑器";
        else
            hints = "Enter 发送|Alt+Enter 换行|↑↓ 历史|Ctrl+R 检索|Esc 清空";

        foreach (var h in hints.Split('|'))
        {
            string key = h;
            string desc = string.Empty;
            int space = h.IndexOf(' ');
            if (space > 0)
            {
                key = h.Substring(0, space);
                desc = h.Substring(space + 1);
            }
            int need = 2 + TextWidth.Of(key) + 2 + (desc.Length > 0 ? TextWidth.Of(desc) + 1 : 0);
            if (lb.Used + need > l.ScreenW - 2) break;
            lb.Add("  ", t["Text"]);
            lb.Add(" " + key + " ", t["Text"], false, t["PanelAlt"]);
            if (desc.Length > 0)
                lb.Add(" " + desc, t["Faint"]);
        }
        lb.Close();
        canvas.DrawRow(l.HintRow, 0, lb);
    }

    /// <summary>状态栏：模型 / 预设 / 工具 / 采样在左，上下文、主机与延迟在右，布局对齐 PS。</summary>
    private void DrawStatusBar(Canvas canvas, TuiContext ctx, Layout l)
    {
        var t = ctx.Theme;
        var g = ctx.Glyphs;
        var s = ctx.State;
        var ses = s.Current;
        Rgb bg = t["SurfaceAlt"];
        var lb = new LineBuilder(l.ScreenW, bg);

        lb.Add(" " + g.VSoft + " ", t["AccentDeep"]);
        lb.Add(ModelName(ses?.ModelId), t["Text"]);
        lb.Add(" " + g.Sep + " ", t["Faint"]);
        lb.Add(SamplingPresets.LabelOf(ses?.SamplingName ?? "custom"), t["Accent"]);
        lb.Add(" " + g.Sep + " ", t["Faint"]);
        lb.Add("工具:" + ToolSets.Label(ctx.EffectiveToolSet()), t["Muted"]);
        if (ctx.DebugActive)
        {
            lb.Add(" " + g.Sep + " ", t["Faint"]);
            lb.Add("调试模式", t["Error"], true);
            var last = ctx.Debug.LastRun;
            if (last != null) lb.Add($" {last.Passed}/{last.Total}", last.Failed == 0 ? t["Success"] : t["Warning"]);
            else if (ctx.Debug.Busy) lb.Add(" 运行中", t["Warning"]);
        }
        var sv = ses?.Sampling;
        if (sv != null)
            lb.Add($"  temp {sv.Temp:0.00}  top_p {sv.TopP:0.00}  top_k {sv.TopK}", t["Muted"]);

        int pct = s.ContextLimit > 0 ? (int)Math.Round(s.ContextUsed * 100.0 / s.ContextLimit) : 0;
        var right = new List<(string Text, string Token)>
        {
            ("上下文 " + pct + "%", pct >= 85 ? "Error" : pct >= 60 ? "Warning" : "Muted")
        };
        var sys = SysMetrics.Cached();
        if (sys.CpuPercent >= 0)
            right.Add(("CPU " + sys.CpuPercent + "%", sys.CpuPercent >= 80 ? "Error" : sys.CpuPercent >= 50 ? "Warning" : "Muted"));
        if (sys.TotalGb > 0)
            right.Add(($"RAM {sys.UsedGb:0.0}/{sys.TotalGb:0.0}G", sys.UsedGb / sys.TotalGb >= 0.85 ? "Error" : sys.UsedGb / sys.TotalGb >= 0.65 ? "Warning" : "Muted"));
        if (s.LastTtftMs > 0) right.Add(($"首字 {s.LastTtftMs}ms", "Muted"));
        if (s.TokensPerSec > 0) right.Add(($"{s.TokensPerSec:0.0} tok/s", "Muted"));
        if (s.LatencyMs > 0) right.Add(($"ping {s.LatencyMs}ms", "Muted"));
        right.Add((DateTime.Now.ToString("HH:mm"), "Faint"));

        int need = right.Sum(r => TextWidth.Of(r.Text) + 3);
        while (right.Count > 1 && lb.Used + need + 1 > l.ScreenW)
        {
            need -= TextWidth.Of(right[0].Text) + 3;
            right.RemoveAt(0);
        }
        int pad = l.ScreenW - lb.Used - need;
        if (pad > 0) lb.Pad(pad);
        foreach (var r in right)
        {
            lb.Add(" " + g.Sep + " ", t["Faint"]);
            lb.Add(r.Text, t[r.Token]);
        }
        lb.Pad(1);
        lb.Close();
        canvas.DrawRow(l.StatusRow, 0, lb);
    }
}
