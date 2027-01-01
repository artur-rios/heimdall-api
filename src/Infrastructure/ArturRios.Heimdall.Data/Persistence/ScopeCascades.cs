using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="IScopeCascades" /> on EF Core's <c>ExecuteUpdate</c> and <c>ExecuteDelete</c>: one
///     <c>UPDATE … WHERE NOT is_deleted</c> per kind of member for a logical delete, and
///     <c>DELETE … WHERE id = ANY(…)</c> per batch of ids for a hard one.
/// </summary>
/// <remarks>
///     <para>
///         Nothing in the context intercepts a save to stamp these rows: <c>UpdatedAt</c> and the
///         deletion columns were always set by the handler before a tracked save, and the one hook the
///         base context has — the concurrency stamp of a versioned entity — applies to none of these
///         types. So the statements set exactly what the tracked saves did. The database's own
///         triggers on these tables (the public-id guards) fire for set-based statements as for any
///         other.
///     </para>
///     <para>
///         A hard delete goes by the ids its caller tombstoned, not by the scope, so exactly the rows
///         with a tombstone are removed. Each statement carries at most <see cref="BatchSize" /> of
///         them, so neither a parameter nor a statement grows with the tenant.
///     </para>
///     <para>
///         <b>The write order</b> (<see cref="IScopeCascades" />, #260). Every method here writes its rows
///         top to bottom of that list, and a hard delete removes what references a person before the person:
///         the tokens, two-factor configuration and owner invitations their foreign keys' <c>ON DELETE
///         CASCADE</c> would otherwise reach after the person's row is locked, the opposite way round from the
///         request that redeems one of them. The join rows (<c>SCOPE_USER</c>, <c>SCOPE_OWNER</c>), an
///         application's credentials and a configuration's codes, which nothing locks before their parent,
///         still go by their foreign keys.
///     </para>
///     <para>
///         <b>The invitations</b> are locked ahead of all of that, by the caller and once for its whole
///         transaction (<see cref="LockInvitationsAsync" />): one <c>SELECT … ORDER BY id FOR UPDATE</c> a table,
///         over every invitation the deletes below and the foreign keys of the rows they remove will write.
///         The statements here that delete or clear invitations then find them held.
///     </para>
/// </remarks>
public sealed class ScopeCascades(AppDbContext context) : IScopeCascades
{
    /// <summary>How many ids one hard-delete statement carries.</summary>
    public const int BatchSize = 2000;

