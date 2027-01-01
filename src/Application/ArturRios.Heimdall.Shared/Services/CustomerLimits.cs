using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     Default <see cref="ICustomerLimits" />, one count query per question.
/// </summary>
/// <remarks>
///     The counts are read, then the caller writes. For a new user there is no lock between: requests creating
///     users at the same moment may each see room for one more and pass the limit by a few. That is accepted by
///     design (FR-BI-05): the limit bounds what a customer is billed for, not anyone's safety, and a lock on every
///     sign-up into a busy scope would cost more than the overshoot. A new scope is counted by a caller that holds
///     the account's row lock, a customer's creation (UC-01, #393) and a move (UC-82), so two of them do not both
///     take the plan's last place (FR-BI-06).
/// </remarks>
public class CustomerLimits(
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    TimeProvider clock) : ICustomerLimits
{
    public async Task<LimitRefusal> CheckNewUserAsync(long scopeId, CancellationToken cancellationToken = default)
    {
        var accountId = await scopeReader.Query()
            .Where(x => x.Id == scopeId)
            .Select(x => x.CustomerAccountId)
            .FirstOrDefaultAsync(cancellationToken);

        if (accountId is not { } billedTo)
        {
            return LimitRefusal.None;
        }

        var account = await AccountAsync(billedTo, cancellationToken);

        if (account is null || !account.IsActiveAt(clock.GetUtcNow().UtcDateTime))
        {
            return NotInForce(account, clock.GetUtcNow().UtcDateTime);
        }

        var users = await CountUsersAsync(billedTo, cancellationToken);

        return users >= account.Plan!.MaxUsers ? LimitRefusal.UserLimitReached : LimitRefusal.None;
    }

    public async Task<LimitRefusal> CheckNewScopeAsync(long customerAccountId,
        CancellationToken cancellationToken = default)
    {
        var account = await AccountAsync(customerAccountId, cancellationToken);

        if (account is null || !account.IsActiveAt(clock.GetUtcNow().UtcDateTime))
        {
            return NotInForce(account, clock.GetUtcNow().UtcDateTime);
        }

        var scopes = await CountScopesAsync(customerAccountId, cancellationToken);

        return scopes >= account.Plan!.MaxScopes ? LimitRefusal.ScopeLimitReached : LimitRefusal.None;
    }

    public async Task<CustomerUsage> UsageAsync(long customerAccountId, CancellationToken cancellationToken = default) =>
        new(await CountScopesAsync(customerAccountId, cancellationToken),
            await CountUsersAsync(customerAccountId, cancellationToken));

    /// <summary>The message a scope's owner or a System Admin is refused with; <c>null</c> for <c>None</c>.</summary>
    public static string? OwnerMessage(LimitRefusal refusal) => refusal switch
    {
        LimitRefusal.NotActive => CustomerAccountMessages.AccountNotActive,
        LimitRefusal.PaymentOverdue => CustomerAccountMessages.PaymentOverdue,
        LimitRefusal.Suspended => CustomerAccountMessages.AccountSuspended,
        LimitRefusal.UserLimitReached => CustomerAccountMessages.UserLimitReached,
        LimitRefusal.ScopeLimitReached => CustomerAccountMessages.ScopeLimitReached,
        _ => null
    };

    // A PastDue (a lapsed free grant included) or Suspended account is told apart for its owner (FR-BI-17); anonymous
    // callers get one copy for every refusal.
    private static LimitRefusal NotInForce(CustomerAccount? account, DateTime now) =>
        account?.EffectiveStatusAt(now) switch
        {
            CustomerAccountStatuses.PastDue => LimitRefusal.PaymentOverdue,
            CustomerAccountStatuses.Suspended => LimitRefusal.Suspended,
            _ => LimitRefusal.NotActive
        };

    private Task<CustomerAccount?> AccountAsync(long customerAccountId, CancellationToken cancellationToken) =>
        accountReader.Query()
            .AsNoTracking()
            .Include(x => x.Plan)
            .FirstOrDefaultAsync(x => x.Id == customerAccountId, cancellationToken);

    private Task<int> CountScopesAsync(long customerAccountId, CancellationToken cancellationToken) =>
        scopeReader.Query().CountAsync(x => x.CustomerAccountId == customerAccountId && !x.IsDeleted, cancellationToken);

    // Live Users with a membership in one of the account's live billed scopes, and the live Google users in them
    // (FR-BI-01). The holder and co-owners are ScopeAdmins with no membership, so they never count.
    private async Task<int> CountUsersAsync(long customerAccountId, CancellationToken cancellationToken)
    {
        var persons = await personReader.Query()
            .Where(Person.Active)
            .CountAsync(x => x.RoleId == (long)Roles.User && x.ScopeMembership != null &&
                             x.ScopeMembership.Scope.CustomerAccountId == customerAccountId &&
                             !x.ScopeMembership.Scope.IsDeleted, cancellationToken);

        var googleUsers = await googleUserReader.Query()
            .CountAsync(x => !x.IsDeleted && x.Scope.CustomerAccountId == customerAccountId && !x.Scope.IsDeleted,
                cancellationToken);

        return persons + googleUsers;
    }
}
