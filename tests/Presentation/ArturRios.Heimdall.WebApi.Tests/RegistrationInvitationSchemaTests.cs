using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The rules the database holds for registration modes and invitations, against real PostgreSQL: Google
///     sign-in only on a scope that is not closed (FR-RI-03), one open invitation per target and address
///     (FR-RI-08), at most five wrong-address attempts and one end per invitation (§4.11), Heimdall's settings a
///     single row in a non-open mode (FR-RI-06), and what each hard delete does to an invitation.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class RegistrationInvitationSchemaTests(PostgresFixture db)
{
    private const string UniqueViolation = "23505";
    private const string CheckViolation = "23514";

    private static string Address() => $"invitee-{Guid.NewGuid():N}@test.local";

    private async Task<RegistrationInvitation> SeedInvitationAsync(
        Scope? scope, string email, Person? inviter = null, DateTime? usedAt = null, DateTime? revokedAt = null,
        int failedAttempts = 0)
    {
        await using var context = db.CreateContext();
        var now = DateTime.UtcNow;
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope?.Id,
            Kind = scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            InvitedByPersonId = inviter?.Id,
            CreatedAt = now,
            ExpiresAt = now.AddDays(7),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private async Task<Exception?> RunAsync(string statement)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(statement, connection);

        return await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
    }

    /// <summary>Runs the statement in a transaction that is always rolled back, so the shared settings row never changes.</summary>
    private async Task<Exception?> RunRolledBackAsync(string statement)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(statement, connection, transaction);

        var failure = await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
        await transaction.RollbackAsync();

        return failure;
    }

    private async Task<RegistrationInvitation?> ReloadAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == invitation.Id);
    }

    private static PostgresException Refusal(Exception? failure) =>
        failure as PostgresException ??
        Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);

    // FR-RI-03: GoogleSignInEnabled implies a mode other than Closed

    [FunctionalFact]
    public async Task GivenAClosedScope_WhenGoogleIsSetOnInSql_ThenCheckViolation()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);

        // When
        var failure = await RunAsync($"UPDATE heimdall.scope SET google_sign_in_enabled = true WHERE id = {scope.Id}");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_scope_google_requires_open_registration", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAScopeWithGoogleOn_WhenItIsClosedInSql_ThenCheckViolation()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly, GoogleSignInEnabled = true });

        // When
        var failure = await RunAsync($"UPDATE heimdall.scope SET registration_mode = 0 WHERE id = {scope.Id}");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_scope_google_requires_open_registration", refusal.ConstraintName);
    }

    [FunctionalTheory]
    [InlineData(RegistrationModes.OpenWithoutInvites)]
    [InlineData(RegistrationModes.InviteOnly)]
    [InlineData(RegistrationModes.OpenWithInvites)]
    public async Task GivenAScopeInANonClosedMode_WhenGoogleIsSetOnInSql_ThenTheDatabaseAllowsIt(RegistrationModes mode)
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = mode });

        // When
        var failure = await RunAsync($"UPDATE heimdall.scope SET google_sign_in_enabled = true WHERE id = {scope.Id}");

        // Then
        Assert.Null(failure);
    }

    [FunctionalTheory]
    [InlineData(-1)]
    [InlineData(4)]
    public async Task GivenAnUnknownMode_WhenWrittenToAScope_ThenCheckViolation(int mode)
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);

        // When
        var failure = await RunAsync($"UPDATE heimdall.scope SET registration_mode = {mode} WHERE id = {scope.Id}");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_scope_registration_mode_known", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenANewScope_WhenInsertedWithoutAMode_ThenItIsClosed()
    {
        // Given / When
        var scope = await Seeds.ScopeAsync(db);

        // Then — FR-RI-01's default
        await using var context = db.CreateContext();
        var stored = await context.Scopes.AsNoTracking().SingleAsync(x => x.Id == scope.Id);
        Assert.Equal(RegistrationModes.Closed, stored.RegistrationMode);
    }

    // FR-RI-08: one open invitation per target and lower-cased address

    [FunctionalFact]
    public async Task GivenTwoOpenInvitationsForOneAddressAndScope_WhenInserted_ThenUniqueViolation()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = Address();
        await SeedInvitationAsync(scope, email);

        // When — cased differently: the index is over lower(email), as every address is compared
        var failure = await Record.ExceptionAsync(() => SeedInvitationAsync(scope, email.ToUpperInvariant()));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ux_registration_invitation_open_address", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenTheFirstInvitationUsed_WhenAnotherIsInsertedForTheAddressAndScope_ThenTheDatabaseAllowsIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = Address();
        await SeedInvitationAsync(scope, email, usedAt: DateTime.UtcNow);

        // When
        var failure = await Record.ExceptionAsync(() => SeedInvitationAsync(scope, email));

        // Then
        Assert.Null(failure);
    }

    [FunctionalFact]
    public async Task GivenTheFirstInvitationRevoked_WhenAnotherIsInsertedForTheAddressAndScope_ThenTheDatabaseAllowsIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = Address();
        await SeedInvitationAsync(scope, email, revokedAt: DateTime.UtcNow);

        // When
        var failure = await Record.ExceptionAsync(() => SeedInvitationAsync(scope, email));

        // Then
        Assert.Null(failure);
    }

    [FunctionalFact]
    public async Task GivenTwoOpenHeimdallInvitationsForOneAddress_WhenInserted_ThenUniqueViolation()
    {
        // Given — Heimdall is a null scope, which COALESCE makes one target: plain nulls never collide
        var email = Address();
        await SeedInvitationAsync(null, email);

        // When
        var failure = await Record.ExceptionAsync(() => SeedInvitationAsync(null, email));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ux_registration_invitation_open_address", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenOpenInvitationsForOneAddressInTwoTargets_WhenInserted_ThenTheDatabaseAllowsThem()
    {
        // Given
        var first = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var second = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = Address();
        await SeedInvitationAsync(first, email);

        // When
        var toSecond = await Record.ExceptionAsync(() => SeedInvitationAsync(second, email));
        var toHeimdall = await Record.ExceptionAsync(() => SeedInvitationAsync(null, email));

        // Then
        Assert.Null(toSecond);
        Assert.Null(toHeimdall);
    }

    [FunctionalFact]
    public async Task GivenAnInvitation_WhenAnotherIsInsertedWithItsCodeHash_ThenUniqueViolation()
    {
        // Given
        var invitation = await SeedInvitationAsync(null, Address());

        // When
        var failure = await RunAsync(
            $"""
             INSERT INTO heimdall.registration_invitation (public_id, email, code_hash, expires_at)
             VALUES ('{Guid.NewGuid()}', '{Address()}', '{invitation.CodeHash}', now() + interval '1 day')
             """);

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ix_registration_invitation_code_hash", refusal.ConstraintName);
    }

    // §4.11: at most five wrong-address attempts, and at most one end

    [FunctionalFact]
    public async Task GivenAnExhaustedInvitation_WhenASixthAttemptIsCharged_ThenCheckViolation()
    {
        // Given
        var invitation = await SeedInvitationAsync(null, Address(), failedAttempts: RegistrationInvitation.MaxFailedAttempts);

        // When
        var failure = await RunAsync(
            $"UPDATE heimdall.registration_invitation SET failed_attempts = failed_attempts + 1 WHERE id = {invitation.Id}");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_registration_invitation_attempts", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAUsedInvitation_WhenItIsRevoked_ThenCheckViolation()
    {
        // Given
        var invitation = await SeedInvitationAsync(null, Address(), usedAt: DateTime.UtcNow);

        // When
        var failure = await RunAsync(
            $"UPDATE heimdall.registration_invitation SET revoked_at = now() WHERE id = {invitation.Id}");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_registration_invitation_one_end", refusal.ConstraintName);
    }

    // FR-RI-06: one settings row, never in an open mode

    [FunctionalTheory]
    [InlineData("INSERT INTO heimdall.system_settings (id, registration_mode, updated_at) VALUES (2, 2, now())",
        "ck_system_settings_singleton")]
    [InlineData("UPDATE heimdall.system_settings SET registration_mode = 1 WHERE id = 1",
        "ck_system_settings_registration_mode")]
    [InlineData("UPDATE heimdall.system_settings SET registration_mode = 3 WHERE id = 1",
        "ck_system_settings_registration_mode")]
    public async Task GivenSystemSettings_WhenASecondRowOrOpenModeIsInserted_ThenCheckViolation(
        string statement, string constraint)
    {
        // Given — the row the migration created

        // When
        var failure = await RunRolledBackAsync(statement);

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal(constraint, refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenSystemSettings_WhenHeimdallIsClosed_ThenTheDatabaseAllowsIt()
    {
        // Given / When — rolled back, so the shared row keeps its mode
        var failure = await RunRolledBackAsync("UPDATE heimdall.system_settings SET registration_mode = 0 WHERE id = 1");

        // Then
        Assert.Null(failure);
    }

    // Hard deletes

    [FunctionalFact]
    public async Task GivenAnInvitation_WhenItsSenderIsHardDeleted_ThenItSurvivesWithoutASender()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var sender = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "sender", Owns = [scope] });
        var invitation = await SeedInvitationAsync(scope, Address(), sender);

        // When
        Assert.Null(await RunAsync($"DELETE FROM heimdall.person WHERE id = {sender.Id}"));

        // Then
        var stored = await ReloadAsync(invitation);
        Assert.NotNull(stored);
        Assert.Null(stored.InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenAnInvitation_WhenItsScopeIsHardDeleted_ThenItGoesWithIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var invitation = await SeedInvitationAsync(scope, Address());

        // When
        Assert.Null(await RunAsync($"DELETE FROM heimdall.scope WHERE id = {scope.Id}"));

        // Then
        Assert.Null(await ReloadAsync(invitation));
    }
}
