using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The anonymisation pass (NFR-20) against the real database. Two things here cannot be shown
///     over in-memory fakes, and both would fail in production rather than in a unit test.
/// </summary>
/// <remarks>
///     <para>
///         The first is translation. The pass selects on a conditional — the deadline depends on the
///         record's <c>DeletionKind</c> — and a fake evaluates that in memory whatever EF would have
///         made of it.
///     </para>
///     <para>
///         The second is the unique indexes. <c>GOOGLE_USER</c> carries unconditional unique indexes
///         on <c>(scope_id, google_id)</c> and <c>(scope_id, LOWER(email))</c>, and no fake enforces
///         them, so a constant placeholder would pass every unit test and fail on the second Google
///         User anonymised in a scope. This seeds two deliberately.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class IdentityAnonymisationTests(PostgresFixture fixture)
{
    private static readonly DataRetentionOptions s_retention = new()
    {
        SubjectErasureDeadline = TimeSpan.FromDays(30),
        AdministrativeDeletionWindow = TimeSpan.FromDays(90),
        PurgeBatchSize = 500
    };

    /// <param name="context">The context every repository reads and writes.</param>
    /// <param name="retention">The retention configuration; this class's by default.</param>
    /// <param name="billingProvider">The configured payment provider's name; billing off by default.</param>
    /// <param name="locks">The invariant locks; the real ones over <paramref name="context" /> by default.</param>
    /// <param name="logger">What the pass logs to; nothing by default.</param>
    internal static AnonymiseExpiredDeletionsCommandHandler Handler(
        AppDbContext context, DataRetentionOptions? retention = null, string? billingProvider = null,
        IInvariantLocks? locks = null, ILogger<AnonymiseExpiredDeletionsCommandHandler>? logger = null)
    {
        locks ??= new InvariantLocks(context);

        var persons = new EfRepository<Person, long>(context);
        var googleUsers = new EfRepository<GoogleUser, long>(context);
        var passwordResetTokens = new EfRepository<PasswordResetToken, long>(context);
        var emailVerificationTokens = new EfRepository<EmailVerificationToken, long>(context);
        var twoFactorAuths = new EfRepository<TwoFactorAuth, long>(context);

        return new AnonymiseExpiredDeletionsCommandHandler(
            persons, googleUsers,
            passwordResetTokens,
            emailVerificationTokens,
            twoFactorAuths,
            retention ?? s_retention,
            new AtomicWrites(context),
            new ScopeOwnerInvitations(context),
            new RegistrationInvitations(context),
            new EfRepository<ScopeOwnerInvitation, long>(context),
            new EfRepository<RegistrationInvitation, long>(context),
            AuditLog(context),
            logger ?? NullLogger<AnonymiseExpiredDeletionsCommandHandler>.Instance,
            new WriteTransactions(context),
            locks,
            billingProvider is null
                ? TestCustomerScopeCascade.For(context, locks)
                : TestCustomerScopeCascade.For(context, locks, new BillingOptions { Provider = billingProvider },
                    new FakeBillingProvider { Name = billingProvider }));
    }

    /// <summary>The real audit writer, actorless as the scheduled pass is.</summary>
    private static AuditLogWriter AuditLog(AppDbContext context) =>
        new(new EfRepository<AuditLog, long>(context), new HttpContextActorAccessor(new HttpContextAccessor()));

    private static ReapplyErasuresCommandHandler ReapplyHandler(AppDbContext context)
    {
        var persons = new EfRepository<Person, long>(context);
        var googleUsers = new EfRepository<GoogleUser, long>(context);

        return new ReapplyErasuresCommandHandler(
            persons, googleUsers,
            new EfRepository<PasswordResetToken, long>(context),
            new EfRepository<EmailVerificationToken, long>(context),
            new EfRepository<TwoFactorAuth, long>(context),
            new AtomicWrites(context),
            new ScopeOwnerInvitations(context),
            new RegistrationInvitations(context),
            AuditLog(context),
            NullLogger<ReapplyErasuresCommandHandler>.Instance);
    }

    private static async Task<bool> VoidAuditedAsync(AppDbContext context, Guid invitationId) =>
        await context.AuditLogs.AsNoTracking().AnyAsync(entry =>
            entry.Action == ScopeOwnerInvitationAuditActions.Voided && entry.TargetId == invitationId && entry.Succeeded);

    private static Person DeletedPerson(DateTime deletedAt, DeletionKinds kind) => new()
    {
        PublicId = Guid.NewGuid(),
        Name = "Ada Lovelace",
        Email = $"ada-{Guid.NewGuid():N}@functional.test",
        PasswordHash = [1, 2, 3],
        Salt = [4, 5, 6],
        RoleId = (long)Roles.User,
        EmailVerified = true,
        IsDeleted = true,
        DeletedAt = deletedAt,
        DeletionKind = (int)kind
    };

    // FR-BI-18: a person whose customer account still holds a live subscription is not anonymised. They are left out of
    // the selection, so the oldest of them can't fill every batch and keep everyone behind them past their deadline.
    [FunctionalFact]
    public async Task GivenMoreSubscriptionHeldPersonsThanABatch_WhenAnonymising_ThenTheOthersAreAnonymisedAndTheHeldWait()
    {
        // Given nothing else due, then three persons held by a subscription, deleted first, and two others due
        await using (var drain = fixture.CreateContext())
        {
            for (var run = 0; run < 20 && (await Handler(drain).HandleAsync(new AnonymiseExpiredDeletionsCommand()))
                     .Data!.TotalAnonymised > 0; run++)
            {
            }
        }

        await using var context = fixture.CreateContext();
        var held = Enumerable.Range(0, 3)
            .Select(i => DeletedPerson(DateTime.UtcNow.AddDays(-400 - i), DeletionKinds.Administrative)).ToList();
        var due = Enumerable.Range(0, 2)
            .Select(i => DeletedPerson(DateTime.UtcNow.AddDays(-200 - i), DeletionKinds.Administrative)).ToList();
        context.Persons.AddRange([.. held, .. due]);
        await context.SaveChangesAsync();
        var accounts = held.Select(person => new CustomerAccount
        {
            PersonId = person.Id,
            Status = CustomerAccountStatuses.Active,
            PlanId = Plan.StarterId,
            BillingSubscriptionId = $"sub_{Guid.NewGuid():N}",
            BillingProvider = "fake"
        }).ToList();
        context.CustomerAccounts.AddRange(accounts);
        await context.SaveChangesAsync();

        try
        {
            // When — batches of two
            await using (var runContext = fixture.CreateContext())
            {
                var output = await Handler(runContext, s_retention with { PurgeBatchSize = 2, MaxBatchesPerTick = 2 })
                    .HandleAsync(new AnonymiseExpiredDeletionsCommand());

                // Then — the two others anonymised; the held three wait, counted apart from the backlog
                Assert.True(output.Success, string.Join("; ", output.Errors));
                Assert.Equal(2, output.Data!.PersonsAnonymised);
                Assert.Equal(0, output.Data.Backlog);
                Assert.Equal(3, output.Data.HeldBySubscription);
            }

            Assert.All(await AnonymisedAtAsync(due), at => Assert.NotNull(at));
            Assert.All(await AnonymisedAtAsync(held), at => Assert.Null(at));
        }
        finally
        {
            // The database is shared with the other functional classes: no held person stays behind
            await using var cleanup = fixture.CreateContext();
            var ids = accounts.Select(account => account.Id).ToList();
            await cleanup.CustomerAccounts.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.BillingSubscriptionId, (string?)null)
                .SetProperty(x => x.BillingProvider, (string?)null));
        }

        // And once the subscriptions are gone, the next run takes them
        await using (var runContext = fixture.CreateContext())
        {
            var output = await Handler(runContext).HandleAsync(new AnonymiseExpiredDeletionsCommand());
            Assert.True(output.Success, string.Join("; ", output.Errors));
            Assert.Equal(0, output.Data!.HeldBySubscription);
        }

        Assert.All(await AnonymisedAtAsync(held), at => Assert.NotNull(at));
    }

    private async Task<List<DateTime?>> AnonymisedAtAsync(IEnumerable<Person> persons)
    {
        var ids = persons.Select(person => person.Id).ToList();
        await using var context = fixture.CreateContext();
        return await context.Persons.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.AnonymisedAt).ToListAsync();
    }

    // With billing on, only a subscription at the configured provider holds a person back (FR-BI-18): the selection's
    // negated predicate runs over the outer join to the account, so a person with no account, one subscribed at a
    // retired provider and one whose subscription names no provider are all due, and only the one at "fake" is held.
    [FunctionalFact]
    public async Task GivenBillingOn_WhenAnonymising_ThenOnlyASubscriptionAtTheConfiguredProviderHoldsAPersonBack()
    {
        // Given nothing else due, then four persons past their window
        await using (var drain = fixture.CreateContext())
        {
            for (var run = 0; run < 20 && (await Handler(drain).HandleAsync(new AnonymiseExpiredDeletionsCommand()))
                     .Data!.TotalAnonymised > 0; run++)
            {
            }
        }

        await using var context = fixture.CreateContext();
        var (noAccount, held, retired, unnamed) = (
            DeletedPerson(DateTime.UtcNow.AddDays(-200), DeletionKinds.Administrative),
            DeletedPerson(DateTime.UtcNow.AddDays(-201), DeletionKinds.Administrative),
            DeletedPerson(DateTime.UtcNow.AddDays(-202), DeletionKinds.Administrative),
            DeletedPerson(DateTime.UtcNow.AddDays(-203), DeletionKinds.Administrative));
        context.Persons.AddRange(noAccount, held, retired, unnamed);
        await context.SaveChangesAsync();
        var accounts = new[] { (held, (string?)"fake"), (retired, "retired"), (unnamed, null) }
            .Select(pair => new CustomerAccount
            {
                PersonId = pair.Item1.Id,
                Status = CustomerAccountStatuses.Active,
                PlanId = Plan.StarterId,
                BillingSubscriptionId = $"sub_{Guid.NewGuid():N}",
                BillingProvider = pair.Item2
            }).ToList();
        context.CustomerAccounts.AddRange(accounts);
        await context.SaveChangesAsync();

        try
        {
            // When — billing on, at "fake"
            await using var runContext = fixture.CreateContext();
            var output = await Handler(runContext, billingProvider: "fake")
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());

            // Then
            Assert.True(output.Success, string.Join("; ", output.Errors));
            Assert.Equal(3, output.Data!.PersonsAnonymised);
            Assert.Equal(1, output.Data.HeldBySubscription);
            Assert.All(await AnonymisedAtAsync([noAccount, retired, unnamed]), at => Assert.NotNull(at));
            Assert.All(await AnonymisedAtAsync([held]), at => Assert.Null(at));
        }
        finally
        {
            // The database is shared with the other functional classes: the held person is not left held
            await using var cleanup = fixture.CreateContext();
            await cleanup.CustomerAccounts.Where(x => x.PersonId == held.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.BillingSubscriptionId, (string?)null)
                .SetProperty(x => x.BillingProvider, (string?)null));
        }
    }

    [FunctionalFact]
    public async Task GivenMoreFullBatchesThanTheCap_WhenAnonymising_ThenPostgreSqlCountsTheIdentitiesStillDue()
    {
        // Given nothing else due, then seven persons and five Google Users past their window
        await using (var drain = fixture.CreateContext())
        {
            for (var run = 0; run < 20 && (await Handler(drain).HandleAsync(new AnonymiseExpiredDeletionsCommand()))
                     .Data!.TotalAnonymised > 0; run++)
            {
            }
        }

        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"Backlog {Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        await context.SaveChangesAsync();

        context.Persons.AddRange(Enumerable.Range(0, 7)
            .Select(i => DeletedPerson(DateTime.UtcNow.AddDays(-200 - i), DeletionKinds.Administrative)));
        context.GoogleUsers.AddRange(Enumerable.Range(0, 5).Select(i => new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = Guid.NewGuid().ToString("N"),
            Name = "Grace",
            Email = $"backlog-{Guid.NewGuid():N}@functional.test",
            ScopeId = scope.Id,
            IsDeleted = true,
            DeletedAt = DateTime.UtcNow.AddDays(-200 - i),
            DeletionKind = (int)DeletionKinds.Administrative
        }));
        await context.SaveChangesAsync();

        // When — a batch of two, two batches
        await using var runContext = fixture.CreateContext();
        var output = await Handler(runContext, s_retention with { PurgeBatchSize = 2, MaxBatchesPerTick = 2 })
            .HandleAsync(new AnonymiseExpiredDeletionsCommand());

        // Then — four of each anonymised, and the database counted what is left of both: three persons and
        // one Google User
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal(4, output.Data!.PersonsAnonymised);
        Assert.Equal(4, output.Data.GoogleUsersAnonymised);
        Assert.Equal(4, output.Data.Backlog);
    }

    [FunctionalFact]
    public async Task GivenRecordsPastTheirWindow_WhenAnonymising_ThenTheDatabaseHoldsNoIdentifyingValue()
    {
        await using var context = fixture.CreateContext();

        // A scope of this test's own, so the two Google Users below collide with each other's
        // placeholders if they collide at all — which is the point
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"Retention {Guid.NewGuid():N}" };

        context.Scopes.Add(scope);
        await context.SaveChangesAsync();

        var administrative = DeletedPerson(DateTime.UtcNow.AddDays(-120), DeletionKinds.Administrative);
        var requested = DeletedPerson(DateTime.UtcNow.AddDays(-45), DeletionKinds.SubjectRequested);

        // 45 days: past the statutory deadline, inside the reversal window. It is the record that
        // proves the conditional actually reached SQL — if the deadline were applied uniformly, one
        // of this pair comes out wrong.
        var stillInsideItsWindow = DeletedPerson(DateTime.UtcNow.AddDays(-45), DeletionKinds.Administrative);

        var firstGoogleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = Guid.NewGuid().ToString("N"),
            Name = "Ada",
            Email = $"g1-{Guid.NewGuid():N}@functional.test",
            ScopeId = scope.Id,
            IsDeleted = true,
            ProfilePictureUrl = "https://example.invalid/photo.jpg",
            DeletedAt = DateTime.UtcNow.AddDays(-120),
            DeletionKind = (int)DeletionKinds.Administrative
        };
        var secondGoogleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = Guid.NewGuid().ToString("N"),
            Name = "Grace",
            Email = $"g2-{Guid.NewGuid():N}@functional.test",
            ScopeId = scope.Id,
            IsDeleted = true,
            ProfilePictureUrl = "https://example.invalid/photo2.jpg",
            DeletedAt = DateTime.UtcNow.AddDays(-120),
            DeletionKind = (int)DeletionKinds.Administrative
        };

        context.Persons.AddRange(administrative, requested, stillInsideItsWindow);
        context.GoogleUsers.AddRange(firstGoogleUser, secondGoogleUser);
        await context.SaveChangesAsync();

        context.PasswordResetTokens.Add(new PasswordResetToken
        {
            PersonId = administrative.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        });
        context.TwoFactorAuths.Add(new TwoFactorAuth
        {
            PersonId = administrative.Id,
            AppEnabled = true,
            IsActive = true,
            TotpSecretEncrypted = [7, 7, 7]
        });
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        Assert.True(output.Success);

        await using var verification = fixture.CreateContext();

        // The two due persons carry no identifying value; both unique indexes accepted the writes
        foreach (var due in new[] { administrative, requested })
        {
            var stored = await verification.Persons.SingleAsync(x => x.Id == due.Id);

            Assert.Equal(IdentityAnonymiser.AnonymisedName, stored.Name);
            Assert.EndsWith($"@{IdentityAnonymiser.AnonymisedEmailDomain}", stored.Email);
            Assert.Empty(stored.PasswordHash);
            Assert.Empty(stored.Salt);
            Assert.False(stored.EmailVerified);
            Assert.NotNull(stored.AnonymisedAt);

            // NFR-07: the row is still there and still resolvable
            Assert.Equal(due.PublicId, stored.PublicId);
            Assert.True(stored.IsDeleted);
        }

        // The administrative deletion inside its window is untouched — the conditional reached SQL
        var untouched = await verification.Persons.SingleAsync(x => x.Id == stillInsideItsWindow.Id);

        Assert.Equal("Ada Lovelace", untouched.Name);
        Assert.Null(untouched.AnonymisedAt);

        // Both Google Users anonymised in one scope, so the placeholders did not collide
        var storedGoogleUsers = await verification.GoogleUsers
            .Where(x => x.ScopeId == scope.Id)
            .OrderBy(x => x.Id)
            .ToListAsync();

        Assert.Equal(2, storedGoogleUsers.Count);
        Assert.All(storedGoogleUsers, googleUser =>
        {
            Assert.Equal(IdentityAnonymiser.AnonymisedName, googleUser.Name);
            Assert.Null(googleUser.ProfilePictureUrl);
            Assert.NotNull(googleUser.AnonymisedAt);
        });
        Assert.NotEqual(storedGoogleUsers[0].Email, storedGoogleUsers[1].Email);
        Assert.NotEqual(storedGoogleUsers[0].GoogleId, storedGoogleUsers[1].GoogleId);

        // The dependents went with the person rather than being left behind
        Assert.False(await verification.PasswordResetTokens.AnyAsync(x => x.PersonId == administrative.Id));
        Assert.False(await verification.TwoFactorAuths.AnyAsync(x => x.PersonId == administrative.Id));
    }

    [FunctionalFact]
    public async Task GivenAnAnonymisedRecord_WhenAnonymisingAgain_ThenItIsNotTakenTwice()
    {
        await using var context = fixture.CreateContext();

        var person = DeletedPerson(DateTime.UtcNow.AddDays(-200), DeletionKinds.Administrative);

        context.Persons.Add(person);
        await context.SaveChangesAsync();

        await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        await using var second = fixture.CreateContext();
        var firstPass = (await second.Persons.SingleAsync(x => x.Id == person.Id)).AnonymisedAt;

        await Handler(second).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        await using var verification = fixture.CreateContext();
        var afterSecondPass = await verification.Persons.SingleAsync(x => x.Id == person.Id);

        // The stamp is what makes the pass idempotent: a second run must not rewrite the row
        Assert.Equal(firstPass, afterSecondPass.AnonymisedAt);
    }

    [FunctionalFact]
    public async Task GivenADuePersonWithFactorBudgetsSpent_WhenAnonymising_ThenTheDatabaseHoldsNoCounters()
    {
        // Given — written by the targeted writes only, so the anonymising save cannot clear them
        // on its own (NFR-20)
        await using var context = fixture.CreateContext();
        var person = DeletedPerson(DateTime.UtcNow.AddDays(-120), DeletionKinds.Administrative);
        person.FailedSecondFactorAttempts = 4;
        person.SecondFactorLockedOutUntil = DateTime.UtcNow.AddHours(1);
        person.SecondFactorLockouts = 2;
        person.FailedReauthenticationAttempts = 3;
        person.ReauthenticationWindowStartedAt = DateTime.UtcNow.AddMinutes(-5);
        person.ReauthenticationPausedUntil = DateTime.UtcNow.AddMinutes(5);
        context.Persons.Add(person);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        // Then
        Assert.True(output.Success);

        await using var verification = fixture.CreateContext();
        var stored = await verification.Persons.SingleAsync(x => x.Id == person.Id);

        Assert.NotNull(stored.AnonymisedAt);
        Assert.Equal(0, stored.FailedSecondFactorAttempts);
        Assert.Null(stored.SecondFactorLockedOutUntil);
        Assert.Equal(0, stored.SecondFactorLockouts);
        Assert.Equal(0, stored.FailedReauthenticationAttempts);
        Assert.Null(stored.ReauthenticationWindowStartedAt);
        Assert.Null(stored.ReauthenticationPausedUntil);
    }

    [FunctionalFact]
    public async Task GivenARestoredIdentity_WhenErasureIsReapplied_ThenItsPasswordHashAndSaltAreEmptiedInTheDatabase()
    {
        // Given a live person a restore brought back. The password columns are written only by
        // targeted writes once the row exists (FR-PR-08), so the reconciliation must clear them so
        await using var context = fixture.CreateContext();
        var restored = DeletedPerson(DateTime.UtcNow, DeletionKinds.SubjectRequested);
        restored.IsDeleted = false;
        restored.DeletedAt = null;
        context.Persons.Add(restored);
        await context.SaveChangesAsync();

        var handler = ReapplyHandler(context);

        // When
        var output = await handler.HandleAsync(new ReapplyErasuresCommand
        {
            SubjectIds = [restored.PublicId],
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        });

        // Then
        Assert.True(output.Success);
        await using var verification = fixture.CreateContext();
        var stored = await verification.Persons.SingleAsync(x => x.Id == restored.Id);
        Assert.NotNull(stored.AnonymisedAt);
        Assert.Empty(stored.PasswordHash);
        Assert.Empty(stored.Salt);
    }

    [FunctionalFact]
    public async Task GivenAnErasedInviteeWithAnOpenInvitation_WhenAnonymising_ThenTheInvitationIsVoided()
    {
        // Given — the spec's "erasure voids the invitation", on PostgreSQL, and the erased person also
        // named as the inviter of another
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        var person = DeletedPerson(DateTime.UtcNow - TimeSpan.FromDays(31), DeletionKinds.SubjectRequested);
        person.RoleId = (long)Roles.ScopeAdmin;
        var other = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Invitee",
            Email = $"invitee-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            RoleId = (long)Roles.ScopeAdmin
        };
        context.Persons.AddRange(person, other);
        await context.SaveChangesAsync();
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        var sent = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = other.Id,
            InvitedByPersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        context.ScopeOwnerInvitations.AddRange(invitation, sent);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        // Then
        Assert.True(output.Success);
        await using var check = fixture.CreateContext();
        Assert.True(await VoidAuditedAsync(check, invitation.PublicId));
        var stored = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, stored.Outcome);
        Assert.NotNull(stored.EndedAt);
        var storedSent = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == sent.Id);
        Assert.Null(storedSent.InvitedByPersonId);
        Assert.Null(storedSent.EndedAt);
    }

    [FunctionalFact]
    public async Task GivenAnAnonymisedPersonStillNamedByInvitations_WhenAnonymising_ThenTheyAreForgottenAndAudited()
    {
        // Given — a person an earlier run anonymised and then failed to forget: still invited, and still
        // named as the inviter of another invitation
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        var person = DeletedPerson(DateTime.UtcNow.AddDays(-60), DeletionKinds.SubjectRequested);
        person.RoleId = (long)Roles.ScopeAdmin;
        var other = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Invitee",
            Email = $"invitee-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            RoleId = (long)Roles.ScopeAdmin
        };
        context.Persons.AddRange(person, other);
        await context.SaveChangesAsync();
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        var sent = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = other.Id,
            InvitedByPersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        context.ScopeOwnerInvitations.AddRange(invitation, sent);
        await context.SaveChangesAsync();
        Assert.True(await IdentityAnonymiser.AnonymiseAsync(new AtomicWrites(context), person, DateTime.UtcNow));

        // When
        var output = await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        // Then
        Assert.True(output.Success);
        await using var check = fixture.CreateContext();
        var stored = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, stored.Outcome);
        Assert.True(await VoidAuditedAsync(check, invitation.PublicId));
        var storedSent = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == sent.Id);
        Assert.Null(storedSent.InvitedByPersonId);
        Assert.Null(storedSent.EndedAt);
    }

    [FunctionalFact]
    public async Task GivenARestoredPersonWithInvitations_WhenErasureIsReapplied_ThenTheyAreForgottenAndAudited()
    {
        // Given — a restore brought back a person, an invitation open to them and one they sent
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        var restored = DeletedPerson(DateTime.UtcNow, DeletionKinds.SubjectRequested);
        restored.IsDeleted = false;
        restored.DeletedAt = null;
        restored.RoleId = (long)Roles.ScopeAdmin;
        var other = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Invitee",
            Email = $"invitee-{Guid.NewGuid():N}@functional.test",
            PasswordHash = [1],
            Salt = [2],
            RoleId = (long)Roles.ScopeAdmin
        };
        context.Persons.AddRange(restored, other);
        await context.SaveChangesAsync();
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = restored.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        var sent = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = other.Id,
            InvitedByPersonId = restored.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            ExpiresAt = DateTime.UtcNow.AddDays(5)
        };
        context.ScopeOwnerInvitations.AddRange(invitation, sent);
        await context.SaveChangesAsync();

        // When
        var output = await ReapplyHandler(context).HandleAsync(new ReapplyErasuresCommand
        {
            SubjectIds = [restored.PublicId],
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        });

        // Then
        Assert.True(output.Success);
        Assert.Equal(1, output.Data!.ScopeOwnerInvitationsVoided);
        await using var check = fixture.CreateContext();
        var stored = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == invitation.Id);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, stored.Outcome);
        Assert.NotNull(stored.EndedAt);
        Assert.True(await VoidAuditedAsync(check, invitation.PublicId));
        var storedSent = await check.ScopeOwnerInvitations.AsNoTracking().SingleAsync(x => x.Id == sent.Id);
        Assert.Null(storedSent.InvitedByPersonId);
        Assert.Null(storedSent.EndedAt);
    }

    private static RegistrationInvitation UsedInvitation(Guid? personPublicId, Guid? googleUserPublicId) => new()
    {
        PublicId = Guid.NewGuid(),
        Email = $"registrant-{Guid.NewGuid():N}@functional.test",
        CodeHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        CreatedAt = DateTime.UtcNow.AddDays(-3),
        ExpiresAt = DateTime.UtcNow.AddDays(4),
        UsedAt = DateTime.UtcNow.AddDays(-2),
        RegisteredPersonPublicId = personPublicId,
        RegisteredGoogleUserPublicId = googleUserPublicId
    };

    private static GoogleUser DeletedGoogleUser(long scopeId) => new()
    {
        PublicId = Guid.NewGuid(),
        GoogleId = Guid.NewGuid().ToString("N"),
        Name = "Grace",
        Email = $"g-{Guid.NewGuid():N}@functional.test",
        ScopeId = scopeId,
        IsDeleted = true,
        DeletedAt = DateTime.UtcNow.AddDays(-120),
        DeletionKind = (int)DeletionKinds.Administrative
    };

    [FunctionalFact]
    public async Task GivenRegistrantsErasedNowOrByAFailedRun_WhenAnonymising_ThenTheInvitationsNamingThemAreDeleted()
    {
        // Given — a used registration invitation holds the registrant's address beside their public id. Two
        // registrants are due now; two were anonymised by an earlier run that failed before forgetting them
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        await context.SaveChangesAsync();
        var duePerson = DeletedPerson(DateTime.UtcNow.AddDays(-45), DeletionKinds.SubjectRequested);
        var caughtUpPerson = DeletedPerson(DateTime.UtcNow.AddDays(-45), DeletionKinds.SubjectRequested);
        var dueGoogleUser = DeletedGoogleUser(scope.Id);
        var caughtUpGoogleUser = DeletedGoogleUser(scope.Id);
        context.Persons.AddRange(duePerson, caughtUpPerson);
        context.GoogleUsers.AddRange(dueGoogleUser, caughtUpGoogleUser);
        await context.SaveChangesAsync();
        Assert.True(await IdentityAnonymiser.AnonymiseAsync(new AtomicWrites(context), caughtUpPerson, DateTime.UtcNow));
        Assert.True(await IdentityAnonymiser.AnonymiseAsync(new AtomicWrites(context), caughtUpGoogleUser, DateTime.UtcNow));
        var erased = new[]
        {
            UsedInvitation(duePerson.PublicId, null), UsedInvitation(caughtUpPerson.PublicId, null),
            UsedInvitation(null, dueGoogleUser.PublicId), UsedInvitation(null, caughtUpGoogleUser.PublicId)
        };
        var unrelated = UsedInvitation(Guid.NewGuid(), null);
        context.RegistrationInvitations.AddRange([.. erased, unrelated]);
        await context.SaveChangesAsync();

        // When
        var output = await Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

        // Then
        Assert.True(output.Success);
        await using var check = fixture.CreateContext();
        var ids = erased.Append(unrelated).Select(x => x.PublicId).ToList();
        var left = await check.RegistrationInvitations.AsNoTracking()
            .Where(x => ids.Contains(x.PublicId)).Select(x => x.PublicId).ToListAsync();
        Assert.Equal([unrelated.PublicId], left);
    }

    [FunctionalFact]
    public async Task GivenARestoredGoogleUserRegisteredByInvitation_WhenErasureIsReapplied_ThenTheInvitationIsDeleted()
    {
        // Given — a restore brought back a Google User and the used invitation naming them
        await using var context = fixture.CreateContext();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = $"scope-{Guid.NewGuid():N}" };
        context.Scopes.Add(scope);
        await context.SaveChangesAsync();
        var restored = DeletedGoogleUser(scope.Id);
        restored.IsDeleted = false;
        restored.DeletedAt = null;
        restored.DeletionKind = null;
        context.GoogleUsers.Add(restored);
        await context.SaveChangesAsync();
        var invitation = UsedInvitation(null, restored.PublicId);
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();

        // When
        var output = await ReapplyHandler(context).HandleAsync(new ReapplyErasuresCommand
        {
            SubjectIds = [restored.PublicId],
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        });

        // Then
        Assert.True(output.Success);
        await using var check = fixture.CreateContext();
        Assert.False(await check.RegistrationInvitations.AnyAsync(x => x.Id == invitation.Id));
    }
}
