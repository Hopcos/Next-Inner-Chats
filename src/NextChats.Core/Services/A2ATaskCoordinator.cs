using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NextChats.Core.Abstractions;
using NextChats.Core.Configuration;
using NextChats.Core.Domain;
using NextChats.Core.Entities;

namespace NextChats.Core.Services;

/// <summary>A2A 1.0 线上状态值（ProtoJSON：枚举写名字）</summary>
public static class A2AStates
{
    public const string Submitted = "TASK_STATE_SUBMITTED";
    public const string Working = "TASK_STATE_WORKING";
    public const string Completed = "TASK_STATE_COMPLETED";
    public const string Failed = "TASK_STATE_FAILED";
    public const string Canceled = "TASK_STATE_CANCELED";
    public const string InputRequired = "TASK_STATE_INPUT_REQUIRED";
    public const string Rejected = "TASK_STATE_REJECTED";

    public static bool IsTerminal(string s)
        => s is Completed or Failed or Canceled or Rejected;

    public static bool IsNonTerminal(string s)
        => s is Submitted or Working or InputRequired;
}

/// <summary>待审批信息（状态消息由控制器拼“审什么/去哪审/不接受 A2A 回复”）</summary>
public sealed record A2APendingApproval(Guid ApprovalId, string ServerName, string ToolName);

/// <summary>A2A 任务的“实时视图”：持久化记录 + 运行中心实时状态叠加</summary>
public sealed record A2ATaskView(
    A2ATaskRecord Record,
    string State,
    string? StatusMessage,
    DateTimeOffset StatusTimestamp,
    string ArtifactText,
    long ArtifactLength,
    bool ArtifactTruncated,
    string? ArtifactPath,
    string? Code,
    string? MessageId,
    A2APendingApproval? PendingApproval,
    int SkippedApprovals = 0);

/// <summary>
/// A2A 任务协调器：把运行中心（run）映射为 A2A 任务（task），并负责持久化与状态仲裁。
///
/// 映射要点：
///  - taskId = runId，contextId = sessionId；
///  - 运行中 + 有待审批 → TASK_STATE_INPUT_REQUIRED；运行中 → TASK_STATE_WORKING；
///  - 终态仲裁：有取消请求或内部中断 → TASK_STATE_CANCELED；失败 → TASK_STATE_FAILED；
///    其余 → TASK_STATE_COMPLETED（取消竞态下即使跑完也算 CANCELED，产出物保留）。
/// </summary>
public sealed class A2ATaskCoordinator : IRunObserver
{
    private readonly IA2ATaskStore _store;
    private readonly IA2AArtifactStore _artifacts;
    private readonly IRunHub _runHub;
    private readonly IChatStore _chat;
    private readonly IOptions<A2AOptions> _options;
    private readonly ILogger _logger;

    public A2ATaskCoordinator(
        IA2ATaskStore store,
        IA2AArtifactStore artifacts,
        IRunHub runHub,
        IChatStore chat,
        IOptions<A2AOptions> options,
        IRunObserverRegistry observers,
        ILogger<A2ATaskCoordinator> logger)
    {
        observers.Register(this);
        _store = store;
        _artifacts = artifacts;
        _runHub = runHub;
        _chat = chat;
        _options = options;
        _logger = logger;
    }

    private int InlineBytes => Math.Max(1024, _options.Value.InlineArtifactBytes);
    private DateTimeOffset ExpiryFromNow() => DateTimeOffset.UtcNow.AddDays(Math.Max(1, _options.Value.RetentionDays));

    // ---------------- 创建 ----------------

    /// <summary>任务开始：落一条 WORKING 记录（ListTasks 的“未结束状态”查询依赖它）</summary>
    public async Task<A2ATaskRecord> CreateAsync(
        Guid userId, Guid sessionId, Guid runId, string? clientMessageId, string? firstMessage, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var record = new A2ATaskRecord
        {
            Id = runId,
            UserId = userId,
            ContextId = sessionId,
            State = A2AStates.Working,
            StatusMessage = string.IsNullOrWhiteSpace(firstMessage) ? "已接收任务，正在分析…" : Truncate(firstMessage!, 200),
            ClientMessageId = clientMessageId,
            CancelRequested = false,
            StatusTimestamp = now,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = ExpiryFromNow(),
        };
        await _store.UpsertAsync(record, ct);
        return record;
    }

