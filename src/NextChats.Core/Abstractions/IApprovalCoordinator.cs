using NextChats.Core.Domain;
using NextChats.Core.Entities;

namespace NextChats.Core.Abstractions;

/// <summary>决策结果：便于调用方区分“真的唤醒了等待者”与“只是写了库没人等”</summary>
public enum ApprovalDecisionOutcome
{
    /// <summary>审批不存在或已不是 Pending（未写库）</summary>
    NotPending = 0,

    /// <summary>已写库，但进程内没有等待者（例如运行已超时/重启，批准不会生效）</summary>
    RecordedNoWaiter = 1,

    /// <summary>已写库并唤醒了等待中的 Agent 循环</summary>
    Applied = 2,
}

/// <summary>
/// 工具审批协调器：危险操作 → 生成 pending 审批 → Agent 循环等待决策（超时自动 expired）。
/// 进程内 Memory 实现；分布式场景可换 Redis 信号量。
/// </summary>
public interface IApprovalCoordinator
{
    Task<ToolApproval> CreateAsync(Guid userId, Guid sessionId, string traceId,
        string serverName, string toolName, object? arguments, TimeSpan timeout, CancellationToken ct);

    /// <summary>等待审批决策（超时返回 null → 标记 Expired）</summary>
    Task<ApprovalDecision?> WaitForDecisionAsync(Guid approvalId, TimeSpan timeout, CancellationToken ct);

    /// <summary>用户/管理员决策 → 唤醒等待中的 Agent 循环（兼容旧签名：true = 已写库）</summary>
    Task<bool> NotifyDecisionAsync(Guid approvalId, ApprovalDecision decision, string decidedBy, string? reason, CancellationToken ct);

    /// <summary>用户/管理员决策（带结果区分）：是否真的唤醒了等待者</summary>
    Task<ApprovalDecisionOutcome> NotifyDecisionWithOutcomeAsync(Guid approvalId, ApprovalDecision decision, string decidedBy, string? reason, CancellationToken ct);
}
