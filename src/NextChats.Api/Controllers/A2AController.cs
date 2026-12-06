using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NextChats.Core.Abstractions;
using NextChats.Core.Configuration;
using NextChats.Core.Services;
using NextChats.Core.Entities;

namespace NextChats.Api.Controllers;

/// <summary>
/// A2A v1.0 门面（JSON-RPC 绑定，单向：外部 Agent 委派任务给 Next-Chats，并跟踪它）。
///
/// 端点：
///  - GET  /.well-known/agent-card.json          能力发现（匿名，无密钥）
///  - POST /a2a                                  JSON-RPC：SendMessage / GetTask / ListTasks / CancelTask /
///                                               SendStreamingMessage / SubscribeToTask
///  - GET  /api/a2a/tasks/{id}/artifacts/{name}  大产出物下载（Bearer，仅本人）
///
/// 约定（与委派方对齐）：taskId = runId，contextId = sessionId；
/// 审批只能由人在界面完成，本门面只上报 TASK_STATE_INPUT_REQUIRED，不接受通过 A2A 回复审批。
/// </summary>
[ApiController]
[Authorize]
public sealed class A2AController(
    IRunHub runHub,
    IChatStore chat,
    IA2ATaskStore taskStore,
    A2ATaskCoordinator coordinator,
    IA2AArtifactStore artifacts,
    IOptions<A2AOptions> a2aOptions,
    IOptions<RunOptions> runOptions,
    ILogger<A2AController> logger) : ApiControllerBase
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private string BaseUrl => $"{Request.Scheme}://{Request.Host}";
    private int InlineBytes => Math.Max(1024, a2aOptions.Value.InlineArtifactBytes);

    // ================= 能力发现 =================

    [AllowAnonymous]
    [HttpGet("/.well-known/agent-card.json")]
    public IActionResult AgentCard()
    {
        var card = new JsonObject
        {
            ["name"] = "Next Chats",
            ["description"] = "企业级 chat/agent 平台：可用 UBS 知识库、MCP 工具与工作空间代码分析执行深度调查任务。",
            ["version"] = "1.0.0",
            ["supportedInterfaces"] = new JsonArray
            {
                new JsonObject
                {
                    ["url"] = $"{BaseUrl}/a2a",
                    ["protocolBinding"] = "JSONRPC",
                    ["protocolVersion"] = "1.0",
                },
            },
            ["capabilities"] = new JsonObject
            {
                ["streaming"] = true,
                ["pushNotifications"] = false,
                ["extendedAgentCard"] = false,
            },
            ["defaultInputModes"] = new JsonArray("text/plain"),
            ["defaultOutputModes"] = new JsonArray("text/markdown", "application/json"),
            ["securitySchemes"] = new JsonObject
            {
                ["bearer"] = new JsonObject
                {
                    ["httpAuthSecurityScheme"] = new JsonObject
                    {
                        ["scheme"] = "Bearer",
                        ["bearerFormat"] = "JWT",
                        ["description"] = "登录 /api/auth/login（带 client=assistant）取得的 access token；refresh 一次性轮换，需串行刷新。",
                    },
                },
            },
            ["securityRequirements"] = new JsonArray
            {
                new JsonObject
                {
                    ["schemes"] = new JsonObject
                    {
                        ["bearer"] = new JsonObject
                        {
                            ["list"] = new JsonArray(),
                        },
                    },
                },
            },
            ["skills"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "deep-investigation",
                    ["name"] = "深度调查与知识检索",
                    ["description"] = "基于 UBS 文档/代码图谱/Kafka/K8s/MCP 工具执行多轮 ReAct 调查，产出 Markdown 报告。输入为自然语言业务问题，返回 Task 并在完成时生成 Markdown 格式的完整分析结果。",
                    ["tags"] = new JsonArray("ubs", "investigation", "code-graph", "mcp"),
                    ["examples"] = new JsonArray(
                        "请查询 PE Prod 环境中玩家 19374153 的角色同步情况，以及规则引擎为何未触发奖励",
                        "请排查 UBS.KafkaConsumer 中关于 PlayerEnrollment 的处理逻辑是否有潜在死锁"
                    ),
                    ["inputModes"] = new JsonArray("text/plain"),
                    ["outputModes"] = new JsonArray("text/markdown", "application/json"),
                },
                new JsonObject
                {
                    ["id"] = "code-analysis",
                    ["name"] = "工作空间代码分析",
                    ["description"] = "在已授权的工作空间内检索与阅读代码，分析架构调用链路，给出缺陷分析与修复建议。输入为自然语言问题或代码符号，最长执行 30 分钟。",
                    ["tags"] = new JsonArray("code", "workspace", "architecture"),
                    ["examples"] = new JsonArray(
                        "分析当前工作空间里 Orleans Grain 的状态持久化机制",
                        "检查 Channel 与 Waiter 链表是否存在长生命周期引用泄漏"
                    ),
                    ["inputModes"] = new JsonArray("text/plain"),
                    ["outputModes"] = new JsonArray("text/markdown"),
                },
            },
            ["documentationUrl"] = $"{BaseUrl}/a2a-doc",
            ["provider"] = new JsonObject
            {
                ["organization"] = "UBS",
                ["url"] = BaseUrl,
            },
        };
        return Content(card.ToJsonString(Json), "application/json");
    }

    // ================= 对接约定（给委派方看的机读文档） =================

    [AllowAnonymous]
    [HttpGet("/a2a-doc")]
    public IActionResult Doc()
    {
        var md = """
# Next Chats · A2A v1.0 对接约定

- 协议：A2A **1.0**（规范锁定官方仓库 `a2aproject/A2A` 标签 `v1.0.1`，提交 `3303592588e388e62e0f69f701af531d2f4e3991`），绑定 **JSON-RPC 2.0 over HTTP**（`POST /a2a`）。
- 能力发现：`GET /.well-known/agent-card.json`；请求需携带 `A2A-Version: 1.0`。
- 认证方式：`Authorization: Bearer <access token>`。
  登录端点：`POST /api/auth/login`，请求体带 `client=assistant`（与浏览器 session 隔离，互不踢下线）。
  token 机制：access token 有效期 30 分钟；通过 `POST /api/auth/refresh` 刷新（刷新令牌有效期 7 天且一次性轮换，客户端必须串行刷新）。
- 权限与安全：助手委派执行的会话默认遵从安全审批策略，若运行遇写类/敏感操作需在 Next Chats 前端完成人工审批；外部 Agent 委派只支持查阅与诊断任务。
- 语义映射：
  - `taskId` = Next Chats 内部运行 id（UUID）
  - `contextId` = Next Chats 会话 id（UUID），同一 contextId 下连续提问表示在同会话追问
  - 每条新提问创建一个新 task；同一 contextId 下发起新提问将取消旧运行（旧 task → `TASK_STATE_CANCELED`，状态消息注明被新任务取代）
- 状态集合（ProtoJSON 枚举字符串）：
  - `TASK_STATE_SUBMITTED` / `TASK_STATE_WORKING` / `TASK_STATE_INPUT_REQUIRED`
  - `TASK_STATE_COMPLETED` / `TASK_STATE_FAILED` / `TASK_STATE_CANCELED` / `TASK_STATE_REJECTED`
- 审批规则（v1 不通过 A2A 直接决策）：
  - 当工具调用需要用户确认时，任务进入 `TASK_STATE_INPUT_REQUIRED`
  - 状态消息注明审批内容及 Next Chats 前端深度链接（如 `/?session=<id>`）
  - A2A 接口不接受审批回复，用户在前端审批通过后任务自动恢复执行
- 跟踪与断线重连：
  - 流式连接：`POST /a2a` 方法 `SendStreamingMessage` 或 `SubscribeToTask`，以 SSE 协议推送 `task` / `statusUpdate` / `artifactUpdate`
  - 空闲保活：每 15 秒发送 `: ping\n\n`
  - 断线续订流程：先调用 `GetTask`，若任务已处于终态直接获取产出；若为非终态再调用 `SubscribeToTask`（终态调用 `SubscribeToTask` 将按规范返回 `UNSUPPORTED_OPERATION`）
- 批量与兜底核对：
  - 启动或断线兜底调用 `ListTasks`：支持单 `status` 过滤、`statusTimestampAfter` 过滤及基于 keyset 的 `pageToken` / `nextPageToken` 游标分页
  - 建议时间锚点取自 HTTP 响应头 `Date`（或任务 `status.timestamp`），滚动窗口回退 1 分钟去重核对
  - `ListTasks` 严格按当前 Token 隔离，仅返回该用户本人的任务；访问他人任务返回 `TASK_NOT_FOUND`
- 产出物（Artifacts）：
  - 单个产出物内联上限约 64 KB；超出时使用带 `url`、`mediaType`、`filename` 的 Part 提供全文下载端点（`GET /api/a2a/tasks/{id}/artifacts/answer`）
  - 产出物与终态任务在服务端保留 **7 天**，过期后返回 `TASK_NOT_FOUND`
- 取消规则（`CancelTask`）：
  - 进行中（`WORKING` / `INPUT_REQUIRED`）调用取消：返回 `TASK_STATE_WORKING` 并在状态消息中注明“已请求取消”，任务完全终止后置为 `TASK_STATE_CANCELED`
  - 已取消任务再次取消：幂等返回 `TASK_STATE_CANCELED`（HTTP 200）
  - 已完成/失败/拒绝任务调用取消：返回 `TASK_NOT_CANCELABLE`（`-32002`）
  - 取消与完成并发竞态：优先置为 `TASK_STATE_CANCELED` 并完整保留已生成内容
- 错误格式：遵循 JSON-RPC 2.0 与规范定义的 `google.rpc.ErrorInfo` 结构。
""";
        return Content(md, "text/markdown; charset=utf-8");
    }

    // ================= JSON-RPC 入口 =================

    [HttpPost("/a2a")]
    public async Task A2A()
    {
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(Request.Body, cancellationToken: HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            await WriteRpcError(null, -32700, "Parse error", null);
            return;
        }
        if (body is null)
        {
            await WriteRpcError(null, -32700, "Parse error", null);
            return;
        }

        var id = body["id"];
        var method = body["method"]?.GetValue<string>() ?? "";
        var p = body["params"] as JsonObject ?? new JsonObject();

        // 版本闸门：A2A-Version 必须为 1.0（缺失视为 1.0，兼容只发一次的客户端）
        var version = Request.Headers["A2A-Version"].ToString();
        if (!string.IsNullOrWhiteSpace(version) && !version.StartsWith("1.", StringComparison.Ordinal))
        {
            await WriteRpcError(id, -32005, $"Unsupported A2A version: {version}", "VERSION_NOT_SUPPORTED");
            return;
        }

        try
        {
            switch (method)
            {
                case "SendMessage":
                    await HandleSendMessage(id, p, stream: false);
                    break;
                case "SendStreamingMessage":
                    await HandleSendMessage(id, p, stream: true);
                    break;
                case "GetTask":
                    await HandleGetTask(id, p);
                    break;
                case "ListTasks":
                    await HandleListTasks(id, p);
                    break;
                case "CancelTask":
                    await HandleCancelTask(id, p);
                    break;
                case "SubscribeToTask":
                    await HandleSubscribe(id, p);
                    break;
                default:
                    await WriteRpcError(id, -32601, $"Method not found: {method}", null);
                    break;
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "[A2A] 参数解析失败 method={Method}", method);
            await WriteRpcError(id, -32602, "Invalid params", "INVALID_PARAMS");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[A2A] 处理失败 method={Method}", method);
            await WriteRpcError(id, -32603, "Internal error", "INTERNAL");
        }
    }

    // ================= SendMessage / SendStreamingMessage =================

    private async Task HandleSendMessage(JsonNode? id, JsonObject p, bool stream)
    {
        var message = p["message"] as JsonObject
            ?? throw new JsonException("message required");
        var messageId = message["messageId"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
        var text = CollectText(message["parts"] as JsonArray);
        if (string.IsNullOrWhiteSpace(text))
        {
            await WriteRpcError(id, -32602, "message.parts has no text part", "INVALID_PARAMS");
            return;
        }

        var contextIdRaw = message["contextId"]?.GetValue<string>();
        var taskIdRaw = message["taskId"]?.GetValue<string>();
        var cfg = p["configuration"] as JsonObject;
        var returnImmediately = cfg?["returnImmediately"]?.GetValue<bool>() ?? false;

        // 已有 taskId：按约定“审批不能走 A2A”，这里只回提示，不改变任务状态
        if (!string.IsNullOrWhiteSpace(taskIdRaw) && Guid.TryParse(taskIdRaw, out var existingTaskId))
        {
            var existing = await coordinator.GetViewAsync(UserId, existingTaskId, HttpContext.RequestAborted);
            if (existing is null)
            {
                await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND");
                return;
            }
            var reminder = existing.State switch
            {
                A2AStates.InputRequired => "该任务在等待人工审批：请在 Next Chats 界面完成审批，A2A 不接受审批回复。",
                _ when A2AStates.IsTerminal(existing.State) => "该任务已结束；如需继续，请在同一 contextId 下发起新任务。",
                _ => "该任务仍在执行中；A2A 不支持向正在运行的任务追加消息。",
            };
            var view = existing with { StatusMessage = reminder };
            if (stream) await StreamSingleTask(id, view);
            else await WriteRpcResult(id, WrapTask(TaskJson(view, includeArtifacts: true)));
            return;
        }

        // 解析/创建会话（contextId = 会话 id，必须属于本人）
        Guid sessionId;
        if (!string.IsNullOrWhiteSpace(contextIdRaw) && Guid.TryParse(contextIdRaw, out var ctx))
        {
            var session = await chat.GetSessionAsync(UserId, ctx, HttpContext.RequestAborted);
            if (session is null)
            {
                await WriteRpcError(id, -32001, "Context not found", "TASK_NOT_FOUND");
                return;
            }
            sessionId = session.Id;
        }
        else
        {
            var title = text.Length > 20 ? text[..20] + "…" : text;
            var created = await chat.CreateSessionAsync(UserId, title, HttpContext.RequestAborted);
            sessionId = created.Id;
        }

        var approvalTimeout = cfg?["metadata"]?["approvalTimeoutSeconds"]?.GetValue<int?>()
            ?? p["metadata"]?["approvalTimeoutSeconds"]?.GetValue<int?>()
            ?? a2aOptions.Value.DefaultApprovalTimeoutSeconds;

        var req = new ChatStreamRequest
        {
            UserId = UserId,
            SessionId = sessionId,
            UserInput = text,
            ClientMessageId = messageId,
            Lang = Lang,
            ApprovalTimeoutSeconds = Math.Clamp(approvalTimeout, 30, 900),
            // A2A 委派任务强制启用“只读工具白名单”，从源头剔除一切写类/修改工具
            ReadOnlyToolsOnly = true,
        };

        var start = runHub.StartOrJoin(req);
        if (start.Status == RunStartStatus.LimitExceeded)
        {
            await WriteRpcError(id, -32001, "Too many concurrent runs", "RUN_LIMIT");
            return;
        }

        var record = await coordinator.CreateAsync(UserId, sessionId, start.RunId, messageId, text, HttpContext.RequestAborted);

        if (stream)
        {
            await StreamTask(id, record.Id, afterSeq: 0);
            return;
        }

        if (!returnImmediately)
        {
            var view = await WaitForSettledAsync(record.Id);
            var body = view is null
                ? TaskJsonFromRecord(record, A2AStates.Working, "已接收任务")
                : TaskJson(view, includeArtifacts: true);
            await WriteRpcResult(id, WrapTask(body));
            return;
        }

        var now = await coordinator.GetViewAsync(UserId, record.Id, HttpContext.RequestAborted);
        var body2 = now is null
            ? TaskJsonFromRecord(record, A2AStates.Working, "已接收任务，正在分析…")
            : TaskJson(now, includeArtifacts: false);
        await WriteRpcResult(id, WrapTask(body2));
    }

    /// <summary>returnImmediately=false 时等待到终态或“需要输入”（规范语义）</summary>
    private async Task<A2ATaskView?> WaitForSettledAsync(Guid taskId)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, runOptions.Value.MaxRunMinutes));
        while (DateTimeOffset.UtcNow < deadline && !HttpContext.RequestAborted.IsCancellationRequested)
        {
            var view = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
            if (view is null) return null;
            if (A2AStates.IsTerminal(view.State) || view.State == A2AStates.InputRequired) return view;
            await Task.Delay(400, HttpContext.RequestAborted);
        }
        return await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
    }

    // ================= GetTask =================

    private async Task HandleGetTask(JsonNode? id, JsonObject p)
    {
        var taskIdRaw = p["id"]?.GetValue<string>() ?? p["taskId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(taskIdRaw) || !Guid.TryParse(taskIdRaw, out var taskId))
        {
            await WriteRpcError(id, -32602, "id required", "INVALID_PARAMS");
            return;
        }
        var view = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
        if (view is null)
        {
            await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND", new JsonObject { ["taskId"] = taskIdRaw });
            return;
        }
        await WriteRpcResult(id, TaskJson(view, includeArtifacts: true));
    }

    // ================= ListTasks =================

    private async Task HandleListTasks(JsonNode? id, JsonObject p)
    {
        Guid? contextId = Guid.TryParse(p["contextId"]?.GetValue<string>(), out var ctx) ? ctx : null;
        var state = p["status"]?.GetValue<string>();
        DateTimeOffset? after = null;
        var afterRaw = p["statusTimestampAfter"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(afterRaw) && DateTimeOffset.TryParse(afterRaw, out var parsed)) after = parsed;

        var pageSize = p["pageSize"]?.GetValue<int?>() ?? 50;
        var pageToken = p["pageToken"]?.GetValue<string>();
        var includeArtifacts = p["includeArtifacts"]?.GetValue<bool?>() ?? false;

        var page = await coordinator.ListAsync(UserId, contextId, state, after, pageSize, pageToken, includeArtifacts,
            HttpContext.RequestAborted);

        var tasks = new JsonArray();
        foreach (var rec in page.Items)
        {
            var view = await coordinator.GetViewAsync(UserId, rec.Id, HttpContext.RequestAborted);
            if (view is null) continue;
            tasks.Add(TaskJson(view, includeArtifacts));
        }

        var result = new JsonObject
        {
            ["tasks"] = tasks,
            ["nextPageToken"] = page.NextPageToken,
            ["pageSize"] = page.PageSize,
            ["totalSize"] = page.TotalSize,
        };
        await WriteRpcResult(id, result);
    }

    // ================= CancelTask =================

    private async Task HandleCancelTask(JsonNode? id, JsonObject p)
    {
        var taskIdRaw = p["id"]?.GetValue<string>() ?? p["taskId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(taskIdRaw) || !Guid.TryParse(taskIdRaw, out var taskId))
        {
            await WriteRpcError(id, -32602, "id required", "INVALID_PARAMS");
            return;
        }

        var record = await coordinator.MarkCancelRequestedAsync(UserId, taskId, HttpContext.RequestAborted);
        if (record is null)
        {
            await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND", new JsonObject { ["taskId"] = taskIdRaw });
            return;
        }

        var view = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
        if (view is null)
        {
            await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND", new JsonObject { ["taskId"] = taskIdRaw });
            return;
        }

        // 矩阵：已取消 → 幂等返回；其它终态 → 不可取消；运行中 → 返回 WORKING + “已请求取消”
        if (A2AStates.IsTerminal(view.State) && view.State != A2AStates.Canceled)
        {
            await WriteRpcError(id, -32002, "Task is not cancelable", "TASK_NOT_CANCELABLE", new JsonObject { ["taskId"] = taskIdRaw });
            return;
        }

        await WriteRpcResult(id, TaskJson(view, includeArtifacts: true));
    }

    // ================= SubscribeToTask =================

    private async Task HandleSubscribe(JsonNode? id, JsonObject p)
    {
        var taskIdRaw = p["id"]?.GetValue<string>() ?? p["taskId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(taskIdRaw) || !Guid.TryParse(taskIdRaw, out var taskId))
        {
            await WriteRpcError(id, -32602, "id required", "INVALID_PARAMS");
            return;
        }
        var view = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
        if (view is null)
        {
            await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND", new JsonObject { ["taskId"] = taskIdRaw });
            return;
        }
        if (A2AStates.IsTerminal(view.State))
        {
            // 规范：终态任务订阅必须报错（客户端应回退为 GetTask）
            await WriteRpcError(id, -32004, "Task is already in a terminal state", "UNSUPPORTED_OPERATION",
                new JsonObject { ["taskId"] = taskIdRaw, ["state"] = view.State });
            return;
        }

        var after = p["after"]?.GetValue<long?>()
            ?? p["metadata"]?["after"]?.GetValue<long?>()
            ?? 0;
        await StreamTask(id, taskId, after);
    }

    // ================= SSE 流 =================

    private async Task StreamSingleTask(JsonNode? id, A2ATaskView view)
    {
        SetSse();
        await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{IdText(id)},\"result\":{{\"task\":{TaskJson(view, true).ToJsonString(Json)}}}}}");
        await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{IdText(id)},\"result\":{{\"statusUpdate\":{StatusUpdateJson(view).ToJsonString(Json)}}}}}");
    }

    /// <summary>把运行中心的事件流翻译为 A2A StreamResponse（statusUpdate / artifactUpdate）</summary>
    private async Task StreamTask(JsonNode? id, Guid taskId, long afterSeq)
    {
        var view0 = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
        if (view0 is null)
        {
            await WriteRpcError(id, -32001, "Task not found", "TASK_NOT_FOUND");
            return;
        }

        SetSse();
        var idText = IdText(id);
        var lastState = "";

        // 首帧：当前 Task（含已聚合产出）
        await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"result\":{{\"task\":{TaskJson(view0, true).ToJsonString(Json)}}}}}");
        lastState = view0.State;

        var ping = TimeSpan.FromSeconds(Math.Max(5, a2aOptions.Value.PingSeconds));
        try
        {
            await foreach (var frame in runHub.SubscribeAsync(UserId, view0.Record.ContextId, afterSeq, HttpContext.RequestAborted))
            {
                if (frame.IsPing)
                {
                    await Response.WriteAsync(": ping\n\n");
                    await Response.Body.FlushAsync();
                    continue;
                }
                using var doc = JsonDocument.Parse(frame.Json);
                var root = doc.RootElement;
                var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : null;

                switch (kind)
                {
                    case "text_delta":
                        {
                            var text = root.TryGetProperty("text", out var t) ? t.GetString() : null;
                            if (string.IsNullOrEmpty(text)) break;
                            var art = new JsonObject
                            {
                                ["artifactUpdate"] = new JsonObject
                                {
                                    ["taskId"] = taskId.ToString(),
                                    ["contextId"] = view0.Record.ContextId.ToString(),
                                    ["artifact"] = new JsonObject
                                    {
                                        ["artifactId"] = "answer",
                                        ["name"] = "Answer",
                                        ["parts"] = new JsonArray(new JsonObject
                                        {
                                            ["text"] = text,
                                            ["mediaType"] = "text/markdown",
                                        }),
                                    },
                                    ["append"] = true,
                                    ["lastChunk"] = false,
                                },
                            };
                            await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"result\":{art.ToJsonString(Json)}}}");
                            break;
                        }
                    case "thinking_delta":
                        break; // 思考增量不进 A2A（省带宽；需要时可作为独立 artifact 暴露）
                    case "tool_start":
                    case "tool_result":
                    case "context":
                        {
                            var human = HumanProgress(root, kind);
                            if (string.IsNullOrWhiteSpace(human)) break;
                            var upd = new JsonObject
                            {
                                ["statusUpdate"] = new JsonObject
                                {
                                    ["taskId"] = taskId.ToString(),
                                    ["contextId"] = view0.Record.ContextId.ToString(),
                                    ["status"] = new JsonObject
                                    {
                                        ["state"] = A2AStates.Working,
                                        ["message"] = StatusMessage(human),
                                        ["timestamp"] = Iso(DateTimeOffset.UtcNow),
                                    },
                                },
                            };
                            await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"result\":{upd.ToJsonString(Json)}}}");
                            break;
                        }
                    case "approval":
                        {
                            var status = root.TryGetProperty("approvalStatus", out var st) ? st.GetString() : null;
                            if (status != "pending") break;
                            var v = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
                            if (v is null) break;
                            lastState = v.State;
                            var upd = new JsonObject
                            {
                                ["statusUpdate"] = new JsonObject
                                {
                                    ["taskId"] = taskId.ToString(),
                                    ["contextId"] = v.Record.ContextId.ToString(),
                                    ["status"] = new JsonObject
                                    {
                                        ["state"] = A2AStates.InputRequired,
                                        ["message"] = StatusMessage(ApprovalMessage(v)),
                                        ["timestamp"] = Iso(DateTimeOffset.UtcNow),
                                    },
                                },
                            };
                            await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"result\":{upd.ToJsonString(Json)}}}");
                            break;
                        }
                    case "end":
                        goto done;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return; // 订阅者断开：运行继续
        }
        catch (RunNotFoundException)
        {
            await WriteSseFrame(RpcErrorFrame(idText, -32001, "Task not found", "TASK_NOT_FOUND", null));
            return;
        }
        catch (RunNotReplayableException)
        {
            await WriteSseFrame(RpcErrorFrame(idText, -32004, "Run buffer not replayable", "UNSUPPORTED_OPERATION", null));
            return;
        }

    done:
        // 终态帧：以持久化/实时状态为准，以 statusUpdate 表达终态（含 metadata.code），然后正常关闭流。
        // JSON-RPC 错误帧仅用于协议层错误（如 TaskNotFound / ParseError），业务与超时失败一律走状态更新事件。
        var final = await coordinator.GetViewAsync(UserId, taskId, HttpContext.RequestAborted);
        if (final is not null)
        {
            var statusObj = new JsonObject
            {
                ["state"] = final.State,
                ["message"] = StatusMessage(final.StatusMessage ?? ""),
                ["timestamp"] = Iso(DateTimeOffset.UtcNow),
            };

            var finalUpd = new JsonObject
            {
                ["statusUpdate"] = new JsonObject
                {
                    ["taskId"] = taskId.ToString(),
                    ["contextId"] = final.Record.ContextId.ToString(),
                    ["status"] = statusObj,
                },
            };

            var finalMeta = new JsonObject();
            if (final.Record.Code is not null) finalMeta["code"] = final.Record.Code;
            if (final.SkippedApprovals > 0) finalMeta["skippedApprovals"] = final.SkippedApprovals;
            if (finalMeta.Count > 0)
            {
                ((JsonObject)finalUpd["statusUpdate"]!)["metadata"] = finalMeta;
            }

            await WriteSseFrame($"{{\"jsonrpc\":\"2.0\",\"id\":{idText},\"result\":{finalUpd.ToJsonString(Json)}}}");
        }
    }

    private void SetSse()
    {
        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.Headers.Append("X-Accel-Buffering", "no");
        Response.ContentType = "text/event-stream; charset=utf-8";
    }

    private async Task WriteSseFrame(string json)
    {
        await Response.WriteAsync($"data: {json}\n\n");
        await Response.Body.FlushAsync();
    }

    // ================= JSON 映射（ProtoJSON：camelCase，枚举写名字） =================

    private JsonObject TaskJson(A2ATaskView v, bool includeArtifacts)
    {
        var task = new JsonObject
        {
            ["id"] = v.Record.Id.ToString(),
            ["contextId"] = v.Record.ContextId.ToString(),
            ["status"] = new JsonObject
            {
                ["state"] = v.State,
                ["message"] = StatusMessage(StatusTextFor(v)),
                ["timestamp"] = Iso(v.Record.StatusTimestamp),
            },
        };
        var taskMeta = new JsonObject();
        if (v.Record.Code is not null)
        {
            taskMeta["code"] = v.Record.Code;
        }
        if (v.SkippedApprovals > 0)
        {
            taskMeta["skippedApprovals"] = v.SkippedApprovals;
        }
        if (taskMeta.Count > 0)
        {
            task["metadata"] = taskMeta;
        }
        if (includeArtifacts && v.ArtifactLength > 0)
        {
            task["artifacts"] = new JsonArray(ArtifactJson(v));
        }
        return task;
    }

    private static JsonObject TaskJsonFromRecord(A2ATaskRecord r, string state, string message)
        => new()
        {
            ["id"] = r.Id.ToString(),
            ["contextId"] = r.ContextId.ToString(),
            ["status"] = new JsonObject
            {
                ["state"] = state,
                ["message"] = StatusMessage(message),
                ["timestamp"] = Iso(r.StatusTimestamp),
            },
        };

    private JsonObject StatusUpdateJson(A2ATaskView v) => new()
    {
        ["taskId"] = v.Record.Id.ToString(),
        ["contextId"] = v.Record.ContextId.ToString(),
        ["status"] = new JsonObject
        {
            ["state"] = v.State,
            ["message"] = StatusMessage(StatusTextFor(v)),
            ["timestamp"] = Iso(v.Record.StatusTimestamp),
        },
    };

    private string StatusTextFor(A2ATaskView v)
        => v.PendingApproval is null ? (v.StatusMessage ?? "") : ApprovalMessage(v);

    /// <summary>审批状态消息三要素：审什么 / 去哪审 / 不接受 A2A 回复审批</summary>
    private string ApprovalMessage(A2ATaskView v)
    {
        var pend = v.PendingApproval;
        var link = $"{BaseUrl}/?session={v.Record.ContextId}";
        var what = pend is null ? "未知工具" : $"{pend.ServerName}.{pend.ToolName}";
        return $"需要人工审批：{what}。请在 Next Chats 界面审批（{link}）。" +
               "注意：不接受通过 A2A 回复审批；请在界面确认后任务会自动继续。";
    }

    private JsonObject ArtifactJson(A2ATaskView v)
    {
        var meta = new JsonObject
        {
            ["totalLength"] = v.ArtifactLength,
            ["messageId"] = v.MessageId,
        };
        if (v.ArtifactTruncated) meta["truncated"] = true;

        var art = new JsonObject
        {
            ["artifactId"] = "answer",
            ["name"] = "Answer",
            ["metadata"] = meta,
        };

        var useFile = v.ArtifactPath is not null
            || System.Text.Encoding.UTF8.GetByteCount(v.ArtifactText) > InlineBytes;
        if (useFile)
        {
            var url = $"{BaseUrl}/api/a2a/tasks/{v.Record.Id}/artifacts/answer";
            art["parts"] = new JsonArray(new JsonObject
            {
                ["url"] = url,
                ["mediaType"] = "text/markdown",
                ["filename"] = $"answer-{v.Record.Id}.md",
            });
        }
        else
        {
            art["parts"] = new JsonArray(new JsonObject
            {
                ["text"] = v.ArtifactText,
                ["mediaType"] = "text/markdown",
            });
        }
        return art;
    }

    private static JsonObject StatusMessage(string text) => new()
    {
        ["messageId"] = Guid.NewGuid().ToString(),
        ["role"] = "ROLE_AGENT",
        ["parts"] = new JsonArray(new JsonObject { ["text"] = text, ["mediaType"] = "text/plain" }),
    };

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static string HumanProgress(JsonElement root, string? kind)
    {
        string? Get(string name) => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        if (kind == "tool_start")
        {
            var server = Get("serverName");
            var tool = Get("toolName");
            return $"正在调用 {server}.{tool}…";
        }
        if (kind == "tool_result")
        {
            var tool = Get("toolName");
            var ok = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            var code = Get("errorCode");
            return ok ? $"工具 {tool} 已完成。" : $"工具 {tool} 失败（{code ?? "ERROR"}）。";
        }
        if (kind == "context")
        {
            var text = Get("text");
            return string.IsNullOrWhiteSpace(text) ? "" : text!;
        }
        return "";
    }

    // ================= JSON-RPC 写出 =================

    /// <summary>SendMessageResponse 是 oneof(task|message)：结果需包一层 {"task": ...}（GetTask/CancelTask 返回 Task 本体）</summary>
    private static JsonObject WrapTask(JsonObject task) => new() { ["task"] = task };

    private static string IdText(JsonNode? id)
        => id is null ? "null" : id.ToJsonString();

    private async Task WriteRpcResult(JsonNode? id, JsonNode result)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result,
        };
        Response.ContentType = "application/json; charset=utf-8";
        await Response.WriteAsync(payload.ToJsonString(Json));
    }

    private async Task WriteRpcError(JsonNode? id, int code, string message, string? reason, JsonObject? metadata = null)
    {
        Response.ContentType = "application/json; charset=utf-8";
        await Response.WriteAsync(RpcErrorEnvelope(IdText(id), code, message, reason, metadata));
    }

    private static string RpcErrorEnvelope(string idText, int code, string message, string? reason, JsonObject? metadata)
    {
        var err = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };
        if (reason is not null)
        {
            var info = new JsonObject
            {
                ["@type"] = "type.googleapis.com/google.rpc.ErrorInfo",
                ["reason"] = reason,
                ["domain"] = "a2a-protocol.org",
            };
            if (metadata is not null) info["metadata"] = metadata.DeepClone();
            err["data"] = new JsonArray(info);
        }
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idText),
            ["error"] = err,
        };
        return payload.ToJsonString(Json);
    }

    private static string RpcErrorFrame(string idText, int code, string message, string? reason, JsonObject? metadata)
        => RpcErrorEnvelope(IdText(JsonNode.Parse(idText)), code, message, reason, metadata);

    // ================= 大产出物下载 =================

    [HttpGet("/api/a2a/tasks/{taskId:guid}/artifacts/{artifactId}")]
    public async Task<IActionResult> DownloadArtifact(Guid taskId, string artifactId)
    {
        var record = await taskStore.GetAsync(UserId, taskId, HttpContext.RequestAborted);
        if (record is null) return NotFound(Err("TASK_NOT_FOUND"));

        string? text = null;
        if (!string.IsNullOrWhiteSpace(record.ArtifactPath)) text = artifacts.Read(record.ArtifactPath);
        text ??= record.ArtifactText;
        if (text is null) return NotFound(Err("ARTIFACT_NOT_FOUND"));

        Response.Headers.CacheControl = "private, max-age=60";
        return File(Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8",
            $"answer-{taskId}.md");
    }

    // ================= 工具 =================

    private static string CollectText(JsonArray? parts)
    {
        if (parts is null) return "";
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (part is not JsonObject obj) continue;
            if (obj["text"] is JsonNode t && t.GetValueKind() == JsonValueKind.String)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t.GetValue<string>());
            }
        }
        return sb.ToString();
    }

    /// <summary>仅用于 TaskJsonFromRecord 的轻量入参（避免把完整实体暴露给 JSON 组装）</summary>
    public sealed record ThrowableRecord(Guid Id, Guid ContextId, DateTimeOffset StatusTimestamp);
}
