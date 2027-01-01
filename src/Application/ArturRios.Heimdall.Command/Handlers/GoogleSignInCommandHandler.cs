using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="GoogleSignInCommand" /> (UC-25, FR-GO-03…FR-GO-13): verifies the Google ID
///     token, confirms the target scope allows Google sign-in, then either creates a Google User from
///     the token's claims (sign-up, FR-GO-09) or authenticates the one already registered for that
///     Google account in that scope (sign-in, FR-GO-10), and issues an authentication token claiming
///     the <c>User</c> role. A sign-up is governed by the scope's registration mode (FR-RI-23): an
///     invitation code is required, optional or refused, and one given is spent with the Google User's
///     creation through <see cref="IInvitationRedemption" />. A sign-in ignores any code.
/// </summary>
/// <remarks>
///     The endpoint is anonymous, so it is careful about what a rejection reveals: AF-25a, AF-25d
///     and AF-25g share <see cref="AuthMessages.GoogleAuthenticationFailed" /> and AF-25b answers
///     alike for a missing, deleted, and disabled scope. AF-25c is named separately — the caller has
///     proved the address is theirs, so being told it is taken tells them only about themselves —
///     and that proof is why AF-25f comes first: a token whose address Google does not vouch for is
///     refused before the address is compared with anything. The mode's refusals (AF-25h, AF-25i)
///     come next and before AF-25c, for the same reason UC-68 orders them so: in an invite-only scope
///     only the holder of the code mailed to an address learns whether it is taken. Every failure of
///     a code answers alike, a wrong address charged first (FR-RI-11).
///     <para>
///         <b>A sign-up, under the scope's lock</b> (#391). A Google User is a member of its scope as a
///         <c>User</c> is (#384): a scope's deletion acts on the members it finds, the hard delete (UC-05)
///         tombstoning those it read (NFR-21) and the logical one (UC-04) marking those that are there. So the
///         Google User is inserted in a transaction that first locks the scope's row, the lock both deletions
///         hold, and reads the scope again under it (<see cref="LockedScope" />): without a code the sign-up
///         opens that transaction for its one insert, and with a code the redemption's transaction has taken
///         the lock already (<see cref="IInvitationRedemption.RedeemAsync" />). A deletion that follows finds
///         the new Google User among the scope's members; a sign-up that follows a deletion answers AF-25b,
///         nobody created and the code unspent. The lock comes first, before the invitation's row and the
///         insert, where the lock order puts it (<see cref="IScopeCascades" />, #260). A returning Google
///         User's sign-in creates nobody and takes no lock: it opens no transaction at all.
///     </para>
/// </remarks>
public class GoogleSignInCommandHandler(
    IGoogleIdTokenVerifier tokenVerifier,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncRepository<GoogleUser, long> googleUserWriter,
    IAuthTokenIssuer tokenIssuer,
    IAtomicWrites atomicWrites,
    IInvitationRedemption redemption,
    ICustomerLimits limits,
    IWriteTransactions transactions,
    IInvariantLocks locks)
    : ICommandHandlerAsync<GoogleSignInCommand, GoogleSignInCommandOutput>
{
    public async Task<DataOutput<GoogleSignInCommandOutput?>> HandleAsync(GoogleSignInCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<GoogleSignInCommandOutput?>.New;

        // UC-25 step 3 (AF-25a, FR-GO-11, NFR-13): verify signature, issuer, audience, and expiry
        // before any claim is trusted. Runs before the scope is read, as the specification's sequence
        // diagram does — an unverified caller learns nothing about which scopes exist. This is also
        // what answers a request that omitted the token entirely, so UC-25 needs no 400 flow.
        var payload = await tokenVerifier.VerifyAsync(command.IdToken);

        if (payload is null)
        {
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }

        // AF-25g (FR-GO-20): a caller that names a nonce is owed a token issued for its own sign-in
        // attempt, so one carrying another nonce, or none, is refused as an unverifiable token is.
        // Ordinal: the nonce is an opaque value the client chose. A request without one compares
        // nothing; the server issued no nonce, so this binds the client's attempt, not the token.
        if (!string.IsNullOrEmpty(command.Nonce) &&
            !string.Equals(payload.Nonce, command.Nonce, StringComparison.Ordinal))
        {
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }

        // FR-GO-21 (AF-25a): a Google ID token is accepted once. Its use is recorded now — once it is
        // known to be valid and before anything is read, created or issued on its strength — by one
        // insert that also finds an earlier use, so a second presentation, however soon or however
        // concurrent, is refused exactly as an invalid token is and leaves nothing behind.
        if (!await atomicWrites.TryRecordGoogleIdTokenUseAsync(
                GoogleIdTokenUse.KeyOf(payload.TokenId, command.IdToken), payload.ExpiresAt ?? DateTime.UtcNow))
        {
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }

        // UC-25 step 4 (AF-25b, FR-GO-03/FR-GO-13): the scope must exist, be active, and have the
        // setting UC-24 writes switched on. The alternative flow names all three conditions as one
        // outcome, so the filter answers for all three.
        var scope = await scopeReader.Query()
            .Include(x => x.CustomerAccount)
            .FirstOrDefaultAsync(x =>
                x.PublicId == command.ScopeId && !x.IsDeleted && x.GoogleSignInEnabled, cancellationToken);

        if (scope is null)
        {
            return output.WithError(AuthMessages.GoogleSignInUnavailable);
        }

        // UC-25 step 5: look the account up by Google's 'sub' within the scope (FR-GO-08). The lookup
        // deliberately omits an !IsDeleted filter: AF-25d exists to reject a logically deleted Google
        // User, so it must be found first — the same reason UC-11's person lookup omits one.
        var googleUser = await googleUserReader.Query()
            .FirstOrDefaultAsync(x => x.ScopeId == scope.Id && x.GoogleId == payload.Subject, cancellationToken);

        // Set only by a sign-up, so the audit entry names the Google User it created (NFR-09).
        Guid? createdGoogleUserId = null;

        // AF-25k (FR-BI-22): a scope billed to a Suspended account signs nobody in and takes no sign-up.
        // The caller is told the app is unavailable, and nothing of billing. Only now, with the ID token
        // verified, and before anything of a sign-up is read, charged or spent — and before the limits,
        // whose refusal would be the owner-facing one.
        var suspended = scope.CustomerAccount?.Status == CustomerAccountStatuses.Suspended;

        if (googleUser is null)
        {
            if (suspended)
            {
                return output.WithError(CustomerAccountMessages.AppUnavailable);
            }

            // UC-25 step 6 (sign-up).
            var signUp = await SignUpAsync(payload, scope, command.InvitationCode, output, cancellationToken);

            if (signUp.googleUser is null)
            {
                return signUp.failure!;
            }

            googleUser = signUp.googleUser;
            createdGoogleUserId = googleUser.PublicId;
        }
        // NFR-20: an anonymised account is nobody's any more, and its Google subject is no longer
        // stored, so the lookup should never find one; this guards the day that assumption breaks.
        else if (googleUser.AnonymisedAt is not null)
        {
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }
        // NFR-24 (UC-44 step 4): processing is restricted, so the account may not authenticate for
        // anything but its subject's own rights over the record — the same subject-rights-only
        // token UC-11 issues a restricted person, for the same reason: without it nobody could lift
        // their own restriction (UC-45) once their earlier tokens had expired. Checked before
        // deletion, because a suspended subject keeps those rights until the record is anonymised.
        // Nothing is refreshed from the ID token first: that would be processing the record.
        else if (googleUser.ProcessingRestrictedAt is not null)
        {
            var rightsOnly = await tokenIssuer.IssueSubjectRightsOnlyAsync(
                googleUser.PublicId, (int)Roles.User, securityStamp: null);

            return output
                .WithData(new GoogleSignInCommandOutput
                {
                    Token = rightsOnly.Token,
                    ExpiresAt = rightsOnly.ExpiresAt,
                    EmailVerified = googleUser.EmailVerified,
                    ProcessingRestricted = true
                })
                .WithMessage(AuthMessages.SubjectRightsOnlySignIn);
        }
        // UC-25 step 7 (AF-25d, FR-GO-12): the account exists but has been logically deleted.
        else if (googleUser.IsDeleted)
        {
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }
        // AF-25k, for a returning Google User: after the checks above, as UC-11 answers AF-11j after its
        // own, so a restricted subject keeps their subject-rights-only token.
        else if (suspended)
        {
            return output.WithError(CustomerAccountMessages.AppUnavailable);
        }

        // FR-GO-19: the row was populated from the token at sign-up (FR-GO-09) and never touched
        // again, so a Google account verified after its first sign-in here kept a stale flag. The
        // token just verified is the fresher truth, so the column is brought back into line — a
        // no-op on a sign-up, where the two already agree by construction, and a no-op when the
        // token carries no email_verified claim at all.
        if (!await RefreshEmailVerifiedAsync(googleUser, payload))
        {
            // Deleted, restricted or anonymised since the checks above: answered as AF-25d answers a
            // deleted account. A restricted one gets its subject-rights-only token on the next attempt.
            return output.WithError(AuthMessages.GoogleAuthenticationFailed);
        }

        // UC-25 step 8 (FR-GO-04): the token claims the Google User's PublicId, the User role — a
        // Google account is never a ScopeAdmin or SystemAdmin — and the one scope it belongs to.
        // Internal bigint Ids never reach a token (NFR-15), and OwnedScopeIds is empty because
        // ownership is a ScopeAdmin concept. No security stamp (FR-AU-11): a Google User has no
        // credential here that could change, so there is nothing for one to revoke on.
        var token = await tokenIssuer.IssueAsync(new AuthTokenSubject(
            googleUser.PublicId,
            string.IsNullOrWhiteSpace(googleUser.Name) ? googleUser.Email : googleUser.Name,
            (int)Roles.User,
            scope.PublicId,
            [],
            SecurityStamp: null));

        return output
            .WithData(new GoogleSignInCommandOutput
            {
                // The stored flag, which the refresh above has already brought into line with the
                // token whenever the token had something to say. Reporting the row rather than the
                // claim keeps the response answerable when the claim is absent, without the
                // published field having to become nullable.
                Token = token.Token,
                ExpiresAt = token.ExpiresAt,
                EmailVerified = googleUser.EmailVerified,
                CreatedGoogleUserId = createdGoogleUserId
            })
            .WithMessage(AuthMessages.GoogleSignInSuccessful);
    }

    /// <summary>
    ///     FR-GO-19: writes the verified token's <c>email_verified</c> back to the stored row when
    ///     the two disagree, so a returning Google User's flag does not stay frozen at whatever it
    ///     was on their first sign-in. Nothing is written when they already agree, keeping the
    ///     ordinary sign-in path read-only, and nothing is written when the token carries no such
    ///     claim — silence is not an assertion that the address is unverified, so a caller whose
    ///     client asked for a token without the <c>email</c> scope keeps whatever is stored.
    /// </summary>
    /// <remarks>
    ///     The flag and <c>UpdatedAt</c> alone, by a targeted write made only while the account may
    ///     still sign in as the checks before it found it — not deleted, restricted or anonymised
    ///     (#205). A whole-row save of the copy read would write those back as read, reviving an
    ///     account deleted in between. <c>false</c> means the account changed in between, and the
    ///     sign-in is refused.
    /// </remarks>
    private async Task<bool> RefreshEmailVerifiedAsync(GoogleUser googleUser, GoogleIdTokenPayload payload)
    {
        if (payload.EmailVerified is not { } claimed || googleUser.EmailVerified == claimed)
        {
            return true;
        }

        return await atomicWrites.TryRefreshEmailVerifiedAsync(googleUser, claimed, DateTime.UtcNow);
    }

    /// <summary>
    ///     UC-25 step 6 (FR-GO-09): first sign-in with this Google account in this scope, so the
    ///     Google User is created from the verified claims (FR-GO-05) once Google vouches for the
    ///     address (AF-25f), the scope's registration mode admits it (FR-RI-23: AF-25h, AF-25i) and the
    ///     address is confirmed free (AF-25c) — in that order.
    /// </summary>
    /// <returns>
    ///     The created Google User, or the failure output to return instead. A tuple rather than an
    ///     exception because handlers in this project report failures on the
    ///     <see cref="DataOutput{T}" />.
    /// </returns>
    private async Task<(GoogleUser? googleUser, DataOutput<GoogleSignInCommandOutput?>? failure)>
        SignUpAsync(
            GoogleIdTokenPayload payload, Scope scope, string? invitationCode,
            DataOutput<GoogleSignInCommandOutput?> output, CancellationToken cancellationToken)
    {
        // AF-25a: a token issued without the `email` scope carries no address to create the account
        // from. Answered as an invalid token, before the address is read for anything, and first of
        // all so that a token with no address cannot ask what AF-25f or AF-25c would say about one.
        if (string.IsNullOrWhiteSpace(payload.Email))
        {
            return (null, output.WithError(AuthMessages.GoogleAuthenticationFailed));
        }

        // AF-25f (FR-GO-07): only an address Google vouches for may take a place in the scope. An
        // absent claim proves nothing, so it is refused with a false one. First, so that a token for
        // an unproven address cannot ask whether the address is taken, nor spend or charge a code.
        if (payload.EmailVerified is not true)
        {
            return (null, output.WithError(AuthMessages.GoogleEmailNotVerified));
        }

        // FR-RI-23: the scope's mode decides whether a sign-up needs a code. A blank code is no code,
        // as a sign-up form with the field left empty sends it. The mode is never Closed here, since
        // Google sign-in can't be on in a closed scope (FR-RI-03); were it, it would admit no sign-up
        // without a code and refuse any code, which is what Closed means.
        var now = DateTime.UtcNow;
        RegistrationInvitation? invitation = null;

        if (string.IsNullOrWhiteSpace(invitationCode))
        {
            // AF-25h: an invite-only scope asks for a code.
            if (!scope.RegistrationMode.OpensSelfRegistration())
            {
                return (null, output.WithError(AuthMessages.RegistrationByInvitationOnly));
            }
        }
        else
        {
            // AF-25i: a scope that takes no invitations refuses a code rather than ignoring it, which
            // would surprise someone who typed one; one that does checks it against the address
            // Google vouched for, charging a wrong address before answering (FR-RI-11). Before
            // AF-25c, so that only the holder of the code mailed to an address learns it is taken.
            // A code is not spent here: it is spent with the Google User it creates, or not at all.
            if (!scope.RegistrationMode.AcceptsInvitations())
            {
                return (null, output.WithError(AuthMessages.InvitationCodeInvalid));
            }

            (invitation, _) = await redemption.ClaimAsync(
                invitationCode, scope.Id, payload.Email, now, RegistrationInvitationKinds.ScopeUser);

            if (invitation is null)
            {
                return (null, output.WithError(AuthMessages.InvitationCodeInvalid));
            }
        }

        // FR-GO-05/06: every field comes from the verified token, and the row is bound to the one
        // scope the sign-in was initiated in. Name and picture are optional on the token — a caller
        // who granted only the email scope still gets an account, with the fields left empty. The
        // address is verified: AF-25f admitted nothing else.
        var newGoogleUser = new GoogleUser
        {
            GoogleId = payload.Subject,
            Name = payload.Name ?? string.Empty,
            Email = payload.Email,
            EmailVerified = true,
            ProfilePictureUrl = payload.PictureUrl,
            ScopeId = scope.Id
        };

        // NFR-23: recorded here as everywhere else. UC-25 creates an identity without any
        // administrator involved, so it is the path where an unrecorded basis would be easiest to
        // end up with and hardest to notice.
        LegalBasisRecorder.Record(newGoogleUser, scope, now);

        if (invitation is not null)
        {
            return await RedeemAsync(invitation, newGoogleUser, now, output, cancellationToken);
        }

        // AF-25c (FR-GO-07): the address must be free within the scope.
        if (await AddressTakenAsync(payload.Email, scope.Id, cancellationToken))
        {
            return (null, output.WithError(AuthMessages.EmailAlreadyExists));
        }

        // FR-BI-05: a billed scope at its limit takes no new Google User; those it has keep signing in.
        var refusal = await limits.CheckNewUserAsync(scope.Id, cancellationToken);

        if (refusal != LimitRefusal.None)
        {
            return (null, output.WithError(NewUserRefusal(refusal)));
        }

        // Every return before the commit rolls back.
        await using var transaction = await transactions.BeginAsync();

        // AF-25b, as the scope stands under its lock (#391): a deletion of the scope (UC-04, UC-05) holds that
        // lock while it marks or removes the members it found, and a Google User inserted beside it would be
        // missed. Deleted or gone since step 4 read it, the scope takes no sign-up.
        if (!await LockedScope.LockLiveAsync(locks, scopeReader, scope.Id, cancellationToken))
        {
            return (null, output.WithError(AuthMessages.GoogleSignInUnavailable));
        }

        var creation = await googleUserWriter.CreateAsync(newGoogleUser, cancellationToken);

        if (!creation.Success)
        {
            return (null, output.WithErrors(creation.Errors));
        }

        await transaction.CommitAsync();

        return (newGoogleUser, null);
    }

    /// <summary>
    ///     AF-25c (FR-GO-07): whether the address is held within the scope, considered jointly with the
    ///     scope's User persons. Two reads rather than one because the rule spans two tables — the
    ///     unique index on (scope_id, lower(email)) only covers the Google User half. Compared
    ///     case-insensitively (LOWER() in SQL), matching CreateUserCommandHandler.
    /// </summary>
    /// <remarks>
    ///     Logically deleted Google Users count as taking the address, deliberately and unlike the
    ///     person half. That index does not exclude them either, so a check that did would answer
    ///     "free" and then fail on the insert — a persistence error in place of AF-25c's 409, for a
    ///     caller who could never get past it. FR-GO-12 keeps a deleted row addressable rather than
    ///     erasing it, so the address it holds stays taken until UC-29 removes the row for good.
    /// </remarks>
    private async Task<bool> AddressTakenAsync(string address, long scopeId, CancellationToken cancellationToken)
    {
        var email = address.ToLowerInvariant();

        return await googleUserReader.Query()
                   .AnyAsync(x => x.ScopeId == scopeId && x.Email.ToLower() == email, cancellationToken) ||
               await personReader.Query().AnyAsync(person =>
                   !person.IsDeleted && person.Email.ToLower() == email &&
                   person.ScopeMembership != null && person.ScopeMembership.ScopeId == scopeId, cancellationToken);
    }

    /// <summary>
    ///     FR-RI-10, FR-RI-23: creates the Google User and spends the code for it in one transaction, so
    ///     the code is spent at most once and never without the account it made (NFR-27).
    /// </summary>
    /// <remarks>
    ///     AF-25c is checked inside the transaction, as UC-68 checks it, and the per-scope unique index
    ///     is the guard under concurrency: of two sign-ups racing one code — two Google accounts claiming
    ///     the one address — the second finds the address held or fails on the index once the first
    ///     commits, and <see cref="IInvitationRedemption" /> answers it as the spent code it then is
    ///     (AF-25i), never as a conflict over the account the code itself just created. An address held
    ///     while the code is still open is AF-25c's 409, the code not spent. The scope is read again first, under
    ///     the lock the redemption took before the invitation's row (#391): AF-25b for one deleted meanwhile.
    /// </remarks>
    private async Task<(GoogleUser? googleUser, DataOutput<GoogleSignInCommandOutput?>? failure)> RedeemAsync(
        RegistrationInvitation invitation, GoogleUser newGoogleUser, DateTime now,
        DataOutput<GoogleSignInCommandOutput?> output, CancellationToken cancellationToken)
    {
        // A store failure other than the unique index is answered as the repository reports it, as the
        // codeless path answers it; the transaction is rolled back all the same.
        DataOutput<long>? failedCreation = null;
        var limitRefusal = LimitRefusal.None;
        var scopeGone = false;

        var refusal = await redemption.RedeemAsync(invitation, newGoogleUser.Email, async _ =>
        {
            // AF-25b, as the scope stands under its lock, which the redemption holds by now (#391): deleted or
            // gone since step 4 read it, it takes no sign-up. Nothing is created and the code is not spent.
            if (!await LockedScope.IsLiveAsync(scopeReader, newGoogleUser.ScopeId, cancellationToken))
            {
                scopeGone = true;

                return (false, null, null);
            }

            if (await AddressTakenAsync(newGoogleUser.Email, newGoogleUser.ScopeId, cancellationToken))
            {
                return (false, null, null);
            }

            // FR-BI-05: refused, the code is not spent.
            limitRefusal = await limits.CheckNewUserAsync(newGoogleUser.ScopeId, cancellationToken);

            if (limitRefusal != LimitRefusal.None)
            {
                return (false, null, null);
            }

            var creation = await googleUserWriter.CreateAsync(newGoogleUser, cancellationToken);

            if (creation.Success)
            {
                return (true, null, newGoogleUser.PublicId);
            }

            if (!creation.Errors.Contains(RelationalErrors.UniqueViolationMessage))
            {
                failedCreation = creation;
            }

            return (false, null, null);
        }, now);

        if (failedCreation is not null)
        {
            return (null, output.WithErrors(failedCreation.Errors));
        }

        if (scopeGone)
        {
            return (null, output.WithError(AuthMessages.GoogleSignInUnavailable));
        }

        if (limitRefusal != LimitRefusal.None)
        {
            return (null, output.WithError(NewUserRefusal(limitRefusal)));
        }

        return refusal switch
        {
            null => (newGoogleUser, null),
            RedemptionFailures.AddressTaken => (null, output.WithError(AuthMessages.EmailAlreadyExists)),
            _ => (null, output.WithError(AuthMessages.InvitationCodeInvalid))
        };
    }

    /// <summary>
    ///     FR-BI-05's refusal of a sign-up, as an anonymous caller is told it: never why, except that a scope
    ///     suspended since AF-25k was checked answers as AF-25k does.
    /// </summary>
    private static string NewUserRefusal(LimitRefusal refusal) =>
        refusal == LimitRefusal.Suspended
            ? CustomerAccountMessages.AppUnavailable
            : AuthMessages.ScopeNotAcceptingAccounts;
}
