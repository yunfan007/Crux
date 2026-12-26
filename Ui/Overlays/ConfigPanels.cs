using System.Diagnostics;
using Crux.Api;
using Crux.App;
using Crux.Core;
using Crux.Models;
using Crux.Services;

namespace Crux.Ui.Overlays;

/// <summary>
/// 采样参数面板：字段顺序 preset、temp、topP、topK、minP、repeatPenalty、maxTokens、
/// sysPrompt、model、connection。←→ 调值、Enter 编辑或跳转，退出时写回会话并落盘。
/// </summary>
public sealed class SamplingOverlay : Overlay
{
    private enum Kind { Preset, Number, Decimal, Text, Action }

    private sealed class Field
    {
        public string Id;
        public string Label;
        public Kind Kind;
        public Func<string> Value;
        public Action<int> Adjust;
        public Action Edit;
        public string Hint;
    }

    private readonly List<Field> _fields = new();
    private SamplingSettings _sampling;
    private string _samplingName;
    private string _systemPrompt;
    private int _selected;

    public override string Title => "采样与参数";
    public override string TitleRight => _samplingName == "custom" ? "自定义" : SamplingPresets.LabelOf(_samplingName);
    public override string Hint => "↑↓ 选字段 · Tab 切换 · ←→ 调值 · Enter 编辑 · Esc 保存并返回";

    private TuiContext _ctx;

    public override void OnOpen(TuiContext ctx)
    {
        _ctx = ctx;
        var session = ctx.State.Current;
        var source = session?.Sampling ?? new SamplingSettings();
        _sampling = source.Clone();
        _samplingName = session?.SamplingName ?? "balanced";
        _systemPrompt = session?.SystemPrompt ?? string.Empty;
        BuildFields(ctx);
    }

