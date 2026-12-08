using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     What a customer notice says, apart from its wording (<see cref="CustomerNoticeText" />).
/// </summary>
/// <param name="Kind">Which notice it is.</param>
/// <param name="HolderName">The account holder's name, for the greeting.</param>
/// <param name="Cause">Why the grace started; <c>null</c> is read as <see cref="LapseCauses.PaymentFailed" />.</param>
/// <param name="Date">The grace's end, the deletion's due date or the suspension's date, as the kind needs.</param>
/// <param name="Users">The users in the account's scopes (<see cref="CustomerNoticeKinds.PlanFull" />).</param>
/// <param name="MaxUsers">The plan's user limit (<see cref="CustomerNoticeKinds.PlanFull" />).</param>
/// <param name="SentAt">
///     When the notice is sent (UTC): the days a grace or deletion notice says are left are counted from it to
///     <paramref name="Date" />.
/// </param>
public sealed record CustomerNoticeContent(
    CustomerNoticeKinds Kind,
    string HolderName,
    LapseCauses? Cause = null,
    DateTime? Date = null,
    int? Users = null,
    int? MaxUsers = null,
    DateTime? SentAt = null);

/// <summary>
///     Sends a customer one of the notices about their account (stage 2c).
/// </summary>
/// <remarks>
///     Reports whether the message was accepted, rather than swallowing a failure as most senders do, as
///     <see cref="IRestrictionLiftNotifier" /> does. The billing pass records the notice first, and sends it only when
///     that record is its own, so two instances never send one twice; a send that is not accepted is counted and
///     logged, never retried: the notice stays recorded and is not sent again.
/// </remarks>
public interface ICustomerNoticeSender
{
    /// <summary>Sends the notice to <paramref name="email" />; <c>false</c> when it was not accepted.</summary>
    Task<bool> SendAsync(string email, CustomerNoticeContent content);
}
