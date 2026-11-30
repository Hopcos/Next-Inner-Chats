namespace NextChats.Core.Abstractions;

/// <summary>
/// 会话中断注册表（进程内内存实现；后续横向扩展时可替换为 Redis 发布订阅/分布式锁）。
/// LLM 推理过程中用户可中断：同一个 SessionId 的请求取消即触发中断。
/// </summary>
public interface ISessionCancellationRegistry
{
    /// <summary>
    /// 注册会话的取消令牌：每次都返回<b>全新且未被取消</b>的令牌（不会复用/链接既有令牌）。
    /// 若同一会话存在尚未收尾的旧登记项，会主动取消旧项以便其尽快退场，但不影响本次新令牌。
    /// 这样可避免“旧令牌已被中断取消 → 新请求一启动即被取消 → 请求永久挂死”的历史缺陷。
    /// </summary>
    CancellationToken Register(Guid userId, Guid sessionId);

    /// <summary>请求中断（中断按钮）</summary>
    bool Cancel(Guid userId, Guid sessionId);

    void Unregister(Guid userId, Guid sessionId, CancellationToken token);
}