    private void BuildFields(TuiContext ctx)
    {
        _fields.Clear();
        _fields.Add(new Field
        {
            Id = "preset",
            Label = "预设",
            Kind = Kind.Preset,
            Value = () => SamplingPresets.LabelOf(_samplingName),
            Adjust = dir => ApplyPreset(dir),
            Hint = "快速 / 均衡 / 创意 / 精确；←→ 循环切换"
        });
        _fields.Add(new Field
        {
            Id = "temp",
            Label = "温度",
            Kind = Kind.Decimal,
            Value = () => NumberText.Format(_sampling.Temp),
            Adjust = dir => { _sampling.Temp = Math.Clamp(Math.Round(_sampling.Temp + dir * 0.05, 2), 0, 2); RecomputeName(); },
            Edit = () => Prompt(ctx, "温度", NumberText.Format(_sampling.Temp), v => { _sampling.Temp = Math.Clamp(v, 0, 2); RecomputeName(); }),
            Hint = "0–2，步长 0.05；越高越发散"
        });
        _fields.Add(new Field
        {
            Id = "topP",
            Label = "Top-P",
            Kind = Kind.Decimal,
            Value = () => NumberText.Format(_sampling.TopP),
            Adjust = dir => { _sampling.TopP = Math.Clamp(Math.Round(_sampling.TopP + dir * 0.01, 2), 0, 1); RecomputeName(); },
            Edit = () => Prompt(ctx, "Top-P", NumberText.Format(_sampling.TopP), v => { _sampling.TopP = Math.Clamp(v, 0, 1); RecomputeName(); }),
            Hint = "0–1，步长 0.01"
        });
        _fields.Add(new Field
        {
            Id = "topK",
            Label = "Top-K",
            Kind = Kind.Number,
            Value = () => _sampling.TopK.ToString(),
            Adjust = dir => { _sampling.TopK = Math.Clamp(_sampling.TopK + dir, 0, 200); RecomputeName(); },
            Edit = () => Prompt(ctx, "Top-K", _sampling.TopK.ToString(), v => { _sampling.TopK = (int)Math.Clamp(v, 0, 200); RecomputeName(); }),
            Hint = "0–200，0=不限"
        });
        _fields.Add(new Field
        {
            Id = "minP",
            Label = "Min-P",
            Kind = Kind.Decimal,
            Value = () => NumberText.Format(_sampling.MinP),
            Adjust = dir => { _sampling.MinP = Math.Clamp(Math.Round(_sampling.MinP + dir * 0.01, 2), 0, 0.5); RecomputeName(); },
            Edit = () => Prompt(ctx, "Min-P", NumberText.Format(_sampling.MinP), v => { _sampling.MinP = Math.Clamp(v, 0, 0.5); RecomputeName(); }),
            Hint = "0–0.5，步长 0.01"
        });
        _fields.Add(new Field
        {
            Id = "repeat",
            Label = "重复惩罚",
            Kind = Kind.Decimal,
            Value = () => NumberText.Format(_sampling.RepeatPenalty),
            Adjust = dir => { _sampling.RepeatPenalty = Math.Clamp(Math.Round(_sampling.RepeatPenalty + dir * 0.01, 2), 1, 2); RecomputeName(); },
            Edit = () => Prompt(ctx, "重复惩罚", NumberText.Format(_sampling.RepeatPenalty), v => { _sampling.RepeatPenalty = Math.Clamp(v, 1, 2); RecomputeName(); }),
            Hint = "1–2，1.0=关闭"
        });
        _fields.Add(new Field
        {
            Id = "maxTokens",
            Label = "最大 Token",
            Kind = Kind.Number,
            Value = () => _sampling.MaxTokens <= 0 ? "不限" : _sampling.MaxTokens.ToString(),
            Adjust = dir => { _sampling.MaxTokens = Math.Clamp(_sampling.MaxTokens + dir * 128, -1, 8192); RecomputeName(); },
            Edit = () => Prompt(ctx, "最大 Token", _sampling.MaxTokens.ToString(), v => { _sampling.MaxTokens = (int)Math.Clamp(v, -1, 8192); RecomputeName(); }),
            Hint = "-1–8192，-1=不限，步长 128"
        });
        _fields.Add(new Field
        {
            Id = "sysPrompt",
            Label = "系统提示词",
            Kind = Kind.Action,
            Value = () => string.IsNullOrWhiteSpace(_systemPrompt) ? "（空）" : TextWidth.Trim(TextWidth.SingleLine(_systemPrompt), 30),
            Edit = () => ctx.Ui.Open(new PromptOverlay("系统提示词", "系统提示词", _systemPrompt, "留空表示不设置", text =>
            {
                if (text == null) return;
                _systemPrompt = text;
            })),
            Hint = "AI 的角色与行为准则"
        });
        _fields.Add(new Field
        {
            Id = "model",
            Label = "当前模型",
            Kind = Kind.Action,
            Value = () => ctx.State.Current?.ModelId ?? "Auto",
            Edit = () => ctx.Ui.Open(new ModelPickerOverlay(ctx)),
            Hint = "从模型清单选一个；可设 Auto"
        });
        _fields.Add(new Field
        {
            Id = "connection",
            Label = "连接与 API",
            Kind = Kind.Action,
            Value = () => ctx.Connection.ModeLabel,
            Edit = () => ctx.Ui.Open(new ConnectionOverlay()),
            Hint = "端点/地址/密钥/思考模式/超时"
        });
    }

    private void Prompt(TuiContext ctx, string title, string initial, Action<double> apply)
    {
        ctx.Ui.Open(new PromptOverlay(title, title, initial, "回车确认", text =>
        {
            if (NumberText.TryParseFinite(text, out double v)) apply(v);
        }, numeric: true));
    }

