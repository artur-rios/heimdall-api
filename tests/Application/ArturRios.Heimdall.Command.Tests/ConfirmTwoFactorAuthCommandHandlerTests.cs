using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Output;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;
using OtpNet;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ConfirmTwoFactorAuthCommandHandler (UC-37): the main flow for each method
// combination, AF-37a (no pending setup — covering both "never initiated" and "caller not resolvable
// as an eligible person", the UC-37 shape of a Google User), AF-37b (appCode missing/incorrect),
// AF-37c (emailCode missing/incorrect/expired/already used), and AF-37d (already active).
public class ConfirmTwoFactorAuthCommandHandlerTests
{
    private const string Base32Secret = "JBSWY3DPEHPK3PXP";
    private const string EmailCode = "123456";

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<TwoFactorAuth, long> TwoFactorAuths,
        AsyncFakeRepository<TwoFactorEmailCode, long> EmailCodes,
        AsyncFakeRepository<TwoFactorRecoveryCode, long> RecoveryCodes,
        Mock<ITotpSecretProtector> Protector,
        Person Person)
    {
        public ConfirmTwoFactorAuthCommandHandler Handler() =>
            new(
                Persons,
                TwoFactorAuths,
                TwoFactorAuths,
                EmailCodes,
                InMemoryAtomicWrites.Instance,
                RecoveryCodes,
                RecoveryCodes,
                TotpVerifier(),
                InMemoryWriteTransactions.Instance);

        // The real TOTP verifier over the fixture's fake repository, not a stub: the single-use rule
        // it enforces (a code cannot be presented twice) is part of what these tests exercise.
        public TotpCodeVerifier TotpVerifier() => new(Protector.Object, InMemoryAtomicWrites.Instance);

        public ConfirmTwoFactorAuthCommand Command(string? appCode = null, string? emailCode = null) => new()
        {
            AppCode = appCode,
            EmailCode = emailCode,
            ActingPersonId = Person.PublicId,
            ActingRole = (int)Roles.User
        };
    }

    private static string CurrentTotpCode() => new Totp(Base32Encoding.ToBytes(Base32Secret)).ComputeTotp();

    private static async Task<Fixture> FixtureAsync()
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "person",
            Email = "person@test.local",
            RoleId = (long)Roles.User
        };
        await persons.CreateAsync(person);

        var protector = new Mock<ITotpSecretProtector>();
        protector.Setup(p => p.Unprotect(It.IsAny<byte[]>())).Returns(Base32Secret);

        return new Fixture(
            persons,
            new AsyncFakeRepository<TwoFactorAuth, long>(),
            new AsyncFakeRepository<TwoFactorEmailCode, long>(),
            new AsyncFakeRepository<TwoFactorRecoveryCode, long>(),
            protector,
            person);
    }

    private static async Task<TwoFactorAuth> SeedPendingAsync(
        Fixture fixture, bool appEnabled, bool emailEnabled)
    {
        var twoFactorAuth = new TwoFactorAuth
        {
            PersonId = fixture.Person.Id,
            IsActive = false,
            AppEnabled = appEnabled,
            EmailEnabled = emailEnabled,
            TotpSecretEncrypted = appEnabled ? [1, 2, 3] : null
        };
        await fixture.TwoFactorAuths.CreateAsync(twoFactorAuth);

        return twoFactorAuth;
    }

    private static async Task<TwoFactorEmailCode> SeedEmailCodeAsync(
        Fixture fixture, long twoFactorAuthId, bool used = false, bool expired = false)
    {
        var codeHash = Hash.EncodeWithRandomSalt(EmailCode, out var salt, PasswordHashing.Configuration);
        var emailCode = new TwoFactorEmailCode
        {
            TwoFactorAuthId = twoFactorAuthId,
            CodeHash = codeHash,
            Salt = salt,
            ExpiresAt = expired ? DateTime.UtcNow.AddMinutes(-1) : DateTime.UtcNow.AddMinutes(10),
            Used = used
        };
        await fixture.EmailCodes.CreateAsync(emailCode);

        return emailCode;
    }

    [UnitFact]
    public async Task GivenRecoveryCodeWritesFail_WhenHandlingConfirmTwoFactorAuth_ThenSetupIsNotActivated()
    {
        // Given a store that refuses to write recovery codes. The order the handler writes in is the
        // whole point: activating first and issuing codes afterwards would leave a caller whose
        // request reported failure with two-factor switched on and not one recovery code to their
        // name — locked out of their own account by a call that said it had not worked.
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);
        var recoveryCodes = new FailingRecoveryCodeRepository();
        var transactions = new InMemoryWriteTransactions();

        var handler = new ConfirmTwoFactorAuthCommandHandler(
            fixture.Persons,
            fixture.TwoFactorAuths,
            fixture.TwoFactorAuths,
            fixture.EmailCodes,
            InMemoryAtomicWrites.Instance,
            recoveryCodes,
            recoveryCodes,
            fixture.TotpVerifier(),
            transactions);

        // When
        var output = await handler.HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then — the request fails, the configuration is left exactly as it was, and nothing written on
        // the way, the security stamp included, is committed (#209)
        Assert.False(output.Success);
        Assert.False(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
        Assert.False(twoFactorAuth.IsActive);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(0, transactions.Committed);
    }

    [UnitFact]
    public async Task GivenCodesLeftByAFailedAttempt_WhenHandlingConfirmTwoFactorAuth_ThenOnlyTheReturnedCodesRemain()
    {
        // Given ten recovery codes stored against a configuration that never activated — what a run
        // that wrote its codes and then failed to activate leaves behind. Nobody was ever told them,
        // and they must not survive alongside the set this attempt returns.
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        for (var i = 0; i < 10; i++)
        {
            await fixture.RecoveryCodes.CreateAsync(new TwoFactorRecoveryCode
            {
                TwoFactorAuthId = twoFactorAuth.Id,
                CodeHash = [(byte)i],
                Used = false
            });
        }

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then — ten rows, and every one of them a code the caller was just handed
        Assert.True(output.Success);

        var stored = fixture.RecoveryCodes.Query().ToList();
        Assert.Equal(10, stored.Count);

        var issued = output.Data!.RecoveryCodes.Select(code => RecoveryCodes.DigestOf(code)!).ToList();
        Assert.All(stored, code => Assert.Contains(issued, hash => hash.SequenceEqual(code.CodeHash)));
    }

    /// <summary>
    ///     A recovery-code store whose writes always fail, for proving what the handler does when it
    ///     cannot issue the codes it is about to promise.
    /// </summary>
    private sealed class FailingRecoveryCodeRepository
        : AsyncFakeRepository<TwoFactorRecoveryCode, long>, IAsyncRepository<TwoFactorRecoveryCode, long>
    {
        Task<DataOutput<IEnumerable<long>>> IAsyncRepository<TwoFactorRecoveryCode, long>.CreateRangeAsync(
            IEnumerable<TwoFactorRecoveryCode> entities, CancellationToken cancellationToken) =>
            Task.FromResult(DataOutput<IEnumerable<long>>.New
                .WithError("recovery codes could not be written"));
    }

    [UnitFact]
    public async Task GivenValidAppAndEmailCodes_WhenHandlingConfirmTwoFactorAuth_ThenSetupIsActivatedWithTenRecoveryCodes()
    {
        // Given
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: true);
        var emailCode = await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode(), EmailCode));

        // Then — response
        Assert.True(output.Success);
        Assert.Contains(TwoFactorMessages.SetupConfirmed, output.Messages);
        Assert.True(output.Data!.Enabled);
        Assert.Equal(10, output.Data.RecoveryCodes.Count);
        Assert.Equal(10, output.Data.RecoveryCodes.Distinct().Count());

        // Then — persisted state
        var stored = Assert.Single([.. fixture.TwoFactorAuths.Query()]);
        Assert.True(stored.IsActive);
        Assert.True(emailCode.Used);
        Assert.Equal(10, fixture.RecoveryCodes.Query().ToList().Count);
        Assert.All([.. fixture.RecoveryCodes.Query()], code => Assert.False(code.Used));
    }

    [UnitFact]
    public async Task GivenValidAppCode_WhenHandlingConfirmTwoFactorAuth_ThenTheCodesAreSixteenCrockfordCharactersStoredByDigest()
    {
        // Given
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then — FR-2F-20: XXXX-XXXX-XXXX-XXXX from Crockford's base32
        Assert.True(output.Success);
        Assert.All(output.Data!.RecoveryCodes, code =>
            Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$", code));

        // Then — stored as SHA-256 of the sixteen characters, hyphens removed
        var stored = fixture.RecoveryCodes.Query().Select(x => x.CodeHash).ToList();
        Assert.All(output.Data.RecoveryCodes, code => Assert.Contains(stored, hash => hash.SequenceEqual(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code.Replace("-", string.Empty))))));
    }

    [UnitFact]
    public async Task GivenOnlyAppEnabledAndValidAppCode_WhenHandlingConfirmTwoFactorAuth_ThenSetupIsActivated()
    {
        // Given
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then
        Assert.True(output.Success);
        Assert.True(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
        Assert.Empty(fixture.EmailCodes.Query().ToList());
    }

    [UnitFact]
    public async Task GivenOnlyEmailEnabledAndValidEmailCode_WhenHandlingConfirmTwoFactorAuth_ThenSetupIsActivated()
    {
        // Given
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        var emailCode = await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(emailCode: EmailCode));

        // Then
        Assert.True(output.Success);
        Assert.True(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
        Assert.True(emailCode.Used);
    }

    [UnitFact]
    public async Task GivenNoTwoFactorAuthRow_WhenHandlingConfirmTwoFactorAuth_ThenReturnsNoPendingSetupError()
    {
        // Given — AF-37a: setup was never initiated
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(TwoFactorMessages.NoPendingSetup, output.Errors);
    }

    [UnitTheory]
    [InlineData(null, null)]
    [InlineData("123456", EmailCode)]
    public async Task GivenAPendingConfigurationWithNoMethod_WhenHandlingConfirmTwoFactorAuth_ThenReturnsNoPendingSetupErrorAndChangesNothing(
        string? appCode, string? emailCode)
    {
        // Given — AF-37a's third shape (§4.9, #421): a row with neither method, which asks no code of
        // anybody, and a live email code stored against it
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: false);
        var stored = await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);
        var stamp = fixture.Person.SecurityStamp;

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(appCode, emailCode));

        // Then — refused before anything is charged, spent, issued or activated
        Assert.Equal([TwoFactorMessages.NoPendingSetup], output.Errors);
        Assert.False(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
        Assert.Empty(fixture.RecoveryCodes.Query().ToList());
        Assert.False(stored.Used);
        Assert.Equal(0, fixture.Person.FailedReauthenticationAttempts);
        Assert.Equal(stamp, fixture.Person.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenCallerNamesNoEligiblePerson_WhenHandlingConfirmTwoFactorAuth_ThenReturnsNoPendingSetupError()
    {
        // Given — AF-37a's other shape: no live Person named by the token (Google User or hard delete)
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.Handler().HandleAsync(new ConfirmTwoFactorAuthCommand
        {
            AppCode = "123456",
            ActingPersonId = Guid.NewGuid(),
            ActingRole = (int)Roles.User
        });

        // Then
        Assert.False(output.Success);
        Assert.Contains(TwoFactorMessages.NoPendingSetup, output.Errors);
    }

    [UnitFact]
    public async Task GivenAppEnabledAndMissingAppCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37b
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.False(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
    }

    [UnitFact]
    public async Task GivenAppEnabledAndIncorrectAppCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37b
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command("000000"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
    }

    [UnitFact]
    public async Task GivenEmailEnabledAndMissingEmailCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37c
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
        Assert.False(Assert.Single([.. fixture.TwoFactorAuths.Query()]).IsActive);
    }

    [UnitFact]
    public async Task GivenEmailEnabledAndIncorrectEmailCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37c
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(emailCode: "654321"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
    }

    [UnitFact]
    public async Task GivenAWrongEmailCode_WhenRetriedWithTheSameAppCode_ThenTheAppCodeWasNotSpent()
    {
        // Given — both methods pending, and a request whose app code is right but whose email code is not
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);
        var appCode = CurrentTotpCode();

        // When the wrong email code is refused, and the same app code is presented again with the right one
        var refused = await fixture.Handler().HandleAsync(fixture.Command(appCode, "654321"));
        var retried = await fixture.Handler().HandleAsync(fixture.Command(appCode, EmailCode));

        // Then — the refusal did not burn the app code's time step (#225)
        Assert.False(refused.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, refused.Errors);
        Assert.True(retried.Success);
    }

    [UnitFact]
    public async Task GivenEmailEnabledAndExpiredEmailCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37c
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id, expired: true);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(emailCode: EmailCode));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
    }

    [UnitFact]
    public async Task GivenEmailEnabledAndAlreadyUsedEmailCode_WhenHandlingConfirmTwoFactorAuth_ThenReturnsTheSharedRefusal()
    {
        // Given — AF-37c
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id, used: true);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(emailCode: EmailCode));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, output.Errors);
    }

    [UnitFact]
    public async Task GivenAlreadyActiveConfiguration_WhenHandlingConfirmTwoFactorAuth_ThenReturnsAlreadyActiveError()
    {
        // Given — AF-37d
        var fixture = await FixtureAsync();
        await fixture.TwoFactorAuths.CreateAsync(new TwoFactorAuth
        {
            PersonId = fixture.Person.Id,
            IsActive = true,
            AppEnabled = true
        });

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(TwoFactorMessages.AlreadyActive, output.Errors);
        Assert.Empty(fixture.RecoveryCodes.Query().ToList());
    }

    // FR-AU-11: activating a second factor revokes every token issued before it.

    [UnitFact]
    public async Task GivenValidAppCode_WhenHandlingConfirm_ThenTheSecurityStampIsReplaced()
    {
        // Given
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);
        var stamp = fixture.Person.SecurityStamp;

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(CurrentTotpCode()));

        // Then
        Assert.True(output.Success);
        Assert.NotEqual(stamp, fixture.Person.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenWrongAppCode_WhenHandlingConfirm_ThenTheSecurityStampIsKept()
    {
        // Given
        var fixture = await FixtureAsync();
        await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);
        var stamp = fixture.Person.SecurityStamp;

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command("000000"));

        // Then
        Assert.False(output.Success);
        Assert.Equal(stamp, fixture.Person.SecurityStamp);
    }

    // FR-AU-13: the re-authentication budget

    [UnitFact]
    public async Task GivenAPausedBudget_WhenTheRightCodesArePresented_ThenRefusedAndNothingIsSpentOrActivated()
    {
        // Given
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: false, emailEnabled: true);
        var emailCode = await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);
        fixture.Person.ReauthenticationPausedUntil = DateTime.UtcNow.AddMinutes(10);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(emailCode: EmailCode));

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], output.Errors);
        Assert.False(twoFactorAuth.IsActive);
        Assert.False(emailCode.Used);
        Assert.Empty(fixture.RecoveryCodes.Query().ToList());
    }

    [UnitFact]
    public async Task GivenAWrongAppCodeAndAWrongEmailCode_WhenEachIsPresented_ThenTheAnswersAreIdentical()
    {
        // Given both methods pending
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: true);
        await SeedEmailCodeAsync(fixture, twoFactorAuth.Id);

        // When
        var wrongApp = await fixture.Handler().HandleAsync(fixture.Command(appCode: "000000", emailCode: EmailCode));
        var wrongEmail = await fixture.Handler().HandleAsync(fixture.Command(appCode: CurrentTotpCode(), emailCode: "000000"));

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], wrongApp.Errors);
        Assert.Equal(wrongApp.Errors, wrongEmail.Errors);
    }

    [UnitFact]
    public async Task GivenFiveWrongCodes_WhenTheRightOneFollows_ThenItIsRefused()
    {
        // Given
        var fixture = await FixtureAsync();
        var twoFactorAuth = await SeedPendingAsync(fixture, appEnabled: true, emailEnabled: false);

        for (var attempt = 0; attempt < ReauthenticationBudget.MaxFailures; attempt++)
        {
            await fixture.Handler().HandleAsync(fixture.Command(appCode: "000000"));
        }

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command(appCode: CurrentTotpCode()));

        // Then
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], output.Errors);
        Assert.False(twoFactorAuth.IsActive);
    }
}
