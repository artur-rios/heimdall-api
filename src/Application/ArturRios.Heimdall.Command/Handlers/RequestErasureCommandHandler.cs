using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RequestErasureCommand" /> (UC-42): re-authenticates the caller, records
///     their erasure request against their own record, lifts any restriction on processing they
///     had in place, and suspends the identity so the request takes effect immediately. The
///     anonymisation pass (NFR-20) completes it on the deadline. All failures are returned as
///     errors on the <see cref="DataOutput{T}" /> rather than thrown.
/// </summary>
/// <remarks>
///     <para>
///         <b>Why the subject is never named in the request.</b> The identity acted on is the one
///         the token names, always. There is no path parameter and no body field for it, so the
///         endpoint has no shape in which one identity could ask for another's erasure — a rule
///         enforced by the absence of the parameter rather than by a check that could be got wrong.
///     </para>
///     <para>
///         <b>Why re-authentication.</b> Erasure is irreversible, and a bearer token is not proof
///         that the person is present — one left open on a shared machine, or lifted from a log,
///         would otherwise be enough to destroy the account it belongs to. A person presents their
///         password; a Google User presents a fresh Google ID token, because they have no password.
///         A person's password is charged to their re-authentication budget (FR-AU-13) and refused
///         with the message every re-authentication shares; a Google User's token, which cannot be
///         guessed, is refused with <see cref="ErasureMessages.CredentialNotAccepted" />. Both are 401.
///     </para>
///     <para>
///         <b>Why the request is recorded before it can be carried out.</b> NFR-12 refuses to
///         suspend the last owner of a scope, and clearing that needs a human to transfer ownership
///         (UC-21). Refusing the request outright would be the wrong answer twice over: the subject
///         has exercised a right that does not depend on the scope's ownership arrangements, and
///         GDPR Art. 12(3)'s clock starts at the request whether or not anything blocks it. So the
///         request is always recorded and always starts the deadline; the block is recorded
///         alongside it, and the anonymisation pass carries the erasure out as soon as it clears.
///     </para>
///     <para>
///         <b>Why the request lifts a restriction.</b> A restricted record is kept out of the
///         anonymisation pass (NFR-24), so an erasure requested under a restriction would wait,
///         unerased, for as long as the restriction stood — and the statutory deadline would pass
///         meanwhile. Only the subject can impose a restriction (UC-44), and only the subject can
///         get here, credential in hand: asking to be erased is their later and more specific
///         instruction, and it supersedes their wish that the record be preserved. The lift is the
///         one UC-45 performs for a subject lifting their own — no Art. 18(3) notice, since they
///         are the person it would inform — and it is saved with the request, so neither can
///         happen without the other. The response and the audit trail both say it happened.
///     </para>
///     <para>
///         <b>Why the deadline is stored rather than derived.</b> The obligation attaches when the
///         request is made. Recomputing it from the current configuration on every read would let a
///         later change move an obligation that had already attached.
///     </para>
///     <para>
///         <b>Why the last System Admin is blocked too</b> (#203). NFR-32 keeps an active System Admin, and
///         suspending the last one would leave nobody able to create a scope, change a role or run the
///         retention tooling. The request is recorded and blocked exactly as the last owner's is, and the
///         anonymisation pass carries it out once another active System Admin exists.
///     </para>
///     <para>
///         <b>Why the block is decided under a lock</b> (#202, #203). The guards and the write they decide
///         run in one transaction holding the rows of the scopes the person owns and the System Admin set
///         (<see cref="IInvariantLocks" />), on the person as read under them (<see cref="LockedPerson" />),
///         as every writer that can take an owner or a System Admin out does. Otherwise two co-owners, or two administrators, asking at once would
///         each see the other still there, and both be suspended. The password is checked before the
///         transaction opens, so no lock waits on Argon2.
///     </para>
/// </remarks>
public class RequestErasureCommandHandler(
    IValidator<RequestErasureCommand> validator,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IGoogleIdTokenVerifier tokenVerifier,
    DataRetentionOptions retention,
    IAtomicWrites atomicWrites,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ICustomerScopeCascade customerCascade,
    IServerErrorExplainer serverErrors)
    : ICommandHandlerAsync<RequestErasureCommand, RequestErasureCommandOutput>
{
    public async Task<DataOutput<RequestErasureCommandOutput?>> HandleAsync(RequestErasureCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RequestErasureCommandOutput?>.New;

        // NFR-10: validate input shape.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // The person table first, then the Google User table — the same order UC-36 uses, and for
        // the same reason: the two identity tables are never joined, and a PublicId belongs to one
        // of them.
        //
        // The lookups include logically deleted identities so that a subject whose first request
        // suspended them is told AF-42c — the request they are repeating exists — rather than the
        // generic AF-42b. The endpoint admits such a caller because it is a data subject right; any
        // other deleted identity is refused with AF-42b once AF-42c has been ruled out.
        var person = await personReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ActingPersonId, cancellationToken);

        if (person is not null)
        {
            return person.ErasureRequestedAt is null && person.IsDeleted
                ? output.WithError(ErasureMessages.NotEligible)
                : await RequestForPersonAsync(output, command, person);
        }

        var googleUser = await googleUserReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ActingPersonId, cancellationToken);

        return googleUser is null || (googleUser.ErasureRequestedAt is null && googleUser.IsDeleted)
            ? output.WithError(ErasureMessages.NotEligible)
            : await RequestForGoogleUserAsync(output, command, googleUser);
    }

    private async Task<DataOutput<RequestErasureCommandOutput?>> RequestForPersonAsync(
        DataOutput<RequestErasureCommandOutput?> output, RequestErasureCommand command, Person person)
    {
        // AF-42g (FR-BI-18): a live subscription must be canceled first, so the provider cannot keep charging a
        // suspended person. Checked first, before the credential: nothing is recorded and nobody is suspended. Asked
        // again under the account's lock below, where it decides; this one keeps the answer from
        // depending on the password.
        if (await customerCascade.SubscriptionBlocksAsync(person.Id))
        {
            return output.WithError(CustomerAccountMessages.SubscriptionBlocksDeletion);
        }

        // AF-42c. Checked before the credential so a repeat request does not cost an Argon2id
        // derivation, and so the answer does not depend on getting the password right a second time.
        if (person.ErasureRequestedAt is not null)
        {
            return output.WithError(ErasureMessages.ErasureAlreadyRequested);
        }

        // AF-42a. The same derivation UC-11 performs, through the same gate, so this endpoint cannot
        // be used to exhaust the process's memory any more than login can (Threat Model TH-03). It
        // is therefore governed by NFR-18 rather than NFR-05, like every password-verifying
        // endpoint.
        //
        // FR-AU-13: charged to the re-authentication budget first, and refused with the message
        // every re-authentication shares. A paused budget still has the password compared, and
        // refuses whatever the result.
        var admitted = await ReauthenticationBudget.TryChargeAsync(atomicWrites, person);

        if (string.IsNullOrWhiteSpace(command.Password) ||
            !await PasswordHashGate.Shared.TextMatchesAsync(command.Password, person.PasswordHash, person.Salt) ||
            !admitted)
        {
            return output.WithError(AuthMessages.PasswordOrCodeIncorrect);
        }

        await ReauthenticationBudget.ClearAsync(atomicWrites, person);

        var requestedAt = DateTime.UtcNow;
        var dueAt = requestedAt + retention.SubjectErasureDeadline;

        var restrictionLifted = person.ProcessingRestrictedAt is not null;

        // The decision and the write under the locks of the person's scopes (#202): leaving this block
        // before the commit rolls back.
        await using var transaction = await transactions.BeginAsync();

        // The person as they stand under the locks (#202, #203): the guards decide on this.
        var locked = await LockedPerson.LockAsync(locks, personReader, person.Id);

        if (locked is null)
        {
            return output.WithError(ErasureMessages.NotEligible);
        }

        // AF-42g again, under the account's lock: a checkout completed since the check above refuses the
        // request as one completed before it would, and the rollback leaves nothing recorded.
        if (await customerCascade.SubscriptionBlocksUnderLockAsync(person.Id, permanent: false))
        {
            return output.WithError(CustomerAccountMessages.SubscriptionBlocksDeletion);
        }

        // AF-42d (NFR-12): a scope must keep an owner. Suspending the last one would leave it
        // ownerless, so the suspension waits — but the request and its deadline do not. AF-42e
        // (NFR-32): likewise the last active System Admin.
        var blockedReason =
            await LastScopeOwnerGuard.WouldStripLastUnbilledOwnerAsync(person.Id, locked.OwnedScopeIds, personReader)
                ? ErasureMessages.BlockedByLastScopeOwnership
                : locked.IsLiveSystemAdmin && await LastSystemAdminGuard.WouldLeaveNoneAsync(person.Id, personReader)
                    ? ErasureMessages.BlockedByLastSystemAdmin
                    : null;
        var blocked = blockedReason is not null;

        // The request, the lifted restriction, and the suspension or the reason it waits, as one
        // targeted write of those columns alone (#237). The restriction is lifted as UC-45 lifts a
        // subject's own, whether or not NFR-12 blocks the suspension (AF-42d): a blocked subject is then
        // neither restricted nor suspended, which lets them take part in the ownership transfer (UC-21)
        // that unblocks their own request. Made only while no request is recorded and the person is
        // live. A request recorded since the read refuses this one as AF-42c, and a deletion as AF-42b,
        // as either would have a moment earlier; the row is read again, past the tracked copy, to tell
        // which.
        if (!await atomicWrites.TryRecordErasureRequestAsync(person, requestedAt, dueAt, blockedReason))
        {
            var requestedSince = await personReader.Query()
                .Where(x => x.Id == person.Id)
                .Select(x => x.ErasureRequestedAt)
                .FirstOrDefaultAsync();

            return output.WithError(requestedSince is not null
                ? ErasureMessages.ErasureAlreadyRequested
                : ErasureMessages.NotEligible);
        }

        // Suspended now, so the billed scopes they alone own are soft-deleted with them (as UC-09's suspension). A
        // write of it that fails is answered as the failed write it is, and the rollback leaves no request recorded.
        // So is a scope of theirs committed since the locks, which the cascade writes nothing for: 503, and a retry
        // locks it with the others (#402).
        if (!blocked)
        {
            var cascade = await customerCascade.SuspendAsync(person.Id, requestedAt);

            if (cascade.Failed)
            {
                // A lost race is answered as an outage is, so the request's log line says which it was (#426).
                cascade.ExplainRace(serverErrors);

                return output.WithErrors(cascade.Errors);
            }
        }

        await transaction.CommitAsync();

        return Recorded(
            output, person.PublicId, requestedAt, dueAt, blocked, person.ErasureBlockedReason,
            restrictionLifted);
    }

    private async Task<DataOutput<RequestErasureCommandOutput?>> RequestForGoogleUserAsync(
        DataOutput<RequestErasureCommandOutput?> output, RequestErasureCommand command, GoogleUser googleUser)
    {
        // AF-42c.
        if (googleUser.ErasureRequestedAt is not null)
        {
            return output.WithError(ErasureMessages.ErasureAlreadyRequested);
        }

        // AF-42a. A Google User has no password, so the equivalent proof of presence is a token
        // Google minted for them just now. Verifying the signature is not enough on its own: the
        // subject claim has to name this very Google User, or any valid token for any Google account
        // would erase whichever account the bearer token happened to name.
        if (string.IsNullOrWhiteSpace(command.IdToken))
        {
            return output.WithError(ErasureMessages.CredentialNotAccepted);
        }

        var payload = await tokenVerifier.VerifyAsync(command.IdToken);

        if (payload is null || payload.Subject != googleUser.GoogleId)
        {
            return output.WithError(ErasureMessages.CredentialNotAccepted);
        }

        // FR-GO-21: the token is a proof of presence only once. A token already used — to sign in, or
        // to ask for this before — is refused as an invalid one is, before anything is written.
        if (!await atomicWrites.TryRecordGoogleIdTokenUseAsync(
                GoogleIdTokenUse.KeyOf(payload.TokenId, command.IdToken), payload.ExpiresAt ?? DateTime.UtcNow))
        {
            return output.WithError(ErasureMessages.CredentialNotAccepted);
        }

        var requestedAt = DateTime.UtcNow;
        var dueAt = requestedAt + retention.SubjectErasureDeadline;
        var restrictionLifted = googleUser.ProcessingRestrictedAt is not null;

        // The request, the lifted restriction — as UC-45 lifts a subject's own, with no notice owed —
        // and the suspension, as one targeted write of those columns alone (#205), made only while no
        // request is recorded and the Google User is live. Nothing can block a Google User's erasure:
        // FR-GO-04 makes them permanently User-equivalent, so they own no scope and NFR-12 has nothing
        // to protect. The suspension is immediate and deliberate: a subject who has asked to be erased
        // has withdrawn the basis the account operates on, and IsDeleted stops every path — sign-in
        // refuses it, and ActorLivenessFilter refuses an unexpired token. A request recorded since the
        // read refuses this one as AF-42c, and a deletion as AF-42b; the row is read again to tell which.
        if (!await atomicWrites.TryRecordErasureRequestAsync(googleUser, requestedAt, dueAt))
        {
            var requestedSince = await googleUserReader.Query()
                .Where(x => x.Id == googleUser.Id)
                .Select(x => x.ErasureRequestedAt)
                .FirstOrDefaultAsync();

            return output.WithError(requestedSince is not null
                ? ErasureMessages.ErasureAlreadyRequested
                : ErasureMessages.NotEligible);
        }

        return Recorded(
            output, googleUser.PublicId, requestedAt, dueAt, blocked: false, blockedReason: null, restrictionLifted);
    }

    private static DataOutput<RequestErasureCommandOutput?> Recorded(
        DataOutput<RequestErasureCommandOutput?> output,
        Guid id,
        DateTime requestedAt,
        DateTime dueAt,
        bool blocked,
        string? blockedReason,
        bool restrictionLifted) =>
        output
            .WithData(new RequestErasureCommandOutput
            {
                Id = id,
                RequestedAt = requestedAt,
                DueAt = dueAt,
                Blocked = blocked,
                BlockedReason = blockedReason,
                RestrictionLifted = restrictionLifted
            })
            .WithMessage(blocked ? ErasureMessages.ErasureRequestedButBlocked : ErasureMessages.ErasureRequested);
}
