using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NextChats.Core.Abstractions;
using NextChats.Core.Agents;
using NextChats.Core.Clients;
using NextChats.Core.Configuration;
using NextChats.Core.Domain;

namespace NextChats.Core.Services;

/// <summary>
/// 一次运行（进程内）：序号缓冲 + 订阅者 Channel。结束信息保留一段时间供迟到者回放。
/// </summary>
public sealed class ActiveRun
{
    internal readonly object Gate = new();
    internal readonly List<RunFrame> Buffer = new();
    internal readonly List<Channel<RunFrame>> Subscribers = new();
    internal long BufferBytes;

    public Guid RunId { get; } = Guid.NewGuid();
    public Guid UserId { get; }
    public Guid SessionId { get; }
    public string? ClientMessageId { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; private set; }
    public RunStatus Status { get; private set; } = RunStatus.Running;
    public long LastSeq { get; internal set; }
    public bool Replayable { get; internal set; } = true;

    /// <summary>累积的最终回答文本（供 A2A 产出物聚合；不依赖是否还有订阅者）</summary>
    public string OutputText { get; internal set; } = "";

    /// <summary>累积的思考文本</summary>
    public string OutputReasoning { get; internal set; } = "";

    /// <summary>是否已收到取消请求（终态仲裁：有取消请求优先 CANCELED）</summary>
    public bool CancelRequested { get; internal set; }

    /// <summary>终态原因码（RUN_TIMEOUT / INTERRUPTED / STREAM_ERROR / RUN_LIMIT …）</summary>
    public string? Code { get; internal set; }

    /// <summary>因审批超时（或被拒绝）跳过的工具数；A2A 门面据此在 metadata 标注 skippedApprovals</summary>
    public int SkippedApprovals { get; internal set; }

    /// <summary>超时导致的中止（用于区分 Failed(RUN_TIMEOUT) 与 Interrupted）</summary>
    public bool TimedOut { get; internal set; }

    /// <summary>运行结束后的助手消息 ID（若可从幂等记录取到）</summary>
    public string? MessageId { get; internal set; }

    internal CancellationTokenSource? Cts { get; set; }

    public bool IsActive => EndedAt is null;

    internal ActiveRun(Guid userId, Guid sessionId, string? clientMessageId)
    {
        UserId = userId;
        SessionId = sessionId;
        ClientMessageId = clientMessageId;
    }

    internal void Complete(RunStatus status)
    {
        lock (Gate)
        {
            if (EndedAt is not null) return;
            Status = status;
            EndedAt = DateTimeOffset.UtcNow;
        }
    }
}

/// <summary>
/// 运行中心（单例）：把一次推理从发起它的 HTTP 连接上解耦。
///
/// 关键点：
///  - 运行令牌只与“时长上限 / 取消请求”有关；interrupt 仍走 SessionCancellationRegistry（编排器内部链接）；
///  - 事件赋单调递增序号并缓冲，订阅 = 快照 + 实时（同一把锁内完成，不丢事件）；
///  - 运行结束后缓冲保留 RunRetentionMinutes，期间可回放；超出 MaxBufferMegabytes 则不可回放；
///  - 累积输出文本 + 终态原因码，供上层（A2A 门面）聚合产出物与仲裁状态。
/// </summary>
public sealed class RunHub : IRunHub
{
    private readonly IChatOrchestrator _orchestrator;
    private readonly IChatStore _chat;
    private readonly IUserEventBus _events;
    private readonly IOptions<RunOptions> _options;
    private readonly ILogger _logger;
    private readonly IRunObserverRegistry _observers;

    private readonly ConcurrentDictionary<(Guid UserId, Guid SessionId), ActiveRun> _runs = new();
    private readonly ConcurrentDictionary<Guid, (Guid UserId, Guid SessionId)> _runIndex = new();
    private readonly ConcurrentDictionary<Guid, long> _userActive = new();

    public RunHub(
        IChatOrchestrator orchestrator,
        IChatStore chat,
        IUserEventBus events,
        IOptions<RunOptions> options,
        ILogger<RunHub> logger,
        IRunObserverRegistry observers)
    {
        _orchestrator = orchestrator;
        _chat = chat;
        _events = events;
        _options = options;
        _logger = logger;
        _observers = observers;
    }

    public int ActiveRunCount(Guid userId) => (int)(_userActive.TryGetValue(userId, out var n) ? n : 0);

