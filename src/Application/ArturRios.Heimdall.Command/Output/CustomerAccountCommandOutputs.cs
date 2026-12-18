using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.Command.Output;

internal static class CustomerAccountCommandOutputs
{
    public static CustomerAccountCommandOutput Of(CustomerAccountView view, string? forgottenCheckoutId = null) => new()
    {
        ForgottenCheckoutId = forgottenCheckoutId,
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
        CreatedAt = view.CreatedAt
    };
}
