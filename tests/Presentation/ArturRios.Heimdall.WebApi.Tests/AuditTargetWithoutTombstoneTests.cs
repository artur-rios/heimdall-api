using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     What is left of a Google User that a scope's hard delete removed by the foreign key's cascade, with no
///     tombstone (#404): the audit entry its sign-up wrote, whose target nothing can clear (NFR-21).
/// </summary>
/// <remarks>
///     <para>
///         <b>The state is constructed.</b> Before #391 a first sign-in through Google without an invitation code
///         (UC-25) inserted its Google User with no lock, so the insert could land after a hard delete (UC-05) had
///         read the members it tombstones. The sign-up now takes the scope's lock and cannot be run that way, so
///         the tests write what it wrote then: the Google User's row, by the repository and beside the real hard
///         delete held after its read, and the entry the auditing decorator adds for a sign-up, which
///         <c>AuthControllerGoogleSignInTests</c> shows through the API: the action, the new Google User as its
///         target, and no actor.
///     </para>
///     <para>
///         Everything else is the real thing, as the runtime login (NFR-29): the hard delete, the audit pass, and
///         the statements an operator with the API's credentials could try.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class AuditTargetWithoutTombstoneTests(PostgresFixture db)
{
    private const string RestrictViolation = "23001";
    private const string InsufficientPrivilege = "42501";

    private static readonly TimeSpan s_attributionPeriod = DataRetentionOptions.DefaultAuditActorRetention;

    /// <summary>
    ///     The sign-up entries whose target no Google User or person row has and no tombstone records: what an
    ///     operator counts to see whether any exists. Since 7.0.0 a <c>GoogleSignInCommand</c> entry has a target
    ///     only when the call created that Google User.
    /// </summary>
    private const string OrphanedSignUpEntries =
        """
        SELECT a.public_id
        FROM heimdall.audit_log a
        WHERE a.action = 'GoogleSignInCommand'
          AND a.target_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM heimdall.google_user g WHERE g.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.person p WHERE p.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = a.target_id)
        """;

    [FunctionalFact]
    public async Task GivenAGoogleUserWrittenAfterAHardDeleteReadTheScopesMembers_WhenTheDeletionEnds_ThenItIsGoneWithNoTombstoneAndItsEntryNamesIt()
    {
        // Given, When — the construction itself asserts the deletion succeeded, counted no Google User, and left
        // neither the scope, the Google User nor a tombstone
        var orphan = await OrphanAsync(DateTime.UtcNow);

        // Then the sign-up's entry is all that is left, and it still names the id
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(orphan.EntryId));
        Assert.Contains(orphan.EntryId, await OrphanedSignUpEntriesAsync());
    }

    [FunctionalFact]
    public async Task GivenTargetsWithNeitherRowNorTombstone_WhenThePassRuns_ThenItSucceedsKeepsThemAndStillClearsWhatIsDue()
    {
        // Given one such entry written just now and one past the attribution period, and beside them an entry
        // about an erased person, which is due
        var recent = await OrphanAsync(DateTime.UtcNow);
        var old = await OrphanAsync(DateTime.UtcNow - s_attributionPeriod - TimeSpan.FromDays(30));
        Guid dueEntry;

        await using (var context = db.CreateContext())
        {
            var erased = await Seeds.PersonAsync(context, Roles.User, new PersonOptions
            {
                Name = "Anonymised",
                EmailPrefix = "orphan-audit",
                IsDeleted = true,
                Configure = person => person.AnonymisedAt = DateTime.UtcNow.AddHours(-1)
            });

            dueEntry = await SeedEntryAsync(context, erased.PublicId, DateTime.UtcNow, "AuditOrphanTestCommand");
        }

        // When the pass runs as the API does, until a run finds nothing more to do
        var total = await DrainAsync();

        // Then no run failed and the pass settled; it cleared what was due and never asked for the two
        Assert.True(total.TargetsCleared >= 1);
        Assert.Null(await TargetOfAsync(dueEntry));
        Assert.Equal(recent.GoogleUserId, await TargetOfAsync(recent.EntryId));
        Assert.Equal(old.GoogleUserId, await TargetOfAsync(old.EntryId));
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAnOldTargetWithNeitherRowNorTombstone_WhenItIsCleared_ThenTheDatabaseRefuses(bool asOwner)
    {
        // Given an entry long past every period
        var orphan = await OrphanAsync(DateTime.UtcNow - s_attributionPeriod - TimeSpan.FromDays(30));

        // When the API's login, or the schema's owner with plain DML, clears its target
        var failure = await RunAsync(
            asOwner ? db.OwnerConnectionString : db.RuntimeConnectionString,
            "UPDATE heimdall.audit_log SET target_id = NULL WHERE public_id = @id", orphan.EntryId);

        // Then the trigger refuses, for the reason that nothing says the id was a person's
        AssertRefused(failure, RestrictViolation, "target names no person and may not be cleared");
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(orphan.EntryId));
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenItsTombstoneIsWrittenLate_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(DateTime.UtcNow);

        // When the missing tombstone is written now, as the hard delete would have written it
        var failure = await RunAsync(
            db.RuntimeConnectionString,
            "INSERT INTO heimdall.erased_subject (public_id, kind) VALUES (@id, 2)", orphan.GoogleUserId);

        // Then the tombstone table refuses: the Google User no longer exists (#195, R1)
        AssertRefused(failure, RestrictViolation, "may only record a person or Google User that exists");
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenAGoogleUserIsInsertedWithItsId_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(DateTime.UtcNow);
        var scope = await GoogleScopeAsync();

        // When a Google User is put back under the id, so that it could be tombstoned or anonymised
        await using var context = Runtime();
        context.GoogleUsers.Add(NewGoogleUser(scope, orphan.GoogleUserId));
        var failure = await Record.ExceptionAsync(() => context.SaveChangesAsync());

        // Then the id's guard refuses, because the trail names it (#199)
        AssertRefused(failure?.InnerException, RestrictViolation, "public_id is named by an audit entry");
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenItsEntryIsDeleted_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(DateTime.UtcNow);
        const string delete = "DELETE FROM heimdall.audit_log WHERE public_id = @id";

        // When, Then the API's login has no DELETE on the trail, and the owner's is refused by the trigger
        AssertRefused(
            await RunAsync(db.RuntimeConnectionString, delete, orphan.EntryId),
            InsufficientPrivilege, "permission denied");
        AssertRefused(
            await RunAsync(db.OwnerConnectionString, delete, orphan.EntryId),
            RestrictViolation, "append-only");
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(orphan.EntryId));
    }

    [FunctionalFact]
    public async Task GivenSignUpEntriesOfEveryKind_WhenTheOrphanedOnesAreCounted_ThenOnlyThoseWithNeitherRowNorTombstoneAreFound()
    {
        // Given a sign-up whose Google User is live, one whose Google User the scope's hard delete read, tombstoned
        // and removed, and one it removed by the cascade alone
        var orphan = await OrphanAsync(DateTime.UtcNow);
        var liveScope = await GoogleScopeAsync();
        var goneScope = await GoogleScopeAsync();
        Guid liveEntry;
        Guid tombstonedEntry;
        Guid tombstoned;

        await using (var context = Runtime())
        {
            var live = NewGoogleUser(liveScope, Guid.NewGuid());
            var removed = NewGoogleUser(goneScope, Guid.NewGuid());
            context.GoogleUsers.AddRange(live, removed);
            await context.SaveChangesAsync();

            liveEntry = await SeedEntryAsync(context, live.PublicId, DateTime.UtcNow, nameof(GoogleSignInCommand));
            tombstonedEntry = await SeedEntryAsync(
                context, removed.PublicId, DateTime.UtcNow, nameof(GoogleSignInCommand));
            tombstoned = removed.PublicId;

        }

        await using (var context = Runtime())
        {
            var deletion = await HardDeleteScope(context).HandleAsync(
                new HardDeleteScopeCommand { Id = goneScope.PublicId });
            Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
            Assert.Equal(1, deletion.Data!.GoogleUserCount);
        }

        Assert.True(await IsTombstonedAsync(tombstoned));

        // When
        var found = await OrphanedSignUpEntriesAsync();

        // Then
        Assert.Contains(orphan.EntryId, found);
        Assert.DoesNotContain(liveEntry, found);
        Assert.DoesNotContain(tombstonedEntry, found);
    }

    /// <summary>What a sign-up that slipped past a scope's hard delete left: the id it created and its entry.</summary>
    private sealed record Orphan(Guid GoogleUserId, Guid EntryId);

    /// <summary>
    ///     Builds the state: the real hard delete of a scope (UC-05) is held once it has read the Google Users it
    ///     will tombstone and remove; a Google User is inserted then, with no lock, as the sign-up inserted it
    ///     before #391, and the sign-up's audit entry is written; the deletion goes on, and the scope's cascade
    ///     takes the new row.
    /// </summary>
    /// <param name="entryCreatedAt">When the entry says it was written, so a test can age it past a period.</param>
    private async Task<Orphan> OrphanAsync(DateTime entryCreatedAt)
    {
        var scope = await GoogleScopeAsync();
        var googleUser = NewGoogleUser(scope, Guid.NewGuid());
        var hold = new PauseAfter("SELECT", "FROM heimdall.google_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        var (deletion, entryId, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }),
            other,
            async () =>
            {
                var creation = await new EfRepository<GoogleUser, long>(other).CreateAsync(googleUser);
                Assert.True(creation.Success, string.Join(" | ", creation.Errors));

                return await SeedEntryAsync(other, googleUser.PublicId, entryCreatedAt, nameof(GoogleSignInCommand));
            });

        Assert.False(waited, "The bare insert waited for the deletion: it is not what the sign-up did before #391.");
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal(0, deletion.Data!.GoogleUserCount);

        await using var context = db.CreateContext();
        Assert.False(await context.Scopes.IgnoreQueryFilters().AnyAsync(x => x.Id == scope.Id));
        Assert.False(await context.GoogleUsers.IgnoreQueryFilters().AnyAsync(x => x.PublicId == googleUser.PublicId));
        Assert.False(await IsTombstonedAsync(googleUser.PublicId));

        return new Orphan(googleUser.PublicId, entryId);
    }

    /// <summary>An entry as the auditing decorator writes it for an anonymous request; answers its public id.</summary>
    private static async Task<Guid> SeedEntryAsync(AppDbContext context, Guid targetId, DateTime createdAt, string action)
    {
        var entry = new AuditLog
        {
            PublicId = Guid.NewGuid(),
            Action = action,
            TargetId = targetId,
            Succeeded = true,
            CreatedAt = createdAt
        };

        var creation = await new EfRepository<AuditLog, long>(context).CreateAsync(entry);
        Assert.True(creation.Success, string.Join(" | ", creation.Errors));

        return entry.PublicId;
    }

    private static GoogleUser NewGoogleUser(Scope scope, Guid publicId) => new()
    {
        PublicId = publicId,
        GoogleId = $"google-{Guid.NewGuid():N}",
        Name = "Google Person",
        Email = Seeds.UniqueEmail("google"),
        EmailVerified = true,
        ScopeId = scope.Id
    };

    private Task<Scope> GoogleScopeAsync() => Seeds.ScopeAsync(
        db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites, GoogleSignInEnabled = true });

    private async Task<bool> IsTombstonedAsync(Guid id)
    {
        await using var context = db.CreateContext();
        return await context.ErasedSubjects.AnyAsync(x => x.Id == id);
    }

    private async Task<Guid?> TargetOfAsync(Guid entryId)
    {
        await using var context = db.CreateContext();
        return await context.AuditLogs.AsNoTracking()
            .Where(x => x.PublicId == entryId).Select(x => x.TargetId).SingleAsync();
    }

    private async Task<List<Guid>> OrphanedSignUpEntriesAsync()
    {
        // As the runtime login: the count is one an operator can take with the API's own credentials.
        await using var connection = new NpgsqlConnection(db.RuntimeConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(OrphanedSignUpEntries, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var found = new List<Guid>();

        while (await reader.ReadAsync())
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    private static async Task<Exception?> RunAsync(string connectionString, string statement, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(statement, connection);
        command.Parameters.AddWithValue("id", id);

        return await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
    }

    private static void AssertRefused(Exception? failure, string sqlState, string reason)
    {
        var refusal = Assert.IsType<PostgresException>(failure);

        Assert.Equal(sqlState, refusal.SqlState);
        Assert.Contains(reason, refusal.MessageText);
    }

    /// <summary>Runs the pass as the runtime login until a run finds nothing more to do; answers the sum.</summary>
    private async Task<PseudonymiseAuditActorsCommandOutput> DrainAsync()
    {
        var total = new PseudonymiseAuditActorsCommandOutput();

        for (var run = 0; run < 20; run++)
        {
            await using var context = Runtime();
            var entries = new EfRepository<AuditLog, long>(context);
            var tombstones = new EfRepository<ErasedSubject, Guid>(context);
            var handler = new PseudonymiseAuditActorsCommandHandler(
                entries, entries,
                new EfRepository<Person, long>(context),
                new EfRepository<GoogleUser, long>(context),
                tombstones, tombstones,
                new DataRetentionOptions { AuditActorRetention = s_attributionPeriod });

            var output = await handler.HandleAsync(new PseudonymiseAuditActorsCommand());
            Assert.True(output.Success, string.Join("; ", output.Errors));

            total.EntriesPseudonymised += output.Data!.EntriesPseudonymised;
            total.TargetsCleared += output.Data.TargetsCleared;
            total.TombstonesRemoved += output.Data.TombstonesRemoved;

            if (output.Data.EntriesPseudonymised + output.Data.TargetsCleared + output.Data.TombstonesRemoved == 0)
            {
                return total;
            }
        }

        throw new InvalidOperationException("The audit pass did not settle within twenty runs.");
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static HardDeleteScopeCommandHandler HardDeleteScope(AppDbContext context) => new(
        new EfRepository<Scope, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<ScopePermission, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context));
}
