using Crux.App;
using Crux.Core;
using Crux.Intel;
using Crux.Models;

namespace Crux.Ui.Overlays;

/// <summary>
/// 首次运行向导：① 主题（实时预览）② 端点 ③ Auto / RAG / 事实锚定三开关。
/// 每步 Esc 回退上一步；完成后写入 settings.json；Ctrl+Q 退出且不落盘。
/// </summary>
public sealed class FirstRunWizard : Overlay
{
    private int _step;
    private int _themeIndex;
    private int _endpointIndex;
    private int _toggleIndex;
    private bool _auto;
    private bool _rag;
    private bool _ground;
    private readonly Action<bool> _onFinish;

    public FirstRunWizard(Action<bool> onFinish)
    {
        _onFinish = onFinish;
    }

    public override string Title => "首次运行设置";
    /// <summary>向导占满整屏信息、没有需要对照的底图，压暗只会让首启画面发灰，故不压暗。</summary>
    public override bool DimBackdrop => false;
    public override string TitleRight => $"第 {_step + 1}/3 步";
    public override string Hint => _step == 0 ? "Esc 退出 · Enter 下一步" : "Esc 上一步 · Enter 下一步 · Ctrl+Q 退出不保存";

    public override void OnOpen(TuiContext ctx)
    {
        _themeIndex = ThemeCatalog.Order.ToList().IndexOf(ThemeCatalog.Resolve(ctx.State.ThemeName).Key);
        if (_themeIndex < 0) _themeIndex = 0;
        // 初始状态取当前配置。以前这里一律从默认值起步，用 -ResetSetup 重跑向导一路回车，
        // 会把远程端点静默改回本地，并把已经开启的 Auto / RAG / 事实锚定全部关掉。
        _endpointIndex = EndpointIndexOf(ctx.Connection.Mode);
        _auto = ctx.Auto.Enabled;
        _rag = ctx.Rag.State.Enabled;
        _ground = ctx.Ground.State.Enabled;
    }

    /// <summary>连接模式到端点页下标的映射：0=内置可选端点，1=远程 API。</summary>
    public static int EndpointIndexOf(string mode) =>
        string.Equals(mode, "remote", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 72, 18);
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;

        string[] steps = { "主题", "端点", "智能开关" };
        var head = new LineBuilder(content.Width, t["PanelBg"]);
        head.Add("  ", t["Text"]);
        for (int i = 0; i < steps.Length; i++)
        {
            bool active = i == _step;
            head.Add(active ? $"[{steps[i]}]" : $" {steps[i]} ", active ? t["Accent"] : t["Faint"], active);
            head.Add("  ", t["Text"]);
        }
        head.Close();
        canvas.DrawRow(content.Top, content.Left, head);

