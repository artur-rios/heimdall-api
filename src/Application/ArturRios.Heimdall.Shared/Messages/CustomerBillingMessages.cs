namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     The customer billing pass's messages (FR-BI-20). The pass is dispatched by the scheduler, never by a caller,
///     so these reach the log, not a response.
/// </summary>
public static class CustomerBillingMessages
{
    /// <summary>The pass ran. Reported whether or not it changed anything.</summary>
    public const string PassRan = "The customer billing pass ran.";

    /// <summary>
    ///     FR-BI-21: a subscription couldn't be canceled at the provider, or billing is off, so its account stays past
    ///     due; the next run tries again.
    /// </summary>
    public const string CancelFailed = "A subscription couldn't be canceled, so its account stays past due.";

    /// <summary>
    ///     Ruling G: the account was restored while its subscription was being canceled, and the provider canceled it;
    ///     the operator must act. The detail, with the account and the subscription, is in the log.
    /// </summary>
    public const string CanceledButRestored = "A subscription was canceled while its account was restored.";

    /// <summary>A step failed for an account, or as a whole; the detail is in the log, and the next run retries it.</summary>
    public const string StepFailed = "A customer billing step failed and is retried on the next run.";
}
