using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>How often a subscription is billed: on the wire <c>monthly</c> or <c>yearly</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BillingCycles>))]
public enum BillingCycles
{
    /// <summary>Billed every month.</summary>
    Monthly = 0,

    /// <summary>Billed every year.</summary>
    Yearly = 1
}
