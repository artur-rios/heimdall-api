using System.Data.Common;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     <see cref="ScopeOwnerInvitations" /> against real PostgreSQL (FR-SC-17, FR-SC-18): opening is
///     idempotent per pair and closes an expired row first, acceptance ends the invitation and inserts the
///     ownership in one transaction, and of any number of racing answers exactly one wins.
/// </summary>
/// <remarks>
///     <para>
///         The accept-against-withdraw race is made deterministic as <c>ApplicationCredentialRaceTests</c>
///         makes its own: just before the accepting context sends its first <c>UPDATE</c>, a
///         <see cref="BeforeFirstUpdate" /> interceptor withdraws the invitation through a second connection
///         and commits.
///     </para>
///     <para>
///         Each condition of <see cref="ScopeOwnerInvitation.EligibleInvitee" />, and the scope's and the
///         invitation's own, has a test of its own proving the conditional <c>UPDATE</c> refuses it.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class ScopeOwnerInvitationsTests(PostgresFixture db)
{
    private static ScopeOwnerInvitation New(Scope scope, Person invitee, Person? inviter, DateTime createdAt,
        DateTime expiresAt) => new()
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = invitee.Id,
            InvitedByPersonId = inviter?.Id,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt
        };

    private static ScopeOwnerInvitation New(Scope scope, Person invitee, Person? inviter) =>
        New(scope, invitee, inviter, DateTime.UtcNow, DateTime.UtcNow.AddDays(7));

    private async Task<ScopeOwnerInvitation> InsertAsync(ScopeOwnerInvitation invitation)
    {
        await using var context = db.CreateContext();
        context.ScopeOwnerInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private async Task<ScopeOwnerInvitation> StoredAsync(ScopeOwnerInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await context.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
    }

    private async Task<List<ScopeOwnerInvitation>> OfPairAsync(Scope scope, Person invitee)
    {
        await using var context = db.CreateContext();
        return await context.ScopeOwnerInvitations.AsNoTracking()
            .Where(x => x.ScopeId == scope.Id && x.InviteePersonId == invitee.Id)
            .ToListAsync();
    }

    private async Task<int> OwnershipCountAsync(Scope scope, Person person)
    {
        await using var context = db.CreateContext();
        return await context.ScopeOwners.CountAsync(x => x.ScopeId == scope.Id && x.PersonId == person.Id);
    }

    private async Task<(Scope Scope, Person Inviter, Person Invitee)> SeedAsync()
    {
        var scope = await Seeds.ScopeAsync(db);
        var inviter = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin", Owns = [scope] });
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        return (scope, inviter, invitee);
    }

    /// <summary>Changes the invitee's row behind the port's back, as another request would have.</summary>
    private async Task UpdateInviteeAsync(Person invitee, Action<UpdateSettersBuilder<Person>> set)
    {
        await using var context = db.CreateContext();
        await context.Persons.Where(x => x.Id == invitee.Id).ExecuteUpdateAsync(set);
    }

    /// <summary>Accepts with a fresh context, as the invitee's own request would.</summary>
    private async Task<bool> AcceptAsync(ScopeOwnerInvitation invitation)
    {
        await using var context = db.CreateContext();
        return await new ScopeOwnerInvitations(context).TryAcceptAsync(invitation, DateTime.UtcNow);
    }

    [FunctionalFact]
    public async Task GivenNoInvitation_WhenOpening_ThenOneIsCreated()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        await using var context = db.CreateContext();

        // When
        var opening = await new ScopeOwnerInvitations(context).OpenAsync(New(scope, invitee, inviter), DateTime.UtcNow);

        // Then
        Assert.True(opening.Created);
        var stored = Assert.Single(await OfPairAsync(scope, invitee));
        Assert.Equal(opening.Invitation.PublicId, stored.PublicId);
        Assert.Null(stored.EndedAt);
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenOpeningAgain_ThenTheOpenOneIsReturnedAndNothingIsInserted()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var open = await InsertAsync(New(scope, invitee, inviter));
        await using var context = db.CreateContext();

        // When
        var opening = await new ScopeOwnerInvitations(context).OpenAsync(New(scope, invitee, inviter), DateTime.UtcNow);

        // Then
        Assert.False(opening.Created);
        Assert.Equal(open.PublicId, opening.Invitation.PublicId);
        Assert.Single(await OfPairAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnInvitationThatExpiredUnanswered_WhenOpeningAgain_ThenItEndsAtItsExpiryAndANewOneOpens()
    {
        // Given — Review Focus 2: the expired row still holds the pair's slot in the partial unique index
        var (scope, inviter, invitee) = await SeedAsync();
        var now = DateTime.UtcNow;
        var expired = await InsertAsync(New(scope, invitee, inviter, now.AddDays(-8), now.AddDays(-1)));
        await using var context = db.CreateContext();

        // When
        var opening = await new ScopeOwnerInvitations(context).OpenAsync(New(scope, invitee, inviter), now);

        // Then
        Assert.True(opening.Created);
        Assert.NotEqual(expired.PublicId, opening.Invitation.PublicId);
        var closed = await StoredAsync(expired);
        Assert.Equal(closed.ExpiresAt, closed.EndedAt);
        Assert.Null(closed.Outcome);
        Assert.Equal(2, (await OfPairAsync(scope, invitee)).Count);
    }

    [FunctionalFact]
    public async Task GivenTwoSimultaneousOpens_WhenBothRun_ThenExactlyOneIsCreated()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        await using var first = db.CreateContext();
        await using var second = db.CreateContext();
        var now = DateTime.UtcNow;

        // When
        var openings = await Task.WhenAll(
            new ScopeOwnerInvitations(first).OpenAsync(New(scope, invitee, inviter), now),
            new ScopeOwnerInvitations(second).OpenAsync(New(scope, invitee, inviter), now));

        // Then — one created, both answering with the same open invitation
        Assert.Single(openings, opening => opening.Created);
        Assert.Equal(openings[0].Invitation.PublicId, openings[1].Invitation.PublicId);
        Assert.Single(await OfPairAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenAccepting_ThenItEndsAcceptedAndTheOwnershipExists()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using var context = db.CreateContext();

        // When
        var accepted = await new ScopeOwnerInvitations(context).TryAcceptAsync(invitation, DateTime.UtcNow);

        // Then
        Assert.True(accepted);
        var stored = await StoredAsync(invitation);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Accepted, stored.Outcome);
        Assert.NotNull(stored.EndedAt);
        Assert.Equal(1, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenASystemAdminInvitee_WhenAccepting_ThenItEndsAcceptedAndTheOwnershipExists()
    {
        // Given — the other role EligibleInvitee admits
        var (scope, inviter, invitee) = await SeedAsync();
        await UpdateInviteeAsync(invitee, set => set.SetProperty(x => x.RoleId, (long)Roles.SystemAdmin));
        var invitation = await InsertAsync(New(scope, invitee, inviter));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.True(accepted);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Accepted, (await StoredAsync(invitation)).Outcome);
        Assert.Equal(1, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAWithdrawalCommittedAfterTheAcceptReadIt_WhenAccepting_ThenRefusedAndNoOwnership()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using var context = db.CreateContext(new BeforeFirstUpdate(() => WithdrawAsync(invitation)));

        // When
        var accepted = await new ScopeOwnerInvitations(context).TryAcceptAsync(invitation, DateTime.UtcNow);

        // Then — the withdrawal stands and nobody was made an owner
        Assert.False(accepted);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Withdrawn, (await StoredAsync(invitation)).Outcome);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenTwoSimultaneousAccepts_WhenBothRun_ThenExactlyOneWins()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using var first = db.CreateContext();
        await using var second = db.CreateContext();
        var now = DateTime.UtcNow;

        // When
        var results = await Task.WhenAll(
            new ScopeOwnerInvitations(first).TryAcceptAsync(await CopyAsync(invitation), now),
            new ScopeOwnerInvitations(second).TryAcceptAsync(await CopyAsync(invitation), now));

        // Then
        Assert.Single(results, accepted => accepted);
        Assert.Equal(1, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenTheInviteeAlreadyOwnsTheScope_WhenAccepting_ThenAcceptedWithOneOwnershipRow()
    {
        // Given — a System Admin added them directly while the invitation was open
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using (var setup = db.CreateContext())
        {
            setup.ScopeOwners.Add(new ScopeOwner { ScopeId = scope.Id, PersonId = invitee.Id });
            await setup.SaveChangesAsync();
        }

        await using var context = db.CreateContext();

        // When
        var accepted = await new ScopeOwnerInvitations(context).TryAcceptAsync(invitation, DateTime.UtcNow);

        // Then
        Assert.True(accepted);
        Assert.Equal(1, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenALogicallyDeletedScope_WhenAccepting_ThenRefusedAndStillOpen()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using (var setup = db.CreateContext())
        {
            await setup.Scopes.Where(x => x.Id == scope.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.IsDeleted, true));
        }

        await using var context = db.CreateContext();

        // When
        var accepted = await new ScopeOwnerInvitations(context).TryAcceptAsync(invitation, DateTime.UtcNow);

        // Then
        Assert.False(accepted);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenALogicallyDeletedInvitee_WhenAccepting_ThenRefusedAndStillOpen()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await UpdateInviteeAsync(invitee, set => set.SetProperty(x => x.IsDeleted, true));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.False(accepted);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAProcessingRestrictedInvitee_WhenAccepting_ThenRefusedAndStillOpen()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await UpdateInviteeAsync(invitee, set => set.SetProperty(x => x.ProcessingRestrictedAt, DateTime.UtcNow));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.False(accepted);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnAnonymisedInvitee_WhenAccepting_ThenRefusedAndStillOpen()
    {
        // Given — anonymised but, for this test alone, not marked deleted, so only AnonymisedAt can refuse it
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await UpdateInviteeAsync(invitee, set => set.SetProperty(x => x.AnonymisedAt, DateTime.UtcNow));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.False(accepted);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnInviteeWhoIsNoLongerAnAdministrator_WhenAccepting_ThenRefusedAndStillOpen()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await UpdateInviteeAsync(invitee, set => set.SetProperty(x => x.RoleId, (long)Roles.User));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.False(accepted);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnExpiredInvitation_WhenAccepting_ThenRefusedAndNothingIsWritten()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var now = DateTime.UtcNow;
        var invitation = await InsertAsync(New(scope, invitee, inviter, now.AddDays(-8), now.AddDays(-1)));

        // When
        var accepted = await AcceptAsync(invitation);

        // Then
        Assert.False(accepted);
        var stored = await StoredAsync(invitation);
        Assert.Null(stored.EndedAt);
        Assert.Null(stored.Outcome);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnAlreadyDeclinedInvitation_WhenAccepting_ThenRefusedAndTheDeclineStands()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = New(scope, invitee, inviter);
        invitation.EndedAt = DateTime.UtcNow;
        invitation.Outcome = ScopeOwnerInvitationOutcomes.Declined;
        await InsertAsync(invitation);

        // When
        var accepted = await AcceptAsync(await CopyAsync(invitation));

        // Then
        Assert.False(accepted);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Declined, (await StoredAsync(invitation)).Outcome);
        Assert.Equal(0, await OwnershipCountAsync(scope, invitee));
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenEndedTwice_ThenOnlyTheFirstOutcomeStands()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using var context = db.CreateContext();
        var invitations = new ScopeOwnerInvitations(context);
        var now = DateTime.UtcNow;

        // When
        var withdrawn = await invitations.TryEndAsync(await CopyAsync(invitation), ScopeOwnerInvitationOutcomes.Withdrawn, now);
        var declined = await invitations.TryEndAsync(await CopyAsync(invitation), ScopeOwnerInvitationOutcomes.Declined, now);

        // Then
        Assert.True(withdrawn);
        Assert.False(declined);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Withdrawn, (await StoredAsync(invitation)).Outcome);
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenEndedAsAccepted_ThenRefusedAndStillOpen()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        await using var context = db.CreateContext();

        // When
        var failure = await Record.ExceptionAsync(() => new ScopeOwnerInvitations(context)
            .TryEndAsync(invitation, ScopeOwnerInvitationOutcomes.Accepted, DateTime.UtcNow));

        // Then — an acceptance must also write the ownership, which only TryAcceptAsync does
        Assert.IsType<ArgumentException>(failure);
        Assert.Null((await StoredAsync(invitation)).EndedAt);
    }

    [FunctionalFact]
    public async Task GivenAnErasedInviteeAndInviter_WhenForgotten_ThenTheInviteesInvitationIsVoidedAndTheInviterCleared()
    {
        // Given — invitee A's open invitation, and an invitation A made to B
        var scope = await Seeds.ScopeAsync(db);
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin", Owns = [scope] });
        var other = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var otherScope = await Seeds.ScopeAsync(db);
        var toErased = await InsertAsync(New(otherScope, erased, other));
        var fromErased = await InsertAsync(New(scope, other, erased));
        await using var context = db.CreateContext();

        // When
        var voided = await new ScopeOwnerInvitations(context).ForgetPersonsAsync([erased.Id], DateTime.UtcNow);

        // Then
        Assert.Equal([toErased.PublicId], voided);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, (await StoredAsync(toErased)).Outcome);
        var stillOpen = await StoredAsync(fromErased);
        Assert.Null(stillOpen.EndedAt);
        Assert.Null(stillOpen.InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenEndedInvitationsToAndFromAnErasedPerson_WhenForgotten_ThenNoneIsVoidedAndTheInviterIsCleared()
    {
        // Given — one the erased person declined, and one they made that was withdrawn
        var scope = await Seeds.ScopeAsync(db);
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin", Owns = [scope] });
        var other = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var otherScope = await Seeds.ScopeAsync(db);
        var declinedAt = OneMinuteAgo();
        var toErased = New(otherScope, erased, other);
        toErased.EndedAt = declinedAt;
        toErased.Outcome = ScopeOwnerInvitationOutcomes.Declined;
        await InsertAsync(toErased);
        var fromErased = New(scope, other, erased);
        fromErased.EndedAt = declinedAt;
        fromErased.Outcome = ScopeOwnerInvitationOutcomes.Withdrawn;
        await InsertAsync(fromErased);
        await using var context = db.CreateContext();

        // When
        var voided = await new ScopeOwnerInvitations(context).ForgetPersonsAsync([erased.Id], DateTime.UtcNow);

        // Then — the ended rows keep how and when they ended; only the inviter goes
        Assert.Empty(voided);
        var declined = await StoredAsync(toErased);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Declined, declined.Outcome);
        Assert.Equal(declinedAt, declined.EndedAt);
        Assert.Equal(other.Id, declined.InvitedByPersonId);
        var withdrawn = await StoredAsync(fromErased);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Withdrawn, withdrawn.Outcome);
        Assert.Equal(declinedAt, withdrawn.EndedAt);
        Assert.Null(withdrawn.InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenNoPersons_WhenForgotten_ThenNothingIsReturnedOrWritten()
    {
        // Given
        var (scope, inviter, invitee) = await SeedAsync();
        var invitation = await InsertAsync(New(scope, invitee, inviter));
        var commands = new CommandCounter();
        await using var context = db.CreateContext(commands);

        // When
        var voided = await new ScopeOwnerInvitations(context).ForgetPersonsAsync([], DateTime.UtcNow);

        // Then
        Assert.Empty(voided);
        Assert.Equal(0, commands.Count);
        var stored = await StoredAsync(invitation);
        Assert.Null(stored.EndedAt);
        Assert.Equal(inviter.Id, stored.InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenAWithdrawalCommittedJustBeforeTheVoid_WhenForgotten_ThenItsIdIsNotReturned()
    {
        // Given — two open invitations to the erased person; one is withdrawn just before the void's first
        // command, which locks the invitations it will write (IScopeCascades). Once that lock is held no answer
        // comes in between: the test below.
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var inviter = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var voidable = await InsertAsync(New(await Seeds.ScopeAsync(db), erased, inviter));
        var withdrawn = await InsertAsync(New(await Seeds.ScopeAsync(db), erased, inviter));
        await using var context = db.CreateContext(new BeforeFirstCommand(InvitationLock, () => WithdrawAsync(withdrawn)));

        // When
        var voided = await new ScopeOwnerInvitations(context).ForgetPersonsAsync([erased.Id], DateTime.UtcNow);

        // Then — only the void that took effect is reported, so only it is audited (G-F7)
        Assert.Equal([voidable.PublicId], voided);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, (await StoredAsync(voidable)).Outcome);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Withdrawn, (await StoredAsync(withdrawn)).Outcome);
    }

    [FunctionalFact]
    public async Task GivenAVoidHoldingItsInvitations_WhenOneIsWithdrawn_ThenTheWithdrawalWaitsAndFindsItVoided()
    {
        // Given — two open invitations to the erased person, and the void held once it has locked them, before
        // it has written either
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var inviter = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Admin", EmailPrefix = "admin" });
        var first = await InsertAsync(New(await Seeds.ScopeAsync(db), erased, inviter));
        var second = await InsertAsync(New(await Seeds.ScopeAsync(db), erased, inviter));
        var hold = new PauseAfter(InvitationLock);
        await using var held = db.CreateContext(hold);
        await using var other = db.CreateContext();
        var copy = await CopyAsync(second);

        // When — an owner withdraws one of them meanwhile
        var (voided, withdrawn, blocked) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => new ScopeOwnerInvitations(held).ForgetPersonsAsync([erased.Id], DateTime.UtcNow),
            other,
            () => new ScopeOwnerInvitations(other).TryEndAsync(copy, ScopeOwnerInvitationOutcomes.Withdrawn, DateTime.UtcNow));

        // Then — the withdrawal waited for the void, which ended both, and wrote nothing (G-F7: both are audited
        // as voided, and neither as withdrawn)
        Assert.True(blocked);
        Assert.False(withdrawn);
        Assert.Equal(new[] { first.PublicId, second.PublicId }.Order(), voided.Order());
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, (await StoredAsync(first)).Outcome);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, (await StoredAsync(second)).Outcome);
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitationCommittedJustBeforeTheInsert_WhenOpening_ThenTheCompetingOneIsReturned()
    {
        // Given — a simultaneous request's invitation commits after this one found none open
        var (scope, inviter, invitee) = await SeedAsync();
        var competing = New(scope, invitee, inviter);
        await using var context = db.CreateContext(new BeforeFirstCommand("INSERT", () => InsertAsync(competing)));

        // When — the partial unique index refuses this insert (23505)
        var opening = await new ScopeOwnerInvitations(context).OpenAsync(New(scope, invitee, inviter), DateTime.UtcNow);

        // Then
        Assert.False(opening.Created);
        Assert.Equal(competing.PublicId, opening.Invitation.PublicId);
        Assert.Equal(competing.PublicId, Assert.Single(await OfPairAsync(scope, invitee)).PublicId);
    }

    /// <summary>The start of the statement that locks the invitations a void will write, in id order.</summary>
    private const string InvitationLock = "SELECT 1 FROM heimdall.scope_owner_invitation";

    /// <summary>A time PostgreSQL stores exactly (whole seconds), distinct from any the port writes.</summary>
    private static DateTime OneMinuteAgo()
    {
        var time = DateTime.UtcNow.AddMinutes(-1);
        return new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary>Counts every command the context sends, for a test that must prove it sent none.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A fresh, untracked copy of the stored row, as a second request would read it.</summary>
    private Task<ScopeOwnerInvitation> CopyAsync(ScopeOwnerInvitation invitation) => StoredAsync(invitation);

    /// <summary>The competing owner's withdrawal: its own connection, committed when this returns.</summary>
    private async Task WithdrawAsync(ScopeOwnerInvitation invitation)
    {
        await using var other = db.CreateContext();
        await other.ScopeOwnerInvitations
            .Where(x => x.Id == invitation.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.EndedAt, DateTime.UtcNow)
                .SetProperty(x => x.Outcome, ScopeOwnerInvitationOutcomes.Withdrawn));
    }
}
