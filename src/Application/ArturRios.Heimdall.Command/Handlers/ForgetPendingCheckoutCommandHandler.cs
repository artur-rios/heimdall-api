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
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="ForgetPendingCheckoutCommand" /> (UC-84): a System Admin forgets an account's pending
///     checkout, so its holder can check out again. It is the way out of a paid checkout whose subscription never
///     reached the account (UC-79 AF-79j, AF-79h), which UC-76 refuses for good (AF-76j); the operator refunds and
///     cancels that subscription at the provider first.
/// </summary>
/// <remarks>
///     The provider is asked first, and only a checkout nothing more can be paid through is forgotten: paid, failed,
///     expired or canceled. An open one, or one whose payment is processing, is kept: forgetting it would let the
///     customer pay it and a new checkout too, since the next checkout would no longer cancel it (AF-76j). A state the
///     provider doesn't give is never guessed. The write is one conditional update of the checkout's columns alone,
///     which takes only while the checkout is still the one asked about and no subscription has been applied
///     (<see cref="IAtomicWrites.TryForgetCheckoutAsync" />), so an event or a checkout landing meanwhile is never
///     undone. No provider call runs inside a transaction.
/// </remarks>
public class ForgetPendingCheckoutCommandHandler(
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    CustomerAccountViews views,
    IAtomicWrites atomicWrites,
    BillingOptions billing,
    IBillingProvider provider,
    TimeProvider clock,
    ILogger<ForgetPendingCheckoutCommandHandler> logger)
    : ICommandHandlerAsync<ForgetPendingCheckoutCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        ForgetPendingCheckoutCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;

        var account = await accountReader.Query().AsNoTracking()
            .FirstOrDefaultAsync(x => x.PublicId == command.AccountId, cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        // AF-84b: with billing off no provider can say where the checkout stands, and no checkout can start anyway.
        if (billing.ConfiguredProviderName(provider) is not { } configured)
        {
            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        // AF-84c: the subscription event forgets the checkout it settles, so a subscribed account has none to forget.
        if (account.BillingSubscriptionIdAt(configured) is not null)
        {
            return output.WithError(CustomerAccountMessages.SubscribedNoPendingCheckout);
        }

        // AF-84d: another provider's checkout is none to the configured one, as UC-76 reads it.
        if (account.PendingCheckoutIdAt(configured) is not { } checkoutId)
        {
            return output.WithError(CustomerAccountMessages.NoPendingCheckout);
        }

        if (await RefusalAsync(checkoutId, cancellationToken) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // AF-84g: the checkout's subscription was applied, or another checkout recorded, while the provider was asked.
        if (!await atomicWrites.TryForgetCheckoutAsync(account, configured, checkoutId, clock.GetUtcNow().UtcDateTime))
        {
            return output.WithError(CustomerAccountMessages.AccountChangedMeanwhile);
        }

        // The operator's record of which checkout went, to find it at the provider; the audit trail names it too.
        logger.LogInformation(
            "The pending checkout {CheckoutId} of account {AccountId} was forgotten by a System Admin.",
            checkoutId, account.PublicId);

        // Deleted with its holder between the write and this read: answered as it would be a moment later.
        if (await views.ByIdAsync(account.Id, cancellationToken) is not { } view)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of(view, checkoutId))
            .WithMessage(CustomerAccountMessages.PendingCheckoutForgotten);
    }

    /// <summary>
    ///     <c>null</c> when nothing more can be paid through the checkout, else why it is kept: still open, its payment
    ///     processing, or a state the provider didn't give.
    /// </summary>
    private async Task<string?> RefusalAsync(string checkoutId, CancellationToken ct)
    {
        var state = await provider.GetCheckoutStateAsync(checkoutId, ct);

        if (state.Outcome != BillingOutcomes.Ok)
        {
            if (state.Outcome == BillingOutcomes.Rejected)
            {
                logger.LogWarning(
                    "The payment provider refused to read the checkout {CheckoutId} a System Admin asked to forget: {ErrorCode}.",
                    checkoutId, state.ErrorCode);
            }

            return CustomerAccountMessages.BillingUnavailable;
        }

        return state.Value!.State switch
        {
            CheckoutStates.Open => CustomerAccountMessages.CheckoutStillOpen,
            CheckoutStates.Processing => CustomerAccountMessages.CheckoutPaymentProcessing,
            _ => null
        };
    }
}
