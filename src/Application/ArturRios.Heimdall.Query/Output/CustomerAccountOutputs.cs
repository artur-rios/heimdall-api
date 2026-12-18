using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.Query.Output;

internal static class CustomerAccountOutputs
{
    public static CustomerAccountOutput Of(CustomerAccountView view) => new()
    {
        Id = view.Id,
        PersonId = view.PersonId,
        Name = view.Name,
        Email = view.Email,
        Status = view.Status,
        Plan = view.Plan,
        PlanName = view.PlanName,
        MaxScopes = view.MaxScopes,
        MaxUsers = view.MaxUsers,
        Scopes = view.Scopes,
        Users = view.Users,
        Complimentary = view.Complimentary,
        ComplimentaryUntil = view.ComplimentaryUntil,
        CreatedAt = view.CreatedAt,
        BillingCycle = view.BillingCycle,
        CurrentPeriodEndsAt = view.CurrentPeriodEndsAt,
        CancelsAtPeriodEnd = view.CancelsAtPeriodEnd,
        GraceEndsAt = view.GraceEndsAt,
        Subscribed = view.Subscribed,
        SuspendedAt = view.SuspendedAt,
        DeletionDueAt = view.DeletionDueAt,
        LapseCause = view.LapseCause,
        PendingCheckout = view.PendingCheckout,
        PendingCheckoutAt = view.PendingCheckoutAt
    };
}
