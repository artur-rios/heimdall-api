using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="IRegistrationInvitations" /> on PostgreSQL. Every write that ends or charges an invitation is an
///     <c>ExecuteUpdate</c> whose condition is <see cref="RegistrationInvitation.OpenAt" />; under READ COMMITTED a
///     racing write that waits on the row re-reads it and finds the condition false, so it writes nothing.
/// </summary>
/// <remarks>
///     <para>
///         Opening spans two statements — revoke the address's earlier code, insert the new one — so it is a
///         transaction, as <see cref="ScopeOwnerInvitations" />' acceptance is. Two simultaneous opens of one
///         address both find nothing to revoke; the partial unique index then refuses the second insert, and that
///         open is retried once, when it finds the first one committed and revokes it.
///     </para>
///     <para>
///         Those writes take one invitation each. The anonymisation's take several, so each of its two methods
///         is a transaction that first locks its invitations in ascending id order
///         (<see cref="IdOrderedRowLocks" />), the one order every transaction takes several invitations in
///         (<see cref="IScopeCascades" />).
///     </para>
/// </remarks>
public sealed class RegistrationInvitations(AppDbContext context) : IRegistrationInvitations
{
    public async Task<RegistrationInvitation> OpenAsync(
        long? scopeId, string email, string codeHash, long? invitedByPersonId, DateTime now, DateTime expiresAt,
        RegistrationInvitationKinds kind, long? complimentaryPlanId = null, DateTime? complimentaryUntil = null,
        long? invitedByApplicationId = null,
        RegistrationInvitationDeliveries delivery = RegistrationInvitationDeliveries.Email)
    {
        RegistrationInvitation New() => new()
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Kind = kind,
            ComplimentaryPlanId = complimentaryPlanId,
            ComplimentaryUntil = complimentaryUntil,
            Email = email,
            CodeHash = codeHash,
            InvitedByPersonId = invitedByPersonId,
            InvitedByApplicationId = invitedByApplicationId,
            Delivery = delivery,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

        try
        {
            return await OpenOnceAsync(New(), now);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            return await OpenOnceAsync(New(), now);
        }
    }

    public Task<RegistrationInvitation?> FindByHashAsync(string codeHash) =>
        context.RegistrationInvitations.AsNoTracking().FirstOrDefaultAsync(x => x.CodeHash == codeHash);

