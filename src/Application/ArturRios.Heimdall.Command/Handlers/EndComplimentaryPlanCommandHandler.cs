using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="EndComplimentaryPlanCommand" /> (UC-80): the account's free plan ends now and its grace
///     period starts, on the plan it had. An account with no free plan is refused (ruling 4), so a paid plan is never
///     ended here.
/// </summary>
/// <remarks>
///     As a grant does, the end runs in one transaction under the account's row lock and reads the account again under
///     it, so a grant the billing pass ended while it waited is answered as having none, and the pass's grace stands.
/// </remarks>
public class EndComplimentaryPlanCommandHandler(
    IAsyncRepository<CustomerAccount, long> accounts,
    CustomerAccountViews views,
    BillingOptions billing,
    TimeProvider clock,
    IWriteTransactions transactions,
    IInvariantLocks locks)
    : ICommandHandlerAsync<EndComplimentaryPlanCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        EndComplimentaryPlanCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;

        var accountId = await accounts.Query()
            .Where(x => x.PublicId == command.AccountId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (accountId is null)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        // Leaving this block by any return before the commit rolls back: a refusal writes nothing.
        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(accountId.Value);

            // Read again under the lock.
            var account = await accounts.Query().FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);

            if (account is null)
            {
                return output.WithError(CustomerAccountMessages.AccountNotFound);
            }

            // AF-80c: an account without a holder is never in force; its scopes are moved instead (UC-82).
            if (account.PersonId is null)
            {
                return output.WithError(CustomerAccountMessages.AccountHolderless);
            }

            if (!account.IsComplimentary)
            {
                return output.WithError(CustomerAccountMessages.NoComplimentaryPlan);
            }

            // FR-BI-20: the plan is kept and the account has its grace period to choose another.
            var now = clock.GetUtcNow().UtcDateTime;
            account.EndGrant(now, billing.GracePeriod);
            account.UpdatedAt = now;

            var update = await accounts.UpdateAsync(account, cancellationToken);

            if (!update.Success)
            {
                return output.WithErrors(update.Errors);
            }

            await transaction.CommitAsync();
        }

        // Deleted with its holder between the commit and this read: answered as it would be a moment later.
        if (await views.ByIdAsync(accountId.Value, cancellationToken) is not { } view)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of(view))
            .WithMessage(CustomerAccountMessages.ComplimentaryEnded);
    }
}
