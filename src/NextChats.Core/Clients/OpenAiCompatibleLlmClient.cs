using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NextChats.Core.Abstractions;
using NextChats.Core.Domain;
using NextChats.Core.Entities;
using NextChats.Core.Services;

namespace NextChats.Core.Clients;

/// <summary>
/// OpenAI 兼容 Chat Completions 客户端（支持流式 + 工具调用 + reasoning_content + usage）。
/// 鉴权：每次请求携带 Bearer API Key（按供应商解密，不入共享 HttpClient 默认头，避免串供应商）。
/// 思考模式：由聊天全局开关/强度（LlmRequest）＋ 供应商思考参数模式（ThinkingParam）统一驱动；
/// 模型级思考力度配置已废弃（管理页不再暴露）。
/// </summary>
public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private readonly LlmProvider _provider;
    private readonly string _model;
    private readonly HttpClient _http;
    private readonly ISecurityService _security;
    private readonly ILogger _logger;
    private readonly int _maxConcurrentStreams;

    /// <summary>供应商级流式并发门闩（跨实例共享）：多会话/子代理同时推理时限制打到上游的并发流，
    /// 避免并发洪峰把网关压出 HTTP 500（表现为"等待模型响应"后失败）。键 = 供应商 Id。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> StreamGates = new();

    public OpenAiCompatibleLlmClient(LlmProvider provider, string model, HttpClient http, ISecurityService security, ILogger logger, int maxConcurrentStreams = 0)
    {
        _provider = provider;
        _model = model;
        _http = http;
        _security = security;
        _logger = logger;
        _maxConcurrentStreams = Math.Max(0, maxConcurrentStreams);
    }

    public string ProviderName => _provider.Name;

    public string Model => _model;

    /// <summary>附加 Bearer 鉴权（仅当配置了密钥；解密后 Trim 防御粘贴空白）</summary>
    private void ApplyAuth(HttpRequestMessage req)
    {
        if (string.IsNullOrWhiteSpace(_provider.ApiKeyEncrypted)) return;
        var key = _security.DecryptSecret(_provider.ApiKeyEncrypted)?.Trim();
        if (!string.IsNullOrWhiteSpace(key))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var completeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        completeCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _provider.TimeoutSeconds)));

        for (var attempt = 1; ; attempt++)
        {
            using var payload = BuildPayload(request, stream: false);
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildChatUrl()) { Content = payload };
            ApplyAuth(req);
            using var resp = await _http.SendAsync(req, completeCts.Token);
            var body = await resp.Content.ReadAsStringAsync(completeCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                // 上游 400：max_tokens 超过该模型输出上限（各模型上限不一：llm-cs 网关 OpenAI 通道普遍 65536，
                // Anthropic 系如 claude-haiku-4-5 为 64000）。解析上限后降级 MaxTokens 重发一次，
                // 避免此类参数错误每次调用都直接失败。
                if (code == 400 && request.MaxTokens is > 0)
                {
                    var cap = ParseMaxTokensCap(body);
                    if (cap > 0 && request.MaxTokens > cap)
                    {
                        _logger.LogWarning("LLM 上游 max_tokens 超限（{Provider}/{Model}），降级 {Old}→{New} 重发：{Body}",
                            _provider.Name, _model, request.MaxTokens, cap, MaskBody(body));
                        request = request with { MaxTokens = cap };
                        completeCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _provider.TimeoutSeconds)));
                        continue;
                    }
                }
                // 上游瞬时故障（5xx / 408 / 429）自动重试：总尝试 4 次（初试 + 3 次重试），指数退避 500/1000/2000ms
                var retryable = code == 408 || code == 429 || code >= 500;
                if (attempt < 4 && retryable && !ct.IsCancellationRequested)
                {
                    completeCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _provider.TimeoutSeconds)));
                    var delayMs = 500 * (1 << (attempt - 1));
                    _logger.LogWarning("LLM 上游瞬时故障 HTTP {Code}（{Provider}/{Model}），第 {Attempt} 次重试（{Delay}ms）：{Body}",
                        code, _provider.Name, _model, attempt, delayMs, MaskBody(body));
                    await Task.Delay(delayMs, ct);
                    continue;
                }
                throw new LlmHttpException(code, MaskBody(body));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var choice = root.GetProperty("choices")[0];
            var msg = choice.TryGetProperty("message", out var m) ? m : default;
            var content = msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var reasoning = msg.ValueKind == JsonValueKind.Object ? GetStringProp(msg, "reasoning_content", "reasoning") : null;
            var toolCalls = ParseToolCalls(msg);

            var usage = ParseUsage(root, request);
            var finish = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;
            sw.Stop();

            return new LlmResult(
                LlmChatMessage.Assistant(content, toolCalls, reasoning),
                usage,
                finish == "tool_calls" ? LlmFinishReason.ToolCalls : finish == "length" ? LlmFinishReason.Length : LlmFinishReason.Stop,
                _model,
                (int)sw.ElapsedMilliseconds,
                (int)sw.ElapsedMilliseconds);
        }
    }

    /// <summary>按候选字段名顺序读取字符串属性（兼容 reasoning_content / reasoning 等网关差异），无则返回 null。</summary>
    private static string? GetStringProp(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // ---- 供应商级并发门闩：饱和时排队（等待期间前端持续显示"等待模型响应"），防止并发压垮上游 ----
        SemaphoreSlim? gate = null;
        var gateAcquired = false;
        if (_maxConcurrentStreams > 0)
        {
            gate = StreamGates.GetOrAdd(_provider.Id, _ => new SemaphoreSlim(_maxConcurrentStreams, _maxConcurrentStreams));
            var gateWaitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            await gate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            var queueMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(gateWaitStarted).TotalMilliseconds;
            if (queueMs > 1000)
            {
                _logger.LogInformation("LLM 流式排队 {QueueMs}ms provider={Provider} model={Model} 并发={Concurrent}",
                    queueMs, _provider.Name, _model, _maxConcurrentStreams);
            }
            // 排队过久通常意味着有“已中断但未收尾”的流占着门闩：打 WRN 便于定位（不会静默挂死）
            if (queueMs > 30_000)
            {
                _logger.LogWarning("LLM 流式排队超 30s（可能有流未释放并发门闩）{QueueMs}ms provider={Provider} model={Model}",
                    queueMs, _provider.Name, _model);
            }
        }
        try
        {
        // 首 token 等待上限 = 供应商 TimeoutSeconds（默认 120s）；首个内容块到达后计时作废。
        // 不设“总时长”限制：长思考 + 长流式输出可能持续数分钟，中途掐断会导致推理中断。
        using var firstTokenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = 0;

        while (true)
        {
            attempts++;
            // 每次（重）请求重新开始首 token 计时
            firstTokenCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _provider.TimeoutSeconds)));

            using var payload = BuildPayload(request, stream: true);
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildChatUrl()) { Content = payload };
            ApplyAuth(req);
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, firstTokenCts.Token);
            }
            catch (OperationCanceledException) when (firstTokenCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new LlmHttpException(408, $"first token timeout after {Math.Max(5, _provider.TimeoutSeconds)}s");
            }
            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(ct);
                    var code = (int)resp.StatusCode;
                    var msg = $"HTTP {code}: {MaskBody(errBody)}";
                    // 上游 400：max_tokens 超过该模型输出上限（各模型上限不一：llm-cs 网关 OpenAI 通道普遍 65536，
                    // Anthropic 系如 claude-haiku-4-5 为 64000）。解析上限后降级 MaxTokens 重发一次，
                    // 避免此类参数错误每次调用都直接失败。
                    if (code == 400 && request.MaxTokens is > 0)
                    {
                        var cap = ParseMaxTokensCap(errBody);
                        if (cap > 0 && request.MaxTokens > cap)
                        {
                            _logger.LogWarning("LLM 上游 max_tokens 超限（{Provider}/{Model}），降级 {Old}→{New} 重发：{Body}",
                                _provider.Name, _model, request.MaxTokens, cap, MaskBody(errBody));
                            request = request with { MaxTokens = cap };
                            continue;
                        }
                    }
                    // 上游瞬时故障（5xx / 408 / 429）自动重试：总尝试 6 次（初试 + 5 次重试），指数退避 1/2/4/8/16s（约 31s 窗口）。
                    // 仅“首块未产出”前重试（进入 ReadChunksAsync 后不再重试）。
                    // 网关 500/429 多为瞬时（上游排队/过载，通常几秒内自愈），长退避让流“扛过”故障自动恢复，
                    // 而不是等待提示后直接失败——用户“重新问就好了”的场景即源于此。
                    // 业务性不可用不重试：distributor/new-api 的 model_not_found / “无可用渠道”在渠道修复前必然再次失败，
                    // 退避重试只会让用户在“正在等待模型响应”里空等 ~31s，随后才容错切换——直接抛错立即触发容错。
                    var retryable = (code == 408 || code == 429 || code >= 500) && !IsModelUnavailableError(errBody);
                    if (attempts < 6 && retryable && !ct.IsCancellationRequested)
                    {
                        var delayMs = 1000 * (1 << (attempts - 1));
                        _logger.LogWarning("LLM 上游瞬时故障 HTTP {Code}（{Provider}/{Model}），第 {Attempt} 次重试（{Delay}ms）：{Body}",
                            code, _provider.Name, _model, attempts, delayMs, MaskBody(errBody));
                        await Task.Delay(delayMs, ct);
                        continue;
                    }
                    throw new LlmHttpException(code, msg);
                }
                await foreach (var chunk in ReadChunksAsync(resp, request, ct)) yield return chunk;
            }
            yield break;
        }
        }
        finally
        {
            // 只有真正获取到门闩才释放（防御性：避免 WaitAsync 抛取消后误 Release 导致并发上限被放大）
            if (gateAcquired) gate?.Release();
        }
    }

    /// <summary>读取并解析 SSE 响应主体。仅“首块未产出”之前允许上层重试；进入此处后不再重试。</summary>
    private async IAsyncEnumerable<LlmChunk> ReadChunksAsync(
        HttpResponseMessage resp,
        LlmRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var firstChunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        firstChunkCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _provider.TimeoutSeconds)));
        var firstChunkSeen = false;

        var sw = Stopwatch.StartNew();
        var ttft = -1;
        var textSb = new StringBuilder();
        var reasoningSb = new StringBuilder();
        var toolAggregators = new Dictionary<int, (string Name, StringBuilder Args)>();
        LlmUsage? usage = null;
        var finish = "stop";

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        // 首块超时须真正生效：把 firstChunkCts 作为读取 token —— 上游“200 响应头 + 流式 body 迟迟不产出
        // data: 事件”（如网关吞掉请求）时，ReadLineAsync 将在首块超时后中止（否则会无限死等，只能用户中断）。
        // 首个 data: 到达后取消计时（总时长不设上限：长思考/长流式输出不做中断）。
        var e = SseParser.ReadDataAsync(stream, firstChunkCts.Token).GetAsyncEnumerator(firstChunkCts.Token);
        await using (e)
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await e.MoveNextAsync();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 首块超时（上游吞掉请求不往下发）→ 转 408；用户主动中断(ct)则正常传播取消，不误报
                    throw new LlmHttpException(408, $"first chunk timeout after {Math.Max(5, _provider.TimeoutSeconds)}s");
                }
                if (!moved) break;
                var data = e.Current;
                if (!firstChunkSeen)
                {
                    firstChunkSeen = true;
                    firstChunkCts.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
                }
                using var doc = SseParser.Parse(data);
                if (doc is null) continue;
                var root = doc.RootElement;

                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    usage = new LlmUsage(GetInt(u, "prompt_tokens"), GetInt(u, "completion_tokens"), 0, GetCacheTokens(u));
                }

                if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                {
                    if (root.TryGetProperty("error", out var err))
                    {
                        throw new LlmHttpException(400, err.ToString());
                    }
                    continue;
                }

                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(fr.GetString()))
                {
                    finish = fr.GetString()!;
                }
                if (!choice.TryGetProperty("delta", out var delta)) continue;

                // 思考内容字段名兼容：OpenAI/DeepSeek 官方用 reasoning_content；llm-cs 网关（vLLM 中转）用 reasoning
                var reasoningText = GetStringProp(delta, "reasoning_content", "reasoning");
                if (!string.IsNullOrEmpty(reasoningText))
                {
                    reasoningSb.Append(reasoningText);
                    // 尊重产品开关：关闭思考模式时仍累积（用于 usage 估算/历史回传），但不向客户端产出思考增量
                    if (request.ThinkingEnabled)
                    {
                        if (ttft < 0) ttft = (int)sw.ElapsedMilliseconds;
                        yield return new LlmChunk.ReasoningDelta(reasoningText);
                    }
                    continue;
                }

                if (delta.TryGetProperty("content", out var dc) && dc.ValueKind == JsonValueKind.String)
                {
                    var t = dc.GetString();
                    if (!string.IsNullOrEmpty(t))
                    {
                        if (ttft < 0) ttft = (int)sw.ElapsedMilliseconds;
                        textSb.Append(t);
                        yield return new LlmChunk.TextDelta(t);
                        continue;
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var tcs))
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var idx = tc.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0;
                        if (!toolAggregators.TryGetValue(idx, out var agg))
                        {
                            toolAggregators[idx] = ("", new StringBuilder());
                            agg = toolAggregators[idx];
                        }
                        if (tc.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(name.GetString()))
                            {
                                toolAggregators[idx] = (name.GetString()!, agg.Args);
                            }
                            if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                            {
                                agg.Args.Append(args.GetString());
                            }
                        }
                    }
                    if (ttft < 0) ttft = (int)sw.ElapsedMilliseconds;
                }
            }
        }

        sw.Stop();
        usage ??= EstimateUsage(request, textSb.ToString(), reasoningSb.ToString());

        // 输出被长度上限截断时不执行半截工具调用：此时 tool_calls 的 JSON 往往只写了一半，
        // 解析失败会退化成"空参数调用"（曾导致 get_mr 漏参数），正确做法是让上层按截断续写/重发。
        var truncated = string.Equals(finish, "length", StringComparison.OrdinalIgnoreCase);

        if (!truncated && toolAggregators.Count > 0)
        {
            foreach (var (idx, (name, argsSb)) in toolAggregators.OrderBy(kv => kv.Key))
            {
                var argsJson = argsSb.ToString();
                JsonObject? args = null;
                if (!string.IsNullOrEmpty(argsJson))
                {
                    try { args = JsonNode.Parse(argsJson) as JsonObject; } catch (JsonException) { /* 忽略非法参数 */ }
                }
                var id = $"call_{Guid.NewGuid():N}"[..16];
                yield return new LlmChunk.ToolUse(new LlmToolCall(id, name, args));
            }
        }

        // 兼容网关收尾语义差异：部分网关在工具调用块之后仍以 finish_reason="stop"（而非 "tool_calls"）收尾
        // （例如 gemini gateway：上游 Gemini 工具调用后 finishReason=STOP，映射为 stop）。
        // 只要本流确实聚合到工具调用，就把完成语义规范为 ToolCalls，否则工具轮会被整轮丢弃。
        // 另外必须完整映射 "length"：漏掉它会让被截断的一轮退化为 Stop，上层便当成"模型已给出最终答复"
        // 而静默收尾（用户只看到会话莫名结束、无任何提示）。
        var hasToolCalls = !truncated && toolAggregators.Count > 0;
        var finishReason = truncated
            ? LlmFinishReason.Length
            : hasToolCalls || finish == "tool_calls" ? LlmFinishReason.ToolCalls : LlmFinishReason.Stop;
        yield return new LlmChunk.Done(usage, finishReason, _model, textSb.ToString(), reasoningSb.ToString());
    }

    private string BuildChatUrl()
    {
        var baseUrl = (_provider.BaseUrl ?? "").TrimEnd('/');
        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return baseUrl;
        return $"{baseUrl}/chat/completions";
    }

    /// <summary>
    /// 把 MCP 工具的 JSON Schema 转成网关（尤其是 Gemini 的 function_declarations）能接受的子集：
    /// Gemini 只允许 OpenAPI 子集，属性 schema 的 type 必须是标量（string/number/integer/boolean/array/object）
    /// 且不能出现 "value" 等非法字段；此处做深拷贝后逐属性规整，不改动原 InputSchema（多轮复用）。
    /// </summary>
    private static JsonObject SanitizeToolSchema(JsonObject? schema)
    {
        if (schema is null) return new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        var copy = (JsonObject)schema.DeepClone();
        SanitizeNode(copy);
        return copy;
    }

    private static readonly HashSet<string> GeminiTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "string", "number", "integer", "boolean", "array", "object",
    };

    private static void SanitizeNode(JsonObject node)
    {
        // 属性节点：type 必须是 Gemini 认可的标量类型，否则降级为 string
        if (node["type"] is JsonValue tv && tv.TryGetValue<string>(out var t))
        {
            if (!GeminiTypes.Contains(t)) node["type"] = "string";
        }
        else if (node["type"] is JsonArray ta)
        {
            // OpenAPI 不允许 type 为数组（["string","null"]）：取第一个非 null 的标量
            string? pick = null;
            foreach (var x in ta)
            {
                if (x is JsonValue jv && jv.TryGetValue<string>(out var s) && s != "null" && GeminiTypes.Contains(s))
                {
                    pick = s;
                    break;
                }
            }
            node["type"] = pick ?? "string";
        }
        else if (node["type"] is JsonObject to)
        {
            // 畸形写法：type 被写成了一个 schema 对象（如 {"type":{"type":"array","items":{...}}}）。
            // 这会让 Gemini 把 type 当成标量读取并报 "Starting an object on a scalar field"。
            // 把内层 schema 的 type/items 提升到当前节点，保留数组语义；无法识别则降级为 string。
            var innerType = to["type"] is JsonValue itv && itv.TryGetValue<string>(out var its) && GeminiTypes.Contains(its)
                ? its
                : "string";
            node["type"] = innerType;
            if (innerType == "array" && node["items"] is null && to["items"] is JsonObject innerItems)
            {
                node["items"] = innerItems.DeepClone();
            }
        }

        // Gemini 对 "default": null 也会拒绝，直接移除 null 默认值
        if (node["default"] is null && node.ContainsKey("default")) node.Remove("default");

        // 对象/数组中的 value 字段若是对象，Gemini 会报 "Starting an object on a scalar field"
        if (node["properties"] is JsonObject props)
        {
            foreach (var kv in props)
            {
                if (kv.Value is JsonObject child) SanitizeNode(child);
                else props[kv.Key] = new JsonObject { ["type"] = "string" };
            }
        }
        if (node["items"] is JsonObject items) SanitizeNode(items);
        if (node["value"] is JsonObject valueNode)
        {
            // 标量字段（如 property.value）误写为对象：改为字符串描述，避免 Gemini 类型冲突
            node["value"] = valueNode.ToJsonString();
        }
    }

    private HttpContent BuildPayload(LlmRequest request, bool stream)
    {
        var payload = new JsonObject
        {
            ["model"] = request.Model ?? _model,
            ["stream"] = stream,
        };
        if (request.Temperature.HasValue) payload["temperature"] = request.Temperature.Value;
        if (request.MaxTokens.HasValue) payload["max_tokens"] = request.MaxTokens.Value;

        // 思考模式（聊天窗口全局开关 + 强度档位）——按供应商「思考参数模式」下发：
        //   None（默认，llm-cs 等网关推荐）：开启/关闭都不发送任何思考参数，交给网关默认行为
        //   DeepSeek（官方 API）：严格按官方协议 —— thinking 对象只含 type（enabled/disabled），
        //     思考强度 reasoning_effort 是独立的顶层字段（SDK 对应 extra_body={"thinking":{"type":"enabled"}} + reasoning_effort="high"）
        //   Qwen（DashScope/vLLM 兼容）：开启发 enable_thinking:true + 顶层 effort；关闭发 enable_thinking:false
        //   OpenAIEffort：开启仅发 reasoning_effort；关闭不发
        // 强度档位（实证 llm-cs 网关 = vLLM 平台，校验枚举 low/medium/xhigh；DeepSeek 官方 = low/high/max）：
        //   UI 档 low→low；medium→medium(Gateway)/high(官方)；high→xhigh(Gateway)/high(官方)；max→xhigh(Gateway)/max(官方)
        if (request.ThinkingEnabled)
        {
            // llm-cs 网关（vLLM）：xhigh/medium/low（发 high/max 会被 400 拒绝）
            var isGateway = !(_provider.BaseUrl?.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase) == true);
            var thinkingWire = request.ThinkingEffort switch
            {
                LlmThinkingEffort.Low => "low",
                LlmThinkingEffort.Medium => isGateway ? "medium" : "high",
                LlmThinkingEffort.High => isGateway ? "xhigh" : "high",
                _ => isGateway ? "xhigh" : "max",
            };
            switch (_provider.ThinkingParam)
            {
                case "DeepSeek":
                    // 官方要求：thinking 里只放 type，reasoning_effort 独立顶层（多放字段会被官方严格校验拒绝/忽略）
                    payload["reasoning_effort"] = thinkingWire;
                    payload["thinking"] = new JsonObject { ["type"] = "enabled" };
                    break;
                case "Qwen":
                    // llm-cs Qwen：思考开关 enable_thinking + 顶层 effort（low/medium/xhigh）
                    payload["enable_thinking"] = true;
                    payload["reasoning_effort"] = thinkingWire;
                    break;
                case "OpenAIEffort":
                    payload["reasoning_effort"] = thinkingWire;
                    break;
                default:
                    // None：不发送（网关默认行为）
                    break;
            }
        }
        else if (_provider.ThinkingParam == "DeepSeek")
        {
            // 显式关闭（官方协议支持 type:disabled）
            payload["thinking"] = new JsonObject { ["type"] = "disabled" };
        }
        else if (_provider.ThinkingParam == "Qwen")
        {
            payload["enable_thinking"] = false;
        }

        if (request.Tools is { Count: > 0 })
        {
            // 注意：多轮 Agent 循环会复用同一套工具定义；InputSchema 必须深拷贝，否则同一 JsonNode
            // 二次挂载到新 payload 树会抛 "The node already has a parent" → LLM 调用中断。
            // 防御性去重：上游多 MCP 服务器若由于任何原因存在同名函数，在此做最终兜底，避免触发 OpenAI / Gemini 400 重复函数声明错误
            var seenToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toolDefs = new List<JsonObject>();
            foreach (var t in request.Tools)
            {
                if (!seenToolNames.Add(t.Name)) continue;
                toolDefs.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = SanitizeToolSchema(t.InputSchema),
                    },
                });
            }

            if (toolDefs.Count > 0)
            {
                payload["tools"] = new JsonArray(toolDefs.ToArray());
                payload["tool_choice"] = "auto";
            }
        }

        // 思考模式下思维链须回传：携带 tools 的对话轮，assistant 消息必须带 reasoning_content 回传，
        // 否则 DeepSeek 官方 API 返回 400（工具调用场景强制要求；无 tools 传了也会被忽略）
        payload["messages"] = BuildMessages(request.Messages, payload.ContainsKey("tools"));

        if (stream)
        {
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        return new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
    }

    private static JsonArray BuildMessages(IReadOnlyList<LlmChatMessage> messages, bool includeReasoning = false)
    {
        var arr = new JsonArray();
        foreach (var m in messages)
        {
            var o = new JsonObject { ["role"] = m.Role };
            // 多模态：带图片的 user 消息用 content 数组（text + image_url data URI），否则纯文本字符串
            if (m.Images is { Count: > 0 })
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(m.Content)) parts.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
                foreach (var img in m.Images)
                {
                    var mime = string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType;
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{img.Base64}" },
                    });
                }
                o["content"] = parts;
            }
            else
            {
                o["content"] = m.Content ?? "";
            }
            if (m.ToolCallId is not null) o["tool_call_id"] = m.ToolCallId;
            // DeepSeek 官方协议：携带 tools 的对话轮，assistant 的 reasoning_content 必须回传（否则 400）
            if (includeReasoning && m.Role == "assistant" && !string.IsNullOrEmpty(m.Reasoning))
            {
                o["reasoning_content"] = m.Reasoning;
            }
            if (m.ToolCalls is { Count: > 0 })
            {
                o["tool_calls"] = new JsonArray(m.ToolCalls.Select(tc => new JsonObject
                {
                    ["id"] = tc.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tc.Name,
                        ["arguments"] = tc.Arguments?.ToJsonString() ?? "{}",
                    },
                }).ToArray());
            }
            arr.Add(o);
        }
        return arr;
    }

    private static IReadOnlyList<LlmToolCall>? ParseToolCalls(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("tool_calls", out var tcs) || tcs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var calls = new List<LlmToolCall>();
        foreach (var tc in tcs.EnumerateArray())
        {
            // 供应商缺 id 或返回 "id": null / 空串时补一个，否则回传工具结果时 tool_call_id 为空会被拒
            var id = tc.TryGetProperty("id", out var idp) ? idp.GetString() : null;
            if (string.IsNullOrEmpty(id)) id = $"call_{Guid.NewGuid():N}";
            var name = tc.TryGetProperty("function", out var fn) && fn.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
            var argsStr = tc.TryGetProperty("function", out var fn2) && fn2.TryGetProperty("arguments", out var ap) ? ap.GetString() : null;
            JsonObject? args = null;
            if (!string.IsNullOrEmpty(argsStr))
            {
                try { args = JsonNode.Parse(argsStr!) as JsonObject; } catch (JsonException) { /* ignore */ }
            }
            calls.Add(new LlmToolCall(id, name, args));
        }
        return calls;
    }

    private static LlmUsage ParseUsage(JsonElement root, LlmRequest request)
    {
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            // OpenAI 兼容协议：reasoning_token 通常在 usage.completion_tokens_details.reasoning_tokens（DeepSeek R1 / K1 等）
            var reasoning = 0;
            if (u.TryGetProperty("completion_tokens_details", out var det) && det.ValueKind == JsonValueKind.Object)
            {
                reasoning = GetInt(det, "reasoning_tokens");
            }
            return new LlmUsage(GetInt(u, "prompt_tokens"), GetInt(u, "completion_tokens"), reasoning, GetCacheTokens(u));
        }
        // 兜底估算
        var promptChars = request.Messages.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(tc => tc.Name.Length + (tc.Arguments?.ToJsonString().Length ?? 0)) ?? 0));
        return new LlmUsage(promptChars / 4, 0);
    }

    private static LlmUsage EstimateUsage(LlmRequest request, string text, string reasoning)
    {
        var promptChars = request.Messages.Sum(m => m.Content?.Length ?? 0);
        return new LlmUsage(promptChars / 4, (text.Length + reasoning.Length) / 4);
    }

    private static int GetInt(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;

    /// <summary>解析“提示词命中缓存”的 token 数（多协议候选字段，取第一个非 0 值）：
    /// OpenAI/Azure：usage.prompt_tokens_details.cached_tokens；DeepSeek：usage.prompt_cache_hit_tokens；Anthropic 风格：usage.cache_read_input_tokens</summary>
    private static int GetCacheTokens(JsonElement u)
    {
        if (u.TryGetProperty("prompt_tokens_details", out var det) && det.ValueKind == JsonValueKind.Object)
        {
            var cached = GetInt(det, "cached_tokens");
            if (cached > 0) return cached;
        }
        var hit = GetInt(u, "prompt_cache_hit_tokens");
        if (hit > 0) return hit;
        return GetInt(u, "cache_read_input_tokens");
    }

    private static string MaskBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                return (msg ?? "unknown")[..Math.Min(300, msg?.Length ?? 0)];
            }
        }
        catch (JsonException) { /* 非 JSON */ }
        return body[..Math.Min(300, body.Length)];
    }

    /// <summary>从上游 400 错误体中解析模型 max_tokens 输出上限：
    /// 优先精确形态 "max_tokens: 65536 > 64000"（Anthropic 直连/兼容网关），
    /// 其次 "maximum allowed … N" / "maximum is N" 等人类可读形态。解析不到返回 0。</summary>
    private static int ParseMaxTokensCap(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return 0;
        var m = Regex.Match(body, @"max_tokens[:\s]*\d+\s*>\s*(\d+)", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(body, @"maximum\s+allowed\b[^\d]{0,80}(\d{4,6})", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(body, @"maximum\s+(?:is|of)\s*(\d{4,6})", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var cap) && cap >= 1024) return cap;
        return 0;
    }

    /// <summary>判定上游业务性不可用（重试无意义）：
    /// distributor/new-api 的 model_not_found / “无可用渠道 / no available channel” 表示渠道配置缺失或已停用，
    /// 在渠道修复前必然再次失败；部分网关对未加载模型也报 model_not_ready。此类错误直接抛错，
    /// 交由上层立即执行 LLM 容错切换（同供应商其它模型或其它健康供应商），而不是退避重试空等。</summary>
    private static bool IsModelUnavailableError(string errBody)
    {
        if (string.IsNullOrWhiteSpace(errBody)) return false;
        var lower = errBody.ToLowerInvariant();
        return lower.Contains("model_not_found", StringComparison.Ordinal)
            || lower.Contains("model not found", StringComparison.Ordinal)
            || lower.Contains("model_not_ready", StringComparison.Ordinal)
            || lower.Contains("无可用渠道", StringComparison.Ordinal)
            || lower.Contains("no available channel", StringComparison.Ordinal)
            || lower.Contains("channel_not_found", StringComparison.Ordinal);
    }
}

/// <summary>LLM HTTP 调用异常（只带状态码与脱敏后的消息，不暴露 Endpoint/Header）</summary>
public sealed class LlmHttpException : Exception
{
    public int StatusCode { get; }

    public LlmHttpException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
