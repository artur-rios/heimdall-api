using System.ComponentModel.DataAnnotations;
using ArturRios.Data.Relational.Core.Entities;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A plan a customer account is on (FR-BI-01): how many live billed scopes the account may own and how many
///     users those scopes may hold together. Seeded by migration; prices come with billing.
/// </summary>
public class Plan : Entity<long>
{
    /// <summary>The seeded Starter plan's id.</summary>
    public const long StarterId = 1;

    /// <summary>The seeded Growth plan's id.</summary>
    public const long GrowthId = 2;

    /// <summary>The seeded Scale plan's id.</summary>
    public const long ScaleId = 3;

    /// <summary>
    ///     The seeded plans' ids by code, without regard to case: the migration writes these rows with these ids, so a
    ///     code a request names is resolved without a query.
    /// </summary>
    public static IReadOnlyDictionary<string, long> SeededIds { get; } =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["starter"] = StarterId,
            ["growth"] = GrowthId,
            ["scale"] = ScaleId
        };

    /// <summary>How the API names it: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    [MaxLength(32)]
    public string Code { get; init; } = string.Empty;

    [MaxLength(64)]
    public string Name { get; init; } = string.Empty;

    public int MaxScopes { get; init; }

    public int MaxUsers { get; init; }

    /// <summary>Whether the public page offers it.</summary>
    public bool IsPublic { get; init; }
}
