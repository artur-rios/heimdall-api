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

/// <summary>
///     Customer accounts (FR-BI): a customer reads their own (UC-75); a System Admin opens one for a Scope Admin and
///     grants or ends a free plan (UC-80), and lists them (UC-81).
/// </summary>
[Route("api")]
public class CustomerAccountController(CommandMediator commandMediator, QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     The caller's own customer account (UC-75): its plan and limits, what it uses of them, and its effective
    ///     status. 404 for a Scope Admin who holds none.
    /// </summary>
    [HttpGet("customer-account")]
    [RoleRequirement((int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<CustomerAccountOutput?>>> GetMine()
    {
        var query = new GetMyCustomerAccountQuery();
        HttpContext.ApplyActor(query);

        var result = await queryMediator.ExecuteQueryAsync<GetMyCustomerAccountQuery, CustomerAccountOutput>(
            query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     The customer accounts, oldest first, all or those whose effective status is <c>status</c>: a lapsed free
    ///     plan or a holderless account is <c>noPlan</c>. System Admin only.
    /// </summary>
    [HttpGet("customer-accounts")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<PaginatedOutput<CustomerAccountOutput>>> List(
        [FromQuery] ListCustomerAccountsQuery query)
    {
        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListCustomerAccountsQuery, CustomerAccountOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Opens a customer account for a live Scope Admin who has none (UC-80): on a free plan when <c>plan</c> is
    ///     given, until <c>until</c> or with no end; without a plan otherwise. System Admin only.
    /// </summary>
    [HttpPost("customer-accounts")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    [ProducesResponseType<DataOutput<CustomerAccountCommandOutput>>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<CustomerAccountCommandOutput?>>> Open(
        [FromBody] OpenCustomerAccountCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<OpenCustomerAccountCommand, CustomerAccountCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Puts an account on a plan for free (UC-80), until <c>until</c> or with no end, whatever it had before.
    ///     409 while the account has a subscription with the configured payment provider: the customer cancels it
    ///     first. System Admin only.
    /// </summary>
    [HttpPut("customer-accounts/{accountId:guid}/complimentary")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<CustomerAccountCommandOutput?>>> GrantComplimentary(
        Guid accountId, [FromBody] GrantComplimentaryPlanCommand command)
    {
        command.AccountId = accountId;

        var result = await commandMediator
            .ExecuteCommandAsync<GrantComplimentaryPlanCommand, CustomerAccountCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Ends an account's free plan now (UC-80): the account becomes <c>PastDue</c> on the plan it had, and its grace
    ///     period starts (FR-BI-24). 409 for an account with no free plan. System Admin only.
    /// </summary>
    [HttpDelete("customer-accounts/{accountId:guid}/complimentary")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<CustomerAccountCommandOutput?>>> EndComplimentary(Guid accountId)
    {
        var command = new EndComplimentaryPlanCommand { AccountId = accountId };

        var result = await commandMediator
            .ExecuteCommandAsync<EndComplimentaryPlanCommand, CustomerAccountCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Asks the payment provider for a checkout of a plan and billing cycle (UC-76) and answers its address.
    ///     Only <c>plan</c> and <c>cycle</c> are read: the price is the provider's configuration. 409 for an account
    ///     that already has a subscription or a free plan with no end; 503 when billing is off or the provider fails.
    /// </summary>
    [HttpPost("customer-account/checkout")]
    [RoleRequirement((int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<CheckoutCommandOutput?>>> StartCheckout(
        [FromBody] StartCheckoutCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<StartCheckoutCommand, CheckoutCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Asks the payment provider to move the caller's subscription to another plan or cycle (UC-77). Only
    ///     <c>plan</c> and <c>cycle</c> are read. 202: the account changes when the provider's event arrives. 409 for
    ///     an account with no subscription, one already on that plan and cycle, or a refused change; 503 when billing
    ///     is off or the provider fails.
    /// </summary>
    [HttpPut("customer-account/plan")]
    [RoleRequirement((int)Roles.ScopeAdmin)]
    [ProducesResponseType<DataOutput<CustomerAccountCommandOutput>>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<DataOutput<CustomerAccountCommandOutput?>>> ChangePlan(
        [FromBody] ChangePlanCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<ChangePlanCommand, CustomerAccountCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Opens the payment provider's portal for the caller's account (UC-78) and answers its address: update the
    ///     card, cancel, read invoices. The request has no body. Allowed for any account status, so an overdue
    ///     customer can fix their payment. 409 for an account that has never paid; 503 when billing is off or the
    ///     provider fails.
    /// </summary>
    [HttpPost("customer-account/portal")]
    [RoleRequirement((int)Roles.ScopeAdmin)]
    public async Task<ActionResult<DataOutput<BillingPortalCommandOutput?>>> OpenBillingPortal()
    {
        var command = new OpenBillingPortalCommand();
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<OpenBillingPortalCommand, BillingPortalCommandOutput>(command);

        return result.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }
}
