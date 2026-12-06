using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace NextChats.Core.Services;

using NextChats.Core.Abstractions;

/// <summary>
/// 用户级事件总线（进程内）：每个用户一个环形缓冲 + 一组订阅者 Channel。
/// 只做状态通知（run.* / approval.*），不含正文；正文走运行订阅端点。
/// </summary>
public sealed class UserEventBus : IUserEventBus
{
    private const int MaxBufferPerUser = 500;

    private sealed class UserChannel
    {
        public readonly object Gate = new();
        public readonly List<UserEventFrame> Buffer = new();
        public readonly List<Channel<UserEventFrame>> Subscribers = new();
        public long LastId;
    }

    private readonly ConcurrentDictionary<Guid, UserChannel> _channels = new();
    private readonly ILogger _logger;

    public UserEventBus(ILogger<UserEventBus> logger)
    {
        _logger = logger;
    }

    public long CurrentId(Guid userId)
        => _channels.TryGetValue(userId, out var ch) ? ch.LastId : 0;

    public void Publish(Guid userId, string eventName, object data)
    {
        string json;
        try
        {
            json = System.Text.Json.JsonSerializer.Serialize(data, SseJsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "用户事件序列化失败 user={User} event={Event}", userId, eventName);
            return;
        }

        var ch = _channels.GetOrAdd(userId, _ => new UserChannel());
        lock (ch.Gate)
        {
            var frame = new UserEventFrame(++ch.LastId, eventName, json);
            ch.Buffer.Add(frame);
            if (ch.Buffer.Count > MaxBufferPerUser) ch.Buffer.RemoveRange(0, ch.Buffer.Count - MaxBufferPerUser);
            foreach (var sub in ch.Subscribers) sub.Writer.TryWrite(frame);
        }
    }

    public async IAsyncEnumerable<UserEventFrame> SubscribeAsync(
        Guid userId, long afterId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var ch = _channels.GetOrAdd(userId, _ => new UserChannel());
        var inbox = Channel.CreateUnbounded<UserEventFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        List<UserEventFrame> snapshot;
        lock (ch.Gate)
        {
            // 快照 + 注册必须在同一把锁内，避免“拷贝完、注册前”丢事件
            snapshot = ch.Buffer.Where(f => f.Id > afterId).ToList();
            ch.Subscribers.Add(inbox);
        }

        try
        {
            foreach (var f in snapshot) yield return f;

            while (true)
            {
                var waitRead = inbox.Reader.WaitToReadAsync(ct).AsTask();
                var delay = Task.Delay(TimeSpan.FromSeconds(15), ct);
                var done = await Task.WhenAny(waitRead, delay);
                if (ReferenceEquals(done, delay))
                {
                    if (ct.IsCancellationRequested) yield break;
                    yield return new UserEventFrame(CurrentId(userId), "", "", IsPing: true);
                    continue;
                }
                if (!await waitRead) yield break;
                while (inbox.Reader.TryRead(out var f)) yield return f;
                if (ct.IsCancellationRequested) yield break;
            }
        }
        finally
        {
            lock (ch.Gate)
            {
                ch.Subscribers.Remove(inbox);
            }
            inbox.Writer.TryComplete();
        }
    }

    /// <summary>与控制器一致的事件序列化选项（camelCase + 不转义中文）</summary>
    public static readonly System.Text.Json.JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