    public async Task MarkMembersDeletedAsync(long scopeId, DateTime at)
    {
        const int administrative = (int)DeletionKinds.Administrative;

        // The write order (IScopeCascades): applications, then Google Users, then persons. A hard delete of
        // one of the persons takes their applications first too, so neither waits holding what the other needs.
        await context.Applications
            .Where(x => x.ScopeId == scopeId && !x.IsDeleted)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsDeleted, true)
                .SetProperty(x => x.UpdatedAt, at));

        await context.GoogleUsers
            .Where(x => x.ScopeId == scopeId && !x.IsDeleted)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsDeleted, true)
                .SetProperty(x => x.DeletedAt, at)
                .SetProperty(x => x.DeletionKind, administrative)
                .SetProperty(x => x.UpdatedAt, at));

        await context.Persons
            .Where(x => !x.IsDeleted && context.ScopeUsers.Any(member => member.PersonId == x.Id && member.ScopeId == scopeId))
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsDeleted, true)
                .SetProperty(x => x.DeletedAt, at)
                .SetProperty(x => x.DeletionKind, administrative)
                .SetProperty(x => x.UpdatedAt, at));
    }

    public async Task DeleteMembersAsync(ScopeMemberIds members)
    {
        var scopeId = members.ScopeId;

        // The write order (IScopeCascades), top to bottom. What a confirmation, a redemption or the issue of a new
        // code holds before it inserts into the scope goes first, ahead of the applications whose delete clears
        // their name from the invitations they sent.
        // The pending registrations are locked in ascending id order first (#392): the delete follows the table,
        // while a confirmation, which removes its address's other registrations, deletes several in one save, by
        // id.
        await LockInIdOrderAsync<PendingRegistration>(nameof(PendingRegistration.ScopeId), [scopeId]);
        await context.PendingRegistrations.Where(x => x.ScopeId == scopeId).ExecuteDeleteAsync();
        await context.RegistrationInvitations.Where(x => x.ScopeId == scopeId).ExecuteDeleteAsync();
        await ForgetSentInvitationsAsync(members.PersonIds, members.ApplicationIds);

        await DeleteInBatchesAsync(context.Applications, members.ApplicationIds);
        await DeletePersonDependentsAsync(members.PersonIds);
        await context.ScopeOwnerInvitations.Where(x => x.ScopeId == scopeId).ExecuteDeleteAsync();
        await DeleteInBatchesAsync(context.GoogleUsers, members.GoogleUserIds);
        await DeleteInBatchesAsync(context.Persons, members.PersonIds);
    }

    public async Task ForgetSentInvitationsAsync(
        IReadOnlyCollection<long> personIds, IReadOnlyCollection<long> applicationIds)
    {
        var batches = personIds.Chunk(BatchSize).ToList();

        foreach (var batch in batches)
        {
            await context.RegistrationInvitations
                .Where(x => x.InvitedByPersonId != null && batch.Contains(x.InvitedByPersonId.Value))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.InvitedByPersonId, (long?)null));
        }

        foreach (var batch in batches)
        {
            await context.RegistrationInvitations
                .Where(x => x.InvitedByApplicationId != null && context.Applications.Any(application =>
                    application.Id == x.InvitedByApplicationId && batch.Contains(application.OwnerId)))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.InvitedByApplicationId, (long?)null));
        }

        foreach (var batch in applicationIds.Chunk(BatchSize))
        {
            await context.RegistrationInvitations
                .Where(x => x.InvitedByApplicationId != null && batch.Contains(x.InvitedByApplicationId.Value))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.InvitedByApplicationId, (long?)null));
        }
    }

    public async Task DeletePersonDependentsAsync(IReadOnlyCollection<long> personIds)
    {
        // A kind of row at a time across every batch, not a batch at a time across every kind, so the whole
        // call takes its rows in the write order (IScopeCascades) however many persons it is given.
        var batches = personIds.Chunk(BatchSize).ToList();

        foreach (var batch in batches)
        {
            await context.Applications.Where(x => batch.Contains(x.OwnerId)).ExecuteDeleteAsync();
        }

        // The links are locked in ascending id order first (#383): the delete follows the table, which does not
        // keep its rows in the order of their ids, while the redemption of one retires the person's others by id.
        foreach (var batch in batches)
        {
            await LockInIdOrderAsync<PasswordResetToken>(nameof(PasswordResetToken.PersonId), batch);
            await context.PasswordResetTokens.Where(x => batch.Contains(x.PersonId)).ExecuteDeleteAsync();
        }

        foreach (var batch in batches)
        {
            await LockInIdOrderAsync<EmailVerificationToken>(nameof(EmailVerificationToken.PersonId), batch);
            await context.EmailVerificationTokens.Where(x => batch.Contains(x.PersonId)).ExecuteDeleteAsync();
        }

        // The configuration alone: its email and recovery codes go with it, by their foreign keys, as they do
        // when two-factor is disabled (UC-39). A confirmation takes the configuration's row before it spends a
        // code (UC-37), so the two meet at the configuration.
        foreach (var batch in batches)
        {
            await context.TwoFactorAuths.Where(x => batch.Contains(x.PersonId)).ExecuteDeleteAsync();
        }

        foreach (var batch in batches)
        {
            await context.ScopeOwnerInvitations.Where(x => batch.Contains(x.InviteePersonId)).ExecuteDeleteAsync();
        }
    }

    public async Task LockInvitationsAsync(
        IReadOnlyCollection<long> scopeIds, IReadOnlyCollection<long> personIds,
        IReadOnlyCollection<long> applicationIds)
    {
        if (scopeIds.Count == 0 && personIds.Count == 0 && applicationIds.Count == 0)
        {
            return;
        }

        // The table and column names come from the model, never from input; the ids stay parameters.
        var names = new IdOrderedRowLocks.Names(context);
        object[] parameters = [scopeIds.ToArray(), personIds.ToArray(), applicationIds.ToArray()];

        // The scopes' members: the persons DeleteMembersAsync is given, which the scopes' locks keep as they are.
        var members =
            $"SELECT {names.Column<ScopeUser>(nameof(ScopeUser.PersonId))} FROM {names.Table<ScopeUser>()} " +
            $"WHERE {names.Column<ScopeUser>(nameof(ScopeUser.ScopeId))} = ANY({{0}})";

        // The applications that go with the scopes or with the persons: their delete clears the sender's name.
        var owner = names.Column<Application>(nameof(Application.OwnerId));
        var applications =
            $"SELECT {names.Column<Application>(nameof(Application.Id))} FROM {names.Table<Application>()} " +
            $"WHERE {names.Column<Application>(nameof(Application.ScopeId))} = ANY({{0}}) " +
            $"OR {owner} = ANY({{1}}) OR {owner} IN ({members})";

        // Registration invitations, then scope owner invitations: every transaction takes the two tables in that
        // order, as the write order lists them.
        var target = names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.ScopeId));
        var sender = names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.InvitedByPersonId));
        var sendingApplication =
            names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.InvitedByApplicationId));

        await IdOrderedRowLocks.TakeAsync<RegistrationInvitation>(
            context,
            $"{target} = ANY({{0}}) OR {sender} = ANY({{1}}) OR {sender} IN ({members}) " +
            $"OR {sendingApplication} = ANY({{2}}) OR {sendingApplication} IN ({applications})",
            parameters);

        // An application sends no owner invitation and is sent none.
        if (scopeIds.Count == 0 && personIds.Count == 0)
        {
            return;
        }

        var scope = names.Column<ScopeOwnerInvitation>(nameof(ScopeOwnerInvitation.ScopeId));
        var invitee = names.Column<ScopeOwnerInvitation>(nameof(ScopeOwnerInvitation.InviteePersonId));
        var inviter = names.Column<ScopeOwnerInvitation>(nameof(ScopeOwnerInvitation.InvitedByPersonId));

        await IdOrderedRowLocks.TakeAsync<ScopeOwnerInvitation>(
            context,
            $"{scope} = ANY({{0}}) OR {invitee} = ANY({{1}}) OR {inviter} = ANY({{1}}) " +
            $"OR {invitee} IN ({members}) OR {inviter} IN ({members})",
            parameters[..2]);
    }

    /// <summary>
    ///     Locks the rows of <typeparamref name="T" /> whose <paramref name="ownerProperty" /> — the person or the
    ///     scope they belong to — is one of <paramref name="ownerIds" />, in ascending id order and in one
    ///     statement (<see cref="IdOrderedRowLocks" />, the lock a delete takes): the order every
    ///     transaction takes several of a person's links, or of a scope's pending registrations, in
    ///     (<see cref="IScopeCascades" />, #383, #392). The statement that then deletes them finds them all held,
    ///     in whatever order it scans.
    /// </summary>
    private Task LockInIdOrderAsync<T>(string ownerProperty, long[] ownerIds) where T : Entity<long>
    {
        // The column name comes from the model, never from input; the ids stay a parameter.
        var owner = new IdOrderedRowLocks.Names(context).Column<T>(ownerProperty);

        return IdOrderedRowLocks.TakeAsync<T>(context, $"{owner} = ANY({{0}})", ownerIds);
    }

    private static async Task DeleteInBatchesAsync<T>(DbSet<T> set, IReadOnlyCollection<long> ids)
        where T : Entity<long>
    {
        foreach (var batch in ids.Chunk(BatchSize))
        {
            await set.Where(x => batch.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }
}
