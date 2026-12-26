using Crux.App;
using Crux.Core;
using Crux.Input;
using Crux.Models;

namespace Crux.Ui.Overlays;

/// <summary>
/// 命令面板：Ctrl+K 打开动作表，`/` 打开斜杠命令列表。
/// 输入即按名称/说明/别名过滤并按 4.7.1 打分排序；空 query 显示全部分类分组。
/// </summary>
public sealed class CommandPaletteOverlay : Overlay
{
    public enum Mode
    {
        Actions,
        Commands
    }

    private sealed class Row
    {
        public string Header;
        public string Label;
        public string Hint;
        public string Right;
        public Action Run;
        public bool IsHeader => Header != null;
    }

    private readonly Mode _mode;
    private readonly System.Text.StringBuilder _query = new();
    private List<Row> _rows = new();
    private int _selected;

    public CommandPaletteOverlay(Mode mode = Mode.Actions)
    {
        _mode = mode;
    }

    public override string Title => _mode == Mode.Actions ? "命令面板" : "斜杠命令";
    public override string TitleRight => _rows.Count(r => !r.IsHeader) + " 项";
    public override string Hint => "↑↓ 选择 · Enter 执行 · Esc 关闭 · 退格删除 · 设置请用 Ctrl+E";

    public override void OnOpen(TuiContext ctx) => Rebuild(ctx);

