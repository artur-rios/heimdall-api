using System.Security.Cryptography;
using System.Text;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;
using OtpNet;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for UpdatePersonCommandHandler (UC-08). Cover the main flow for each permitted actor,
// AF-08a (not found), AF-08b (email conflict), AF-08c (role change by a non-System-Admin), the
// unsupported transitions, and the NFR-12 last-owner guard. Also the re-authentication an own email
// change needs (FR-PE-14), the notice the previous address receives (FR-PE-15), and the stamp
// rotation every email change makes (FR-AU-11).
//
// Note: AsyncFakeRepository is an in-memory list and models no EF cascade, so these tests assert
// that the scope navigation was cleared. That the scope_user / scope_owner row actually disappears
// is asserted by PersonControllerUpdateTests against PostgreSQL.
public class UpdatePersonCommandHandlerTests
{
    private const string Password = "Str0ng-Update-Pass!";
    private const string Base32Secret = "JBSWY3DPEHPK3PXP";

    /// <summary>
    ///     One Argon2id derivation for the whole class, shared by every person it builds: at 600 MB a
    ///     derivation, one per test would cost more than the tests themselves.
    /// </summary>
    private static readonly Lazy<(byte[] Hash, byte[] Salt)> s_credential = new(() =>
    {
        var hash = Hash.EncodeWithRandomSalt(Password, out var salt, PasswordHashing.Configuration);

        return (hash, salt);
    });

    private static Scope Scope(long id) => new() { Id = id, PublicId = Guid.NewGuid(), Name = $"scope-{id}" };

