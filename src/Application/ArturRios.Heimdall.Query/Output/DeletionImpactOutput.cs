using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     What deleting or erasing a person takes with them: the billed scopes nobody else owns, which are deleted;
///     the scopes their own account pays for that somebody else owns, which stay, frozen until someone pays; and
///     the unbilled scopes nobody else actively owns, which refuse the deletion (NFR-12). A billed scope another
///     account pays for and somebody else owns is left as it is, and not listed. Any owner not deleted counts for
///     a billed scope, a restricted one or one awaiting erasure included.
/// </summary>
public class DeletionImpactOutput : QueryOutput
{
    public IReadOnlyList<ScopeImpactOutput> Deleted { get; init; } = [];

    public IReadOnlyList<ScopeImpactOutput> Frozen { get; init; } = [];

    public IReadOnlyList<ScopeImpactOutput> Blocking { get; init; } = [];

    /// <summary>
    ///     Whether the person's customer account has a subscription, which refuses their deletion, hard deletion and
    ///     erasure request until it is canceled (FR-BI-18).
    /// </summary>
    public bool SubscriptionBlocks { get; init; }
}

/// <summary>One scope of a <see cref="DeletionImpactOutput" />.</summary>
public class ScopeImpactOutput
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>The live users and Google users in the scope.</summary>
    public int Users { get; init; }

    /// <summary>The live applications in the scope.</summary>
    public int Applications { get; init; }

    /// <summary>The names of the scope's other owners; empty but for a frozen scope.</summary>
    public IReadOnlyList<string> OtherOwners { get; init; } = [];
}
