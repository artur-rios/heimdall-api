namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     Lets one instance of the billing pass at a time act on a customer account across a call to the payment
///     provider (FR-BI-21): the cancel that comes before a suspension.
/// </summary>
/// <remarks>
///     <para>
///         <b>Why not the row lock.</b> The pass cancels first and writes second, and must never hold the account's
///         row lock across the provider's call: the provider's webhook takes that lock, and a payment recovered
///         meanwhile has to be applied, not made to wait on a network call (Review Focus 2). Without a claim, two
///         instances running the pass at once would both read the account still past due and both cancel the
///         subscription, and the second cancel, of a subscription already canceled, would fail and report the run.
///     </para>
///     <para>
///         A claim is not a lock on the account's data: it blocks only another claim. The webhook, a grant and every
///         request go on as before; the pass reads the account again under its row lock before it writes.
///     </para>
/// </remarks>
public interface ICustomerBillingClaims
{
    /// <summary>
    ///     Claims the account for this instance, without waiting. Taken outside any transaction, and held until the
    ///     returned handle is disposed.
    /// </summary>
    /// <returns>The claim, to dispose once the account is done; <c>null</c> when another instance holds it.</returns>
    Task<IAsyncDisposable?> TryClaimAsync(long customerAccountId);
}