    // ---------------- 读取（实时叠加） ----------------

    public async Task<A2ATaskView?> GetViewAsync(Guid userId, Guid taskId, CancellationToken ct)
    {
        var record = await _store.GetAsync(userId, taskId, ct);
        if (record is null) return null;

        var view = await ResolveAsync(record, ct);
        // 状态有变化 → 写回（让 statusTimestampAfter 的滚动窗口能捕捉到；只在 GetTask 路径做，保证 ListTasks 轻量）
        if (view.State != record.State || view.StatusMessage != record.StatusMessage)
        {
            record.State = view.State;
            record.StatusMessage = view.StatusMessage;
            record.Code = view.Code;
            record.MessageId = view.MessageId ?? record.MessageId;
            record.StatusTimestamp = view.StatusTimestamp;
            record.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await _store.UpsertAsync(record, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[A2A] 状态写回失败 task={Task}", taskId);
            }
        }
        return view;
    }

    public Task<A2ATaskPage> ListAsync(
        Guid userId, Guid? contextId, string? state, DateTimeOffset? statusTimestampAfter,
        int pageSize, string? pageToken, bool includeArtifacts, CancellationToken ct)
        => _store.ListAsync(userId, contextId, state, statusTimestampAfter, pageSize, pageToken, includeArtifacts, ct);

    /// <summary>取消：标记 CancelRequested 并取消运行；终态任务的处置由控制器按矩阵决定</summary>
    public async Task<A2ATaskRecord?> MarkCancelRequestedAsync(Guid userId, Guid taskId, CancellationToken ct)
    {
        var record = await _store.GetAsync(userId, taskId, ct);
        if (record is null) return null;

        var live = await ResolveAsync(record, ct);
        if (A2AStates.IsTerminal(live.State))
        {
            return record;
        }

        var now = DateTimeOffset.UtcNow;
        record.CancelRequested = true;
        record.StatusTimestamp = now;
        record.UpdatedAt = now;
        record.StatusMessage = "已请求取消，正在停止…（完成后为 TASK_STATE_CANCELED）";
        record.State = A2AStates.Working;
        await _store.UpsertAsync(record, ct);

        // 只取消“当前仍属于该 task 的运行”，避免误杀同会话的新任务
        var current = _runHub.GetRun(userId, record.ContextId);
        if (current?.RunId == record.Id)
        {
            _runHub.RequestCancel(userId, record.ContextId);
        }
        return record;
    }

    // ---------------- 实时状态解析 ----------------

