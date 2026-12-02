using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Query;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>
///     Registration invitations (UC-64…UC-67): single-use codes, each bound to one address and one target — a
///     scope, whose owners and System Admins send them, or Heimdall, whose System Admins do.
/// </summary>
[Route("api")]
public class RegistrationInvitationController(CommandMediator commandMediator, QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     Invites up to 50 addresses to register in the scope as <c>User</c>s (UC-64, FR-RI-12): each is emailed a
    ///     code of its own, valid for <c>lifetimeInSeconds</c> (3600 to 2592000; seven days when omitted). Answers
    ///     each address's result in the order given — <c>Sent</c> with the invitation's id and expiry,
    ///     <c>AlreadyRegistered</c>, <c>CoolingDown</c> or <c>Invalid</c>. The code is never in the answer. A
    ///     System Admin or an owner of the scope may call it; the scope's mode must accept invitations.
    /// </summary>
    /// <remarks>
    ///     Under the account-creation rate limit (Threat Model TH-51): thirty requests a minute per acting person, and
    ///     as many per address, shared with the person-creation endpoints. It counts requests, not addresses, so
    ///     one actor's worst case is about 1,500 emails a minute.
    /// </remarks>
    [HttpPost("scopes/{id:guid}/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    [EnableRateLimiting(RateLimitingConfiguration.AccountCreationRateLimitPolicy)]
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
    ///     route does. System Admins only; Heimdall's registration mode must be <c>InviteOnly</c>. Under the
    ///     account-creation rate limit, as the scope route is.
    /// </summary>
    [HttpPost("system/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    [EnableRateLimiting(RateLimitingConfiguration.AccountCreationRateLimitPolicy)]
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

    /// <summary>
    ///     Lists the scope's registration invitations (UC-65, FR-RI-16), newest first and optionally of one
    ///     <c>status</c> — <c>Pending</c>, <c>Used</c>, <c>Exhausted</c>, <c>Expired</c> or <c>Revoked</c>: each one's
    ///     id, address, status, when it was created and expires, when it was used or revoked, and who sent it. Never
    ///     the code or its digest. A System Admin or an owner of the scope may call it.
    /// </summary>
    [HttpGet("scopes/{id:guid}/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<PaginatedOutput<RegistrationInvitationOutput>>> ListForScope(
        Guid id, [FromQuery] ListRegistrationInvitationsQuery query)
    {
        query.ScopeId = id;
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListRegistrationInvitationsQuery, RegistrationInvitationOutput>(
                query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>Lists Heimdall's registration invitations (UC-65, FR-RI-16), as the scope route does. System Admins only.</summary>
    [HttpGet("system/registration-invitations")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<PaginatedOutput<RegistrationInvitationOutput>>> ListForHeimdall(
        [FromQuery] ListRegistrationInvitationsQuery query)
    {
        // The query string cannot name a scope ([JsonIgnore]); this route is Heimdall's.
        query.ScopeId = null;
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListRegistrationInvitationsQuery, RegistrationInvitationOutput>(
                query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Revokes an open invitation of the scope (UC-66, FR-RI-17): its code stops working at once. An unknown
    ///     invitation, or one of another target, answers 404; one already used, revoked or expired (or exhausted)
    ///     answers 409 saying which. A System Admin or an owner of the scope may call it.
    /// </summary>
    [HttpDelete("scopes/{id:guid}/registration-invitations/{invitationId:guid}")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<RevokeRegistrationInvitationCommandOutput?>>> RevokeForScope(
        Guid id, Guid invitationId)
    {
        var command = new RevokeRegistrationInvitationCommand { ScopeId = id, InvitationId = invitationId };
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<RevokeRegistrationInvitationCommand, RevokeRegistrationInvitationCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>Revokes an open Heimdall invitation (UC-66, FR-RI-17), as the scope route does. System Admins only.</summary>
    [HttpDelete("system/registration-invitations/{invitationId:guid}")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<RevokeRegistrationInvitationCommandOutput?>>> RevokeForHeimdall(
        Guid invitationId)
    {
        var command = new RevokeRegistrationInvitationCommand { ScopeId = null, InvitationId = invitationId };
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<RevokeRegistrationInvitationCommand, RevokeRegistrationInvitationCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }
}
