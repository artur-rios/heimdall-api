using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetScopeEmailLinksCommandHandler: the same checks as the self-registration toggle —
// the values are usable, the scope is live, a Scope Admin actor owns it — then both link bases are
// written (a null or empty one clears) and the scope is returned. Nothing else on the scope moves.
public class SetScopeEmailLinksCommandHandlerTests
{
    private const string VerifyUrl = "https://fortuna.test/verify-email";
    private const string ResetUrl = "https://fortuna.test/password-reset";
    private const string InviteUrl = "https://fortuna.test/join";

    private static IScopeOwnershipChecker OwnershipChecker(bool allowed = true)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change, It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);
        return checker.Object;
    }

    private static async Task<(AsyncFakeRepository<Scope, long> scopes, Scope scope)> ScopeStoreAsync(
        bool isDeleted = false, string? verifyUrl = null, string? resetUrl = null, string? invitationUrl = null)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            Description = "Acme tenant",
            IsDeleted = isDeleted,
            GoogleSignInEnabled = true,
            RegistrationMode = RegistrationModes.OpenWithoutInvites,
            DefaultLegalBasis = 2,
            PrivacyNoticeUri = "https://acme.test/privacy",
            EmailVerificationUrl = verifyUrl,
            PasswordResetUrl = resetUrl,
            RegistrationInvitationUrl = invitationUrl
        };
        await scopes.CreateAsync(scope);
        return (scopes, scope);
    }

    private static SetScopeEmailLinksCommandHandler Handler(
        AsyncFakeRepository<Scope, long> scopes, bool ownershipAllowed = true, IHermesSenderList? senders = null) =>
        new(new SetScopeEmailLinksCommandValidator(), scopes, InMemoryAtomicWrites.Instance,
            OwnershipChecker(ownershipAllowed), senders ?? Senders(HermesSendersState.NotConfigured));

    private static IHermesSenderList Senders(HermesSendersState state, params string[] addresses)
    {
        var list = new Mock<IHermesSenderList>();
        list.Setup(l => l.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new HermesSenders(state, addresses));

        return list.Object;
    }

    private static SetScopeEmailLinksCommand SenderCommand(Guid scopeId, string? address, string? name) => new()
    {
        Id = scopeId,
        SenderAddress = address,
        SenderName = name,
        ActingRole = (int)Roles.SystemAdmin,
        ActingPersonId = Guid.NewGuid()
    };

    private static SetScopeEmailLinksCommand Command(Guid scopeId, string? verifyUrl, string? resetUrl) => new()
    {
        Id = scopeId,
        EmailVerificationUrl = verifyUrl,
        PasswordResetUrl = resetUrl,
        ActingRole = (int)Roles.SystemAdmin,
        ActingPersonId = Guid.NewGuid()
    };

    [UnitFact]
    public async Task GivenAScopeWithNoLinks_WhenSettingBoth_ThenBothAreStoredAndReturned()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        Assert.True(output.Success);
        Assert.Contains(ScopeMessages.EmailLinksUpdatedSuccessfully, output.Messages);
        Assert.Equal(VerifyUrl, output.Data!.EmailVerificationUrl);
        Assert.Equal(ResetUrl, output.Data.PasswordResetUrl);
        Assert.Equal(scope.PublicId, output.Data.Id);
        var stored = scopes.Query().Single();
        Assert.Equal(VerifyUrl, stored.EmailVerificationUrl);
        Assert.Equal(ResetUrl, stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenAScopeWithLinks_WhenSettingNull_ThenBothAreCleared()
    {
        var (scopes, scope) = await ScopeStoreAsync(verifyUrl: VerifyUrl, resetUrl: ResetUrl);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, null, null));

        Assert.True(output.Success);
        Assert.Null(output.Data!.EmailVerificationUrl);
        Assert.Null(output.Data.PasswordResetUrl);
        var stored = scopes.Query().Single();
        Assert.Null(stored.EmailVerificationUrl);
        Assert.Null(stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenAScopeWithLinks_WhenSettingEmptyStrings_ThenBothAreClearedToNull()
    {
        var (scopes, scope) = await ScopeStoreAsync(verifyUrl: VerifyUrl, resetUrl: ResetUrl);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, "", "  "));

        Assert.True(output.Success);
        var stored = scopes.Query().Single();
        Assert.Null(stored.EmailVerificationUrl);
        Assert.Null(stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenAScopeWithLinks_WhenSettingOnlyOne_ThenTheOtherIsClearedBecauseTheBodyIsTheWholeState()
    {
        var (scopes, scope) = await ScopeStoreAsync(verifyUrl: VerifyUrl, resetUrl: ResetUrl);

        await Handler(scopes).HandleAsync(Command(scope.PublicId, "https://fortuna.test/v2", null));

        var stored = scopes.Query().Single();
        Assert.Equal("https://fortuna.test/v2", stored.EmailVerificationUrl);
        Assert.Null(stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenAnOwningScopeAdmin_WhenSettingLinks_ThenTheyAreStored()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var command = Command(scope.PublicId, VerifyUrl, ResetUrl);
        command.ActingRole = (int)Roles.ScopeAdmin;

        var output = await Handler(scopes, ownershipAllowed: true).HandleAsync(command);

        Assert.True(output.Success);
        Assert.Equal(VerifyUrl, scopes.Query().Single().EmailVerificationUrl);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWhoDoesNotOwnTheScope_WhenSettingLinks_ThenNotScopeOwnerAndLinksUnchanged()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        var output = await Handler(scopes, ownershipAllowed: false)
            .HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NotScopeOwner, output.Errors);
        var stored = scopes.Query().Single();
        Assert.Null(stored.EmailVerificationUrl);
        Assert.Null(stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenADeletedScope_WhenSettingLinks_ThenScopeNotFoundAndLinksUnchanged()
    {
        var (scopes, scope) = await ScopeStoreAsync(isDeleted: true);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
        Assert.Null(scopes.Query().Single().EmailVerificationUrl);
    }

    [UnitFact]
    public async Task GivenAnUnknownScope_WhenSettingLinks_ThenScopeNotFound()
    {
        var (scopes, _) = await ScopeStoreAsync();

        var output = await Handler(scopes).HandleAsync(Command(Guid.NewGuid(), VerifyUrl, ResetUrl));

        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenAnUnusableLink_WhenSettingLinks_ThenEmailLinkInvalidAndNothingChanges()
    {
        var (scopes, scope) = await ScopeStoreAsync(verifyUrl: VerifyUrl, resetUrl: ResetUrl);

        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, "/unix/path", ResetUrl));

        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.EmailLinkInvalid, output.Errors);
        var stored = scopes.Query().Single();
        Assert.Equal(VerifyUrl, stored.EmailVerificationUrl);
        Assert.Equal(ResetUrl, stored.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenLinks_WhenSettingThem_ThenEveryOtherScopeFieldIsUntouched()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        await Handler(scopes).HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        var stored = scopes.Query().Single();
        Assert.Equal("Acme", stored.Name);
        Assert.Equal("Acme tenant", stored.Description);
        Assert.True(stored.GoogleSignInEnabled);
        Assert.True(stored.RegistrationMode.OpensSelfRegistration());
        Assert.Equal(2, stored.DefaultLegalBasis);
        Assert.Equal("https://acme.test/privacy", stored.PrivacyNoticeUri);
        Assert.False(stored.IsDeleted);
    }

    [UnitFact]
    public async Task GivenAStoredInvitationUrl_WhenTheCommandOmitsIt_ThenItIsKept()
    {
        // Given a scope with an invitation link, and a body from a client that predates it (FR-SR-10)
        var (scopes, scope) = await ScopeStoreAsync(invitationUrl: InviteUrl);

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        // Then
        Assert.True(output.Success);
        Assert.Equal(InviteUrl, output.Data!.RegistrationInvitationUrl);
        Assert.Equal(InviteUrl, scopes.Query().Single().RegistrationInvitationUrl);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenAStoredInvitationUrl_WhenSentAsNullOrEmpty_ThenItIsCleared(string? sent)
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(invitationUrl: InviteUrl);
        var command = new SetScopeEmailLinksCommand
        {
            Id = scope.PublicId,
            RegistrationInvitationUrl = sent,
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        };

        // When
        var output = await Handler(scopes).HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Null(output.Data!.RegistrationInvitationUrl);
        Assert.Null(scopes.Query().Single().RegistrationInvitationUrl);
    }

    [UnitFact]
    public async Task GivenNoInvitationUrl_WhenOneIsSent_ThenItIsStoredTrimmed()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        var command = new SetScopeEmailLinksCommand
        {
            Id = scope.PublicId,
            RegistrationInvitationUrl = $"  {InviteUrl} ",
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        };

        // When
        var output = await Handler(scopes).HandleAsync(command);

        // Then
        Assert.Equal(InviteUrl, output.Data!.RegistrationInvitationUrl);
        Assert.Equal(InviteUrl, scopes.Query().Single().RegistrationInvitationUrl);
    }

    [UnitFact]
    public async Task GivenAnAddressHermesLists_WhenSetting_ThenBothAreStored()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        var senders = Senders(HermesSendersState.Listed, "moneta@mg.example.com");

        // When
        var output = await Handler(scopes, senders: senders)
            .HandleAsync(SenderCommand(scope.PublicId, " MONETA@mg.example.com ", " Moneta "));

        // Then
        Assert.True(output.Success);
        Assert.Equal("MONETA@mg.example.com", output.Data!.SenderAddress);
        Assert.Equal("Moneta", output.Data.SenderName);
        var stored = scopes.Query().Single();
        Assert.Equal("MONETA@mg.example.com", stored.EmailSenderAddress);
        Assert.Equal("Moneta", stored.EmailSenderName);
    }

    [UnitFact]
    public async Task GivenAnAddressHermesDoesNotList_WhenSetting_ThenAnswersSenderNotListedAndNothingChanges()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(verifyUrl: VerifyUrl);
        var senders = Senders(HermesSendersState.Listed, "heimdall@mg.example.com");

        // When
        var output = await Handler(scopes, senders: senders)
            .HandleAsync(SenderCommand(scope.PublicId, "moneta@mg.example.com", "Moneta"));

        // Then
        Assert.False(output.Success);
        Assert.Equal([ScopeMessages.SenderNotListed], output.Errors);
        Assert.Equal("Heimdall may not send from this address.", ScopeMessages.SenderNotListed);
        var stored = scopes.Query().Single();
        Assert.Null(stored.EmailSenderAddress);
        Assert.Equal(VerifyUrl, stored.EmailVerificationUrl);
    }

    [UnitFact]
    public async Task GivenHermesUnavailable_WhenSettingAnAddress_ThenAnswersEmailServiceUnreachableAndNothingChanges()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes, senders: Senders(HermesSendersState.Unavailable))
            .HandleAsync(SenderCommand(scope.PublicId, "moneta@mg.example.com", null));

        // Then
        Assert.Equal([ScopeMessages.EmailServiceUnreachable], output.Errors);
        Assert.Equal("The email service could not be reached. Nothing was changed.", ScopeMessages.EmailServiceUnreachable);
        Assert.Null(scopes.Query().Single().EmailSenderAddress);
    }

    [UnitFact]
    public async Task GivenHermesNotConfigured_WhenSettingAnAddress_ThenItIsStored()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes).HandleAsync(SenderCommand(scope.PublicId, "moneta@mg.example.com", null));

        // Then
        Assert.True(output.Success);
        Assert.Equal("moneta@mg.example.com", scopes.Query().Single().EmailSenderAddress);
    }

    [UnitFact]
    public async Task GivenANonOwner_WhenSettingAnAddress_ThenHermesIsNotAsked()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        var senders = new Mock<IHermesSenderList>();

        // When
        var output = await Handler(scopes, ownershipAllowed: false, senders: senders.Object)
            .HandleAsync(SenderCommand(scope.PublicId, "moneta@mg.example.com", null));

        // Then
        Assert.Equal([ScopeMessages.NotScopeOwner], output.Errors);
        senders.Verify(l => l.ListAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenOnlyANameNull_WhenSetting_ThenTheNameIsClearedAndTheAddressKept()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        scope.EmailSenderAddress = "moneta@mg.example.com";
        scope.EmailSenderName = "Moneta";
        var senders = new Mock<IHermesSenderList>();

        // When
        var output = await Handler(scopes, senders: senders.Object)
            .HandleAsync(new SetScopeEmailLinksCommand
            {
                Id = scope.PublicId,
                SenderName = null,
                ActingRole = (int)Roles.SystemAdmin,
                ActingPersonId = Guid.NewGuid()
            });

        // Then
        Assert.True(output.Success);
        var stored = scopes.Query().Single();
        Assert.Equal("moneta@mg.example.com", stored.EmailSenderAddress);
        Assert.Null(stored.EmailSenderName);
        senders.Verify(l => l.ListAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenNeitherField_WhenSetting_ThenBothAreKept()
    {
        // Given a stored sender, and a body from a client that predates it
        var (scopes, scope) = await ScopeStoreAsync();
        scope.EmailSenderAddress = "moneta@mg.example.com";
        scope.EmailSenderName = "Moneta";

        // When
        var output = await Handler(scopes).HandleAsync(Command(scope.PublicId, VerifyUrl, ResetUrl));

        // Then
        Assert.True(output.Success);
        Assert.Equal("moneta@mg.example.com", output.Data!.SenderAddress);
        Assert.Equal("Moneta", output.Data.SenderName);
        var stored = scopes.Query().Single();
        Assert.Equal("moneta@mg.example.com", stored.EmailSenderAddress);
        Assert.Equal("Moneta", stored.EmailSenderName);
    }

    [UnitFact]
    public async Task GivenAnEmptyAddress_WhenSetting_ThenItIsClearedWithoutAskingHermes()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        scope.EmailSenderAddress = "moneta@mg.example.com";
        var senders = new Mock<IHermesSenderList>();

        // When
        var output = await Handler(scopes, senders: senders.Object).HandleAsync(SenderCommand(scope.PublicId, "", null));

        // Then
        Assert.True(output.Success);
        Assert.Null(scopes.Query().Single().EmailSenderAddress);
        senders.Verify(l => l.ListAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // TH-71: Hermes lists every address Heimdall may use, first-party applications' included, so an owner — a
    // customer among them — may not choose one; only a System Admin assigns a scope its sender.
    [UnitTheory]
    [InlineData("moneta@mg.example.com", null)]
    [InlineData(null, "Moneta")]
    public async Task GivenAScopeAdmin_WhenChangingTheSender_ThenAnswersSenderSystemAdminOnlyAndNothingChanges(
        string? address, string? name)
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        var senders = Senders(HermesSendersState.Listed, "moneta@mg.example.com");
        var command = address is null
            ? new SetScopeEmailLinksCommand
            {
                Id = scope.PublicId,
                EmailVerificationUrl = VerifyUrl,
                SenderName = name,
                ActingRole = (int)Roles.ScopeAdmin,
                ActingPersonId = Guid.NewGuid()
            }
            : new SetScopeEmailLinksCommand
            {
                Id = scope.PublicId,
                EmailVerificationUrl = VerifyUrl,
                SenderAddress = address,
                ActingRole = (int)Roles.ScopeAdmin,
                ActingPersonId = Guid.NewGuid()
            };

        // When
        var output = await Handler(scopes, senders: senders).HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Equal([ScopeMessages.SenderSystemAdminOnly], output.Errors);
        var stored = scopes.Query().Single();
        Assert.Null(stored.EmailSenderAddress);
        Assert.Null(stored.EmailSenderName);
        Assert.Null(stored.EmailVerificationUrl);
    }

    [UnitFact]
    public async Task GivenAScopeAdmin_WhenSendingTheStoredSenderUnchanged_ThenTheLinksAreSaved()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        scope.EmailSenderAddress = "moneta@mg.example.com";
        scope.EmailSenderName = "Moneta";

        // When — Hermes is not even reachable: an unchanged address is not asked about again
        var output = await Handler(scopes, senders: Senders(HermesSendersState.Unavailable)).HandleAsync(
            new SetScopeEmailLinksCommand
            {
                Id = scope.PublicId,
                EmailVerificationUrl = VerifyUrl,
                SenderAddress = "Moneta@mg.example.com",
                SenderName = " Moneta ",
                ActingRole = (int)Roles.ScopeAdmin,
                ActingPersonId = Guid.NewGuid()
            });

        // Then
        Assert.True(output.Success);
        var stored = scopes.Query().Single();
        Assert.Equal(VerifyUrl, stored.EmailVerificationUrl);
        Assert.Equal("moneta@mg.example.com", stored.EmailSenderAddress);
    }

    // A name alone is sent to Hermes too, which before 1.2.0 refuses the whole email for it: a Hermes that
    // can't list its senders is one that can't be trusted with a name either.
    [UnitFact]
    public async Task GivenHermesUnavailable_WhenSettingOnlyAName_ThenAnswersEmailServiceUnreachableAndNothingChanges()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();

        // When
        var output = await Handler(scopes, senders: Senders(HermesSendersState.Unavailable))
            .HandleAsync(SenderCommand(scope.PublicId, null, "Moneta"));

        // Then
        Assert.False(output.Success);
        Assert.Equal([ScopeMessages.EmailServiceUnreachable], output.Errors);
        Assert.Null(scopes.Query().Single().EmailSenderName);
    }
}
