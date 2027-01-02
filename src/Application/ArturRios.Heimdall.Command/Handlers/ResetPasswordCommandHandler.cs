using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="ResetPasswordCommand" /> (UC-13): finds the token UC-12 issued, refuses it
///     if it is unknown, if its account may no longer be acted on, or if it is expired or spent
///     (AF-13c/AF-13e/AF-13a/AF-13b, FR-PR-04, FR-PR-08), then re-hashes the new password under a
///     freshly generated salt and consumes the token (FR-PR-03).
/// </summary>
/// <remarks>
///     <para>
///         The token is the whole of the caller's claim — no email, no scope, no password is asked
///         for — so the four rejections are checked in the order UC-13's main flow states: exists,
///         its person may still be acted on (answered as "exists" fails), not expired, not used. The
///         token's own three are named separately, unlike UC-11's uniform 401, because there is no
///         account to enumerate here: the token is a 48-character random string, and a caller either
///         holds one that was mailed to them or holds nothing.
///     </para>
///     <para>
///         <b>The account is checked again when the link is followed</b> (AF-13e, FR-PR-08). UC-12
///         and UC-52 decide who a link is worth sending to (<see cref="PasswordRecoveryEligibility" />),
///         but a link lives for an hour, and the person can be restricted, deleted or anonymised, or
///         lose the scope they sign in through, while it waits in a mailbox. The same rule is run
///         at redemption, and a person it no longer admits is answered exactly as an unknown token is
///         (AF-13c), with nothing written: the token stays as it was, and a restricted record is
///         preserved as NFR-24 requires. The answer reveals nothing a caller holding a dead link did
///         not already have.
///     </para>
///     <para>
///         <b>The password is written by one conditional statement</b>
///         (<see cref="IAtomicWrites.TrySetPasswordAsync" />), not by saving the person read with
///         the token. The condition repeats the state checks against the row as it is at that moment
///         and requires the address the person was read with, so a restriction, a deletion or an
///         address change that lands between the check and the write wins (FR-PE-17), and a save of
///         the stale copy cannot put the old address back.
///     </para>
///     <para>
///         <b>The token is spent only with the write it unlocks</b> (#209). Spending it and writing the
///         password share one transaction (<see cref="IWriteTransactions" />): spending it first is what
///         lets only one of two requests carrying it go on, and the transaction is what stops a failed
///         write from taking the token with it, so the person can follow the same link again. A write
///         refused because the person changed is not a failure, and the token stays spent (FR-PR-08).
///     </para>
///     <para>
///         <b>The person's other links are retired by the same transaction</b> (#427). UC-12 issues a
///         token per request without retiring the last, so a person who asked twice holds two live
///         links. Once one of them has changed the password, the others are exactly what this use case
///         exists to expire: a way to change it again, from an inbox that may be the reason the reset
///         was needed. Nothing else ends them: a link carries no security stamp, and is refused only
///         when spent, expired or its person no longer eligible. So they are marked as used with the
///         password, or the password is not written at all: retired afterwards, in a transaction of
///         their own, they stayed live whenever that second step did not run, as after a commit the
///         database applied and reported as failed, whose retry is answered AF-13b and retires nothing.
///         Already-expired tokens are left alone. They are refused by AF-13a either way, and rewriting
///         them would only make a dead token report a different reason for being dead.
///     </para>
///     <para>
///         <b>The links first, by id, then the person</b> (#260, #383). The transaction writes several
///         of the person's links and the person's row, so it takes the links' locks in one statement,
///         in ascending id order, before its first write
///         (<see cref="IAtomicWrites.LockLivePasswordResetTokensAsync" />): the order of
///         <see cref="IScopeCascades" />. A hard delete of the person or of their scope, and the reset
///         another of their links makes, then wait at the first of them, holding nothing this reset
///         asks for next.
///     </para>
/// </remarks>
public class ResetPasswordCommandHandler(
    IValidator<ResetPasswordCommand> validator,
    IAsyncReadOnlyRepository<PasswordResetToken, long> tokenReader,
    IAtomicWrites atomicWrites,
    IWriteTransactions transactions)
    : ICommandHandlerAsync<ResetPasswordCommand, ResetPasswordCommandOutput>
{
    public async Task<DataOutput<ResetPasswordCommandOutput?>> HandleAsync(ResetPasswordCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ResetPasswordCommandOutput?>.New;

        // AF-13d: validate input shape (NFR-10).
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var now = DateTime.UtcNow;

        // UC-13 step 2. Matched by hash, because the token itself is not stored (TH-14): the
        // presented value is hashed the same way the issued one was and looked up against the unique
        // index on the digest. Still an exact, case-sensitive match — hashing preserves that, since
        // any difference in the input changes the digest.
        var presented = SingleUseTokenHash.Of(command.Token);

        // Both scope navigations are loaded: the eligibility rule reads them.
        var token = await tokenReader.Query()
            .Include(x => x.Person)
            .ThenInclude(person => person.ScopeMembership!)
            .ThenInclude(membership => membership.Scope)
            .Include(x => x.Person)
            .ThenInclude(person => person.ScopeOwnerships)
            .ThenInclude(ownership => ownership.Scope)
            .Include(x => x.Person)
            .ThenInclude(person => person.CustomerAccount)
            .FirstOrDefaultAsync(x => x.TokenHash == presented, cancellationToken);

        // AF-13c.
        if (token is null)
        {
            return output.WithError(AuthMessages.TokenInvalid);
        }

        // AF-13e (FR-PR-08): UC-12's rule, run again now the link is followed, and answered as
        // AF-13c whatever the reason, before the token's own state, so a link for an account that
        // may no longer be acted on says nothing more than an unknown one.
        if (PasswordRecoveryEligibility.Of(token.Person) != RecoveryEligibility.Eligible)
        {
            return output.WithError(AuthMessages.TokenInvalid);
        }

        // AF-13a.
        if (token.ExpiresAt <= now)
        {
            return output.WithError(AuthMessages.TokenExpired);
        }

        // AF-13b.
        if (token.Used)
        {
            return output.WithError(AuthMessages.TokenAlreadyUsed);
        }

        // UC-13 step 3 (FR-PR-03, FR-RO-04, NFR-02): a new random salt, not the person's existing
        // one, so the stored hash shares nothing with the one it replaces.
        var person = token.Person;

        var (newHash, newSalt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.NewPassword);

        // The token and the password it unlocks land together or not at all (#209). Opened after the
        // hash, so no row lock waits on Argon2.
        await using (var transaction = await transactions.BeginAsync())
        {
            // Every live link of the person, the one presented among them, locked by id before any is
            // written and before the person's row: the order every transaction takes them in (#383,
            // IScopeCascades). The statements below then wait for none of them.
            await atomicWrites.LockLivePasswordResetTokensAsync(token.PersonId, now);

            // UC-13 step 4, for the presented token, brought forward and made atomic: the token is
            // spent before the password changes, by a write only one request can win. Two requests
            // carrying the same token both pass the checks above; only one may set a password with it,
            // and the other is told what is now true — the token was used (AF-13b).
            if (!await atomicWrites.TryConsumePasswordResetTokenAsync(token, now))
            {
                return output.WithError(AuthMessages.TokenAlreadyUsed);
            }

            // UC-13 step 3 and FR-AU-11, in one conditional statement: the new hash and salt and a
            // fresh security stamp, which revokes every token issued under the old password — a reset
            // is the remedy for a password someone else may know. Written only while the person is
            // still as found above (FR-PR-08, FR-PE-17); otherwise one of the account changes AF-13e
            // refuses, or an address change, landed in between, the link is answered as AF-13e would
            // now answer it, and nothing about the person changes, the stamp included. One statement
            // also means no sign-in can read the new password beside the old stamp, so no second
            // rotation is needed.
            var written = await atomicWrites.TrySetPasswordAsync(person, newHash, newSalt, now);

            // UC-13 step 4, for every other link the person still holds: retired by the transaction
            // that wrote the password, so that no reset is kept without it (#427). Not when the write
            // was refused: no password changed, and the links are left to AF-13e, or were retired by
            // the address change that refused it (FR-PE-17).
            if (written)
            {
                await atomicWrites.RetireLivePasswordResetTokensAsync(token.PersonId, now);
            }

            // Committed whether or not the password was written: a write refused because the person
            // changed is an answer, not a failure, and the token stays spent (FR-PR-08). Only a write
            // that fails — an exception, here — leaves the transaction to roll back.
            await transaction.CommitAsync();

            if (!written)
            {
                return output.WithError(AuthMessages.TokenInvalid);
            }
        }

        // UC-13 step 5.
        return output
            .WithData(new ResetPasswordCommandOutput())
            .WithMessage(AuthMessages.PasswordResetSuccessful);
    }
}
