using NextChats.Core.Entities;

namespace NextChats.Core.Abstractions;

/// <summary>ListTasks 的一页（keyset 游标，稳定于并发状态变更）</summary>
public sealed record A2ATaskPage(
    IReadOnlyList<A2ATaskRecord> Items,
    string NextPageToken,
    int PageSize,
    int TotalSize);

/// <summary>A2A 任务持久化（保留期内可跨进程重启查询；只对本人可见）</summary>
public interface IA2ATaskStore
{
    Task UpsertAsync(A2ATaskRecord record, CancellationToken ct = default);

    /// <summary>按 taskId 取（只允许本人；他人/不存在返回 null，上层映射为 TASK_NOT_FOUND）</summary>
    Task<A2ATaskRecord?> GetAsync(Guid userId, Guid taskId, CancellationToken ct = default);

    /// <summary>
    /// 列表查询：contextId / 单状态 / statusTimestampAfter（&gt;=）/ keyset 游标分页。
    /// 结果按 (StatusTimestamp, Id) 升序，游标即该复合键，翻页期间状态变更不会错位。
    /// </summary>
    Task<A2ATaskPage> ListAsync(
        Guid userId,
        Guid? contextId,
        string? state,
        DateTimeOffset? statusTimestampAfter,
        int pageSize,
        string? pageToken,
        bool includeArtifacts,
        CancellationToken ct = default);

    /// <summary>删除过期任务（含落盘产出物），返回删除条数</summary>
    Task<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    /// 把非终态任务统一置为 FAILED（启动时调用：进程重启会丢失在途运行，
    /// 若不清理会留下“永远 WORKING”的僵尸任务，委派方会一直等）。
    /// 返回被清理的条数。
    /// </summary>
    Task<int> FailNonTerminalAsync(string code, string message, CancellationToken ct = default);
}
