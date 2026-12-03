using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ReapplyErasuresCommandHandler (NFR-25). This is the step that keeps a restore from
// silently undoing an erasure, so what it does with a ledger entry that matches nothing, and with
// one it has already handled, matters as much as the happy path — a restore is run under pressure
// and the step may be repeated.
public class ReapplyErasuresCommandHandlerTests
{
    private static (AsyncFakeRepository<Person, long>, AsyncFakeRepository<GoogleUser, long>) Fakes() => (new(), new());

    private static ReapplyErasuresCommandHandler Handler(
        AsyncFakeRepository<Person, long> persons,
        AsyncFakeRepository<GoogleUser, long> googleUsers,
        AsyncFakeRepository<PasswordResetToken, long>? passwordResetTokens = null,
        AsyncFakeRepository<EmailVerificationToken, long>? emailVerificationTokens = null,
        AsyncFakeRepository<TwoFactorAuth, long>? twoFactorAuths = null,
        AsyncFakeRepository<ScopeOwnerInvitation, long>? invitations = null,
        IAtomicWrites? atomicWrites = null,
        IAuditLogWriter? auditLog = null,
        AsyncFakeRepository<RegistrationInvitation, long>? registrationInvitations = null) =>
        new(persons, googleUsers,
            passwordResetTokens ?? new AsyncFakeRepository<PasswordResetToken, long>(),
            emailVerificationTokens ?? new AsyncFakeRepository<EmailVerificationToken, long>(),
            twoFactorAuths ?? new AsyncFakeRepository<TwoFactorAuth, long>(),
            atomicWrites ?? InMemoryAtomicWrites.Instance,
            new InMemoryScopeOwnerInvitations(
                invitations ?? new AsyncFakeRepository<ScopeOwnerInvitation, long>(), persons,
                new AsyncFakeRepository<Scope, long>()),
            new InMemoryRegistrationInvitations(
                registrationInvitations ?? new AsyncFakeRepository<RegistrationInvitation, long>(), persons, googleUsers),
            auditLog ?? new RecordingAuditLogWriter(),
            NullLogger<ReapplyErasuresCommandHandler>.Instance);

    private static async Task<Person> SeedPersonAsync(
        AsyncFakeRepository<Person, long> persons, DateTime? anonymisedAt = null)
    {
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Ada Lovelace",
            Email = $"ada-{Guid.NewGuid():N}@test.local",
            PasswordHash = [1, 2, 3],
            Salt = [4, 5, 6],
            RoleId = (long)Roles.User,
            AnonymisedAt = anonymisedAt
        };

        await persons.CreateAsync(person);

