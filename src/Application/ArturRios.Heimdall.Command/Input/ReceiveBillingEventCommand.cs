using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-79: a payment provider's webhook request, as it arrived. The controller fills it from the route, the
///     request's headers and its raw body; nothing is bound from JSON, because the provider signs the exact bytes.
///     Only the provider reads <see cref="Headers" /> and <see cref="Body" />, and neither is ever logged.
/// </summary>
public class ReceiveBillingEventCommand : BaseCommand
{
    /// <summary>The route's <c>{provider}</c> segment.</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>The request's headers, keyed case-insensitively; a header sent more than once is joined with ",".</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The request's body, exactly as sent, read as UTF-8.</summary>
    public string Body { get; init; } = string.Empty;
}
