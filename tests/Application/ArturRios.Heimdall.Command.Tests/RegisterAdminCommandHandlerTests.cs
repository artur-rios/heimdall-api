using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for RegisterAdminCommandHandler (UC-69, FR-RI-22): Heimdall's mode first (AF-69a), then a Heimdall
// code for this address (AF-69b), the address free among administrators (AF-69c), and a verified SystemAdmin with
// no scope created with the code spent in one transaction.
public class RegisterAdminCommandHandlerTests
{
    private const string Password = "Str0ng-Admin-Pass!";
    private const string InvitedEmail = "new-admin@test.local";

    private readonly AsyncFakeRepository<SystemSettings, long> _settings = new();
    private readonly AsyncFakeRepository<Person, long> _persons = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();
    private readonly InMemoryWriteTransactions _transactions = new();

    // A person store whose create fails as the database reports it; reading is the fake's.
    private sealed class FailingCreatePersonRepository(string error)
        : AsyncFakeRepository<Person, long>, IAsyncRepository<Person, long>
    {
        Task<DataOutput<long>> IAsyncRepository<Person, long>.CreateAsync(Person entity, CancellationToken cancellationToken) =>
            Task.FromResult(DataOutput<long>.New.WithError(error));
    }

    private async Task<RegisterAdminCommandHandler> HandlerAsync(
        RegistrationModes mode = RegistrationModes.InviteOnly, IAsyncRepository<Person, long>? writer = null)
    {
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = mode });

        return new RegisterAdminCommandHandler(
            new RegisterAdminCommandValidator(), _settings, _persons, writer ?? _persons,
            new InvitationRedemption(
                new InMemoryRegistrationInvitations(_invitations), _transactions, InMemoryInvariantLocks.Instance));
    }

    private async Task<(RegistrationInvitation Invitation, string Code)> InvitationAsync(
        long? scopeId = null, string email = InvitedEmail, RegistrationInvitationKinds? kind = null)
    {
        var code = InvitationCode.New();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Kind = kind ?? (scopeId is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser),
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        await _invitations.CreateAsync(invitation);
        return (invitation, code.Display);
    }

    private static RegisterAdminCommand Command(string? code, string email = InvitedEmail) => new()
    {
        Name = "New Admin",
        Email = email,
        Password = Password,
        InvitationCode = code
    };

    private static void AssertNothingSpentOrCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitFact]
    public async Task GivenAValidHeimdallCode_WhenRegisteringAsAdmin_ThenVerifiedSystemAdminCreated()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code, $" {InvitedEmail.ToUpperInvariant()} "));

        // Then — the answer
        Assert.True(output.Success);
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);

        // And a verified SystemAdmin with no scope, its legal basis the deployment default (NFR-23)
        var person = Assert.Single(_persons.Query());
        Assert.Equal(person.PublicId, output.Data!.PersonId);
        Assert.Equal("New Admin", person.Name);
        Assert.Equal(InvitedEmail.ToUpperInvariant(), person.Email);
        Assert.Equal((long)Roles.SystemAdmin, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Null(person.ScopeId);
        Assert.Null(person.ScopeMembership);
        Assert.Empty(person.ScopeOwnerships);
        Assert.Equal((int)LegalBasisRecorder.DefaultBasis, person.LegalBasis);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, person.PrivacyNoticeVersion);
        Assert.True(await PasswordHashGate.Shared.TextMatchesAsync(Password, person.PasswordHash, person.Salt));

        // And the code spent for it, in one committed transaction, with no attempt charged for the case
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(person.PublicId, invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.Equal(1, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenHeimdallClosed_WhenRegisteringAsAdmin_ThenForbidden()
    {
        // Given — a code the closed mode must not even look at (another address would be charged)
        var handler = await HandlerAsync(RegistrationModes.Closed);
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code, "stranger@test.local"));

        // Then
        Assert.Equal([AuthMessages.AdminRegistrationClosed], output.Errors);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenAScopeCode_WhenRegisteringAsAdmin_ThenInvalidCode()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync(scopeId: 42);

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenACustomerCode_WhenRegisteringAsAdmin_ThenInvalidCodeAndNoPerson()
    {
        // Given — Review Focus 1: a customer's code never makes a System Admin (FR-RI-25)
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync(kind: RegistrationInvitationKinds.Customer);

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenACustomerCodeForAnotherAddress_WhenRegisteringAsAdmin_ThenNothingIsCharged()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync(kind: RegistrationInvitationKinds.Customer);

        // When
        var output = await handler.HandleAsync(Command(code, "other@test.local"));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nope")]
    public async Task GivenNoCodeOrAMalformedOne_WhenRegisteringAsAdmin_ThenInvalidCode(string? code)
    {
        // Given
        var handler = await HandlerAsync();

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then — AF-69b: a missing code answers as an invalid one
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Empty(_persons.Query());
    }

    [UnitFact]
    public async Task GivenTheWrongAddress_WhenRegisteringAsAdmin_ThenInvalidCodeAndOneAttemptCharged()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code, "guess@test.local"));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
        Assert.Empty(_persons.Query());
    }

    [UnitTheory]
    [InlineData(Roles.SystemAdmin)]
    [InlineData(Roles.ScopeAdmin)]
    public async Task GivenAnAdministratorHoldsTheAddress_WhenRegisteringAsAdmin_ThenConflictAndCodeNotSpent(Roles role)
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();
        await _persons.CreateAsync(new Person { Name = "Holder", Email = InvitedEmail.ToUpperInvariant(), RoleId = (long)role });

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        Assert.Single(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheAddressHeldByAUserOrADeletedAdmin_WhenRegisteringAsAdmin_ThenCreated()
    {
        // Given — FR-PE-09: only live administrators hold an administrator's address
        var handler = await HandlerAsync();
        var (_, code) = await InvitationAsync();
        await _persons.CreateAsync(new Person { Name = "User", Email = InvitedEmail, RoleId = (long)Roles.User, ScopeId = 3 });
        await _persons.CreateAsync(new Person
        {
            Name = "Gone",
            Email = InvitedEmail,
            RoleId = (long)Roles.SystemAdmin,
            IsDeleted = true
        });

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);
        Assert.Equal(3, _persons.Query().Count());
    }

    [UnitFact]
    public async Task GivenMalformedInput_WhenRegisteringAsAdmin_ThenValidationErrorAndTheCodeIsNotLookedAt()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();

        // When — no name, from an address the code was not sent to
        var command = Command(code, "guess@test.local");
        command.Name = "";
        var output = await handler.HandleAsync(command);

        // Then
        Assert.Contains(PersonMessages.NameRequired, output.Errors);
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenTheUniqueIndexRefusesTheAdmin_WhenRegisteringAsAdmin_ThenConflictAndCodeNotSpent()
    {
        // Given — a concurrent creation of an administrator with this address committed first
        var handler = await HandlerAsync(writer: new FailingCreatePersonRepository(RelationalErrors.UniqueViolationMessage));
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheStoreFailsCreatingTheAdmin_WhenRegisteringAsAdmin_ThenItsErrorAndCodeNotSpent()
    {
        // Given
        var handler = await HandlerAsync(writer: new FailingCreatePersonRepository(RelationalErrors.TransientMessage));
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then — answered as the repository reports it (503), and nothing kept
        Assert.Equal([RelationalErrors.TransientMessage], output.Errors);
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }
}
