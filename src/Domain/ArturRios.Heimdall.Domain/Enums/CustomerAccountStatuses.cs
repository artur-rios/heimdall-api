using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     A customer account's status (FR-BI-02), stored as its number and read by the API as its name. Stage 2a sets
///     only <see cref="NoPlan" /> and <see cref="Active" />; billing sets the other two.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CustomerAccountStatuses>))]
public enum CustomerAccountStatuses
{
    /// <summary>No plan: new users and scopes are refused.</summary>
    NoPlan = 0,

    /// <summary>On a plan, paid or granted for free.</summary>
    Active = 1,

    /// <summary>A payment failed and the grace period runs (billing).</summary>
    PastDue = 2,

    /// <summary>The grace period ended unpaid (billing).</summary>
    Suspended = 3
}
