namespace ArturRios.Heimdall.Shared.Services;

/// <summary>What an actor means to do to a scope (FR-BI-20..24): a suspended account's scope refuses some of them.</summary>
public enum ScopeIntents
{
    /// <summary>Look at the scope or what it holds.</summary>
    Read,

    /// <summary>Create or change something in the scope.</summary>
    Change,

    /// <summary>Delete, revoke, withdraw or discard something in the scope.</summary>
    Delete
}

/// <summary>
///     The answer of <see cref="IScopeOwnershipChecker.CheckAsync" />. Its zero value refuses, so an answer nobody set
///     (an unset field, a test double's default) never allows.
/// </summary>
public enum ScopeAccess
{
    /// <summary>The actor has no standing in the scope.</summary>
    Denied = 0,

    /// <summary>The actor may do it.</summary>
    Allowed = 1,

    /// <summary>The actor owns the scope, but its account is suspended and refuses this intent.</summary>
    Suspended = 2
}
