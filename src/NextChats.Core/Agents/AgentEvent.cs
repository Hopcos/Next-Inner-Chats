using NextChats.Core.Clients;

namespace NextChats.Core.Agents;

/// <summary>
/// Agent 事件（SSE 双向协议：前端据此渲染流式文本 / 可折叠思考 / 工具卡片 / 审批弹窗）。
/// 单一类 + Kind 判别字段，便于 JSON 序列化与前端分发。
/// </summary>
public sealed class AgentEvent
{
    public required string Kind { get; init; }

    public string? TraceId { get; init; }

    public string? Text { get; init; }

    public string? Reason { get; init; }

    public string? ServerName { get; init; }

    public string? ToolName { get; init; }

    public string? ArgumentsJson { get; init; }

    public string? ResultPreview { get; init; }

    public bool? Success { get; init; }

    public int? ToolCallId { get; init; }

    public int? DurationMs { get; init; }

    public int? Attempt { get; init; }

    public string? ErrorCode { get; init; }

    public Guid? ApprovalId { get; init; }

    public string? ApprovalStatus { get; init; }

    public int? Round { get; init; }

    public string? MessageId { get; init; }

    public string? Code { get; init; }

    public string? Message { get; init; }

    public int? PromptTokens { get; init; }

    public int? CompletionTokens { get; init; }

    public int? ReasoningTokens { get; init; }

    public int? CacheTokens { get; init; }

    public int? TotalTokens { get; init; }

    public int? Rounds { get; init; }

    public int? ToolCalls { get; init; }

    public int? SubAgentCount { get; init; }

    public int? SubAgentInputTokens { get; init; }

    public int? SubAgentOutputTokens { get; init; }

    public int? PlannerInputTokens { get; init; }

    public int? PlannerOutputTokens { get; init; }

    public decimal? Cost { get; init; }

    public int? TtftMs { get; init; }

    public int? TotalMs { get; init; }

    /// <summary>图片识别（视觉 MCP 工具）总耗时（ms）；0/空 = 本次无图片识别</summary>
    public int? OcrMs { get; init; }

    public string? Model { get; init; }

    public JsonUsage? Usage { get; init; }

    // ---------- 团队协作（team_* 事件） ----------

    /// <summary>工程师 Id（会话级 TeamEngineer.Id）</summary>
    public Guid? EngineerId { get; init; }

    /// <summary>工程师名称（责任/协助工程师展示名）</summary>
    public string? Engineer { get; init; }

    /// <summary>团队轮次（1-based）</summary>
    public int? TeamRound { get; init; }

    /// <summary>团队阶段：solution=责任方案 / suggestion=协助建议 / eval=责任评估 / final=最终结果</summary>
    public string? TeamPhase { get; init; }

    public static AgentEvent ThinkingStart(string traceId) => new() { Kind = "thinking_start", TraceId = traceId };

    public static AgentEvent ThinkingDelta(string text, string traceId) => new() { Kind = "thinking_delta", Text = text, TraceId = traceId };

    public static AgentEvent ThinkingEnd(string? reason, string traceId) => new() { Kind = "thinking_end", Reason = reason, TraceId = traceId };

    public static AgentEvent ToolStart(string server, string tool, string? args, bool requiresApproval, Guid? approvalId, string traceId, int? toolCallId = null) => new()
    {
        Kind = "tool_start", ServerName = server, ToolName = tool, ArgumentsJson = args, TraceId = traceId,
        ApprovalStatus = requiresApproval ? "pending" : null, ApprovalId = approvalId, ToolCallId = toolCallId,
    };

    public static AgentEvent ToolResult(string server, string tool, bool success, string? preview, string? errorCode, int durationMs, string traceId, int? toolCallId = null) => new()
    {
        Kind = success ? "tool_result" : "tool_error", ServerName = server, ToolName = tool,
        Success = success, ResultPreview = preview, ErrorCode = errorCode, DurationMs = durationMs, TraceId = traceId,
        ToolCallId = toolCallId,
    };

    public static AgentEvent ApprovalUpdated(Guid approvalId, string status, string traceId) => new()
    {
        Kind = "approval_updated", ApprovalId = approvalId, ApprovalStatus = status, TraceId = traceId,
    };

    public static AgentEvent RoundStart(int round, string traceId) => new() { Kind = "round_start", Round = round, TraceId = traceId };

    public static AgentEvent ContextEvent(string action, string? detail, string traceId) => new() { Kind = "context", Reason = action, Text = detail, TraceId = traceId };

    public static AgentEvent MessageDone(string messageId, string? model, int promptTokens, int completionTokens, decimal cost, string traceId) => new()
    {
        Kind = "message_done", MessageId = messageId, Model = model, PromptTokens = promptTokens,
        CompletionTokens = completionTokens, Cost = cost, TraceId = traceId,
    };

    public static AgentEvent Error(string code, string message, string traceId) => new() { Kind = "error", Code = code, Message = message, TraceId = traceId };

