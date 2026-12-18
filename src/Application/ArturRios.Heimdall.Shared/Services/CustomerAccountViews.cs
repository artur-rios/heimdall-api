using System.Linq.Expressions;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     A customer account as the API shows it (UC-75, UC-80, UC-81): its holder, its <b>effective</b> status — a
///     lapsed free plan or a holderless account has no plan, whatever is stored — its plan and the usage the plan's
///     limits count.
/// </summary>
public sealed record CustomerAccountView(
    Guid Id,
    Guid? PersonId,
    string? Name,
    string? Email,
    string Status,
    string? Plan,
    string? PlanName,
    int? MaxScopes,
    int? MaxUsers,
    int Scopes,
    int Users,
    bool Complimentary,
    DateTime? ComplimentaryUntil,
    DateTime CreatedAt,
    string? BillingCycle,
    DateTime? CurrentPeriodEndsAt,
    bool CancelsAtPeriodEnd,
    DateTime? GraceEndsAt,
    bool Subscribed,
    DateTime? SuspendedAt,
    DateTime? DeletionDueAt,
    string? LapseCause,
    bool PendingCheckout,
    DateTime? PendingCheckoutAt);

/// <summary>Reads <see cref="CustomerAccountView" />s, one rule for every endpoint that shows an account.</summary>
public class CustomerAccountViews(
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    ICustomerLimits limits,
    BillingOptions billing,
    IBillingProvider provider)
{
    private static readonly IReadOnlyDictionary<string, CustomerAccountStatuses> s_statuses =
        Enum.GetValues<CustomerAccountStatuses>().ToDictionary(Name, status => status);

    /// <summary>A status as the API writes it: camelCase.</summary>
    public static string Name(CustomerAccountStatuses status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    /// <summary>A status as the API reads it: its camelCase name exactly.</summary>
    public static bool TryParseStatus(string? name, out CustomerAccountStatuses status) =>
        s_statuses.TryGetValue(name ?? string.Empty, out status);

    /// <summary>
    ///     Accounts whose effective status is <paramref name="status" /> at <paramref name="now" /> — the rule of
    ///     <see cref="CustomerAccount.EffectiveStatusAt" />, as a query.
    /// </summary>
    public static Expression<Func<CustomerAccount, bool>> EffectivelyIn(CustomerAccountStatuses status, DateTime now) =>
        status switch
        {
            CustomerAccountStatuses.Active => x =>
                x.Status == CustomerAccountStatuses.Active && x.PlanId != null && x.PersonId != null &&
                (!x.IsComplimentary || x.ComplimentaryUntil == null || x.ComplimentaryUntil > now),
            CustomerAccountStatuses.NoPlan => x =>
                x.Status == CustomerAccountStatuses.NoPlan ||
                (x.Status == CustomerAccountStatuses.Active &&
                 !(x.PlanId != null && x.PersonId != null &&
                   (!x.IsComplimentary || x.ComplimentaryUntil == null || x.ComplimentaryUntil > now)) &&
                 !(x.PlanId != null && x.PersonId != null && x.IsComplimentary && x.ComplimentaryUntil <= now)),
            // A lapsed grant reads as past due until the billing pass starts its grace.
            CustomerAccountStatuses.PastDue => x =>
                x.Status == CustomerAccountStatuses.PastDue ||
                (x.Status == CustomerAccountStatuses.Active && x.PlanId != null && x.PersonId != null &&
                 x.IsComplimentary && x.ComplimentaryUntil <= now),
            _ => x => x.Status == status
        };

    /// <summary>Every account, or those effectively in <paramref name="status" />, oldest first, holder and plan loaded.</summary>
    public IQueryable<CustomerAccount> List(CustomerAccountStatuses? status, DateTime now)
    {
        var accounts = accountReader.Query().AsNoTracking().Include(x => x.Person).Include(x => x.Plan);
        var filtered = status is { } wanted ? accounts.Where(EffectivelyIn(wanted, now)) : accounts;

        return filtered.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id);
    }

    public async Task<CustomerAccountView?> ByIdAsync(long accountId, CancellationToken cancellationToken = default) =>
        await accountReader.Query().AsNoTracking().Include(x => x.Person).Include(x => x.Plan)
            .FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken) is { } account
            ? await ViewAsync(account, DateTime.UtcNow, cancellationToken)
            : null;

    public async Task<CustomerAccountView?> ByHolderAsync(Guid personPublicId, CancellationToken cancellationToken = default) =>
        await accountReader.Query().AsNoTracking().Include(x => x.Person).Include(x => x.Plan)
            .FirstOrDefaultAsync(x => x.Person != null && x.Person.PublicId == personPublicId, cancellationToken) is
        { } account
            ? await ViewAsync(account, DateTime.UtcNow, cancellationToken)
            : null;

    /// <summary>The view of an account read with its holder and plan.</summary>
    public async Task<CustomerAccountView> ViewAsync(
        CustomerAccount account, DateTime now, CancellationToken cancellationToken = default)
    {
        var status = account.EffectiveStatusAt(now);
        var plan = status == CustomerAccountStatuses.NoPlan ? null : account.Plan;
        var usage = await limits.UsageAsync(account.Id, cancellationToken);
        var configured = billing.ConfiguredProviderName(provider);

        // UC-84: only a checkout the configured provider gave blocks a new one (AF-76j); with billing off, none does.
        var pendingCheckout = configured is not null && account.PendingCheckoutIdAt(configured) is not null;

        return new CustomerAccountView(
            account.PublicId,
            account.Person?.PublicId,
            account.Person?.Name,
            account.Person?.Email,
            Name(status),
            plan?.Code,
            plan?.Name,
            plan?.MaxScopes,
            plan?.MaxUsers,
            usage.Scopes,
            usage.Users,
            account.IsComplimentary,
            account.ComplimentaryUntil,
            account.CreatedAt,
            account.BillingCycle is { } cycle ? JsonNamingPolicy.CamelCase.ConvertName(cycle.ToString()) : null,
            account.CurrentPeriodEndsAt,
            account.CancelsAtPeriodEnd,
            account.GraceEndsAt,
            account.HasSubscriptionAt(configured),
            account.SuspendedAt,
            account.DeletionDueAt,
            account.LapseCause is { } cause ? JsonNamingPolicy.CamelCase.ConvertName(cause.ToString()) : null,
            pendingCheckout,
            pendingCheckout ? account.PendingCheckoutAt : null);
    }
}
