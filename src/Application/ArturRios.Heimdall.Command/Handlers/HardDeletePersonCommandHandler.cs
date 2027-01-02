using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="HardDeletePersonCommand" /> (UC-10): locates the person in any deletion state
///     (AF-10a), refuses a self-deletion (AF-10c), refuses to strip a scope of its last owner (AF-10b,
///     NFR-12) or the system of its last active System Admin (AF-10d, NFR-32), then permanently deletes
///     the applications the person owns (NFR-11), their password reset and email verification
///     tokens, their second factor and the owner invitations naming them, and finally the person — whose
///     <c>ON DELETE CASCADE</c> foreign keys remove the <c>SCOPE_USER</c>/<c>SCOPE_OWNER</c> join rows. The
///     response reports the totals of the removed applications and tokens, counted regardless of their
///     individual deletion state. A failure is returned as errors on the <see cref="DataOutput{T}" /> or, from a
///     set-based statement, thrown; either way nothing is kept.
/// </summary>
/// <remarks>
///     <para>
///         Before anything is removed, the person's <c>PublicId</c> is tombstoned
///         (<see cref="ErasedSubject" />, NFR-21, #195). Audit entries name their target by that bare id,
///         so once the row is gone the tombstone is the only evidence the retention pass and the database
///         have that those entries — this hard delete's own among them — name a person whose target must
///         be cleared. A retry writes it again without error.
///     </para>
///     <para>
///         <b>All or nothing</b> (#212). The tombstone, the dependents and the person are removed in one
///         <see cref="IWriteTransactions" /> transaction, committed only once the person is gone, so a
///         failure at any step leaves the person with every application and token they had, and no
///         tombstone for a live row.
///     </para>
///     <para>
///         <b>Under the locks of the person's scopes and of the System Admin set</b> (#202, #203). The
///         transaction opens before the guards and first locks the rows of the scopes the person owns, then
///         the System Admin set (<see cref="IInvariantLocks" />), and reads the person again under them
///         (<see cref="LockedPerson" />), as every writer that can take an owner or a System Admin out does,
///         so the guards' answers still hold when the person is deleted.
///     </para>
///     <para>
///         <b>Dependents before the person</b> (#260). Everything that references the person is written before
///         their row, in the order <see cref="IScopeCascades" /> states, the two-factor configuration, the owner
///         invitations naming them and the sender's name on the invitations they sent included: left to the
///         person's foreign keys, those would be reached after the person's row is locked, while the request
///         confirming that second factor, accepting that invitation or sending a new code holds its own row and
///         waits for the person's — each waiting on the other until PostgreSQL ends one.
///     </para>
///     <para>
///         <b>The invitations first, all at once.</b> The deletion reaches invitations by the person and, for
///         each billed scope that goes with them, by the scope, in several statements and through the person's
///         foreign keys. It locks every one of them in ascending id order before its first write
///         (<see cref="ICustomerScopeCascade.LockInvitationsAsync" />, <see cref="IScopeCascades" />), so it
///         holds none while it waits for another, which a scope's hard delete or an anonymisation that takes
///         the same rows may be holding.
///     </para>
/// </remarks>
public class HardDeletePersonCommandHandler(
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Person, long> personWriter,
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IAsyncRepository<Application, long> applicationWriter,
    IAsyncReadOnlyRepository<PasswordResetToken, long> passwordResetTokenReader,
    IAsyncRepository<PasswordResetToken, long> passwordResetTokenWriter,
    IAsyncReadOnlyRepository<EmailVerificationToken, long> emailVerificationTokenReader,
    IAsyncRepository<EmailVerificationToken, long> emailVerificationTokenWriter,
    IErasedSubjects erasedSubjects,
    IScopeCascades scopeCascades,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ICustomerScopeCascade customerCascade,
    IServerErrorExplainer serverErrors)
    : ICommandHandlerAsync<HardDeletePersonCommand, HardDeletePersonCommandOutput>
{
    public async Task<DataOutput<HardDeletePersonCommandOutput?>> HandleAsync(HardDeletePersonCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<HardDeletePersonCommandOutput?>.New;

        // AF-10a: the lookup omits an !IsDeleted filter — a logically deleted person is exactly what a
        // cleanup pass starts from, so it must still be hard-deletable.
        var person = await personReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.Id, cancellationToken);

        if (person is null)
        {
            return output.WithError(PersonMessages.PersonNotFound);
        }

        // AF-10c: nobody hard-deletes their own record, System Admin included, so one call cannot
        // permanently destroy the caller's own account. Checked before the last-owner guard, so a
        // caller targeting themselves gets the reason that applies to them.
        if (command.ActingPersonId == person.PublicId)
        {
            return output.WithError(PersonMessages.CannotDeleteSelf);
        }

        // UC-10 steps 3-8 land together or not at all (#212): leaving this block by any return or
        // exception before the commit rolls every one of them back.
        await using var transaction = await transactions.BeginAsync();

        // The person's scopes and the System Admin set, locked first, and the person read again under them
        // (#202, #203), so the guards below decide on what is still true when the person is deleted.
        var locked = await LockedPerson.LockAsync(locks, personReader, person.Id);

        if (locked is null)
        {
            return output.WithError(PersonMessages.PersonNotFound);
        }

        // AF-10f (FR-BI-18): a live subscription must be canceled first. Checked before anything is removed, under
        // the locks of every account the deletion writes.
        if (await customerCascade.SubscriptionBlocksUnderLockAsync(person.Id, permanent: true, cancellationToken))
        {
            return output.WithError(CustomerAccountMessages.SubscriptionBlocksDeletion);
        }

        // UC-10 step 3 (AF-10b, NFR-12). Unlike UC-09, this runs regardless of the person's own
        // deletion state: NFR-12 names hard-deleting the last owning person explicitly, and the guard
        // keeps every scope row backed by at least one SCOPE_OWNER row.
        // Billed scopes are not counted: the ones the person alone owns are deleted below.
        if (await LastScopeOwnerGuard.WouldStripLastUnbilledOwnerAsync(person.Id, locked.OwnedScopeIds, personReader))
        {
            return output.WithError(PersonMessages.ScopeWouldLoseLastOwner);
        }

        // AF-10d (NFR-32): nor may it leave the system without an active System Admin. Only a live one is
        // guarded: a logically deleted administrator is no longer one of the set.
        if (locked.IsLiveSystemAdmin && await LastSystemAdminGuard.WouldLeaveNoneAsync(person.Id, personReader))
        {
            return output.WithError(PersonMessages.WouldRemoveLastSystemAdmin);
        }

        // The invitations the deletion writes — the person's, and those of the billed scopes that go with them —
        // all of them and in id order, before its first write (#260, IScopeCascades). The deletion passes over
        // them several times, by scope and then by person, and a scope's hard delete or an anonymisation that
        // reached the same rows between two passes held one while this held another.
        await customerCascade.LockInvitationsAsync(person.Id, deletingThePerson: true);

        // The billed scopes they alone own, live or soft-deleted, are deleted before the person, and their
        // account deleted with its last scope or left holderless. A write of it that fails is answered as the
        // deletes below are. So is a scope of theirs committed since the locks, which the cascade deletes nothing
        // for: 503, and a retry locks it with the others (#402).
        var cascade = await customerCascade.FinishAsync(person.Id, DateTime.UtcNow);

        if (cascade.Failed)
        {
            // A lost race is answered as an outage is, so the request's log line says which it was (#426).
            cascade.ExplainRace(serverErrors);

            return output.WithErrors(cascade.Errors);
        }

        // UC-10 step 4 (NFR-21, #195): tombstone the id before anything irreversible happens, so the
        // trail's entries about this person can still be cleared once the row that said who they
        // were is gone.
        await erasedSubjects.RecordAsync(
        [
            new ErasedSubject
            {
                Id = person.PublicId,
                Kind = (int)ErasedSubjectKinds.Person,
                CreatedAt = DateTime.UtcNow
            }
        ]);

        // UC-10 steps 5-6: the dependents, counted regardless of individual deletion state.
        var applications = await applicationReader.Query()
            .Where(a => a.OwnerId == person.Id)
            .ToListAsync(cancellationToken);
        var passwordResetTokens = await passwordResetTokenReader.Query()
            .Where(t => t.PersonId == person.Id)
            .ToListAsync(cancellationToken);
        var emailVerificationTokens = await emailVerificationTokenReader.Query()
            .Where(t => t.PersonId == person.Id)
            .ToListAsync(cancellationToken);

        // What references the person goes before the person, in the one order every write takes these rows in
        // (IScopeCascades, #260). First the registration invitations they or their applications sent stop
        // naming them, which the foreign keys would otherwise do only once the application's or person's row
        // is locked.
        await scopeCascades.ForgetSentInvitationsAsync([person.Id], []);

        // Then the applications and the tokens. Each save removes its rows by id, as EF Core sends the commands of
        // one save: the order every write takes a person's links in (#383).
        var deleteErrors = (await DeleteAllAsync(applications, applicationWriter))
            .Concat(await DeleteAllAsync(passwordResetTokens, passwordResetTokenWriter))
            .Concat(await DeleteAllAsync(emailVerificationTokens, emailVerificationTokenWriter))
            .ToList();

        if (deleteErrors.Count > 0)
        {
            return output.WithErrors(deleteErrors);
        }

        // Then the rest: their two-factor configuration and the owner invitations naming them, which the person's
        // foreign keys would otherwise remove only once the person's row is locked. It finds the applications and
        // tokens above already gone.
        await scopeCascades.DeletePersonDependentsAsync([person.Id]);

        // UC-10 steps 7-8: delete the person; its ON DELETE CASCADE foreign keys clear the SCOPE_USER
        // or SCOPE_OWNER join rows.
        var personDelete = await personWriter.DeleteAsync(person, cancellationToken);

        if (!personDelete.Success)
        {
            return output.WithErrors(personDelete.Errors);
        }

        await transaction.CommitAsync();

        // UC-10 step 9.
        return output
            .WithData(new HardDeletePersonCommandOutput
            {
                Id = person.PublicId,
                DeletedApplicationCount = applications.Count,
                DeletedTokenCount = passwordResetTokens.Count + emailVerificationTokens.Count
            })
            .WithMessage(PersonMessages.PersonHardDeletedSuccessfully);
    }

    /// <summary>
    ///     Permanently removes every entity in <paramref name="dependents" /> by internal Id, or does
    ///     nothing when the set is empty. Returns any persistence errors, or an empty sequence on
    ///     success / no-op.
    /// </summary>
    private static async Task<IEnumerable<string>> DeleteAllAsync<T>(
        IReadOnlyCollection<T> dependents,
        IAsyncRepository<T, long> writer) where T : Entity<long>
    {
        if (dependents.Count == 0)
        {
            return [];
        }

        var result = await writer.DeleteRangeAsync(dependents.Select(dependent => dependent.Id));

        return result.Success ? [] : result.Errors;
    }
}
