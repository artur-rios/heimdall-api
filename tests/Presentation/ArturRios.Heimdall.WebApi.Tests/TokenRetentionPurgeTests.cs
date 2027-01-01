using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Mediator.Command;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
            passwordResetTokens,
            emailVerificationTokens,
            twoFactorEmailCodes,
            pendingRegistrations,
            applicationCredentials,
            attemptNoticeBudgets,
            googleIdTokenUses,
            scopeOwnerInvitations,
            registrationInvitations,
            waitingListEntries,
            billingEvents,
            new PurgeBatches(context),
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

    // Rows another transaction holds (#392). The purge passes them by: it never waits for a row, so no other
    // write can be left waiting for it while it waits for that write. A session of the test's own holds the rows;
    // the database says whether the purge's process ever waited on a lock.

    /// <summary>
    ///     Runs the purge as the runtime login while <paramref name="holder" /> holds its rows, watches whether the
    ///     purge's process is ever blocked on a lock, and only then lets the rows go, so that a purge that did wait
    ///     can end and be reported.
    /// </summary>
    private async Task<(DataOutput<PurgeExpiredTokensCommandOutput?> Output, bool Waited)> PurgeWhileHeldAsync(
        OtherWriter holder, DataRetentionOptions? retention = null)
    {
        await using var context = PostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var pid = await LockWaits.OpenAndGetPidAsync(context);
        var run = Handler(context, retention).HandleAsync(new PurgeExpiredTokensCommand());
        var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(fixture, pid, run);
        await holder.RollbackAsync();

        return (await run, waited);
    }

    /// <summary>Two rows due in a purged table: one for the test to hold, one left free.</summary>
    private sealed record DuePair(
        string Table,
        string IdColumn,
        object Held,
        Func<PurgeExpiredTokensCommandOutput, int> Purged,
        Func<AppDbContext, Task<List<object>>> Left);

    private static async Task<DuePair> SeedDuePairAsync<T, TKey>(
        AppDbContext context, Func<T> row, Func<PurgeExpiredTokensCommandOutput, int> purged)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>
    {
        var held = row();
        var free = row();
        context.AddRange(held, free);
        await context.SaveChangesAsync();

        var type = context.Model.FindEntityType(typeof(T))!;
        TKey[] ids = [held.Id, free.Id];

        return new DuePair(
            type.GetTableName()!,
            type.FindProperty(nameof(Entity<TKey>.Id))!.GetColumnName(),
            held.Id,
            purged,
            async check => [.. (await check.Set<T>().AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync())
                .Select(id => (object)id)]);
    }

    [FunctionalFact]
    public async Task GivenADueRowOfEveryTableHeldByAnotherTransaction_WhenPurging_ThenTheRunDoesNotWaitAndLeavesOnlyThoseRows()
    {
        // Given two rows long due in each of the eleven tables the purge deletes from
        var (scope, person, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var longAgo = DateTime.UtcNow.AddDays(-400);
        List<DuePair> pairs;

        await using (var context = fixture.CreateContext())
        {
            var twoFactor = new TwoFactorAuth
            {
                PersonId = person.Id,
                EmailEnabled = true,
                IsActive = true,
                CreatedAt = longAgo,
                UpdatedAt = longAgo
            };
            context.TwoFactorAuths.Add(twoFactor);
            await context.SaveChangesAsync();

            pairs =
            [
                await SeedDuePairAsync<PasswordResetToken, long>(
                    context,
                    () => new PasswordResetToken
                    {
                        PersonId = person.Id,
                        TokenHash = Guid.NewGuid().ToString("N"),
                        ExpiresAt = longAgo
                    },
                    purged => purged.PasswordResetTokensPurged),
                await SeedDuePairAsync<EmailVerificationToken, long>(
                    context,
                    () => new EmailVerificationToken
                    {
                        PersonId = person.Id,
                        TokenHash = Guid.NewGuid().ToString("N"),
                        ExpiresAt = longAgo
                    },
                    purged => purged.EmailVerificationTokensPurged),
                await SeedDuePairAsync<TwoFactorEmailCode, long>(
                    context,
                    () => new TwoFactorEmailCode
                    {
                        TwoFactorAuthId = twoFactor.Id,
                        CodeHash = [1, 2, 3],
                        Salt = [4, 5, 6],
                        ExpiresAt = longAgo,
                        CreatedAt = longAgo.AddMinutes(-10)
                    },
                    purged => purged.TwoFactorEmailCodesPurged),
                await SeedDuePairAsync<PendingRegistration, long>(
                    context,
                    () => new PendingRegistration
                    {
                        ScopeId = scope.Id,
                        Name = "Pending",
                        Email = $"pending-{Guid.NewGuid():N}@functional.test",
                        PasswordHash = [1],
                        Salt = [2],
                        TokenHash = Guid.NewGuid().ToString("N"),
                        ExpiresAt = longAgo,
                        CreatedAt = longAgo.AddHours(-24)
                    },
                    purged => purged.PendingRegistrationsPurged),
                await SeedDuePairAsync<ApplicationCredential, long>(
                    context,
                    () => new ApplicationCredential
                    {
                        ApplicationId = application.Id,
                        SecretHash = Guid.NewGuid().ToString("N"),
                        CreatedAt = longAgo.AddDays(-1),
                        RevokedAt = longAgo
                    },
                    purged => purged.ApplicationCredentialsPurged),
                await SeedDuePairAsync<AttemptNoticeBudget, long>(
                    context,
                    () => new AttemptNoticeBudget
                    {
                        AddressHash = AttemptNoticeBudget.AddressHashOf($"held-{Guid.NewGuid():N}@functional.test"),
                        NoticesSent = 3,
                        WindowEndsAt = longAgo
                    },
                    purged => purged.AttemptNoticeBudgetsPurged),
                await SeedDuePairAsync<GoogleIdTokenUse, string>(
                    context,
                    () => new GoogleIdTokenUse
                    {
                        Id = GoogleIdTokenUse.KeyOf(Guid.NewGuid().ToString("N"), "unused"),
                        ExpiresAt = longAgo
                    },
                    purged => purged.GoogleIdTokenUsesPurged),
                await SeedDuePairAsync<ScopeOwnerInvitation, long>(
                    context,
                    () => new ScopeOwnerInvitation
                    {
                        PublicId = Guid.NewGuid(),
                        ScopeId = scope.Id,
                        InviteePersonId = person.Id,
                        CreatedAt = longAgo.AddDays(-5),
                        ExpiresAt = longAgo.AddDays(5),
                        EndedAt = longAgo,
                        Outcome = ScopeOwnerInvitationOutcomes.Declined
                    },
                    purged => purged.ScopeOwnerInvitationsPurged),
                await SeedDuePairAsync<RegistrationInvitation, long>(
                    context,
                    () => new RegistrationInvitation
                    {
                        PublicId = Guid.NewGuid(),
                        Email = $"purge-{Guid.NewGuid():N}@functional.test",
                        CodeHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                        CreatedAt = longAgo.AddDays(-7),
                        ExpiresAt = longAgo
                    },
                    purged => purged.RegistrationInvitationsPurged),
                await SeedDuePairAsync<WaitingListEntry, long>(
                    context,
                    () => Entry(longAgo),
                    purged => purged.WaitingListEntriesPurged),
                await SeedDuePairAsync<BillingEvent, long>(
                    context,
                    () => ReceivedEvent(longAgo),
                    purged => purged.BillingEventsPurged)
            ];
        }

        // And one of each pair held by another transaction
        await using var holder = await OtherWriter.HoldingAsync(fixture, pairs[0].Table, pairs[0].Held, pairs[0].IdColumn);

        foreach (var pair in pairs.Skip(1))
        {
            await holder.AskAsync($"SELECT 1 FROM heimdall.{pair.Table} WHERE {pair.IdColumn} = @id FOR UPDATE", pair.Held);
        }

        // When
        var (output, waited) = await PurgeWhileHeldAsync(holder);

        // Then the run never waited, removed the free row of every table and counted the held ones as still due
        Assert.False(waited, "The purge waited for a row another transaction held.");
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal(11, pairs.Count);
        Assert.All(pairs, pair => Assert.True(pair.Purged(output.Data!) >= 1, pair.Table));
        Assert.True(output.Data!.Backlog >= pairs.Count);

        await using var verification = fixture.CreateContext();

        foreach (var pair in pairs)
        {
            Assert.Equal([pair.Held], await pair.Left(verification));
        }

        // And the run after it, with nothing held, removes them
        await using var next = PostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var second = await Handler(next).HandleAsync(new PurgeExpiredTokensCommand());

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Equal(0, second.Data!.Backlog);

        foreach (var pair in pairs)
        {
            Assert.Empty(await pair.Left(verification));
        }
    }

    [FunctionalFact]
    public async Task GivenABatchOfOnlyHeldRows_WhenPurging_ThenTheRowsBehindItAreRemovedInTheSameRun()
    {
        // Given five reset tokens older than any other in the shared database, of which the two oldest — the
        // whole of the first batch of two — are held by another transaction; and the same of three records of
        // used Google ID tokens, whose key is a string
        var (_, person, _) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var tokens = Enumerable.Range(0, 5)
            .Select(i => new PasswordResetToken
            {
                PersonId = person.Id,
                TokenHash = Guid.NewGuid().ToString("N"),
                ExpiresAt = new DateTime(2001, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc)
            })
            .ToList();
        var uses = Enumerable.Range(0, 3)
            .Select(i => new GoogleIdTokenUse
            {
                Id = GoogleIdTokenUse.KeyOf(Guid.NewGuid().ToString("N"), "unused"),
                ExpiresAt = new DateTime(2001, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc)
            })
            .ToList();

        await using (var context = fixture.CreateContext())
        {
            context.PasswordResetTokens.AddRange(tokens);
            context.GoogleIdTokenUses.AddRange(uses);
            await context.SaveChangesAsync();
        }

        await using var holder = await OtherWriter.HoldingAsync(fixture, "password_reset_token", tokens[0].Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.password_reset_token WHERE id = @id FOR UPDATE", tokens[1].Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.google_id_token_use WHERE token_hash = @id FOR UPDATE", uses[0].Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.google_id_token_use WHERE token_hash = @id FOR UPDATE", uses[1].Id);

        // When
        var (output, waited) = await PurgeWhileHeldAsync(holder, s_retention with { PurgeBatchSize = 2 });

        // Then the run never waited, and the held batch neither ended the table's run nor was taken again: the
        // rows behind it are gone, and the held ones are counted as still due
        Assert.False(waited, "The purge waited for a row another transaction held.");
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.True(output.Data!.PasswordResetTokensPurged >= 3);
        Assert.True(output.Data.GoogleIdTokenUsesPurged >= 1);
        Assert.True(output.Data.Backlog >= 4);

        await using var verification = fixture.CreateContext();
        var ids = tokens.Select(x => x.Id).ToList();
        var keys = uses.Select(x => x.Id).ToList();
        var left = await verification.PasswordResetTokens.AsNoTracking()
            .Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync();
        var usesLeft = await verification.GoogleIdTokenUses.AsNoTracking()
            .Where(x => keys.Contains(x.Id)).Select(x => x.Id).ToListAsync();

        Assert.Equal(new[] { tokens[0].Id, tokens[1].Id }.Order(), left.Order());
        Assert.Equal(new[] { uses[0].Id, uses[1].Id }.Order(), usesLeft.Order());

        // And the run after it, with nothing held, removes them
        await using var next = PostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var second = await Handler(next).HandleAsync(new PurgeExpiredTokensCommand());

        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => ids.Contains(x.Id)));
        Assert.False(await verification.GoogleIdTokenUses.AnyAsync(x => keys.Contains(x.Id)));
    }

    [FunctionalFact]
    public async Task GivenTheRowsDueRowsReferToHeldByAnotherTransaction_WhenPurging_ThenTheRunDoesNotWait()
    {
        // Given a person, their second factor, a scope and an application, each with rows long due that refer to
        // it, and each held by another transaction as a write of theirs would hold it
        var (scope, person, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var longAgo = DateTime.UtcNow.AddDays(-400);
        var twoFactor = new TwoFactorAuth
        {
            PersonId = person.Id,
            EmailEnabled = true,
            IsActive = true,
            CreatedAt = longAgo,
            UpdatedAt = longAgo
        };
        var resetToken = new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = longAgo
        };
        var pending = new PendingRegistration
        {
            ScopeId = scope.Id,
            Name = "Pending",
            Email = $"pending-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = longAgo,
            CreatedAt = longAgo.AddHours(-24)
        };
        var credential = new ApplicationCredential
        {
            ApplicationId = application.Id,
            SecretHash = Guid.NewGuid().ToString("N"),
            CreatedAt = longAgo.AddDays(-1),
            RevokedAt = longAgo
        };
        var ownerInvitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = person.Id,
            CreatedAt = longAgo.AddDays(-5),
            ExpiresAt = longAgo.AddDays(5),
            EndedAt = longAgo,
            Outcome = ScopeOwnerInvitationOutcomes.Declined
        };
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = $"purge-{Guid.NewGuid():N}@functional.test",
            CodeHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            CreatedAt = longAgo.AddDays(-7),
            ExpiresAt = longAgo,
            InvitedByApplicationId = application.Id
        };
        TwoFactorEmailCode emailCode;

        await using (var context = fixture.CreateContext())
        {
            context.AddRange(twoFactor, resetToken, pending, credential, ownerInvitation, invitation);
            await context.SaveChangesAsync();

            emailCode = new TwoFactorEmailCode
            {
                TwoFactorAuthId = twoFactor.Id,
                CodeHash = [1, 2, 3],
                Salt = [4, 5, 6],
                ExpiresAt = longAgo,
                CreatedAt = longAgo.AddMinutes(-10)
            };
            context.Add(emailCode);
            await context.SaveChangesAsync();
        }

        await using var holder = await OtherWriter.HoldingAsync(fixture, "person", person.Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.two_factor_auth WHERE id = @id FOR UPDATE", twoFactor.Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", scope.Id);
        await holder.AskAsync("SELECT 1 FROM heimdall.application WHERE id = @id FOR UPDATE", application.Id);

        // When
        var (output, waited) = await PurgeWhileHeldAsync(holder);

        // Then deleting a row asks nothing of the rows it refers to: the run never waited, and the rows are gone
        Assert.False(waited, "The purge waited for a row its own rows refer to.");
        Assert.True(output.Success, string.Join("; ", output.Errors));

        await using var verification = fixture.CreateContext();

        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => x.Id == resetToken.Id));
        Assert.False(await verification.TwoFactorEmailCodes.AnyAsync(x => x.Id == emailCode.Id));
        Assert.False(await verification.PendingRegistrations.AnyAsync(x => x.Id == pending.Id));
        Assert.False(await verification.ApplicationCredentials.AnyAsync(x => x.Id == credential.Id));
        Assert.False(await verification.ScopeOwnerInvitations.AnyAsync(x => x.Id == ownerInvitation.Id));
        Assert.False(await verification.RegistrationInvitations.AnyAsync(x => x.Id == invitation.Id));
    }

    [FunctionalFact]
    public async Task GivenTheApplicationsOwnServices_WhenThePurgeIsDispatched_ThenARowLongDueIsRemoved()
    {
        // Given a reset token long due, and the API's own container: the handler it registers, behind the audit
        // that wraps every command, with the purge batches it registers
        var (_, person, _) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var token = new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow.AddDays(-400)
        };

        await using (var seeding = fixture.CreateContext())
        {
            seeding.Add(token);
            await seeding.SaveChangesAsync();
        }

        using var host = WebApiHost<Program>.Start(new WebApiHostOptions { EnvironmentName = "local" });
        using var scope = host.Services.CreateScope();

        // When the command is dispatched as the scheduled pass dispatches it
        var output = await scope.ServiceProvider.GetRequiredService<CommandMediator>()
            .ExecuteCommandAsync<PurgeExpiredTokensCommand, PurgeExpiredTokensCommandOutput>(
                new PurgeExpiredTokensCommand());

        // Then the batch ran as its own transaction, and the row is gone
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.True(output.Data!.PasswordResetTokensPurged >= 1);
        await using var verification = fixture.CreateContext();
        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => x.Id == token.Id));
    }

    [FunctionalFact]
    public async Task GivenATransactionOpenOnTheUnitOfWork_WhenABatchIsDeleted_ThenItIsRefusedAndNothingIsRemoved()
    {
        // Given a reset token long due, and a transaction the caller opened
        var (_, person, _) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var token = new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow.AddDays(-400)
        };

        await using (var seeding = fixture.CreateContext())
        {
            seeding.Add(token);
            await seeding.SaveChangesAsync();
        }

        await using var context = PostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();

        // When / Then — a batch is its own transaction: inside another, the rows it locked would stay held
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PurgeBatches(context).DeleteUnheldAsync<PasswordResetToken, long>([token.Id]));

        await using var verification = fixture.CreateContext();
        Assert.True(await verification.PasswordResetTokens.AnyAsync(x => x.Id == token.Id));
    }

    [FunctionalFact]
    public async Task GivenIdsOfRowsAlreadyGone_WhenABatchIsDeleted_ThenOnlyTheRowsStillThereAreCounted()
    {
        // Given two reset tokens, one of which another instance's purge has already removed
        var (_, person, _) = await ApplicationSeeds.SeedOwnedApplicationAsync(fixture);
        var tokens = Enumerable.Range(0, 2)
            .Select(_ => new PasswordResetToken
            {
                PersonId = person.Id,
                TokenHash = Guid.NewGuid().ToString("N"),
                ExpiresAt = DateTime.UtcNow.AddDays(-400)
            })
            .ToList();

        await using (var seeding = fixture.CreateContext())
        {
            seeding.AddRange(tokens);
            await seeding.SaveChangesAsync();
            await seeding.PasswordResetTokens.Where(x => x.Id == tokens[0].Id).ExecuteDeleteAsync();
        }

        // When
        await using var context = PostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var batches = new PurgeBatches(context);
        var removed = await batches.DeleteUnheldAsync<PasswordResetToken, long>([tokens[0].Id, tokens[1].Id]);
        var none = await batches.DeleteUnheldAsync<PasswordResetToken, long>([]);

        // Then
        Assert.Equal(1, removed);
        Assert.Equal(0, none);
        await using var verification = fixture.CreateContext();
        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => x.Id == tokens[1].Id));
    }

    [FunctionalFact]
    public async Task GivenTheTablesThePurgeDeletesFrom_WhenTheDatabaseIsAsked_ThenNoTriggerFiresOnADeleteFromThem()
    {
        // Given the tables of the handler's own readers: every table it purges, whichever are added later
        await using var context = fixture.CreateContext();
        var tables = typeof(PurgeExpiredTokensCommandHandler).GetConstructors().Single().GetParameters()
            .Where(parameter => parameter.ParameterType.IsGenericType &&
                                parameter.ParameterType.GetGenericTypeDefinition() == typeof(IAsyncReadOnlyRepository<,>))
            .Select(parameter => context.Model.FindEntityType(parameter.ParameterType.GetGenericArguments()[0])!)
            .ToList();

        // When the model and the catalog are asked what a delete from each sets off
        var referenced = tables.Where(table => table.GetReferencingForeignKeys().Any()).Select(table => table.GetTableName());
        var names = tables.Select(table => table.GetSchemaQualifiedTableName()!).ToArray();

        // 8 is a trigger's DELETE bit (pg_trigger.tgtype). Internal triggers are counted too: those are the
        // cascade, set-null and restrict actions of the foreign keys that refer to a table.
        var triggers = await context.Database
            .SqlQueryRaw<string>(
                """
                SELECT tgrelid::regclass::text || '.' || tgname AS "Value"
                FROM pg_trigger
                WHERE tgrelid = ANY({0}::regclass[]) AND (tgtype & 8) <> 0
                """,
                [names])
            .ToListAsync();

        // Then nothing: no foreign key refers to them and no trigger fires, so the purge's delete touches its own
        // rows and no other, and cannot wait on a row of another table (#392)
        Assert.Equal(11, tables.Count);
        Assert.Empty(referenced);
        Assert.Empty(triggers);
    }
}
