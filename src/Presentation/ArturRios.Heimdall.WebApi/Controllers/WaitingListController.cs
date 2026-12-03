using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>Heimdall's waiting list (UC-70 to UC-73, FR-WL).</summary>
[Route("api")]
public class WaitingListController(CommandMediator commandMediator) : Controller
{
    /// <summary>
    ///     UC-70: join the waiting list. Every valid address is answered <c>202</c> with one message before anything is
    ///     looked up (FR-WL-02); the entry and its confirmation email follow after the response.
    /// </summary>
    [HttpPost("waiting-list")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    [ProducesResponseType<DataOutput<JoinWaitingListCommandOutput>>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<DataOutput<JoinWaitingListCommandOutput?>>> Join(
        [FromBody] JoinWaitingListCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<JoinWaitingListCommand, JoinWaitingListCommandOutput>(command);

        return result.ToActionResult(statusMap: WaitingListMessageMap.StatusCodes);
    }

    /// <summary>UC-71: confirm a waiting-list entry with the token from its email (FR-WL-04).</summary>
    [HttpPost("waiting-list/confirm")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<WaitingListEntryCommandOutput?>>> Confirm(
        [FromBody] ConfirmWaitingListEntryCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<ConfirmWaitingListEntryCommand, WaitingListEntryCommandOutput>(command);

        return result.ToActionResult(statusMap: WaitingListMessageMap.StatusCodes);
    }

    /// <summary>UC-71: leave the waiting list with the token from its email (FR-WL-05).</summary>
    [HttpPost("waiting-list/leave")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<WaitingListEntryCommandOutput?>>> Leave(
        [FromBody] LeaveWaitingListCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<LeaveWaitingListCommand, WaitingListEntryCommandOutput>(command);

        return result.ToActionResult(statusMap: WaitingListMessageMap.StatusCodes);
    }
}
