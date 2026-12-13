using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Registration;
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
    ///     System Admin or an owner of the scope may call it; the scope's mode must accept invitations. An application
    ///     of the scope may call it too, with its own token (UC-56), once an owner has allowed it (UC-83): its
    ///     invitations name it as their sender, and a token no longer honoured answers 401, one honoured but not here
    ///     403.
    /// </summary>
    /// <remarks>
    ///     Under the account-creation rate limit (Threat Model TH-51): thirty requests a minute per acting person, and
    ///     as many per address, shared with the person-creation endpoints. It counts requests, not addresses, so
    ///     one actor's worst case is about 1,500 emails a minute.
    /// </remarks>
    [HttpPost("scopes/{id:guid}/registration-invitations")]
    [BearerTokenKind(BearerTokenKind.Person)]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    [EnableRateLimiting(RateLimitingConfiguration.AccountCreationRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<SendRegistrationInvitationsCommandOutput?>>> SendForScope(
        Guid id, [FromBody] SendRegistrationInvitationsCommand command)
    {
        command.ScopeId = id;
        command.ActingApplication = null;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SendRegistrationInvitationsCommand, SendRegistrationInvitationsCommandOutput>(command);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>
    ///     <see cref="SendForScope" /> for an application's own token (FR-AP-18): the same route, chosen by the token's
    ///     kind, and documented there. Anonymous to the person middleware; <see cref="ApplicationTokenMiddleware" />
    ///     validates the token, and the handler checks it live.
    /// </summary>
    [HttpPost("scopes/{id:guid}/registration-invitations")]
    [BearerTokenKind(BearerTokenKind.Application)]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [EnableRateLimiting(RateLimitingConfiguration.AccountCreationRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<SendRegistrationInvitationsCommandOutput?>>> SendForScopeAsApplication(
        Guid id, [FromBody] SendRegistrationInvitationsCommand command)
    {
        if (HttpContext.GetApplicationActor() is not { } application)
        {
            return NotAcceptedToken<SendRegistrationInvitationsCommandOutput>();
        }

        command.ScopeId = id;
        command.ActingApplication = application;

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
    ///     the code or its digest. A System Admin or an owner of the scope may call it. An application allowed to
    ///     send the scope's invitations (UC-83) may call it with its own token, and is listed only those it sent.
    /// </summary>
    [HttpGet("scopes/{id:guid}/registration-invitations")]
    [BearerTokenKind(BearerTokenKind.Person)]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<PaginatedOutput<RegistrationInvitationOutput>>> ListForScope(
        Guid id, [FromQuery] ListRegistrationInvitationsQuery query)
    {
        query.ScopeId = id;
        query.ActingApplication = null;
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListRegistrationInvitationsQuery, RegistrationInvitationOutput>(
                query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary><see cref="ListForScope" /> for an application's own token (FR-AP-18), as the send's twin is.</summary>
    [HttpGet("scopes/{id:guid}/registration-invitations")]
    [BearerTokenKind(BearerTokenKind.Application)]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<ActionResult<PaginatedOutput<RegistrationInvitationOutput>>> ListForScopeAsApplication(
        Guid id, [FromQuery] ListRegistrationInvitationsQuery query)
    {
        if (HttpContext.GetApplicationActor() is not { } application)
        {
            return Unauthorized(PaginatedOutput<RegistrationInvitationOutput>.New
                .WithError(ApplicationTokenMessages.TokenNotAccepted));
        }

        query.ScopeId = id;
        query.ActingApplication = application;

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
    ///     answers 409 saying which. A System Admin or an owner of the scope may call it. An application allowed to
    ///     send the scope's invitations (UC-83) may call it with its own token for those it sent; any other answers 404.
    /// </summary>
    [HttpDelete("scopes/{id:guid}/registration-invitations/{invitationId:guid}")]
    [BearerTokenKind(BearerTokenKind.Person)]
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

    /// <summary><see cref="RevokeForScope" /> for an application's own token (FR-AP-18), as the send's twin is.</summary>
    [HttpDelete("scopes/{id:guid}/registration-invitations/{invitationId:guid}")]
    [BearerTokenKind(BearerTokenKind.Application)]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<ActionResult<DataOutput<RevokeRegistrationInvitationCommandOutput?>>> RevokeForScopeAsApplication(
        Guid id, Guid invitationId)
    {
        if (HttpContext.GetApplicationActor() is not { } application)
        {
            return NotAcceptedToken<RevokeRegistrationInvitationCommandOutput>();
        }

        var command = new RevokeRegistrationInvitationCommand
        {
            ScopeId = id,
            InvitationId = invitationId,
            ActingApplication = application
        };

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

    /// <summary>
    ///     The 401 an application action answers when the request has no application actor: its token did not
    ///     validate offline. The same answer UC-57 gives, with no detail.
    /// </summary>
    private UnauthorizedObjectResult NotAcceptedToken<TOutput>() where TOutput : class =>
        Unauthorized(DataOutput<TOutput?>.New.WithError(ApplicationTokenMessages.TokenNotAccepted));
}
