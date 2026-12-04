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

namespace ArturRios.Heimdall.WebApi.Controllers;

[Route("api/scopes")]
public class ScopeController(CommandMediator commandMediator, QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     Creates a new scope (UC-01). A System Admin names one or more initial owners and the scope is unbilled; a
    ///     customer — a Scope Admin holding a customer account — names none, and the scope is billed to their account
    ///     and owned by them, within their plan's scope limit, its name unique within the account (FR-BI-04, FR-BI-06).
    /// </summary>
    [HttpPost]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    [ProducesResponseType<DataOutput<CreateScopeCommandOutput>>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<CreateScopeCommandOutput?>>> Create([FromBody] CreateScopeCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<CreateScopeCommand, CreateScopeCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Updates an existing scope's name and description (UC-03). A System Admin, or the holder of the customer
    ///     account the scope is billed to (FR-BI-04).
    /// </summary>
    [HttpPut("{id:guid}")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<UpdateScopeCommandOutput?>>> Update(
        Guid id, [FromBody] UpdateScopeCommand command)
    {
        command.Id = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<UpdateScopeCommand, UpdateScopeCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Logically deletes a scope, cascading to its Users, Google Users, and applications (UC-04). A System Admin,
    ///     or the holder of the customer account the scope is billed to (FR-BI-04).
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<DeleteScopeCommandOutput?>>> Delete(Guid id)
    {
        var command = new DeleteScopeCommand { Id = id };
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<DeleteScopeCommand, DeleteScopeCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Permanently (hard) deletes a scope, removing its Users, Google Users, applications,
    ///     scope permissions, and ownership/membership join rows (UC-05). Restricted to System
    ///     Admins.
    /// </summary>
    [HttpDelete("{id:guid}/hard")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<HardDeleteScopeCommandOutput?>>> HardDelete(Guid id)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<HardDeleteScopeCommand, HardDeleteScopeCommandOutput>(
                new HardDeleteScopeCommand { Id = id });

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Bills a frozen scope to the account of one of its live owners (UC-82): the scope's account lost its holder
    ///     or its plan, and somebody else now pays for it. A holderless account left with no scope is deleted.
    ///     System Admin only.
    /// </summary>
    [HttpPut("{scopeId:guid}/customer-account")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<MoveScopeToCustomerAccountCommandOutput?>>> MoveToCustomerAccount(
        Guid scopeId, [FromBody] MoveScopeToCustomerAccountCommand command)
    {
        command.ScopeId = scopeId;

        var result = await commandMediator
            .ExecuteCommandAsync<MoveScopeToCustomerAccountCommand, MoveScopeToCustomerAccountCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Turns Google Sign-In on or off for a scope (UC-24, FR-GO-01/FR-GO-02). The attribute keeps
    ///     a <c>User</c> out — they can never be a System Admin nor an existing owner — while the
    ///     rules that depend on data it cannot see are the handler's: whether the acting Scope Admin
    ///     owns this scope (AF-24b) and whether the scope is active (AF-24a).
    /// </summary>
    [HttpPut("{id:guid}/google-signin")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<SetGoogleSignInCommandOutput?>>> SetGoogleSignIn(
        Guid id, [FromBody] SetGoogleSignInCommand command)
    {
        command.Id = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SetGoogleSignInCommand, SetGoogleSignInCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Sets how anonymous callers may register in a scope (UC-62, FR-RI-04): <c>Closed</c>,
    ///     <c>InviteOnly</c>, <c>OpenWithInvites</c> or <c>OpenWithoutInvites</c>, by name. Same actors as
    ///     the Google Sign-In toggle (UC-24); a scope whose Google sign-in is on cannot be closed (AF-62d).
    /// </summary>
    [HttpPut("{id:guid}/registration-mode")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<SetScopeRegistrationModeCommandOutput?>>> SetRegistrationMode(
        Guid id, [FromBody] SetScopeRegistrationModeCommand command)
    {
        command.Id = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SetScopeRegistrationModeCommand, SetScopeRegistrationModeCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Opens or closes anonymous self-registration for a scope (UC-47 toggle, FR-SR-02), kept for
    ///     clients that predate the registration mode: <c>true</c> sets <c>OpenWithoutInvites</c> and
    ///     <c>false</c> <c>Closed</c>, under UC-62's rules. Same actors and refusals as the Google
    ///     Sign-In toggle (UC-24).
    /// </summary>
    [HttpPut("{id:guid}/self-registration")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<SetSelfRegistrationCommandOutput?>>> SetSelfRegistration(
        Guid id, [FromBody] SetSelfRegistrationCommand command)
    {
        command.Id = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SetSelfRegistrationCommand, SetSelfRegistrationCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Sets the base links the scope's verification, password-reset and invitation emails point at
    ///     (FR-SR-10). A client system with its own screens for those steps points its users there; a
    ///     verification or password-reset link left out, or sent as null or empty, is cleared and the
    ///     global one applies again. The invitation link is cleared only by an explicit null or empty
    ///     value: left out, the stored one is kept. Same actors and refusals as the self-registration
    ///     toggle.
    /// </summary>
    [HttpPut("{id:guid}/email-links")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<SetScopeEmailLinksCommandOutput?>>> SetEmailLinks(
        Guid id, [FromBody] SetScopeEmailLinksCommand command)
    {
        command.Id = id;
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<SetScopeEmailLinksCommand, SetScopeEmailLinksCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Lists the scope's self-registrations awaiting confirmation (UC-49, FR-SR-11), newest first:
    ///     each one's id, name, address, when it was stored and expires, how many wrong passwords it
    ///     may still take, and whether it has already expired. Never the password hash, salt or token.
    ///     The attribute keeps a <c>User</c> out; whether the acting Scope Admin owns the scope
    ///     (AF-49b) and whether the scope is live (AF-49a) are the handler's.
    /// </summary>
    [HttpGet("{id:guid}/pending-registrations")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<PaginatedOutput<PendingRegistrationOutput>>> ListPendingRegistrations(
        Guid id, [FromQuery] ListPendingRegistrationsQuery query)
    {
        query.ScopeId = id;
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListPendingRegistrationsQuery, PendingRegistrationOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Discards one of the scope's self-registrations awaiting confirmation (UC-50, FR-SR-12). Its
    ///     link stops working — following it answers as for any unknown token — and the registrant may
    ///     sign up again. Same actors as the listing; a registration of another scope answers 404 exactly
    ///     like a missing one (AF-50c).
    /// </summary>
    [HttpDelete("{id:guid}/pending-registrations/{registrationId:guid}")]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<DiscardPendingRegistrationCommandOutput?>>> DiscardPendingRegistration(
        Guid id, Guid registrationId)
    {
        var command = new DiscardPendingRegistrationCommand { ScopeId = id, RegistrationId = registrationId };
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<DiscardPendingRegistrationCommand, DiscardPendingRegistrationCommandOutput>(command);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Lists scopes with pagination and optional filtering (UC-02 read b). A System Admin lists
    ///     every scope; a Scope Admin only the scopes they own, with the total counting those alone.
    /// </summary>
    /// <remarks>
    ///     Ownership is read from the database rather than the token's owned-scope claim, so an owner
    ///     removed from a scope stops seeing it at once. A <c>User</c> has one scope and reads it by
    ///     id, so the collection is refused to them (403).
    /// </remarks>
    [HttpGet]
    [RoleRequirement((int)Roles.SystemAdmin, (int)Roles.ScopeAdmin)]
    public async Task<ActionResult<PaginatedOutput<ScopeOutput>>> List([FromQuery] ListScopesQuery query)
    {
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListScopesQuery, ScopeOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Retrieves a single scope by its public identifier (UC-02). Open to any authenticated actor
    ///     because a Scope Admin reads the scopes they own and a User the scope they belong to; that
    ///     per-actor visibility rule (AF-02b) is data-dependent and is therefore enforced by the
    ///     handler.
    /// </summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<DataOutput<ScopeOutput?>>> GetById(Guid id, [FromQuery] bool includeDeleted = false)
    {
        var query = new GetScopeByIdQuery { Id = id, IncludeDeleted = includeDeleted };
        HttpContext.ApplyActor(query);

        var result = await queryMediator.ExecuteQueryAsync<GetScopeByIdQuery, ScopeOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: ScopeMessageMap.StatusCodes);
    }
}
