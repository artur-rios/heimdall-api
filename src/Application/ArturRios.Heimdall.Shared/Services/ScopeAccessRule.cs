using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Shared.Services;

/// <summary>
///     Ruling 11, in one place: what an owner of a scope may do there, given its account's status, whether they hold
///     that account, and what they mean to do. Used by <see cref="ScopeOwnershipChecker" /> and
///     <see cref="ApplicationManagementAccess" />, which each find out who the owner is and whether they hold the
///     account.
/// </summary>
public static class ScopeAccessRule
{
    /// <summary>
    ///     A scope billed to a <c>Suspended</c> account refuses its owners, except its holder reading or deleting; a
    ///     scope of any other status, or unbilled (<paramref name="status" /> <c>null</c>), refuses no owner.
    /// </summary>
    /// <param name="status">The status of the account the scope is billed to; <c>null</c> for an unbilled scope.</param>
    /// <param name="isHolder">Whether the owner holds that account.</param>
    /// <param name="intent">What the owner means to do.</param>
    public static ScopeAccess Decide(CustomerAccountStatuses? status, bool isHolder, ScopeIntents intent)
    {
        if (status != CustomerAccountStatuses.Suspended)
        {
            return ScopeAccess.Allowed;
        }

        return isHolder && intent is ScopeIntents.Read or ScopeIntents.Delete
            ? ScopeAccess.Allowed
            : ScopeAccess.Suspended;
    }
}
