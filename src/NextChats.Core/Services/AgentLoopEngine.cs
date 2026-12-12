using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NextChats.Core.Abstractions;
using NextChats.Core.Agents;
using NextChats.Core.Clients;
using NextChats.Core.Configuration;
using NextChats.Core.Domain;
using NextChats.Core.Localization;

namespace NextChats.Core.Services;

/// <summary>
/// Agent Loop（ReAct 循环引擎）：
///  思考（LLM 推理 + reasoning 流，Channel 生产/消费保证事件实时下发）
///  → 行动（策略评估 → 审批 → 工具执行，错误进循环 + 重试）
///  → 观察（工具结果回灌）→ 重复直到收敛。
/// </summary>
public sealed class AgentLoopEngine : IAgentLoopEngine
{
    private readonly ILlmRouter _router;
    private readonly IPolicyEngine _policy;
    private readonly IApprovalCoordinator _approvals;
    private readonly IAutonomousApprovalPolicy _autonomy;
    private readonly IContextManager _context;
    private readonly IOptions<PolicyOptions> _policyOptions;
    private readonly IOptions<ToolTrimOptions> _trimOptions;
    private readonly ILogger _logger;

    private sealed class RoundOutcome
    {
        public string Text = "";
        public string Reasoning = "";
        public readonly List<LlmToolCall> ToolCalls = [];
        public LlmUsage? Usage;
        public LlmFinishReason Finish;
        public string? Model;
        public int TtftMs = -1;
        public bool Interrupted;
        public bool LlmUnavailable;
        public bool Failed;
    }

    public AgentLoopEngine(
        ILlmRouter router,
        IPolicyEngine policy,
        IApprovalCoordinator approvals,
        IAutonomousApprovalPolicy autonomy,
        IContextManager context,
        IOptions<PolicyOptions> policyOptions,
        IOptions<ToolTrimOptions> trimOptions,
        ILogger<AgentLoopEngine> logger)
    {
        _router = router;
        _policy = policy;
        _approvals = approvals;
        _autonomy = autonomy;
        _context = context;
        _policyOptions = policyOptions;
        _trimOptions = trimOptions;
        _logger = logger;
    }

    public async IAsyncEnumerable<AgentEvent> RunAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var trace = request.TraceId;
        var lang = request.Lang ?? "en";
        var messages = new List<LlmChatMessage>(request.InitialMessages);
        var toolDefs = request.Tools?.Select(t => new LlmToolDef(t.Name, t.Description, ToSchema(t.SchemaJson))).ToList();
        _logger.LogInformation("[AgentLoop] start trace={Trace} tools={Tools} maxSteps={Max}", trace, toolDefs?.Count ?? 0, request.MaxSteps > 0 ? request.MaxSteps : _policyOptions.Value.MaxReActSteps);

        var usage = new JsonUsage();
        var ttftMs = -1;
        var swAll = Stopwatch.StartNew();
        var interrupted = false;
        string? model = null;

        // ---- 已用工具集按需裁剪状态（每轮只发送"实际用到的工具"定义，砍掉重复 schema 计费） ----
        var trim = _trimOptions.Value;
        // 生效条件 = 用户级开关（默认关，聊天设置控制）∧ 全局总开关（ToolTrim:Enabled）
        var trimEnabled = request.ToolTrimEnabled && trim.Enabled;
        var allToolDefs = toolDefs ?? [];
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 历史实际调用过的工具（累积，永不移除）
        var activeNames = new HashSet<string>(allToolDefs.Select(t => t.Name), StringComparer.OrdinalIgnoreCase); // 本轮发送给 LLM 的工具集
        var trimmed = false;   // 已触发裁剪
        var stableRounds = 0;  // 连续"调用 ⊆ 历史 seen"的轮数

