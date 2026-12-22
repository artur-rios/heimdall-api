namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>The idempotency keys the billing provider requires on every call that creates or changes something.</summary>
internal static class BillingIdempotencyKeys
{
    /// <summary>A new key: one per call, so a retry of that call is applied once and two calls never collide.</summary>
    public static string New() => Guid.NewGuid().ToString("N");
}
