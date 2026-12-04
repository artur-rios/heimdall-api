using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>
///     Asks whether an invitation code would be accepted for a target (UC-67, FR-RI-18). The code travels in a
///     body so it stays out of access logs; no <see cref="ScopeId" /> names Heimdall.
/// </summary>
public class CheckInvitationCodeQuery : BaseQuery
{
    public string? Code { get; init; }

    public Guid? ScopeId { get; init; }

    /// <summary>
    ///     The kind the code must have (FR-RI-25): <c>systemAdmin</c> or <c>customer</c> for Heimdall, where none means
    ///     <c>systemAdmin</c>; a scope's codes are <c>scopeUser</c>. Any other value makes the code not valid.
    /// </summary>
    public string? Kind { get; init; }
}
