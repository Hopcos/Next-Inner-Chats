using System.ComponentModel.DataAnnotations;

namespace NextChats.Core.Entities;

/// <summary>
/// A2A 任务记录（v1.0 门面的持久化层）：
/// - taskId 即运行中心的 runId（UUID），contextId 即 Next-Chats 会话 id；
/// - 保留期由配置决定（默认 7 天），过期后 GetTask/ListTasks 视为“任务不存在”；
/// - 产出物：≤64KB 内联在 ArtifactText，超出则落盘（ArtifactPath）并以文件型 Part 暴露。
/// </summary>
public class A2ATaskRecord
{
    /// <summary>任务 id（= runId，UUID 字符串）</summary>
    [Key] public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>上下文 id（= 会话 id）</summary>
    public Guid ContextId { get; set; }

    /// <summary>A2A 1.0 线上状态值：TASK_STATE_WORKING / TASK_STATE_INPUT_REQUIRED / TASK_STATE_COMPLETED / TASK_STATE_FAILED / TASK_STATE_CANCELED / TASK_STATE_REJECTED</summary>
    [Required, MaxLength(48)] public string State { get; set; } = "TASK_STATE_WORKING";

    /// <summary>终态原因码（RUN_TIMEOUT / INTERRUPTED / STREAM_ERROR / RUN_LIMIT …）</summary>
    [MaxLength(48)] public string? Code { get; set; }

    /// <summary>状态消息（纯文本，给人看；不嵌私有 JSON）</summary>
    public string? StatusMessage { get; set; }

    /// <summary>助手消息 id（完成后可据此读会话历史取全文）</summary>
    [MaxLength(64)] public string? MessageId { get; set; }

    /// <summary>发起方的 clientMessageId（幂等/关联用）</summary>
    [MaxLength(128)] public string? ClientMessageId { get; set; }

    /// <summary>是否收到过取消请求（终态仲裁用：有取消请求优先 CANCELED）</summary>
    public bool CancelRequested { get; set; }

    /// <summary>状态最后变更时间（ISO 毫秒精度；ListTasks 的 statusTimestampAfter 依据）</summary>
    public DateTimeOffset StatusTimestamp { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>内联产出物文本（≤ InlineArtifactBytes）</summary>
    public string? ArtifactText { get; set; }

    /// <summary>产出物落盘相对路径（> InlineArtifactBytes 时使用）</summary>
    public string? ArtifactPath { get; set; }

    /// <summary>产出物文本总长度（字符）</summary>
    public long ArtifactLength { get; set; }
}
