using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Crux.Api;
using Crux.App;
using Crux.Intel;
using Crux.Models;
using Crux.Tools;

namespace Crux.Services;

/// <summary>
/// 发送管线：信号提取 → Auto 路由 → RAG → 事实双通道 → 上下文组装
/// → 请求/流式 → 工具跟进 → 回答校验 → 交付结果。
/// 本类运行在后台线程，只读会话、只写 GenerationJob；会话 JSON 的写入由 UI 线程按事件完成。
/// </summary>
public sealed class ChatOrchestrator
{
    private readonly TuiContext _ctx;
    private const int MaxToolSteps = 4;

    public ChatOrchestrator(TuiContext ctx)
    {
        _ctx = ctx;
    }

    private AppState State => _ctx.State;

    public async Task RunAsync(GenerationJob job)
    {
        var session = State.Current;
        if (session == null) return;
        var ct = job.Cts.Token;
        string inputText = job.UserMessage?.Content ?? string.Empty;
        // 在后台线程启动前把可变会话字段固定成快照：生成期间用户改连接/采样/系统提示词
        // 不应让本次请求的前半段和后半段（例如回退候选）用上不同配置。
        string systemPromptSnapshot = session.SystemPrompt ?? string.Empty;
        string requestId = _ctx.NewRequestId();
        string routeId = null;
        string resolvedModelId = session.ModelId;
        bool groundWarning = false;

        try
        {
            var conn = session.Connection?.Clone() ?? new ConnectionSettings();
            string toolSet = _ctx.EffectiveToolSet();
            // ── 1. 路由 ─────────────────────────────────────────────
            var prefs = _ctx.Auto.Preferences ?? new RouterPreferences();
            var signals = SignalExtractor.Extract(inputText, prefs);
            RouteDecision decision = null;
            string modelId = session.ModelId;

            if (string.IsNullOrEmpty(modelId) || modelId.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                if (_ctx.Auto.Enabled)
                {
                    decision = _ctx.Router.Decide(signals, _ctx.Models.Entries, prefs, _ctx.Auto.LockedModelId);
                    if (decision == null) throw TuiError.Route("没有可用模型参与路由");
                    modelId = decision.ChosenModelId;
                    routeId = decision.Id;
                    job.RouteDecisionId = decision.Id;
                    // 记下最近一次决策：/route info、/auto info 与 /status 的「最近:」都读它。
                    // 早期只在路由算法里生成 decision，却没写回状态，导致这些地方永远显示「无」。
                    _ctx.Auto.LastDecision = decision;
                    _ctx.Auto.FallbackTrail = decision.FallbackTrail;
                    _ctx.Db.UpsertRouteDecision(decision);
                    // Auto 只影响模型、思考与采样；工具集归用户管，Auto 不得悄悄降级或关闭。
                }
                else
                {
                    modelId = _ctx.Auto.LockedModelId
                              ?? _ctx.Models.Entries.FirstOrDefault(m => m.Enabled && !m.IsEmbedding)?.Id;
                    if (string.IsNullOrEmpty(modelId)) throw TuiError.Route("没有可用模型，请先在连接面板选择模型");
                }
            }

            // ── 2. 思考模式（强制思考优先于一切） ────────────────────
            double paramsB = ParamSize.Parse(modelId);
            bool forced = ParamSize.ShouldForceThinking(paramsB, State.SmallThinkThresholdB);
            string thinking = forced ? ThinkingModes.On : (decision?.AutoConfig?.Thinking ?? conn.Thinking);
            if (forced && conn.Thinking == ThinkingModes.Off)
                job.Emit(new JobStatus($"该模型 {ParamSize.Format(paramsB)}B < 阈值 {ParamSize.Format(State.SmallThinkThresholdB)}，已强制开启思考"));

            // ── 3. 采样（Auto 配置只作用于本次请求，不改会话） ───────
            var sampling = (session.Sampling ?? new SamplingSettings()).Clone();
            // 用户显式选过非默认预设时不覆盖；Auto 只对“均衡”默认档做任务适配。
            bool explicitSampling = !string.IsNullOrWhiteSpace(session.SamplingName)
                                    && session.SamplingName != "balanced";
            if (decision?.AutoConfig != null && decision.AutoConfig.Sampling != "custom" && !explicitSampling)
                sampling = SamplingPresets.ToSettings(SamplingPresets.Get(decision.AutoConfig.Sampling));

            // ── 4. RAG 与事实锚定 ───────────────────────────────────
            var budget = new ContextBudget
            {
                MaxInjected = _ctx.Config.MaxInjected,
                FactShare = _ctx.Config.FactShare,
                RagShare = Math.Max(256, _ctx.Rag.State.Budget),
                ReservedForReply = 1024
            };

            RagContext ragContext = null;
            if (_ctx.Rag.State.Enabled)
            {
                ragContext = await _ctx.Rag.RetrieveAsync(inputText, conn, _ctx.Launch.Port, budget, ct).ConfigureAwait(false);
                if (!ragContext.Available) job.Emit(new JobStatus(ragContext.Error));
            }

            GroundContext groundContext = null;
            if (_ctx.Ground.State.Enabled)
            {
                // RAG 开启时上方已经检索过同一问题，把结果直接交给事实锚定复用，
                // 避免每条消息重复发一次嵌入请求（省一次外部 API 调用与等待）。
                groundContext = await _ctx.Ground.RunAsync(inputText, conn, _ctx.Launch.Port, budget, ct, ragContext).ConfigureAwait(false);
                foreach (var w in groundContext.Warnings) job.Emit(new JobStatus(w));
                if (groundContext.Facts.Count == 0) job.Emit(new JobStatus("当前无可用的结构化事实"));
            }

            // ── 5. 上下文组装（注入块只在首轮） ─────────────────────
            var toolSpecs = _ctx.Tools.ForToolSet(toolSet);
            string systemPrompt = systemPromptSnapshot;
            if (State.ToolHintOnSession && !systemPrompt.Contains(PromptTemplates.ToolHintMarker, StringComparison.Ordinal))
                systemPrompt = systemPrompt.TrimEnd() + "\n\n" + PromptTemplates.ToolHintZh;
            string effectiveSystem = PromptTemplates.BuildEffective(systemPrompt, toolSet, toolSpecs);

            var requestMessages = new List<object>();
            if (!string.IsNullOrWhiteSpace(effectiveSystem)) requestMessages.Add(Msg("system", effectiveSystem));
            if (!string.IsNullOrEmpty(ragContext?.Block)) requestMessages.Add(Msg("system", ragContext.Block));
            if (!string.IsNullOrEmpty(groundContext?.Block)) requestMessages.Add(Msg("system", groundContext.Block));

            int injectedTokens = TokenEstimator.Estimate(effectiveSystem)
                                 + TokenEstimator.Estimate(ragContext?.Block)
                                 + TokenEstimator.Estimate(groundContext?.Block);
            int contextWindow = _ctx.Models.Find(modelId)?.ContextWindow ?? _ctx.Config.ContextWindow;
            int historyBudget = Math.Max(512, contextWindow - budget.ReservedForReply - Math.Max(budget.MaxInjected, injectedTokens));
            // /compact 生成的摘要固定在历史最前面，是早期上下文的唯一载体：单独钉住，不参与裁剪，
            // 否则它是最早的一条，历史一长就会被 ClipHistory 首先丢掉，等于白压缩。
            var pinned = session.Messages.TakeWhile(m => m.Role == "system" &&
                (m.Content ?? string.Empty).StartsWith(SessionService.CompactionMarker, StringComparison.Ordinal)).ToList();
            var clipSource = pinned.Count > 0 ? session.Messages.Skip(pinned.Count).ToList() : session.Messages;
            var (history, dropped) = ClipHistory(clipSource, historyBudget);
            if (dropped > 0) job.Emit(new JobStatus($"历史已裁剪 {dropped} 条"));
            foreach (var m in pinned) requestMessages.Add(ToApiMessage(m));
            foreach (var m in history) requestMessages.Add(ToApiMessage(m));

            State.ContextUsed = injectedTokens + TokenEstimator.Estimate(pinned) + TokenEstimator.Estimate(history);
            State.ContextLimit = contextWindow;

            // ── 6. 请求与流式（含失败回退） ─────────────────────────
            resolvedModelId = modelId;
            var sw = Stopwatch.StartNew();
            var streamed = await StreamWithFallbackAsync(modelId, decision, requestMessages, sampling, thinking, conn, toolSet, job, ct).ConfigureAwait(false);
            resolvedModelId = streamed.UsedModelId;
            string assistantText = streamed.Text;
            if (streamed.Partial) job.Emit(new JobStatus("所有模型均中断，已返回收到的部分内容"));

            // ── 7. 工具跟进轮 ──────────────────────────────────────
            // 原生 tool_calls 优先：不再把结构化调用改写成 <tool_call> 文本再解析回来，
            // 否则参数里的引号/换行/中文都要过一次字符串拼装，任何一处都可能被模型改写。
            int steps = 0;
            var pendingCalls = streamed.Calls;

            // 每一轮的正文都要留在最终回答里：早期实现每轮用 SetText 覆盖，
            // 第 3 轮工具之后前两轮的正文会从界面和会话里一起消失。
            var roundTexts = new List<string>();
            string CommitRound(string raw)
            {
                string text = ToolCallParser.StripTags(raw ?? string.Empty);
                roundTexts.Add(text);
                job.SetText(ComposeTranscript(roundTexts));
                return text;
            }

            string currentText = CommitRound(assistantText);
            int toolsUsed = 0;
            while (steps < MaxToolSteps)
            {
                // 工具轮预算：一回合多个调用超过剩余步数时按剩余预算裁剪 calls，并把裁剪后的
                // 列表同时写进 assistant 消息与历史——早期在 foreach 里才 break，会在请求历史里
                // 留下「assistant 有 N 个 tool_calls、却只有 M<N 条 tool 结果」的断口，OpenAI 兼容端点直接 400。
                var calls = RoundCalls(pendingCalls, assistantText, MaxToolSteps - steps);
                if (calls.Count == 0) break;

                var assistantMessage = new Message
                {
                    MessageId = Ids.MessageId(DateTimeOffset.Now),
                    Role = "assistant",
                    Content = currentText,
                    ToolCalls = calls,
                    CreatedAt = DateTimeOffset.Now,
                    Silent = State.SilentToolExec
                };
                job.Emit(new JobAppendMessage(assistantMessage));
                requestMessages.Add(ToApiMessage(assistantMessage));

                foreach (var call in calls)
                {
                    steps++;
                    toolsUsed++;
                    var result = await ExecuteToolAsync(call, job, ct).ConfigureAwait(false);
                    var toolMessage = new Message
                    {
                        MessageId = Ids.MessageId(DateTimeOffset.Now),
                        Role = "tool",
                        ToolName = call.Name,
                        ToolCallId = call.Id,
                        Content = result.Text,
                        Ok = result.Ok,
                        Error = !result.Ok,
                        Silent = State.SilentToolExec,
                        CreatedAt = DateTimeOffset.Now
                    };
                    job.Emit(new JobAppendMessage(toolMessage));
                    requestMessages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = call.Id,
                        ["name"] = call.Name,
                        ["content"] = result.Text
                    });
                    job.Emit(new JobToolResult(call.Name, result.Ok, result.Text));
                }

                // 跟进轮直接在「之前各轮已定稿正文」之后流式追加：用户能实时看到工具执行后的回答，
                // 而不是整轮结束才一次性冒出来。候选失败重试时回到这个前缀，不会把前几轮正文抹掉。
                string streamPrefix = StreamPrefix(roundTexts);
                if (streamPrefix.Length > 0) job.SetText(streamPrefix);
                // 跟进轮从上一轮实际成功的模型继续（首轮回退到 B 后，工具结果理应优先交回 B），
                // 而不是每轮都重新先撞一次已失败的原始模型。
                var followResult = await StreamWithFallbackAsync(resolvedModelId, decision, requestMessages, sampling, thinking, conn, toolSet, job, ct, resetText: streamPrefix).ConfigureAwait(false);
                resolvedModelId = followResult.UsedModelId;
                assistantText = followResult.Text;
                if (followResult.Partial) job.Emit(new JobStatus("所有模型均中断，已返回收到的部分内容"));
                currentText = CommitRound(assistantText);
                pendingCalls = followResult.Calls;
            }