    private void ApplyPreset(int dir)
    {
        var keys = SamplingPresets.All.Select(p => p.Key).ToList();
        int idx = keys.IndexOf(_samplingName);
        if (idx < 0) idx = 1;
        idx = (idx + dir + keys.Count) % keys.Count;
        var preset = SamplingPresets.Get(keys[idx]);
        var settings = SamplingPresets.ToSettings(preset);
        _sampling.Temp = settings.Temp;
        _sampling.TopP = settings.TopP;
        _sampling.TopK = settings.TopK;
        _sampling.MinP = settings.MinP;
        _sampling.RepeatPenalty = settings.RepeatPenalty;
        _sampling.MaxTokens = settings.MaxTokens;
        _samplingName = preset.Key;
    }

    private void RecomputeName()
    {
        _samplingName = SamplingPresets.NameOf(_sampling, out _);
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 80, Math.Min(ctx.Term.Height - 2, _fields.Count + 8));
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        for (int i = 0; i < _fields.Count && i < content.Height - 2; i++)
        {
            var f = _fields[i];
            PanelPainter.DrawListRow(canvas, Bounds, content.Top + i, i == _selected, f.Label, f.Value(), 14, t, ctx.Glyphs);
        }
        string hint = _fields[Math.Clamp(_selected, 0, _fields.Count - 1)].Hint;
        canvas.Text(content.Top + content.Height - 1, content.Left + 1, TextWidth.Trim(hint, content.Width - 2), t["Faint"], t["PanelBg"], false, content.Width - 2);
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        int index = _selected;
        if (HandleListKey(key, ref index, _fields.Count, Math.Max(1, Bounds.Height - 10)))
        {
            _selected = index;
            return OverlayResult.None;
        }
        var field = _fields[Math.Clamp(_selected, 0, _fields.Count - 1)];

        if (key.Key == ConsoleKey.Tab)
        {
            int dir = (key.Modifiers & ConsoleModifiers.Shift) != 0 ? -1 : 1;
            _selected = (_selected + dir + _fields.Count) % _fields.Count;
            return OverlayResult.None;
        }

        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                field.Adjust?.Invoke(-1);
                return OverlayResult.None;
            case ConsoleKey.RightArrow:
                field.Adjust?.Invoke(1);
                return OverlayResult.None;
            case ConsoleKey.Enter:
                field.Edit?.Invoke();
                return OverlayResult.None;
            case ConsoleKey.Escape:
                Commit(ctx);
                return OverlayResult.CloseAndRepaint;
        }
        return OverlayResult.None;
    }

    private void Commit(TuiContext ctx)
    {
        var session = ctx.State.Current;
        if (session == null) return;
        session.Sampling = _sampling;
        session.SamplingName = _samplingName;
        session.SystemPrompt = _systemPrompt;
        ctx.SessionSvc.Save(session);
        ctx.ShowToast($"采样已保存：{SamplingPresets.LabelOf(_samplingName)}", ToastKind.Ok);
    }
}

/// <summary>连接与 API 面板：12 字段、改动即时保存、JSON 校验与数值钳制。</summary>
public sealed class ConnectionOverlay : Overlay
{
    private enum Kind { Cycle, Text, Number, Model, Action }

    private sealed class Field
    {
        public string Id;
        public string Label;
        public Kind Kind;
        public Func<string> Display;
        public Action<int> Cycle;
        public Action Edit;
    }

    private readonly List<Field> _fields = new();
    private int _selected;
    private TuiContext _ctx;

    public override string Title => "连接与 API";
    public override string TitleRight => "改动即时保存";
    public override string Hint => "↑↓ 切换 · Enter 编辑 · T 测试 · R 拉取 · Esc 关闭";

    public override void OnOpen(TuiContext ctx)
    {
        _ctx = ctx;
        Build(ctx);
    }

