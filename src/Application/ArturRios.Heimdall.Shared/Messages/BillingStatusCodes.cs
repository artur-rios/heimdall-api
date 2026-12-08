namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>Billing's status code that Shared has no constant for.</summary>
public static class BillingStatusCodes
{
    /// <summary>402: the account behind the request is suspended for want of payment.</summary>
    public const int PaymentRequired = 402;
}
