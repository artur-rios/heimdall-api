using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     <see cref="RegistrationInvitations" /> against real PostgreSQL (FR-RI-08, FR-RI-10, FR-RI-11, NFR-27):
///     opening revokes the address's earlier code in the same transaction, under the partial unique index; of
///     racing spends and charges on one invitation only those its state still allows take effect.
/// </summary>
/// <remarks>
///     The Heimdall target (a null scope) is one slot per address across the whole suite's database, so every
///     test invents its own address.
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class RegistrationInvitationsPersistenceTests(PostgresFixture db)
{
    private static string NewAddress() => $"invitee-{Guid.NewGuid():N}@test.local";

    private async Task<RegistrationInvitation> InsertAsync(
        long? scopeId, string email, DateTime createdAt, DateTime expiresAt, int failedAttempts = 0)
    {
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Kind = scopeId is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = InvitationCode.New().Hash,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            FailedAttempts = failedAttempts
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private Task<RegistrationInvitation> InsertOpenAsync(long? scopeId, string email, int failedAttempts = 0) =>
        InsertAsync(scopeId, email, DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddDays(7), failedAttempts);

    private async Task<RegistrationInvitation> StoredAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
    }

    private async Task<List<RegistrationInvitation>> OfAddressAsync(long? scopeId, string email)
    {
        await using var context = db.CreateContext();
        var address = email.ToLowerInvariant();
        return await context.RegistrationInvitations.AsNoTracking()
            .Where(x => x.ScopeId == scopeId && x.Email.ToLower() == address)
            .OrderBy(x => x.Id)
            .ToListAsync();
    }

    private async Task<RegistrationInvitation> OpenAsync(long? scopeId, string email, string codeHash, DateTime now)
    {
        await using var context = db.CreateContext();
        return await new RegistrationInvitations(context)
            .OpenAsync(scopeId, email, codeHash, null, now, now.AddDays(7),
                scopeId is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser);
    }

    /// <summary>Spends with a fresh context and a fresh copy of the row, as a registration request would.</summary>
    private async Task<bool> SpendAsync(string codeHash, string email)
    {
        await using var context = db.CreateContext();
        var port = new RegistrationInvitations(context);
        var invitation = await port.FindByHashAsync(codeHash);
        return invitation is not null &&
               await port.TrySpendAsync(invitation, email, DateTime.UtcNow, Guid.NewGuid(), null);
    }

    [FunctionalFact]
    public async Task GivenAnExpiredInvitation_WhenTheAddressIsInvitedAgain_ThenTheOldOneListsAsExpiredAndOnlyTheNewCodeWorks()
    {
        // Given — Review Focus 3: the expired row still holds the address's slot in the partial unique index
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = NewAddress();
        var now = DateTime.UtcNow;
        var expired = await InsertAsync(scope.Id, email, now.AddDays(-8), now.AddDays(-1));
        var code = InvitationCode.New();

        // When — re-invited in another case
        var opened = await OpenAsync(scope.Id, email.ToUpperInvariant(), code.Hash, now);

        // Then the old one is closed but still lists as Expired, and only the new code spends
        var old = await StoredAsync(expired);
        Assert.Equal(now, old.RevokedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(RegistrationInvitationStatuses.Expired, old.StatusAt(now));
        Assert.Equal(RegistrationInvitationStatuses.Pending, (await StoredAsync(opened)).StatusAt(now));
        Assert.Equal(2, (await OfAddressAsync(scope.Id, email)).Count);
        Assert.False(await SpendAsync(expired.CodeHash, email));
        Assert.True(await SpendAsync(code.Hash, email));
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenTheAddressIsInvitedAgain_ThenTheOldOneIsRevokedAndListsAsRevoked()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = NewAddress();
        var earlier = await InsertOpenAsync(scope.Id, email);
        var now = DateTime.UtcNow;

        // When
        var opened = await OpenAsync(scope.Id, email, InvitationCode.New().Hash, now);

        // Then (FR-RI-08) the address never holds two working codes
        Assert.Equal(RegistrationInvitationStatuses.Revoked, (await StoredAsync(earlier)).StatusAt(now));
        var open = Assert.Single(await OfAddressAsync(scope.Id, email), x => x.RevokedAt == null);
        Assert.Equal(opened.PublicId, open.PublicId);
        Assert.Equal(email, open.Email);
        Assert.Equal(now.AddDays(7), open.ExpiresAt, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnExhaustedInvitation_WhenTheAddressIsInvitedAgain_ThenTheOldOneListsAsExhausted()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = NewAddress();
        var exhausted = await InsertOpenAsync(scope.Id, email, RegistrationInvitation.MaxFailedAttempts);
        var now = DateTime.UtcNow;

        // When
        await OpenAsync(scope.Id, email, InvitationCode.New().Hash, now);

        // Then
        Assert.Equal(RegistrationInvitationStatuses.Exhausted, (await StoredAsync(exhausted)).StatusAt(now));
    }

    [FunctionalFact]
    public async Task GivenTheSameAddressInvitedToAScopeAndToHeimdall_WhenHeimdallInvitesAgain_ThenOnlyHeimdallsIsRevoked()
    {
        // Given — each target has its own slot per address
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var email = NewAddress();
        var scoped = await InsertOpenAsync(scope.Id, email);
        var heimdall = await InsertOpenAsync(null, email);

        // When
        var opened = await OpenAsync(null, email, InvitationCode.New().Hash, DateTime.UtcNow);

        // Then
        Assert.Null((await StoredAsync(scoped)).RevokedAt);
        Assert.NotNull((await StoredAsync(heimdall)).RevokedAt);
        Assert.Null((await StoredAsync(opened)).ScopeId);
    }

    [FunctionalFact]
    public async Task GivenTwoSimultaneousOpensOfOneAddress_WhenBothRun_ThenExactlyOneCodeRemainsOpen()
    {
        // Given
        var email = NewAddress();
        var now = DateTime.UtcNow;
        await using var first = db.CreateContext();
        await using var second = db.CreateContext();

        // When — whichever loses the partial unique index retries once and revokes the winner
        var opened = await Task.WhenAll(
            new RegistrationInvitations(first).OpenAsync(null, email, InvitationCode.New().Hash, null, now, now.AddDays(7),
                RegistrationInvitationKinds.SystemAdmin),
            new RegistrationInvitations(second).OpenAsync(null, email, InvitationCode.New().Hash, null, now, now.AddDays(7),
                RegistrationInvitationKinds.SystemAdmin));

        // Then
        var rows = await OfAddressAsync(null, email);
        Assert.Equal(2, rows.Count);
        var open = Assert.Single(rows, x => x.RevokedAt == null);
        Assert.Contains(opened, x => x.PublicId == open.PublicId);
    }

    [FunctionalFact]
    public async Task GivenAnotherOpenCommittedBetweenTheRevokeAndTheInsert_WhenOpening_ThenItRetriesAndRevokesThatOne()
    {
        // Given — just before this open inserts, a simultaneous one of the same address commits first
        var email = NewAddress();
        var now = DateTime.UtcNow;
        RegistrationInvitation? other = null;
        await using var context = db.CreateContext(new BeforeFirstCommand("INSERT", async () =>
        {
            other = await OpenAsync(null, email, InvitationCode.New().Hash, now);
        }));

        // When — the partial unique index refuses the insert, and the open is retried once
        var opened = await new RegistrationInvitations(context)
            .OpenAsync(null, email, InvitationCode.New().Hash, null, now, now.AddDays(7),
                RegistrationInvitationKinds.SystemAdmin);

        // Then
        Assert.NotNull(other);
        Assert.NotNull((await StoredAsync(other)).RevokedAt);
        var open = Assert.Single(await OfAddressAsync(null, email), x => x.RevokedAt == null);
        Assert.Equal(opened.PublicId, open.PublicId);
        Assert.Equal(opened.Id, open.Id);
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenTwoSpendsRace_ThenExactlyOneSucceeds()
    {
        // Given
        var email = NewAddress();
        var invitation = await InsertOpenAsync(null, email);

        // When
        var results = await Task.WhenAll(SpendAsync(invitation.CodeHash, email), SpendAsync(invitation.CodeHash, email));

        // Then
        Assert.Single(results, spent => spent);
        var stored = await StoredAsync(invitation);
        Assert.NotNull(stored.UsedAt);
        Assert.NotNull(stored.RegisteredPersonPublicId);
        Assert.Equal(RegistrationInvitationStatuses.Used, stored.StatusAt(DateTime.UtcNow));
    }

    [FunctionalFact]
    public async Task GivenARevocationCommittedAfterTheSpendReadIt_WhenSpending_ThenRefused()
    {
        // Given
        var email = NewAddress();
        var invitation = await InsertOpenAsync(null, email);
        await using var context = db.CreateContext(new BeforeFirstUpdate(async () =>
        {
            await using var other = db.CreateContext();
            Assert.True(await new RegistrationInvitations(other).TryRevokeAsync(invitation, DateTime.UtcNow));
        }));
        var port = new RegistrationInvitations(context);
        var read = (await port.FindByHashAsync(invitation.CodeHash))!;

        // When
        var spent = await port.TrySpendAsync(read, email, DateTime.UtcNow, Guid.NewGuid(), null);

        // Then
        Assert.False(spent);
        var stored = await StoredAsync(invitation);
        Assert.Null(stored.UsedAt);
        Assert.NotNull(stored.RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenAnotherAddress_WhenSpending_ThenRefusedAndNothingWritten()
    {
        // Given
        var email = NewAddress();
        var invitation = await InsertOpenAsync(null, email);

        // When
        var spent = await SpendAsync(invitation.CodeHash, NewAddress());

        // Then
        Assert.False(spent);
        Assert.Null((await StoredAsync(invitation)).UsedAt);
    }

    [FunctionalFact]
    public async Task GivenTheInvitedAddressInOtherCase_WhenSpending_ThenSpent()
    {
        // Given
        var email = NewAddress();
        var invitation = await InsertOpenAsync(null, email);

        // When
        var spent = await SpendAsync(invitation.CodeHash, email.ToUpperInvariant());

        // Then
        Assert.True(spent);
    }

    [FunctionalFact]
    public async Task GivenFourChargedAttempts_WhenTwoChargesRace_ThenFailedAttemptsIsFiveAndTheCodeIsClosed()
    {
        // Given
        var email = NewAddress();
        var invitation = await InsertOpenAsync(null, email, failedAttempts: RegistrationInvitation.MaxFailedAttempts - 1);

        async Task<bool> ChargeAsync()
        {
            await using var context = db.CreateContext();
            var port = new RegistrationInvitations(context);
            var read = (await port.FindByHashAsync(invitation.CodeHash))!;
            return await port.TryChargeWrongAddressAsync(read, DateTime.UtcNow);
        }

        // When
        var results = await Task.WhenAll(ChargeAsync(), ChargeAsync());

        // Then — the fifth charge exhausts it, the sixth is refused, and the code no longer spends
        Assert.Single(results, charged => charged);
        var stored = await StoredAsync(invitation);
        Assert.Equal(RegistrationInvitation.MaxFailedAttempts, stored.FailedAttempts);
        Assert.Equal(RegistrationInvitationStatuses.Exhausted, stored.StatusAt(DateTime.UtcNow));
        Assert.False(await SpendAsync(invitation.CodeHash, email));
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenRevokedTwice_ThenOnlyTheFirstTakes()
    {
        // Given
        var invitation = await InsertOpenAsync(null, NewAddress());
        await using var context = db.CreateContext();
        var port = new RegistrationInvitations(context);
        var read = (await port.FindByHashAsync(invitation.CodeHash))!;

        // When
        var first = await port.TryRevokeAsync(read, DateTime.UtcNow);
        var second = await port.TryRevokeAsync(read, DateTime.UtcNow);

        // Then
        Assert.True(first);
        Assert.False(second);
        Assert.NotNull(read.RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenAnInvitationSentByAPerson_WhenThatPersonIsForgotten_ThenItStandsWithoutASender()
    {
        // Given
        var inviter = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "inviter" });
        RegistrationInvitation invitation;

        await using (var setup = db.CreateContext())
        {
            invitation = await new RegistrationInvitations(setup)
                .OpenAsync(null, NewAddress(), InvitationCode.New().Hash, inviter.Id, DateTime.UtcNow, DateTime.UtcNow.AddDays(7),
                    RegistrationInvitationKinds.SystemAdmin);
        }

        Assert.Equal(inviter.Id, (await StoredAsync(invitation)).InvitedByPersonId);
        await using var context = db.CreateContext();

        // When
        await new RegistrationInvitations(context).ForgetPersonsAsync([inviter.Id]);

        // Then
        var stored = await StoredAsync(invitation);
        Assert.Null(stored.InvitedByPersonId);
        Assert.Null(stored.RevokedAt);
    }

    private async Task<RegistrationInvitation> InsertUsedAsync(Guid? personPublicId, Guid? googleUserPublicId)
    {
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            Email = NewAddress(),
            CodeHash = InvitationCode.New().Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-3),
            ExpiresAt = DateTime.UtcNow.AddDays(4),
            UsedAt = DateTime.UtcNow.AddDays(-2),
            RegisteredPersonPublicId = personPublicId,
            RegisteredGoogleUserPublicId = googleUserPublicId
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private async Task<bool> ExistsAsync(RegistrationInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AnyAsync(x => x.Id == invitation.Id);
    }

    [FunctionalFact]
    public async Task GivenAnInvitationThatRegisteredAPerson_WhenThatPersonIsForgotten_ThenItIsDeletedAndOthersStand()
    {
        // Given — a used invitation holds the registrant's address beside their public id
        var registrant = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "registrant" });
        var other = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "registrant" });
        var theirs = await InsertUsedAsync(registrant.PublicId, null);
        var others = await InsertUsedAsync(other.PublicId, null);
        await using var context = db.CreateContext();

        // When
        await new RegistrationInvitations(context).ForgetPersonsAsync([registrant.Id]);

        // Then
        Assert.False(await ExistsAsync(theirs));
        Assert.True(await ExistsAsync(others));
    }

    [FunctionalFact]
    public async Task GivenAnInvitationThatRegisteredAGoogleUser_WhenThatGoogleUserIsForgotten_ThenItIsDeletedAndOthersStand()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        GoogleUser registrant;

        await using (var setup = db.CreateContext())
        {
            registrant = new GoogleUser
            {
                PublicId = Guid.NewGuid(),
                GoogleId = Guid.NewGuid().ToString("N"),
                Name = "Registrant",
                Email = NewAddress(),
                ScopeId = scope.Id
            };
            setup.GoogleUsers.Add(registrant);
            await setup.SaveChangesAsync();
        }

        var theirs = await InsertUsedAsync(null, registrant.PublicId);
        var others = await InsertUsedAsync(null, Guid.NewGuid());
        await using var context = db.CreateContext();

        // When
        await new RegistrationInvitations(context).ForgetGoogleUsersAsync([registrant.Id]);

        // Then
        Assert.False(await ExistsAsync(theirs));
        Assert.True(await ExistsAsync(others));
    }

    [FunctionalFact]
    public async Task GivenACustomerKindWithAGrant_WhenOpened_ThenTheKindAndGrantAreStored()
    {
        // Given
        var email = NewAddress();
        var now = DateTime.UtcNow;
        var until = now.AddMonths(3);
        await using var context = db.CreateContext();

        // When
        var opened = await new RegistrationInvitations(context).OpenAsync(null, email, InvitationCode.New().Hash, null,
            now, now.AddDays(7), RegistrationInvitationKinds.Customer, Plan.ScaleId, until);

        // Then
        await using var reader = db.CreateContext();
        var stored = await reader.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.Id == opened.Id);
        Assert.Equal(RegistrationInvitationKinds.Customer, stored.Kind);
        Assert.Equal(Plan.ScaleId, stored.ComplimentaryPlanId);
        Assert.Equal(until, stored.ComplimentaryUntil!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnApplicationSender_WhenOpened_ThenInvitedByApplicationIdIsStoredAndNoPerson()
    {
        // Given an application of an invite-only scope (FR-RI-26)
        var (scope, _, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(db);
        var email = NewAddress();
        var now = DateTime.UtcNow;

        // When it opens an invitation
        await using var context = db.CreateContext();
        var opened = await new RegistrationInvitations(context).OpenAsync(
            scope.Id, email, InvitationCode.New().Hash, null, now, now.AddDays(7), RegistrationInvitationKinds.ScopeUser,
            invitedByApplicationId: application.Id);

        // Then the row names the application as its sender
        var stored = await StoredAsync(opened);
        Assert.Equal(application.Id, stored.InvitedByApplicationId);
        Assert.Null(stored.InvitedByPersonId);
    }
}
