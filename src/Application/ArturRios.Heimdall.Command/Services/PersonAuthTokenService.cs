using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Builds the <see cref="AuthTokenSubject" /> UC-11 step 6 and UC-38 step 5 both need before
///     issuing the full authentication token — a <c>User</c> claims the scope they belong to, a
///     <c>ScopeAdmin</c> the live scopes they own, a <c>SystemAdmin</c> neither — and forwards to
///     <see cref="IAuthTokenIssuer" />. Shared so the scope-eligibility rules (AF-11d/AF-11e) and the
///     token-issuing call live in exactly one place, whichever use case is finishing the login:
///     <c>LoginCommandHandler</c> directly, or <c>VerifyTwoFactorAuthCommandHandler</c> after a
///     second factor checks out.
/// </summary>
public class PersonAuthTokenService(IAuthTokenIssuer tokenIssuer)
{
    /// <summary>
    ///     AF-11d/AF-11e: a <c>User</c> whose scope is logically deleted, or a <c>ScopeAdmin</c> with
    ///     no owned scope left to claim and no customer account (FR-BI-03), is
    ///     <see cref="TokenEligibility.NotEligible" />. AF-11j (FR-BI-22): a <c>User</c> whose scope is billed to a
    ///     <c>Suspended</c> account is <see cref="TokenEligibility.ScopeSuspended" />. A <c>ScopeAdmin</c> claims the
    ///     live scopes they own, leaving out those billed to a <c>Suspended</c> account they do not hold (ruling 14),
    ///     so a co-owner left with none falls under AF-11e while the holder keeps them. <paramref name="subject" /> is
    ///     set only when <see cref="TokenEligibility.Eligible" />. Requires <paramref name="person" />'s
    ///     <c>ScopeMembership.Scope.CustomerAccount</c>, <c>ScopeOwnerships.Scope.CustomerAccount</c> and
    ///     <c>CustomerAccount</c> navigations to already be loaded.
    /// </summary>
    /// <remarks>
    ///     Callers decide this only after the credential has checked out, so a <c>ScopeSuspended</c> answer is
    ///     given to nobody who could not already sign in.
    /// </remarks>
    public TokenEligibility BuildSubject(Person person, out AuthTokenSubject? subject)
    {
        subject = null;

        if (person.RoleId == (long)Roles.User)
        {
            var scope = person.ScopeMembership!.Scope;

            if (scope.IsDeleted)
            {
                return TokenEligibility.NotEligible;
            }

            if (IsSuspended(scope))
            {
                return TokenEligibility.ScopeSuspended;
            }
        }

        var claimedScopeIds = person.ScopeOwnerships
            .Where(ownership => !ownership.Scope.IsDeleted &&
                                (!IsSuspended(ownership.Scope) || ownership.Scope.CustomerAccount!.PersonId == person.Id))
            .Select(ownership => ownership.Scope.PublicId)
            .ToList();

        // FR-BI-03, FR-BI-12: a customer may sign in before their first scope exists.
        var holdsCustomerAccount = person.RoleId == (long)Roles.ScopeAdmin && person.CustomerAccount is not null;

        if (person.RoleId == (long)Roles.ScopeAdmin && claimedScopeIds.Count == 0 && !holdsCustomerAccount)
        {
            return TokenEligibility.NotEligible;
        }

        subject = new AuthTokenSubject(
            person.PublicId,
            person.Name,
            (int)person.RoleId,
            person.RoleId == (long)Roles.User ? person.ScopeMembership!.Scope.PublicId : null,
            claimedScopeIds,
            person.SecurityStamp,
            holdsCustomerAccount);

        return TokenEligibility.Eligible;
    }

    /// <summary>
    ///     Whether the scope is billed to a <c>Suspended</c> account. A billed scope whose account was not loaded is the
    ///     caller's mistake, and read as live it would sign people into a suspended scope: it throws instead.
    /// </summary>
    private static bool IsSuspended(Scope scope)
    {
        if (scope.CustomerAccountId is not null && scope.CustomerAccount is null)
        {
            throw new InvalidOperationException(
                "A billed scope's customer account must be loaded to tell whether the scope is suspended.");
        }

        return scope.CustomerAccount?.Status == CustomerAccountStatuses.Suspended;
    }

    /// <summary>Issues the full authentication token for a subject already built by <see cref="BuildSubject" />.</summary>
    public Task<AuthToken> IssueAsync(AuthTokenSubject subject) => tokenIssuer.IssueAsync(subject);

    /// <summary>
    ///     Issues the subject-rights-only token a restricted person receives instead of a full one
    ///     (NFR-24). No subject is built first: the scope-eligibility rules decide what a token may
    ///     claim, and this one claims no scope at all.
    /// </summary>
    public Task<AuthToken> IssueSubjectRightsOnlyAsync(Person person) =>
        tokenIssuer.IssueSubjectRightsOnlyAsync(person.PublicId, (int)person.RoleId, person.SecurityStamp);
}

/// <summary>
///     What <see cref="PersonAuthTokenService.BuildSubject" /> decided about a person whose credential checked out. Its
///     zero value refuses, so a decision nobody made never issues a token.
/// </summary>
public enum TokenEligibility
{
    /// <summary>AF-11d/AF-11e: answered as every other refusal of the credential.</summary>
    NotEligible = 0,

    /// <summary>A full token may be issued for the subject built.</summary>
    Eligible = 1,

    /// <summary>AF-11j (FR-BI-22): a <c>User</c> whose scope is billed to a <c>Suspended</c> account.</summary>
    ScopeSuspended = 2
}
