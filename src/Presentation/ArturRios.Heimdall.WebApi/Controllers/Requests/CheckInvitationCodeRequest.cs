namespace ArturRios.Heimdall.WebApi.Controllers.Requests;

// The body of POST /api/auth/invitations/check (UC-67). Bound here rather than as CheckInvitationCodeQuery
// itself: every query inherits BaseQuery's PageNumber and PageSize, which a check pages nothing with, and
// the published contract would otherwise offer them to every client generated from it.

/// <param name="Code">The invitation code, in any case, with or without hyphens.</param>
/// <param name="ScopeId">The scope's public id; none checks a Heimdall invitation.</param>
/// <param name="Kind">
///     The kind the code must have: <c>systemAdmin</c> (the default for Heimdall) or <c>customer</c>; a scope's codes
///     are <c>scopeUser</c>.
/// </param>
public record CheckInvitationCodeRequest(string? Code, Guid? ScopeId, string? Kind = null);
