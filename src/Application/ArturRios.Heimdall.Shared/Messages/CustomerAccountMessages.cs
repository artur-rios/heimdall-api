namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>Customer accounts' messages (FR-BI).</summary>
public static class CustomerAccountMessages
{
    // To a scope's owner or a System Admin when a limit refuses (FR-BI-05, FR-BI-06).
    public const string AccountNotActive = "Your account has no active plan.";
    public const string UserLimitReached = "Your plan's user limit is reached.";
    public const string ScopeLimitReached = "Your plan's scope limit is reached.";

    // UC-22 AF-22d (FR-BI-08).
    public const string PayerCannotBeRemoved = "The account paying for this scope can't be removed.";

    // UC-03 AF-03c, UC-04 AF-04c: a Scope Admin changing a billed scope their account does not pay for.
    public const string NotAccountHolder = "Only the holder of the account paying for this scope can change it.";

    // UC-01 AF-01e (ruling 2).
    public const string OwnersNotAllowedForCustomer =
        "A customer's new scope is owned by the customer; invite co-owners afterwards.";
}
