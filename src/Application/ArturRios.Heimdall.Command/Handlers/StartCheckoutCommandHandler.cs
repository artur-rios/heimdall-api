using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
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
///     cycle, for the caller's own account, and answers its address. The account moves only when the provider's event
///     arrives (UC-79); what is written here is the checkout's id, so the next checkout can ask where this one stands
///     (AF-76j): a paid one refuses a second payment, and an open one is canceled so it can no longer be paid.
/// </summary>
public class StartCheckoutCommandHandler(
    IValidator<StartCheckoutCommand> validator,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    IAtomicWrites atomicWrites,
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

        // Ids another provider gave mean nothing to this one: they are read as absent.
        var account = await accountReader.Query().AsNoTracking()
            .Include(x => x.Person)
            .Where(x => x.Person != null && x.Person.PublicId == command.ActingPersonId)
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.NoCustomerAccount);
        }

        // AF-76d: a second subscription is never started, whatever the first one's status.
        if (account.BillingSubscriptionIdAt(provider.Name) is not null)
        {
            return output.WithError(CustomerAccountMessages.SubscriptionExists);
        }

        // AF-76e: a free plan with no end has nothing to pay for.
        if (account is { IsComplimentary: true, ComplimentaryUntil: null })
        {
            return output.WithError(CustomerAccountMessages.NothingToPay);
        }

        // AF-76l: the provider may join a customer it already knows by the holder's email, and an email changed
        // since it was verified is unverified again (AF-08b): only a proven address starts a checkout.
        if (!account.Person!.EmailVerified)
        {
            return output.WithError(CustomerAccountMessages.EmailNotVerified);
        }

        // AF-76j: the previous checkout decides whether this one may start. Another provider's id is none of this one's.
        if (account.PendingCheckoutIdAt(provider.Name) is { } previous
            && await SettlePreviousAsync(previous, cancellationToken) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // The plan code is lowercase for the provider, whose lookup is exact; the price is its configuration's. The
        // account's public id is the reference the provider proves and gives back on every event (FR-BI-17). A known
        // customer is named by its id; a first checkout sends the holder's email instead, to create it (FR-BI-14).
        var customerId = account.BillingCustomerIdAt(provider.Name);
        var request = CheckoutRequest.ForSubscription(
            BillingChoice.NormalisePlan(command.Plan)!, BillingChoice.ParseCycle(command.Cycle)!.Value.ToBilling(),
            account.PublicId.ToString(), CheckoutStyles.Hosted,
            customerId: customerId, customerEmail: customerId is null ? account.Person!.Email : null);
        var result = await provider.CreateCheckoutAsync(request, BillingIdempotencyKeys.New(), cancellationToken);

        if (result.Outcome != BillingOutcomes.Ok || result.Value?.Url is null)
        {
            // A rejection is a configuration problem, not the customer's input. Only the provider's error code is
            // logged: never the address's query or the provider's body.
            if (result.Outcome == BillingOutcomes.Rejected)
            {
                logger.LogError(
                    "The payment provider rejected a checkout for plan {Plan} ({Cycle}): {ErrorCode}.",
                    request.Code, request.Cycle, result.ErrorCode);
            }

            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        // AF-76k: only the pending checkout's columns, and only while the account is as read above. A subscription
        // applied meanwhile is never written over, and of two checkouts started together only one is kept.
        if (!await atomicWrites.TryRecordCheckoutAsync(account, provider.Name, result.Value.Id, DateTime.UtcNow))
        {
            var cancel = await provider.CancelCheckoutAsync(result.Value.Id, BillingIdempotencyKeys.New(), cancellationToken);

            if (cancel.Outcome != BillingOutcomes.Ok)
            {
                // Its address was never given out, so nobody can reach it to pay it.
                logger.LogWarning(
                    "A checkout created while account {AccountId} changed could not be canceled: {Outcome} {ErrorCode}.",
                    account.PublicId, cancel.Outcome, cancel.ErrorCode);
            }

            return output.WithError(CustomerAccountMessages.CheckoutInterrupted);
        }

        return output.WithData(new CheckoutCommandOutput { Id = account.PublicId, CheckoutUrl = result.Value.Url.AbsoluteUri });
    }

    /// <summary>
    ///     Asks where the previous checkout stands and settles it: <c>null</c> when a new one may start (it failed,
    ///     expired or was canceled, or was open and is now canceled or expired), else the refusal: paid or being
    ///     processed is a payment being confirmed. A provider that cannot answer, or a checkout it can't cancel while
    ///     its payment is under way, refuses, rather than risk a second payment.
    /// </summary>
    private async Task<string?> SettlePreviousAsync(string checkoutId, CancellationToken ct)
    {
        var state = await provider.GetCheckoutStateAsync(checkoutId, ct);

        if (state.Outcome != BillingOutcomes.Ok)
        {
            LogRejection(state.Outcome, "read the previous checkout", state.ErrorCode);

            return CustomerAccountMessages.BillingUnavailable;
        }

        switch (state.Value!.State)
        {
            // Processing counts as paid: its payment may still land (AF-76j).
            case CheckoutStates.Paid or CheckoutStates.Processing:
                return CustomerAccountMessages.PaymentBeingConfirmed;

            case CheckoutStates.Open:
                var cancel = await provider.CancelCheckoutAsync(checkoutId, BillingIdempotencyKeys.New(), ct);

                if (cancel.Outcome != BillingOutcomes.Ok)
                {
                    LogRejection(cancel.Outcome, "cancel the previous checkout", cancel.ErrorCode);

                    return CustomerAccountMessages.BillingUnavailable;
                }

                switch (cancel.Value!.State)
                {
                    case CheckoutCancellationStates.AlreadyPaid:
                        return CustomerAccountMessages.PaymentBeingConfirmed;

                    case CheckoutCancellationStates.NotCancelable:
                        // Its payment is under way and the provider can't stop it now; it ends either way soon.
                        logger.LogWarning(
                            "The previous checkout {CheckoutId} could not be canceled while its payment is under way.",
                            checkoutId);

                        return CustomerAccountMessages.BillingUnavailable;

                    default:
                        return null;
                }

            // Failed, expired or canceled: nothing can be paid through it any more.
            default:
                return null;
        }
    }


    private void LogRejection(BillingOutcomes outcome, string action, string? errorCode)
    {
        if (outcome == BillingOutcomes.Rejected)
        {
            logger.LogWarning("The payment provider refused to {Action}: {ErrorCode}.", action, errorCode);
        }
    }
}
