namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>Customer accounts' messages (FR-BI).</summary>
public static class CustomerAccountMessages
{
    // To a scope's owner or a System Admin when a limit refuses (FR-BI-05, FR-BI-06).
    public const string AccountNotActive = "Your account has no active plan.";
    public const string UserLimitReached = "Your plan's user limit is reached.";
    public const string ScopeLimitReached = "Your plan's scope limit is reached.";
    public const string PaymentOverdue = "Your account's payment is overdue.";

    // A suspended account (FR-BI-20, FR-BI-21): to its owners and System Admins, and to end users and apps, who are
    // told nothing of billing.
    public const string AccountSuspended = "This account is suspended.";
    public const string AppUnavailable = "This app isn't available right now.";

    // UC-09, UC-10, UC-42 (FR-BI-18): a live subscription keeps its holder from being deleted.
    public const string SubscriptionBlocksDeletion = "The customer account's subscription must be canceled first.";

    // UC-22 AF-22d (FR-BI-08).
    public const string PayerCannotBeRemoved = "The account paying for this scope can't be removed.";

    // UC-03 AF-03c, UC-04 AF-04c: a Scope Admin changing a billed scope their account does not pay for.
    public const string NotAccountHolder = "Only the holder of the account paying for this scope can change it.";

    // UC-82: moving a frozen scope to another account.
    public const string ScopeMoved = "The scope is now billed to the chosen account.";
    public const string AccountRequired = "Choose the account to move the scope to.";
    public const string ScopeNotBilled = "This scope isn't billed to a customer account.";
    public const string AccountNotFound = "Customer account not found.";
    public const string HolderNotAnOwner = "The account's holder must own this scope.";
    public const string ScopeNotFrozen = "This scope's account still has its holder.";

    // UC-75: the customer's own account.
    public const string NoCustomerAccount = "You don't have a customer account.";

    // UC-80: a System Admin opens accounts and grants or ends free plans; UC-81: the list.
    public const string AccountOpened = "The customer account was opened.";
    public const string ComplimentaryGranted = "The free plan was granted.";
    public const string ComplimentaryEnded = "The free plan was ended. The account has its grace period to choose a plan.";
    public const string AccountAlreadyExists = "This person already has a customer account.";
    public const string PersonNotScopeAdmin = "A customer account is for a Scope Admin.";
    public const string PersonRequired = "Choose the person to open the account for.";
    public const string PlanUnknown = "Choose a plan: starter, growth or scale.";
    public const string UntilInPast = "The end date must be in the future.";
    public const string AccountHolderless = "This account has no holder.";
    public const string AccountFrozen = "This account's holder is deleted; move its scopes instead.";
    public const string NoComplimentaryPlan = "This account has no free plan to end.";

    // AF-80g: a grant while the provider still bills the account would leave the customer charged on a free plan.
    public const string HasLiveSubscription = "This account has a subscription. The customer cancels it first, at Billing.";
    public const string StatusUnknown = "Choose a status: noPlan, active, pastDue or suspended.";

    // UC-01 AF-01e (ruling 2).
    public const string OwnersNotAllowedForCustomer =
        "A customer's new scope is owned by the customer; invite co-owners afterwards.";

    // UC-76 (FR-BI-14): starting a checkout with the payment provider.
    public const string BillingUnavailable = "Billing isn't available right now. Try again later.";
    public const string SubscriptionExists =
        "Your account already has a subscription: change its plan, or update its payment method.";
    public const string NothingToPay = "Your free plan has no end date, so there's nothing to pay for.";

    // AF-76l: the holder's email goes to the provider, so it must be proven first.
    public const string EmailNotVerified =
        "Verify your email address before subscribing: open the link we sent you, or send a new one from your profile.";

    // AF-76j: the previous checkout is paid, and its subscription has not arrived yet.
    public const string PaymentBeingConfirmed = "Your payment is being confirmed. Check Billing again in a few minutes.";

    // AF-76k: the account changed while the checkout was being created — its subscription arrived, or another
    // checkout started — so this one was canceled.
    public const string CheckoutInterrupted = "Your account changed while the checkout was opening. Reload Billing and try again.";
    public const string CycleUnknown = "Choose a billing cycle: monthly or yearly.";

    // UC-77 (FR-BI-15): changing a subscription's plan or cycle.
    public const string NoSubscription = "Your account has no subscription. Choose a plan to subscribe.";
    public const string PayTheOpenBillFirst =
        "Your account is suspended: pay the open bill in Manage payment before changing your plan.";
    public const string PlanChangeKept =
        "Your plan stays as it is: a change waiting for your next renewal, if any, is canceled.";
    public const string PlanChangeRequested =
        "Your plan change was sent: a change that costs more shows on your account once its payment is confirmed, and one that costs less from your next renewal.";
    public const string PlanChangeRefused =
        "The payment provider refused the change. Check your payment method and try again.";

    // UC-78 (FR-BI-16): the billing portal.
    public const string NoBillingCustomer = "Your account has no payments yet.";

    // UC-84 (FR-BI-25): a System Admin forgets a pending checkout whose subscription never reached the account.
    public const string PendingCheckoutForgotten = "The pending checkout was forgotten. The customer can check out again.";
    public const string NoPendingCheckout = "This account has no pending checkout.";
    public const string SubscribedNoPendingCheckout = "This account has a subscription, so it has no pending checkout.";
    public const string CheckoutStillOpen = "The checkout is still open. The customer can check out again, which cancels it.";
    public const string CheckoutPaymentProcessing = "The checkout's payment is being processed. Try again later.";
    public const string AccountChangedMeanwhile = "The account changed meanwhile. Reload and try again.";
}
