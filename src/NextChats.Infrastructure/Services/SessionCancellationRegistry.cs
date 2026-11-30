using System.Collections.Concurrent;
using NextChats.Core.Abstractions;

namespace NextChats.Infrastructure.Services;

/// <summary>
/// 会话中断注册表（进程内实现）：LLM 推理过程中，用户点击“中断”即取消对应会话的令牌。
///
/// 关键约束（历史缺陷修复）：<b>每次注册必须返回一个全新的、未被取消的令牌</b>。
/// 旧实现用 <c>AddOrUpdate</c> 的 update 工厂返回既有 CTS，导致：一旦某个流未正常收尾
/// （登记项残留且已被 Cancel），该会话后续每次提问都会拿到“已取消令牌”，
/// 从而在 AgentLoop 中 Task.Run(ct) 直接取消、producer 不执行、通道永不完成，请求永久挂死。
/// 因此这里采用“替换 + 取消旧项 + 不链接”的策略：新令牌永远干净；旧项被主动取消以便尽快退场。
/// </summary>
public sealed class SessionCancellationRegistry : ISessionCancellationRegistry
{
    private readonly ConcurrentDictionary<(Guid UserId, Guid SessionId), CancellationTokenSource> _map = new();

    public CancellationToken Register(Guid userId, Guid sessionId)
    {
        var key = (userId, sessionId);
        var fresh = new CancellationTokenSource();
        CancellationTokenSource? replaced = null;

        _map.AddOrUpdate(
            key,
            _ => fresh,
            (_, existing) =>
            {
                replaced = existing;
                return fresh; // 始终以新令牌覆盖（绝不把旧令牌返回给新请求）
            });

        if (replaced is not null && !ReferenceEquals(replaced, fresh))
        {
            // 旧登记项属于上一个尚未收尾（或已泄漏）的流：主动取消让它尽快结束，
            // 但不与旧令牌链接——否则旧令牌已取消会把本次新请求一并取消。
            try
            {
                replaced.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放：无需处理
            }
            catch (AggregateException)
            {
                // 回调异常不影响注册
            }
        }

        return fresh.Token;
    }

    public bool Cancel(Guid userId, Guid sessionId)
    {
        if (_map.TryGetValue((userId, sessionId), out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }
            catch (AggregateException)
            {
                // 回调异常不影响中断结果
            }
            return true;
        }
        return false;
    }

    /// <summary>注销：仅当登记项仍属于自己时才移除，避免并发请求互相误删（并保证 finally 幂等）。</summary>
    public void Unregister(Guid userId, Guid sessionId, CancellationToken token)
    {
        var key = (userId, sessionId);
        if (!_map.TryGetValue(key, out var cts)) return;

        bool owned;
        try
        {
            owned = cts.Token.Equals(token);
        }
        catch (ObjectDisposedException)
        {
            // 令牌源已被替换/释放：不再持有所有权
            owned = false;
        }
        if (!owned) return;

        // 原子条件移除：只删自己持有的那一项
        if (((ICollection<KeyValuePair<(Guid UserId, Guid SessionId), CancellationTokenSource>>)_map)
            .Remove(new KeyValuePair<(Guid UserId, Guid SessionId), CancellationTokenSource>(key, cts)))
        {
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }
        }
    }
}