    private static Person User(long id, Scope scope, string email = "user@test.local") => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"user-{id}",
        Email = email,
        PasswordHash = s_credential.Value.Hash,
        Salt = s_credential.Value.Salt,
        RoleId = (long)Roles.User,
        EmailVerified = true,
        ScopeId = scope.Id,
        ScopeMembership = new ScopeUser { ScopeId = scope.Id, Scope = scope }
    };

    private static Person ScopeAdmin(long id, string email = "admin@test.local", params Scope[] owned) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"admin-{id}",
        Email = email,
        PasswordHash = s_credential.Value.Hash,
        Salt = s_credential.Value.Salt,
        RoleId = (long)Roles.ScopeAdmin,
        EmailVerified = true,
        ScopeOwnerships = [.. owned.Select(scope => new ScopeOwner { ScopeId = scope.Id, Scope = scope })]
    };

    private static Person SystemAdmin(long id, string email) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"system-admin-{id}",
        Email = email,
        PasswordHash = s_credential.Value.Hash,
        Salt = s_credential.Value.Salt,
        RoleId = (long)Roles.SystemAdmin,
        EmailVerified = true
    };

    private static IValidator<UpdatePersonCommand> PassingValidator()
    {
        var validator = new Mock<IValidator<UpdatePersonCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<UpdatePersonCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());

        return validator.Object;
    }

    private static IScopeOwnershipChecker Ownership(bool allowed)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(x => x.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change, It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);

        return checker.Object;
    }

    private static async Task<AsyncFakeRepository<Person, long>> PersonsWith(params Person[] persons)
    {
        var repository = new AsyncFakeRepository<Person, long>();

        foreach (var person in persons)
        {
            await repository.CreateAsync(person);
        }

        return repository;
    }

    /// <summary>The second-factor state a handler is built over, and the notices it sends.</summary>
    private sealed class TwoFactorState
    {
        public AsyncFakeRepository<TwoFactorAuth, long> Configurations { get; } = new();
        public AsyncFakeRepository<TwoFactorEmailCode, long> EmailCodes { get; } = new();
        public AsyncFakeRepository<TwoFactorRecoveryCode, long> RecoveryCodes { get; } = new();
        public List<string> NoticesSentTo { get; } = [];

        public List<EmailSender?> NoticeSenders { get; } = [];

        /// <summary>The waits the handler advised, as the <c>Retry-After</c> of its refusals.</summary>
        public RecordingRetryAfterAdvisor RetryAfter { get; } = new();

        public ITwoFactorFactorVerifier Verifier()
        {
            var protector = new Mock<ITotpSecretProtector>();
            protector.Setup(p => p.Unprotect(It.IsAny<byte[]>())).Returns(Base32Secret);

            return new TwoFactorFactorVerifier(
                EmailCodes, InMemoryAtomicWrites.Instance, RecoveryCodes,
                new TotpCodeVerifier(protector.Object, InMemoryAtomicWrites.Instance));
        }

        public IEmailChangeNoticeSender NoticeSender()
        {
            var sender = new Mock<IEmailChangeNoticeSender>();
            sender
                .Setup(x => x.SendAsync(It.IsAny<string>(), It.IsAny<EmailSender?>()))
                .Callback<string, EmailSender?>((to, sender) =>
                {
                    NoticesSentTo.Add(to);
                    NoticeSenders.Add(sender);
                })
                .Returns(Task.CompletedTask);

            return sender.Object;
        }

        /// <summary>
        ///     An active App configuration for <paramref name="person" />, holding one recovery code.
        ///     Called once the person is in its repository, which is what assigns the Id it is keyed by.
        /// </summary>
        public async Task<string> ActivateAsync(Person person)
        {
            var configuration = new TwoFactorAuth
            {
                PersonId = person.Id,
                IsActive = true,
                AppEnabled = true,
                TotpSecretEncrypted = [1, 2, 3]
            };
            await Configurations.CreateAsync(configuration);

            const string recoveryCode = "AAAA-BBBB";
            await RecoveryCodes.CreateAsync(new TwoFactorRecoveryCode
            {
                TwoFactorAuthId = configuration.Id,
                CodeHash = SHA256.HashData(Encoding.UTF8.GetBytes(recoveryCode))
            });

            return recoveryCode;
        }
    }

    private static string CurrentTotpCode() => new Totp(Base32Encoding.ToBytes(Base32Secret)).ComputeTotp();

    private static UpdatePersonCommandHandler HandlerFor(
        AsyncFakeRepository<Person, long> persons,
        bool ownershipAllowed = true,
        AsyncFakeRepository<GoogleUser, long>? googleUsers = null,
        AsyncFakeRepository<EmailVerificationToken, long>? verificationTokens = null,
        TwoFactorState? twoFactor = null,
        TimeSpan? cooldown = null,
        AsyncFakeRepository<PasswordResetToken, long>? resetTokens = null,
        IAtomicWrites? atomicWrites = null,
        IScopeEmailSenders? scopeSenders = null)
    {
        twoFactor ??= new TwoFactorState();

        return new UpdatePersonCommandHandler(
            PassingValidator(),
            persons,
            googleUsers ?? new AsyncFakeRepository<GoogleUser, long>(),
            Ownership(ownershipAllowed),
            verificationTokens ?? new AsyncFakeRepository<EmailVerificationToken, long>(),
            resetTokens ?? new AsyncFakeRepository<PasswordResetToken, long>(),
            atomicWrites ?? InMemoryAtomicWrites.Instance,
            twoFactor.Configurations,
            twoFactor.Verifier(),
            twoFactor.NoticeSender(),
            new AdminEmailOptions { Cooldown = cooldown ?? TimeSpan.FromMinutes(5) },
            twoFactor.RetryAfter,
            scopeSenders ?? StubScopeEmailSenders.None);
    }

    /// <summary>
    ///     A command resubmitting <paramref name="target" /> as it is, carrying the shared password.
    ///     The password is ignored unless the actor changes their own email (FR-PE-14), so the tests
    ///     that are not about re-authentication are unaffected by it; the ones that are set it.
    /// </summary>
    private static UpdatePersonCommand CommandFor(Person target, int actingRole, Guid actingPersonId) => new()
    {
        Id = target.PublicId,
        Name = target.Name,
        Email = target.Email,
        CurrentPassword = Password,
        ActingRole = actingRole,
        ActingPersonId = actingPersonId
    };

    [UnitFact]
    public async Task GivenSystemAdminActor_WhenUpdatingNameAndEmail_ThenPersonIsUpdated()
    {
        // Given
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";
        command.Email = "renamed@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("Renamed", output.Data!.Name);
        Assert.Equal("renamed@test.local", output.Data.Email);
        Assert.False(output.Data.EmailVerified);
        Assert.Contains(PersonMessages.PersonUpdatedSuccessfully, output.Messages);
    }

    [UnitFact]
    public async Task GivenTheAddressChangedSinceTheRead_WhenChangingIt_ThenTheOtherChangeStands()
    {
        // Given another request that changes the address between this one's checks and its write
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var atomicWrites = new InMemoryAtomicWrites
        {
            BeforeConditionalWrite = row => row.Email = "other-change@test.local"
        };
        var handler = HandlerFor(persons, atomicWrites: atomicWrites);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "renamed@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then it is refused as a conflict, and the change that landed first is not overwritten
        Assert.False(output.Success);
        Assert.Contains(RelationalErrors.ConcurrencyMessage, output.Errors);
        Assert.Equal("other-change@test.local", target.Email);
    }

    [UnitFact]
    public async Task GivenThePersonDeletedSinceTheRead_WhenRenamingThem_ThenNotFoundAndTheNameStays()
    {
        // Given another request that suspends the person — an erasure request, say — between this one's
        // checks and its write (#205)
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var atomicWrites = new InMemoryAtomicWrites { BeforeConditionalWrite = row => row.IsDeleted = true };
        var handler = HandlerFor(persons, atomicWrites: atomicWrites);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then AF-08a answers, and the name is not written
        Assert.Equal([PersonMessages.PersonNotFound], output.Errors);
        Assert.Equal("user-10", target.Name);
    }

    [UnitFact]
    public async Task GivenScopeAdminOwningTwoScopes_WhenASystemAdminUpdatesThem_ThenEveryScopeIsReturned()
    {
        // Given
        var shared = Scope(1);
        var elsewhere = Scope(2);
        var target = ScopeAdmin(10, "owner@test.local", shared, elsewhere);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equivalent(new[] { shared.PublicId, elsewhere.PublicId }, output.Data!.OwnedScopeIds, strict: true);
    }

    [UnitFact]
    public async Task GivenScopeAdminOwningTwoScopes_WhenTheyUpdateThemselves_ThenEveryScopeIsReturned()
    {
        // Given
        var shared = Scope(1);
        var elsewhere = Scope(2);
        var target = ScopeAdmin(10, "owner@test.local", shared, elsewhere);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.ScopeAdmin, actingPersonId: target.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equivalent(new[] { shared.PublicId, elsewhere.PublicId }, output.Data!.OwnedScopeIds, strict: true);
    }

    [UnitFact]
    public async Task GivenAUserRecordedAsOwningAnotherScope_WhenTheirScopeAdminUpdatesThem_ThenNoOwnershipIsReturned()
    {
        // Given — nothing makes a User an owner (FR-SC-08); the output is trimmed whatever the data
        // holds (FR-PE-19)
        var shared = Scope(1);
        var elsewhere = Scope(2);
        var actor = ScopeAdmin(10, "owner@test.local", shared);
        var target = User(11, shared);
        target.ScopeOwnerships = [new ScopeOwner { ScopeId = elsewhere.Id, Scope = elsewhere }];
        var persons = await PersonsWith(actor, target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.ScopeAdmin, actingPersonId: actor.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Empty(output.Data!.OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenUserUpdatingSelf_WhenUpdatingName_ThenPersonIsUpdated()
    {
        // Given
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("Renamed", output.Data!.Name);
    }

    [UnitFact]
    public async Task GivenAnOutstandingVerificationToken_WhenEmailChanges_ThenTheTokenIsRetired()
    {
        // Given a person holding a live verification token mailed to their current address
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var tokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        await tokens.CreateAsync(new EmailVerificationToken
        {
            PersonId = target.Id,
            TokenHash = "old-address",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        var handler = HandlerFor(persons, verificationTokens: tokens);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "elsewhere@test.local";

        // When the address changes
        var output = await handler.HandleAsync(command);

        // Then the token can no longer verify the new address on the old one's behalf
        Assert.True(output.Success);
        Assert.All([.. tokens.Query()], token => Assert.True(token.Used));
    }

    [UnitFact]
    public async Task GivenAnOutstandingVerificationToken_WhenEmailIsUnchanged_ThenTheTokenStaysLive()
    {
        // Given
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var tokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        await tokens.CreateAsync(new EmailVerificationToken
        {
            PersonId = target.Id,
            TokenHash = "same-address",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        var handler = HandlerFor(persons, verificationTokens: tokens);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.All([.. tokens.Query()], token => Assert.False(token.Used));
    }

    // FR-PE-17: a password-reset link was mailed to the address being replaced, and goes with it.

    private static async Task<AsyncFakeRepository<PasswordResetToken, long>> ResetTokensAsync(
        params PasswordResetToken[] tokens)
    {
        var repository = new AsyncFakeRepository<PasswordResetToken, long>();

        foreach (var token in tokens)
        {
            await repository.CreateAsync(token);
        }

        return repository;
    }

    [UnitFact]
    public async Task GivenOutstandingResetTokens_WhenTheOwnEmailChanges_ThenTheLiveOnesAreRetiredAndNoOtherIsTouched()
    {
        // Given a live and an expired reset token of the person, and a live one of someone else
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var live = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "live",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var expired = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "expired",
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var someoneElses = new PasswordResetToken
        {
            PersonId = target.Id + 1,
            TokenHash = "other",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var resetTokens = await ResetTokensAsync(live, expired, someoneElses);
        var handler = HandlerFor(persons, resetTokens: resetTokens);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "elsewhere@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.True(live.Used);
        Assert.False(expired.Used);
        Assert.False(someoneElses.Used);
    }

    [UnitFact]
    public async Task GivenAnOutstandingResetToken_WhenAnAdministratorChangesTheEmail_ThenTheTokenIsRetired()
    {
        // Given — whoever makes the change
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var live = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "live",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var handler = HandlerFor(persons, resetTokens: await ResetTokensAsync(live));
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "corrected@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.True(live.Used);
    }

    [UnitFact]
    public async Task GivenAnOutstandingResetToken_WhenTheEmailIsUnchanged_ThenTheTokenStaysLive()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var live = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "live",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var handler = HandlerFor(persons, resetTokens: await ResetTokensAsync(live));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.False(live.Used);
    }

    [UnitFact]
    public async Task GivenAnOutstandingResetToken_WhenAnOwnEmailChangeIsRefused_ThenTheTokenStaysLive()
    {
        // Given a wrong password: a refused change changes nothing
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var live = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "live",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var handler = HandlerFor(persons, resetTokens: await ResetTokensAsync(live));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "elsewhere@test.local";
        command.CurrentPassword = "not-the-password";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.False(live.Used);
    }

    [UnitFact]
    public async Task GivenAnEmailChange_WhenTheNewAddressIsSaved_ThenTheResetAndVerificationLinksWereAlreadyRetired()
    {
        // Given a write that records the links' state at the moment the new address is saved
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var reset = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "reset",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var verification = new EmailVerificationToken
        {
            PersonId = target.Id,
            TokenHash = "verify",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var verificationTokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        await verificationTokens.CreateAsync(verification);
        bool? resetUsedDuringSave = null;
        bool? verificationUsedDuringSave = null;

        // An administrator's change makes no conditional write before the address's own (#237).
        var atomicWrites = new InMemoryAtomicWrites
        {
            BeforeConditionalWrite = _ =>
            {
                resetUsedDuringSave ??= reset.Used;
                verificationUsedDuringSave ??= verification.Used;
            }
        };

        var handler = HandlerFor(persons, verificationTokens: verificationTokens,
            resetTokens: await ResetTokensAsync(reset), atomicWrites: atomicWrites);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then — neither link was still live once the new address could be read
        Assert.True(output.Success);
        Assert.True(resetUsedDuringSave);
        Assert.True(verificationUsedDuringSave);
    }

    [UnitFact]
    public async Task GivenLinksMailedToTheOldAddressDuringTheSave_WhenTheEmailChanges_ThenTheSecondPassRetiresThemBeforeTheNotice()
    {
        // Given a reset link and a verification link issued while the save is in flight — after the
        // first pass, still to the old address — and a sender that records their state as it sends
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var resetTokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var verificationTokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        var lateReset = new PasswordResetToken
        {
            PersonId = target.Id,
            TokenHash = "late-reset",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var lateVerification = new EmailVerificationToken
        {
            PersonId = target.Id,
            TokenHash = "late-verify",
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };

        // Issued as the address is written: an administrator's change makes no conditional write before
        // the address's own (#237).
        var issued = false;
        var atomicWrites = new InMemoryAtomicWrites
        {
            BeforeConditionalWrite = _ =>
            {
                if (issued)
                {
                    return;
                }

                issued = true;
                resetTokens.CreateAsync(lateReset).GetAwaiter().GetResult();
                verificationTokens.CreateAsync(lateVerification).GetAwaiter().GetResult();
            }
        };

        bool? resetUsedAtNotice = null;
        var sender = new Mock<IEmailChangeNoticeSender>();
        sender
            .Setup(x => x.SendAsync(It.IsAny<string>(), It.IsAny<EmailSender?>()))
            .Callback<string, EmailSender?>((_, _) => resetUsedAtNotice = lateReset.Used)
            .Returns(Task.CompletedTask);

        var twoFactor = new TwoFactorState();
        var handler = new UpdatePersonCommandHandler(
            PassingValidator(), persons, new AsyncFakeRepository<GoogleUser, long>(),
            Ownership(true), verificationTokens, resetTokens,
            atomicWrites, twoFactor.Configurations, twoFactor.Verifier(),
            sender.Object, new AdminEmailOptions(), twoFactor.RetryAfter, StubScopeEmailSenders.None);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then — both were retired by the pass after the save, and before the notice was sent
        Assert.True(output.Success);
        Assert.True(lateReset.Used);
        Assert.True(lateVerification.Used);
        Assert.True(resetUsedAtNotice);
    }

    [UnitFact]
    public async Task GivenUnchangedEmail_WhenUpdating_ThenEmailVerifiedIsPreserved()
    {
        // Given a verified person whose email is resubmitted unchanged
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then — no false conflict, and the verification flag survives
        Assert.True(output.Success);
        Assert.True(output.Data!.EmailVerified);
    }

    [UnitFact]
    public async Task GivenOwningScopeAdmin_WhenUpdatingScopeUser_ThenPersonIsUpdated()
    {
        // Given a ScopeAdmin who owns the target User's scope
        var scope = Scope(1);
        var target = User(10, scope);
        var actor = ScopeAdmin(11, "owner@test.local", scope);
        var persons = await PersonsWith(target, actor);
        var handler = HandlerFor(persons, ownershipAllowed: true);
        var command = CommandFor(target, (int)Roles.ScopeAdmin, actor.PublicId);
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("Renamed", output.Data!.Name);
    }

    [UnitFact]
    public async Task GivenNonOwningScopeAdmin_WhenUpdatingScopeUser_ThenReturnsNotAuthorized()
    {
        // Given a ScopeAdmin the ownership checker rejects
        var scope = Scope(1);
        var target = User(10, scope);
        var actor = ScopeAdmin(11, "outsider@test.local");
        var persons = await PersonsWith(target, actor);
        var handler = HandlerFor(persons, ownershipAllowed: false);

        // When
        var output = await handler.HandleAsync(CommandFor(target, (int)Roles.ScopeAdmin, actor.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.NotAuthorizedToUpdatePerson, output.Errors);
    }

    [UnitFact]
    public async Task GivenUserUpdatingAnotherPerson_WhenUpdating_ThenReturnsNotAuthorized()
    {
        // Given two Users of the same scope
        var scope = Scope(1);
        var target = User(10, scope);
        var actor = User(11, scope, "other@test.local");
        var persons = await PersonsWith(target, actor);
        var handler = HandlerFor(persons);

        // When
        var output = await handler.HandleAsync(CommandFor(target, (int)Roles.User, actor.PublicId));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.NotAuthorizedToUpdatePerson, output.Errors);
    }

    [UnitFact]
    public async Task GivenUnknownPersonId_WhenUpdating_ThenReturnsPersonNotFound()
    {
        // Given an empty store (AF-08a)
        var persons = await PersonsWith();
        var handler = HandlerFor(persons);

        // When
        var output = await handler.HandleAsync(new UpdatePersonCommand
        {
            Id = Guid.NewGuid(),
            Name = "Ana",
            Email = "ana@test.local",
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        });

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.PersonNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenDeletedPerson_WhenUpdating_ThenReturnsPersonNotFound()
    {
        // Given a logically deleted person (AF-08a)
        var scope = Scope(1);
        var target = User(10, scope);
        target.IsDeleted = true;
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);

        // When
        var output = await handler.HandleAsync(CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.PersonNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenEmailTakenByAnotherUserInScope_WhenUpdating_ThenReturnsEmailAlreadyExists()
    {
        // Given two Users in one scope (AF-08b, FR-PE-09 within scope)
        var scope = Scope(1);
        var target = User(10, scope);
        var other = User(11, scope, "taken@test.local");
        var persons = await PersonsWith(target, other);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.Email = "taken@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenEmailTakenByAnotherAdmin_WhenUpdatingAdmin_ThenReturnsEmailAlreadyExists()
    {
        // Given two admins (AF-08b, FR-PE-09 system-wide)
        var scope = Scope(1);
        var target = ScopeAdmin(10, "admin@test.local", scope);
        var other = ScopeAdmin(11, "taken@test.local", scope);
        var persons = await PersonsWith(target, other);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.Email = "taken@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenRoleChangeOntoAnAddressAnAdminHolds_WhenUpdating_ThenReturnsEmailAlreadyExists()
    {
        // Given a User and an administrator who share an address. That is legal while they are in
        // different namespaces — a User's address is unique within their scope, an admin's is unique
        // system-wide — but promoting the User to System Admin moves them into the admin namespace,
        // where the address is already taken.
        //
        // The uniqueness check used to run only when the *email* changed, so this promotion, which
        // does not touch the address, slipped past it. UC-11's admin lookup then resolves one of the
        // two rows and stops, leaving the other person unable to log in at all.
        var scope = Scope(1);
        var target = User(10, scope, "shared@test.local");
        var existingAdmin = ScopeAdmin(11, "shared@test.local");
        var persons = await PersonsWith(target, existingAdmin);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);

        // Then — nothing was written: the target keeps their role and their scope membership
        var stored = persons.Query().ToList().Single(person => person.Id == target.Id);
        Assert.Equal((long)Roles.User, stored.RoleId);
        Assert.NotNull(stored.ScopeMembership);
    }

    [UnitFact]
    public async Task GivenRoleChangeOntoAFreeAddress_WhenUpdating_ThenThePromotionSucceeds()
    {
        // Given the same promotion where nobody else holds the address. The re-check must not turn
        // an ordinary promotion into a conflict — the person being updated is excluded from it.
        var scope = Scope(1);
        var target = User(10, scope, "solo@test.local");
        var persons = await PersonsWith(target, ScopeAdmin(11, "someone-else@test.local"));
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);

        var stored = persons.Query().ToList().Single(person => person.Id == target.Id);
        Assert.Equal((long)Roles.SystemAdmin, stored.RoleId);
        Assert.Null(stored.ScopeMembership);

        // Then — the address was not touched, so verification survives (only an email change clears it)
        Assert.True(stored.EmailVerified);
    }

    [UnitFact]
    public async Task GivenEmailHeldByAGoogleUserOfTheScope_WhenUpdatingAUser_ThenReturnsEmailAlreadyExists()
    {
        // Given a scope whose address space it shares with its Google Users (FR-GO-07): moving a
        // User onto an address a Google User holds is the same conflict as moving them onto another
        // User's.
        var scope = Scope(1);
        var target = User(10, scope, "user@test.local");
        var persons = await PersonsWith(target);
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        await googleUsers.CreateAsync(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = "google-sub",
            Email = "TAKEN@test.local",
            ScopeId = scope.Id
        });

        var handler = HandlerFor(persons, googleUsers: googleUsers);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.Email = "taken@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
        Assert.Equal("user@test.local", persons.Query().ToList().Single(x => x.Id == target.Id).Email);
    }

    [UnitFact]
    public async Task GivenNonSystemAdminActor_WhenChangingRole_ThenReturnsRoleChangeRequiresSystemAdmin()
    {
        // Given an owning ScopeAdmin attempting a role change (AF-08c)
        var scope = Scope(1);
        var target = User(10, scope);
        var actor = ScopeAdmin(11, "owner@test.local", scope);
        var persons = await PersonsWith(target, actor);
        var handler = HandlerFor(persons, ownershipAllowed: true);
        var command = CommandFor(target, (int)Roles.ScopeAdmin, actor.PublicId);
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.RoleChangeRequiresSystemAdmin, output.Errors);
    }

    [UnitFact]
    public async Task GivenSystemAdminPromotingUserToScopeAdmin_WhenUpdating_ThenReturnsUnsupportedTransition()
    {
        // Given a User being pushed to ScopeAdmin, which would need a target scope
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.ScopeAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.UnsupportedRoleTransition, output.Errors);
    }

    [UnitFact]
    public async Task GivenSystemAdminPromotingUserToSystemAdmin_WhenUpdating_ThenScopeMembershipIsCleared()
    {
        // Given a User promoted to SystemAdmin, who must end up with no scope (FR-PE-10)
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal((int)Roles.SystemAdmin, output.Data!.Role);
        Assert.Null(output.Data.ScopeId);
        Assert.Null(target.ScopeMembership);
    }

    [UnitFact]
    public async Task GivenScopeWithAnotherOwner_WhenPromotingOwnerToSystemAdmin_ThenOwnershipsAreKept()
    {
        // Given a Scope Admin co-owning a scope. FR-SC-08 lets a System Admin be a named owner, so the
        // promotion takes no ownership away (#224).
        var scope = Scope(1);
        var target = ScopeAdmin(10, "first@test.local", scope);
        var coOwner = ScopeAdmin(11, "second@test.local", scope);
        var persons = await PersonsWith(target, coOwner);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal((int)Roles.SystemAdmin, output.Data!.Role);
        Assert.Equal([scope.PublicId], output.Data.OwnedScopeIds);
        Assert.Equal([scope.Id], target.ScopeOwnerships.Select(x => x.ScopeId));
    }

    [UnitFact]
    public async Task GivenSoleOwner_WhenPromotingToSystemAdmin_ThenPromotedAndStillTheOwner()
    {
        // Given a scope whose only owner is the target. Keeping the ownership is what keeps the scope —
        // and the applications whose owner the target is — owned (NFR-12, #224).
        var scope = Scope(1);
        var target = ScopeAdmin(10, "only@test.local", scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.RoleId = (int)Roles.SystemAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal((long)Roles.SystemAdmin, target.RoleId);
        Assert.Equal([scope.PublicId], output.Data!.OwnedScopeIds);
        Assert.Single(target.ScopeOwnerships);
    }

    [UnitFact]
    public async Task GivenTheOnlySystemAdmin_WhenChangingTheirOwnRoleToScopeAdmin_ThenUnsupportedAndStillSystemAdmin()
    {
        // Given the only System Admin, demoting themselves. UC-08 changes a role only to SystemAdmin
        // (AF-08f), so it can never leave the system without one (#203).
        var target = SystemAdmin(10, "only-admin@test.local");
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, target.PublicId);
        command.RoleId = (int)Roles.ScopeAdmin;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Equal([PersonMessages.UnsupportedRoleTransition], output.Errors);
        Assert.Equal((long)Roles.SystemAdmin, target.RoleId);
    }

    [UnitFact]
    public async Task GivenNullRoleId_WhenUpdating_ThenRoleIsUnchanged()
    {
        // Given a User whose command carries no role
        var scope = Scope(1);
        var target = User(10, scope);
        var persons = await PersonsWith(target);
        var handler = HandlerFor(persons);
        var command = CommandFor(target, (int)Roles.SystemAdmin, Guid.NewGuid());
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal((int)Roles.User, output.Data!.Role);
        Assert.NotNull(target.ScopeMembership);
    }

    // FR-AU-11: a new address is a credential change, wherever it comes from; a new name is not.

    [UnitFact]
    public async Task GivenSystemAdminChangingAnotherPersonsEmail_WhenHandlingUpdate_ThenTheirSecurityStampIsReplaced()
    {
        // Given
        var target = User(10, Scope(1));
        var stamp = target.SecurityStamp;
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.NotEqual(stamp, target.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenANameOnlyUpdate_WhenHandlingUpdate_ThenTheSecurityStampIsKept()
    {
        // Given
        var target = User(10, Scope(1));
        var stamp = target.SecurityStamp;
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal(stamp, target.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenAnEmailChangeOnlyInCase_WhenHandlingUpdate_ThenItCountsAsAChangeButStaysVerified()
    {
        // Given — a change is detected ordinally, as stored, so a different casing is a different
        // address: it fails closed, revoking and notifying rather than letting a variant slip through.
        // The mailbox is the same one, though — addresses compare case-insensitively everywhere else —
        // so the verification it earned stands (#225)
        var target = User(10, Scope(1), email: "user@test.local");
        var stamp = target.SecurityStamp;
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "USER@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.NotEqual(stamp, target.SecurityStamp);
        Assert.Equal("USER@test.local", target.Email);
        Assert.True(target.EmailVerified);
        Assert.Equal(["user@test.local"], twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenOnlySurroundingWhitespace_WhenHandlingUpdate_ThenItIsNoChangeAndNothingNewIsStored()
    {
        // Given — the comparison is of the trimmed values, and the padding is not written either
        var target = User(10, Scope(1), email: "user@test.local");
        var stamp = target.SecurityStamp;
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = " user@test.local ";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("user@test.local", target.Email);
        Assert.Equal(stamp, target.SecurityStamp);
        Assert.True(target.EmailVerified);
    }

    [UnitFact]
    public async Task GivenOwnChangeToAVariantACaseInsensitiveComparisonFolds_WhenNoPassword_ThenRefused()
    {
        // Given — final and medial sigma are distinct characters that OrdinalIgnoreCase treats as
        // equal; read that way, this change would have skipped re-authentication altogether
        var target = User(10, Scope(1), email: "a@x\u03c3.gr");
        var stamp = target.SecurityStamp;
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "a@x\u03c2.gr";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.Equal("a@x\u03c3.gr", target.Email);
        Assert.Equal(stamp, target.SecurityStamp);
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenSystemAdminChangingTheirOwnEmailWithoutPassword_WhenHandlingUpdate_ThenRefused()
    {
        // Given — the role grants nothing here: their own address is re-authenticated like anyone's
        var admin = ScopeAdmin(10, email: "root@test.local");
        admin.RoleId = (long)Roles.SystemAdmin;
        var stamp = admin.SecurityStamp;
        var handler = HandlerFor(await PersonsWith(admin));
        var command = CommandFor(admin, (int)Roles.SystemAdmin, actingPersonId: admin.PublicId);
        command.Email = "elsewhere@test.local";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.Equal("root@test.local", admin.Email);
        Assert.Equal(stamp, admin.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenSystemAdminChangingTheirOwnEmailWithPassword_WhenHandlingUpdate_ThenUpdatedAndTheStampRotated()
    {
        // Given
        var admin = ScopeAdmin(10, email: "root@test.local");
        admin.RoleId = (long)Roles.SystemAdmin;
        var stamp = admin.SecurityStamp;
        var handler = HandlerFor(await PersonsWith(admin));
        var command = CommandFor(admin, (int)Roles.SystemAdmin, actingPersonId: admin.PublicId);
        command.Email = "elsewhere@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("elsewhere@test.local", admin.Email);
        Assert.NotEqual(stamp, admin.SecurityStamp);
    }

    // FR-PE-14: changing your own email needs your password, and your second factor when active.

    [UnitFact]
    public async Task GivenUserChangingOwnEmailWithoutPassword_WhenHandlingUpdate_ThenRefusedAndNothingChanges()
    {
        // Given
        var target = User(10, Scope(1));
        var stamp = target.SecurityStamp;
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "taken-over@test.local";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.Equal("user@test.local", target.Email);
        Assert.True(target.EmailVerified);
        Assert.Equal(stamp, target.SecurityStamp);
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenUserChangingOwnEmailWithWrongPassword_WhenHandlingUpdate_ThenRefused()
    {
        // Given
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "taken-over@test.local";
        command.CurrentPassword = "not-the-password";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.Equal("user@test.local", target.Email);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeWithPasswordButNoSecondFactor_WhenTwoFactorIsActive_ThenRefused()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "taken-over@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.Equal("user@test.local", target.Email);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeWithPasswordAndAWrongCode_WhenTwoFactorIsActive_ThenRefused()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "taken-over@test.local";
        command.TwoFactorCode = "000000";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeWithPasswordAndAppCode_WhenTwoFactorIsActive_ThenUpdated()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.TwoFactorCode = CurrentTotpCode();

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("moved@test.local", output.Data!.Email);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeWithPasswordAndRecoveryCode_WhenTwoFactorIsActive_ThenUpdatedAndTheCodeIsSpent()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        var recoveryCode = await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.TwoFactorCode = recoveryCode;

        // When
        var output = await handler.HandleAsync(command);

        // Then — a recovery code is good once, here as everywhere
        Assert.True(output.Success);
        Assert.True(Assert.Single([.. twoFactor.RecoveryCodes.Query()]).Used);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeWithThePassword_WhenTwoFactorIsNotActive_ThenUpdated()
    {
        // Given
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("moved@test.local", output.Data!.Email);
        Assert.False(output.Data.EmailVerified);
    }

    [UnitFact]
    public async Task GivenOwnEmailChangeToATakenAddressWithoutPassword_WhenHandlingUpdate_ThenThePasswordIsAskedForFirst()
    {
        // Given — without the password the caller must not learn whether an address is taken
        var scope = Scope(1);
        var target = User(10, scope);
        var other = User(11, scope, email: "taken@test.local");
        var handler = HandlerFor(await PersonsWith(target, other));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "taken@test.local";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.DoesNotContain(PersonMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenSystemAdminChangingAnotherPersonsEmailWithoutPassword_WhenHandlingUpdate_ThenUpdated()
    {
        // Given — the administrator's own authorisation covers it; the target's credential is not theirs
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("moved@test.local", target.Email);
    }

    [UnitFact]
    public async Task GivenUserRenamingThemselvesWithoutPassword_WhenHandlingUpdate_ThenUpdated()
    {
        // Given — no credential changes, so none is asked for
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Name = "Renamed";
        command.CurrentPassword = null;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("Renamed", target.Name);
    }

    // FR-PE-15: the previous address is told, and told nothing about the new one.

    [UnitFact]
    public async Task GivenOwnEmailChange_WhenHandlingUpdate_ThenThePreviousAddressIsNotified()
    {
        // Given
        var target = User(10, Scope(1), email: "before@test.local");
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "after@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal(["before@test.local"], twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenAdministratorEmailChange_WhenHandlingUpdate_ThenThePreviousAddressIsNotified()
    {
        // Given
        var target = User(10, Scope(1), email: "before@test.local");
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "after@test.local";

        // When
        await handler.HandleAsync(command);

        // Then
        Assert.Equal(["before@test.local"], twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenNoEmailChange_WhenHandlingUpdate_ThenNoNoticeIsSent()
    {
        // Given
        var target = User(10, Scope(1));
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Name = "Renamed";

        // When
        await handler.HandleAsync(command);

        // Then
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    // A stored address never carries surrounding whitespace: sign-in and recovery match it exactly
    // (case aside), so a padded copy would no longer be found.

    [UnitFact]
    public async Task GivenAPaddedNewAddress_WhenHandlingUpdate_ThenTheTrimmedAddressIsStored()
    {
        // Given
        var target = User(10, Scope(1), email: "before@test.local");
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "  after@test.local ";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("after@test.local", target.Email);
        Assert.Equal("after@test.local", output.Data!.Email);
        Assert.Equal(["before@test.local"], twoFactor.NoticesSentTo);
    }

    // FR-AU-11: the stamp is replaced before the save, so a failed save leaves tokens revoked, and
    // again after it, so a token issued while the save was in flight — under the first new stamp,
    // with the old address — does not survive the change either.

    [UnitFact]
    public async Task GivenAnEmailChange_WhenHandlingUpdate_ThenTheStampInPlaceDuringTheSaveIsReplacedToo()
    {
        // Given a write that records the stamp a concurrent sign-in would have read during the save
        var target = User(10, Scope(1));
        var original = target.SecurityStamp;
        var persons = await PersonsWith(target);
        Guid? duringSave = null;

        // An administrator's change makes no conditional write before the address's own (#237).
        var atomicWrites = new InMemoryAtomicWrites
        {
            BeforeConditionalWrite = person => duringSave ??= person.SecurityStamp
        };

        var handler = HandlerFor(persons, atomicWrites: atomicWrites);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then — rotated before the save, and again after it
        Assert.True(output.Success);
        Assert.NotNull(duringSave);
        Assert.NotEqual(original, duringSave);
        Assert.NotEqual(duringSave, target.SecurityStamp);
        Assert.NotEqual(original, target.SecurityStamp);
    }

    // FR-AU-13: the re-authentication budget

    [UnitFact]
    public async Task GivenAWrongPasswordAndAWrongCode_WhenEachIsPresented_ThenTheAnswersAreIdentical()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);

        var wrongPassword = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        wrongPassword.Email = "moved@test.local";
        wrongPassword.CurrentPassword = "not-the-password";
        wrongPassword.TwoFactorCode = CurrentTotpCode();

        var wrongCode = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        wrongCode.Email = "moved@test.local";
        wrongCode.TwoFactorCode = "000000";

        // When
        var first = await handler.HandleAsync(wrongPassword);
        var second = await handler.HandleAsync(wrongCode);

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], first.Errors);
        Assert.Equal(first.Errors, second.Errors);
    }

    [UnitFact]
    public async Task GivenAPausedBudget_WhenTheRightPasswordIsPresented_ThenTheEmailIsNotChanged()
    {
        // Given
        var target = User(10, Scope(1));
        target.ReauthenticationPausedUntil = DateTime.UtcNow.AddMinutes(10);
        var stamp = target.SecurityStamp;
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], output.Errors);
        Assert.Equal("user@test.local", target.Email);
        Assert.Equal(stamp, target.SecurityStamp);
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenAWrongPassword_WhenChangingTheOwnEmail_ThenTheFailureIsCountedAndTheSignInBudgetsAreUntouched()
    {
        // Given
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.CurrentPassword = "not-the-password";

        // When
        await handler.HandleAsync(command);

        // Then
        Assert.Equal(1, target.FailedReauthenticationAttempts);
        Assert.Equal(0, target.FailedLoginAttempts);
        Assert.Equal(0, target.FailedSecondFactorAttempts);
    }

    [UnitFact]
    public async Task GivenAWrongPassword_WhenChangingTheOwnEmailWithTwoFactorActive_ThenTheFactorIsStillChecked()
    {
        // Given an active configuration with the Email method and a live code
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.ActivateAsync(target);
        var configuration = twoFactor.Configurations.Query().Single();
        configuration.EmailEnabled = true;
        var emailCode = new TwoFactorEmailCode
        {
            TwoFactorAuthId = configuration.Id,
            CodeHash = Hash.EncodeWithRandomSalt("123456", out var salt, PasswordHashing.Configuration),
            Salt = salt,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        };
        await twoFactor.EmailCodes.CreateAsync(emailCode);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.CurrentPassword = "not-the-password";
        command.TwoFactorCode = "000000";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], output.Errors);
        Assert.Equal(1, emailCode.FailedAttempts);
    }

    // FR-PE-16 (AF-08j): an own email change mails the previous address (FR-PE-15), so it is charged to
    // the person's account-email budget — one per cooldown, five a day — once the password and factor
    // check out, and before the factor is spent or anything is written. Switching an address back and
    // forth therefore mails the address it leaves at most five times a day.

    [UnitFact]
    public async Task GivenAnOwnEmailChangeInsideTheCooldown_WhenHandlingUpdate_ThenRefusedAndNothingChangesOrIsSent()
    {
        // Given
        var target = User(10, Scope(1));
        target.AccountEmailLastSentAt = DateTime.UtcNow.AddMinutes(-1);
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        var original = target.Email;
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailSentRecently, output.Errors);
        Assert.Equal(original, target.Email);
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenChangingOwnEmail_ThenRefusedWithTheDailyLimit()
    {
        // Given
        var target = User(10, Scope(1));
        target.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        target.AccountEmailWindowEndsAt = DateTime.UtcNow.AddHours(10);
        target.AccountEmailLastSentAt = DateTime.UtcNow.AddHours(-2);
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(AuthMessages.AccountEmailLimitReached, output.Errors);
        Assert.NotEqual("moved@test.local", target.Email);
    }

    [UnitFact]
    public async Task GivenAnAddressSwitchedBackAndForth_WhenChangingOwnEmailRepeatedly_ThenTheLeftAddressIsMailedAtMostFiveTimes()
    {
        // Given no cooldown, so only the daily cap bounds it — the victim's address and the attacker's
        var target = User(10, Scope(1));
        var victim = target.Email;
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor, cooldown: TimeSpan.Zero);

        // When the address is switched ten times
        var refusals = new List<string>();

        for (var change = 0; change < 10; change++)
        {
            var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
            command.Email = change % 2 == 0 ? "attacker@test.local" : victim;
            refusals.AddRange((await handler.HandleAsync(command)).Errors);
        }

        // Then — five changes and five notices in all, then the daily limit; the address stays where
        // the fifth change left it, so the victim is mailed only for the changes that left it
        Assert.Equal(AccountEmailBudget.MaxPerDay, twoFactor.NoticesSentTo.Count);
        Assert.True(twoFactor.NoticesSentTo.Count(x => x == victim) <= AccountEmailBudget.MaxPerDay);
        Assert.NotEmpty(refusals);
        Assert.All(refusals, refusal => Assert.Equal(AuthMessages.AccountEmailLimitReached, refusal));
    }

    [UnitFact]
    public async Task GivenAWrongPassword_WhenChangingOwnEmail_ThenTheAccountEmailBudgetIsNotCharged()
    {
        // Given
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.CurrentPassword = "not-the-password";

        // When
        await handler.HandleAsync(command);

        // Then
        Assert.Equal(0, target.AccountEmailsSent);
    }

    [UnitFact]
    public async Task GivenASpentDayAndAValidRecoveryCode_WhenChangingOwnEmail_ThenTheCodeIsNotSpent()
    {
        // Given — the budget is reserved before the factor is spent, so a refusal costs no code
        var target = User(10, Scope(1));
        target.AccountEmailLastSentAt = DateTime.UtcNow.AddMinutes(-1);
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        var recoveryCode = await twoFactor.ActivateAsync(target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.TwoFactorCode = recoveryCode;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(AuthMessages.EmailSentRecently, output.Errors);
        Assert.False(Assert.Single([.. twoFactor.RecoveryCodes.Query()]).Used);
    }

    [UnitFact]
    public async Task GivenAnOwnEmailChange_WhenItSucceeds_ThenOneSendIsChargedToTheBudget()
    {
        // Given
        var target = User(10, Scope(1));
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal(1, target.AccountEmailsSent);
    }

    [UnitFact]
    public async Task GivenAnAdministratorChangesTheEmailOfAPersonWithASpentDay_WhenHandlingUpdate_ThenItIsUpdatedAndNothingIsCharged()
    {
        // Given — an administrator's change is their authority, not the person's own request
        var target = User(10, Scope(1));
        target.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        target.AccountEmailWindowEndsAt = DateTime.UtcNow.AddHours(10);
        target.AccountEmailLastSentAt = DateTime.UtcNow.AddMinutes(-1);
        var handler = HandlerFor(await PersonsWith(target));
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal(AccountEmailBudget.MaxPerDay, target.AccountEmailsSent);
    }

    // FR-PE-18 (AF-08k): an own email change is refused while the email sign-in method is enabled,
    // active or pending — sign-in codes would otherwise go to an address nobody has proved. Decided
    // once the credentials are accepted, so it tells nobody without them anything, and before the
    // budget, the factor or the address are touched, so it costs nothing.

    private static async Task<string> ActivateWithEmailAsync(TwoFactorState twoFactor, Person person)
    {
        var recoveryCode = await twoFactor.ActivateAsync(person);
        twoFactor.Configurations.Query().Single(x => x.PersonId == person.Id).EmailEnabled = true;

        return recoveryCode;
    }

    [UnitFact]
    public async Task GivenTheEmailSignInMethodIsActive_WhenChangingOwnEmailWithValidCredentials_ThenRefusedAndNothingIsChargedOrSpent()
    {
        // Given
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        var recoveryCode = await ActivateWithEmailAsync(twoFactor, target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        var original = target.Email;
        command.Email = "moved@test.local";
        command.TwoFactorCode = recoveryCode;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailSignInMethodEnabled, output.Errors);
        Assert.Equal(original, target.Email);
        Assert.False(Assert.Single([.. twoFactor.RecoveryCodes.Query()]).Used);
        Assert.Equal(0, target.AccountEmailsSent);
        Assert.Equal(0, target.FailedReauthenticationAttempts);
        Assert.Empty(twoFactor.NoticesSentTo);
    }

    [UnitFact]
    public async Task GivenAPendingEmailSetup_WhenChangingOwnEmail_ThenRefused()
    {
        // Given an Email setup not yet confirmed: its code went to the current address, and confirming
        // it after the change would turn sign-in codes on at the new one
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await twoFactor.Configurations.CreateAsync(new TwoFactorAuth { PersonId = target.Id, IsActive = false, EmailEnabled = true });
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(PersonMessages.EmailSignInMethodEnabled, output.Errors);
    }

    [UnitFact]
    public async Task GivenTheEmailSignInMethodIsActive_WhenChangingOwnEmailWithAWrongPassword_ThenTheCredentialRefusalAnswers()
    {
        // Given — without the credentials, the caller learns nothing about the account's methods
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        var recoveryCode = await ActivateWithEmailAsync(twoFactor, target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";
        command.CurrentPassword = "not-the-password";
        command.TwoFactorCode = recoveryCode;

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.DoesNotContain(PersonMessages.EmailSignInMethodEnabled, output.Errors);
    }

    [UnitFact]
    public async Task GivenTheEmailSignInMethodIsActive_WhenAnAdministratorChangesTheEmail_ThenItIsUpdated()
    {
        // Given — an administrator's change is unchanged by FR-PE-18
        var target = User(10, Scope(1));
        var persons = await PersonsWith(target);
        var twoFactor = new TwoFactorState();
        await ActivateWithEmailAsync(twoFactor, target);
        var handler = HandlerFor(persons, twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenChangingOwnEmail_ThenTheWaitUntilTheWindowEndsIsAdvised()
    {
        // Given a window ending in ten hours
        var target = User(10, Scope(1));
        target.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        target.AccountEmailWindowEndsAt = DateTime.UtcNow.AddHours(10);
        target.AccountEmailLastSentAt = DateTime.UtcNow.AddHours(-2);
        var twoFactor = new TwoFactorState();
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor);
        var command = CommandFor(target, (int)Roles.User, actingPersonId: target.PublicId);
        command.Email = "moved@test.local";

        // When
        await handler.HandleAsync(command);

        // Then
        var wait = Assert.Single(twoFactor.RetryAfter.Advised);
        Assert.InRange(wait, TimeSpan.FromHours(10) - TimeSpan.FromMinutes(1), TimeSpan.FromHours(10));
    }

    [UnitFact]
    public async Task GivenAUserOfAScopeWithASender_WhenChangingTheEmail_ThenTheNoticeCarriesTheScopeSender()
    {
        // Given
        var target = User(10, Scope(1), email: "user@test.local");
        var twoFactor = new TwoFactorState();
        var sender = new EmailSender("moneta@mg.example.com", "Moneta");
        var handler = HandlerFor(await PersonsWith(target), twoFactor: twoFactor,
            scopeSenders: new StubScopeEmailSenders(sender));
        var command = CommandFor(target, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        command.Email = "moved@test.local";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal([sender], twoFactor.NoticeSenders);
    }
}
