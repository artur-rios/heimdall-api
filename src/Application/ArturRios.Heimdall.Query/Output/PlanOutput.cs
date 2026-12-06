using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     What <c>ListPlansQuery</c> answers: the mediator's single-result handlers answer a
///     <see cref="QueryOutput" />, so the list travels in this wrapper and the controller puts the bare list on the wire.
/// </summary>
public class PlanListOutput : QueryOutput
{
    public IReadOnlyList<PlanOutput> Plans { get; init; } = [];
}

/// <summary>A public plan (FR-BI-13): its limits, and its prices when the payment provider answered them.</summary>
public class PlanOutput
{
    /// <summary>How the API names it: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    public string Code { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    /// <summary>How many live billed scopes an account on the plan may own.</summary>
    public int MaxScopes { get; init; }

    /// <summary>How many users the account's scopes may hold together.</summary>
    public int MaxUsers { get; init; }

    /// <summary>The monthly price; <c>null</c> when billing is off or the provider has not answered.</summary>
    public PriceOutput? MonthlyPrice { get; init; }

    /// <summary>The yearly price; <c>null</c> when billing is off or the provider has not answered.</summary>
    public PriceOutput? YearlyPrice { get; init; }
}

/// <summary>A price in the minor units (cents) of its currency.</summary>
public class PriceOutput
{
    public long Amount { get; init; }

    /// <summary>The ISO 4217 code, for example <c>USD</c>.</summary>
    public string CurrencyCode { get; init; } = string.Empty;
}
