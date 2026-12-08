namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     Decides whether an acting caller may act on a given scope (UC-06 AF-06e, UC-07 AF-07b, and any other
///     scope-scoped authorization): a System Admin always may; any other actor must own the scope (a
///     <c>SCOPE_OWNER</c> row links their person id to it) and, while the account the scope is billed to is
///     suspended, only its holder may read or delete there (FR-BI-20..24).
/// </summary>
public interface IScopeOwnershipChecker
{
    /// <param name="actingRole">The acting caller's role value (see <c>Roles</c>).</param>
    /// <param name="actingPersonId">The acting caller's person <c>PublicId</c>.</param>
    /// <param name="scopeId">The target scope's internal id.</param>
    /// <param name="intent">What the actor means to do.</param>
    /// <param name="cancellationToken">Stops the lookup; a command passes none, by design.</param>
    /// <returns>
    ///     <see cref="ScopeAccess.Allowed" /> for a System Admin, or an owner the scope's account does not refuse;
    ///     <see cref="ScopeAccess.Suspended" /> for an owner of a scope billed to a suspended account, unless they
    ///     hold that account and the intent is <see cref="ScopeIntents.Read" /> or <see cref="ScopeIntents.Delete" />;
    ///     otherwise <see cref="ScopeAccess.Denied" />.
    /// </returns>
    Task<ScopeAccess> CheckAsync(
        int actingRole, Guid actingPersonId, long scopeId, ScopeIntents intent,
        CancellationToken cancellationToken = default);
}
