using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for RegisterCustomerCommandHandler (UC-74, FR-BI-03): Heimdall's mode first (AF-74a), then a customer
// code for this address (AF-74b), the address free among administrators (AF-74c), and a verified ScopeAdmin with no
// scope and a customer account — NoPlan, or Active on the invitation's free plan — created with the code spent and
// the waiting-list entry deleted in one transaction.
public class RegisterCustomerCommandHandlerTests
{
    private const string Password = "Str0ng-Customer-Pass!";
    private const string InvitedEmail = "new-customer@test.local";

    private readonly AsyncFakeRepository<SystemSettings, long> _settings = new();
    private readonly AsyncFakeRepository<Person, long> _persons = new();
    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();
    private readonly Mock<IWaitingList> _waitingList = new();
    private readonly InMemoryWriteTransactions _transactions = new();

    private async Task<RegisterCustomerCommandHandler> HandlerAsync(RegistrationModes mode = RegistrationModes.InviteOnly)
    {
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = mode });

        return new RegisterCustomerCommandHandler(
            new RegisterCustomerCommandValidator(), _settings, _persons, _persons, _accounts, _waitingList.Object,
            new InvitationRedemption(
                new InMemoryRegistrationInvitations(_invitations), _transactions, InMemoryInvariantLocks.Instance));
    }

    private async Task<(RegistrationInvitation Invitation, string Code)> InvitationAsync(
        RegistrationInvitationKinds kind = RegistrationInvitationKinds.Customer, long? planId = null,
        DateTime? until = null)
    {
        var code = InvitationCode.New();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            Kind = kind,
            ComplimentaryPlanId = planId,
            ComplimentaryUntil = until,
            Email = InvitedEmail,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        await _invitations.CreateAsync(invitation);
        return (invitation, code.Display);
    }

    private static RegisterCustomerCommand Command(string? code, string email = InvitedEmail) => new()
    {
        Name = "New Customer",
        Email = email,
        Password = Password,
        InvitationCode = code
    };

    [UnitFact]
    public async Task GivenACustomerCode_WhenRegistered_ThenAVerifiedScopeAdminWithANoPlanAccount()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code, $" {InvitedEmail.ToUpperInvariant()} "));

        // Then
        Assert.True(output.Success);
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);
        var person = Assert.Single(_persons.Query());
        Assert.Equal(person.PublicId, output.Data!.PersonId);
        Assert.Equal((long)Roles.ScopeAdmin, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Null(person.ScopeId);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, person.PrivacyNoticeVersion);
        var account = Assert.Single(_accounts.Query());
        Assert.Equal(person.Id, account.PersonId);
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Null(account.PlanId);
        Assert.False(account.IsComplimentary);
        Assert.Equal(person.PublicId, invitation.RegisteredPersonPublicId);
        Assert.Equal(1, _transactions.Committed);
        _waitingList.Verify(x => x.DeleteByEmailAsync(InvitedEmail.ToUpperInvariant()), Times.Once);
    }

    [UnitFact]
    public async Task GivenACustomerCodeWithAGrant_WhenRegistered_ThenTheAccountIsActiveOnThatPlan()
    {
        // Given
        var until = DateTime.UtcNow.AddMonths(6);
        var handler = await HandlerAsync();
        var (_, code) = await InvitationAsync(planId: Plan.GrowthId, until: until);

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.True(output.Success);
        var account = Assert.Single(_accounts.Query());
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Equal(Plan.GrowthId, account.PlanId);
        Assert.True(account.IsComplimentary);
        Assert.Equal(until, account.ComplimentaryUntil);
    }

    [UnitTheory]
    [InlineData(RegistrationInvitationKinds.SystemAdmin)]
    [InlineData(RegistrationInvitationKinds.ScopeUser)]
    public async Task GivenAnotherKindsCode_WhenUsedForCustomerRegistration_ThenInvalidCodeAndNothingCreated(
        RegistrationInvitationKinds kind)
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync(kind);

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Empty(_persons.Query());
        Assert.Empty(_accounts.Query());
        Assert.Null(invitation.UsedAt);
        _waitingList.Verify(x => x.DeleteByEmailAsync(It.IsAny<string>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenHeimdallClosed_WhenRegistered_ThenSignUpClosedAndTheCodeIsNotLookedAt()
    {
        // Given
        var handler = await HandlerAsync(RegistrationModes.Closed);
        var (invitation, code) = await InvitationAsync();

        // When
        var output = await handler.HandleAsync(Command(code, "stranger@test.local"));

        // Then
        Assert.Equal([AuthMessages.AdminRegistrationClosed], output.Errors);
        Assert.Empty(_persons.Query());
        Assert.Equal(0, invitation.FailedAttempts);
    }

    [UnitTheory]
    [InlineData(Roles.SystemAdmin)]
    [InlineData(Roles.ScopeAdmin)]
    public async Task GivenAnAdministratorHoldsTheAddress_WhenRegistered_ThenConflictAndNothingCreated(Roles role)
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();
        await _persons.CreateAsync(new Person { Email = InvitedEmail.ToUpperInvariant(), RoleId = (long)role });

        // When
        var output = await handler.HandleAsync(Command(code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        Assert.Single(_persons.Query());
        Assert.Empty(_accounts.Query());
        Assert.Null(invitation.UsedAt);
    }

    [UnitFact]
    public async Task GivenMalformedInput_WhenRegistered_ThenValidationErrorAndTheCodeIsNotLookedAt()
    {
        // Given
        var handler = await HandlerAsync();
        var (invitation, code) = await InvitationAsync();
        var command = Command(code);
        command.Password = "short";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Empty(_persons.Query());
        Assert.Null(invitation.UsedAt);
    }
}