        return person;
    }

    private static ReapplyErasuresCommand Command(params Guid[] ids) =>
        new() { SubjectIds = ids, ActingRole = (int)Roles.SystemAdmin };

    [UnitFact]
    public async Task GivenARestoredIdentityWithDependents_WhenReapplying_ThenTheyAreRemovedToo()
    {
        // A restore brings back what the original erasure removed alongside the identity: the
        // two-factor configuration (its encrypted TOTP secret, and through the cascade its codes)
        // and any reset or verification tokens.
        var (persons, googleUsers) = Fakes();
        var person = await SeedPersonAsync(persons);
        person.ErasureBlockedReason = "last owner";
        var resetTokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var verificationTokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        var twoFactorAuths = new AsyncFakeRepository<TwoFactorAuth, long>();
        await resetTokens.CreateAsync(new PasswordResetToken { PersonId = person.Id, TokenHash = "r" });
        await verificationTokens.CreateAsync(new EmailVerificationToken { PersonId = person.Id, TokenHash = "v" });
        await twoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = true,
            TotpSecretEncrypted = [1, 2, 3]
        });

        var output = await Handler(persons, googleUsers, resetTokens, verificationTokens, twoFactorAuths)
            .HandleAsync(Command(person.PublicId));

        Assert.True(output.Success);
        Assert.Empty(resetTokens.Query());
        Assert.Empty(verificationTokens.Query());
        Assert.Empty(twoFactorAuths.Query());
        Assert.Null(person.ErasureBlockedReason);
    }

    [UnitFact]
    public async Task GivenARestoredIdentity_WhenReapplying_ThenItIsAnonymisedAgain()
    {
        var (persons, googleUsers) = Fakes();
        var person = await SeedPersonAsync(persons);

        var output = await Handler(persons, googleUsers).HandleAsync(Command(person.PublicId));

        Assert.True(output.Success);
        Assert.Equal(ErasureMessages.ErasuresReapplied, output.Messages.First());
        Assert.Equal(1, output.Data!.Anonymised);
        Assert.Equal(IdentityAnonymiser.AnonymisedName, person.Name);
        Assert.NotNull(person.AnonymisedAt);

        // The record's own state says why it is gone, so the trail reads correctly afterwards
        Assert.True(person.IsDeleted);
        Assert.Equal((int)DeletionKinds.SubjectRequested, person.DeletionKind);
    }

    [UnitFact]
    public async Task GivenAnIdentityAlreadyAnonymised_WhenReapplying_ThenItIsCountedNotRewritten()
    {
        // The restore did not in fact bring this one back. Rewriting it would move AnonymisedAt and
        // make the record claim the erasure happened later than it did.
        var (persons, googleUsers) = Fakes();
        var alreadyDone = DateTime.UtcNow.AddDays(-30);
        var person = await SeedPersonAsync(persons, anonymisedAt: alreadyDone);

        var output = await Handler(persons, googleUsers).HandleAsync(Command(person.PublicId));

        Assert.Equal(0, output.Data!.Anonymised);
        Assert.Equal(1, output.Data.AlreadyAnonymised);
        Assert.Equal(alreadyDone, person.AnonymisedAt);
    }

    [UnitFact]
    public async Task GivenALedgerEntryMatchingNothing_WhenReapplying_ThenItIsReportedNotFailed()
    {
        // A ledger covers every erasure ever completed, while a restore reinstates only what one
        // backup held — so most of the list matching nothing is the expected case. Treating it as
        // failure would make the step look broken every time it worked.
        var (persons, googleUsers) = Fakes();
        var missing = Guid.NewGuid();

        var output = await Handler(persons, googleUsers).HandleAsync(Command(missing));

        Assert.True(output.Success);
        Assert.Equal(0, output.Data!.Anonymised);
        Assert.Equal(missing, Assert.Single(output.Data.NotFound));
    }

    [UnitFact]
    public async Task GivenAnEmptyLedger_WhenReapplying_ThenItIsRefused()
    {
        // Running the reconciliation with nothing to reconcile almost always means the ledger was
        // not loaded. Reporting success would let a restore be signed off with erased people back in
        // the database.
        var (persons, googleUsers) = Fakes();

        var output = await Handler(persons, googleUsers).HandleAsync(Command());

        Assert.False(output.Success);
        Assert.Contains(ErasureMessages.NoSubjectsToReapply, output.Errors);
    }

    [UnitFact]
    public async Task GivenTheSameLedgerTwice_WhenReapplying_ThenTheSecondRunChangesNothing()
    {
        // A restore is run under pressure and the runbook step may be repeated or half-completed
        var (persons, googleUsers) = Fakes();
        var person = await SeedPersonAsync(persons);
        var handler = Handler(persons, googleUsers);

        await handler.HandleAsync(Command(person.PublicId));
        var anonymisedAt = person.AnonymisedAt;

        var second = await handler.HandleAsync(Command(person.PublicId));

        Assert.Equal(0, second.Data!.Anonymised);
        Assert.Equal(1, second.Data.AlreadyAnonymised);
        Assert.Equal(anonymisedAt, person.AnonymisedAt);
    }

    [UnitFact]
    public async Task GivenAMixedLedger_WhenReapplying_ThenEachOutcomeIsCountedSeparately()
    {
        var (persons, googleUsers) = Fakes();
        var restored = await SeedPersonAsync(persons);
        var alreadyDone = await SeedPersonAsync(persons, anonymisedAt: DateTime.UtcNow.AddDays(-1));
        var missing = Guid.NewGuid();

        var googleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = "1",
            Name = "Ada",
            Email = "ada@test.local"
        };
        await googleUsers.CreateAsync(googleUser);

        var output = await Handler(persons, googleUsers)
            .HandleAsync(Command(restored.PublicId, alreadyDone.PublicId, googleUser.PublicId, missing));

        Assert.Equal(2, output.Data!.Anonymised);
        Assert.Equal(1, output.Data.AlreadyAnonymised);
        Assert.Equal(missing, Assert.Single(output.Data.NotFound));
        Assert.NotEqual("1", googleUser.GoogleId);
    }

    [UnitFact]
    public async Task GivenARestoredIdentityWithFactorBudgetsSpent_WhenReapplying_ThenTheCountersAreCleared()
    {
        var (persons, googleUsers) = Fakes();
        var person = await SeedPersonAsync(persons);
        person.FailedSecondFactorAttempts = 4;
        person.SecondFactorLockedOutUntil = DateTime.UtcNow.AddHours(1);
        person.SecondFactorLockouts = 2;
        person.FailedReauthenticationAttempts = 3;
        person.ReauthenticationWindowStartedAt = DateTime.UtcNow.AddMinutes(-5);
        person.ReauthenticationPausedUntil = DateTime.UtcNow.AddMinutes(5);
        person.AccountEmailsSent = 4;
        person.AccountEmailWindowEndsAt = DateTime.UtcNow.AddHours(5);
        person.AccountEmailLastSentAt = DateTime.UtcNow.AddMinutes(-1);

        var output = await Handler(persons, googleUsers).HandleAsync(Command(person.PublicId));

        Assert.True(output.Success);
        Assert.Equal(0, person.FailedSecondFactorAttempts);
        Assert.Null(person.SecondFactorLockedOutUntil);
        Assert.Equal(0, person.SecondFactorLockouts);
        Assert.Equal(0, person.FailedReauthenticationAttempts);
        Assert.Null(person.ReauthenticationWindowStartedAt);
        Assert.Null(person.ReauthenticationPausedUntil);
        Assert.Equal(0, person.AccountEmailsSent);
        Assert.Null(person.AccountEmailWindowEndsAt);
        Assert.Null(person.AccountEmailLastSentAt);
    }

    [UnitFact]
    public async Task GivenARestoredInviteeWithAnOpenInvitation_WhenReapplying_ThenItIsVoidedAndAudited()
    {
        // Given — a restore brought back an invitation the original erasure had voided, and one the
        // restored person sent
        var (persons, googleUsers) = Fakes();
        var invitations = new AsyncFakeRepository<ScopeOwnerInvitation, long>();
        var person = await SeedPersonAsync(persons);
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = 1,
            InviteePersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(6)
        };
        var sent = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = 1,
            InviteePersonId = 999,
            InvitedByPersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(6)
        };
        await invitations.CreateAsync(invitation);
        await invitations.CreateAsync(sent);

        // When
        var auditLog = new RecordingAuditLogWriter();
        var output = await Handler(persons, googleUsers, invitations: invitations, auditLog: auditLog)
            .HandleAsync(Command(person.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, invitation.Outcome);
        Assert.Null(sent.InvitedByPersonId);
        Assert.Null(sent.EndedAt);
        Assert.Equal(1, output.Data!.ScopeOwnerInvitationsVoided);
        Assert.Equal([(ScopeOwnerInvitationAuditActions.Voided, invitation.PublicId, true)], auditLog.Entries);
    }

    [UnitFact]
    public async Task GivenOnlyAnAlreadyAnonymisedIdentity_WhenReapplying_ThenNoInvitationIsVoided()
    {
        // Given — the erasure held, so whatever its invitations show was settled when it ran
        var (persons, googleUsers) = Fakes();
        var invitations = new AsyncFakeRepository<ScopeOwnerInvitation, long>();
        var person = await SeedPersonAsync(persons, anonymisedAt: DateTime.UtcNow.AddDays(-3));
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = 1,
            InviteePersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(6)
        };
        await invitations.CreateAsync(invitation);

        // When
        var auditLog = new RecordingAuditLogWriter();
        var output = await Handler(persons, googleUsers, invitations: invitations, auditLog: auditLog)
            .HandleAsync(Command(person.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Null(invitation.EndedAt);
        Assert.Equal(0, output.Data!.ScopeOwnerInvitationsVoided);
        Assert.Empty(auditLog.Entries);
    }

    [UnitFact]
    public async Task GivenTheIdentityWriteThrowsAfterAVoid_WhenTheAuditedReapplyRuns_ThenTheVoidIsStillAudited()
    {
        // Given — the void commits before the identity is written; the write then fails outright, and a
        // retry would find the invitation already ended, with no id left to audit
        var (persons, googleUsers) = Fakes();
        var invitations = new AsyncFakeRepository<ScopeOwnerInvitation, long>();
        var person = await SeedPersonAsync(persons);
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = 1,
            InviteePersonId = person.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(6)
        };
        await invitations.CreateAsync(invitation);
        var atomicWrites = new InMemoryAtomicWrites
        {
            BeforeConditionalWrite = _ => throw new InvalidOperationException("database unavailable")
        };
        var auditLog = new RecordingAuditLogWriter();
        var handler = new AuditingCommandHandler<ReapplyErasuresCommand, ReapplyErasuresCommandOutput>(
            Handler(persons, googleUsers, invitations: invitations, atomicWrites: atomicWrites, auditLog: auditLog),
            auditLog, NullLogger<AuditingCommandHandler<ReapplyErasuresCommand, ReapplyErasuresCommandOutput>>.Instance);

        // When
        var thrown = await Record.ExceptionAsync(() => handler.HandleAsync(Command(person.PublicId)));

        // Then — the void is audited, and the decorator records the command that threw as a refusal
        // after it (#201)
        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, invitation.Outcome);
        Assert.Equal(
            [
                (ScopeOwnerInvitationAuditActions.Voided, invitation.PublicId, true),
                (nameof(ReapplyErasuresCommand), null, false)
            ],
            auditLog.Entries);
    }

    [UnitFact]
    public async Task GivenRestoredInvitationsThatRegisteredErasedIdentities_WhenReapplying_ThenTheyAreDeleted()
    {
        // Given — the restored copy brought back used invitations holding the registrants' addresses
        var (persons, googleUsers) = Fakes();
        var person = await SeedPersonAsync(persons);
        var googleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = "1",
            Name = "Ada",
            Email = "ada@test.local"
        };
        await googleUsers.CreateAsync(googleUser);
        var registrationInvitations = new AsyncFakeRepository<RegistrationInvitation, long>();

        RegistrationInvitation Used(Guid? personPublicId, Guid? googleUserPublicId) => new()
        {
            PublicId = Guid.NewGuid(),
            Email = $"registrant-{Guid.NewGuid():N}@test.local",
            CodeHash = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.UtcNow.AddDays(-3),
            ExpiresAt = DateTime.UtcNow.AddDays(4),
            UsedAt = DateTime.UtcNow.AddDays(-2),
            RegisteredPersonPublicId = personPublicId,
            RegisteredGoogleUserPublicId = googleUserPublicId
        };

        var unrelated = Used(Guid.NewGuid(), null);
        await registrationInvitations.CreateAsync(Used(person.PublicId, null));
        await registrationInvitations.CreateAsync(Used(null, googleUser.PublicId));
        await registrationInvitations.CreateAsync(unrelated);

        // When
        var output = await Handler(persons, googleUsers, registrationInvitations: registrationInvitations)
            .HandleAsync(Command(person.PublicId, googleUser.PublicId));

        // Then
        Assert.True(output.Success);
        Assert.Equal(2, output.Data!.Anonymised);
        Assert.Equal(
            [unrelated.PublicId],
            (await registrationInvitations.GetAllAsync()).Data!.Select(invitation => invitation.PublicId));
    }
}
