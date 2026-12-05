using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="StartCheckoutCommand" /> (UC-76): asks the payment provider for a checkout of the plan and
///     cycle, for the caller's own account, and answers its address. The account is read, never written: it moves
///     only when the provider's event arrives (UC-79).
/// </summary>
public class StartCheckoutCommandHandler(
    IValidator<StartCheckoutCommand> validator,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    BillingOptions billing,
    IBillingProvider provider,
    ILogger<StartCheckoutCommandHandler> logger)
    : ICommandHandlerAsync<StartCheckoutCommand, CheckoutCommandOutput>
{
    public async Task<DataOutput<CheckoutCommandOutput?>> HandleAsync(
        StartCheckoutCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CheckoutCommandOutput?>.New;
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-76f: billing off is answered before anything is read or asked.
        if (!billing.Enabled)
        {
            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        var account = await accountReader.Query().AsNoTracking()
            .Where(x => x.Person != null && x.Person.PublicId == command.ActingPersonId)
            .Select(x => new { x.PublicId, x.BillingCustomerId, x.BillingSubscriptionId, x.IsComplimentary, x.ComplimentaryUntil })
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.NoCustomerAccount);
        }

        // AF-76d: a second subscription is never started, whatever the first one's status.
        if (account.BillingSubscriptionId is not null)
        {
            return output.WithError(CustomerAccountMessages.SubscriptionExists);
        }

        // AF-76e: a free plan with no end has nothing to pay for.
        if (account is { IsComplimentary: true, ComplimentaryUntil: null })
        {
            return output.WithError(CustomerAccountMessages.NothingToPay);
        }

        // The plan code is lowercase for the provider, whose lookup is exact; the price is its configuration's.
        var request = new CheckoutRequest(
            command.Plan!.Trim().ToLowerInvariant(), StartCheckoutCommand.ParseCycle(command.Cycle)!.Value,
            account.PublicId, account.BillingCustomerId);
        var result = await provider.CreateCheckoutAsync(request, cancellationToken);

        if (result.Outcome != BillingOutcomes.Ok || result.Value is null)
        {
            // A rejection is a configuration problem, not the customer's input. Only the provider's error code is
            // logged: never the address's query or the provider's body.
            if (result.Outcome == BillingOutcomes.Rejected)
            {
                logger.LogError(
                    "The payment provider rejected a checkout for plan {Plan} ({Cycle}): {ErrorCode}.",
                    request.PlanCode, request.Cycle, result.ErrorCode);
            }

            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        return output.WithData(new CheckoutCommandOutput { Id = account.PublicId, CheckoutUrl = result.Value.AbsoluteUri });
    }
}
