namespace ArturRios.Heimdall.Shared.Billing;

/// <summary>A checkout the provider opened: its id, which a later checkout asks about, and the address to send the customer to.</summary>
public sealed record CheckoutSession(string Id, Uri Url);
