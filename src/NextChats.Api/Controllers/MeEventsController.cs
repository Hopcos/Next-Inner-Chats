using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NextChats.Core.Abstractions;

namespace NextChats.Api.Controllers;

/// <summary>
/// 用户级事件流：一个账号一条 SSE，覆盖该账号全部会话的状态通知（运行开始/结束、审批出现/决策）。
/// 只推状态，不推正文；正文走运行订阅端点 GET /api/chat/sessions/{id}/stream。
/// 支持 Last-Event-ID 与 ?after= 续订；空闲每 15 秒写一行 `: ping` 注释保活。
/// </summary>
[ApiController]
[Authorize]
[Route("api/me/events")]
public sealed class MeEventsController(IUserEventBus bus) : ApiControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Stream([FromQuery] long after = 0)
    {
        long afterId = after;
        if (afterId <= 0 && long.TryParse(Request.Headers["Last-Event-ID"].ToString(), out var lastEventId))
        {
            afterId = lastEventId;
        }

        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.Headers.Append("X-Accel-Buffering", "no");
        Response.ContentType = "text/event-stream; charset=utf-8";

        var userId = UserId;

        // hello：告知客户端当前序号，便于之后用 after 续订
        await WriteEvent(0, "hello", $"{{\"serverTime\":\"{DateTimeOffset.UtcNow:O}\",\"lastId\":{bus.CurrentId(userId)}}}");

        try
        {
            await foreach (var frame in bus.SubscribeAsync(userId, afterId, HttpContext.RequestAborted))
            {
                if (frame.IsPing)
                {
                    await Response.WriteAsync(": ping\n\n");
                    await Response.Body.FlushAsync();
                    continue;
                }
                await WriteEvent(frame.Id, frame.EventName, frame.DataJson);
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开：正常结束
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "用户事件流异常 uid={Uid}", userId);
        }

        return new EmptyResult();
    }

    private async Task WriteEvent(long id, string eventName, string dataJson)
    {
        var sb = new System.Text.StringBuilder();
        if (id > 0) sb.Append("id: ").Append(id).Append('\n');
        sb.Append("event: ").Append(eventName).Append('\n');
        sb.Append("data: ").Append(dataJson).Append("\n\n");
        await Response.WriteAsync(sb.ToString());
        await Response.Body.FlushAsync();
    }
}
