using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.WebApi.Security.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Global authorization filter rejecting a request whose bearer token names an identity that no
///     longer exists or has been logically deleted (FR-AU-05, FR-GO-12), whose role claim no longer
///     matches that identity's role (Threat Model TH-08), or — for a person — whose security stamp is
///     missing or no longer the person's (FR-AU-11, TH-36), with <c>401 Unauthorized</c>.
/// </summary>
/// <remarks>
///     <para>
///         Authentication runs in <c>ClaimsOnly</c> mode (<c>TokenSecurityRegistrationExtensions.AddTokenSecurity</c>): the
///         caller is rebuilt from the token's claims and no data store is consulted, which is what
///         keeps an ordinary request free of a per-request lookup. The cost is that a token outlives
///         the state it describes — both the identity it names and the role it claims, for the whole
///         of its lifetime, an hour by default — and nothing in the pipeline noticed.
///     </para>
///     <para>
///         Several handlers already compensated, and that is precisely why this filter exists:
///         <c>ScopeOwnershipChecker</c> and <c>GetPersonByIdQueryHandler</c> excluded a deleted actor
///         explicitly, while the checks that grant on the role claim alone — every System Admin
///         bypass, and every "the actor is acting on themselves" branch — did not. The protection was
///         therefore present for a Scope Admin and absent for a System Admin, who can do strictly
///         more. Enforcing it once here makes the rule uniform instead of a per-handler decision that
///         each new endpoint has to remember, and the handlers' own guards stay as defence in depth.
///     </para>
///     <para>
///         Both identity tables are consulted because both mint tokens through the same claims: a
///         password identity is a <see cref="Person" /> (UC-11), a Google-authenticated one is a
///         <see cref="GoogleUser" /> (UC-25 step 8), and the token itself does not say which. The
///         lookups run against unique indexes on <c>public_id</c>, and the second only when the first
///         misses — so an authenticated request costs one indexed read, and a Google User's two.
///     </para>
///     <para>
///         One exception: an action marked <see cref="DataSubjectRightAttribute" /> — the endpoints
///         through which a subject exports, erases, restricts, or lifts their own restriction — also
///         admits an identity that is restricted, or logically deleted but not yet anonymised, and
///         leaves the use case's own eligibility flows to answer. See that attribute for why.
///     </para>
///     <para>
///         A request carrying no bearer token resolves to <c>null</c> and is left alone, exactly as
///         <see cref="MfaPendingGuardFilter" /> leaves it: this filter narrows an identity the
///         pipeline already attached and never requires authentication of its own, so
///         <c>[AllowAnonymous]</c> endpoints are unaffected.
///     </para>
///     <para>
///         A lookup the database fails for a temporary reason says nothing about the token, so the request is
///         answered as the same failure of any other statement is, <c>503</c> and "temporarily unavailable",
///         and not refused: <see cref="TemporaryDatabaseFailureFilter.IsTemporary" /> decides which, and any
///         other failure of the lookup stays the unhandled error it was (NFR-33, #422).
///     </para>
/// </remarks>
public class ActorLivenessFilter(
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader) : IAsyncAuthorizationFilter
{
    /// <summary>
    ///     The single refusal, deliberately identical for "no such identity" and "deleted": a caller
    ///     holding a token the API will not honour learns only that, never which of the two it was.
    /// </summary>
    public const string ActorNotLive = "The identity this token names no longer exists or has been deleted.";

    /// <summary>
    ///     The refusal for a token whose role claim no longer matches the identity's role. Separate
    ///     from <see cref="ActorNotLive" /> on purpose: that message is deliberately vague because
    ///     the two cases it covers are both questions about whether an account exists, which a
    ///     caller has no business learning. A role change is not an existence question — it is the
    ///     caller's own account, they can establish it by signing in again, and telling them to is
    ///     more useful than telling them nothing.
    /// </summary>
    public const string ActorRoleChanged = "This token's role is out of date. Sign in again.";

    /// <summary>
    ///     The refusal for a person token whose security stamp is missing or is no longer the
    ///     person's (FR-AU-11): a password reset, an email change or a second-factor change since it
    ///     was issued revoked it, or it predates the stamp. Worded like <see cref="ActorRoleChanged" />
    ///     and for the same reason: the token is the caller's own, and signing in again is the remedy.
    /// </summary>
    public const string ActorTokenRevoked = "This token has been revoked. Sign in again.";

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var user = context.HttpContext.GetUser<IdentityUser>();

        if (user is null)
        {
            return;
        }

        var subjectRight = context.ActionDescriptor.EndpointMetadata.OfType<DataSubjectRightAttribute>().Any();

        string? error;

        try
        {
            error = await RefusalReasonAsync(user, subjectRight);
        }
        catch (Exception exception) when (TemporaryDatabaseFailureFilter.IsTemporary(exception))
        {
            // The database could not be read just then, which says nothing about the token: the caller is told
            // to retry, as for the same failure of any statement of the action's (NFR-33, #422). An exception
            // filter never sees what an authorization filter throws, so it is answered here, by the same rule.
            TemporarilyUnavailableAnswer.Give(context, exception);

            return;
        }

        if (error is null)
        {
            return;
        }

        var output = ProcessOutput.New.WithError(error);

        context.Result = new ObjectResult(output) { StatusCode = HttpStatusCodes.Unauthorized };
    }

    /// <summary>
    ///     Why this actor may not act, or <c>null</c> when it may.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The role is compared as well as the identity, and the reason is TH-08 in the Threat
    ///         Model: without this, a role change took effect only when the token expired — an hour
    ///         by default — because the role travels in a claim and nothing re-read it. Deletion was
    ///         enforced within one request and demotion was not enforced at all.
    ///     </para>
    ///     <para>
    ///         That gap was worse than a stale privilege, because the window was long enough to make
    ///         itself permanent: a role change is authorised from the acting role claim, and the one
    ///         transition <c>UpdatePersonCommandHandler</c> supports is a promotion to System Admin,
    ///         so a demoted System Admin could promote themselves back with a write that outlives
    ///         every token involved.
    ///     </para>
    ///     <para>
    ///         It costs nothing: the row was already being read to check liveness, so this reads the
    ///         role from that same row instead of asking whether it exists.
    ///     </para>
    ///     <para>
    ///         The security stamp is read from the same row for the same reason, and checked first
    ///         (FR-AU-11): a token a credential change has revoked is refused whatever else it claims.
    ///         A credential change is when a person's earlier sessions should end, and the stamp is
    ///         what makes them end then rather than when each token expires (TH-36). A token with
    ///         no stamp is refused too: every token issued before the stamp existed lacks one, and no
    ///         person token issued since does. A Google User's token carries none and is not asked
    ///         for one, since nothing here can change its credential.
    ///     </para>
    /// </remarks>
    private async Task<string?> RefusalReasonAsync(IdentityUser actor, bool subjectRight)
    {
        var actorPublicId = actor.Id;
        var actorRole = actor.RoleId;

        // On a subject-rights action a restricted or suspended identity still counts, an anonymised
        // one never does: once NFR-20 has run there is no subject left to serve.
        var stored = await personReader.Query()
            .Where(person => person.PublicId == actorPublicId &&
                             (subjectRight
                                 ? person.AnonymisedAt == null
                                 : !person.IsDeleted && person.ProcessingRestrictedAt == null))
            .Select(person => new { person.RoleId, person.SecurityStamp })
            .FirstOrDefaultAsync();

        if (stored is not null)
        {
            if (actor.SecurityStamp != stored.SecurityStamp)
            {
                return ActorTokenRevoked;
            }

            return stored.RoleId == actorRole ? null : ActorRoleChanged;
        }

        var googleUserIsLive = await googleUserReader.Query()
            .AnyAsync(googleUser => googleUser.PublicId == actorPublicId &&
                                    (subjectRight
                                        ? googleUser.AnonymisedAt == null
                                        : !googleUser.IsDeleted && googleUser.ProcessingRestrictedAt == null));

        if (!googleUserIsLive)
        {
            return ActorNotLive;
        }

        // A Google User has no stored role — authentication is delegated to Google — and UC-25 mints
        // its token with Roles.User every time. So there is no drift to detect here, only the
        // assertion that a token naming a Google identity claims nothing more than that role.
        return actorRole == (int)Roles.User ? null : ActorRoleChanged;
    }
}
