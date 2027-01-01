using System.Linq.Expressions;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>An <see cref="ICustomerScopeCascade" /> with nothing to cascade: no billed scope, no account.</summary>
public sealed class NoCustomerScopeCascade : ICustomerScopeCascade
{
    public static NoCustomerScopeCascade Instance { get; } = new();

    public Task<bool> SubscriptionBlocksAsync(long personId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> SubscriptionBlocksUnderLockAsync(
        long personId, bool permanent, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Expression<Func<Person, bool>> SubscriptionHolders { get; } = _ => false;

    public Task<CustomerCascadeResult> SuspendAsync(long personId, DateTime now) =>
        Task.FromResult(CustomerCascadeResult.Done);

    public Task LockInvitationsAsync(long personId, bool deletingThePerson) => Task.CompletedTask;

    public Task<CustomerCascadeResult> FinishAsync(long personId, DateTime now) =>
        Task.FromResult(CustomerCascadeResult.Done);

    public Task<CustomerCascadeResult> DeleteIfOrphanedAsync(long? customerAccountId) =>
        Task.FromResult(CustomerCascadeResult.Done);

    public Task<ScopePurgeTotals> PurgeBilledScopesAsync(long customerAccountId) =>
        Task.FromResult(new ScopePurgeTotals(0, 0, 0, 0, []));
}
