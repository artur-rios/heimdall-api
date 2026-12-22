using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;

namespace ArturRios.Heimdall.Command.Billing;

/// <summary>What became of a provider's event in <see cref="IBillingEventLedger" />.</summary>
public enum LedgerOutcomes
{
    /// <summary>The provider's event id was already recorded: nothing was done (AF-79e).</summary>
    Duplicate,

    /// <summary>Recorded with no account: none matched (AF-79i, AF-79j).</summary>
    UnknownAccount,

    /// <summary>Recorded against its account and not applied: older, foreign, or refused by the caller.</summary>
    NotApplied,

    /// <summary>Recorded and applied to its account.</summary>
    Applied
}

/// <summary>
///     The outcome of recording one event: the account it concerned (public id), and its status before and after.
///     <see cref="From" /> and <see cref="To" /> are set only when the event was <see cref="LedgerOutcomes.Applied" />.
/// </summary>
public sealed record LedgerResult(
    LedgerOutcomes Outcome,
    Guid? AccountId,
    CustomerAccountStatuses? From,
    CustomerAccountStatuses? To);

/// <summary>
///     Records a payment provider's event once and applies it to its customer account under a lock on the account's
///     row (UC-79, FR-BI-17), so events for one account are applied one at a time and each reads what the one before
///     it wrote.
/// </summary>
public interface IBillingEventLedger
{
    /// <summary>
    ///     In one transaction: resolves the account (by the subscription's <c>AccountId</c>, else by the subscription
    ///     id) and locks its row; records the event, answering <see cref="LedgerOutcomes.Duplicate" /> if its id was
    ///     already recorded; answers <see cref="LedgerOutcomes.UnknownAccount" /> when no account matched; answers
    ///     <see cref="LedgerOutcomes.NotApplied" /> for an event older than the newest applied one, one whose
    ///     subscription another account holds, or one <paramref name="apply" /> refuses (returns false); and otherwise
    ///     marks the event applied, stores its time as the account's newest applied event, and saves.
    /// </summary>
    /// <param name="provider">The provider's name, as the event is recorded under.</param>
    /// <param name="providerEvent">The event the provider read.</param>
    /// <param name="apply">
    ///     Moves the locked account to the event, or returns false, without changing it, to leave it as it is.
    /// </param>
    /// <param name="ct">Cancels the work.</param>
    Task<LedgerResult> RecordAsync(
        string provider, BillingProviderEvent providerEvent, Func<CustomerAccount, CancellationToken, Task<bool>> apply,
        CancellationToken ct);
}
