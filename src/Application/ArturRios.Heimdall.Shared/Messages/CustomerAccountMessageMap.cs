using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

public static class CustomerAccountMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            [CustomerAccountMessages.AccountNotActive] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.UserLimitReached] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.ScopeLimitReached] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.PaymentOverdue] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.SubscriptionBlocksDeletion] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PayerCannotBeRemoved] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.NotAccountHolder] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.OwnersNotAllowedForCustomer] = HttpStatusCodes.BadRequest,
            // UC-75: the customer's own account.
            [CustomerAccountMessages.NoCustomerAccount] = HttpStatusCodes.NotFound,
            // UC-80, UC-81: a System Admin's account writes, and the list.
            [CustomerAccountMessages.AccountOpened] = HttpStatusCodes.Created,
            [CustomerAccountMessages.ComplimentaryGranted] = HttpStatusCodes.Ok,
            [CustomerAccountMessages.ComplimentaryEnded] = HttpStatusCodes.Ok,
            [CustomerAccountMessages.AccountNotFound] = HttpStatusCodes.NotFound,
            [CustomerAccountMessages.AccountAlreadyExists] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PersonNotScopeAdmin] = HttpStatusCodes.BadRequest,
            [CustomerAccountMessages.PersonRequired] = HttpStatusCodes.BadRequest,
            [CustomerAccountMessages.PlanUnknown] = HttpStatusCodes.BadRequest,
            [CustomerAccountMessages.UntilInPast] = HttpStatusCodes.BadRequest,
            [CustomerAccountMessages.NoComplimentaryPlan] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.AccountHolderless] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.AccountFrozen] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.HasLiveSubscription] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.StatusUnknown] = HttpStatusCodes.BadRequest,
            // UC-76: starting a checkout.
            [CustomerAccountMessages.BillingUnavailable] = HttpStatusCodes.ServiceUnavailable,
            [CustomerAccountMessages.SubscriptionExists] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.NothingToPay] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.EmailNotVerified] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PaymentBeingConfirmed] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.CheckoutInterrupted] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.CycleUnknown] = HttpStatusCodes.BadRequest,
            // UC-77: changing the plan.
            [CustomerAccountMessages.NoSubscription] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PayTheOpenBillFirst] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PlanChangeRefused] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.PlanChangeRequested] = HttpStatusCodes.Accepted,
            [CustomerAccountMessages.PlanChangeKept] = HttpStatusCodes.Accepted,
            // UC-78: the billing portal.
            [CustomerAccountMessages.NoBillingCustomer] = HttpStatusCodes.Conflict,
            // UC-84: forgetting a pending checkout.
            [CustomerAccountMessages.PendingCheckoutForgotten] = HttpStatusCodes.Ok,
            [CustomerAccountMessages.NoPendingCheckout] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.SubscribedNoPendingCheckout] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.CheckoutStillOpen] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.CheckoutPaymentProcessing] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.AccountChangedMeanwhile] = HttpStatusCodes.Conflict,
            [PersonMessages.PersonNotFound] = HttpStatusCodes.NotFound,
            [PaginationMessages.InvalidPageNumber] = HttpStatusCodes.BadRequest,
            [PaginationMessages.InvalidPageSize] = HttpStatusCodes.BadRequest,
            [PaginationMessages.FilterTooLong] = HttpStatusCodes.BadRequest
        });
}
