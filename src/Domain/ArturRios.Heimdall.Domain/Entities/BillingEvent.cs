using ArturRios.Data.Relational.Core.Entities;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A payment provider's event, recorded once (unique by provider and the provider's event id) so a redelivery
///     is recognised, whether or not it changed an account. Kept for 365 days.
/// </summary>
public class BillingEvent : Entity<long>
{
    /// <summary>The provider's name, as it is in the webhook's route.</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>The provider's id for the event.</summary>
    public string ProviderEventId { get; init; } = string.Empty;

    public string EventType { get; init; } = string.Empty;

    /// <summary>When the provider says it happened (UTC).</summary>
    public DateTime OccurredAt { get; init; }

    /// <summary>When it reached us (UTC).</summary>
    public DateTime ReceivedAt { get; init; }

    /// <summary>The account it concerned (internal Id); <c>null</c> when unknown, or once the account is gone.</summary>
    public long? CustomerAccountId { get; set; }

    /// <summary>Whether it changed the account.</summary>
    public bool Applied { get; set; }
}
