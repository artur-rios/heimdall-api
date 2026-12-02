using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Mediator.Command;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>
///     Registration invitations (UC-64…UC-67): single-use codes, each bound to one address and one target — a
///     scope, whose owners and System Admins send them, or Heimdall, whose System Admins do.
/// </summary>
[Route("api")]
public class RegistrationInvitationController(CommandMediator commandMediator) : Controller
{
    /// <summary>
    ///     Invites up to 50 addresses to register in the scope as <c>User</c>s (UC-64, FR-RI-12): each is emailed a
    ///     code of its own, valid for <c>lifetimeInSeconds</c> (3600 to 2592000; seven days when omitted). Answers
    ///     each address's result in the order given — <c>Sent</c> with the invitation's id and expiry,
    ///     <c>AlreadyRegistered</c>, <c>CoolingDown</c> or <c>Invalid</c>. The code is never in the answer. A
    ///     System Admin or an owner of the scope may call it; the scope's mode must accept invitations.
    /// </summary>
    [HttpPost("scopes/{id:guid}/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<SendRegistrationInvitationsCommandOutput?>>> SendForScope(
        Guid id, [FromBody] SendRegistrationInvitationsCommand command)
    {
        command.ScopeId = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SendRegistrationInvitationsCommand, SendRegistrationInvitationsCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Invites up to 50 addresses to register in Heimdall as <c>SystemAdmin</c>s (UC-64, FR-RI-12), as the scope
    ///     route does. System Admins only; Heimdall's registration mode must be <c>InviteOnly</c>.
    /// </summary>
    [HttpPost("system/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<SendRegistrationInvitationsCommandOutput?>>> SendForHeimdall(
        [FromBody] SendRegistrationInvitationsCommand command)
    {
        // The body cannot name a scope ([JsonIgnore]); this route is Heimdall's.
        command.ScopeId = null;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SendRegistrationInvitationsCommand, SendRegistrationInvitationsCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }
}
