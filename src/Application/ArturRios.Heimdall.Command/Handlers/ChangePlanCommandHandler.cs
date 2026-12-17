using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="ChangePlanCommand" /> (UC-77): asks the payment provider to move the caller's own
///     subscription to the plan and cycle. The account is read, never written: it takes the new plan only when the
///     provider's event arrives (UC-79). The account's usage against the new plan's limits is not checked.
/// </summary>
public class ChangePlanCommandHandler(
    IValidator<ChangePlanCommand> validator,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    CustomerAccountViews views,
    BillingOptions billing,
    IBillingProvider provider,
    ILogger<ChangePlanCommandHandler> logger)
    : ICommandHandlerAsync<ChangePlanCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        ChangePlanCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-77g: billing off is answered before anything is read or asked.
        if (!billing.Enabled)
        {
            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        var account = await accountReader.Query().AsNoTracking()
            .Where(x => x.Person != null && x.Person.PublicId == command.ActingPersonId)
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.NoCustomerAccount);
        }

        // AF-77d: UC-76 serves an account with nothing to change. A subscription another provider gave is none here:
        // the configured provider can't change it.
        if (account.BillingSubscriptionIdAt(provider.Name) is not { } subscriptionId)
        {
            return output.WithError(CustomerAccountMessages.NoSubscription);
        }

        // AF-77j: the provider suspended it for an unpaid bill and keeps the subscription. A dearer plan would be charged
        // while the account stays suspended: the bill is paid first, which restores it.
        if (account.Status == CustomerAccountStatuses.Suspended)
        {
            return output.WithError(CustomerAccountMessages.PayTheOpenBillFirst);
        }

        // The plan code is lowercase for the provider, whose lookup is exact; the price is its configuration's.
        var planCode = BillingChoice.NormalisePlan(command.Plan)!;
        var cycle = BillingChoice.ParseCycle(command.Cycle)!.Value;

        // AF-77e: the account's own plan and cycle still go to the provider, whose rule is that the current terms
        // again drop a change scheduled for the renewal: it is how a customer takes back a smaller plan they chose.
        var keeping = Plan.SeededIds[planCode] == account.PlanId && cycle == account.BillingCycle;

        var result = await provider.ChangePlanAsync(
            subscriptionId, planCode, cycle.ToBilling(), BillingIdempotencyKeys.New(), cancellationToken);

        if (result.Outcome != BillingOutcomes.Ok)
        {
            if (result.Outcome == BillingOutcomes.Rejected)
            {
                // AF-77f. Only the provider's error code is logged: never its body.
                logger.LogWarning(
                    "The payment provider refused a change to plan {Plan} ({Cycle}): {ErrorCode}.",
                    planCode, cycle, result.ErrorCode);

                return output.WithError(CustomerAccountMessages.PlanChangeRefused);
            }

            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        var view = await views.ByHolderAsync(command.ActingPersonId, cancellationToken);

        return output.WithData(CustomerAccountCommandOutputs.Of(view!))
            .WithMessage(keeping ? CustomerAccountMessages.PlanChangeKept : CustomerAccountMessages.PlanChangeRequested);
    }
}
