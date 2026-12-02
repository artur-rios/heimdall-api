using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Query;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>Heimdall's own settings, which no scope holds. Every action is restricted to System Admins.</summary>
[Route("api/system")]
public class SystemController(CommandMediator commandMediator, QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     Reads Heimdall's registration mode — whether System Admins may be registered by invitation — and
    ///     when it was set (UC-63, FR-RI-06). A fresh installation answers <c>InviteOnly</c>.
    /// </summary>
    [HttpGet("registration-mode")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<HeimdallRegistrationModeOutput?>>> GetRegistrationMode()
    {
        var result = await queryMediator.ExecuteQueryAsync<GetHeimdallRegistrationModeQuery, HeimdallRegistrationModeOutput>(
            new GetHeimdallRegistrationModeQuery(), HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Sets Heimdall's registration mode (UC-63, FR-RI-06): <c>Closed</c> or <c>InviteOnly</c>, by name. An
    ///     open mode would let anyone become a System Admin, so it is refused (AF-63b).
    /// </summary>
    [HttpPut("registration-mode")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<SetHeimdallRegistrationModeCommandOutput?>>> SetRegistrationMode(
        [FromBody] SetHeimdallRegistrationModeCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<SetHeimdallRegistrationModeCommand, SetHeimdallRegistrationModeCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }
}
