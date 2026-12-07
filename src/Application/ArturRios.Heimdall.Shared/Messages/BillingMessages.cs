namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     The payment provider's webhook's messages (UC-79, FR-BI-17). Neutral: they name no provider, whichever one
///     the route's <c>{provider}</c> segment is.
/// </summary>
public static class BillingMessages
{
    // AF-79b: the route names a provider other than the configured one.
    public const string UnknownProvider = "Unknown payment provider.";

    // AF-79c: the provider refused the request's signature; nothing is recorded.
    public const string InvalidSignature = "The event's signature is invalid.";

    // AF-79d: the signature holds but the body is not an event; nothing is recorded.
    public const string EventUnreadable = "The event couldn't be read.";

    // UC-79 and AF-79e to AF-79j: every authentic event, applied or not.
    public const string EventReceived = "Event received.";
}
