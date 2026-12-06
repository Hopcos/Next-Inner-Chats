using System.Runtime.CompilerServices;

namespace NextChats.Core.Abstractions;

/// <summary>用户级事件帧：Id 为该用户维度的单调递增序号；IsPing=true 表示保活注释</summary>
public sealed record UserEventFrame(long Id, string EventName, string DataJson, bool IsPing = false);

/// <summary>
/// 用户级事件总线：一个账号一条 SSE（GET /api/me/events），只推状态通知（运行开始/结束、审批出现/决策），
/// 不推正文。用于外部客户端（超级助手）用单连接监听自己全部会话的状态。
/// </summary>
public interface IUserEventBus
{
    /// <summary>发布事件（eventName 如 run.started / run.ended / approval.requested / approval.decided）</summary>
    void Publish(Guid userId, string eventName, object data);

    /// <summary>订阅：先回放 Id &gt; afterId 的缓冲（环形，保留最近若干条），再推送实时事件</summary>
    IAsyncEnumerable<UserEventFrame> SubscribeAsync(Guid userId, long afterId, CancellationToken ct);

    /// <summary>当前最新事件 Id（hello 帧用）</summary>
    long CurrentId(Guid userId);
}
