using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RegenerateRecoveryCodesCommand" /> (UC-40, FR-2F-12): loads the caller's
///     active <see cref="TwoFactorAuth" /> row (AF-40a), verifies the submitted second factor through
///     the same <see cref="ITwoFactorFactorVerifier" /> <c>VerifyTwoFactorAuthCommandHandler</c>
///     (UC-38) and <c>DisableTwoFactorAuthCommandHandler</c> (UC-39) use (AF-40b), and — only once
///     that check passes — permanently removes every existing recovery code row for the
///     configuration, including any still unused, and issues ten fresh ones through
///     <see cref="RecoveryCodes" />, as <c>ConfirmTwoFactorAuthCommandHandler</c> (UC-37) does.
/// </summary>
/// <remarks>
///     Per the Use Case Specification Document's closing note on UC-40: regeneration replaces the
///     whole set at once rather than topping up the used ones back to ten — a partial refill would
///     leave old, already-distributed codes valid alongside new ones, defeating the point of rotating
///     them. The matched row the verifier returns (an email code or a recovery code) never needs
///     marking used here — every existing recovery code is about to be deleted regardless, and an
///     email code that authorized a regeneration carries no further significance once the request
///     succeeds.
///     <para>
///         <b>One transaction, the configuration's row first</b> (#392). The replacements are inserted, in a
///         single <see cref="IAsyncRepository{T, TKey}.CreateRangeAsync" /> rather than ten inserts, and the
///         old set is deleted in one <see cref="IWriteTransactions" /> transaction, so a failure of either
///         leaves the account with the set the caller already holds — the state it was in before the
///         request, which is the only safe direction to fail in for a credential of last resort. The
///         transaction first takes the configuration's row lock
///         (<see cref="IAtomicWrites.LockTwoFactorAuthAsync" />), as the confirmation that issues the first
///         set does (UC-37): a recovery code follows its configuration, so whoever writes several takes the
///         configuration first (<see cref="IScopeCascades" />). The save that deletes the old codes takes
///         them by id, and a delete of the configuration — two-factor disabled (UC-39), the person or
///         their scope hard-deleted (UC-10, UC-05) — takes them through its foreign key, as the table
///         stores them. Without the lock each could hold one code and wait for the other until PostgreSQL
///         ended one of them; with it they meet at the configuration, and the one that waits holds no code.
///         The old set is read under the lock, so of two regenerations at once the second replaces the
///         first's codes too. The person's row is written before the transaction opens, each write on its
///         own, so nothing of the person is held while it waits.
///     </para>
///     <para>
///         A missing, wrong or already-spent factor answers the one re-authentication refusal
///         (<c>AuthMessages.PasswordOrCodeIncorrect</c>, 401), and every attempt is charged to the
///         account's re-authentication budget (<see cref="ReauthenticationBudget" />, FR-AU-13).
///     </para>
/// </remarks>
public class RegenerateRecoveryCodesCommandHandler(
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<TwoFactorAuth, long> twoFactorReader,
    IAsyncReadOnlyRepository<TwoFactorRecoveryCode, long> recoveryCodeReader,
    IAsyncRepository<TwoFactorRecoveryCode, long> recoveryCodeWriter,
    IAtomicWrites atomicWrites,
    ITwoFactorFactorVerifier factorVerifier,
    IWriteTransactions transactions)
    : ICommandHandlerAsync<RegenerateRecoveryCodesCommand, RegenerateRecoveryCodesCommandOutput>
{
    public async Task<DataOutput<RegenerateRecoveryCodesCommandOutput?>> HandleAsync(
        RegenerateRecoveryCodesCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RegenerateRecoveryCodesCommandOutput?>.New;

        var person = await personReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ActingPersonId && !x.IsDeleted, cancellationToken);

        var twoFactorAuth = person is null
            ? null
            : await twoFactorReader.Query()
                .FirstOrDefaultAsync(x => x.PersonId == person.Id && x.IsActive, cancellationToken);

        // AF-40a: nothing to regenerate — whether because two-factor was never activated, or because
        // the caller could not be resolved as a live person at all (a Google User, or a bearer token
        // naming a person since hard deleted), neither of which could ever hold an active row.
        if (person is null || twoFactorAuth is null)
        {
            return output.WithError(TwoFactorMessages.NotActive);
        }

        // FR-AU-13: charged to the re-authentication budget before the factor is compared. A paused
        // budget still has it compared, and refuses whatever the result.
        var admitted = await ReauthenticationBudget.TryChargeAsync(atomicWrites, person);

        // UC-40 step 2 (AF-40b): the same second-factor check UC-38 and UC-39 make, refused as every
        // re-authentication is.
        var verification = await factorVerifier.VerifyAsync(twoFactorAuth, command.Code, command.RecoveryCode);

        if (!verification.Matched || !admitted)
        {
            return output.WithError(AuthMessages.PasswordOrCodeIncorrect);
        }

        // An email code is single-use wherever it is accepted (FR-2F-03): the one that authorized
        // this regeneration is retired as UC-38 retires the one that completes a login, rather than
        // staying redeemable there for the rest of its ten minutes. A recovery code is spent too,
        // although its whole set is replaced below: spending it is what lets only one of two
        // simultaneous regenerations — or a regeneration and a login — use it. Both are spent before
        // anything is written, by writes only one request can win.
        if (verification.ConsumedEmailCode is { } consumedEmailCode &&
            !await atomicWrites.TryConsumeEmailCodeAsync(consumedEmailCode))
        {
            return output.WithError(AuthMessages.PasswordOrCodeIncorrect);
        }

        if (verification.ConsumedRecoveryCode is { } consumedRecoveryCode &&
            !await atomicWrites.TryConsumeRecoveryCodeAsync(consumedRecoveryCode, DateTime.UtcNow))
        {
            return output.WithError(AuthMessages.PasswordOrCodeIncorrect);
        }

        await ReauthenticationBudget.ClearAsync(atomicWrites, person);

        // FR-AU-11: a new set of recovery codes is a new second factor, and revokes every token issued
        // before it, the caller's own included — the codes are usually regenerated because the old
        // set may be known to someone else. Before the writes that replace them, as everywhere.
        await atomicWrites.RotateSecurityStampAsync(person);

        // UC-40 steps 4-5 (FR-2F-12, FR-2F-20): ten fresh recovery codes, hashed at rest, returned
        // once. Always the current shape, so regenerating is also how a set issued before it is replaced.
        var recoveryCodes = RecoveryCodes.Issue();

        // The new set and the removal of the old one land together or not at all: leaving the transaction by
        // any return or exception before the commit rolls both back, and the caller's old codes stay.
        await using (var transaction = await transactions.BeginAsync())
        {
            // The configuration's row first (#392): a delete of the configuration takes it and then its codes,
            // as the table stores them, and the save below takes the old codes by id. Under this lock the two
            // meet here, not at two codes each took the other way round (IScopeCascades).
            await atomicWrites.LockTwoFactorAuthAsync(twoFactorAuth);

            // UC-40 step 3: the rows this call replaces, read under the lock and before anything is written.
            // Taking the set first means a run that failed partway through before the two writes shared a
            // transaction — leaving rows behind — has those rows swept up here too.
            var supersededRecoveryCodeIds = await recoveryCodeReader.Query()
                .Where(x => x.TwoFactorAuthId == twoFactorAuth.Id)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);

            var creation = await recoveryCodeWriter.CreateRangeAsync(recoveryCodes.Select(recoveryCode =>
                new TwoFactorRecoveryCode
                {
                    TwoFactorAuthId = twoFactorAuth.Id,
                    CodeHash = recoveryCode.CodeHash,
                    Used = false
                }), cancellationToken);

            if (!creation.Success)
            {
                return output.WithErrors(creation.Errors);
            }

            if (supersededRecoveryCodeIds.Count > 0)
            {
                var deletion = await recoveryCodeWriter.DeleteRangeAsync(supersededRecoveryCodeIds, cancellationToken);

                if (!deletion.Success)
                {
                    return output.WithErrors(deletion.Errors);
                }
            }

            await transaction.CommitAsync();
        }

        return output
            .WithData(new RegenerateRecoveryCodesCommandOutput
            {
                RecoveryCodes = [.. recoveryCodes.Select(issued => issued.Code)]
            })
            .WithMessage(TwoFactorMessages.RecoveryCodesRegenerated);
    }
}