    private void Rebuild(TuiContext ctx)
    {
        string q = _query.ToString().Trim();
        var rows = new List<Row>();

        if (_mode == Mode.Actions)
        {
            var actions = ActionTable.Search(q);
            if (q.Length == 0)
            {
                foreach (var group in actions.GroupBy(a => a.Category))
                {
                    rows.Add(new Row { Header = group.Key });
                    foreach (var a in group)
                        rows.Add(new Row { Label = a.Name, Hint = a.Description, Right = a.Shortcut, Run = () => a.Run(ctx) });
                }
            }
            else
            {
                foreach (var a in actions)
                    rows.Add(new Row { Label = a.Name, Hint = a.Description, Right = a.Shortcut, Run = () => a.Run(ctx) });
            }
        }
        else
        {
            var commands = SlashCommands.All
                .Where(c => q.Length == 0
                            || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                            || c.Summary.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (q.Length == 0)
            {
                foreach (var group in commands.GroupBy(c => c.Category))
                {
                    rows.Add(new Row { Header = group.Key });
                    foreach (var c in group)
                        rows.Add(new Row
                        {
                            Label = c.Syntax,
                            Hint = c.Summary,
                            Right = c.Persists ? "落盘" : null,
                            Run = () => ctx.State.SetInput(InsertText(c))
                        });
                }
            }
            else
            {
                foreach (var c in commands)
                    rows.Add(new Row
                    {
                        Label = c.Syntax,
                        Hint = c.Summary,
                        Right = c.Persists ? "落盘" : null,
                        Run = () => ctx.State.SetInput(InsertText(c))
                    });
            }
        }

        _rows = rows;
        // 选中项必须落在首个可选行：空 query 时首行是分类标题(IsHeader)，
        // 若不规整，打开面板后直接按 Enter 会毫无反应，上下键起点也错位。
        if (_selected < 0 || _selected >= _rows.Count || (_rows.Count > 0 && _rows[_selected].IsHeader))
        {
            _selected = _rows.FindIndex(r => !r.IsHeader);
            if (_selected < 0) _selected = 0;
        }
    }

    /// <summary>
    /// 选中命令后回填到输入框的文本：带子命令的（/t run &lt;用例&gt;）回填到占位符之前，
    /// 普通命令只回填命令名，用户接着写参数。
    /// </summary>
    private static string InsertText(SlashCommandDef def)
    {
        string syntax = def.Syntax ?? string.Empty;
        int mark = syntax.IndexOf('<');
        if (mark > 0) return syntax.Substring(0, mark).TrimEnd() + " ";
        return syntax.Split(' ')[0] + " ";
    }

    private int NextSelectable(int from, int dir)
    {
        int i = from;
        for (int step = 0; step < _rows.Count; step++)
        {
            i += dir;
            if (i < 0) i = _rows.Count - 1;
            if (i >= _rows.Count) i = 0;
            if (!_rows[i].IsHeader) return i;
        }
        return from;
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        int height = Math.Min(ctx.Term.Height - 6, Math.Max(12, _rows.Count + 9));
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 80, height);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        canvas.FillRect(content.Left, content.Top, content.Width, 1, t["Text"], t["PanelAlt"]);
        var input = new LineBuilder(content.Width, t["PanelAlt"]);
        input.Add(" 搜索 ", t["Muted"]);
        string q = _query.ToString();
        input.Add(q.Length == 0 ? (_mode == Mode.Actions ? "输入动作名 / 别名 / 说明" : "输入命令名") : q, q.Length == 0 ? t["Faint"] : t["Text"]);
        input.Add(ctx.Glyphs.Cursor, t["Accent"]);
        input.Close();
        canvas.DrawRow(content.Top, content.Left, input);

        var listRect = new Rect(content.Left, content.Top + 2, content.Width, content.Height - 4);
        var window = ListWindow.Compute(_selected, _rows.Count, Math.Max(1, listRect.Height));
        for (int i = 0; i < window.Visible; i++)
        {
            int idx = window.Start + i;
            if (idx >= _rows.Count) break;
            var row = _rows[idx];
            int screenRow = listRect.Top + i;

            if (row.IsHeader)
            {
                canvas.FillRect(listRect.Left, screenRow, listRect.Width, 1, t["Muted"], t["PanelBg"]);
                var hb = new LineBuilder(listRect.Width, t["PanelBg"]);
                hb.Add(" " + row.Header, t["Accent"], true);
                hb.Close();
                canvas.DrawRow(screenRow, listRect.Left, hb);
                continue;
            }

            bool sel = idx == _selected;
            var lb = new LineBuilder(listRect.Width, sel ? t["AccentBg"] : t["PanelBg"]);
            lb.Add(" ", t["Text"]);
            lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
            lb.Add(TextWidth.Pad(TextWidth.Trim(row.Label, 30), 30), sel ? t["Text"] : t["TextDim"], sel);
            int rightWidth = string.IsNullOrEmpty(row.Right) ? 0 : TextWidth.Of(row.Right) + 1;
            int hintRoom = listRect.Width - lb.Used - rightWidth - 2;
            if (hintRoom > 6) lb.Add(TextWidth.Trim(row.Hint ?? string.Empty, hintRoom), t["Muted"]);
            if (!string.IsNullOrEmpty(row.Right)) lb.Add(" " + row.Right, t["Faint"]);
            lb.Close();
            canvas.DrawRow(screenRow, listRect.Left, lb);
        }

        if (_rows.Count == 0) DrawEmpty(canvas, ctx, listRect, "无匹配项");
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                _selected = NextSelectable(_selected, -1);
                return OverlayResult.None;
            case ConsoleKey.DownArrow:
                _selected = NextSelectable(_selected, 1);
                return OverlayResult.None;
            case ConsoleKey.PageUp:
                _selected = Math.Max(0, _selected - Math.Max(1, Bounds.Height - 10));
                if (_rows.Count > 0 && _rows[_selected].IsHeader) _selected = NextSelectable(_selected, 1);
                return OverlayResult.None;
            case ConsoleKey.PageDown:
                _selected = Math.Min(_rows.Count - 1, _selected + Math.Max(1, Bounds.Height - 10));
                if (_rows.Count > 0 && _rows[_selected].IsHeader) _selected = NextSelectable(_selected, 1);
                return OverlayResult.None;
            case ConsoleKey.Enter:
                if (_selected >= 0 && _selected < _rows.Count && !_rows[_selected].IsHeader)
                {
                    var run = _rows[_selected].Run;
                    ctx.Ui.CloseTop();
                    run?.Invoke();
                    return OverlayResult.None;
                }
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
            case ConsoleKey.Backspace:
                if (_query.Length > 0) TextCursor.RemoveLast(_query);
                Rebuild(ctx);
                ResetSelection();
                return OverlayResult.None;
        }
        if (!char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            _query.Append(key.KeyChar);
            Rebuild(ctx);
            ResetSelection();
        }
        return OverlayResult.None;
    }

    /// <summary>查询变化后选中第一条可执行项；空列表时为 0，避免旧下标越界导致 Enter 无反应。</summary>
    private void ResetSelection()
    {
        _selected = _rows.FindIndex(r => !r.IsHeader);
        if (_selected < 0) _selected = 0;
    }
}