        var maxRounds = request.MaxSteps > 0 ? request.MaxSteps : _policyOptions.Value.MaxReActSteps;
        // 输出被长度上限截断时的自动续写次数（首轮之外最多 2 次），仍不完整则明确标记未完成
        const int MaxLengthContinues = 2;
        var lengthContinues = 0;
        var round = 1;
        for (; round <= maxRounds; round++)
        {
            usage.Rounds = round;
            yield return AgentEvent.RoundStart(round, trace);

            // ---- 上下文保障：先压缩后截断，确保不超出长度限制 ----
            if (_context.NeedsCompression(messages, request.ContextWindow))
            {
                var before = messages.Count;
                try
                {
                    messages = (await _context.CompressAsync(messages, request.ContextWindow, toolDefs, ct)).ToList();
                }
                catch (OperationCanceledException)
                {
                    interrupted = true;
                    break;
                }
                yield return AgentEvent.ContextEvent("compress",
                    Texts.Get("CONTEXT_COMPRESSED", lang, before, messages.Count), trace);
            }

            // ---- 思考：LLM 流式（Channel：生产者流式写入事件，消费者实时转发） ----
            var outcome = new RoundOutcome();
            if (round == 1 && request.PrecomputedToolCalls is { Count: > 0 } preCalls)
            {
                // 启动前拆解（主-从委派 Planner）：首轮直接执行预置的 delegate_task（并行），不等待模型决策
                outcome.Finish = LlmFinishReason.ToolCalls;
                outcome.ToolCalls.AddRange(preCalls);
            }
            else
            {
                // 已用工具集裁剪：触发后每轮只发送 activeNames 内的工具定义；
                // 若模型调用了未声明工具（防御个别不严格约束的工具调用端点），补入并重决策一次。
                var refills = 0;
                while (true)
                {
                    var sendToolDefs = trimEnabled && trimmed && activeNames.Count > 0
                        ? allToolDefs.Where(t => activeNames.Contains(t.Name)).ToList()
                        : allToolDefs;

                    var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = true,
                    });

                    // 关键：Task.Run 必须传 CancellationToken.None，取消语义由 ProduceThinkAsync 内部处理。
                    // 若把已取消的 ct 传给 Task.Run，委托根本不会执行 → 通道永远不会被完成 →
                    // 下面的消费者会永久等待（历史上“请求既不响应也不停止”的根因）。
                    var producer = Task.Run(
                        async () => await ProduceThinkAsync(request, messages, sendToolDefs, trace, lang, outcome, channel.Writer, ct),
                        CancellationToken.None);

                    if (ct.IsCancellationRequested)
                    {
                        // 令牌在启动前就已取消：producer 仍会执行并自行写入 INTERRUPTED + 收尾通道，
                        // 这里无需额外动作；保留此判断只为可观测性。
                        _logger.LogInformation("[AgentLoop] think dispatched with pre-cancelled token trace={Trace}", trace);
                    }

                    try
                    {
                        // 读取不携带 ct：取消时由生产者写入 INTERRUPTED 事件并完成通道，
                        // 保证中断也有事件可收、消息可持久化为 Stopped。
                        // 同时监视 producer：即使通道未被收尾（异常/历史缺陷），消费者也必须能退出，
                        // 否则 finally 中的 SafeAwait 与上层 Unregister 永远不会执行（登记项泄漏 → 会话被永久毒化）。
                        while (true)
                        {
                            while (channel.Reader.TryRead(out var pending)) yield return pending;
                            if (producer.IsCompleted) break;

                            var waitToRead = channel.Reader.WaitToReadAsync(CancellationToken.None).AsTask();
                            var first = await Task.WhenAny(waitToRead, producer);
                            if (ReferenceEquals(first, producer))
                            {
                                // 生产者已结束：正常路径下通道会在其 finally 中立刻收尾，这里最多再等 1s；
                                // 若仍未收尾则兜底退出（绝不允许消费者永久等待）。
                                var completion = channel.Reader.Completion;
                                if (!completion.IsCompleted)
                                {
                                    await Task.WhenAny(completion, Task.Delay(1000));
                                }
                                if (!completion.IsCompleted)
                                {
                                    _logger.LogWarning("[AgentLoop] think producer ended without completing channel trace={Trace}", trace);
                                }
                                break;
                            }
                            if (waitToRead.IsCompleted && !waitToRead.Result) break; // 通道已收尾
                        }
                        while (channel.Reader.TryRead(out var tail)) yield return tail;
                    }
                    finally
                    {
                        await SafeAwait(producer);
                    }

                    if (trimEnabled && trimmed && outcome.Finish == LlmFinishReason.ToolCalls && outcome.ToolCalls.Count > 0)
                    {
                        var missing = outcome.ToolCalls.Select(c => c.Name).FirstOrDefault(n => !activeNames.Contains(n));
                        if (missing is not null && refills < trim.RefillLimitPerRound)
                        {
                            _logger.LogInformation("[AgentLoop] tool refill trace={Trace} tool={Tool} active={Active}",
                                trace, missing, activeNames.Count);
                            activeNames.Add(missing);
                            refills++;
                            outcome = new RoundOutcome(); // 清空旧决策，重跑一次
                            continue;
                        }
                    }
                    break;
                }
            }

            if (outcome.TtftMs > 0 && ttftMs < 0) ttftMs = outcome.TtftMs;
            if (outcome.Model is not null) model ??= outcome.Model;
            if (outcome.Usage is not null)
            {
                usage.PromptTokens += outcome.Usage.PromptTokens;
                usage.CompletionTokens += outcome.Usage.CompletionTokens;
                usage.ReasoningTokens += outcome.Usage.ReasoningTokens;
                usage.CacheTokens += outcome.Usage.CacheTokens;
                usage.TotalTokens += outcome.Usage.TotalTokens;
            }

            if (interrupted || outcome.Interrupted)
            {
                interrupted = true;
                break;
            }
            if (outcome.LlmUnavailable)
            {
                throw new OperationCanceledException(); // LLM_UNAVAILABLE 事件已下发，终止事件流
            }
            if (outcome.Failed)
            {
                break; // LLM_ERROR 事件已下发；会话继续可用
            }

            // ---- 观察：处理工具调用（决策顺序 / 执行并行 / 结果按序回灌） ----
            if (outcome.Finish == LlmFinishReason.ToolCalls && outcome.ToolCalls.Count > 0)
            {
                messages.Add(LlmChatMessage.Assistant(outcome.Text, outcome.ToolCalls, outcome.Reasoning));

                // 决策阶段（顺序）：工具解析 + 策略判定 + 审批等待 + ToolStart 事件
                var execs = new List<(LlmToolCall Call, UnifiedTool Tool, string ArgsJson, int CallId)>();
                for (var i = 0; i < outcome.ToolCalls.Count; i++)
                {
                    var call = outcome.ToolCalls[i];
                    if (ct.IsCancellationRequested)
                    {
                        interrupted = true;
                        break;
                    }

                    usage.ToolCalls++;
                    var tool = request.Tools?.FirstOrDefault(t => t.Name == call.Name);
                    var argsJson = call.Arguments?.ToJsonString() ?? "{}";
                    var callId = i; // 每次工具调用唯一 id（本决策轮内）：start/result 精确配对，支持同名工具并行

                    if (tool is null)
                    {
                        usage.ToolErrors++;
                        var unknownMsg = Texts.Get("TOOL_NOT_FOUND", lang, call.Name);
                        messages.Add(LlmChatMessage.ToolResult(call.Id, unknownMsg));
                        yield return AgentEvent.ToolResult("unknown", call.Name, false, null, "TOOL_NOT_FOUND", 0, trace, callId);
                        continue;
                    }

                    var verdict = _policy.Evaluate(tool.ServerName, tool.EffectiveRawName, argsJson);
                    if (verdict != PolicyVerdict.Deny && tool.Name != tool.EffectiveRawName)
                    {
                        var v2 = _policy.Evaluate(tool.ServerName, tool.Name, argsJson);
                        if (v2 == PolicyVerdict.Deny || (v2 == PolicyVerdict.RequireApproval && verdict == PolicyVerdict.Allow))
                        {
                            verdict = v2;
                        }
                    }

                    if (verdict == PolicyVerdict.Deny)
                    {
                        usage.ToolErrors++;
                        var deniedMsg = Texts.Get("OP_DENIED", lang);
                        messages.Add(LlmChatMessage.ToolResult(call.Id, deniedMsg));
                        yield return AgentEvent.ToolResult(tool.ServerName, tool.Name, false, deniedMsg, "OP_DENIED", 0, trace, callId);
                        continue;
                    }

                    if (verdict == PolicyVerdict.RequireApproval)
                    {
                        // 自主模式（会话绑定工作空间级别=Autonomous）：跳过人工确认，直接自动放行执行
                        if (await _autonomy.IsAutonomousAsync(request.UserId, request.SessionId, ct))
                        {
                            _logger.LogInformation("[AgentLoop] autonomous bypass trace={Trace} tool={Server}.{Tool}", trace, tool.ServerName, tool.Name);
                            yield return AgentEvent.ToolStart(tool.ServerName, tool.Name, argsJson, false, null, trace, callId);
                            execs.Add((call, tool, argsJson, callId));
                            continue;
                        }

                        usage.Approvals++;
                        // 审批等待时长：调用方按请求指定（后台运行可更长），否则用全局默认
                        var approvalTimeout = TimeSpan.FromSeconds(
                            request.ApprovalTimeoutSeconds > 0 ? request.ApprovalTimeoutSeconds : _policyOptions.Value.ApprovalTimeoutSeconds);
                        var approval = await _approvals.CreateAsync(request.UserId, request.SessionId, trace,
                            tool.ServerName, tool.Name, call.Arguments,
                            approvalTimeout, ct);
                        yield return AgentEvent.ToolStart(tool.ServerName, tool.Name, argsJson, true, approval.Id, trace, callId);
                        yield return AgentEvent.ApprovalUpdated(approval.Id, "pending", trace);

                        var decision = await _approvals.WaitForDecisionAsync(approval.Id, approvalTimeout, ct);

                        if (ct.IsCancellationRequested)
                        {
                            interrupted = true;
                            break;
                        }

                        if (decision is null)
                        {
                            usage.SkippedApprovals++;
                            yield return AgentEvent.ApprovalUpdated(approval.Id, "expired", trace);
                            var timeoutMsg = Texts.Get("APPROVAL_TIMEOUT_TOOL", lang);
                            messages.Add(LlmChatMessage.ToolResult(call.Id, timeoutMsg));
                            yield return AgentEvent.ToolResult(tool.ServerName, tool.Name, false, timeoutMsg, "APPROVAL_TIMEOUT_TOOL", 0, trace, callId);
                        }
                        else if (decision == ApprovalDecision.Rejected)
                        {
                            usage.SkippedApprovals++;
                            yield return AgentEvent.ApprovalUpdated(approval.Id, "rejected", trace);
                            var rejectedMsg = Texts.Get("APPROVAL_REJECTED_TOOL", lang);
                            messages.Add(LlmChatMessage.ToolResult(call.Id, rejectedMsg));
                            yield return AgentEvent.ToolResult(tool.ServerName, tool.Name, false, rejectedMsg, "APPROVAL_REJECTED_TOOL", 0, trace, callId);
                        }
                        else
                        {
                            yield return AgentEvent.ApprovalUpdated(approval.Id, "approved", trace);
                            execs.Add((call, tool, argsJson, callId));
                        }
                    }
                    else
                    {
                        yield return AgentEvent.ToolStart(tool.ServerName, tool.Name, argsJson, false, null, trace, callId);
                        execs.Add((call, tool, argsJson, callId));
                    }
                }

                // ---- 执行阶段（并行）：全部真实执行并发完成，结果按 execs 顺序回灌 ----
                if (execs.Count > 0 && !interrupted)
                {
                    var results = new (bool Ok, string Text, bool Errored, int SubCount, int SubIn, int SubOut)[execs.Count];
                    var sws = new Stopwatch[execs.Count];
                    for (var e = 0; e < execs.Count; e++) sws[e] = Stopwatch.StartNew();

                    await Task.WhenAll(execs.Select(async (item, idx) =>
                    {
                        try
                        {
                            results[idx] = await ExecuteToolWithRetryAsync(request, item.Tool, item.ArgsJson, trace, lang, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "工具执行异常 trace={Trace} tool={Server}.{Tool}", trace, item.Tool.ServerName, item.Tool.Name);
                            results[idx] = (false, Texts.Get("TOOL_EXECUTE_ERROR", lang), true, 0, 0, 0);
                        }
                        finally
                        {
                            sws[idx].Stop();
                        }
                    }).ToList());

                    var errored = results.Count(r => r.Errored);
                    if (errored > 0) usage.ToolErrors += errored;

                    // 子 Agent 用量汇总（delegate_task 派生）
                    foreach (var r in results)
                    {
                        if (r.SubCount > 0)
                        {
                            usage.SubAgentCount += r.SubCount;
                            usage.SubAgentInputTokens += r.SubIn;
                            usage.SubAgentOutputTokens += r.SubOut;
                        }
                    }

                    for (var e = 0; e < execs.Count; e++)
                    {
                        var (call, tool, _, callId) = execs[e];
                        var (ok, text, _, _, _, _) = results[e];
                        messages.Add(LlmChatMessage.ToolResult(call.Id, text));
                        yield return AgentEvent.ToolResult(tool.ServerName, tool.Name,
                            ok, Truncate(text, 800), null, (int)sws[e].ElapsedMilliseconds, trace, callId);
                    }
                }

                // ---- 已用工具集裁剪判定：本轮执行完成后更新 seen 集合，条件满足则下一轮起收窄发送集 ----
                if (trimEnabled && !trimmed && activeNames.Count > trim.MinTools)
                {
                    var used = execs.Select(x => x.Tool.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (used.Length > 0)
                    {
                        // 稳定判定：本轮调用的工具全部是"本轮之前已见过"的 → 稳定轮 +1，否则重置
                        if (used.All(u => seenNames.Contains(u))) stableRounds++;
                        else stableRounds = 0;
                        foreach (var u in used) seenNames.Add(u);

                        // 稳定 2 轮 或 已到第 AfterRounds 轮 → 收窄到 seen 集合（下一轮生效）
                        if (stableRounds >= trim.StableRounds || round >= trim.AfterRounds)
                        {
                            trimmed = true;
                            var before = activeNames.Count;
                            activeNames = new HashSet<string>(seenNames, StringComparer.OrdinalIgnoreCase);
                            _logger.LogInformation("[AgentLoop] tool trim trace={Trace} round={Round} active {Before}->{After} seen={Seen}",
                                trace, round, before, activeNames.Count, seenNames.Count);
                            yield return AgentEvent.ContextEvent("tool_trim",
                                Texts.Get("TOOL_TRIM", lang, before, activeNames.Count), trace);
                        }
                    }
                }

                if (interrupted) break;
                continue; // 进入下一轮 ReAct
            }

            // ---- 模型直接输出正文 ----
            if (outcome.Reasoning.Length > 0)
            {
                yield return AgentEvent.ThinkingEnd(null, trace);
            }
            // 输出被 token 上限截断：明确提示，不静默当作“正常完成”（否则用户会看到“没推理完”却已结束）
            if (outcome.Finish == LlmFinishReason.Length)
            {
                yield return AgentEvent.ContextEvent("truncated", Texts.Get("LLM_LENGTH_TRUNCATED", lang), trace);

                // 自动续写：把已产出的片段作为助手消息落入上下文，再要求模型从截断处接着写。
                // 常见于网关默认 4096 输出上限；不续写的话这一轮要么正文半截、要么（截断在工具调用 JSON 里）
                // 完全没有产出，循环会把"空轮"当成最终答复而静默收尾。
                if (lengthContinues < MaxLengthContinues)
                {
                    lengthContinues++;
                    if (!string.IsNullOrWhiteSpace(outcome.Text))
                    {
                        messages.Add(LlmChatMessage.Assistant(outcome.Text, [], outcome.Reasoning));
                    }
                    messages.Add(LlmChatMessage.User(Texts.Get("LLM_CONTINUE_TRUNCATED", lang)));
                    yield return AgentEvent.ContextEvent("truncated_continue",
                        Texts.Get("LLM_CONTINUE_NOTE", lang, lengthContinues), trace);
                    continue;
                }

                // 多次续写仍被截断：明确标记本次回答不完整，而不是伪装成已完成
                yield return AgentEvent.ContextEvent("incomplete", Texts.Get("LLM_INCOMPLETE", lang), trace);
                break;
            }
            break;
        }

        swAll.Stop();

        // ---- 轮次触顶兜底：仅当真正跑满 maxRounds 轮工具（round 因触顶退出）才提示。
        // 正常"工具轮 + 正文轮"完成时 messages[^1] 也是 tool（正文轮 break 不写入 messages），
        // 仅凭最后一条是 tool 会把正常完成误报为"已达最大轮次"。 ----
        if (!interrupted && round > maxRounds && messages.Count > 0 && messages[^1].Role == "tool")
        {
            yield return AgentEvent.ContextEvent("max_steps",
                Texts.Get("AGENT_MAX_STEPS", lang, maxRounds), trace);
        }

        if (interrupted)
        {
            yield return AgentEvent.Error("INTERRUPTED", Texts.Get("INTERRUPTED", lang), trace);
        }

        yield return AgentEvent.Done(usage, 0m, ttftMs, (int)swAll.ElapsedMilliseconds, trace, model);
    }

    /// <summary>思考阶段生产者：LLM 流式事件写入 Channel（内部捕获异常 → 事件化，不中断会话）</summary>
    private async Task ProduceThinkAsync(
        AgentRunRequest request,
        IReadOnlyList<LlmChatMessage> messages,
        IReadOnlyList<LlmToolDef>? toolDefs,
        string trace,
        string lang,
        RoundOutcome outcome,
        ChannelWriter<AgentEvent> writer,
        CancellationToken ct)
    {
        var reasoningStarted = false;
        // ---------- LLM 容错（高可用）：当前模型"连续失败"（同模型重试耗尽 + 无任何产出）→ 自动切换下一个可用模型重试 ----------
        var failoverExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        LlmHttpException? failoverLastError = null;
        var failoverLastModel = "";
        const int MaxFailovers = 2; // 最多切换 2 次（共尝试 3 个不同模型）
        try
        {
            // 决策请求体与客户端无关，提到容错循环外
            var llmRequest = new LlmRequest
            {
                Messages = messages,
                Tools = toolDefs,
                Stream = true,
                EnableReasoning = true,
                Model = request.ModelOverride,
                ThinkingEnabled = request.ThinkingEnabled,
                ThinkingEffort = request.ThinkingEffort,
                // 显式声明输出上限：不少网关/代理在缺省时只给 4096，会把长回答或长工具调用参数截断，
                // 造成"该轮既无正文也无工具调用"的静默结束（用户只看到会话莫名停止）
                MaxTokens = _policyOptions.Value.MaxOutputTokens > 0 ? _policyOptions.Value.MaxOutputTokens : null,
            };

            ILlmClient client = null!;
            var attempt = 0;
            while (true)
            {
                var produced = false;
                var sw = Stopwatch.StartNew();
                try
                {
                    if (attempt == 0)
                    {
                        client = await _router.SelectClientAsync(request.PreferredProviderId, request.PreferredModelId, lang, ct, request.AllowedModelIds?.ToArray());
                        await NotifySelectionFallbackAsync(request, client, lang, trace, writer, ct);
                    }
                    else
                    {
                        var next = await _router.SelectFailoverClientAsync(
                            request.PreferredProviderId, request.PreferredModelId,
                            failoverExcluded.ToArray(), request.AllowedModelIds?.ToArray(), lang, ct);
                        if (next is null)
                        {
                            // 已无其它可用模型：保留原始失败原因（LLM_ERROR 而非误报"服务不可用"）
                            if (failoverLastError is not null) throw failoverLastError;
                            throw new LlmUnavailableException(Texts.Get("LLM_UNAVAILABLE", lang));
                        }
                        _logger.LogWarning("LLM 容错切换模型 {From} → {To} trace={Trace}", failoverLastModel, next.Model, trace);
                        await writer.WriteAsync(AgentEvent.ContextEvent("failover",
                            Texts.Get("LLM_FAILOVER", lang, failoverLastModel, next.Model), trace), ct);
                        client = next;
                    }

                    outcome.Model = client.Model;

                    // 首块等待提示：周期重发（每 8s）带已等待秒数 → 排队/慢时可见持续进展，不误以为“卡住”
                    var waitingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    using var waitTimer = new System.Threading.Timer(_ =>
                    {
                        var secs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(waitingStarted).TotalSeconds;
                        writer.TryWrite(AgentEvent.ContextEvent("waiting",
                            Texts.Get("LLM_WAITING", lang, secs), trace));
                    }, null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8));

                    try
                    {
                        await foreach (var chunk in client.StreamAsync(llmRequest, ct))
                        {
                            // 首个 chunk（任何类型）到达 → 上游已响应，停止等待提示
                            waitTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                            produced = true;
                            switch (chunk)
                            {
                            case LlmChunk.TextDelta td:
                                if (outcome.TtftMs < 0) outcome.TtftMs = (int)sw.ElapsedMilliseconds;
                                outcome.Text += td.Text;
                                await writer.WriteAsync(new AgentEvent { Kind = "text_delta", Text = td.Text, TraceId = trace }, ct);
                                break;

                            case LlmChunk.ReasoningDelta rd:
                                if (outcome.TtftMs < 0) outcome.TtftMs = (int)sw.ElapsedMilliseconds;
                                if (!reasoningStarted)
                                {
                                    reasoningStarted = true;
                                    await writer.WriteAsync(AgentEvent.ThinkingStart(trace), ct);
                                }
                                outcome.Reasoning += rd.Text;
                                await writer.WriteAsync(AgentEvent.ThinkingDelta(rd.Text, trace), ct);
                                break;

                            case LlmChunk.ToolUse tu:
                                outcome.ToolCalls.Add(tu.Call);
                                break;

                            case LlmChunk.Done done:
                                outcome.Usage = done.Usage;
                                outcome.Finish = done.FinishReason;
                                if (string.IsNullOrEmpty(outcome.Text)) outcome.Text = done.Content ?? "";
                                if (string.IsNullOrEmpty(outcome.Reasoning)) outcome.Reasoning = done.Reasoning ?? "";
                                break;
                            }
                        }
                    }
                    finally
                    {
                        waitTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                    }
                    break; // 决策成功，退出容错循环
                }
                catch (LlmHttpException ex) when (request.LlmFailoverEnabled && attempt < MaxFailovers && !produced && !ct.IsCancellationRequested)
                {
                    failoverExcluded.Add(client.Model.Trim());
                    failoverLastError = ex;
                    failoverLastModel = client.Model;
                    attempt++;
                    _logger.LogWarning("LLM 容错：模型 {Model} 连续失败 HTTP {Code}，切换下一可用模型 trace={Trace}",
                        client.Model, ex.StatusCode, trace);
                }
                catch (LlmUnavailableException ex)
                {
                    outcome.LlmUnavailable = true;
                    _logger.LogError("LLM 不可用 trace={Trace}: {Msg}", trace, ex.Message);
                    await writer.WriteAsync(AgentEvent.Error("LLM_UNAVAILABLE", Texts.Get("LLM_UNAVAILABLE", lang), trace), ct);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            outcome.Interrupted = true;
            _logger.LogWarning("Agent 思考被中断 trace={Trace}", trace);
            try
            {
                await writer.WriteAsync(AgentEvent.Error("INTERRUPTED", Texts.Get("INTERRUPTED", lang), trace), CancellationToken.None);
            }
            catch (Exception)
            {
                // 写入失败忽略
            }
        }
        catch (LlmUnavailableException ex)
        {
            outcome.LlmUnavailable = true;
            _logger.LogError(ex, "LLM 不可用 trace={Trace}", trace);
            try
            {
                await writer.WriteAsync(AgentEvent.Error("LLM_UNAVAILABLE", Texts.Get("LLM_UNAVAILABLE", lang), trace), CancellationToken.None);
            }
            catch (Exception)
            {
                // ignore
            }
        }
        catch (Exception ex)
        {
            outcome.Failed = true;
            _logger.LogError(ex, "LLM 调用异常 trace={Trace}", trace);
            try
            {
                // HTTP 状态类错误把状态码透传给用户（如网关 500：已自动重试仍失败），诊断友好
                var message = ex is NextChats.Core.Clients.LlmHttpException httpEx
                    ? Texts.Get("LLM_ERROR_HTTP", lang, httpEx.StatusCode)
                    : Texts.Get("LLM_ERROR", lang);
                await writer.WriteAsync(AgentEvent.Error("LLM_ERROR", message, trace), CancellationToken.None);
            }
            catch (Exception)
            {
                // ignore
            }
        }
        finally
        {
            // 通道必须收尾，否则消费者会无限等待 → 流永不结束
            writer.TryComplete();
        }
    }

    /// <summary>
    /// 用户选择了供应商/模型，但运行时被降级（不可用/熔断/模型被替换）时，
    /// 向事件流发 context 提示，让“实际用的是什么”对用户透明。
    /// </summary>
    private async Task NotifySelectionFallbackAsync(
        AgentRunRequest request, ILlmClient client, string lang, string trace,
        ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        if (!request.PreferredProviderId.HasValue || request.PreferredProviderId.Value == Guid.Empty) return;
        try
        {
            var actual = await _router.SelectAsync(request.PreferredProviderId.Value, ct);
            if (actual is null || actual.Id != request.PreferredProviderId.Value)
            {
                await writer.WriteAsync(AgentEvent.ContextEvent("fallback",
                    Texts.Get("LLM_FALLBACK", lang, actual?.Name ?? "?", client.Model), trace), ct);
                return;
            }
            if (request.PreferredModelId.HasValue && request.PreferredModelId.Value != Guid.Empty)
            {
                var model = actual.Models.FirstOrDefault(m => m.Id == request.PreferredModelId.Value);
                if (model is null || !string.Equals(model.Name.Trim(), client.Model.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteAsync(AgentEvent.ContextEvent("fallback",
                        Texts.Get("LLM_MODEL_FALLBACK", lang, actual.Name, client.Model), trace), ct);
                }
            }
        }
        catch (Exception)
        {
            // 提示失败不致命：跳过
        }
    }

    /// <summary>工具执行失败前缀（固定符号，非本地化文案；外部工具结果不以该前缀标记失败）</summary>
    private const string ErrorMarker = "❌";

    /// <summary>执行工具：错误进循环 + 重试策略（退避），最终失败以 tool result 回灌给模型。
    /// 返回 (成功, 结果文本, 是否最终失败, 子Agent数, 子Agent输入tokens, 子Agent输出tokens)——失败计数由调用方统一统计（并发执行时避免共享计数竞态）</summary>
    private async Task<(bool Success, string Text, bool Errored, int SubCount, int SubIn, int SubOut)> ExecuteToolWithRetryAsync(
        AgentRunRequest request, UnifiedTool tool, string argsJson, string trace, string lang, CancellationToken ct)
    {
        var maxAttempts = 1 + Math.Max(0, _policyOptions.Value.MaxToolRetries);
        string lastError = Texts.Get("TOOL_EXECUTE_FAILED", lang);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var result = await request.ToolExecutor(tool, argsJson, trace, ct);
                if (result.Success)
                {
                    return (true, result.ResultText, false, result.SubAgentCount, result.SubAgentInputTokens, result.SubAgentOutputTokens);
                }
                lastError = result.ErrorMessage ?? lastError;
                // 瞬时错误（连接/超时）才重试；业务错误（MCP_TOOL_ERROR 等）直接回灌
                if (!result.Retryable || attempt >= maxAttempts)
                {
                    return (false, $"{ErrorMarker} {result.ErrorCode ?? "TOOL_ERROR"}: {lastError}", true, 0, 0, 0);
                }
                await Task.Delay(_policyOptions.Value.ToolRetryDelayMs * attempt, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "工具执行异常 trace={Trace} tool={Server}.{Tool} attempt={Attempt}", trace, tool.ServerName, tool.Name, attempt);
                lastError = Texts.Get("TOOL_EXECUTE_ERROR", lang);
                if (attempt >= maxAttempts) break;
                await Task.Delay(_policyOptions.Value.ToolRetryDelayMs * attempt, ct);
            }
        }
        return (false, $"{ErrorMarker} {lastError}", true, 0, 0, 0);
    }

    private static JsonObject? ToSchema(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson)) return null;
        try
        {
            return JsonNode.Parse(schemaJson) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static async Task SafeAwait(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // 生产者异常已事件化，忽略
        }
    }
}