    public RunStartResult StartOrJoin(ChatStreamRequest request)
    {
        var key = (request.UserId, request.SessionId);

        // R6：同一 clientMessageId 的运行还在进行 → 加入，不重复启动（避免第二条用户消息）
        if (_runs.TryGetValue(key, out var existing) && existing.IsActive
            && !string.IsNullOrWhiteSpace(request.ClientMessageId)
            && string.Equals(existing.ClientMessageId, request.ClientMessageId, StringComparison.Ordinal))
        {
            _logger.LogInformation("[RunHub] join existing run={Run} session={Session}", existing.RunId, request.SessionId);
            return new RunStartResult(RunStartStatus.Joined, existing.RunId);
        }

        var maxRuns = _options.Value.MaxConcurrentRunsPerUser;
        if (maxRuns > 0 && ActiveRunCount(request.UserId) >= maxRuns)
        {
            _logger.LogWarning("[RunHub] run limit reached user={User} active={Active} max={Max}",
                request.UserId, ActiveRunCount(request.UserId), maxRuns);
            return new RunStartResult(RunStartStatus.LimitExceeded, Guid.Empty);
        }

        var run = new ActiveRun(request.UserId, request.SessionId, request.ClientMessageId);
        // 以最新运行替换登记项（旧运行仍持有自己的引用，会收到自己的 INTERRUPTED / end）
        _runs[key] = run;
        _runIndex[run.RunId] = key;
        _userActive.AddOrUpdate(request.UserId, 1, (_, n) => n + 1);

        _events.Publish(request.UserId, "run.started", new
        {
            sessionId = request.SessionId,
            runId = run.RunId,
            clientMessageId = request.ClientMessageId,
            startedAt = run.StartedAt,
        });

        _ = Task.Run(() => DriveAsync(run, request));
        return new RunStartResult(RunStartStatus.Started, run.RunId);
    }

    public RunSnapshot? GetRun(Guid userId, Guid sessionId)
    {
        if (!_runs.TryGetValue((userId, sessionId), out var run)) return null;
        lock (run.Gate)
        {
            return new RunSnapshot(
                run.IsActive,
                run.RunId,
                run.ClientMessageId,
                run.Status.ToString().ToLowerInvariant(),
                run.StartedAt,
                run.LastSeq,
                run.Replayable,
                run.EndedAt,
                run.MessageId)
            {
                Code = run.Code,
            };
        }
    }

    public RunOutput? GetOutput(Guid userId, Guid sessionId)
    {
        if (!_runs.TryGetValue((userId, sessionId), out var run)) return null;
        lock (run.Gate)
        {
            return new RunOutput(run.RunId, run.SessionId, run.OutputText, run.OutputReasoning,
                run.MessageId, run.Status, run.CancelRequested, run.Code, run.LastSeq,
                run.StartedAt, run.EndedAt, run.SkippedApprovals);
        }
    }

    public RunOutput? GetOutputByRunId(Guid userId, Guid runId)
    {
        if (!_runIndex.TryGetValue(runId, out var key) || key.UserId != userId) return null;
        return GetOutput(key.UserId, key.SessionId);
    }

    public bool RequestCancel(Guid userId, Guid sessionId)
    {
        if (!_runs.TryGetValue((userId, sessionId), out var run) || !run.IsActive) return false;
        lock (run.Gate)
        {
            run.CancelRequested = true;
        }
        try
        {
            run.Cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放：运行可能刚好结束
        }
        _logger.LogInformation("[RunHub] cancel requested run={Run} session={Session}", run.RunId, sessionId);
        return true;
    }

    public async IAsyncEnumerable<RunFrame> SubscribeAsync(
        Guid userId, Guid sessionId, long afterSeq,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!_runs.TryGetValue((userId, sessionId), out var run))
        {
            throw new RunNotFoundException();
        }

        var inbox = Channel.CreateUnbounded<RunFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        List<RunFrame> snapshot;
        bool alreadyEnded;
        lock (run.Gate)
        {
            if (!run.Replayable && afterSeq < run.LastSeq) throw new RunNotReplayableException();
            snapshot = run.Buffer.Where(f => f.Seq > afterSeq).ToList();
            alreadyEnded = run.EndedAt is not null;
            if (!alreadyEnded) run.Subscribers.Add(inbox);
        }

