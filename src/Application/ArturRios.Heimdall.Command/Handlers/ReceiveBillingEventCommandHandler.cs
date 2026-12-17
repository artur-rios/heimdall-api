using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Billing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using DomainState = ArturRios.Heimdall.Domain.Enums.SubscriptionStates;
using SubscriptionStates = ArturRios.Billing.SubscriptionStates;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="ReceiveBillingEventCommand" /> (UC-79): the configured payment provider authenticates the
///     request and reads its event; the event is recorded once and, under the account's row lock, applied to the
///     account when it names the account's own subscription (or none yet), is not older than the newest applied, and
///     names a known plan or the account's own subscription. Every authentic event is answered 200, applied or not,
///     so the provider stops resending it.
/// </summary>
/// <remarks>
///     Neither the body, the headers nor any signature is ever logged: only the provider's name, the event's id and
///     type, and the account's public id.
/// </remarks>
public class ReceiveBillingEventCommandHandler(
    BillingOptions billing,
    IBillingProvider billingProvider,
    IBillingEventLedger ledger,
    IAsyncReadOnlyRepository<Scope, long> scopes,
    TimeProvider timeProvider,
    ILogger<ReceiveBillingEventCommandHandler> logger)
    : ICommandHandlerAsync<ReceiveBillingEventCommand, ReceiveBillingEventCommandOutput>
{
    public async Task<DataOutput<ReceiveBillingEventCommandOutput?>> HandleAsync(
        ReceiveBillingEventCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ReceiveBillingEventCommandOutput?>.New;

        // AF-79a: billing off records nothing and asks no provider.
        if (!billing.Enabled)
        {
            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        // AF-79b: the route names a provider other than the configured one.
        if (!string.Equals(command.Provider, billingProvider.Name, StringComparison.OrdinalIgnoreCase))
        {
            return output.WithError(BillingMessages.UnknownProvider);
        }

        var now = timeProvider.GetUtcNow();
        var provider = billingProvider.Name;

        BillingProviderEvent providerEvent;

        switch (billingProvider.ReadWebhook(command.Headers, command.Body, now))
        {
            case WebhookReading.Event reading:
                providerEvent = reading.BillingEvent;
                break;

            case WebhookReading.Unreadable:
                // AF-79d: authentic, but not an event; nothing is recorded.
                logger.LogWarning("A {Provider} webhook request was authentic but its event couldn't be read.", provider);

                return output.WithError(BillingMessages.EventUnreadable);

            default:
                // AF-79c: forged, tampered, stale or unsigned; nothing is recorded.
                logger.LogWarning("A {Provider} webhook request was refused: its signature is invalid.", provider);

                return output.WithError(BillingMessages.InvalidSignature);
        }

        var result = await ledger.RecordAsync(
            provider, providerEvent, (account, ct) => ApplyAsync(account, providerEvent, provider, now.UtcDateTime, ct),
            cancellationToken);

        switch (result.Outcome)
        {
            case LedgerOutcomes.Duplicate:
                logger.LogInformation(
                    "A {Provider} event {EventId} ({EventType}) was already recorded: nothing was done.",
                    provider, providerEvent.EventId, providerEvent.EventType);
                break;

            case LedgerOutcomes.UnknownAccount when providerEvent.Subscription is null:
                // AF-79i: not about a subscription; recorded for the record.
                logger.LogInformation(
                    "A {Provider} event {EventId} ({EventType}) names no subscription: recorded, not applied.",
                    provider, providerEvent.EventId, providerEvent.EventType);
                break;

            case LedgerOutcomes.UnknownAccount when providerEvent.Subscription.PlanCode is null:
                // The customer area is shared across apps, so the provider sends every app's events: a price
                // Heimdall's settings don't have, with no reference of Heimdall's, is another app's (AF-79j).
                logger.LogDebug(
                    "A {Provider} event {EventId} ({EventType}) is about another app's price: recorded without an account.",
                    provider, providerEvent.EventId, providerEvent.EventType);
                break;

            case LedgerOutcomes.UnknownAccount:
                // AF-79j: one of Heimdall's prices, yet no account of Heimdall's.
                logger.LogWarning(
                    "A {Provider} event {EventId} ({EventType}) names no known account: recorded without one.",
                    provider, providerEvent.EventId, providerEvent.EventType);
                break;
        }

        return output
            .WithData(new ReceiveBillingEventCommandOutput
            {
                AccountId = result.AccountId,
                From = result.From,
                To = result.To
            })
            .WithMessage(BillingMessages.EventReceived);
    }

    /// <summary>
    ///     Moves the locked account to the event's subscription, or returns false, changing nothing, for an event the
    ///     account must not take (ruling 9): one with no subscription (AF-79i), a subscription other than the account's
    ///     current one (AF-79g: a customer can't stack a second subscription or move another's), or, for an account
    ///     taking its first subscription, a plan the provider's settings don't know (AF-79h: there is no plan to put it
    ///     on), or, for a suspended account, anything but an activation or the ending of the subscription it holds
    ///     (FR-BI-17), or, for an account whose free grant is in force, a past-due or suspended subscription (ruling AD).
    /// </summary>
    /// <remarks>
    ///     An unknown plan on the account's own subscription is still applied, on the plan and cycle the account
    ///     already has. A price change removes the old price from the settings while its subscribers stay on it; their
    ///     later events must still move the status, the period and the grace, and an ending must still release the
    ///     subscription, or the customer could neither pay again nor be deleted.
    /// </remarks>
    private async Task<bool> ApplyAsync(
        CustomerAccount account, BillingProviderEvent providerEvent, string provider, DateTime now, CancellationToken ct)
    {
        var subscription = providerEvent.Subscription;

        if (subscription is null)
        {
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) names no subscription: recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType);

            return false;
        }

        // Another provider's subscription id is none to this provider: its event is attached in its place.
        var current = account.BillingSubscriptionIdAt(provider);

        if (current is not null && current != subscription.Id)
        {
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) names a subscription other than account {AccountId}'s: recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            return false;
        }

        if (ToDomainState(subscription.State) is not { } state)
        {
            // Incomplete or a state the package doesn't know: nothing Heimdall can act on.
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) has a subscription state Heimdall doesn't act on ({State}): recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType, subscription.State);

            return false;
        }

        long? planId;
        var cycle = subscription.Cycle?.ToDomain();

        if (subscription.PlanCode is not null && Plan.SeededIds.TryGetValue(subscription.PlanCode, out var known))
        {
            planId = known;
        }
        else if (current == subscription.Id)
        {
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) names a price its settings don't have, for account {AccountId}: applied on the account's current plan and cycle.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            planId = account.PlanId;
            cycle = account.BillingCycle;
        }
        else if (state == DomainState.Ended)
        {
            // The AF-79h subscription was canceled (and refunded) at the provider: there is no plan to apply, but the
            // checkout that paid for it is settled, so the customer may check out again (AF-76j).
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) ends a subscription on a plan its settings don't know, for account {AccountId}: its checkout is forgotten.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            account.ForgetCheckout();

            return true;
        }
        else
        {
            logger.LogWarning(
                "A {Provider} event {EventId} ({EventType}) names a plan its settings don't know, for account {AccountId}: recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            return false;
        }

        // FR-BI-17: a suspended account is restored by paying, and otherwise changed only by its own subscription's
        // cancellation; an account whose free grant is in force is not put in lapse by a past-due or suspended
        // subscription (ruling AD). Recorded, not applied, so the account, its ordering time included, stays exactly as
        // it was.
        if (!account.TakesSubscriptionState(state, now))
        {
            if (account.Status != CustomerAccountStatuses.Suspended)
            {
                // The subscription a grant was made over is still billing the customer, on a free plan: the operator
                // cancels it at the provider. The id is named so they can.
                logger.LogWarning(
                    "A {Provider} event {EventId} ({EventType}) says subscription {SubscriptionId} is {State}, and account {AccountId} is on a free plan: recorded, not applied; the operator cancels the subscription at the provider.",
                    provider, providerEvent.EventId, providerEvent.EventType, subscription.Id, state, account.PublicId);

                return false;
            }

            // A suspended account already counting down holds no subscription: a repeated suspension or a late
            // cancellation changes nothing. A past-due subscription on it is unexpected, so it stays a Warning.
            logger.Log(
                state == DomainState.PastDue ? LogLevel.Warning : LogLevel.Information,
                "A {Provider} event {EventId} ({EventType}) is not an active subscription, and account {AccountId} is suspended: recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            return false;
        }

        // A suspended account takes the ending only of the subscription it holds: one for another (an old one, or while
        // another provider's is held) changes nothing, so it is not applied and leaves the ordering time alone.
        if (account.IgnoresEnding(state, subscription.Id))
        {
            logger.LogInformation(
                "A {Provider} event {EventId} ({EventType}) ends a subscription suspended account {AccountId} doesn't hold: recorded, not applied.",
                provider, providerEvent.EventId, providerEvent.EventType, account.PublicId);

            return false;
        }

        var previous = account.ApplySubscription(
            new SubscriptionSnapshot(subscription.Id, subscription.CustomerId, state, planId, cycle,
                subscription.PeriodEndsAt?.UtcDateTime, provider, subscription.CancelsAtPeriodEnd),
            now, billing.GracePeriod, billing.DeletionPeriod);

        // An account billing no scope, live or logically deleted (as in the pass), has nothing to delete: once its
        // subscription is canceled it leaves its plan instead of counting down to a deletion, and may check out
        // again. While the provider only suspends it, it keeps the subscription and its open bill, so a second
        // checkout is refused rather than charged twice, and paying the bill restores it (FR-BI-17).
        if (previous == CustomerAccountStatuses.Suspended && account is { Status: CustomerAccountStatuses.Suspended, DeletionDueAt: not null }
                                                          && !await scopes.Query().AnyAsync(x => x.CustomerAccountId == account.Id, ct))
        {
            account.ReturnToNoPlan();
            account.BillingSubscriptionId = null;
        }

        return true;
    }

    /// <summary>
    ///     The account-facing state of a provider's subscription state; null for one Heimdall doesn't act on. A
    ///     subscription the provider suspended for non-payment reaches the package as <c>Unpaid</c>.
    /// </summary>
    private static DomainState? ToDomainState(SubscriptionStates state) => state switch
    {
        SubscriptionStates.Active or SubscriptionStates.Trialing => DomainState.Active,
        SubscriptionStates.PastDue => DomainState.PastDue,
        SubscriptionStates.Unpaid => DomainState.Suspended,
        SubscriptionStates.Canceled or SubscriptionStates.IncompleteExpired or SubscriptionStates.TrialEnded
            or SubscriptionStates.Paused => DomainState.Ended,
        _ => null
    };
}
