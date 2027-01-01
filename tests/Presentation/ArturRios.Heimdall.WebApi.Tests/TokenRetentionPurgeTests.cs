using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The single-use token purge (NFR-19) against the real database. The handler's unit tests run
///     it over in-memory fakes, which prove the policy but not that the query reaches PostgreSQL —
///     the filter, the ordering, the batch bound and the projection to ids are all composed into one
///     expression that EF has to translate, and a fake evaluates it in memory whatever it says. This
///     runs the same handler over EF repositories on the migrated container.
/// </summary>
/// <remarks>
///     The container is shared by the whole functional collection, so the rows here are seeded a
///     month past expiry while the grace period is left at its seven-day default: no other test
///     leaves a token that old behind, so this run can only reach its own. For the same reason the
///     assertions name the rows this test created rather than counting the tables.
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class TokenRetentionPurgeTests(PostgresFixture fixture)
{
    private static readonly DataRetentionOptions s_retention = new()
    {
        SingleUseTokenGrace = TimeSpan.FromDays(7),
        PurgeBatchSize = 500
    };

    internal static PurgeExpiredTokensCommandHandler Handler(AppDbContext context, DataRetentionOptions? retention = null)
    {
        var passwordResetTokens = new EfRepository<PasswordResetToken, long>(context);
        var emailVerificationTokens = new EfRepository<EmailVerificationToken, long>(context);
        var twoFactorEmailCodes = new EfRepository<TwoFactorEmailCode, long>(context);
        var pendingRegistrations = new EfRepository<PendingRegistration, long>(context);
        var applicationCredentials = new EfRepository<ApplicationCredential, long>(context);
        var attemptNoticeBudgets = new EfRepository<AttemptNoticeBudget, long>(context);
        var googleIdTokenUses = new EfRepository<GoogleIdTokenUse, string>(context);
        var scopeOwnerInvitations = new EfRepository<ScopeOwnerInvitation, long>(context);
        var registrationInvitations = new EfRepository<RegistrationInvitation, long>(context);
        var waitingListEntries = new EfRepository<WaitingListEntry, long>(context);
        var billingEvents = new EfRepository<BillingEvent, long>(context);

        return new PurgeExpiredTokensCommandHandler(
            passwordResetTokens, passwordResetTokens,
            emailVerificationTokens, emailVerificationTokens,
            twoFactorEmailCodes, twoFactorEmailCodes,
            pendingRegistrations, pendingRegistrations,
            applicationCredentials, applicationCredentials,
            attemptNoticeBudgets, attemptNoticeBudgets,
            googleIdTokenUses, googleIdTokenUses,
            scopeOwnerInvitations, scopeOwnerInvitations,
            registrationInvitations, registrationInvitations,
            waitingListEntries, waitingListEntries,
            billingEvents, billingEvents,
            retention ?? s_retention);
    }

    [FunctionalFact]
    public async Task GivenMoreFullBatchesThanTheCap_WhenPurging_ThenPostgreSqlCountsTheRowsStillDue()
    {
        // Given every table purged of what is due, then seven password reset tokens a month past expiry
        await using (var drain = fixture.CreateContext())
        {
            for (var run = 0; run < 20 && (await Handler(drain).HandleAsync(new PurgeExpiredTokensCommand()))
                     .Data!.TotalPurged > 0; run++)
            {
            }
        }

        await using var context = fixture.CreateContext();

        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Backlog Subject",
            Email = $"backlog-{Guid.NewGuid():N}@functional.test",
            RoleId = (long)Roles.User,
            EmailVerified = true
        };
        context.Persons.Add(person);
        await context.SaveChangesAsync();

        context.PasswordResetTokens.AddRange(Enumerable.Range(0, 7).Select(i => new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow.AddDays(-30 - i)
        }));
        await context.SaveChangesAsync();

        // When — a batch of two, two batches
        var output = await Handler(context, s_retention with { PurgeBatchSize = 2, MaxBatchesPerTick = 2 })
            .HandleAsync(new PurgeExpiredTokensCommand());

        // Then — four removed, and the database counted the three still due
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal(4, output.Data!.PasswordResetTokensPurged);
        Assert.Equal(3, output.Data.Backlog);
    }

    [FunctionalFact]
    public async Task GivenTokensPastTheirRetentionPeriod_WhenPurging_ThenTheyAreRemovedAndLiveOnesAreKept()
    {
        // Given a person of this test's own, so nothing here depends on or disturbs the rows another
        // class in the shared container seeded
        await using var context = fixture.CreateContext();

        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Retention Subject",
            Email = $"retention-{Guid.NewGuid():N}@functional.test",
            RoleId = (long)Roles.User,
            EmailVerified = true
        };

        context.Persons.Add(person);
        await context.SaveChangesAsync();

        var longExpired = DateTime.UtcNow.AddDays(-30);
        var live = DateTime.UtcNow.AddHours(1);

        var expiredReset = new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = longExpired
        };
        var liveReset = new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = live
        };
        var expiredVerification = new EmailVerificationToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = longExpired
        };

        var twoFactor = new TwoFactorAuth
        {
            PersonId = person.Id,
            EmailEnabled = true,
            IsActive = true,
            CreatedAt = longExpired,
            UpdatedAt = longExpired
        };

        context.PasswordResetTokens.AddRange(expiredReset, liveReset);
        context.EmailVerificationTokens.Add(expiredVerification);
        context.TwoFactorAuths.Add(twoFactor);
        await context.SaveChangesAsync();

        var expiredCode = new TwoFactorEmailCode
        {
            TwoFactorAuthId = twoFactor.Id,
            CodeHash = [1, 2, 3],
            Salt = [4, 5, 6],
            ExpiresAt = longExpired,
            CreatedAt = longExpired.AddMinutes(-10)
        };

        context.TwoFactorEmailCodes.Add(expiredCode);

        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        await context.SaveChangesAsync();

        PendingRegistration Pending(DateTime expiresAt) => new()
        {
            ScopeId = scope.Id,
            Name = "Pending",
            Email = $"pending-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = expiresAt,
            CreatedAt = expiresAt.AddHours(-24)
        };

        var expiredPending = Pending(longExpired);
        var livePending = Pending(live);
        context.PendingRegistrations.AddRange(expiredPending, livePending);
        await context.SaveChangesAsync();

        // When — the handler runs over EF repositories, so the whole expression is translated to SQL
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then — the run succeeded and reached all four tables
        Assert.True(output.Success);
        Assert.True(output.Data!.PasswordResetTokensPurged >= 1);
        Assert.True(output.Data.EmailVerificationTokensPurged >= 1);
        Assert.True(output.Data.TwoFactorEmailCodesPurged >= 1);
        Assert.True(output.Data.PendingRegistrationsPurged >= 1);

        // And each row past its retention period is gone from the database
        await using var verification = fixture.CreateContext();

        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => x.Id == expiredReset.Id));
        Assert.False(await verification.EmailVerificationTokens.AnyAsync(x => x.Id == expiredVerification.Id));
        Assert.False(await verification.TwoFactorEmailCodes.AnyAsync(x => x.Id == expiredCode.Id));
        Assert.False(await verification.PendingRegistrations.AnyAsync(x => x.Id == expiredPending.Id));

        // While the live token is untouched — a purge never takes a token from a caller still holding it
        Assert.True(await verification.PasswordResetTokens.AnyAsync(x => x.Id == liveReset.Id));
        Assert.True(await verification.PendingRegistrations.AnyAsync(x => x.Id == livePending.Id));

        // And the person the tokens belonged to is not itself a purge target
        Assert.True(await verification.Persons.AnyAsync(x => x.Id == person.Id));
    }

    [FunctionalFact]
    public async Task GivenNoticeBudgetsWhoseWindowEndedLongAgo_WhenPurging_ThenOnlyThoseAreRemoved()
    {
        // Given (FR-SR-14) one budget whose window ended a month ago and one still counting
        await using var context = fixture.CreateContext();

        var ended = new AttemptNoticeBudget
        {
            AddressHash = AttemptNoticeBudget.AddressHashOf($"ended-{Guid.NewGuid():N}@functional.test"),
            NoticesSent = 3,
            WindowEndsAt = DateTime.UtcNow.AddDays(-30)
        };
        var open = new AttemptNoticeBudget
        {
            AddressHash = AttemptNoticeBudget.AddressHashOf($"open-{Guid.NewGuid():N}@functional.test"),
            NoticesSent = 1,
            WindowEndsAt = DateTime.UtcNow.AddHours(12)
        };

        context.AttemptNoticeBudgets.AddRange(ended, open);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.AttemptNoticeBudgetsPurged >= 1);

        await using var verification = fixture.CreateContext();

        Assert.False(await verification.AttemptNoticeBudgets.AnyAsync(x => x.Id == ended.Id));
        Assert.True(await verification.AttemptNoticeBudgets.AnyAsync(x => x.Id == open.Id));
    }

    [FunctionalFact]
    public async Task GivenUsedGoogleIdTokensThatExpiredLongAgo_WhenPurging_ThenOnlyThoseAreRemoved()
    {
        // Given (FR-GO-21) the record of a token that expired a month ago, and of one still live
        await using var context = fixture.CreateContext();

        var expired = new GoogleIdTokenUse
        {
            Id = GoogleIdTokenUse.KeyOf(Guid.NewGuid().ToString("N"), "unused"),
            ExpiresAt = DateTime.UtcNow.AddDays(-30)
        };
        var live = new GoogleIdTokenUse
        {
            Id = GoogleIdTokenUse.KeyOf(Guid.NewGuid().ToString("N"), "unused"),
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        };

        context.GoogleIdTokenUses.AddRange(expired, live);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.GoogleIdTokenUsesPurged >= 1);

        await using var verification = fixture.CreateContext();

        Assert.False(await verification.GoogleIdTokenUses.AnyAsync(x => x.Id == expired.Id));
        Assert.True(await verification.GoogleIdTokenUses.AnyAsync(x => x.Id == live.Id));
    }

    [FunctionalFact]
    public async Task GivenNothingPastItsRetentionPeriod_WhenPurging_ThenTheRunSucceedsAndRemovesNothing()
    {
        // Given only a live token
        await using var context = fixture.CreateContext();

        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Retention Subject",
            Email = $"retention-live-{Guid.NewGuid():N}@functional.test",
            RoleId = (long)Roles.User,
            EmailVerified = true
        };

        context.Persons.Add(person);
        await context.SaveChangesAsync();

        var liveVerification = new EmailVerificationToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };

        context.EmailVerificationTokens.Add(liveVerification);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then — a run with nothing to do is a success, not a failure
        Assert.True(output.Success);
        Assert.Empty(output.Errors);

        await using var verification = fixture.CreateContext();

        Assert.True(await verification.EmailVerificationTokens.AnyAsync(x => x.Id == liveVerification.Id));
    }

    [FunctionalFact]
    public async Task GivenSpentApplicationCredentials_WhenPurging_ThenOnlyTheLiveOneRemains()
    {
        // Given an application with one credential revoked well past the grace, one expired well
        // past it, and one live
        var (_, _, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var longAgo = DateTime.UtcNow.AddDays(-30);
        var (revoked, _) = await ApplicationSeeds.SeedCredentialAsync(fixture, application, revokedAt: longAgo);
        var (expired, _) = await ApplicationSeeds.SeedCredentialAsync(fixture, application, expiresAt: longAgo);
        var (live, _) = await ApplicationSeeds.SeedCredentialAsync(fixture, application);

        // When
        await using var context = fixture.CreateContext();
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.ApplicationCredentialsPurged >= 2);
        var remaining = await ApplicationSeeds.CredentialsOfAsync(fixture, application);
        Assert.Equal([live.PublicId], remaining.Select(x => x.PublicId));
        Assert.DoesNotContain(remaining, x => x.PublicId == revoked.PublicId || x.PublicId == expired.PublicId);
    }

    [FunctionalFact]
    public async Task GivenScopeOwnerInvitationsPastNinetyDays_WhenPurging_ThenTheyAreRemovedAndRecentOnesKept()
    {
        // Given — a scope and invitee of this test's own
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        var invitee = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Invitee",
            Email = $"invitee-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            RoleId = (long)Roles.ScopeAdmin
        };
        context.Persons.Add(invitee);
        await context.SaveChangesAsync();
        var now = DateTime.UtcNow;
        var old = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = invitee.Id,
            CreatedAt = now.AddDays(-100),
            ExpiresAt = now.AddDays(-93),
            EndedAt = now.AddDays(-91),
            Outcome = ScopeOwnerInvitationOutcomes.Declined
        };
        var lapsed = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = invitee.Id,
            CreatedAt = now.AddDays(-98),
            ExpiresAt = now.AddDays(-91)
        };
        var recent = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = invitee.Id,
            CreatedAt = now.AddDays(-12),
            ExpiresAt = now.AddDays(-5),
            EndedAt = now.AddDays(-10),
            Outcome = ScopeOwnerInvitationOutcomes.Withdrawn
        };
        context.ScopeOwnerInvitations.AddRange(old, lapsed, recent);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.ScopeOwnerInvitationsPurged >= 2);
        await using var check = fixture.CreateContext();
        var left = await check.ScopeOwnerInvitations.AsNoTracking()
            .Where(x => x.ScopeId == scope.Id).Select(x => x.PublicId).ToListAsync();
        Assert.Equal([recent.PublicId], left);
    }

    [FunctionalFact]
    public async Task GivenInvitationsEndedThirtyOneAndTwentyNineDaysAgo_WhenPurged_ThenOnlyTheOlderIsRemoved()
    {
        // Given — used, revoked, expired and still-pending invitations of this test's own
        await using var context = fixture.CreateContext();
        var now = DateTime.UtcNow;

        RegistrationInvitation Invitation(DateTime expiresAt, DateTime? usedAt = null, DateTime? revokedAt = null) => new()
        {
            PublicId = Guid.NewGuid(),
            Email = $"purge-{Guid.NewGuid():N}@functional.test",
            CodeHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            CreatedAt = now.AddDays(-60),
            ExpiresAt = expiresAt,
            UsedAt = usedAt,
            RevokedAt = revokedAt
        };

        var usedOld = Invitation(now.AddDays(-20), usedAt: now.AddDays(-31));
        var revokedOld = Invitation(now.AddDays(-20), revokedAt: now.AddDays(-31));
        var expiredOld = Invitation(now.AddDays(-31));
        var usedNew = Invitation(now.AddDays(-20), usedAt: now.AddDays(-29));
        var revokedNew = Invitation(now.AddDays(-20), revokedAt: now.AddDays(-29));
        var expiredNew = Invitation(now.AddDays(-29));
        // Expired, then revoked later by a new send to the address: it ended at its expiry, the earlier of the two
        var expiredThenRevokedOld = Invitation(now.AddDays(-31), revokedAt: now.AddDays(-1));
        var expiredThenRevokedNew = Invitation(now.AddDays(-29), revokedAt: now.AddDays(-1));
        var pending = Invitation(now.AddDays(5));
        context.RegistrationInvitations.AddRange(
            usedOld, revokedOld, expiredOld, expiredThenRevokedOld,
            usedNew, revokedNew, expiredNew, expiredThenRevokedNew, pending);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.RegistrationInvitationsPurged >= 4);
        await using var check = fixture.CreateContext();
        var ids = new[]
            {
                usedOld, revokedOld, expiredOld, expiredThenRevokedOld,
                usedNew, revokedNew, expiredNew, expiredThenRevokedNew, pending
            }
            .Select(x => x.PublicId).ToList();
        var left = await check.RegistrationInvitations.AsNoTracking()
            .Where(x => ids.Contains(x.PublicId)).Select(x => x.PublicId).ToListAsync();
        Assert.Equal(
            new[] { usedNew, revokedNew, expiredNew, expiredThenRevokedNew, pending }.Select(x => x.PublicId).Order(),
            left.Order());
    }

    // FR-WL-08: an unconfirmed entry is kept seven days from its last email, a confirmed one 365 days from confirming.

    private static WaitingListEntry Entry(DateTime createdAt, DateTime? confirmedAt = null, DateTime? mailedAt = null) =>
        new()
        {
            Email = $"purge-{Guid.NewGuid():N}@functional.test",
            ConfirmationTokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            CreatedAt = createdAt,
            LastEmailSentAt = mailedAt ?? createdAt,
            ConfirmedAt = confirmedAt,
            PrivacyNoticeVersion = "1.4"
        };

    private async Task<List<Guid>> LeftOfAsync(params WaitingListEntry[] entries)
    {
        var ids = entries.Select(x => x.PublicId).ToList();
        await using var check = fixture.CreateContext();
        return await check.WaitingListEntries.AsNoTracking()
            .Where(x => ids.Contains(x.PublicId)).Select(x => x.PublicId).ToListAsync();
    }

    [FunctionalFact]
    public async Task GivenUnconfirmedEntriesEightAndSixDaysOld_WhenPurged_ThenOnlyTheOlderIsRemoved()
    {
        // Given
        await using var context = fixture.CreateContext();
        var now = DateTime.UtcNow;
        var eightDays = Entry(now.AddDays(-8));
        var sixDays = Entry(now.AddDays(-6));
        context.WaitingListEntries.AddRange(eightDays, sixDays);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.WaitingListEntriesPurged >= 1);
        Assert.Equal([sixDays.PublicId], await LeftOfAsync(eightDays, sixDays));
    }

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntryJoinedEightDaysAgoAndMailedTwoDaysAgo_WhenPurged_ThenItIsKept()
    {
        // Given — its latest email promised seven days to confirm, and its link must work for all of them
        await using var context = fixture.CreateContext();
        var now = DateTime.UtcNow;
        var resent = Entry(now.AddDays(-8), mailedAt: now.AddDays(-2));
        context.WaitingListEntries.Add(resent);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.Equal([resent.PublicId], await LeftOfAsync(resent));
    }

    [FunctionalFact]
    public async Task GivenEntriesConfirmed366And364DaysAgo_WhenPurged_ThenOnlyTheOlderIsRemoved()
    {
        // Given — both joined long ago; only the confirmation starts their clock
        await using var context = fixture.CreateContext();
        var now = DateTime.UtcNow;
        var older = Entry(now.AddDays(-400), now.AddDays(-366));
        var newer = Entry(now.AddDays(-400), now.AddDays(-364));
        context.WaitingListEntries.AddRange(older, newer);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.Equal([newer.PublicId], await LeftOfAsync(older, newer));
    }

    // FR-BI-17: a billing event is kept 365 days from when it was received.

    private static BillingEvent ReceivedEvent(DateTime receivedAt) =>
        new()
        {
            Provider = "moneta",
            ProviderEventId = $"evt_{Guid.NewGuid():N}",
            EventType = "subscription.updated",
            OccurredAt = receivedAt,
            ReceivedAt = receivedAt
        };

    [FunctionalFact]
    public async Task GivenABillingEventOlderThanAYear_WhenPurged_ThenItIsDeleted()
    {
        // Given
        await using var context = fixture.CreateContext();
        var old = ReceivedEvent(DateTime.UtcNow.AddDays(-366));
        context.BillingEvents.Add(old);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        Assert.True(output.Data!.BillingEventsPurged >= 1);
        await using var check = fixture.CreateContext();
        Assert.False(await check.BillingEvents.AsNoTracking().AnyAsync(x => x.ProviderEventId == old.ProviderEventId));
    }

    [FunctionalFact]
    public async Task GivenARecentBillingEvent_WhenPurged_ThenItStays()
    {
        // Given
        await using var context = fixture.CreateContext();
        var recent = ReceivedEvent(DateTime.UtcNow.AddDays(-364));
        context.BillingEvents.Add(recent);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new PurgeExpiredTokensCommand());

        // Then
        Assert.True(output.Success);
        await using var check = fixture.CreateContext();
        Assert.True(await check.BillingEvents.AsNoTracking().AnyAsync(x => x.ProviderEventId == recent.ProviderEventId));
    }
}