    private void Build(TuiContext ctx)
    {
        _fields.Clear();
        var conn = ctx.Connection;
        _fields.Add(new Field
        {
            Id = "mode", Label = "模式", Kind = Kind.Cycle,
            Display = () => conn.Mode == "remote" ? "‹ 远程 API ›" : "‹ 内置可选端点 ›",
            Cycle = dir => { conn.Mode = conn.Mode == "remote" ? "local" : "remote"; Save(ctx); }
        });
        _fields.Add(new Field
        {
            Id = "baseUrl", Label = "API 地址", Kind = Kind.Text,
            Display = () => conn.Mode == "local"
                ? $"自动 · {ctx.Endpoints.DisplayAddress(conn, ctx.Launch.Port)}"
                : (string.IsNullOrWhiteSpace(conn.BaseUrl) ? "（必填）https://api.example.com/v1" : TextWidth.Trim(conn.BaseUrl, 46)),
            Edit = () => ctx.Ui.Open(new PromptOverlay("API 地址", "远程地址", conn.BaseUrl, "OpenAI 兼容根地址，需包含 /v1", text =>
            {
                if (text == null) return;
                conn.BaseUrl = text.Trim().TrimEnd('/');
                Save(ctx);
            }))
        });
        _fields.Add(new Field
        {
            Id = "apiKey", Label = "API Key", Kind = Kind.Text,
            Display = () => EndpointResolver.MaskKey(ctx.Endpoints.ResolveKey(conn)),
            Edit = () => ctx.Ui.Open(new PromptOverlay("API Key", "密钥", conn.ApiKey, "留空则读取 LLAMA_TUI_API_KEY / OPENAI_API_KEY", text =>
            {
                if (text == null) return;
                conn.ApiKey = text.Trim();
                Save(ctx);
            }))
        });
        _fields.Add(new Field
        {
            Id = "model", Label = "模型", Kind = Kind.Model,
            Display = () => string.IsNullOrWhiteSpace(ctx.State.Current?.ModelId) ? "（未选）" : ctx.State.Current.ModelId,
            Edit = () => ctx.Ui.Open(new ModelPickerOverlay(ctx))
        });
        _fields.Add(new Field
        {
            Id = "thinking", Label = "思考模式", Kind = Kind.Cycle,
            Display = () => $"‹ {ThinkingModes.Label(conn.Thinking)} ›",
            Cycle = dir => { conn.Thinking = ThinkingModes.Next(conn.Thinking); Save(ctx); }
        });
        _fields.Add(new Field
        {
            Id = "localPort", Label = "本地端口", Kind = Kind.Number,
            Display = () => conn.LocalPort <= 0 ? "自动" : conn.LocalPort.ToString(),
            Edit = () => ctx.Ui.Open(new PromptOverlay("本地端口", "端口", conn.LocalPort.ToString(), "0=自动；常用 8080/8081", text =>
            {
                if (!NumberText.TryParseInt(text, out int v)) return;
                conn.LocalPort = Math.Clamp(v, 0, 65535);
                Save(ctx);
            }, numeric: true))
        });
        _fields.Add(new Field
        {
            Id = "timeout", Label = "超时", Kind = Kind.Number,
            Display = () => $"{conn.TimeoutMin} 分",
            Edit = () => ctx.Ui.Open(new PromptOverlay("超时", "分钟", conn.TimeoutMin.ToString(), "1–240", text =>
            {
                if (!NumberText.TryParseInt(text, out int v)) return;
                conn.TimeoutMin = Math.Clamp(v, 1, 240);
                Save(ctx);
            }, numeric: true))
        });
        _fields.Add(new Field
        {
            Id = "extraJson", Label = "额外 JSON", Kind = Kind.Text,
            Display = () => string.IsNullOrWhiteSpace(conn.ExtraJson) ? "（空）" : TextWidth.Trim(TextWidth.SingleLine(conn.ExtraJson), 44),
            Edit = () => ctx.Ui.Open(new PromptOverlay("额外 JSON", "请求体附加字段", conn.ExtraJson, "例如 {\"reasoning_effort\":\"high\"}", text =>
            {
                if (text == null) return;
                if (!ChatClient.IsValidJson(text))
                {
                    ctx.ShowToast("JSON 不合法，未保存", ToastKind.Error);
                    return;
                }
                conn.ExtraJson = text.Trim();
                Save(ctx);
            }))
        });
        _fields.Add(new Field
        {
            Id = "toolSet", Label = "工具集", Kind = Kind.Cycle,
            Display = () => ToolSets.Label(ctx.EffectiveToolSet()),
            Cycle = dir => { conn.ToolSet = ToolSets.Next(conn.ToolSet); if (ctx.State.Current != null) ctx.State.Current.ToolSet = conn.ToolSet; Save(ctx); }
        });
        _fields.Add(new Field
        {
            Id = "toolPolicy", Label = "工具确认", Kind = Kind.Cycle,
            Display = () => ToolPolicies.Label(conn.ToolPolicy),
            Cycle = dir => { conn.ToolPolicy = ToolPolicies.Next(conn.ToolPolicy); Save(ctx); }
        });
        _fields.Add(new Field
        {
            Id = "test", Label = "连接测试", Kind = Kind.Action,
            Display = () => "按 Enter 探测当前端点（也可直接按 T）",
            Edit = () => ctx.Ui.Open(new ConnectionTestOverlay())
        });
        _fields.Add(new Field
        {
            Id = "pull", Label = "拉取模型", Kind = Kind.Action,
            Display = () => "按 Enter 刷新模型清单（也可直接按 R）",
            Edit = () => { ctx.Ui.RefreshModels(true); ctx.ShowToast("已请求拉取模型清单", ToastKind.Info); }
        });
    }

