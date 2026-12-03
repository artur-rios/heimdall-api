using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     AddRegistrationInvitations against databases that already hold scopes (FR-RI-06, FR-RI-07): each
///     scope's <c>self_registration_enabled</c> becomes the mode that keeps what it allowed, Google sign-in
///     included, and Heimdall starts invite-only. Each test builds a fresh database of its own, migrated to just
///     before the migration, seeded, then migrated the rest of the way — the PendingRegistrationMigrationTests
///     pattern — and drops it after.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class RegistrationModeMigrationTests(PostgresFixture fixture)
{
    private const string MigrationSuffix = "_AddRegistrationInvitations";

    private static AppDbContext ContextFor(string connectionString) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options,
        NullLoggerFactory.Instance,
        DbContextDiagnosticsOptions.Disabled);

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, T>> ReadByNameAsync<T>(string connectionString, string column)
    {
        var values = new Dictionary<string, T>();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT name, {column} FROM heimdall.scope WHERE name LIKE 'migration-%'", connection);
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            values[reader.GetString(0)] = reader.GetFieldValue<T>(1);
        }

        return values;
    }

    /// <summary>The migration just before AddRegistrationInvitations.</summary>
    private static string PreviousMigration(AppDbContext context)
    {
        var migrations = context.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(name => name.EndsWith(MigrationSuffix, StringComparison.Ordinal));
        Assert.True(index > 0, "AddRegistrationInvitations is not among the migrations.");

        return migrations[index - 1];
    }

    /// <summary>Creates a database of its own, runs <paramref name="test" /> against it, and always drops it.</summary>
    private async Task InFreshDatabaseAsync(Func<string, Task> test)
    {
        var database = $"heimdall_migration_{Guid.NewGuid():N}";
        await ExecuteAsync(fixture.ConnectionString, $"CREATE DATABASE {database}");
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = database
        }.ConnectionString;

        try
        {
            await test(connectionString);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecuteAsync(fixture.ConnectionString, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    [FunctionalFact]
    public async Task GivenScopesInEachOldState_WhenMigrated_ThenModesAreOpenWithoutInvitesClosedAndInviteOnly()
    {
        await InFreshDatabaseAsync(async connectionString =>
        {
            // Given a database at the migration before this one, holding a scope in each state of the two flags
            await using (var context = ContextFor(connectionString))
            {
                await context.GetService<IMigrator>().MigrateAsync(PreviousMigration(context));
            }

            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO heimdall.scope (public_id, name, self_registration_enabled, google_sign_in_enabled)
                VALUES (gen_random_uuid(), 'migration-open', true, false),
                       (gen_random_uuid(), 'migration-open-google', true, true),
                       (gen_random_uuid(), 'migration-closed', false, false),
                       (gen_random_uuid(), 'migration-closed-google', false, true);
                """);

            // When
            await using (var context = ContextFor(connectionString))
            {
                await context.Database.MigrateAsync();
            }

            // Then — open stays open, closed stays closed, and closed with Google on becomes invite-only, so
            // Google stays on without the database refusing it (FR-RI-03, FR-RI-07)
            var modes = await ReadByNameAsync<int>(connectionString, "registration_mode");
            Assert.Equal(4, modes.Count);
            Assert.Equal((int)RegistrationModes.OpenWithoutInvites, modes["migration-open"]);
            Assert.Equal((int)RegistrationModes.OpenWithoutInvites, modes["migration-open-google"]);
            Assert.Equal((int)RegistrationModes.Closed, modes["migration-closed"]);
            Assert.Equal((int)RegistrationModes.InviteOnly, modes["migration-closed-google"]);

            var google = await ReadByNameAsync<bool>(connectionString, "google_sign_in_enabled");
            Assert.True(google["migration-open-google"]);
            Assert.True(google["migration-closed-google"]);
        });
    }

    [FunctionalFact]
    public async Task GivenAFreshDatabase_WhenMigrated_ThenHeimdallIsInviteOnly()
    {
        await InFreshDatabaseAsync(async connectionString =>
        {
            // Given / When
            await using (var context = ContextFor(connectionString))
            {
                await context.Database.MigrateAsync();
            }

            // Then — one row, id 1, invite-only (FR-RI-06)
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT id, registration_mode FROM heimdall.system_settings", connection);
            await using var reader = await command.ExecuteReaderAsync();

            Assert.True(await reader.ReadAsync());
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal((int)RegistrationModes.InviteOnly, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync());
        });
    }

    [FunctionalFact]
    public async Task GivenScopesInEachMode_WhenTheMigrationIsRolledBack_ThenTheFlagIsTrueExactlyForTheOpenModes()
    {
        await InFreshDatabaseAsync(async connectionString =>
        {
            // Given a migrated database holding a scope in each mode
            await using (var context = ContextFor(connectionString))
            {
                await context.Database.MigrateAsync();
            }

            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO heimdall.scope (public_id, name, registration_mode)
                VALUES (gen_random_uuid(), 'migration-closed', 0),
                       (gen_random_uuid(), 'migration-open-without-invites', 1),
                       (gen_random_uuid(), 'migration-invite-only', 2),
                       (gen_random_uuid(), 'migration-open-with-invites', 3);
                """);

            // When
            await using (var context = ContextFor(connectionString))
            {
                await context.GetService<IMigrator>().MigrateAsync(PreviousMigration(context));
            }

            // Then
            var open = await ReadByNameAsync<bool>(connectionString, "self_registration_enabled");
            Assert.Equal(4, open.Count);
            Assert.False(open["migration-closed"]);
            Assert.True(open["migration-open-without-invites"]);
            Assert.False(open["migration-invite-only"]);
            Assert.True(open["migration-open-with-invites"]);
        });
    }
}