    private async Task<A2ATaskView> ResolveAsync(A2ATaskRecord record, CancellationToken ct)
    {
        var run = _runHub.GetOutputByRunId(record.UserId, record.Id);
        if (run is null)
        {
            // 运行已过期（重启/保留期结束）：以持久化终态为准
            var persistedState = A2AStates.IsNonTerminal(record.State) ? A2AStates.Failed : record.State;
            var persistedCode = A2AStates.IsNonTerminal(record.State) ? (record.Code ?? "RUN_LOST") : record.Code;
            var persistedMsg = A2AStates.IsNonTerminal(record.State)
                ? "运行已结束或服务重启，任务未完成"
                : record.StatusMessage;
            return BuildView(record, persistedState, persistedMsg, persistedCode, record.MessageId, record.ArtifactText ?? "", record.ArtifactLength, false, record.ArtifactPath, null);
        }

        if (run.Status != RunStatus.Running)
        {
            var state = run.CancelRequested || run.Status == RunStatus.Interrupted
                ? A2AStates.Canceled
                : run.Status == RunStatus.Failed ? A2AStates.Failed : A2AStates.Completed;
            var msg = state switch
            {
                A2AStates.Canceled => run.CancelRequested ? "已取消（已完成的内容保留）" : "运行已中断（已完成的内容保留）",
                A2AStates.Failed => run.Code == "RUN_TIMEOUT" ? "运行超时被中止（已生成内容已保留）" : "运行失败",
                _ => "已完成",
            };
            var truncated = false;
            var text = run.Text;
            if (Encoding.UTF8.GetByteCount(text) > InlineBytes)
            {
                text = TruncateByUtf8(text, InlineBytes);
                truncated = true;
            }
            return BuildView(record, state, msg, run.Code, run.MessageId ?? record.MessageId, text, run.Text.Length, truncated, null, null, run.SkippedApprovals);
        }

        // 运行中：审批等待优先（这是“需要输入”的唯一来源）
        A2APendingApproval? pending = null;
        try
        {
            var approvals = await _chat.ListApprovalsAsync(record.UserId, ApprovalStatus.Pending, 50, ct);
            var hit = approvals.FirstOrDefault(a => a.SessionId == record.ContextId);
            if (hit is not null) pending = new A2APendingApproval(hit.Id, hit.McpServerName, hit.ToolName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[A2A] 读取待审批失败 task={Task}", record.Id);
        }

        var liveState = pending is not null ? A2AStates.InputRequired : A2AStates.Working;
        var liveMsg = pending is not null
            ? $"等待用户审批：{pending.ServerName}.{pending.ToolName}"
            : run.CancelRequested ? "已请求取消，正在停止…" : "正在分析…";

        var liveText = run.Text;
        var liveTruncated = false;
        if (Encoding.UTF8.GetByteCount(liveText) > InlineBytes)
        {
            liveText = TruncateByUtf8(liveText, InlineBytes);
            liveTruncated = true;
        }
        return BuildView(record, liveState, liveMsg, run.Code, run.MessageId, liveText, run.Text.Length, liveTruncated, null, pending, run.SkippedApprovals);
    }

    private static A2ATaskView BuildView(
        A2ATaskRecord record, string state, string? message, string? code, string? messageId,
        string text, long length, bool truncated, string? artifactPath, A2APendingApproval? pending,
        int skippedApprovals = 0)
        => new(record, state, message, record.StatusTimestamp, text, length, truncated, artifactPath, code, messageId, pending, skippedApprovals);

    // ---------------- 完成回调（IRunObserver） ----------------

    /// <summary>运行结束：写终态 + 产出物（小内联、大落盘）。必须异步且不影响运行。</summary>
    public void OnRunCompleted(RunCompletionInfo info)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var state = info.CancelRequested || info.Status == RunStatus.Interrupted
                    ? A2AStates.Canceled
                    : info.Status == RunStatus.Failed ? A2AStates.Failed : A2AStates.Completed;
                var msg = state switch
                {
                    A2AStates.Canceled => info.CancelRequested ? "已取消（已完成的内容保留）" : "运行已中断（已完成的内容保留）",
                    A2AStates.Failed => info.Code == "RUN_TIMEOUT" ? "运行超时被中止（已生成内容已保留）" : "运行失败",
                    _ => "已完成",
                };

                var text = info.Text ?? "";
                var bytes = Encoding.UTF8.GetByteCount(text);
                string? inline = null;
                string? path = null;
                if (bytes > InlineBytes)
                {
                    path = _artifacts.Save(info.RunId.ToString(), text);
                }
                else
                {
                    inline = text;
                }

                var existing = await _store.GetAsync(info.UserId, info.RunId, CancellationToken.None);
                var now = DateTimeOffset.UtcNow;
                var record = new A2ATaskRecord
                {
                    Id = info.RunId,
                    UserId = info.UserId,
                    ContextId = info.SessionId,
                    State = state,
                    Code = info.Code,
                    StatusMessage = msg,
                    ClientMessageId = info.ClientMessageId ?? existing?.ClientMessageId,
                    MessageId = existing?.MessageId,
                    CancelRequested = info.CancelRequested,
                    StatusTimestamp = now,
                    CreatedAt = existing?.CreatedAt ?? info.StartedAt,
                    UpdatedAt = now,
                    ExpiresAt = now.AddDays(Math.Max(1, _options.Value.RetentionDays)),
                    ArtifactText = inline,
                    ArtifactPath = path,
                    ArtifactLength = text.Length,
                };
                await _store.UpsertAsync(record, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[A2A] 任务完成落库失败 task={Task}", info.RunId);
            }
        });
    }

    // ---------------- 文本工具 ----------------

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max];

    /// <summary>按 UTF-8 字节上限截断（避免截断半个多字节字符）</summary>
    private static string TruncateByUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var ch in text)
        {
            var n = Encoding.UTF8.GetByteCount(ch.ToString());
            if (used + n > maxBytes) break;
            sb.Append(ch);
            used += n;
        }
        return sb.ToString();
    }
}