    public async Task<bool> TryRevokeAsync(RegistrationInvitation invitation, DateTime now)
    {
        var revoked = await context.RegistrationInvitations
            .Where(x => x.Id == invitation.Id)
            .Where(RegistrationInvitation.OpenAt(now))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAt, now)) == 1;

        if (revoked)
        {
            Record(invitation, x => x.RevokedAt = now, nameof(RegistrationInvitation.RevokedAt));
        }

        return revoked;
    }

    public async Task<bool> TryChargeWrongAddressAsync(RegistrationInvitation invitation, DateTime now)
    {
        var charged = await context.RegistrationInvitations
            .Where(x => x.Id == invitation.Id)
            .Where(RegistrationInvitation.OpenAt(now))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.FailedAttempts, x => x.FailedAttempts + 1)) == 1;

        if (charged)
        {
            // The count this write made is at least one more than the caller read; a racing charge may have
            // landed first, and the row, not this instance, is the record.
            Record(invitation, x => x.FailedAttempts++, nameof(RegistrationInvitation.FailedAttempts));
        }

        return charged;
    }

    public async Task LockAsync(RegistrationInvitation invitation)
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "An invitation's lock is taken inside the redemption's transaction; outside one it ends with its statement.");
        }

        // The table and column names come from the model, never from input; the id stays a parameter. FOR NO KEY
        // UPDATE is the lock the spend's UPDATE takes, so nothing waits here that would not wait there.
        var invitationType = context.Model.FindEntityType(typeof(RegistrationInvitation))!;
        var table = invitationType.GetSchemaQualifiedTableName();
        var id = invitationType.FindProperty(nameof(RegistrationInvitation.Id))!.GetColumnName();

        var sql = $"SELECT 1 FROM {table} WHERE {id} = {{0}} FOR NO KEY UPDATE";
        await context.Database.ExecuteSqlRawAsync(sql, invitation.Id);
    }

    public async Task<bool> TrySpendAsync(
        RegistrationInvitation invitation, string email, DateTime now, Guid? personPublicId, Guid? googleUserPublicId)
    {
        var address = email.ToLowerInvariant();

        var spent = await context.RegistrationInvitations
            .Where(x => x.Id == invitation.Id && x.Email.ToLower() == address)
            .Where(RegistrationInvitation.OpenAt(now))
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.UsedAt, now)
                .SetProperty(x => x.RegisteredPersonPublicId, personPublicId)
                .SetProperty(x => x.RegisteredGoogleUserPublicId, googleUserPublicId)) == 1;

        if (spent)
        {
            Record(invitation, x =>
                {
                    x.UsedAt = now;
                    x.RegisteredPersonPublicId = personPublicId;
                    x.RegisteredGoogleUserPublicId = googleUserPublicId;
                },
                nameof(RegistrationInvitation.UsedAt), nameof(RegistrationInvitation.RegisteredPersonPublicId),
                nameof(RegistrationInvitation.RegisteredGoogleUserPublicId));
        }

        return spent;
    }

    public async Task ForgetPersonsAsync(IReadOnlyCollection<long> personIds)
    {
        if (personIds.Count == 0)
        {
            return;
        }

        var ids = personIds.ToArray();

        // The table and column names come from the model, never from input; the ids stay a parameter.
        var names = new IdOrderedRowLocks.Names(context);
        var sender = names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.InvitedByPersonId));
        var registered = names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.RegisteredPersonPublicId));
        var registrantIds =
            $"SELECT {names.Column<Person>(nameof(Person.PublicId))} FROM {names.Table<Person>()} " +
            $"WHERE {names.Column<Person>(nameof(Person.Id))} = ANY({{0}})";

        await InOneTransactionAsync(async () =>
        {
            // Both statements' invitations, locked in ascending id order before either writes one (IScopeCascades).
            await IdOrderedRowLocks.TakeAsync<RegistrationInvitation>(
                context, $"{sender} = ANY({{0}}) OR {registered} IN ({registrantIds})", ids);

            await context.RegistrationInvitations
                .Where(x => x.InvitedByPersonId != null && ids.Contains(x.InvitedByPersonId.Value))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.InvitedByPersonId, (long?)null));

            // The invitation names its registrant by public id, which anonymisation keeps; one statement, with the
            // persons' public ids as a subquery.
            var registrants = context.Persons.Where(person => ids.Contains(person.Id)).Select(person => person.PublicId);

            await context.RegistrationInvitations
                .Where(x => x.RegisteredPersonPublicId != null && registrants.Contains(x.RegisteredPersonPublicId.Value))
                .ExecuteDeleteAsync();
        });
    }

    public async Task ForgetGoogleUsersAsync(IReadOnlyCollection<long> googleUserIds)
    {
        if (googleUserIds.Count == 0)
        {
            return;
        }

        var ids = googleUserIds.ToArray();

        // The table and column names come from the model, never from input; the ids stay a parameter.
        var names = new IdOrderedRowLocks.Names(context);
        var registered =
            names.Column<RegistrationInvitation>(nameof(RegistrationInvitation.RegisteredGoogleUserPublicId));
        var registrantIds =
            $"SELECT {names.Column<GoogleUser>(nameof(GoogleUser.PublicId))} FROM {names.Table<GoogleUser>()} " +
            $"WHERE {names.Column<GoogleUser>(nameof(GoogleUser.Id))} = ANY({{0}})";

        await InOneTransactionAsync(async () =>
        {
            // The invitations the delete takes, locked in ascending id order first (IScopeCascades): one statement
            // takes several rows too, as its plan reaches them.
            await IdOrderedRowLocks.TakeAsync<RegistrationInvitation>(
                context, $"{registered} IN ({registrantIds})", ids);

            var registrants = context.GoogleUsers
                .Where(googleUser => ids.Contains(googleUser.Id))
                .Select(googleUser => googleUser.PublicId);

            await context.RegistrationInvitations
                .Where(x => x.RegisteredGoogleUserPublicId != null &&
                            registrants.Contains(x.RegisteredGoogleUserPublicId.Value))
                .ExecuteDeleteAsync();
        });
    }

    /// <summary>
    ///     Runs an anonymisation's statements in a transaction of their own, as
    ///     <see cref="ScopeOwnerInvitations.ForgetPersonsAsync" /> runs its two: the id-ordered lock they start
    ///     with is held until the last of them has written.
    /// </summary>
    private async Task InOneTransactionAsync(Func<Task> statements)
    {
        var strategy = context.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();

            await statements();
            await transaction.CommitClassifiedAsync();
        });
    }

    private async Task<RegistrationInvitation> OpenOnceAsync(RegistrationInvitation invitation, DateTime now)
    {
        var scopeId = invitation.ScopeId;
        var address = invitation.Email.ToLowerInvariant();
        var strategy = context.Database.CreateExecutionStrategy();

        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync();

                // FR-RI-08: the earlier code stops working in the write that stores the new one. An expired or
                // exhausted row still holds the address's slot in the partial unique index, so it is revoked too;
                // its listed status stays Expired or Exhausted (StatusAt).
                await context.RegistrationInvitations
                    .Where(x => x.ScopeId == scopeId && x.Email.ToLower() == address &&
                                x.UsedAt == null && x.RevokedAt == null)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAt, now));

                context.RegistrationInvitations.Add(invitation);
                await context.SaveChangesAsync();
                await transaction.CommitClassifiedAsync();

                return invitation;
            });
        }
        catch (DbUpdateException)
        {
            // The rolled-back insert must not stay pending: the audit entry's save, on this unit of work, would
            // otherwise try it again outside any transaction.
            context.Entry(invitation).State = EntityState.Detached;

            throw;
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    /// <summary>
    ///     Brings the caller's instance in line with a write the change tracker did not see, as
    ///     <c>ScopeOwnerInvitations</c> does, so a later save does not write the old values back.
    /// </summary>
    private void Record(RegistrationInvitation invitation, Action<RegistrationInvitation> apply, params string[] properties)
    {
        apply(invitation);

        var entry = context.Entry(invitation);

        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
        {
            return;
        }

        foreach (var property in properties)
        {
            entry.Property(property).OriginalValue = entry.Property(property).CurrentValue;
            entry.Property(property).IsModified = false;
        }
    }
}
