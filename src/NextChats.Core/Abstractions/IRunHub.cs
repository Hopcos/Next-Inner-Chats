namespace NextChats.Core.Abstractions;

/// <summary>一次运行的终态</summary>
public enum RunStatus
{
    Running = 0,
    Completed = 1,
    Failed = 2,
    Interrupted = 3,
}

/// <summary>运行事件帧：Seq 从 1 单调递增；IsPing=true 表示保活注释（无 JSON 正文）</summary>
public sealed record RunFrame(long Seq, string Json, bool IsPing = false);

/// <summary>运行快照（GET /api/chat/sessions/{id}/run）</summary>
public sealed record RunSnapshot(
    bool Active,
    Guid? RunId,
    string? ClientMessageId,
    string Status,
    DateTimeOffset? StartedAt,
    long LastSeq,
    bool Replayable,
    DateTimeOffset? EndedAt,
    string? MessageId)
{
    /// <summary>终态原因码（RUN_TIMEOUT / INTERRUPTED / STREAM_ERROR …）；运行中为 null</summary>
    public string? Code { get; init; }
}

/// <summary>StartOrJoin 的结果</summary>
public enum RunStartStatus
{
    /// <summary>新启动了一次运行</summary>
    Started = 0,

    /// <summary>同 clientMessageId 的运行正在进行中：加入它，不重复启动</summary>
    Joined = 1,

    /// <summary>超过该用户并发运行上限</summary>
    LimitExceeded = 2,
}

/// <summary>启动结果：RunId 供响应头 X-Run-Id 使用；LimitExceeded 时为空</summary>
public sealed record RunStartResult(RunStartStatus Status, Guid RunId);

/// <summary>运行输出快照（供 A2A 门面聚合产出物；不依赖订阅连接）</summary>
public sealed record RunOutput(
    Guid RunId,
    Guid SessionId,
    string Text,
    string Reasoning,
    string? MessageId,
    RunStatus Status,
    bool CancelRequested,
    string? Code,
    long LastSeq,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int SkippedApprovals = 0);

/// <summary>运行结束回调（供上层持久化 A2A 任务等；实现方异常不得影响运行）</summary>
public sealed record RunCompletionInfo(
    Guid UserId,
    Guid SessionId,
    Guid RunId,
    string? ClientMessageId,
    RunStatus Status,
    bool CancelRequested,
    string Text,
    string? Code,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    int SkippedApprovals = 0);

public interface IRunObserver
{
    void OnRunCompleted(RunCompletionInfo info);
}

/// <summary>
/// 运行中心：让一次推理与发起它的 HTTP 请求解耦。
/// - 运行由后台任务驱动，客户端断开不影响运行；
/// - 每个事件带单调递增序号并缓冲，任意客户端可从序号 n 之后续订；
/// - 运行结束/中断/超时都会落库（由 ChatOrchestrator 负责，落库用不可取消令牌）。
/// </summary>
public interface IRunHub
{
    /// <summary>启动或加入一次运行（以 userId+sessionId 为键；同会话新提问会取消旧运行——由编排器的注册表语义保证）</summary>
    RunStartResult StartOrJoin(ChatStreamRequest request);

    /// <summary>取当前/最近一次运行快照（本人会话；无运行返回 null）</summary>
    RunSnapshot? GetRun(Guid userId, Guid sessionId);

    /// <summary>
    /// 订阅事件流：先回放 Seq &gt; afterSeq 的缓冲，再持续推送实时事件，直到收到 end。
    /// 运行不存在 → <see cref="RunNotFoundException"/>；缓冲超限不可回放 → <see cref="RunNotReplayableException"/>。
    /// </summary>
    IAsyncEnumerable<RunFrame> SubscribeAsync(Guid userId, Guid sessionId, long afterSeq, CancellationToken ct);

    /// <summary>该用户当前正在进行的运行数（并发上限判定）</summary>
    int ActiveRunCount(Guid userId);

    /// <summary>取运行输出（累积文本/思考/终态/序号），供 A2A 聚合产出物；无运行返回 null</summary>
    RunOutput? GetOutput(Guid userId, Guid sessionId);

    /// <summary>按运行 Id（taskId）取输出与所属会话：A2A 的 taskId 即 runId，需支持按 id 反查</summary>
    RunOutput? GetOutputByRunId(Guid userId, Guid runId);

    /// <summary>请求取消（异步取消）：标记 CancelRequested 并取消运行令牌；返回是否找到进行中的运行</summary>
    bool RequestCancel(Guid userId, Guid sessionId);
}

/// <summary>没有对应的运行（或已过保留期）</summary>
public sealed class RunNotFoundException : Exception
{
    public RunNotFoundException() : base("run not found") { }
}

/// <summary>运行存在但事件缓冲已超上限，无法从指定序号回放</summary>
public sealed class RunNotReplayableException : Exception
{
    public RunNotReplayableException() : base("run not replayable") { }
}
