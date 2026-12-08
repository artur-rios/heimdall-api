using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.Shared.Time;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="GrantComplimentaryPlanCommand" /> (UC-80): the account is put on the named plan for free,
///     until the date given or with no end, whatever it had before — unless the provider still bills it (AF-80g).
/// </summary>
/// <remarks>
///     The grant runs in one transaction under the account's row lock, the lock the provider's webhook (UC-79) and the
///     billing pass take, and reads the account again under it: every check, and the write, are made on the account as
///     the last of them committed it, so a grant never writes back what one of them changed while it waited — a
///     subscription the provider ended, or the plan and period a deletion of the scopes cleared.
/// </remarks>
public class GrantComplimentaryPlanCommandHandler(
    IValidator<GrantComplimentaryPlanCommand> validator,
    IAsyncRepository<CustomerAccount, long> accounts,
    CustomerAccountViews views,
    IWriteTransactions transactions,
    IInvariantLocks locks)
    : ICommandHandlerAsync<GrantComplimentaryPlanCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        GrantComplimentaryPlanCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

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

            // AF-80c: nor one whose holder's deletion or erasure froze it — a grant would put it back in force for a
            // person who is gone.
            if (await accounts.Query().Where(x => x.Id == account.Id).AnyAsync(CustomerAccount.Frozen, cancellationToken))
            {
                return output.WithError(CustomerAccountMessages.AccountFrozen);
            }

            // AF-80g: while the provider still bills the account — paid up, or past due and retrying the card — a free
            // plan would leave the customer charged for it. The customer cancels first; the provider's canceled event
            // forgets the subscription (UC-79). Whichever provider gave it: one no longer configured still charges.
            if (account.BillingSubscriptionId is not null)
            {
                return output.WithError(CustomerAccountMessages.HasLiveSubscription);
            }

            account.Status = CustomerAccountStatuses.Active;
            account.PlanId = Plan.SeededIds[command.Plan!];
            account.IsComplimentary = true;
            account.ClearLapse();
            account.ComplimentaryUntil = command.Until is { } until ? UtcInstant.Of(until) : null;
            account.UpdatedAt = DateTime.UtcNow;

            var update = await accounts.UpdateAsync(account, cancellationToken);

            if (!update.Success)
            {
                return output.WithErrors(update.Errors);
            }

            await transaction.CommitAsync();
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of((await views.ByIdAsync(accountId.Value, cancellationToken))!))
            .WithMessage(CustomerAccountMessages.ComplimentaryGranted);
    }
}