        switch (_step)
        {
            case 0:
                var themes = ThemeCatalog.All.ToList();
                for (int i = 0; i < themes.Count; i++)
                {
                    bool sel = i == _themeIndex;
                    var lb = new LineBuilder(content.Width, sel ? t["AccentBg"] : t["PanelBg"]);
                    lb.Add(" ", t["Text"]);
                    lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
                    lb.Add("██", themes[i]["Accent"], true);
                    lb.Add("  " + TextWidth.Pad(themes[i].Label, 12), sel ? t["Text"] : t["TextDim"], sel);
                    lb.Add(themes[i].Description, t["Muted"]);
                    lb.Close();
                    canvas.DrawRow(content.Top + 2 + i, content.Left, lb);
                }
                break;

            case 1:
                string[] options =
                {
                    "内置可选端点（默认 http://127.0.0.1:8080）",
                    "远程 API（稍后可在连接面板填写地址与密钥）"
                };
                for (int i = 0; i < options.Length; i++)
                {
                    bool sel = i == _endpointIndex;
                    var lb = new LineBuilder(content.Width, sel ? t["AccentBg"] : t["PanelBg"]);
                    lb.Add(" ", t["Text"]);
                    lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
                    lb.Add(options[i], sel ? t["Text"] : t["TextDim"], sel);
                    lb.Close();
                    canvas.DrawRow(content.Top + 2 + i, content.Left, lb);
                }
                canvas.Text(content.Top + 5, content.Left + 2, "Crux不启动端点，只连接已存在的 OpenAI 兼容服务。", t["Faint"], t["PanelBg"], false, content.Width - 4);
                break;

            default:
                var toggles = new (string Label, bool Value, string Hint)[]
                {
                    ("自动路由 Auto", _auto, "按任务信号选择模型与参数"),
                    ("RAG 检索增强", _rag, "需要嵌入模型；未配置时无法开启"),
                    ("事实锚定", _ground, "SQL + 向量双通道约束回答")
                };
                for (int i = 0; i < toggles.Length; i++)
                {
                    bool sel = i == _toggleIndex;
                    var lb = new LineBuilder(content.Width, sel ? t["AccentBg"] : t["PanelBg"]);
                    lb.Add(" ", t["Text"]);
                    lb.Add(sel ? "› " : "  ", sel ? t["Accent"] : t["Muted"], sel);
                    lb.Add(TextWidth.Pad(toggles[i].Label, 16), sel ? t["Text"] : t["TextDim"], sel);
                    lb.Add(toggles[i].Value ? "开启" : "关闭", toggles[i].Value ? t["Success"] : t["Muted"]);
                    lb.Add("   " + toggles[i].Hint, t["Faint"]);
                    lb.Close();
                    canvas.DrawRow(content.Top + 2 + i, content.Left, lb);
                }
                canvas.Text(content.Top + 6, content.Left + 2, "Enter 在最后一步完成并写入 settings.json", t["Faint"], t["PanelBg"], false, content.Width - 4);
                break;
        }
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        var themes = ThemeCatalog.All.ToList();
        switch (key.Key)
        {
            case ConsoleKey.Q when (key.Modifiers & ConsoleModifiers.Control) != 0:
                _onFinish?.Invoke(false);
                return OverlayResult.ExitApp;
            case ConsoleKey.UpArrow:
            case ConsoleKey.LeftArrow:
                Move(-1, ctx, themes);
                return OverlayResult.None;
            case ConsoleKey.DownArrow:
            case ConsoleKey.RightArrow:
                Move(1, ctx, themes);
                return OverlayResult.None;
            case ConsoleKey.Escape:
                if (_step == 0)
                {
                    _onFinish?.Invoke(false);
                    return OverlayResult.ExitApp;
                }
                _step--;
                return OverlayResult.None;
            case ConsoleKey.Enter:
            case ConsoleKey.Tab:
                if (_step < 2)
                {
                    _step++;
                    return OverlayResult.None;
                }
                Apply(ctx);
                _onFinish?.Invoke(true);
                return OverlayResult.CloseAndRepaint;
            case ConsoleKey.Spacebar:
                ToggleCurrent();
                return OverlayResult.None;
        }
        return OverlayResult.None;
    }

    private void Move(int dir, TuiContext ctx, List<Theme> themes)
    {
        switch (_step)
        {
            case 0:
                _themeIndex = (_themeIndex + dir + themes.Count) % themes.Count;
                ctx.Ui.SetTheme(themes[_themeIndex].Key);
                break;
            case 1:
                _endpointIndex = Math.Clamp(_endpointIndex + dir, 0, 1);
                break;
            default:
                _toggleIndex = Math.Clamp(_toggleIndex + dir, 0, 2);
                break;
        }
    }

    private void ToggleCurrent()
    {
        if (_step == 0) return;
        if (_step == 1)
        {
            _endpointIndex = _endpointIndex == 0 ? 1 : 0;
            return;
        }
        switch (_toggleIndex)
        {
            case 0: _auto = !_auto; break;
            case 1: _rag = !_rag; break;
            default: _ground = !_ground; break;
        }
    }

    /// <summary>
    /// 把向导里的 RAG 开关意图落到服务上：失败时明确保证关闭并带回原因，
    /// 供 Apply 在“设置已保存”提示里保留警告，避免警告被随后一条 Ok 覆盖。
    /// </summary>
    internal static (bool Enabled, string Warning) ResolveRagChoice(RagService rag, bool want)
    {
        if (rag == null) return (false, "检索服务不可用");
        if (!want)
        {
            rag.State.Enabled = false;
            return (false, null);
        }
        if (rag.TryEnable(out string reason)) return (true, null);
        rag.State.Enabled = false;
        return (false, string.IsNullOrWhiteSpace(reason) ? "嵌入模型未配置" : reason);
    }

    private void Apply(TuiContext ctx)
    {
        var themes = ThemeCatalog.All.ToList();
        ctx.Ui.SetTheme(themes[_themeIndex].Key);
        ctx.Settings.ThemeName = themes[_themeIndex].Key;
        var conn = ctx.State.Current?.Connection;
        if (conn != null)
        {
            conn.Mode = _endpointIndex == 0 ? "local" : "remote";
            if (ctx.State.Current != null) ctx.SessionSvc.Save(ctx.State.Current);
        }
        ctx.Auto.Enabled = _auto;
        ctx.Settings.AutoEnabled = _auto;
        ctx.Settings.Auto = ctx.Auto.Preferences;
        var (ragEnabled, ragWarning) = ResolveRagChoice(ctx.Rag, _rag);
        _rag = ragEnabled;
        ctx.Rag.State.Enabled = ragEnabled;
        ctx.Ground.State.Enabled = _ground;
        ctx.Settings.Rag = ctx.Rag.State;
        ctx.Settings.Ground = ctx.Ground.State;
        ctx.SettingsService.Save();
        if (ragWarning != null)
            ctx.ShowToast("设置已保存，但 RAG 未开启：" + ragWarning, ToastKind.Warn);
        else
            ctx.ShowToast("设置已保存", ToastKind.Ok);
    }
}
