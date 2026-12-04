using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The account a System Admin's write left (UC-80, UC-81), shaped as <c>GET /api/customer-accounts</c> lists it.
///     Its <see cref="Id" /> is the audit target.
/// </summary>
public class CustomerAccountCommandOutput : CommandOutput
{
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
}