    private static void Save(TuiContext ctx)
    {
        var session = ctx.State.Current;
        if (session == null) return;
        session.Connection = ctx.Connection;
        ctx.SessionSvc.Save(session);
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 80, Math.Min(ctx.Term.Height - 2, _fields.Count + 7));
        var content = DrawShell(canvas, ctx);
        var t = ctx.Theme;
        for (int i = 0; i < _fields.Count && i < content.Height - 1; i++)
        {
            PanelPainter.DrawListRow(canvas, Bounds, content.Top + i, i == _selected, _fields[i].Label, _fields[i].Display(), 11, t, ctx.Glyphs);
        }
        canvas.Text(content.Top + content.Height - 1, content.Left + 1,
            TextWidth.Trim("内置端点端口优先级：本地端口 > 命令行 -Port > 配置 port > 8080", content.Width - 2),
            t["Faint"], t["PanelBg"], false, content.Width - 2);
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        int index = _selected;
        if (HandleListKey(key, ref index, _fields.Count, Math.Max(1, Bounds.Height - 9)))
        {
            _selected = index;
            return OverlayResult.None;
        }
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                _fields[_selected].Cycle?.Invoke(-1);
                return OverlayResult.None;
            case ConsoleKey.RightArrow:
                _fields[_selected].Cycle?.Invoke(1);
                return OverlayResult.None;
            case ConsoleKey.Tab:
                _selected = (int)((_selected + ((key.Modifiers & ConsoleModifiers.Shift) != 0 ? -1 : 1) + _fields.Count) % _fields.Count);
                return OverlayResult.None;
            case ConsoleKey.Enter:
                _fields[_selected].Edit?.Invoke();
                return OverlayResult.None;
            case ConsoleKey.T:
                ctx.Ui.Open(new ConnectionTestOverlay());
                return OverlayResult.None;
            case ConsoleKey.R:
                ctx.Ui.RefreshModels(true);
                ctx.ShowToast("已请求拉取模型清单", ToastKind.Info);
                return OverlayResult.None;
            case ConsoleKey.S:
                Save(ctx);
                ctx.ShowToast("已保存连接设置", ToastKind.Ok);
                return OverlayResult.None;
            case ConsoleKey.Escape:
                return OverlayResult.Close;
        }
        return OverlayResult.None;
    }
}

