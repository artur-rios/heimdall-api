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
///     AddCustomerAccounts against databases that already hold invitations and scopes: every existing invitation
///     gets the kind its target implies (FR-RI-25), and scope names that would collide once names are compared
///     without regard to case stop the migration with their names listed, rather than failing on an index.
///     Each test builds a fresh database of its own, migrated to just before the migration, seeded, then migrated
///     the rest of the way (the CustomerAccountMigrationTests pattern), and drops it after.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountMigrationTests(PostgresFixture fixture)
{
    private const string MigrationSuffix = "_AddCustomerAccounts";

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

    /// <summary>The migration just before AddCustomerAccounts.</summary>
    private static string PreviousMigration(AppDbContext context)
    {
        var migrations = context.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(name => name.EndsWith(MigrationSuffix, StringComparison.Ordinal));
        Assert.True(index > 0, "AddCustomerAccounts is not among the migrations.");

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

    private static async Task MigrateToPreviousAsync(string connectionString)
    {
        await using var context = ContextFor(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(PreviousMigration(context));
    }

    [FunctionalFact]
    public async Task GivenExistingInvitations_WhenMigrated_ThenScopeOnesAreScopeUserAndOthersSystemAdmin()
    {
        await InFreshDatabaseAsync(async connectionString =>
        {
            // Given a scope invitation and a Heimdall one, written before kinds existed
            await MigrateToPreviousAsync(connectionString);
            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO heimdall.scope (public_id, name, registration_mode) VALUES (gen_random_uuid(), 'migration-shop', 2);
                INSERT INTO heimdall.registration_invitation (public_id, scope_id, email, code_hash, expires_at)
                SELECT gen_random_uuid(), id, 'scope@test.local', repeat('a', 64), now() + interval '1 day'
                FROM heimdall.scope WHERE name = 'migration-shop';
                INSERT INTO heimdall.registration_invitation (public_id, scope_id, email, code_hash, expires_at)
                VALUES (gen_random_uuid(), NULL, 'heimdall@test.local', repeat('b', 64), now() + interval '1 day');
                """);

            // When
            await using (var context = ContextFor(connectionString))
            {
                await context.Database.MigrateAsync();
            }

            // Then
            var kinds = new Dictionary<string, int>();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT email, kind FROM heimdall.registration_invitation", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                kinds[reader.GetString(0)] = reader.GetInt32(1);
            }

            Assert.Equal((int)RegistrationInvitationKinds.ScopeUser, kinds["scope@test.local"]);
            Assert.Equal((int)RegistrationInvitationKinds.SystemAdmin, kinds["heimdall@test.local"]);
        });
    }

    [FunctionalFact]
    public async Task GivenScopeNamesThatDifferOnlyInCase_WhenMigrated_ThenItStopsNamingThemAsWritten()
    {
        await InFreshDatabaseAsync(async connectionString =>
        {
            // Given
            await MigrateToPreviousAsync(connectionString);
            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO heimdall.scope (public_id, name) VALUES
                    (gen_random_uuid(), 'migration-Shop'), (gen_random_uuid(), 'migration-shop');
                """);

            // When
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var context = ContextFor(connectionString);
                await context.Database.MigrateAsync();
            });

            // Then
            var refusal = Assert.IsType<PostgresException>(failure);
            // Each name as the operator wrote it, so they can find the scope to rename.
            Assert.Contains("migration-Shop, migration-shop", refusal.MessageText, StringComparison.Ordinal);
        });
    }
}