            // 最终正文 = 各轮剥离工具标签后的拼接；只有一轮时就是该轮全文。
            assistantText = ComposeTranscript(roundTexts);

            // ── 8. 回答校验 ────────────────────────────────────────
            if (groundContext != null && _ctx.Ground.State.VerifyEnabled && groundContext.Facts.Count > 0)
            {
                var (ok, warnings) = AnswerVerifier.Verify(assistantText, groundContext.Facts);
                if (!ok)
                {
                    groundWarning = true;
                    job.SetText(job.Text.TrimEnd() + "\n\n" + AnswerVerifier.WarningLine);
                    foreach (var w in warnings.Take(2)) job.Emit(new JobStatus(w));
                }
                if (!AnswerVerifier.HasCitation(assistantText)) job.Emit(new JobStatus("未引用：回答未标注 [事实N]/[记忆N]"));
            }

            int elapsed = Math.Max(1, (int)sw.Elapsed.TotalMilliseconds);
            State.LastReplyTokens = TokenEstimator.Estimate(job.Text);
            State.LastTtftMs = job.FirstTokenAt.HasValue ? (int)(job.FirstTokenAt.Value - job.StartedAt).TotalMilliseconds : 0;
            State.TokensPerSec = Math.Round(State.LastReplyTokens / (elapsed / 1000.0), 1);
            _ctx.Models.RecordOutcome(resolvedModelId, true, elapsed);

