using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     Why a customer account's grace period started (stage 2c), stored as its number and read by the API as its
///     name. It picks the wording of the notices and is kept until the lapse is cleared.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LapseCauses>))]
public enum LapseCauses
{
    /// <summary>The provider could not collect a payment.</summary>
    PaymentFailed = 0,

    /// <summary>The subscription ended, canceled by the customer or the provider.</summary>
    SubscriptionEnded = 1,

    /// <summary>A free grant ended.</summary>
    GrantEnded = 2
}
