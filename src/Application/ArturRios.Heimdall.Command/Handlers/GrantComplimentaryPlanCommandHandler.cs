using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.Shared.Time;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="GrantComplimentaryPlanCommand" /> (UC-80): the account is put on the named plan for free,
///     until the date given or with no end, whatever it had before — unless the configured provider still bills it
///     (AF-80g).
/// </summary>
/// <remarks>
///     The grant runs in one transaction under the account's row lock, the lock the provider's webhook (UC-79) and the
///     billing pass take, and reads the account again under it: every check, and the write, are made on the account as
///     the last of them committed it, so a grant never writes back what one of them changed while it waited — a
///     subscription the provider ended, or the plan and period a deletion of the scopes cleared.
///     <para>
///         Only a subscription at the configured provider refuses the grant (ruling AC): it is the only one the
///         customer can cancel at Billing. One another provider holds — a retired provider, or any while billing is
///         off — can't be canceled through Heimdall, so it would block the grant for good; the grant goes ahead, keeps
///         its id, the operator's only record of it, and logs a Warning so the operator cancels it at that provider.
///     </para>
/// </remarks>
public class GrantComplimentaryPlanCommandHandler(
    IValidator<GrantComplimentaryPlanCommand> validator,
    IAsyncRepository<CustomerAccount, long> accounts,
    CustomerAccountViews views,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    BillingOptions billing,
    IBillingProvider billingProvider,
    ILogger<GrantComplimentaryPlanCommandHandler> logger)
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

        // A subscription another provider holds, kept through the grant, for the Warning after the commit.
        string? elsewhere;
        string? elsewhereProvider;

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

            // AF-80g: while the configured provider still bills the account — paid up, or past due and retrying the
            // card — a free plan would leave the customer charged for it. The customer cancels first, at Billing; the
            // provider's canceled event forgets the subscription (UC-79).
            if (billing.ConfiguredProviderName(billingProvider) is { } configured &&
                account.BillingSubscriptionIdAt(configured) is not null)
            {
                return output.WithError(CustomerAccountMessages.HasLiveSubscription);
            }

            // Ruling AC: held at another provider, or billing is off, so no cancel can reach it from here.
            elsewhere = account.BillingSubscriptionId;
            elsewhereProvider = account.BillingProvider;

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

        if (elsewhere is not null)
        {
            // The grant keeps the id: this line and the account are the operator's only record of what to cancel, and
            // where. The provider adapter's own request logs keep it out; the operator lines name it, as the pass's do.
            logger.LogWarning(
                "Account {AccountId} was granted a free plan while its subscription {SubscriptionId} is held at {Provider}, which Heimdall can't reach (billing is off, or that provider isn't configured): it is not canceled here, and the operator cancels it there.",
                command.AccountId, elsewhere, elsewhereProvider);
        }

        // Deleted with its holder between the commit and this read: answered as it would be a moment later.
        if (await views.ByIdAsync(accountId.Value, cancellationToken) is not { } view)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of(view))
            .WithMessage(CustomerAccountMessages.ComplimentaryGranted);
    }
}
