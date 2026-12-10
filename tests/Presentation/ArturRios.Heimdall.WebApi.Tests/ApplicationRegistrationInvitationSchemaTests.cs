using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     What the database holds for applications that send registration invitations (UC-83, FR-AP-17, FR-RI-26),
///     against real PostgreSQL: the permission is off unless set, an invitation has at most one sender, an
///     invitation outlives the hard delete of the application that sent it, and the audit trail can name an
///     application as its actor.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class ApplicationRegistrationInvitationSchemaTests(PostgresFixture db)
{
    private const string CheckViolation = "23514";

    private static string Address() => $"invitee-{Guid.NewGuid():N}@test.local";

    private async Task<RegistrationInvitation> SeedInvitationAsync(
        Scope scope, Person? person = null, Application? application = null)
    {
        await using var context = db.CreateContext();
        var now = DateTime.UtcNow;
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = Address(),
            CodeHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            InvitedByPersonId = person?.Id,
            InvitedByApplicationId = application?.Id,
            CreatedAt = now,
            ExpiresAt = now.AddDays(7)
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

    [FunctionalFact]
    public async Task GivenANewApplication_WhenStored_ThenItMayNotSendInvitations()
    {
        // Given an application stored without saying anything about invitations
        var (_, _, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(db);

        // When it is read back
        await using var context = db.CreateContext();
        var stored = await context.Applications.AsNoTracking().SingleAsync(x => x.Id == application.Id);

        // Then the permission is off (FR-AP-17)
        Assert.False(stored.CanSendRegistrationInvitations);
    }

    [FunctionalFact]
    public async Task GivenAnInvitationWithBothSenders_WhenStored_ThenTheCheckConstraintRefusesIt()
    {
        // Given an application and its owner, both of the scope
        var (scope, owner, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(db);

        // When one invitation names both as its sender
        var failure = await Record.ExceptionAsync(() => SeedInvitationAsync(scope, owner, application));

        // Then the database refuses it
        var refusal = Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_registration_invitation_one_sender", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAnApplicationThatSentAnInvitation_WhenHardDeleted_ThenTheInvitationStandsWithNoSender()
    {
        // Given an invitation the application sent
        var (scope, _, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(db);
        var invitation = await SeedInvitationAsync(scope, application: application);

        // When the application is hard deleted
        Assert.Null(await RunAsync($"DELETE FROM heimdall.application WHERE id = {application.Id}"));

        // Then the invitation stands, still open, with no sender
        await using var context = db.CreateContext();
        var stored = await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
        Assert.Null(stored.InvitedByApplicationId);
        Assert.Null(stored.UsedAt);
        Assert.Null(stored.RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenAnAuditEntryWithAnApplicationActor_WhenStored_ThenItReadsBack()
    {
        // Given an entry an application's request wrote
        var applicationId = Guid.NewGuid();
        var entry = new AuditLog
        {
            PublicId = Guid.NewGuid(),
            ActorApplicationId = applicationId,
            Action = "RegistrationInvitationSent",
            TargetId = Guid.NewGuid(),
            Succeeded = true,
            CreatedAt = DateTime.UtcNow
        };
        await using (var context = db.CreateContext())
        {
            context.AuditLogs.Add(entry);
            await context.SaveChangesAsync();
        }

        // When it is read back
        await using var reader = db.CreateContext();
        var stored = await reader.AuditLogs.AsNoTracking().SingleAsync(x => x.PublicId == entry.PublicId);

        // Then it names the application and no person
        Assert.Equal(applicationId, stored.ActorApplicationId);
        Assert.Null(stored.ActorPersonId);
        Assert.Null(stored.ActorRole);
    }

    [FunctionalTheory]
    [InlineData("NULL")]
    [InlineData("gen_random_uuid()")]
    public async Task GivenAnAuditEntryWithAnApplicationActor_WhenTheActorIsChanged_ThenTheDatabaseRefuses(
        string newValue)
    {
        // Given an entry an application's request wrote, old enough for a person's attribution to be cleared
        var entry = Guid.NewGuid();
        Assert.Null(await RunAsync(
            "INSERT INTO heimdall.audit_log (public_id, actor_application_id, action, succeeded, created_at) " +
            $"VALUES ('{entry}', gen_random_uuid(), 'RegistrationInvitationSent', true, now() - interval '400 days')"));

        // When its application actor is cleared or reassigned
        var failure = await RunAsync(
            $"UPDATE heimdall.audit_log SET actor_application_id = {newValue} WHERE public_id = '{entry}'");

        // Then it is refused: an application is not a person, and what happened is immutable (NFR-09)
        var refusal = Assert.IsType<PostgresException>(failure);
        Assert.Equal("23001", refusal.SqlState);
    }
}
