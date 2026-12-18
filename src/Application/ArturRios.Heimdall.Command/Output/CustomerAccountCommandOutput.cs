using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The account a System Admin's write left (UC-80), shaped as <c>GET /api/customer-accounts</c> lists it.
///     Its <see cref="Id" /> is the audit target. The checkout a forgetting (UC-84) cleared is audited as a side
///     effect naming it; it is internal, so it never reaches the response or the OpenAPI document.
/// </summary>
public class CustomerAccountCommandOutput : CommandOutput, IAuditedSideEffects
{
    /// <summary>The provider's id of the checkout UC-84 forgot; <c>null</c> for any other write.</summary>
    internal string? ForgottenCheckoutId { get; init; }

    public Guid Id { get; init; }

    public Guid? PersonId { get; init; }

    public string? Name { get; init; }

    public string? Email { get; init; }

    public string Status { get; init; } = string.Empty;

    public string? Plan { get; init; }

    public string? PlanName { get; init; }

    public int? MaxScopes { get; init; }

    public int? MaxUsers { get; init; }

    public int Scopes { get; init; }

    public int Users { get; init; }

    public bool Complimentary { get; init; }

    public DateTime? ComplimentaryUntil { get; init; }

    public DateTime CreatedAt { get; init; }

    public IEnumerable<string> AuditedSideEffects() =>
        ForgottenCheckoutId is { } checkoutId ? [CustomerAccountAuditActions.PendingCheckoutForgotten(checkoutId)] : [];
}
