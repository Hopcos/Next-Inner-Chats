using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NextChats.Core.Abstractions;
using NextChats.Core.Domain;

namespace NextChats.Api.Controllers;

/// <summary>
/// 用户侧审批（本人）：普通用户即可查看/决策自己的工具审批，无需管理员权限。
/// 授权边界：只允许操作自己的审批；他人审批一律 404（不泄露存在性）。
/// </summary>
[ApiController]
[Authorize]
[Route("api/me/approvals")]
public sealed class MeApprovalsController(
    IChatStore chat,
    IApprovalCoordinator coordinator,
    IAuditLogger audit) : ApiControllerBase
{
    /// <summary>本人审批列表：status 缺省=全部；take 上限 200。</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int take = 100)
    {
        var parsed = Enum.TryParse<ApprovalStatus>(status, true, out var st) ? st : (ApprovalStatus?)null;
        var approvals = await chat.ListApprovalsAsync(UserId, parsed, Math.Clamp(take, 1, 200), HttpContext.RequestAborted);
        return Ok(approvals);
    }

    /// <summary>本人审批决策：批准/拒绝（唤醒等待中的运行）。</summary>
    [HttpPost("{id:guid}/decide")]
    public async Task<IActionResult> Decide(Guid id, [FromBody] DecideInput input)
    {
        var approval = await chat.GetApprovalAsync(id, HttpContext.RequestAborted);
        // 他人/不存在一律 404（避免泄露存在性）
        if (approval is null || approval.UserId != UserId) return NotFound(Err("APPROVAL_NOT_FOUND"));

        var decision = input.Approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected;
        var outcome = await coordinator.NotifyDecisionWithOutcomeAsync(
            id, decision, UserId.ToString(), input.Reason, HttpContext.RequestAborted);

        if (outcome == ApprovalDecisionOutcome.NotPending)
        {
            return BadRequest(Err("APPROVAL_NOT_PENDING"));
        }

        await audit.RecordAsync(AuditCategory.Approval, input.Approved ? "APPROVAL.APPROVED" : "APPROVAL.REJECTED",
            $"trc_{Guid.NewGuid():N}"[..24], UserId, approval.ToolName,
            detail: new
            {
                approvalId = id,
                tool = $"{approval.McpServerName}.{approval.ToolName}",
                reason = input.Reason,
                via = "me",
                applied = outcome == ApprovalDecisionOutcome.Applied,
            });

        // applied=false 表示库里已记录，但没有等待中的运行（运行已结束/重启），前端可据此提示
        return Ok(new { ok = true, applied = outcome == ApprovalDecisionOutcome.Applied });
    }

    public sealed record DecideInput(
        [property: JsonPropertyName("approved")] bool Approved,
        [property: JsonPropertyName("reason")] string? Reason = null);
}
