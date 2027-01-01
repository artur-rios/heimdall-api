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
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     What is left of a Google User that a scope's hard delete removed by the foreign key's cascade, with no
///     tombstone (#404): the audit entry its sign-up wrote, whose target nothing can clear (NFR-21), and the
///     operator's count and one-time repair for it.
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
///     <para>
///         <b>The document quotes these statements.</b> The Operations &amp; Infrastructure Document, §0.4, gives
///         the operator <see cref="OrphanedSignUpEntries" />, <see cref="Repair" /> and
///         <see cref="TombstoneGuardState" /> word for word. They are written once, here, where they are run, and
///         the last test fails when the document's text and these differ.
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
        SELECT a.public_id, a.target_id, a.created_at
        FROM heimdall.audit_log a
        WHERE a.action = 'GoogleSignInCommand'
          AND a.target_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM heimdall.google_user g WHERE g.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.person p WHERE p.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = a.target_id)
        ORDER BY a.created_at;
        """;

    /// <summary>
    ///     The one-time repair, run as the schema's owner: the tombstones the hard delete did not write, for the ids
    ///     that only sign-up entries name, with the tombstone table's guard off for that one transaction.
    /// </summary>
    private const string Repair =
        """
        BEGIN;
        ALTER TABLE heimdall.erased_subject DISABLE TRIGGER erased_subject_names_a_person;
        INSERT INTO heimdall.erased_subject (public_id, kind)
        SELECT DISTINCT a.target_id, 2
        FROM heimdall.audit_log a
        WHERE a.action = 'GoogleSignInCommand'
          AND a.target_id IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM heimdall.google_user g WHERE g.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.person p WHERE p.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = a.target_id)
          AND NOT EXISTS (SELECT 1 FROM heimdall.audit_log b
                          WHERE b.target_id = a.target_id AND b.action <> 'GoogleSignInCommand')
        ON CONFLICT (public_id) DO NOTHING;
        ALTER TABLE heimdall.erased_subject ENABLE TRIGGER erased_subject_names_a_person;
        COMMIT;
        """;

    /// <summary>The tombstone table's triggers and whether each is on (<c>O</c>) or off (<c>D</c>).</summary>
    private const string TombstoneGuardState =
        """
        SELECT tgname, tgenabled
        FROM pg_trigger
        WHERE tgrelid = 'heimdall.erased_subject'::regclass AND NOT tgisinternal;
        """;

    [FunctionalFact]
    public async Task GivenAGoogleUserWrittenAfterAHardDeleteReadTheScopesMembers_WhenTheDeletionEnds_ThenItIsGoneWithNoTombstoneAndItsEntryNamesIt()
    {
        // Given, When — the construction itself asserts the deletion succeeded, counted no Google User, and left
        // neither the scope, the Google User nor a tombstone
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow);

        // Then the sign-up's entry is all that is left, and it still names the id
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(Shared, orphan.EntryId));
        Assert.Contains(orphan.EntryId, await OrphanedSignUpEntriesAsync(Shared));
    }

    [FunctionalFact]
    public async Task GivenTargetsWithNeitherRowNorTombstone_WhenThePassRuns_ThenItSucceedsKeepsThemAndStillClearsWhatIsDue()
    {
        // Given one such entry written just now and one past the attribution period, and beside them an entry
        // about an erased person, which is due
        var recent = await OrphanAsync(Shared, DateTime.UtcNow);
        var old = await OrphanAsync(Shared, DateTime.UtcNow - s_attributionPeriod - TimeSpan.FromDays(30));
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
        var total = await DrainAsync(Shared);

        // Then no run failed and the pass settled; it cleared what was due and never asked for the two
        Assert.True(total.TargetsCleared >= 1);
        Assert.Null(await TargetOfAsync(Shared, dueEntry));
        Assert.Equal(recent.GoogleUserId, await TargetOfAsync(Shared, recent.EntryId));
        Assert.Equal(old.GoogleUserId, await TargetOfAsync(Shared, old.EntryId));
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAnOldTargetWithNeitherRowNorTombstone_WhenItIsCleared_ThenTheDatabaseRefuses(bool asOwner)
    {
        // Given an entry long past every period
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow - s_attributionPeriod - TimeSpan.FromDays(30));

        // When the API's login, or the schema's owner with plain DML, clears its target
        var failure = await RunAsync(
            asOwner ? Shared.Owner : Shared.Runtime,
            "UPDATE heimdall.audit_log SET target_id = NULL WHERE public_id = @id", orphan.EntryId);

        // Then the trigger refuses, for the reason that nothing says the id was a person's
        AssertRefused(failure, RestrictViolation, "target names no person and may not be cleared");
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(Shared, orphan.EntryId));
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenItsTombstoneIsWrittenLate_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow);

        // When the missing tombstone is written now, as the hard delete would have written it
        var failure = await RunAsync(
            Shared.Runtime,
            "INSERT INTO heimdall.erased_subject (public_id, kind) VALUES (@id, 2)", orphan.GoogleUserId);

        // Then the tombstone table refuses: the Google User no longer exists (#195, R1)
        AssertRefused(failure, RestrictViolation, "may only record a person or Google User that exists");
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenAGoogleUserIsInsertedWithItsId_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow);
        var scope = await GoogleScopeAsync(Shared);

        // When a Google User is put back under the id, so that it could be tombstoned or anonymised
        await using var context = PostgresFixture.CreateContext(Shared.Runtime);
        context.GoogleUsers.Add(NewGoogleUser(scope, orphan.GoogleUserId));
        var failure = await Record.ExceptionAsync(() => context.SaveChangesAsync());

        // Then the id's guard refuses, because the trail names it (#199)
        AssertRefused(failure?.InnerException, RestrictViolation, "public_id is named by an audit entry");
    }

    [FunctionalFact]
    public async Task GivenATargetWithNeitherRowNorTombstone_WhenItsEntryIsDeleted_ThenTheDatabaseRefuses()
    {
        // Given
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow);
        const string delete = "DELETE FROM heimdall.audit_log WHERE public_id = @id";

        // When, Then the API's login has no DELETE on the trail, and the owner's is refused by the trigger
        AssertRefused(
            await RunAsync(Shared.Runtime, delete, orphan.EntryId), InsufficientPrivilege, "permission denied");
        AssertRefused(await RunAsync(Shared.Owner, delete, orphan.EntryId), RestrictViolation, "append-only");
        Assert.Equal(orphan.GoogleUserId, await TargetOfAsync(Shared, orphan.EntryId));
    }

    [FunctionalFact]
    public async Task GivenSignUpEntriesOfEveryKind_WhenTheOrphanedOnesAreCounted_ThenOnlyThoseWithNeitherRowNorTombstoneAreFound()
    {
        // Given a sign-up whose Google User is live, one whose Google User the scope's hard delete read, tombstoned
        // and removed, and one it removed by the cascade alone
        var orphan = await OrphanAsync(Shared, DateTime.UtcNow);
        var liveScope = await GoogleScopeAsync(Shared);
        var goneScope = await GoogleScopeAsync(Shared);
        Guid liveEntry;
        Guid tombstonedEntry;
        Guid tombstoned;

        await using (var context = PostgresFixture.CreateContext(Shared.Runtime))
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

        await using (var context = PostgresFixture.CreateContext(Shared.Runtime))
        {
            var deletion = await HardDeleteScope(context).HandleAsync(
                new HardDeleteScopeCommand { Id = goneScope.PublicId });
            Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
            Assert.Equal(1, deletion.Data!.GoogleUserCount);
        }

        Assert.True(await IsTombstonedAsync(Shared, tombstoned));

        // When
        var found = await OrphanedSignUpEntriesAsync(Shared);

        // Then
        Assert.Contains(orphan.EntryId, found);
        Assert.DoesNotContain(liveEntry, found);
        Assert.DoesNotContain(tombstonedEntry, found);
    }

    [FunctionalFact]
    public async Task GivenASignUpEntryWithNeitherRowNorTombstone_WhenTheOwnerRunsTheRepair_ThenThePassClearsItsTargetAndTheTombstoneGoes()
    {
        // Given a database of its own, since the repair switches a guard off and the counts below are exact: a
        // sign-up entry left by the cascade, and a planted one naming an id that another action's entry names too,
        // as a hard-deleted scope's id is named by its own deletion
        await using var isolated = await IsolatedDatabase.CreateAsync(db);
        var store = new Store(
            isolated.SuperuserConnectionString, isolated.RuntimeConnectionString, isolated.OwnerConnectionString);
        var orphan = await OrphanAsync(store, DateTime.UtcNow);
        var decoy = Guid.NewGuid();
        Guid plantedEntry;
        Guid scopesEntry;

        await using (var context = PostgresFixture.CreateContext(store.Runtime))
        {
            plantedEntry = await SeedEntryAsync(context, decoy, DateTime.UtcNow, nameof(GoogleSignInCommand));
            scopesEntry = await SeedEntryAsync(context, decoy, DateTime.UtcNow, nameof(HardDeleteScopeCommand));
        }

        Assert.Equal([orphan.EntryId, plantedEntry], await OrphanedSignUpEntriesAsync(store));

        // When the API's login runs the repair: it does not own the table, and nothing is written
        AssertRefused(
            await RunAsync(store.Runtime, Repair), InsufficientPrivilege, "must be owner of table erased_subject");
        Assert.False(await IsTombstonedAsync(store, orphan.GoogleUserId));

        // When the schema's owner runs it
        Assert.Null(await RunAsync(store.Owner, Repair));

        // Then the missing tombstone is there, as a Google User's, and the id other entries name got none
        await using (var context = PostgresFixture.CreateContext(store.Superuser))
        {
            var tombstone = await context.ErasedSubjects.AsNoTracking().SingleAsync();
            Assert.Equal(orphan.GoogleUserId, tombstone.Id);
            Assert.Equal((int)ErasedSubjectKinds.GoogleUser, tombstone.Kind);
        }

        // Then the guard is on again, by the catalog and by what it refuses
        Assert.Equal([("erased_subject_names_a_person", 'O')], await TombstoneGuardStateAsync(store));
        AssertRefused(
            await RunAsync(
                store.Runtime, "INSERT INTO heimdall.erased_subject (public_id, kind) VALUES (@id, 2)", decoy),
            RestrictViolation, "may only record a person or Google User that exists");

        // When the ordinary pass runs, as the API's login and under the unchanged rule
        var cleared = await DrainAsync(store);

        // Then it cleared the one target; the planted entry and the scope's keep theirs, and the count shows the
        // planted one still, for somebody to look at
        Assert.Equal(1, cleared.TargetsCleared);
        Assert.Equal(0, cleared.TombstonesRemoved);
        Assert.Null(await TargetOfAsync(store, orphan.EntryId));
        Assert.Equal(decoy, await TargetOfAsync(store, plantedEntry));
        Assert.Equal(decoy, await TargetOfAsync(store, scopesEntry));
        Assert.Equal([plantedEntry], await OrphanedSignUpEntriesAsync(store));

        // When the tombstone's day of grace is over — moved back, as AuditRetentionTests does it, round the guard
        // that refuses a write naming nobody — and the pass runs again
        await using (var connection = new NpgsqlConnection(store.Superuser))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var backdate = new NpgsqlCommand(
                "SET LOCAL session_replication_role = replica; " +
                "UPDATE heimdall.erased_subject SET created_at = now() - interval '2 days' WHERE public_id = @id",
                connection, transaction);
            backdate.Parameters.AddWithValue("id", orphan.GoogleUserId);
            Assert.Equal(1, await backdate.ExecuteNonQueryAsync());
            await transaction.CommitAsync();
        }

        var later = await DrainAsync(store);

        // Then the tombstone is gone too: nothing of the repair is left
        Assert.Equal(1, later.TombstonesRemoved);
        Assert.False(await IsTombstonedAsync(store, orphan.GoogleUserId));
    }

    [FunctionalFact]
    public void GivenTheOperationsDocument_WhenRead_ThenItQuotesTheStatementsTheseTestsRun()
    {
        // Given the document an operator reads
        var document = File.ReadAllText(
                Repository.PathTo("docs", "requirements", "Operations & Infrastructure Document.md"))
            .ReplaceLineEndings("\n");

        // When, Then each statement is there word for word, so what the operator runs is what was tested
        Assert.Contains(OrphanedSignUpEntries.ReplaceLineEndings("\n"), document);
        Assert.Contains(Repair.ReplaceLineEndings("\n"), document);
        Assert.Contains(TombstoneGuardState.ReplaceLineEndings("\n"), document);
    }

    /// <summary>One database as its three logins: a superuser to arrange and inspect, the API's, and the owner's.</summary>
    private sealed record Store(string Superuser, string Runtime, string Owner);

    /// <summary>The suite's shared database.</summary>
    private Store Shared => new(db.ConnectionString, db.RuntimeConnectionString, db.OwnerConnectionString);

    /// <summary>What a sign-up that slipped past a scope's hard delete left: the id it created and its entry.</summary>
    private sealed record Orphan(Guid GoogleUserId, Guid EntryId);

    /// <summary>
    ///     Builds the state: the real hard delete of a scope (UC-05) is held once it has read the Google Users it
    ///     will tombstone and remove; a Google User is inserted then, with no lock, as the sign-up inserted it
    ///     before #391, and the sign-up's audit entry is written; the deletion goes on, and the scope's cascade
    ///     takes the new row.
    /// </summary>
    /// <param name="store">The database to build it in.</param>
    /// <param name="entryCreatedAt">When the entry says it was written, so a test can age it past a period.</param>
    private async Task<Orphan> OrphanAsync(Store store, DateTime entryCreatedAt)
    {
        var scope = await GoogleScopeAsync(store);
        var googleUser = NewGoogleUser(scope, Guid.NewGuid());
        var hold = new PauseAfter("SELECT", "FROM heimdall.google_user");
        await using var held = PostgresFixture.CreateContext(store.Runtime, hold);
        await using var other = PostgresFixture.CreateContext(store.Runtime);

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

        await using var context = PostgresFixture.CreateContext(store.Superuser);
        Assert.False(await context.Scopes.IgnoreQueryFilters().AnyAsync(x => x.Id == scope.Id));
        Assert.False(await context.GoogleUsers.IgnoreQueryFilters().AnyAsync(x => x.PublicId == googleUser.PublicId));
        Assert.False(await IsTombstonedAsync(store, googleUser.PublicId));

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

    private static async Task<Scope> GoogleScopeAsync(Store store)
    {
        await using var context = PostgresFixture.CreateContext(store.Superuser);

        return await Seeds.ScopeAsync(context, new ScopeOptions
        {
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            GoogleSignInEnabled = true
        });
    }

    private static async Task<bool> IsTombstonedAsync(Store store, Guid id)
    {
        await using var context = PostgresFixture.CreateContext(store.Superuser);
        return await context.ErasedSubjects.AnyAsync(x => x.Id == id);
    }

    private static async Task<Guid?> TargetOfAsync(Store store, Guid entryId)
    {
        await using var context = PostgresFixture.CreateContext(store.Superuser);
        return await context.AuditLogs.AsNoTracking()
            .Where(x => x.PublicId == entryId).Select(x => x.TargetId).SingleAsync();
    }

    /// <summary>Runs the count as the runtime login, which an operator may use for it; answers the entries' ids.</summary>
    private static async Task<List<Guid>> OrphanedSignUpEntriesAsync(Store store)
    {
        await using var connection = new NpgsqlConnection(store.Runtime);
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

    /// <summary>Runs the catalog check as the runtime login; answers each trigger and its state.</summary>
    private static async Task<List<(string Name, char State)>> TombstoneGuardStateAsync(Store store)
    {
        await using var connection = new NpgsqlConnection(store.Runtime);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(TombstoneGuardState, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var triggers = new List<(string, char)>();

        while (await reader.ReadAsync())
        {
            triggers.Add((reader.GetString(0), reader.GetChar(1)));
        }

        return triggers;
    }

    private static async Task<Exception?> RunAsync(string connectionString, string statement, Guid? id = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(statement, connection);

        if (id is not null)
        {
            command.Parameters.AddWithValue("id", id.Value);
        }

        return await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
    }

    private static void AssertRefused(Exception? failure, string sqlState, string reason)
    {
        var refusal = Assert.IsType<PostgresException>(failure);

        Assert.Equal(sqlState, refusal.SqlState);
        Assert.Contains(reason, refusal.MessageText);
    }

    /// <summary>Runs the pass as the runtime login until a run finds nothing more to do; answers the sum.</summary>
    private static async Task<PseudonymiseAuditActorsCommandOutput> DrainAsync(Store store)
    {
        var total = new PseudonymiseAuditActorsCommandOutput();

        for (var run = 0; run < 20; run++)
        {
            await using var context = PostgresFixture.CreateContext(store.Runtime);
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