/// <summary>
/// 连接测试：先渲染 46×5 进度框并立即刷帧，再执行探测，完成后切报告阅读器。
/// </summary>
public sealed class ConnectionTestOverlay : Overlay
{
    private volatile bool _done;
    private string _error;
    private int _latency;
    private List<string> _models = new();
    private TuiContext _ctx;
    private DateTimeOffset _startedAt;

    public override string Title => "连接测试";
    public override string TitleRight => _done ? "完成" : "进行中";
    public override string Hint => _done ? "Enter/Esc 关闭" : "请稍候…";

    public override void OnOpen(TuiContext ctx)
    {
        _ctx = ctx;
        _startedAt = DateTimeOffset.Now;
        // 连接对象、地址与密钥在 UI 线程先取快照：后台线程不直接读会话里可变的连接配置。
        var conn = ctx.Connection;
        string apiRoot = ctx.ApiRoot(conn);
        string apiKey = ctx.ApiKey(conn);
        _ = Task.Run(async () =>
        {
            // 后台只写局部变量，成功后统一 Post 回 UI 线程更新字段与共享状态，避免与渲染竞争。
            int latency = 0;
            string error = null;
            bool online = false;
            var models = new List<string>();
            try
            {
                var sw = Stopwatch.StartNew();
                string url = EndpointResolver.ModelsUrl(apiRoot);
                using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                EndpointResolver.ApplyAuth(msg, apiKey);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var resp = await ctx.Http.SendAsync(msg, cts.Token).ConfigureAwait(false);
                sw.Stop();
                latency = (int)sw.ElapsedMilliseconds;
                if (!resp.IsSuccessStatusCode)
                {
                    error = $"HTTP {(int)resp.StatusCode}";
                }
                else
                {
                    string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Array)
                        foreach (var item in data.EnumerateArray())
                            if (item.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String)
                                models.Add(id.GetString());
                    online = true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            ctx.Ui.Post(() =>
            {
                _latency = latency;
                _error = error;
                _models = models;
                if (online)
                {
                    ctx.State.LatencyMs = latency;
                    ctx.State.Online = true;
                }
                else
                {
                    // HTTP 非 2xx 同样算不可达：早期只有异常分支才清在线标记，401 之后状态栏还显示旧延迟。
                    ctx.State.Online = false;
                }
                _done = true;
                ctx.Repaint?.Invoke();
            });
        });
    }

    public override void Draw(Canvas canvas, TuiContext ctx)
    {
        if (!_done)
        {
            Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 46, 5);
            var content = DrawShell(canvas, ctx);
            string[] spinner = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
            string text = $"正在测试，请稍候… {spinner[(int)((DateTimeOffset.Now - _startedAt).TotalMilliseconds / 90) % spinner.Length]}";
            canvas.Text(content.Top + 1, content.Left + Math.Max(1, (content.Width - TextWidth.Of(text)) / 2), text, ctx.Theme["TextDim"], ctx.Theme["PanelBg"]);
            return;
        }

        Bounds = PanelPainter.Centered(ctx.Term.Width, ctx.Term.Height, 76, Math.Min(ctx.Term.Height - 2, 22));
        var content2 = DrawShell(canvas, ctx);
        var lines = Reports.ConnectionReport(ctx, string.IsNullOrEmpty(_error), _latency, _models, _error);
        var t = ctx.Theme;
        for (int i = 0; i < lines.Count && i < content2.Height - 1; i++)
        {
            var line = lines[i];
            canvas.Text(content2.Top + i, content2.Left + 1, TextWidth.Trim(line.Text, content2.Width - 2), t[line.Token], t["PanelBg"], line.Bold, content2.Width - 2);
        }
    }

    public override OverlayResult HandleKey(ConsoleKeyInfo key, TuiContext ctx)
    {
        if (!_done) return OverlayResult.None;
        if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape) return OverlayResult.Close;
        return OverlayResult.None;
    }
}