        try
        {
            foreach (var f in snapshot) yield return f;
            if (alreadyEnded) yield break; // 已经结束：回放完即结束（缓冲里已含 end）

            var ping = TimeSpan.FromSeconds(Math.Max(5, _options.Value.PingSeconds));
            while (true)
            {
                if (ct.IsCancellationRequested) yield break;

                var waitRead = inbox.Reader.WaitToReadAsync(ct).AsTask();
                var delay = Task.Delay(ping, ct);
                var done = await Task.WhenAny(waitRead, delay);
                if (ReferenceEquals(done, delay))
                {
                    if (ct.IsCancellationRequested) yield break;
                    yield return new RunFrame(0, "", IsPing: true);
                    continue;
                }
                if (!await waitRead) yield break; // 运行结束：通道已被收尾
                while (inbox.Reader.TryRead(out var f)) yield return f;
            }
        }
        finally
        {
            lock (run.Gate)
            {
                run.Subscribers.Remove(inbox);
            }
            inbox.Writer.TryComplete();
        }
    }

    // ---------------- 运行驱动 ----------------

    private async Task DriveAsync(ActiveRun run, ChatStreamRequest request)
    {
        var opts = _options.Value;
        var maxMinutes = Math.Max(1, opts.MaxRunMinutes);
        var maxBytes = (long)Math.Max(1, opts.MaxBufferMegabytes) * 1024 * 1024;

        using var cts = new CancellationTokenSource();
        run.Cts = cts;
        using var timer = new Timer(_ =>
        {
            run.TimedOut = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }, null, TimeSpan.FromMinutes(maxMinutes), Timeout.InfiniteTimeSpan);

        try
        {
            await foreach (var ev in _orchestrator.StreamAsync(request, cts.Token))
            {
                Append(run, ev, maxBytes);
            }

            run.Complete(ResolveFinalStatus(run, cts));

            if (run.TimedOut)
            {
                run.Code = "RUN_TIMEOUT";
                AppendRaw(run, Serialize(AgentEvent.Error("RUN_TIMEOUT",
                    $"运行超过 {maxMinutes} 分钟上限，已中止（已生成内容已保存）", "")), maxBytes);
            }
            else if (run.CancelRequested)
            {
                run.Code = "INTERRUPTED";
                AppendRaw(run, Serialize(AgentEvent.Error("INTERRUPTED", "运行已取消", "")), maxBytes);
            }
        }
        catch (OperationCanceledException)
        {
            run.Complete(run.TimedOut ? RunStatus.Failed : RunStatus.Interrupted);
            run.Code = run.TimedOut ? "RUN_TIMEOUT" : "INTERRUPTED";
            var msg = run.TimedOut ? $"运行超过 {maxMinutes} 分钟上限，已中止（已生成内容已保存）" : "运行已中断";
            AppendRaw(run, Serialize(AgentEvent.Error(run.Code, msg, "")), maxBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[RunHub] run failed run={Run} session={Session}", run.RunId, run.SessionId);
            run.Complete(RunStatus.Failed);
            run.Code = "STREAM_ERROR";
            AppendRaw(run, Serialize(AgentEvent.Error("STREAM_ERROR", "运行异常中止", "")), maxBytes);
        }
        finally
        {
            // 收尾：end 帧 → 完成订阅者 → 发布 run.ended → 通知观察者 → 延时清理
            AppendRaw(run, "{\"kind\":\"end\"}", maxBytes);
            CompleteSubscribers(run);

            _userActive.AddOrUpdate(run.UserId, 0, (_, n) => Math.Max(0, n - 1));
            await TryLoadMessageIdAsync(run);
            PublishEnded(run);
            NotifyObservers(run);
            ScheduleCleanup(run);
        }
    }

    /// <summary>
    /// 终态仲裁：超时 → Failed；收到取消请求或内部产出 INTERRUPTED → Interrupted（即使内部恰好跑完）；
    /// 否则 Completed。
    /// </summary>
    private static RunStatus ResolveFinalStatus(ActiveRun run, CancellationTokenSource cts)
    {
        if (run.TimedOut) return RunStatus.Failed;
        if (run.CancelRequested || run.Code == "INTERRUPTED") return RunStatus.Interrupted;
        return cts.IsCancellationRequested ? RunStatus.Interrupted : RunStatus.Completed;
    }

    private void Append(ActiveRun run, AgentEvent ev, long maxBytes)
    {
        // 累积输出（供 A2A 产出物；与订阅者是否存在无关）
        if (ev.Kind == "text_delta" && ev.Text is { Length: > 0 })
        {
            run.OutputText += ev.Text;
        }
        else if (ev.Kind == "thinking_delta" && ev.Text is { Length: > 0 })
        {
            run.OutputReasoning += ev.Text;
        }
        else if (ev.Kind == "error" && !string.IsNullOrWhiteSpace(ev.Code))
        {
            run.Code = ev.Code;
        }
        else if (ev.Kind == "done" && ev.Usage is not null)
        {
            run.SkippedApprovals = ev.Usage.SkippedApprovals;
        }

        AppendRaw(run, Serialize(ev), maxBytes);
    }

    private void AppendRaw(ActiveRun run, string json, long maxBytes)
    {
        lock (run.Gate)
        {
            var seq = ++run.LastSeq;
            var frame = new RunFrame(seq, json);
            run.Buffer.Add(frame);
            run.BufferBytes += json.Length;
            if (run.BufferBytes > maxBytes)
            {
                // 超限：标记不可回放（已连接的订阅者仍继续收到实时事件）
                run.Replayable = false;
            }
            foreach (var sub in run.Subscribers) sub.Writer.TryWrite(frame);
        }
    }

    private static string Serialize(AgentEvent ev) => JsonSerializer.Serialize(ev, UserEventBus.SseJsonOptions);

    private static void CompleteSubscribers(ActiveRun run)
    {
        List<Channel<RunFrame>> subs;
        lock (run.Gate)
        {
            subs = run.Subscribers.ToList();
            run.Subscribers.Clear();
        }
        foreach (var s in subs) s.Writer.TryComplete();
    }

    /// <summary>
    /// 运行结束后取助手消息 ID：优先用幂等记录（带 clientMessageId 时单行查表），
    /// 否则取该会话最近窗口内最后一条 assistant 消息（窗口查询，代价很小）。
    /// </summary>
    private async Task TryLoadMessageIdAsync(ActiveRun run)
    {
        if (!string.IsNullOrWhiteSpace(run.ClientMessageId))
        {
            try
            {
                var key = $"{run.UserId}:{run.ClientMessageId}";
                var row = await _chat.GetIdempotencyAsync(run.UserId, key, CancellationToken.None);
                if (row is not null)
                {
                    using var doc = JsonDocument.Parse(row.ResponseJson);
                    if (doc.RootElement.TryGetProperty("messageId", out var mid) && mid.ValueKind == JsonValueKind.String)
                    {
                        run.MessageId = mid.GetString();
                        if (run.MessageId is not null) return;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[RunHub] 读取运行结果消息 ID 失败 run={Run}", run.RunId);
            }
        }

        try
        {
            var recent = await _chat.ListMessagesWindowAsync(run.UserId, run.SessionId, 6, null, CancellationToken.None);
            var last = recent.LastOrDefault(m => m.Role == ChatRole.Assistant);
            if (last is not null) run.MessageId = last.Id.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[RunHub] 读取会话最近消息失败 run={Run}", run.RunId);
        }
    }

    private void PublishEnded(ActiveRun run)
    {
        var status = run.Status switch
        {
            RunStatus.Completed => "completed",
            RunStatus.Interrupted => "interrupted",
            _ => "failed",
        };
        _events.Publish(run.UserId, "run.ended", new
        {
            sessionId = run.SessionId,
            runId = run.RunId,
            status,
            code = run.Code,
            cancelRequested = run.CancelRequested,
            messageId = run.MessageId,
            endedAt = run.EndedAt,
        });
    }

    private void NotifyObservers(ActiveRun run)
    {
        var observers = _observers.All;
        if (observers.Count == 0) return;
        RunCompletionInfo info;
        lock (run.Gate)
        {
            info = new RunCompletionInfo(run.UserId, run.SessionId, run.RunId, run.ClientMessageId,
                run.Status, run.CancelRequested, run.OutputText, run.Code,
                run.StartedAt, run.EndedAt ?? DateTimeOffset.UtcNow, run.SkippedApprovals);
        }
        foreach (var ob in observers)
        {
            try
            {
                ob.OnRunCompleted(info);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[RunHub] 观察者回调失败 run={Run}", run.RunId);
            }
        }
    }

    private void ScheduleCleanup(ActiveRun run)
    {
        var retention = TimeSpan.FromMinutes(Math.Max(1, _options.Value.RunRetentionMinutes));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(retention);
            }
            catch
            {
                return;
            }
            // 只移除仍指向该运行的登记项（期间可能已有更新的运行）
            var key = (run.UserId, run.SessionId);
            if (_runs.TryGetValue(key, out var current) && ReferenceEquals(current, run))
            {
                _runs.TryRemove(key, out _);
            }
            _runIndex.TryRemove(run.RunId, out _);
        });
    }
}