    public static AgentEvent Done(JsonUsage usage, decimal cost, int ttftMs, int totalMs, string traceId, string? model = null, int ocrMs = 0) => new()
    {
        Kind = "done", Usage = usage, Cost = cost, TtftMs = ttftMs, TotalMs = totalMs, TraceId = traceId, OcrMs = ocrMs,
        PromptTokens = usage.PromptTokens, CompletionTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens,
        ReasoningTokens = usage.ReasoningTokens, CacheTokens = usage.CacheTokens, Rounds = usage.Rounds, ToolCalls = usage.ToolCalls,
        SubAgentCount = usage.SubAgentCount, SubAgentInputTokens = usage.SubAgentInputTokens, SubAgentOutputTokens = usage.SubAgentOutputTokens,
        PlannerInputTokens = usage.PlannerInputTokens, PlannerOutputTokens = usage.PlannerOutputTokens,
        Model = model,
    };

    // ---------- 团队协作事件 ----------

    public static AgentEvent TeamStart(int maxRounds, string responsible, int assistantCount, bool parallel, string traceId) => new()
    {
        Kind = "team_start", TeamRound = 0, TraceId = traceId, Text = $"{responsible} (responsible) + {assistantCount} assistant(s), up to {maxRounds} round(s)",
        Engineer = responsible, TeamPhase = "start", EngineerId = null,
    };

    public static AgentEvent TeamRoundStart(int round, string traceId) => new() { Kind = "team_round", TeamRound = round, TraceId = traceId };

    public static AgentEvent TeamText(int round, string phase, Guid engineerId, string engineer, string text, string traceId) => new()
    {
        Kind = "team_text", TeamRound = round, TeamPhase = phase, EngineerId = engineerId, Engineer = engineer, Text = text, TraceId = traceId,
    };

    /// <summary>团队轮次文本增量（流式：同 round+phase+engineerId 的 team_text 段持续追加）</summary>
    public static AgentEvent TeamDelta(int round, string phase, Guid engineerId, string engineer, string text, string traceId) => new()
    {
        Kind = "team_delta", TeamRound = round, TeamPhase = phase, EngineerId = engineerId, Engineer = engineer, Text = text, TraceId = traceId,
    };

    /// <summary>团队轮次思考增量（流式：该工程师的推理过程，位于 team_text 开段之前/期间）</summary>
    public static AgentEvent TeamThinkDelta(int round, string phase, Guid engineerId, string engineer, string text, string traceId) => new()
    {
        Kind = "team_think_delta", TeamRound = round, TeamPhase = phase, EngineerId = engineerId, Engineer = engineer, Text = text, TraceId = traceId,
    };

    /// <summary>团队工程师工具调用开始（前端归位到对应段渲染工具卡；与普通聊天 tool_start 同字段 + 团队归属）</summary>
    public static AgentEvent TeamToolStart(int round, string phase, Guid engineerId, string engineer,
        string server, string tool, string? args, string traceId, int toolCallId) => new()
    {
        Kind = "team_tool_start", TeamRound = round, TeamPhase = phase, EngineerId = engineerId, Engineer = engineer,
        ServerName = server, ToolName = tool, ArgumentsJson = args, TraceId = traceId, ToolCallId = toolCallId,
        ApprovalStatus = null,
    };

    /// <summary>团队工程师工具调用结果（成功/失败统一事件；前端更新对应工具卡状态）</summary>
    public static AgentEvent TeamToolResult(int round, string phase, Guid engineerId, string engineer,
        string server, string tool, bool success, string? preview, string? errorCode, int durationMs, string traceId, int toolCallId) => new()
    {
        Kind = "team_tool_result", TeamRound = round, TeamPhase = phase, EngineerId = engineerId, Engineer = engineer,
        ServerName = server, ToolName = tool, Success = success, ResultPreview = preview,
        ErrorCode = errorCode, DurationMs = durationMs, TraceId = traceId, ToolCallId = toolCallId,
    };

    public static AgentEvent TeamEnd(string finalText, decimal cost, string traceId) => new()
    {
        Kind = "team_end", Text = finalText, Cost = cost, TraceId = traceId,
    };
}

/// <summary>前端的用量结构</summary>
public sealed class JsonUsage
{
    public int PromptTokens { get; set; }

    public int CompletionTokens { get; set; }

    public int ReasoningTokens { get; set; }

    /// <summary>提示词命中缓存（prompt cache hit）的 token 数</summary>
    public int CacheTokens { get; set; }

    public int TotalTokens { get; set; }

    /// <summary>子 Agent 数量（delegate_task 派生）</summary>
    public int SubAgentCount { get; set; }

    /// <summary>子 Agent 输入 token 汇总</summary>
    public int SubAgentInputTokens { get; set; }

    /// <summary>子 Agent 输出 token 汇总</summary>
    public int SubAgentOutputTokens { get; set; }

    /// <summary>Task 拆解（Planner）输入 token</summary>
    public int PlannerInputTokens { get; set; }

    /// <summary>Task 拆解（Planner）输出 token</summary>
    public int PlannerOutputTokens { get; set; }

    public int Rounds { get; set; }

    public int ToolCalls { get; set; }

    public int ToolErrors { get; set; }

    public int Approvals { get; set; }

    /// <summary>因审批超时（或被拒绝）跳过的工具数；A2A 门面据此在 metadata 标注 skippedApprovals</summary>
    public int SkippedApprovals { get; set; }
}
