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
public sealed record CustomerNoticeContent(
    CustomerNoticeKinds Kind,
    string HolderName,
    LapseCauses? Cause = null,
    DateTime? Date = null,
    int? Users = null,
    int? MaxUsers = null);

/// <summary>
///     Sends a customer one of the notices about their account (stage 2c).
/// </summary>
/// <remarks>
///     Reports whether the message was accepted, rather than swallowing a failure as most senders do, as
///     <see cref="IRestrictionLiftNotifier" /> does: the caller records the notice only for a send that went out.
/// </remarks>
public interface ICustomerNoticeSender
{
    /// <summary>Sends the notice to <paramref name="email" />; <c>false</c> when it was not accepted.</summary>
    Task<bool> SendAsync(string email, CustomerNoticeContent content);
}
