using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     An email sent to a customer about their account, recorded once per account, kind and cycle so a repeated run
///     of the billing pass sends it once. It holds no personal data, and goes with its account.
/// </summary>
public class CustomerNotice : Entity<long>
{
    /// <summary>The account it concerned (internal Id).</summary>
    public long CustomerAccountId { get; init; }

    public CustomerNoticeKinds Kind { get; init; }

    /// <summary>
    ///     What the notice belongs to (UTC): the grace's end, the suspension's start, or the period's end, as its kind
    ///     says. A new cycle is a new notice.
    /// </summary>
    public DateTime CycleKey { get; init; }

    /// <summary>When it was sent (UTC).</summary>
    public DateTime SentAt { get; init; }
}
