using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     A customer account as its holder and the System Admins see it (UC-75, UC-81): who holds it, its effective
///     status, its plan and limits, and what it uses of them.
/// </summary>
public class CustomerAccountOutput : QueryOutput
{
    public Guid Id { get; init; }

    /// <summary>The holder's public id; <c>null</c> once the holder is gone.</summary>
    public Guid? PersonId { get; init; }

    public string? Name { get; init; }

    public string? Email { get; init; }

    /// <summary>The effective status, camelCase: <c>noPlan</c>, <c>active</c>, <c>pastDue</c> or <c>suspended</c>.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The plan's code; <c>null</c> without a plan.</summary>
    public string? Plan { get; init; }

    public string? PlanName { get; init; }

    public int? MaxScopes { get; init; }

    public int? MaxUsers { get; init; }

    /// <summary>The live scopes billed to the account.</summary>
    public int Scopes { get; init; }

    /// <summary>The live users of those scopes, counted as the plan's limit counts them (FR-BI-01).</summary>
    public int Users { get; init; }

    public bool Complimentary { get; init; }

    public DateTime? ComplimentaryUntil { get; init; }

    public DateTime CreatedAt { get; init; }
}