            job.Emit(new JobFinal(job.Text, job.Reasoning, groundWarning, routeId, false, job.Cancelled));
            job.Emit(new JobCompleted(job.PromptTokens, job.CompletionTokens, State.LastTtftMs, State.LastReplyTokens));
            State.RecordUsage(job, State.ContextUsed, State.LastReplyTokens, toolsUsed);
        }
        catch (OperationCanceledException)
        {
            job.Emit(new JobFinal(job.Text, job.Reasoning, false, routeId, false, true));
            job.Emit(new JobStatus("已中断"));
        }
        catch (TuiError te)
        {
            job.Emit(new JobError(te));
            job.Emit(new JobFinal(job.Text, job.Reasoning, false, routeId, true, job.Cancelled));
            _ctx.Models.RecordOutcome(resolvedModelId, false, 0);
            _ctx.Log.Error($"{te.Code} {te.Title}：{te.Message}", requestId);
        }
        catch (Exception ex)
        {
            var wrapped = TuiError.Wrap(ex);
            job.Emit(new JobError(wrapped));
            job.Emit(new JobFinal(job.Text, job.Reasoning, false, routeId, true, job.Cancelled));
            _ctx.Log.Error(ex, "发送管线异常", requestId);
        }
        finally
        {
            job.Finished = true;
        }
    }

    /// <summary>流式请求结果：正文、原生工具调用、实际命中的模型、是否因全部候选失败而返回残缺内容。</summary>
    private sealed record StreamResult(string Text, List<ToolCall> Calls, string UsedModelId, bool Partial);

    /// <summary>
    /// 发起一次流式请求；失败时按得分降序回退，最多 3 个备选，全败抛 E4001。
    /// 流式增量直接追加到 job（跟进轮由调用方预先写入之前的正文作为前缀）；
    /// 某候选流到一半失败时把 job 文本回滚到 resetText，避免残缺输出与下一个候选叠加。
    /// </summary>
    private async Task<StreamResult> StreamWithFallbackAsync(string modelId, RouteDecision decision, List<object> messages,
        SamplingSettings sampling, string thinking, ConnectionSettings conn, string toolSet, GenerationJob job,
        CancellationToken ct, string resetText = "")
    {
        var candidates = new List<string> { modelId };
        if (decision != null)
            candidates.AddRange(_ctx.Router.FallbackOrder(decision.Signals, _ctx.Models.Entries, _ctx.Auto.Preferences, modelId));

        TuiError lastError = null;
        string partialText = string.Empty;
        string partialModel = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var raw = new StringBuilder();
            var nativeCalls = new List<ToolCall>();
            // 每个候选开始前记录推理与用量的基线：候选流到一半失败时连同残缺正文一起回滚，
            // 避免上一个失败候选的思考片段混进最终回答的推理区。
            string baseReasoning = job.Reasoning;
            int basePromptTokens = job.PromptTokens;
            int baseCompletionTokens = job.CompletionTokens;

            try
            {
                var request = new ChatClient.ChatRequest
                {
                    ApiRoot = _ctx.ApiRoot(conn),
                    ApiKey = _ctx.ApiKey(conn),
                    Model = candidate,
                    Messages = messages,
                    Sampling = sampling,
                    Thinking = thinking,
                    ExtraJson = conn.ExtraJson,
                    Tools = _ctx.Tools.BuildNativeSchema(toolSet),
                    TimeoutMin = conn.TimeoutMin,
                    Protocol = ApiProtocols.For(conn)
                };

                await _ctx.Chat.StreamAsync(request, ev =>
                {
                    switch (ev)
                    {
                        case ChatClient.DeltaEvent d:
                            raw.Append(d.Text);
                            job.Append(d.Text);
                            break;
                        case ChatClient.ReasoningEvent r:
                            job.AppendReasoning(r.Text);
                            break;
                        case ChatClient.ToolCallEvent tc:
                            nativeCalls.Add(new ToolCall(tc.Id, tc.Name, tc.Arguments));
                            break;
                        case ChatClient.UsageEvent u:
                            job.PromptTokens = u.PromptTokens;
                            job.CompletionTokens = u.CompletionTokens;
                            break;
                    }
                }, ct).ConfigureAwait(false);

                if (decision != null && candidate != modelId)
                {
                    // 多轮工具跟进会反复走同一组回退，轨迹只记首次，避免 /route 信息里重复堆叠同一跳。
                    string hop = $"{modelId}→{candidate}";
                    if (!decision.FallbackTrail.Contains(hop)) decision.FallbackTrail.Add(hop);
                    job.Emit(new JobToast($"已回退到 {candidate}", ToastKind.Warn));
                }

                string text = raw.ToString();
                // 原生调用原样交给工具轮，不再转写为文本标签（转写会破坏参数里的引号与换行）。
                return new StreamResult(text, nativeCalls, candidate, false);
            }
            // 401/403 是密钥或权限问题：换候选模型也一样失败，直接报给用户，别把回退链白跑一遍。
            catch (TuiError te) when ((te.Code is "E1001" or "E1002" or "E2001" or "E3001")
                                      && te.HttpStatus is not (401 or 403))
            {
                lastError = te;
                _ctx.Models.RecordOutcome(candidate, false, 0);
                _ctx.Log.Warn($"模型 {candidate} 请求失败：{te.OneLine()}", _ctx.CurrentRequestId);
                if (raw.Length > partialText.Length)
                {
                    partialText = raw.ToString();
                    partialModel = candidate;
                }
                // 流中途断开也要继续尝试后续候选。先清掉本候选已直接回显的残缺正文
                // （跟进轮回滚到之前各轮正文，首轮回滚到空），并回滚推理与用量，
                // 避免与下一个候选的输出叠加；全部候选失败时由调用方用 partialText 兜底。
                if (raw.Length > 0) job.SetText(resetText ?? string.Empty);
                job.SetReasoning(baseReasoning);
                job.PromptTokens = basePromptTokens;
                job.CompletionTokens = baseCompletionTokens;
            }
        }
        if (partialText.Length > 0)
            return new StreamResult(partialText, new List<ToolCall>(), partialModel ?? modelId, true);
        throw TuiError.Route(lastError?.Message ?? "所有候选模型均请求失败");
    }

    /// <summary>
    /// 工具执行前的许可判定：
    /// 高危永远问（会话白名单也不挡），中危在「先询问」策略下问，常规直接执行。
    /// 许可走 TUI 内部浮层，不写聊天流；拒绝时把原因作为工具结果回给模型。
    /// </summary>
    private async Task<ToolResult> ExecuteToolAsync(ToolCall call, GenerationJob job, CancellationToken ct)
    {
        var spec = _ctx.Tools.Get(call.Name);
        if (spec == null) return ToolResult.Fail($"错误：未知工具 {call.Name}");

        var session = _ctx.State.Sessions.FirstOrDefault(x => x.Id == job.SessionId) ?? _ctx.State.Current;
        var risk = _ctx.ToolExec.EvaluateRisk(call.Name, call.Arguments);
        bool whitelisted = session?.ToolAllowlist != null && session.ToolAllowlist.Contains(call.Name);

        if (ToolRegistry.NeedsApproval(risk, _ctx.Connection.ToolPolicy, whitelisted))
        {
            var args = new Dictionary<string, JsonElement>();
            try { args = ToolExecutor.ParseArgs(call.Arguments); }
            catch (JsonException) { /* 参数不是合法 JSON 时仍允许审批，让用户看到原文再决定 */ }
            var argList = args.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new ToolArg(kv.Key, kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.GetRawText()))
                .ToList();
            var request = new ToolApprovalRequest(call.Name, spec.Purpose, risk, risk.Reasons, argList);

            ToolDecision decision = ToolDecision.Deny;
            if (_ctx.ToolApproval != null)
                decision = await _ctx.ToolApproval.AskToolAsync(request, ct).ConfigureAwait(false);

            if (decision == ToolDecision.Deny) return ToolResult.Fail("用户拒绝执行该工具调用");
            if (decision == ToolDecision.AllowSession && risk.Level < RiskLevel.High && session != null)
            {
                session.ToolAllowlist ??= new List<string>();
                if (!session.ToolAllowlist.Contains(call.Name)) session.ToolAllowlist.Add(call.Name);
                _ctx.SessionSvc.Save(session);
            }
        }
        return _ctx.ToolExec.Execute(call.Name, call.Arguments, new ToolContext { ToolRoot = _ctx.Tools.ToolRoot, Approved = true });
    }

    /// <summary>
    /// 工具轮各段正文的拼接规则：丢掉空段，段间空一行。
    /// 单独抽成纯函数，自检里可直接对拍"三轮工具不丢前两轮正文"。
    /// </summary>
    public static string ComposeTranscript(IEnumerable<string> rounds)
    {
        if (rounds == null) return string.Empty;
        return string.Join("\n\n", rounds
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.TrimEnd()));
    }

    /// <summary>
    /// 工具跟进轮开始流式前先写进 job 的文本前缀：之前各轮已定稿正文 + 段落间隔。
    /// 跟进轮的流式增量直接追加在这个前缀后面，用户才能看到第二轮及以后的实时输出；
    /// 该轮候选失败重试时也回到这个前缀，而不是把前几轮正文清空。
    /// </summary>
    public static string StreamPrefix(IReadOnlyList<string> rounds)
    {
        string transcript = ComposeTranscript(rounds);
        return transcript.Length == 0 ? string.Empty : transcript + "\n\n";
    }

    /// <summary>
    /// 一轮待执行的工具调用：优先原生 tool_calls；没有时从该轮「剥离标记之前的原始正文」解析文本调用。
    /// 必须传原始正文：StripTags 已经把标签删掉了，拿剥离后的文本再 Parse 永远得到空表，
    /// 文本协议（function 标签 / ✿ 标记 / Action 三段式 / tool_call 标签）的模型会整轮不执行工具。
    /// </summary>
    public static List<ToolCall> RoundCalls(IReadOnlyList<ToolCall> nativeCalls, string rawRoundText, int remaining)
    {
        List<ToolCall> source = nativeCalls != null && nativeCalls.Count > 0
            ? new List<ToolCall>(nativeCalls)
            : ToolCallParser.Parse(rawRoundText ?? string.Empty);
        return LimitCalls(source, remaining);
    }

    /// <summary>
    /// 按剩余工具预算裁剪一次模型给出的调用列表。预算用尽返回空表，超出部分直接丢弃——
    /// 丢弃的调用仍会出现在界面轨迹里（模型确实请求了），但不会进入请求历史，保证 tool_calls 与 tool 结果配平。
    /// </summary>
    public static List<ToolCall> LimitCalls(List<ToolCall> calls, int remaining)
    {
        if (calls == null || calls.Count == 0 || remaining <= 0) return new List<ToolCall>();
        return calls.Count <= remaining ? calls : calls.Take(remaining).ToList();
    }

    /// <summary>
    /// 历史裁剪：从最新往回累加 token，超出预算则丢弃更早消息。
    /// 裁剪点不能落在工具调用中间：孤立的 tool 结果（前面没有对应的 assistant tool_calls）
    /// 会被 OpenAI 兼容端点直接 400 拒绝，所以把开头的孤立 tool 消息一并丢回裁剪范围。
    /// </summary>
    public static (List<Message> Kept, int Dropped) ClipHistory(List<Message> messages, int budgetTokens)
    {
        if (messages == null || messages.Count == 0) return (new List<Message>(), 0);
        int start = messages.Count;
        int used = 0;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            int t = TokenEstimator.Estimate(m.Content) + 4;
            if (used + t > budgetTokens && start < messages.Count) break;
            used += t;
            start = i;
        }
        // 丢弃开头悬空的工具结果（其 assistant tool_calls 已被裁掉），保持调用成对。
        while (start < messages.Count && messages[start].Role == "tool")
        {
            used -= TokenEstimator.Estimate(messages[start].Content) + 4;
            start++;
        }
        var kept = start >= messages.Count ? new List<Message>() : messages.GetRange(start, messages.Count - start);
        return (kept, start);
    }

    private static Dictionary<string, object> Msg(string role, string content) =>
        new() { ["role"] = role, ["content"] = content };

    private static Dictionary<string, object> ToApiMessage(Message m)
    {
        var dict = new Dictionary<string, object> { ["role"] = m.Role, ["content"] = m.Content ?? string.Empty };
        if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
        {
            dict["tool_calls"] = m.ToolCalls.Select(c => new Dictionary<string, object>
            {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object> { ["name"] = c.Name, ["arguments"] = c.Arguments ?? "{}" }
            }).ToList();
        }
        if (m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
            dict["tool_call_id"] = m.ToolCallId;
        return dict;
    }
}
