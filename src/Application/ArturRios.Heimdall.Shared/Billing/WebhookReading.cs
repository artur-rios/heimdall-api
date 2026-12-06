namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>What a provider made of a webhook request.</summary>
public abstract record WebhookReading
{
    private WebhookReading()
    {
    }

    /// <summary>The request is not authentic: a wrong signature, a stale timestamp, or none.</summary>
    public sealed record Invalid : WebhookReading;

    /// <summary>The request is authentic but its payload could not be read.</summary>
    public sealed record Unreadable : WebhookReading;

    /// <summary>The request is authentic and readable.</summary>
    public sealed record Event(BillingProviderEvent Value) : WebhookReading;
}
